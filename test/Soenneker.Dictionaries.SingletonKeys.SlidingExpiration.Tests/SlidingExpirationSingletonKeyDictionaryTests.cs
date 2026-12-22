using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.Dictionaries.SingletonKeys.SlidingExpiration.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class SlidingExpirationSingletonKeyDictionaryTests : HostedUnitTest
{
    public SlidingExpirationSingletonKeyDictionaryTests(Host host) : base(host)
    {
    }

    [Test]
    public async Task ConcurrentFirstAccessAfterEmptyOperationsInitializesOnce(CancellationToken cancellationToken)
    {
        int calls = 0;
        await using var cache = new SlidingExpirationSingletonKeyDictionary<string, int>(TimeSpan.FromMinutes(5),
            _ => Interlocked.Increment(ref calls));
        cache.ClearSync();
        await cache.Clear(cancellationToken);
        cache.TryRemove("missing", out _).Should().BeFalse();
        await Parallel.ForAsync(0, 64, cancellationToken, async (_, token) =>
        {
            int value = await cache.Get("key", token);
            value.Should().Be(1);
        });

        calls.Should().Be(1);
    }

    [Test]
    public async Task Waiting_reader_retries_after_synchronous_clear(CancellationToken cancellationToken)
    {
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var dictionary = new SlidingExpirationSingletonKeyDictionary<int, int>(TimeSpan.FromMinutes(1),
            _ => Interlocked.Increment(ref calls) == 1 ? new ValueTask<int>(ready.Task) : new ValueTask<int>(2));

        ValueTask<int> writer = dictionary.Get(1, cancellationToken);
        ValueTask<int> reader = dictionary.Get(1, cancellationToken);
        Task clear = Task.Run(dictionary.ClearSync, cancellationToken);
        try
        {
            // The old entry stays locked until the first factory completes. A new entry can
            // be initialized as soon as ClearSync has detached the old one.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                probe.CancelAfter(TimeSpan.FromMilliseconds(10));
                try
                {
                    (await dictionary.Get(1, probe.Token)).Should().Be(2);
                    break;
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                }
            }
        }
        finally
        {
            ready.TrySetResult(1);
        }

        (await writer).Should().Be(1);
        (await reader).Should().Be(2);
        await clear;
        calls.Should().Be(2);
    }

    [Test]
    public async Task Canceling_a_reader_keeps_the_shared_value_available(CancellationToken cancellationToken)
    {
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dictionary = new SlidingExpirationSingletonKeyDictionary<int, int>(TimeSpan.FromMinutes(1),
            _ => new ValueTask<int>(ready.Task));

        using var stop = new CancellationTokenSource();
        ValueTask<int> writer = dictionary.Get(7, cancellationToken);
        try
        {
            Task<int> reader = dictionary.Get(7, stop.Token).AsTask();
            reader.IsCompleted.Should().BeFalse();
            stop.Cancel();
            Func<Task> wait = () => reader.WaitAsync(cancellationToken);
            await wait.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            ready.SetResult(42);
        }

        (await writer).Should().Be(42);
        Func<Task> canceledHit = () => dictionary.Get(7, stop.Token).AsTask();
        await canceledHit.Should().ThrowAsync<OperationCanceledException>();
        Func<Task> canceledClear = () => dictionary.Clear(stop.Token).AsTask();
        await canceledClear.Should().ThrowAsync<OperationCanceledException>();
        (await dictionary.Get(7, cancellationToken)).Should().Be(42);
    }

    [Test]
    public async Task Canceling_a_snapshot_does_not_interrupt_the_pending_writer(CancellationToken cancellationToken)
    {
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dictionary = new SlidingExpirationSingletonKeyDictionary<int, int>(TimeSpan.FromMinutes(1),
            _ => new ValueTask<int>(ready.Task));

        ValueTask<int> writer = dictionary.Get(7, cancellationToken);
        try
        {
            using var stop = new CancellationTokenSource();
            Task snapshot = dictionary.GetKeys(stop.Token).AsTask();
            snapshot.IsCompleted.Should().BeFalse();
            stop.Cancel();
            try
            {
                await snapshot.WaitAsync(cancellationToken);
                throw new InvalidOperationException("Expected the snapshot to be canceled.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token)
            {
            }
        }
        finally
        {
            ready.TrySetResult(42);
        }

        (await writer).Should().Be(42);
        (await dictionary.GetValues(cancellationToken)).Should().ContainSingle().Which.Should().Be(42);
    }

    [Test]
    public async Task Snapshots_follow_growth_removal_and_clear(CancellationToken cancellationToken)
    {
        await using var dictionary = new SlidingExpirationSingletonKeyDictionary<int, int>(TimeSpan.FromMinutes(1), static key => key);
        for (int i = 0; i < 128; i++)
            dictionary.GetSync(i);

        (await dictionary.GetKeys(cancellationToken)).Count.Should().Be(128);
        dictionary.GetValuesSync().Count.Should().Be(128);
        dictionary.RemoveSync(0).Should().BeTrue();
        (await dictionary.GetAll(cancellationToken)).ContainsKey(0).Should().BeFalse();
        dictionary.ClearSync();
        dictionary.GetKeysSync().Count.Should().Be(0);
    }

    [Test]
    public async ValueTask AsyncSnapshotsIncludeDefaultValues(CancellationToken cancellationToken)
    {
        await using var dict = new SlidingExpirationSingletonKeyDictionary<int, int>(TimeSpan.FromMinutes(1), static key => key);
        await dict.Get(0, cancellationToken);
        await dict.Get(1, cancellationToken);

        (await dict.GetKeys(cancellationToken)).Should().BeEquivalentTo(new[] { 0, 1 });
        (await dict.GetValues(cancellationToken)).Should().BeEquivalentTo(new[] { 0, 1 });
        (await dict.GetAll(cancellationToken)).Should().BeEquivalentTo(dict.GetAllSync());
    }

    [Test]
    public async ValueTask Get_reuses_value_before_sliding_expiration(CancellationToken cancellationToken)
    {
        var calls = 0;
        var dict = new SlidingExpirationSingletonKeyDictionary<string, string>(TimeSpan.FromMilliseconds(200), key =>
        {
            Interlocked.Increment(ref calls);
            return $"value-{key}";
        });

        string first = await dict.Get("a", cancellationToken: cancellationToken);
        await Task.Delay(50, cancellationToken: cancellationToken);
        string second = await dict.Get("a", cancellationToken: cancellationToken);

        first.Should().Be("value-a");
        second.Should().BeSameAs(first);
        calls.Should().Be(1);

        await dict.DisposeAsync();
    }

    [Test]
    public async ValueTask Get_resets_sliding_expiration(CancellationToken cancellationToken)
    {
        var disposed = 0;

        var dict = new SlidingExpirationSingletonKeyDictionary<string, DisposableValue>(TimeSpan.FromMilliseconds(140),
            key => new DisposableValue(() => Interlocked.Increment(ref disposed)));

        DisposableValue first = await dict.Get("a", cancellationToken: cancellationToken);

        await Task.Delay(90, cancellationToken: cancellationToken);
        DisposableValue second = await dict.Get("a", cancellationToken: cancellationToken);

        second.Should().BeSameAs(first);

        await Task.Delay(90, cancellationToken: cancellationToken);
        dict.TryGet("a", out DisposableValue? stillCached).Should().BeTrue();
        stillCached.Should().BeSameAs(first);
        disposed.Should().Be(0);

        await Task.Delay(220, cancellationToken: cancellationToken);
        disposed.Should().Be(1);
        dict.TryGet("a", out _).Should().BeFalse();

        await dict.DisposeAsync();
    }

    [Test]
    public async ValueTask Expiration_disposes_value_and_next_get_recreates(CancellationToken cancellationToken)
    {
        var calls = 0;
        var disposed = 0;

        var dict = new SlidingExpirationSingletonKeyDictionary<string, DisposableValue>(TimeSpan.FromMilliseconds(60),
            key =>
            {
                Interlocked.Increment(ref calls);
                return new DisposableValue(() => Interlocked.Increment(ref disposed));
            });

        DisposableValue first = await dict.Get("a", cancellationToken: cancellationToken);

        await Task.Delay(180, cancellationToken: cancellationToken);

        disposed.Should().Be(1);
        dict.TryGet("a", out _).Should().BeFalse();

        DisposableValue second = await dict.Get("a", cancellationToken: cancellationToken);

        second.Should().NotBeSameAs(first);
        calls.Should().Be(2);

        await dict.DisposeAsync();
    }

    [Test]
    public async ValueTask Remove_cancels_expiration_timer(CancellationToken cancellationToken)
    {
        var disposed = 0;

        var dict = new SlidingExpirationSingletonKeyDictionary<string, DisposableValue>(TimeSpan.FromMilliseconds(60),
            key => new DisposableValue(() => Interlocked.Increment(ref disposed)));

        _ = await dict.Get("a", cancellationToken: cancellationToken);

        bool removed = await dict.Remove("a", cancellationToken: cancellationToken);

        removed.Should().BeTrue();
        disposed.Should().Be(1);

        await Task.Delay(150, cancellationToken: cancellationToken);

        disposed.Should().Be(1);

        await dict.DisposeAsync();
    }

    [Test]
    public async ValueTask Different_keys_initialize_concurrently(CancellationToken cancellationToken)
    {
        var started = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var dict = new SlidingExpirationSingletonKeyDictionary<string, string>(TimeSpan.FromSeconds(5), async key =>
        {
            if (Interlocked.Increment(ref started) == 2)
                bothStarted.TrySetResult();

            await bothStarted.Task;
            await release.Task;
            return key;
        });

        Task<string> first = Get("a");
        Task<string> second = Get("b");

        bool bothFactoriesStarted = await Task.WhenAny(bothStarted.Task, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken: cancellationToken)) ==
                                    bothStarted.Task;

        bothStarted.TrySetResult();
        release.TrySetResult();

        bothFactoriesStarted.Should().BeTrue();
        (await Task.WhenAll(first, second)).Should().BeEquivalentTo(["a", "b"]);

        await dict.DisposeAsync();
        return;

        async Task<string> Get(string key)
        {
            return await dict.Get(key, cancellationToken: cancellationToken);
        }
    }

    [Test]
    public void Constructor_rejects_expiration_beyond_timer_range()
    {
        Action action = () => _ = new SlidingExpirationSingletonKeyDictionary<string, object>(
            TimeSpan.FromMilliseconds(4_294_967_295D), _ => new object());

        action.Should().Throw<ArgumentOutOfRangeException>();
    }
}
