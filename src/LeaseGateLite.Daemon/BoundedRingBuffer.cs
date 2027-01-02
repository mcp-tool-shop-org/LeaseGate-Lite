namespace LeaseGateLite.Daemon;

/// <summary>
/// Fixed-capacity circular buffer with O(1) append/eviction and O(k) tail slicing (no front-shift allocations).
/// </summary>
internal sealed class BoundedRingBuffer<T>
{
    private readonly T[] _items;
    private int _start;
    private int _count;

    public BoundedRingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _items = new T[capacity];
    }

    public int Count => _count;

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _items[(_start + index) % _items.Length];
        }
    }

    public T Last => this[_count - 1];

    public void Add(T item)
    {
        if (_count == _items.Length)
        {
            _items[_start] = item;
            _start = (_start + 1) % _items.Length;
        }
        else
        {
            _items[(_start + _count) % _items.Length] = item;
            _count++;
        }
    }

    public List<T> CopyLast(int maxCount)
    {
        if (_count == 0 || maxCount <= 0)
        {
            return new List<T>();
        }

        var take = Math.Min(maxCount, _count);
        var result = new List<T>(take);
        var first = _count - take;
        for (var i = 0; i < take; i++)
        {
            result.Add(this[first + i]);
        }

        return result;
    }

    public List<TOut> CopyLast<TOut>(int maxCount, Func<T, TOut> selector)
    {
        if (_count == 0 || maxCount <= 0)
        {
            return new List<TOut>();
        }

        var take = Math.Min(maxCount, _count);
        var result = new List<TOut>(take);
        var first = _count - take;
        for (var i = 0; i < take; i++)
        {
            result.Add(selector(this[first + i]));
        }

        return result;
    }

    public List<T> CopyWhereGreaterThan(long minExclusive, int maxCount, Func<T, long> keySelector)
    {
        if (_count == 0 || maxCount <= 0)
        {
            return new List<T>();
        }

        if (keySelector(this[_count - 1]) <= minExclusive)
        {
            return new List<T>();
        }

        // Binary search for the first element whose monotonically increasing key > minExclusive.
        var lo = 0;
        var hi = _count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (keySelector(this[mid]) <= minExclusive)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var available = _count - lo;
        if (available <= 0)
        {
            return new List<T>();
        }

        var take = Math.Min(available, maxCount);
        var result = new List<T>(take);
        for (var i = 0; i < take; i++)
        {
            result.Add(this[lo + i]);
        }

        return result;
    }
}
