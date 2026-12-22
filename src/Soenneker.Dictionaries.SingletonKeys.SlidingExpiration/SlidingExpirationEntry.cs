using System;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;

namespace Soenneker.Dictionaries.SingletonKeys.SlidingExpiration;

internal sealed class SlidingExpirationEntry<TKey, TValue> : IDisposable, IAsyncDisposable where TKey : notnull
{
    public readonly SlidingExpirationSingletonKeyDictionary<TKey, TValue> Owner;
    public readonly TKey Key;
    public readonly AsyncLock Lock;
    private Timer? _timer;

    public TValue? Value;
    public bool HasValue;
    public volatile bool RemovalStarted;
    public long ExpiresAtTick;

    public SlidingExpirationEntry(SlidingExpirationSingletonKeyDictionary<TKey, TValue> owner, TKey key)
    {
        Owner = owner;
        Key = key;
        Lock = new AsyncLock();
    }

    // Under the entry lock, hits only extend the deadline. The pending callback
    // checks that deadline and reschedules itself if the value is still in use.
    internal bool TryRefresh(long expirationMilliseconds)
    {
        long now = Environment.TickCount64;
        if (ExpiresAtTick <= now)
            return false;

        ExpiresAtTick = now + expirationMilliseconds;
        return true;
    }

    internal void Touch(long expirationMilliseconds)
    {
        ExpiresAtTick = Environment.TickCount64 + expirationMilliseconds;
        _timer ??= new Timer(static state =>
        {
            var entry = (SlidingExpirationEntry<TKey, TValue>) state!;
            entry.Owner.QueueExpiration(entry);
        }, this, expirationMilliseconds, Timeout.Infinite);
    }

    public bool TryTakeValue(out TValue? value)
    {
        if (!HasValue)
        {
            value = default;
            return false;
        }

        value = Value;
        Value = default;
        HasValue = false;
        return true;
    }

    internal void Reschedule(long remainingMilliseconds) => _timer!.Change(remainingMilliseconds, Timeout.Infinite);

    public void DisposeTimer() => _timer?.Dispose();

    public ValueTask DisposeTimerAsync() => _timer?.DisposeAsync() ?? default;

    public void Dispose()
    {
        DisposeTimer();
    }

    public ValueTask DisposeAsync()
    {
        return DisposeTimerAsync();
    }
}
