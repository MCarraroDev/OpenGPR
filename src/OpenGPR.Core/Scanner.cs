using System.Numerics;
using System.Runtime.InteropServices;
using static OpenGPR.Core.Bytes;

namespace OpenGPR.Core;

/// <summary>Stage 1: reads the source once, cluster by cluster, and lists its markers and atoms.</summary>
internal sealed class Scanner(SectorSource source, JobOptions options)
{
    private const int SectorSize = SectorSource.SectorSize, MaxBlankClusters = 0x3000;
    private const long PartialImageLimit = 0x80000000;

    private readonly MarkerParser _markers = new();
    private readonly AtomParser _atomParser = new();
    private readonly uint[] _recentHashes = new uint[0x20000];
    private int _hashIndex, _misalignedFtyp, _blank;

    public MarkerList Primary { get; } = new();
    public MarkerList GoPro { get; } = new();
    public List<Atom> Atoms { get; } = [];
    public List<long> DuplicateSectors { get; } = [];
    public ScanCounters Counters { get; } = new();

    public int ClusterSectors { get; private set; } = 0x40;
    public long Origin { get; private set; }
    public int ClusterBytes => ClusterSectors * SectorSize;
    public long Capacity { get; private set; }
    public bool HasGoProMaxName => _atomParser.NamesFound(CameraProfile.GoProMax) > 0;

    public void ReadGeometry()
    {
        DetectFileSystem();
        if (options.SourceIsImageFile && int.TryParse(Path.GetExtension(options.SourcePath).TrimStart('.'), out int suffix))
            ClusterSectors = suffix switch { 10 => 0x10, 20 => 0x20, 40 => 0x40, 80 => 0x80, 100 => 0x100, 200 => 0x200, 400 => 0x400, _ => ClusterSectors };
        ClusterSectors = MenuNumber(options.ClusterSize) ?? ClusterSectors;
        Origin = MenuNumber(options.ClusterStart) ?? Origin;
        if (ClusterSectors is < 1 or > 0x800) throw new ArgumentException($"Invalid cluster size: {options.ClusterSize}");

        Capacity = source.SectorCount;
        if (MenuNumber(options.ChipCapacity) is { } gigabytes)
        {
            long[] sectors = [0xEE8000, 0x1DCF000, 0x3B9E000, 0x7740000, 0xEE78000, 0x1DCF0000, 0x3B9E0000, 0x773C0000, 0xEE780000];
            int i = BitOperations.Log2((uint)gigabytes) - 3;
            if (i < 0 || i >= sectors.Length) throw new ArgumentException($"Invalid chip capacity: {options.ChipCapacity}");
            Capacity = Math.Min(Capacity, sectors[i]);
        }
        Counters.ClusterSizeSectors = ClusterSectors;
        Counters.ClusterStartSector = (int)Origin;
    }

    // Menu entries start with a decimal number ("16 0x10", "8GB", "10%"); "Auto" and "All" have none.
    private static int? MenuNumber(string text)
    {
        string digits = new(text.Trim().TakeWhile(char.IsAsciiDigit).ToArray());
        if (int.TryParse(digits, out int value)) return value;
        return text.Trim().ToUpperInvariant() is "" or "AUTO" or "ALL" ? null : throw new ArgumentException("Invalid option: " + text);
    }

    private void DetectFileSystem()
    {
        byte[] boot = ReadSector(0);
        long partition = LE32(boot, 0x1C6);
        if (boot[0x1C2] is 0x0B or 0x0C)
        {
            boot = ReadSector(partition);
            if (IsIgnoreCase(boot, 0x52, "FAT32"u8))
            {
                Counters.Fat32 = true;
                ClusterSectors = boot[0x0D] is 0x20 or 0x40 or 0x80 ? boot[0x0D] : 0x40;
                long firstCluster = (boot[0x0E] | boot[0x0F] << 8) + (long)LE32(boot, 0x24) * boot[0x10] + partition;
                Origin = firstCluster % ClusterSectors;
            }
        }
        long lba = IsIgnoreCase(boot, 3, "EXFAT"u8) ? 0 : partition;
        if (BE16(boot, 0x1FE) != 0x55AA) lba = 0x8000;
        boot = ReadSector(lba);
        if (!IsIgnoreCase(boot, 3, "EXFAT"u8)) return;
        Counters.Exfat = true;
        int sectors = 1 << (boot[0x6D] & 31);
        ClusterSectors = sectors is >= 4 and <= 0x800 ? sectors : 0x400;
    }

