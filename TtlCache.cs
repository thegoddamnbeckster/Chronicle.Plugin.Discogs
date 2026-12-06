using System.Collections.Concurrent;

namespace Chronicle.Plugin.Discogs;

/// <summary>A small time-limited cache: an album's tracks all ask for the same record, so it is fetched once.</summary>
internal sealed class TtlCache<T>(TimeSpan lifetime, int capacity = 200)
{
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, T Value)> _items = new(StringComparer.Ordinal);

    public bool TryGet(string key, out T value)
    {
        if (_items.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < lifetime) { value = hit.Value; return true; }
        value = default!;
        return false;
    }

    public void Set(string key, T value)
    {
        if (_items.Count >= capacity) _items.Clear();
        _items[key] = (DateTimeOffset.UtcNow, value);
    }

    public int Count => _items.Count;
}
