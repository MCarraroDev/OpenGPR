using System.Collections;
using System.Text;
using static OpenGPR.Core.Bytes;

namespace OpenGPR.Core;

/// <summary>Stages 2 to 5 for GoPro Hero 4-11 / Max: photos, then a file per ftyp atom, then its video data.</summary>
internal sealed partial class Reconstructor(
    SectorSource source, Scanner scan, JobLog log, string outputDirectory, Action<string> trace, Action<string, int> status, CancellationToken ct)
{
    private const long MaxMoovSize = 0x10000000, MaxChunkSize = 0xC00000, SmallMoovOffset = 0x2000;

    private readonly int _size = scan.ClusterBytes, _sectors = scan.ClusterSectors;
    private readonly byte[] _buffer = new byte[scan.ClusterBytes];
    private readonly BitArray _usedClusters = new((int)Math.Min(scan.Capacity / scan.ClusterSectors + 1, int.MaxValue));
    private int _videoNumber, _photoNumber;
    private int _gap; // clusters between the last two chunks, kept from one chunk to the next

    public List<OutputFile> Files { get; } = [];
    public List<string> Problems { get; } = [];

    public void Run()
    {
        trace("Start of recover_hero4black()");
        SavePhotosAndAudio();

        trace("Stage 3 recover_hero4black()");
        var duplicates = new HashSet<long>();
        for (int i = 0; i < scan.Primary.Count; i++)
            if ((scan.Primary.At(i).Flags & Marker.Duplicate) != 0) duplicates.Add(scan.Primary.At(i).Sector);
        var videos = new List<OutputFile>();
        foreach (Atom ftyp in scan.Atoms.Where(a => a.Type == AtomType.Ftyp && !duplicates.Contains(a.Sector)))
        {
            if (ct.IsCancellationRequested) break;
            Guard(() =>
            {
                if (CreateFile(ftyp) is not { } file) return;
                log.Append(file.Record);
                videos.Add(file);
                Files.Add(file);
            });
        }
        // A verified file takes its clusters away from the following ones, so the order matters.
        foreach (OutputFile file in videos.OrderBy(f => !f.Record.LowRes))
        {
            if (ct.IsCancellationRequested) break;
            Guard(() => RecoverData(file));
        }
        trace("End of recover_hero4black()");
    }

    // A file that cannot be written (locked, disk full) must not stop the others.
    private void Guard(Action recoverFile)
    {
        try { recoverFile(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problems.Add(e.Message);
            trace(e.Message);
        }
    }

    // ---- stage 3: ftyp and moov ----

    // Returns null when the file cannot be recovered. Only without any matching moov is the output deleted, as in the classic tool.
    private OutputFile? CreateFile(Atom ftyp)
    {
        trace("Start stage 3 Hero 4/5/6/7/8, create frame");
        string path = Path.Combine(outputDirectory, $"recover_{_videoNumber++}.mp4");
        status("Stage 3 of 5 : Extract ftyp and moov : " + path, 0);
        var file = new OutputFile(path, ftyp.Sector, new FileMap(_sectors, scan.Origin));

        using (var output = new HashedFile(path, create: true))
        {
            CopyCluster(output, file, ftyp.Sector, 0);
            trace("stage 3 -2");
            if (!ReadHeader(file)) return null;
            uint tag = (uint)((file.MoovOffset + 4) % _size);
            var candidates = scan.Atoms.Where(a => a.Type == AtomType.Moov && a.Offset == tag).ToList();
            if (candidates.Count > 0)
            {
                long sector = candidates.Count == 1 ? candidates[0].Sector : ChooseMoov(candidates, ftyp.Sector);
                if (sector < 0) return null;
                trace("stage 3 -3");
                return CopyMoov(output, file, sector, tag) ? file : null;
            }
        }
        File.Delete(path);
        _videoNumber--;
        return null;
    }

    // The first cluster, already in the buffer, gives the size of mdat and so the position of moov.
    private bool ReadHeader(OutputFile file)
    {
        long p = BE32(_buffer, 0), uuid = 0;
        if (p > 0x50) return false;
        if (Is(_buffer, p + 4, "uuid"u8)) p += uuid = BE32(_buffer, p);
        if (Is(_buffer, p + 4, "wide"u8)) p += uuid + BE32(_buffer, p); // counts uuid twice, as gpr64 does
        if (Is(_buffer, p + 4, "free"u8)) p += BE32(_buffer, p);
        if (!Is(_buffer, p + 4, "mdat"u8)) return false;
        file.MdatSize = BE32(_buffer, p);
        if (file.MdatSize == 1) file.MdatSize = BE64(_buffer, p + 8);
        file.MoovOffset = p + file.MdatSize;
        // A size from random data must not create a huge file.
        return file.MdatSize >= 0 && file.MoovOffset <= scan.Capacity * SectorSource.SectorSize;
    }

    // Several moov atoms share the wanted offset: the right one lists the first access units found after ftyp.
    // HEVC files have no access unit markers, so gpr64 gives up on them here and so does OpenGPR.
    private long ChooseMoov(List<Atom> candidates, long ftypSector)
    {
        int first = 0;
        while (first < scan.Primary.Count && scan.Primary.At(first).Sector != ftypSector) first++;
        if (first == scan.Primary.Count) return -1;
        var units = new List<Marker>();
        for (int i = first; i < scan.Primary.Count && i < first + 0x400 && units.Count < 16; i++)
            if (scan.Primary.At(i).Type == Marker.AccessUnit) units.Add(scan.Primary.At(i));
        if (units.Count == 0) return -1;

        var head = new byte[4 * _size];
        foreach (Atom candidate in candidates)
        {
            Array.Clear(head);
            source.Read(head, candidate.Sector, 4 * _sectors);
            long stsz = head.AsSpan().IndexOf("stsz"u8), stco = head.AsSpan().IndexOf("stco"u8);
            if (stsz < 0 || stco < 0 || units[0].Offset != BE32(head, stco + 0x0C)) continue;
            if (units.Count > 1 && BE32(head, stsz + 0x10) == units[0].UnitLength && BE32(head, stsz + 0x14) == units[1].UnitLength) return candidate.Sector;
            for (int i = 1; i <= units.Count; i++)
            {
                uint wanted = (uint)(BE32(head, stco + 0x0C + 4 * i) % _size);
                for (int k = 1; k < 0x200; k++)
                {
                    ref readonly Marker m = ref scan.Primary.At(first + k);
                    if (m.Type == Marker.AccessUnit && ((m.Id - 0x09100000) & 0xFFBFFFFF) == 0 && m.Offset == wanted) return candidate.Sector;
                }
            }
        }
        return -1;
    }

    private bool CopyMoov(HashedFile output, OutputFile file, long sector, uint tag)
    {
        // Provisional: stage 5 replaces the entries it writes.
        if (_size < file.MoovOffset) file.Map.Set(file.Record.StartSector + _sectors, _size, (file.MoovOffset - _size) / _size);

        long position = file.MoovOffset - file.MoovOffset % _size;
        CopyCluster(output, file, sector, position);
        file.Record.MoovSector = sector;
        if (!Is(_buffer, tag, "moov"u8)) return false;
        file.MoovSize = tag < 4 ? 0x4000 : BE32(_buffer, tag - 4);
        trace($"moov_len : 0x{file.MoovSize:x}");
        if (file.MoovSize > MaxMoovSize) return false;

        int jpegClusters = 0; // > 0 while a photo interrupts the moov
        for (long copied = _size - tag - 4; copied < file.MoovSize && sector < scan.Capacity;)
        {
            sector += _sectors;
            source.Read(_buffer, sector, _sectors);
            if (_buffer[0] == 0xFF && _buffer[1] == 0xD8) jpegClusters = 1;
            if (jpegClusters > 0)
            {
                bool ends = _buffer.AsSpan().IndexOf(JpegEnd) >= 0 || jpegClusters >= 0x11;
                jpegClusters = ends ? 0 : jpegClusters + 1;
                continue;
            }
            position += _size;
            output.WriteAt(position, _buffer);
            file.Map.Set(sector, position);
            copied += _size;
        }

        Moov moov = ReadMoov(output, file);
        if (!moov.IsValid) moov = RepairMoov(output, file, moov);
        output.SetLength(file.MoovOffset + file.MoovSize);
        output.FinishHash().CopyTo(file.Record.Md5);
        output.Dispose();

        LogRecord r = file.Record;
        r.SetFragments(file.Map.ToFragments());
        if (!moov.IsValid) return true; // logged anyway, without verification
        (r.LowRes, r.Width, r.Height, r.Frames) = (moov.LowRes, moov.Width, moov.Height, moov.FramesPerSecond);
        if (r.LowRes) file.ChangeExtension(".lrv");
        return true;
    }

    private Moov ReadMoov(HashedFile output, OutputFile file)
    {
        var data = new byte[file.MoovSize];
        output.ReadAt(file.MoovOffset, data);
        var moov = new Moov(data);
        if (moov.IsValid) trace("parse OK");
        return moov;
    }

    // A moov split in two parts fails at some box. Its continuation is the cluster with a known tag where the next box must start.
    private Moov RepairMoov(HashedFile output, OutputFile file, Moov moov)
    {
        long previous = 0;
        for (int round = 0; round < 10 && !moov.IsValid && moov.LastBox != previous; round++)
        {
            previous = moov.LastBox;
            long box = file.MoovOffset + moov.LastBox;
            var size = new byte[4];
            output.ReadAt(box, size);
            long next = box + BE32(size, 0);
            if (next >= file.MoovOffset + file.MoovSize) break;
            long found = FindBox(file.Record.MoovSector, next);
            if (found == 0) break;

            long firstCluster = (box + _size - 1) / _size, missing = (next + _size - 1) / _size - firstCluster;
            if (missing > 0)
            {
                long sector = found - (missing - 1) * _sectors;
                for (long i = 0; i < file.MoovSize / _size + missing; i++, sector += _sectors)
                    CopyCluster(output, file, sector, (firstCluster + i) * _size);
            }
            moov = ReadMoov(output, file);
        }
        return moov;
    }

    // Returns the sector of the first cluster with a box tag at the offset of `position`, or 0.
    private long FindBox(long nearSector, long position)
    {
        long sector = Math.Max(nearSector - 0x1000, scan.Origin);
        for (int i = 0; i <= 0x30000 && sector < scan.Capacity; i++, sector += _sectors)
        {
            source.Read(_buffer, sector, _sectors);
            if (BoxTags.Contains(BE32(_buffer, position % _size + 4))) return sector;
        }
        return 0;
    }

    private static readonly HashSet<uint> BoxTags =
        ("skip smhd stbl stco stsc stsd stss stsz cmov cmvd co64 ctts dcom edts elst mvhd moov mdat mdhd mdia esds free gmhd iods junk " +
         "pict pnot rdrf rmcd rmcs rmda rmdr rmqu rmra rmvc trak tkhd udta uuid vmhd wide ftyp")
        .Split(' ').Select(t => BE32(Encoding.ASCII.GetBytes(t), 0)).ToHashSet();

    // ---- stages 4 and 5: video data ----

    private void RecoverData(OutputFile file)
    {
        LogRecord r = file.Record;
        string title = r.LowRes ? "Stage 4 of 5 : Recover low res video : " : "Stage 5 of 5 : Recover high res video : ";
        status(title + file.Path, 0);
        Moov moov;
        bool ok;
        // The final MD5 covers only what this stage writes: gpr64 starts a new hash when it reopens the file.
        using (var output = new HashedFile(file.Path, create: false))
        {
            moov = ReadMoov(output, file);
            if (moov.IsValid)
            {
                if (r.LowRes) CopyWindows(output, file, moov);
                else CopyChunks(output, file, moov, percent => status(title + file.Path, percent));
            }
            ok = moov.IsValid && (r.LowRes || Verify(output, moov));
            FindPosition(output, r);
            output.FinishHash().CopyTo(r.Md5);
        }
        r.SetFragments(file.Map.ToFragments());
        r.Verify = ok ? 1u : 2u;
        scan.Counters.Videos++;
        if (ok)
        {
            r.Status = 1;
            r.Created = FromMacTime(moov.Created);
            r.Modified = FromMacTime(moov.Modified);
            file.SetFileDates();
            MarkUsed(file);
            if (!r.LowRes && moov.MaxTrackId > 5 && scan.HasGoProMaxName) file.ChangeExtension(".360");
        }
        log.Update(r);
    }

    private void CopyChunks(HashedFile output, OutputFile file, Moov moov, Action<int> progress)
    {
        List<Chunk> chunks = moov.Chunks;
        var search = new CandidateSearch(moov.UsesGoProHeaders ? scan.GoPro : scan.Primary, moov.UsesGoProHeaders ? 16u : 0);
        _gap = 1;

        // gpr64 first copies the second or third video chunk as a trial; the bytes are rewritten later but stay in the MD5.
        int trial = IsVideo(chunks, 0) ? 1 : 0;
        for (trial++; trial < chunks.Count && !IsVideo(chunks, trial); trial++) { }
        for (trial++; trial < chunks.Count && !IsVideo(chunks, trial); trial++) { }
        long near = CopyChunk(output, file, chunks, trial, file.Record.StartSector, search);
        if (near >= 2 * _sectors) near -= 2 * _sectors;

        for (int i = 0, shown = 0; i < chunks.Count; i++)
        {
            if (ct.IsCancellationRequested || chunks[i].Offset > file.MoovOffset) break;
            long next = i + 1 < chunks.Count ? chunks[i + 1].Offset : 0;
            if (IsVideo(chunks, i) && (uint)(next - chunks[i].Offset) > 0x180)
            {
                long start = CopyChunk(output, file, chunks, i, near, search);
                if (start != 0) near = start;
            }
            int percent = (int)(i * 100L / chunks.Count);
            if (percent != shown) progress(shown = percent);
        }
    }

    private static bool IsVideo(List<Chunk> chunks, int i) => i < chunks.Count && chunks[i] is { Video: true, Size: not 0 };

    // Returns the sector chosen for the chunk, or 0.
    private long CopyChunk(HashedFile output, OutputFile file, List<Chunk> chunks, int index, long near, CandidateSearch search)
    {
        if (index + 1 >= chunks.Count) return 0;
        long offset = chunks[index].Offset, length = chunks[index + 1].Offset - offset;
        int marker = FindChunk(chunks, index, near, search);
        if (marker < 0 || length > MaxChunkSize) return 0;

        // Up to the next video chunk; its distance is remembered for a chunk whose end is not known.
        int following = index + 1;
        while (following < chunks.Count && following - index <= 9 && !IsVideo(chunks, following)) following++;
        long firstCluster = offset / _size, lastCluster = (following < chunks.Count ? chunks[following].Offset : 0) / _size;
        int gap = lastCluster < firstCluster ? _gap + 0x80 : _gap = (int)(lastCluster - firstCluster);

        long start = search.SectorOf(marker), sector = start, position = firstCluster * _size;
        source.Read(_buffer, sector, _sectors);
        // The first cluster is trusted even if another file uses it. Cluster 0 comes from stage 3.
        if (position != 0) Write(output, file, sector, position);
        sector += _sectors;
        position += _size;
        file.Record.Size = position;

        // Five clusters too many: the next chunk overwrites them, but they are part of the MD5.
        for (int written = 0, zeros = 0; written < gap + 5;)
        {
            if (file.MoovOffset > SmallMoovOffset && (position + _size >= file.MoovOffset || position >= file.MoovSize + file.MdatSize)) break;
            if (IsUsed(sector))
            {
                sector += _sectors;
                continue;
            }
            if (source.Read(_buffer, sector, _sectors) == 0) return 0;
            if (_buffer[0] == 0xFF && _buffer[1] == 0xD8 && _buffer[2] == 0xFF && _buffer[3] is 0xE0 or 0xE1)
            {
                sector = SkipPhoto(sector + _sectors);
                continue;
            }
            if (IsForeign(_buffer))
            {
                sector += _sectors;
                continue;
            }
            if (!_buffer.AsSpan(0, _size / 8).ContainsAnyExcept((byte)0))
            {
                sector += _sectors;
                if (++zeros > 0x4000) break;
                continue;
            }
            Write(output, file, sector, position);
            sector += _sectors;
            position += _size;
            file.Record.Size = position;
            written++;
        }
        return start;
    }

    private int FindChunk(List<Chunk> chunks, int index, long near, CandidateSearch search)
    {
        uint OffsetInCluster(int i) => (uint)(chunks[i].Offset % _size);
        // Offsets of the next two video chunks, 0 when they are too far.
        uint next = 0, second = 0;
        int i = index + 1;
        for (; i < chunks.Count && i - index <= 0x2F; i++)
            if (IsVideo(chunks, i))
            {
                next = OffsetInCluster(i);
                break;
            }
        for (i++; i < chunks.Count && i - index < 0x60; i++)
            if (IsVideo(chunks, i))
            {
                second = OffsetInCluster(i);
                break;
            }

        uint offset = OffsetInCluster(index), length = (uint)(chunks[index + 1].Offset - chunks[index].Offset);
        int marker = search.Find((offset, next, second), near, length, includeUsed: false);
        if (marker < 0) marker = search.Find((offset, next, second), near, length, includeUsed: true);
        return marker < 0 ? search.FindNearest(offset, length, near) : marker;
    }

    // Clusters that start another file or hold telemetry.
    private static bool IsForeign(byte[] b) =>
        Is(b, 4, "ftyp"u8) || Is(b, 4, "avc1"u8) || (b[0] == 0x85 && b[1] == 2 && b[0x60] == 0x85 && b[0x61] == 2);

    // The buffer holds the first cluster of a photo and `sector` follows it. Without an end in 8 clusters nothing is skipped.
    private long SkipPhoto(long sector)
    {
        for (int k = 0; k < 8; k++)
        {
            if (_buffer.AsSpan().IndexOf(JpegEnd) >= 0) return sector + (long)k * _sectors;
            source.Read(_buffer, sector + (long)k * _sectors, _sectors);
        }
        return sector;
    }

    // Stage 4: a low resolution file is copied in windows of 512 KiB, each found from its first three samples.
    private void CopyWindows(HashedFile output, OutputFile file, Moov moov)
    {
        const int Window = 0x80000, WindowSectors = Window / SectorSource.SectorSize;
        List<Chunk> chunks = moov.Chunks;
        var search = new CandidateSearch(moov.UsesGoProHeaders ? scan.GoPro : scan.Primary, moov.UsesGoProHeaders ? 16u : 0);
        long position = 0, windows = (file.MdatSize + Window - 1) / Window;
        int i = 0;
        for (long w = 0; w < windows && !ct.IsCancellationRequested; w++)
        {
            var offsets = new List<long>();
            for (; i < chunks.Count && offsets.Count <= 0x7E; i++)
            {
                if (!chunks[i].Video || chunks[i].Offset < w * Window) continue;
                if (chunks[i].Offset > (w + 1) * Window)
                {
                    i = Math.Max(i - 1, 0);
                    break;
                }
                offsets.Add(chunks[i].Offset);
            }
            while (offsets.Count < 3) offsets.Add(0);
            uint InCluster(int k) => (uint)(offsets[k] % _size);
            int marker = search.Find((InCluster(0), InCluster(1), InCluster(2)), file.Record.StartSector, 7, includeUsed: false);
            if (marker < 0) continue;

            long sector = search.SectorOf(marker), back = (offsets[0] / _size - position / _size) * _sectors;
            if (back > 0 && back <= sector) sector -= back;
            for (int done = 0; done < WindowSectors; done += _sectors, sector += _sectors)
            {
                if (file.MoovOffset > SmallMoovOffset && file.MoovSize + file.MdatSize <= position) break;
                CopyCluster(output, file, sector, position);
                file.Record.Size = position += _size;
            }
        }
    }

    // ---- verification and metadata ----

    // For HEVC files only the "GP" header before each sample is checked, so a verified file can still have wrong clusters.
    private static bool Verify(HashedFile output, Moov moov)
    {
        List<Chunk> chunks = moov.Chunks;
        int errors = 0, limit = chunks.Count / 40;
        long length = output.Length;
        var d = new byte[0x20];
        for (int i = 0; i + 7 < chunks.Count; i++)
        {
            long offset = chunks[i].Offset;
            if (!chunks[i].Video) continue;
            if (offset >= 16)
            {
                if (length < offset) continue;
                output.ReadAt(offset - 16, d);
            }
            byte type = d[20];
            if ((d[0] == 'G' && d[1] == 'P') || type == 6) continue;
            uint nal = BE32(d, 16) >> (8 * (4 - moov.NalLengthSize));
            long distance = chunks[i + 1].Offset - offset;
            if (nal == (uint)(distance - 4) || nal == (uint)(distance - 0xF04)) continue;
            if (d[16] == 0 && BE32(d, 17) == 0x209) continue;
            if ((ulong)(distance - nal - 4) <= 0xC07) continue;
            if (d[16] == 0)
            {
                if (type == 1 && errors > 0) errors--;
                if (type is 0x25 or 1 || BE16(d, 20) is 0x2601 or 0x0001 or 0x0201 or 0x0C01) continue;
            }
            if (nal is 2 or 0x20 or 0x24 or 0x28 or 0x2C) continue;
            if (++errors > limit) return false;
        }
        return true;
    }

    // The first GPS5 entry with samples, within the first 32 MiB.
    private static void FindPosition(HashedFile output, LogRecord record)
    {
        var block = new byte[0x20000];
        for (int i = 0; i < 0x100; i++)
        {
            int read = output.ReadAt((long)i * block.Length, block);
            for (int p = 0; ;)
            {
                int hit = block.AsSpan(p, read - p).IndexOf("GPS5"u8);
                if (hit < 0) break;
                p += hit;
                if (p + 16 <= read && block[p + 7] != 0)
                {
                    record.Latitude = Degrees((int)BE32(block, p + 8)) + (block[p + 8] >= 0x80 ? " S" : " N");
                    record.Longitude = Degrees((int)BE32(block, p + 12)) + (block[p + 12] >= 0x80 ? " W" : " E");
                    return;
                }
                p += 4;
            }
            if (read < block.Length) return;
        }

        static string Degrees(int v)
        {
            uint a = v < 0 ? (uint)~v : (uint)v, degrees = a / 10000000, seconds = (a - degrees * 10000000) * 36 / 100000;
            return $"{degrees:00}:{seconds / 60:00}:{seconds % 60:00}";
        }
    }

    private static long FromMacTime(uint seconds)
    {
        var date = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
        return (date.Year < 1980 ? date.AddYears(1980 - date.Year) : date).ToFileTimeUtc();
    }

    // ---- clusters ----

    private void CopyCluster(HashedFile output, OutputFile file, long sector, long position)
    {
        source.Read(_buffer, sector, _sectors);
        Write(output, file, sector, position);
    }

    private void Write(HashedFile output, OutputFile file, long sector, long position)
    {
        output.WriteAt(position, _buffer);
        file.Map.Set(sector, position);
    }

    private bool IsUsed(long sector) => sector / _sectors is var c && c < _usedClusters.Length && _usedClusters[(int)c];

    private void MarkUsed(OutputFile file)
    {
        MarkClusters(file);
        var sectors = file.Map.Sectors.ToHashSet();
        scan.Primary.MarkUsed(sectors);
        scan.GoPro.MarkUsed(sectors);
        foreach (Atom a in scan.Atoms)
            if (sectors.Contains(a.Sector)) a.Used = true;
    }

    private void MarkClusters(OutputFile file)
    {
        foreach (long sector in file.Map.Sectors)
            if (sector / _sectors is var c && c < _usedClusters.Length) _usedClusters[(int)c] = true;
    }
}