    private byte[] ReadSector(long sector)
    {
        var b = new byte[SectorSize];
        source.Read(b, sector, 1);
        return b;
    }

    /// <param name="copies">Raw copies of what is scanned: the partial image first, then optionally the full one.</param>
    public void Run(Stream partialImage, Stream? fullImage, Action<long> progress, CancellationToken ct)
    {
        int size = ClusterBytes;
        byte[] current = new byte[size + MarkerParser.LookAhead], following = new byte[size + MarkerParser.LookAhead];
        long sector = Origin;
        source.Read(current, sector, ClusterSectors);
        long next = sector + ClusterSectors;
        if (MenuNumber(options.ReadStart) is { } percent) next += ClusterSectors * (Capacity / ClusterSectors / 10) * (percent / 10);

        // The last cluster is read but never examined, as in gpr64.
        for (int i = 1; next < Capacity; i++, next += ClusterSectors)
        {
            _markers.Parse(current, sector, size);
            var cluster = current.AsSpan(0, size);
            if (partialImage.Position + size < PartialImageLimit) partialImage.Write(cluster);
            fullImage?.Write(cluster);
            bool duplicate = next > 0x7FFFF && IsDuplicate(cluster);
            if (duplicate) DuplicateSectors.Add(sector);
            _atomParser.Parse(current, sector, size);
            source.Read(following, next, ClusterSectors + 1);

            sector = next;
            AddMarkers(duplicate, sector);
            if (AddAtoms()) next = Origin;
            (current, following) = (following, current);
            if (i % 100 == 0) progress(sector);
            if (ct.IsCancellationRequested || (options.StopOnBlank && _blank > MaxBlankClusters)) break;
        }
        Counters.DuplicateClusters = DuplicateSectors.Count;
        Counters.SectorNumber = sector;
    }

    // `nextSector` is the cluster just read: gpr64 uses it, not the examined one, for a duplicate without markers.
    private void AddMarkers(bool duplicate, long nextSector)
    {
        Marker[] a = _markers.Primary;
        if (duplicate)
        {
            if (a[0].Sector == 0) a[0].Sector = nextSector;
            a[0].Flags |= Marker.Duplicate;
        }
        // An empty sector ends the list, so markers of a cluster at sector 0 are lost: gpr64 does the same.
        if (a[0].Type != Marker.Telemetry) AddUntilEmpty(a, Primary);
        AddUntilEmpty(_markers.GoPro, GoPro);
    }

    private static void AddUntilEmpty(Marker[] from, MarkerList to)
    {
        foreach (ref readonly Marker m in from.AsSpan())
        {
            if (m.Sector == 0) break;
            to.Add(m);
        }
    }

    // Returns true when the grid was moved and the scan must restart.
    private bool AddAtoms()
    {
        if (_atomParser.Blank) _blank++;
        if (_atomParser.Atoms.Count == 0) return false;
        _blank = 0;
        foreach (Atom a in _atomParser.Atoms)
        {
            Atoms.Add(a);
            if (a.Type == AtomType.Ftyp)
            {
                Counters.Ftyp++;
                bool automatic = MenuNumber(options.ClusterStart) == null;
                if (a.Offset > 4 && ++_misalignedFtyp == 4 && Counters.Ftyp == 4 && automatic && (byte)a.Offset == 4)
                {
                    Origin = a.Offset / SectorSize;
                    Counters.ClusterStartSector = (int)Origin;
                    Counters.Ftyp = Counters.Mdat = Counters.Jpg = 0;
                    Primary.Clear();
                    Atoms.Clear();
                    return true;
                }
            }
            else if (a.Type == AtomType.Moov) Counters.Moov++;
            else if (a.Type == AtomType.Mdat) Counters.Mdat++;
            else if (a.Type is AtomType.Jpeg or AtomType.Thumbnail or AtomType.Cr3) Counters.Jpg++;
        }
        return false;
    }

