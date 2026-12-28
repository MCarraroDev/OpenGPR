namespace OpenGPR.Core;

internal struct Marker
{
    public const uint Nal = 0x60000000, AccessUnit = 2, Jpeg = 0x70000000, Telemetry = 0x50000001;
    public const uint Used = 2, Duplicate = 4;

    /// <summary>First sector of the scanned cluster; zero marks an empty entry.</summary>
    public long Sector;
    public uint Offset, Type;
    /// <summary>Four identifying bytes, big-endian.</summary>
    public uint Id;
    public uint Length, Flags;
    /// <summary>Access units only: length of the unit's header chain.</summary>
    public uint UnitLength;
}

/// <summary>Markers in scan order. Reads past the end return an empty marker, as the search windows expect.</summary>
internal sealed class MarkerList
{
    private static readonly Marker Empty;
    private Marker[] _items = new Marker[0x1000];
    private long[] _maxSector = [];

    public int Count { get; private set; }

    public ref readonly Marker At(int i) => ref i < Count ? ref _items[i] : ref Empty;

    public void Add(in Marker m)
    {
        if (Count == _items.Length) Array.Resize(ref _items, (int)Math.Min(Count * 2L, Array.MaxLength));
        _items[Count++] = m;
    }

    public void Clear() => Count = 0;

    public void MarkUsed(HashSet<long> sectors)
    {
        for (int i = 0; i < Count; i++)
            if (sectors.Contains(_items[i].Sector)) _items[i].Flags |= Marker.Used;
    }

    /// <summary>Index of the first marker with Sector >= sector. The running maximum allows a binary search on a list that is only almost sorted.</summary>
    public int FirstFrom(long sector)
    {
        if (_maxSector.Length != Count)
        {
            _maxSector = new long[Count];
            long max = 0;
            for (int i = 0; i < Count; i++) _maxSector[i] = max = Math.Max(max, _items[i].Sector);
        }
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_maxSector[mid] < sector) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}
