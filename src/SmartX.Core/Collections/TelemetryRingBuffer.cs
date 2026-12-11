using System.Collections;

namespace SmartX.Core.Collections;

/// <summary>
/// Fixed-capacity circular buffer holding the recent telemetry window for one device.
/// </summary>
/// <remarks>
/// A List&lt;T&gt; would grow without bound and pay an O(n) copy every time the oldest reading
/// was trimmed off the front. This allocates its array once: appends are O(1), the oldest
/// entry is overwritten when the window fills, and steady-state allocation is zero.
/// </remarks>
public sealed class TelemetryRingBuffer<T> : IReadOnlyCollection<T>
{
    private readonly T[] _items;
    private int _head;      // index of the next write slot
    private int _count;
    private long _totalWrites;

    public TelemetryRingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _items = new T[capacity];
    }

    public int Capacity => _items.Length;

    public int Count => _count;

    public bool IsFull => _count == _items.Length;

    /// <summary>Lifetime number of appends, including those that have since been overwritten.</summary>
    public long TotalWrites => _totalWrites;

    /// <summary>Indexed oldest-first, so <c>this[0]</c> is the earliest retained item.</summary>
    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);
            return _items[(Tail + index) % _items.Length];
        }
    }

    public void Add(T item)
    {
        _items[_head] = item;
        _head = (_head + 1) % _items.Length;
        if (_count < _items.Length) _count++;
        _totalWrites++;
    }

    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (var item in items) Add(item);
    }

    /// <summary>Most recently written item, or <c>false</c> if the buffer is empty.</summary>
    public bool TryPeekNewest(out T item)
    {
        if (_count == 0)
        {
            item = default!;
            return false;
        }

        item = _items[(_head - 1 + _items.Length) % _items.Length];
        return true;
    }

    /// <summary>Newest-first snapshot of at most <paramref name="max"/> items.</summary>
    public T[] SnapshotNewestFirst(int max)
    {
        var take = Math.Clamp(max, 0, _count);
        var result = new T[take];
        for (var i = 0; i < take; i++)
        {
            result[i] = _items[(_head - 1 - i + _items.Length * 2) % _items.Length];
        }
        return result;
    }

    /// <summary>Oldest-first copy of the retained window — the order charts want.</summary>
    public T[] ToArray()
    {
        var result = new T[_count];
        for (var i = 0; i < _count; i++)
        {
            result[i] = _items[(Tail + i) % _items.Length];
        }
        return result;
    }

    public void Clear()
    {
        Array.Clear(_items);
        _head = 0;
        _count = 0;
    }

    private int Tail => (_head - _count + _items.Length) % _items.Length;

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < _count; i++)
        {
            yield return _items[(Tail + i) % _items.Length];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