    // gpr64 compares CRC-32 values; only equality matters, so the hardware CRC-32C does the same job.
    private bool IsDuplicate(ReadOnlySpan<byte> cluster)
    {
        if (!cluster.ContainsAnyExcept((byte)0)) return false;
        uint hash = 0;
        foreach (ulong w in MemoryMarshal.Cast<byte, ulong>(cluster)) hash = BitOperations.Crc32C(hash, w);

        int i = _hashIndex;
        _recentHashes[i] = hash;
        if (i > 0 && hash == _recentHashes[i - 1]) return false;
        _hashIndex = (i + 1) % _recentHashes.Length;
        return _recentHashes.AsSpan(0, i).Contains(hash) || _recentHashes.AsSpan(i + 1).Contains(hash);
    }

    /// <summary>The camera family the content points to; Auto when it cannot be told.</summary>
    public CameraProfile DetectCamera()
    {
        int Names(CameraProfile c) => _atomParser.NamesFound(c);
        if (Names(CameraProfile.Boblov) >= 3) return CameraProfile.Boblov;
        if (Names(CameraProfile.ICatch) > 0) return CameraProfile.ICatch;
        if (Names(CameraProfile.Hero23) > 0) return CameraProfile.Hero23;
        if (Names(CameraProfile.Panasonic) > 0) return CameraProfile.Panasonic;
        if (Names(CameraProfile.Canon) > 3 || (Names(CameraProfile.Canon) > 1 && Atoms.Count < 10)) return CameraProfile.Canon;
        if (Names(CameraProfile.SonyPmw) > 3) return CameraProfile.SonyPmw;
        if (Names(CameraProfile.SonyIlmeFx3) > 3) return CameraProfile.SonyIlmeFx3;
        if (Names(CameraProfile.Insta360) > 3) return CameraProfile.Insta360;
        if (Atoms.Count(a => a.Type == AtomType.Rvfr) > 4) return CameraProfile.Hero;
        if (HasGoProHeaders) return CameraProfile.Hero4;

        int nal = 0, units = 0, mpegRuns = 0, n = Primary.Count;
        for (int i = 0; i < n; i++)
        {
            if (Primary.At(i).Type == Marker.Nal) nal++;
            if (Primary.At(i).Type == Marker.AccessUnit) units++;
            if (Primary.At(i).Type == 0x1B3 && Primary.At(i + 1).Type == 0x1B6 && Primary.At(i + 2).Type == 0x1B6 && Primary.At(i + 3).Type == 0x1B6) mpegRuns++;
        }
        int AfterFtyp(AtomType t) => Atoms.Zip(Atoms.Skip(1)).Count(x => x.First.Type == AtomType.Ftyp && x.Second.Type == t && x.Second.Offset < 0x100);
        int mdat = AfterFtyp(AtomType.Mdat), moov = AfterFtyp(AtomType.Moov), uuid = AfterFtyp(AtomType.Uuid);

        if (nal > n * 2L / 3 || Names(CameraProfile.DjiHvc) > 4) return CameraProfile.DjiHvc;
        if (mpegRuns > 0x80) return CameraProfile.Nokia;
        if (mdat < moov) return CameraProfile.Hero23;
        if (mdat > moov) return CameraProfile.Hero4;
        if (uuid >= 3 || Names(CameraProfile.Sony) > 0) return CameraProfile.Sony;
        if (nal > n / 2) return CameraProfile.DjiHvc;
        if (units > n / 2) return CameraProfile.DjiAvc;
        return uuid == 0 ? CameraProfile.Auto : CameraProfile.Sony;
    }

    public bool HasGoProHeaders => _markers.GoProHeaders > 0x80;
}
