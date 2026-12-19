using System.Collections.Concurrent;

namespace FanoutGateway.Quotes;

/// <summary>Small bounded TTL cache driven by <see cref="TimeProvider"/> so expiry is testable.</summary>
public sealed class TtlCache<T>(int maxEntries, TimeProvider time) where T : class
{
    private readonly ConcurrentDictionary<string, (T Value, DateTimeOffset Expires)> _entries = new();

    public int Count => _entries.Count;

    public T? Get(string key) =>
        _entries.TryGetValue(key, out var e) && e.Expires > time.GetUtcNow() ? e.Value : null;

    public void Set(string key, T value, TimeSpan ttl)
    {
        if (_entries.Count >= maxEntries && !_entries.ContainsKey(key))
            Evict();
        _entries[key] = (value, time.GetUtcNow() + ttl);
    }

    // O(n log n), but runs only when full, and frees a tenth of the cache so it does not run on every insert.
    private void Evict()
    {
        var now = time.GetUtcNow();
        foreach (var (key, e) in _entries)
            if (e.Expires <= now) _entries.TryRemove(key, out _);

        var excess = _entries.Count - maxEntries * 9 / 10;
        if (excess <= 0) return;
        foreach (var pair in _entries.ToArray().OrderBy(p => p.Value.Expires).Take(excess))
            _entries.TryRemove(pair.Key, out _);
    }
}
