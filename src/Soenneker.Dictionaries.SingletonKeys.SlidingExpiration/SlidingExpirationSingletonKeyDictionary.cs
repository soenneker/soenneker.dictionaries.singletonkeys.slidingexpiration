using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dictionaries.SingletonKeys.SlidingExpiration.Abstract;
using Soenneker.Extensions.ValueTask;
using Soenneker.Asyncs.Locks;

namespace Soenneker.Dictionaries.SingletonKeys.SlidingExpiration;

/// <inheritdoc cref="ISlidingExpirationSingletonKeyDictionary{TKey, TValue}"/>
public sealed class SlidingExpirationSingletonKeyDictionary<TKey, TValue> : ISlidingExpirationSingletonKeyDictionary<TKey, TValue>
    where TKey : notnull
{
    private const double _maxTimerMilliseconds = 4_294_967_294D;
    private readonly ConcurrentDictionary<TKey, SlidingExpirationEntry<TKey, TValue>> _entries = new();
    private readonly long _slidingExpirationMilliseconds;

    private Func<TKey, CancellationToken, ValueTask<TValue>>? _factory;
    private int _disposed;

    // A hint only. ConcurrentDictionary.Count would lock every stripe on each snapshot.
    private int _snapshotSize;

    public TimeSpan SlidingExpiration { get; }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration)
    {
        ValidateSlidingExpiration(slidingExpiration);

        SlidingExpiration = slidingExpiration;
        _slidingExpirationMilliseconds = Math.Max(1L, (long) Math.Ceiling(slidingExpiration.TotalMilliseconds));
    }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration, Func<TKey, ValueTask<TValue>> func) : this(slidingExpiration)
    {
        SetInitialization(func);
    }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration, Func<TKey, CancellationToken, ValueTask<TValue>> func) : this(slidingExpiration)
    {
        SetInitialization(func);
    }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration, Func<ValueTask<TValue>> func) : this(slidingExpiration)
    {
        SetInitialization(func);
    }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration, Func<TKey, TValue> func) : this(slidingExpiration)
    {
        SetInitialization(func);
    }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration, Func<TKey, CancellationToken, TValue> func) : this(slidingExpiration)
    {
        SetInitialization(func);
    }

    public SlidingExpirationSingletonKeyDictionary(TimeSpan slidingExpiration, Func<TValue> func) : this(slidingExpiration)
    {
        SetInitialization(func);
    }

    public async ValueTask<TValue> Get(TKey key, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            ThrowIfDisposed();

            SlidingExpirationEntry<TKey, TValue> entry = GetOrAddEntry(key);

            AsyncLock gate = entry.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                ThrowIfDisposed();

                if (!IsCurrentEntry(key, entry))
                    continue;

                if (entry.HasValue && entry.TryRefresh(_slidingExpirationMilliseconds))
                    return entry.Value!;

                await ExpireValueForReuseNoLock(entry).NoSync();

                try
                {
                    TValue value = await GetOrCreateNoLock(entry, key, cancellationToken).NoSync();
                    entry.Touch(_slidingExpirationMilliseconds);
                    return value;
                }
                catch
                {
                    RemoveEmptyEntryNoLock(key, entry);
                    throw;
                }
            }
        }
    }

    public bool TryGet(TKey key, out TValue? value)
    {
        value = default;
        ThrowIfDisposed();

        if (!_entries.TryGetValue(key, out SlidingExpirationEntry<TKey, TValue>? entry))
            return false;

        using (entry.Lock.LockSync())
        {
            ThrowIfDisposed();

            if (!IsCurrentEntry(key, entry))
                return false;

            if (!entry.HasValue)
                return false;

            if (!entry.TryRefresh(_slidingExpirationMilliseconds))
            {
                ExpireEntryNoLockSync(key, entry);
                return false;
            }

            value = entry.Value;
            return true;
        }
    }

    public TValue GetSync(TKey key, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            ThrowIfDisposed();

            SlidingExpirationEntry<TKey, TValue> entry = GetOrAddEntry(key);

            using (entry.Lock.LockSync(cancellationToken))
            {
                ThrowIfDisposed();

                if (!IsCurrentEntry(key, entry))
                    continue;

                if (entry.HasValue && entry.TryRefresh(_slidingExpirationMilliseconds))
                    return entry.Value!;

                ExpireValueForReuseNoLockSync(entry);

                try
                {
                    TValue value = GetOrCreateNoLock(entry, key, cancellationToken).AwaitSync();
                    entry.Touch(_slidingExpirationMilliseconds);
                    return value;
                }
                catch
                {
                    RemoveEmptyEntryNoLock(key, entry);
                    throw;
                }
            }
        }
    }

    public ValueTask<TValue> Get<TState>(TState state, Func<TState, TKey> keyFactory, CancellationToken cancellationToken = default) where TState : notnull
    {
        TKey key = keyFactory(state);
        return Get(key, cancellationToken);
    }

    public TValue GetSync<TState>(TState state, Func<TState, TKey> keyFactory, CancellationToken cancellationToken = default) where TState : notnull
    {
        TKey key = keyFactory(state);
        return GetSync(key, cancellationToken);
    }

    public SlidingExpirationSingletonKeyDictionary<TKey, TValue> Initialize<TState>(TState state,
        Func<TState, TKey, CancellationToken, ValueTask<TValue>> factory) where TState : notnull
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(factory);

        SetFactory((key, cancellationToken) => factory(state, key, cancellationToken));
        return this;
    }

    public void SetInitialization(Func<TKey, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory((key, _) => func(key));
    }

    public void SetInitialization(Func<TKey, CancellationToken, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory(func);
    }

    public void SetInitialization(Func<ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory((_, _) => func());
    }

    public void SetInitialization(Func<TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory((_, _) => new ValueTask<TValue>(func()));
    }

    public void SetInitialization(Func<TKey, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory((key, _) => new ValueTask<TValue>(func(key)));
    }

    public void SetInitialization(Func<TKey, CancellationToken, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        SetFactory((key, cancellationToken) => new ValueTask<TValue>(func(key, cancellationToken)));
    }

    public bool TryRemove(TKey key, out TValue? value)
    {
        value = default;
        ThrowIfDisposed();

        if (!_entries.TryGetValue(key, out SlidingExpirationEntry<TKey, TValue>? entry))
            return false;

        using (entry.Lock.LockSync())
        {
            ThrowIfDisposed();

            if (!TryRemoveEntry(key, entry))
                return false;

            entry.DisposeTimer();
            return entry.TryTakeValue(out value);
        }
    }

    public async ValueTask<bool> TryRemoveAndDispose(TKey key)
    {
        ThrowIfDisposed();

        if (!_entries.TryGetValue(key, out SlidingExpirationEntry<TKey, TValue>? entry))
            return false;

        AsyncLock gate = entry.Lock;
        using (gate.TryLock(out Releaser lease) ? lease : await gate.Lock().NoSync())
        {
            ThrowIfDisposed();

            if (!TryRemoveEntry(key, entry))
                return false;

            await entry.DisposeTimerAsync().NoSync();

            if (!entry.TryTakeValue(out TValue? value))
                return false;

            await DisposeValue(value).NoSync();
            return true;
        }
    }

    public bool TryRemoveAndDisposeSync(TKey key)
    {
        ThrowIfDisposed();

        if (!_entries.TryGetValue(key, out SlidingExpirationEntry<TKey, TValue>? entry))
            return false;

        using (entry.Lock.LockSync())
        {
            ThrowIfDisposed();

            if (!TryRemoveEntry(key, entry))
                return false;

            entry.DisposeTimer();

            if (!entry.TryTakeValue(out TValue? value))
                return false;

            DisposeValueSync(value);
            return true;
        }
    }

    public ValueTask<bool> Remove(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDispose(key);

    public bool RemoveSync(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDisposeSync(key);

    public ValueTask<bool> Evict(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDispose(key);

    public bool EvictSync(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDisposeSync(key);

    public Dictionary<TKey, TValue> GetAllSync()
    {
        ThrowIfDisposed();

        var result = new Dictionary<TKey, TValue>(_snapshotSize);

        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            using (kvp.Value.Lock.LockSync())
            {
                if (TryGetSnapshotValueNoLock(kvp.Key, kvp.Value, out TValue? value))
                    result[kvp.Key] = value!;
            }
        }

        _snapshotSize = result.Count;
        return result;
    }

    public async ValueTask<Dictionary<TKey, TValue>> GetAll(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var result = new Dictionary<TKey, TValue>(_snapshotSize);

        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            AsyncLock gate = kvp.Value.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                if (TryReadSnapshot(kvp.Key, kvp.Value, out TValue? value, out bool expired))
                    result[kvp.Key] = value!;
                else if (expired)
                    await ExpireEntryNoLock(kvp.Key, kvp.Value).NoSync();
            }
        }

        _snapshotSize = result.Count;
        return result;
    }

    public List<TKey> GetKeysSync()
    {
        ThrowIfDisposed();

        var result = new List<TKey>(_snapshotSize);

        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            using (kvp.Value.Lock.LockSync())
            {
                if (TryGetSnapshotValueNoLock(kvp.Key, kvp.Value, out _))
                    result.Add(kvp.Key);
            }
        }

        _snapshotSize = result.Count;
        return result;
    }

    public async ValueTask<List<TKey>> GetKeys(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var result = new List<TKey>(_snapshotSize);

        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            AsyncLock gate = kvp.Value.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                if (TryReadSnapshot(kvp.Key, kvp.Value, out _, out bool expired))
                    result.Add(kvp.Key);
                else if (expired)
                    await ExpireEntryNoLock(kvp.Key, kvp.Value).NoSync();
            }
        }

        _snapshotSize = result.Count;
        return result;
    }

    public List<TValue> GetValuesSync()
    {
        ThrowIfDisposed();

        var result = new List<TValue>(_snapshotSize);

        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            using (kvp.Value.Lock.LockSync())
            {
                if (TryGetSnapshotValueNoLock(kvp.Key, kvp.Value, out TValue? value))
                    result.Add(value!);
            }
        }

        _snapshotSize = result.Count;
        return result;
    }

    public async ValueTask<List<TValue>> GetValues(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var result = new List<TValue>(_snapshotSize);

        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            AsyncLock gate = kvp.Value.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                if (TryReadSnapshot(kvp.Key, kvp.Value, out TValue? value, out bool expired))
                    result.Add(value!);
                else if (expired)
                    await ExpireEntryNoLock(kvp.Key, kvp.Value).NoSync();
            }
        }

        _snapshotSize = result.Count;
        return result;
    }

    public void ClearSync()
    {
        ThrowIfDisposed();
        ClearEntriesSync();
    }

    public async ValueTask Clear(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await ClearEntries(cancellationToken).NoSync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        ClearEntriesSync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        await ClearEntries(CancellationToken.None).NoSync();
    }

    internal void QueueExpiration(SlidingExpirationEntry<TKey, TValue> entry)
    {
        if (Volatile.Read(ref _disposed) == 1)
            return;

        _ = ExpireFromTimer(entry);
    }

    private async ValueTask<TValue> GetOrCreateNoLock(SlidingExpirationEntry<TKey, TValue> entry, TKey key, CancellationToken cancellationToken)
    {
        if (entry.HasValue)
            return entry.Value!;

        Func<TKey, CancellationToken, ValueTask<TValue>>? factory = _factory;

        if (factory is null)
            throw new InvalidOperationException("Initialization func for SlidingExpirationSingletonKeyDictionary cannot be null");

        TValue value = await factory(key, cancellationToken).NoSync();

        entry.Value = value;
        entry.HasValue = true;

        return value;
    }

    private void SetFactory(Func<TKey, CancellationToken, ValueTask<TValue>> factory)
    {
        ThrowIfDisposed();

        if (Interlocked.CompareExchange(ref _factory, factory, null) is not null)
            throw new InvalidOperationException("Setting the initialization of a SlidingExpirationSingletonKeyDictionary after it has already been set is not allowed");
    }

    private SlidingExpirationEntry<TKey, TValue> GetOrAddEntry(TKey key)
    {
        return _entries.GetOrAdd(key, static (k, owner) => new SlidingExpirationEntry<TKey, TValue>(owner, k), this);
    }

    private async ValueTask ExpireValueForReuseNoLock(SlidingExpirationEntry<TKey, TValue> entry)
    {
        if (!entry.HasValue || !IsExpired(entry))
            return;

        if (entry.TryTakeValue(out TValue? value))
            await DisposeValue(value).NoSync();
    }

    private void ExpireValueForReuseNoLockSync(SlidingExpirationEntry<TKey, TValue> entry)
    {
        if (!entry.HasValue || !IsExpired(entry))
            return;

        if (entry.TryTakeValue(out TValue? value))
            DisposeValueSync(value);
    }

    private bool TryGetSnapshotValueNoLock(TKey key, SlidingExpirationEntry<TKey, TValue> entry, out TValue? value)
    {
        if (TryReadSnapshot(key, entry, out value, out bool expired))
            return true;

        if (expired)
            ExpireEntryNoLockSync(key, entry);

        return false;
    }

    // The caller holds the entry lock and chooses synchronous or asynchronous cleanup.
    private bool TryReadSnapshot(TKey key, SlidingExpirationEntry<TKey, TValue> entry, out TValue? value, out bool expired)
    {
        value = default;
        expired = false;
        if (!IsCurrentEntry(key, entry) || !entry.HasValue)
            return false;

        expired = IsExpired(entry);
        if (expired)
            return false;

        value = entry.Value;
        return true;
    }

    private void RemoveEmptyEntryNoLock(TKey key, SlidingExpirationEntry<TKey, TValue> entry)
    {
        if (entry.HasValue)
            return;

        if (TryRemoveEntry(key, entry))
            entry.DisposeTimer();
    }

    private async ValueTask ExpireEntryNoLock(TKey key, SlidingExpirationEntry<TKey, TValue> entry)
    {
        if (!TryRemoveEntry(key, entry))
            return;

        await entry.DisposeTimerAsync().NoSync();

        if (entry.TryTakeValue(out TValue? value))
            await DisposeValue(value).NoSync();
    }

    private void ExpireEntryNoLockSync(TKey key, SlidingExpirationEntry<TKey, TValue> entry)
    {
        if (!TryRemoveEntry(key, entry))
            return;

        entry.DisposeTimer();

        if (entry.TryTakeValue(out TValue? value))
            DisposeValueSync(value);
    }

    private async ValueTask ClearEntries(CancellationToken cancellationToken)
    {
        _snapshotSize = 0;
        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            SlidingExpirationEntry<TKey, TValue> entry = kvp.Value;

            AsyncLock gate = entry.Lock;
            using (!cancellationToken.IsCancellationRequested && gate.TryLock(out Releaser lease)
                       ? lease
                       : await gate.Lock(cancellationToken).NoSync())
            {
                if (!TryRemoveEntry(kvp.Key, entry))
                    continue;

                await entry.DisposeTimerAsync().NoSync();

                if (entry.TryTakeValue(out TValue? value))
                    await DisposeValue(value).NoSync();
            }
        }
    }

    private void ClearEntriesSync()
    {
        _snapshotSize = 0;
        foreach (KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>> kvp in _entries)
        {
            SlidingExpirationEntry<TKey, TValue> entry = kvp.Value;

            if (!TryRemoveEntry(kvp.Key, entry))
                continue;

            using (entry.Lock.LockSync())
            {
                entry.DisposeTimer();

                if (entry.TryTakeValue(out TValue? value))
                    DisposeValueSync(value);
            }
        }
    }

    private async ValueTask ExpireFromTimer(SlidingExpirationEntry<TKey, TValue> entry)
    {
        try
        {
            await Expire(entry).NoSync();
        }
        catch
        {
            // Timer callbacks cannot surface failures to callers.
        }
    }

    private async ValueTask Expire(SlidingExpirationEntry<TKey, TValue> entry)
    {
        AsyncLock gate = entry.Lock;
        using (gate.TryLock(out Releaser lease) ? lease : await gate.Lock().NoSync())
        {
            if (Volatile.Read(ref _disposed) == 1)
                return;

            if (!IsCurrentEntry(entry.Key, entry))
                return;

            if (!entry.HasValue)
            {
                if (TryRemoveEntry(entry.Key, entry))
                    await entry.DisposeTimerAsync().NoSync();

                return;
            }

            long remainingMilliseconds = entry.ExpiresAtTick - Environment.TickCount64;

            if (remainingMilliseconds > 0)
            {
                entry.Reschedule(remainingMilliseconds);
                return;
            }

            await ExpireEntryNoLock(entry.Key, entry).NoSync();
        }
    }

    private bool IsCurrentEntry(TKey key, SlidingExpirationEntry<TKey, TValue> entry)
    {
        // Entries are never reinserted. Only a removal attempt can invalidate a captured entry.
        return !entry.RemovalStarted ||
               (_entries.TryGetValue(key, out SlidingExpirationEntry<TKey, TValue>? current) && ReferenceEquals(current, entry));
    }

    private bool TryRemoveEntry(TKey key, SlidingExpirationEntry<TKey, TValue> entry)
    {
        // ClearSync removes before taking the entry lock. Publish this first so racing readers
        // consult the dictionary until they know which entry owns the key.
        entry.RemovalStarted = true;
        if (!_entries.TryRemove(new KeyValuePair<TKey, SlidingExpirationEntry<TKey, TValue>>(key, entry)))
            return false;

        // Drop a stale size estimate when entries expire or are evicted.
        if (_snapshotSize != 0)
            _snapshotSize = 0;

        return true;
    }

    private static bool IsExpired(SlidingExpirationEntry<TKey, TValue> entry)
    {
        return entry.ExpiresAtTick <= Environment.TickCount64;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(SlidingExpirationSingletonKeyDictionary<TKey, TValue>));
    }

    private static void ValidateSlidingExpiration(TimeSpan slidingExpiration)
    {
        if (slidingExpiration <= TimeSpan.Zero || slidingExpiration.TotalMilliseconds > _maxTimerMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(slidingExpiration),
                "Sliding expiration must be greater than zero and no more than 4,294,967,294 milliseconds.");
    }

    private static void DisposeValueSync(TValue? value)
    {
        switch (value)
        {
            case IAsyncDisposable asyncDisposable:
                asyncDisposable.DisposeAsync().AwaitSync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private static ValueTask DisposeValue(TValue? value)
    {
        if (value is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();

        if (value is IDisposable disposable)
            disposable.Dispose();

        return default;
    }
}
