using System.Buffers.Binary;
using System.Text;

namespace OpenGPR.Core;

/// <summary>One 0x9428-byte log record; the properties read and write the raw bytes.</summary>
internal sealed class LogRecord(byte[] data)
{
    private const int Starts = 0x1F8, Lengths = 0x31F8, Clusters = 0x49F8, Counts = 0x79F8;

    public LogRecord() : this(new byte[LogStore.RecordSize]) => SetU32(0, LogStore.RecordSize);

    public byte[] Data => data;

    public int Index { get => (int)U32(8); set => SetU32(8, (uint)value); }
    public string FullPath { get => GetText(data, 0x0C, 0x144); set => SetText(data, 0x0C, 0x144, value); }
    public long Size { get => I64(0x150); set => SetI64(0x150, value); }
    public long StartSector { get => I64(0x160); set => SetI64(0x160, value); }
    public uint Status { get => U32(0x168); set => SetU32(0x168, value); }
    public string Extension { get => GetText(data, 0x188, 16); set => SetText(data, 0x188, 16, value); }
    public int FragmentCount { get => (int)U32(0x1AC); set => SetU32(0x1AC, (uint)value); }
    public uint Verify { get => U32(0x1B4); set => SetU32(0x1B4, value); }
    public long Created { get => I64(0x1B8); set => SetI64(0x1B8, value); }
    public long Modified { get => I64(0x1C0); set => SetI64(0x1C0, value); }
    public long Accessed { set => SetI64(0x1C8, value); }
    public long LoggedAt { set => SetI64(0x1D8, value); }
    public Span<byte> Md5 => data.AsSpan(0x1E0, 16);
    public long MoovSector { get => U32(0x1F0); set => SetU32(0x1F0, (uint)value); }
    public bool LowRes { get => U32(0x9200) != 0; set => SetU32(0x9200, value ? 1u : 0u); }
    /// <summary>Width and height are 16.16 fixed point.</summary>
    public uint Width { get => U32(0x9204); set => SetU32(0x9204, value); }
    public uint Height { get => U32(0x9208); set => SetU32(0x9208, value); }
    /// <summary>Whole frames per second, although gpr64 labels the column "Frame".</summary>
    public uint Frames { get => U32(0x920C); set => SetU32(0x920C, value); }
    public string Latitude { get => GetText(data, 0x9210, 16); set => SetText(data, 0x9210, 16, value); }
    public string Longitude { get => GetText(data, 0x9220, 16); set => SetText(data, 0x9220, 16, value); }

    public FragmentInfo GetFragment(int i) => new()
    {
        StartSector = I64(Starts + 8 * i), LengthSectors = (int)U32(Lengths + 4 * i),
        StartCluster = I64(Clusters + 8 * i), ClusterCount = (int)U32(Counts + 4 * i),
    };

    public void SetFragments(IReadOnlyList<FragmentInfo> fragments)
    {
        data.AsSpan(Starts, 0x91F8 - Starts).Clear();
        FragmentCount = fragments.Count;
        for (int i = 0; i < fragments.Count; i++)
        {
            SetI64(Starts + 8 * i, fragments[i].StartSector);
            SetU32(Lengths + 4 * i, (uint)fragments[i].LengthSectors);
            SetI64(Clusters + 8 * i, fragments[i].StartCluster);
            SetU32(Counts + 4 * i, (uint)fragments[i].ClusterCount);
        }
    }

    /// <summary>The map, up to the first empty entry: the fragment count can be larger in other tools' logs.</summary>
    public List<FragmentInfo> Fragments =>
        Enumerable.Range(0, LogStore.MaxFragments).Select(GetFragment).TakeWhile(f => f.LengthSectors != 0).ToList();

    public RecoveredFileInfo ToInfo() => new()
    {
        Name = Path.GetFileName(FullPath), OutputPath = FullPath, Size = Size, Fragments = FragmentCount,
        StartSector = StartSector, Status = (int)Status, Verify = (int)Verify,
        Width = (int)(Width >> 16), Height = (int)(Height >> 16), Frames = (int)Frames, LowRes = LowRes ? 1 : 0,
        Created = ToDate(Created), Modified = ToDate(Modified), Md5Hex = Convert.ToHexString(Md5),
        Latitude = ToDegrees(Latitude), Longitude = ToDegrees(Longitude), Map = Fragments,
    };

    /// <summary>Log dates are local times stored in a FILETIME, so no time zone conversion applies.</summary>
    public static DateTime? ToDate(long fileTime) =>
        fileTime >> 32 is > 0 and < 0x24C85A5F // DateTime.MaxValue: corrupt records must not throw
            ? DateTime.SpecifyKind(DateTime.FromFileTimeUtc(fileTime), DateTimeKind.Unspecified) : null;

    public static long Now() => new DateTime(DateTime.Now.Ticks, DateTimeKind.Utc).ToFileTimeUtc();

    // "45:12:30 N" is degrees, minutes, seconds.
    private static double? ToDegrees(string text)
    {
        string[] p = text.Split(':', ' ');
        if (p.Length != 4 || !int.TryParse(p[0], out int d) || !int.TryParse(p[1], out int m) || !int.TryParse(p[2], out int s)) return null;
        double value = d + m / 60.0 + s / 3600.0;
        return p[3] is "S" or "W" ? -value : value;
    }

    public static string GetText(byte[] b, int offset, int length)
    {
        var s = b.AsSpan(offset, length);
        int end = s.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? s : s[..end]);
    }

    public static void SetText(byte[] b, int offset, int length, string text)
    {
        var s = b.AsSpan(offset, length);
        s.Clear();
        Encoding.Latin1.GetBytes(text.AsSpan(0, Math.Min(text.Length, length - 1)), s);
    }

    private uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o));
    private long I64(int o) => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(o));
    private void SetU32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(o), v);
    private void SetI64(int o, long v) => BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(o), v);
}
