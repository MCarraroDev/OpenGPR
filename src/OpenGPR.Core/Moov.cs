using System.Text;
using static OpenGPR.Core.Bytes;

namespace OpenGPR.Core;

internal readonly record struct Chunk(long Offset, uint Size, bool Video);

/// <summary>
/// The parts of a moov atom that drive the recovery. The odd rules (chunk sizes taken by chunk index, single-chunk
/// tracks ignored, constant sample size ignored) are gpr64's: they decide which chunks are searched.
/// </summary>
internal sealed class Moov
{
    private const int MaxTracks = 8;

    private sealed class Track
    {
        public string Codec = "";
        public bool GoPro;
        public long[] ChunkOffsets = [];
        public uint[] SampleSizes = [];
        public bool IsVideo => Codec is "mp4v" or "jpeg" or "avc1" or "s263" or "xd5e" or "hvc1";
    }

    private readonly Track[] _tracks = Enumerable.Range(0, MaxTracks).Select(_ => new Track()).ToArray();
    private int _lastTrack, _trackCount;
    private uint _timescale, _frameDuration;

    public bool IsValid { get; private init; }
    /// <summary>Offset of the last box that was recognised: a damaged moov is repaired from there.</summary>
    public long LastBox { get; private set; }
    public List<Chunk> Chunks { get; private init; } = [];
    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public bool LowRes => Width is > 0 and <= 1024 << 16 && Height is > 0 and <= 560 << 16;
    public uint MaxTrackId { get; private set; }
    /// <summary>Seconds since 1904.</summary>
    public uint Created { get; private set; }
    public uint Modified { get; private set; }
    public int NalLengthSize { get; private set; } = 3;
    public bool UsesGoProHeaders => _tracks[0] is { Codec: "hvc1", GoPro: true };

    public uint FramesPerSecond
    {
        get
        {
            uint fps = _frameDuration == 0 ? 24 : _timescale / _frameDuration;
            return fps == 23 ? 24 : fps;
        }
    }

    public Moov(ReadOnlySpan<byte> moov)
    {
        IsValid = ParseMoov(moov);
        if (IsValid) Chunks = BuildChunks();
    }

    private ref struct Box
    {
        public string Tag;
        public long Position;
        public ReadOnlySpan<byte> Data;
    }

    // Reads the child box at `position`; false when it is malformed.
    private static bool ReadBox(ReadOnlySpan<byte> moov, long position, long end, out Box box)
    {
        box = default;
        long size = BE32(moov, position);
        if (size < 8 || position + size > end) return false;
        box.Position = position;
        box.Data = moov.Slice((int)position, (int)size);
        box.Tag = Encoding.Latin1.GetString(box.Data.Slice(4, 4)).ToLowerInvariant();
        return true;
    }

    private bool ParseMoov(ReadOnlySpan<byte> moov)
    {
        for (long p = 8; p + 8 <= moov.Length;)
        {
            if (!ReadBox(moov, p, moov.Length, out Box box)) return false;
            if (box.Tag is not ("mvhd" or "trak" or "udta" or "meta" or "free" or "iods" or "uuid") && box.Data.Length >= 0x200) return false;
            LastBox = p;
            if (box.Tag == "mvhd")
            {
                Created = BE32(box.Data, 0x0C);
                Modified = BE32(box.Data, 0x10);
                _timescale = BE32(box.Data, 0x14);
            }
            else if (box.Tag == "trak" && !ParseTrack(moov, box)) return false;
            p += box.Data.Length;
        }
        return true;
    }

    private bool ParseTrack(ReadOnlySpan<byte> moov, Box trak)
    {
        int index = 0;
        long end = trak.Position + trak.Data.Length;
        bool first = _trackCount++ == 0;
        for (long p = trak.Position + 8; p + 8 <= end;)
        {
            if (!ReadBox(moov, p, end, out Box box) || box.Tag is not ("tkhd" or "mdia" or "edts" or "tapt" or "tref" or "uuid" or "udta")) return false;
            LastBox = p;
            if (box.Tag == "tkhd")
            {
                uint id = BE32(box.Data, 0x14);
                MaxTrackId = Math.Max(MaxTrackId, id);
                index = id == 0 ? 2 : id <= MaxTracks ? (int)id - 1 : 0;
                if (first) (Width, Height) = (BE32(box.Data, 0x54), BE32(box.Data, 0x58));
            }
            else if (box.Tag == "mdia")
            {
                _lastTrack = index;
                _tracks[index].GoPro = Mentions(box.Data[8..], 0x208, "GoPro");
                if (!ParseMedia(moov, box, index)) return false;
            }
            p += box.Data.Length;
        }
        return true;
    }

    private bool ParseMedia(ReadOnlySpan<byte> moov, Box parent, int index)
    {
        long end = parent.Position + parent.Data.Length;
        for (long p = parent.Position + 8; p + 8 <= end;)
        {
            if (!ReadBox(moov, p, end, out Box box)) return false;
            bool known = parent.Tag == "mdia"
                ? box.Tag is "mdhd" or "hdlr" or "minf"
                : box.Tag is "stbl" or "vmhd" or "dinf" or "smhd" or "hdlr" or "gmhd" or "nmhd";
            if (!known) return false;
            LastBox = p;
            if (box.Tag == "minf" && !ParseMedia(moov, box, index)) return false;
            if (box.Tag == "stbl" && !ParseSampleTable(moov, box, index)) return false;
            p += box.Data.Length;
        }
        return true;
    }

