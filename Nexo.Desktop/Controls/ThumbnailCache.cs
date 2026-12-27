namespace Nexo.Desktop.Controls;

// UI-thread only. Dictionary enumeration is not an eviction order: an insert can
// reuse the very slot that was just removed. Keep recency separately in O(1).
internal sealed class ThumbnailCache<TKey, TValue>(int capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _items = new(capacity);
    private readonly LinkedList<(TKey Key, TValue Value)> _recent = new();

    internal bool TryGetValue(TKey key, out TValue value)
    {
        if (!_items.TryGetValue(key, out var node))
        {
            value = default!;
            return false;
        }
        if (node != _recent.Last)
        {
            _recent.Remove(node);
            _recent.AddLast(node);
        }
        value = node.Value.Value;
        return true;
    }

    internal void Remember(TKey key, TValue value)
    {
        if (_items.Remove(key, out var existing)) _recent.Remove(existing);
        if (_items.Count >= capacity && _recent.First is { } oldest)
        {
            _items.Remove(oldest.Value.Key);
            _recent.RemoveFirst();
        }
        _items.Add(key, _recent.AddLast((key, value)));
    }
}
