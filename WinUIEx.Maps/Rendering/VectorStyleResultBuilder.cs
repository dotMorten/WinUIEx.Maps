using System.Buffers;

namespace WinUIEx.Maps.Rendering;

// Only the temporary builder is pooled. Published arrays remain immutable and may
// outlive the tile cache while a cancelled geometry worker finishes.
internal sealed class VectorStyleResultBuilder<T>(int expectedCount = 0) : IDisposable
{
    private static readonly ArrayPool<T> Pool = ArrayPool<T>.Create(1024, 2);
    private T[] _items = expectedCount == 0 ? [] : new T[expectedCount];
    private bool _pooled;
    private int _count;

    internal int Count => _count;
    internal Span<T> Items => _items.AsSpan(0, _count);

    internal void Add(T item)
    {
        if (_count == _items.Length)
            EnsureCapacity(_count + 1);
        _items[_count++] = item;
    }

    internal void EnsureCapacity(int capacity)
    {
        if (_items.Length >= capacity)
            return;
        T[] replacement = Pool.Rent(Math.Max(capacity, Math.Max(16, checked(_count * 2))));
        Items.CopyTo(replacement);
        if (_pooled)
            Pool.Return(_items, clearArray: true);
        _items = replacement;
        _pooled = true;
    }

    internal void RemoveAt(int index)
    {
        Items[(index + 1)..].CopyTo(Items[index..]);
        _items[--_count] = default!;
    }

    internal T[] ToArray()
    {
        // Fractional zoom usually changes paint or dimensions, not the number of items.
        if (_pooled || _items.Length != _count)
            return Items.ToArray();
        T[] result = _items;
        _items = [];
        _count = 0;
        return result;
    }

    public void Dispose()
    {
        if (_pooled)
            Pool.Return(_items, clearArray: true);
        _items = [];
        _pooled = false;
        _count = 0;
    }
}