    private bool ParseSampleTable(ReadOnlySpan<byte> moov, Box stbl, int index)
    {
        Track track = _tracks[index];
        long end = stbl.Position + stbl.Data.Length;
        for (long p = stbl.Position + 8; p + 8 <= end;)
        {
            if (!ReadBox(moov, p, end, out Box box)) return false;
            ReadOnlySpan<byte> d = box.Data;
            LastBox = p;
            switch (box.Tag)
            {
                case "stsd":
                    track.Codec = d.Length < 0x18 ? "" : Encoding.Latin1.GetString(d.Slice(0x14, 4)).ToLowerInvariant();
                    track.GoPro |= Mentions(d, 0x300, "GoPro") || Mentions(d, 0x300, "Ambarella");
                    NalLengthSize = track.Codec switch { "mp4v" => 3, "s263" => 2, "jpeg" or "avc1" or "xd5e" or "hvc1" or "gpmd" => 4, _ => NalLengthSize };
                    break;
                case "stco":
                    int count = Count(d, 0x0C, 4, 0x40000);
                    if (count == 1 && index != 0) count = 0;
                    track.ChunkOffsets = new long[count];
                    for (int i = 0; i < count; i++) track.ChunkOffsets[i] = BE32(d, 0x10 + 4 * i);
                    break;
                case "co64":
                    track.ChunkOffsets = new long[Count(d, 0x0C, 8, 0x80000)];
                    for (int i = 0; i < track.ChunkOffsets.Length; i++) track.ChunkOffsets[i] = BE64(d, 0x10 + 8L * i);
                    break;
                case "stsz":
                    // With a constant sample size the table is absent and the sizes stay zero.
                    track.SampleSizes = new uint[Math.Min(BE32(d, 0x10), 0x800000)];
                    for (int i = 0; i < track.SampleSizes.Length; i++) track.SampleSizes[i] = BE32(d, 0x14 + 4L * i);
                    break;
                case "stts":
                    uint entries = BE32(d, 0x0C);
                    for (long i = 0, o = 0x10; i < entries && o + 8 <= d.Length; i++, o += 8)
                        if (entries > 1 && (BE32(d, o) > 0x100000 || BE32(d, o + 4) > 0x100000)) return false;
                    if (index == 0) _frameDuration = BE32(d, 0x14);
                    break;
                case "stsc" or "stss" or "ctts" or "stso" or "sdtp" or "stps" or "cslg" or "mark" or "free":
                    break;
                default:
                    return false;
            }
            p += d.Length;
        }
        return true;
    }

    private static int Count(ReadOnlySpan<byte> box, int field, int entrySize, uint max) =>
        (int)Math.Min(Math.Min(BE32(box, field), max), Math.Max(0, box.Length - field - 4) / entrySize);

    private static bool Mentions(ReadOnlySpan<byte> data, int length, string name) =>
        Encoding.Latin1.GetString(data[..Math.Min(length, data.Length)]).Contains(name, StringComparison.OrdinalIgnoreCase);

    private List<Chunk> BuildChunks()
    {
        var chunks = new List<Chunk>();
        foreach (Track t in _tracks.Take(_lastTrack + 1))
            for (int i = 0; i < t.ChunkOffsets.Length; i++)
                if (chunks.Count == 0 || chunks[^1].Offset != t.ChunkOffsets[i])
                    chunks.Add(new Chunk(t.ChunkOffsets[i], i < t.SampleSizes.Length ? t.SampleSizes[i] : 0, t.IsVideo));

        chunks = Sort(chunks);
        AddSamples(chunks);

        var unique = new List<Chunk>(chunks.Count);
        foreach (Chunk c in Sort(chunks))
        {
            if (unique.Count > 0 && unique[^1].Offset == c.Offset && unique[^1].Video == c.Video) unique[^1] = c;
            else unique.Add(c);
        }
        return unique;

        static List<Chunk> Sort(List<Chunk> list) => list.OrderBy(c => (ulong)c.Offset).ToList();
    }

    // A video chunk with several samples needs one entry per sample. `chunks` is sorted on entry.
    private void AddSamples(List<Chunk> chunks)
    {
        int n = chunks.Count, k = 0;
        long offset = chunks.Find(c => c.Video).Offset;
        foreach (Track t in _tracks.Take(_lastTrack + 1))
        {
            if (!t.IsVideo || t.ChunkOffsets.Length >= t.SampleSizes.Length) continue;
            foreach (uint size in t.SampleSizes)
            {
                offset += size;
                while (k < n && chunks[k].Offset < offset) k++;
                int hit = k;
                if (hit < n && chunks[hit].Offset == offset && chunks[hit].Video) hit++;
                bool jump = hit < n && chunks[hit].Offset - offset < 0xF01;
                if (jump)
                {
                    // The video data ends at another track's chunk: go on from the next video chunk.
                    while (hit < n && !chunks[hit].Video) hit++;
                    if (hit == n) continue;
                    offset = chunks[hit].Offset;
                }
                chunks.Add(new Chunk(offset, size, true));
            }
        }
    }
}
