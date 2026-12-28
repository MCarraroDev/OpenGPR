using static OpenGPR.Core.Bytes;

namespace OpenGPR.Core;

internal enum AtomType : uint
{
    Ftyp = 1, Moov = 2, Mdat = 4, Rvfr = 0x40, Jpeg = 0x200, Thumbnail = 0x400, Riff = 0x800, WavData = 0x1000,
    Tiff = 0x2000, Uuid = 0x4000, Cr3 = 0x8000, Other = 0x10000, OtherVideo = 0x20000
}

internal sealed class Atom(long sector, AtomType type, int offset = 0)
{
    public long Sector => sector;
    public AtomType Type => type;
    /// <summary>Position in the cluster of the four-character code, not of the box.</summary>
    public int Offset => offset;
    public bool Used { get; set; }
}

/// <summary>Finds container atoms, file signatures and camera names in one cluster.</summary>
internal sealed class AtomParser
{
    private const int MaxAtoms = 0x80;
    private static readonly string[] Patterns =
        ["Hero", "moov", "mdat", "ftyp", "free", "frea", "Cano", "Catc", "Came", "GoPr", "TSIL", "RVFR", "PMW-", "Pana", "FIRM", "uuid"];
    private static readonly byte[] Skip = BuildSkip();
    private static readonly byte[] SignatureA =
        [1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 3, 0, 0, 0, 0, 4, 0, 0, 0, 0, 0x10, 0, 0, 0, 0, 0x11, 0, 0, 0, 0, 0x12, 0, 0, 0];
    private static readonly byte[] SignatureB = [0, 0, 0, 1, 9, 0x10, 0, 0, 0, 1, 0x27, 0x4D, 0, 0x33, 0x9A, 0x64];

    private readonly int[] _names = new int[(int)CameraProfile.Uniden + 1];

    public List<Atom> Atoms { get; } = [];
    /// <summary>The cluster holds only zeros at the inspected positions.</summary>
    public bool Blank { get; private set; }

    /// <summary>How many times the scan met a text that identifies this camera.</summary>
    public int NamesFound(CameraProfile camera) => _names[(int)camera];

    public void Parse(byte[] buffer, long sector, int size)
    {
        Atoms.Clear();
        Blank = false;
        ReadOnlySpan<byte> b = buffer;
        if (Signature(b) is { } type)
        {
            Atoms.Add(new Atom(sector, type));
            return;
        }

        bool zero = true;
        for (int p = 0; p + 4 <= size;)
        {
            zero = zero && b[p] == 0;
            int skip = Skip[b[p + 3]];
            if (skip == 0)
            {
                if ("CDFGHILPRTYfmu".Contains((char)b[p]) && Candidate(b, p, sector)) return;
                skip = 1;
            }
            p += skip;
        }
        Blank = zero;
    }

    private static AtomType? Signature(ReadOnlySpan<byte> b)
    {
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF && b[3] is 0xE0 or 0xE1 or 0xDB) return b[3] == 0xE1 ? AtomType.Jpeg : AtomType.Thumbnail;
        if (b[0] == 0x0A && b[3] == 0x0A && b[2] is 0x0D or 0x0E) return AtomType.Other;
        if (b.StartsWith(SignatureA) || b.StartsWith(SignatureB)) return AtomType.OtherVideo;
        if (b.StartsWith("II*\0\b\0"u8)) return AtomType.Tiff;
        if (b.StartsWith("RIFF"u8)) return AtomType.Riff;
        for (int k = 0; k < 5; k++)
            if (BE64(b, 0x2C + 0x30 * k) == 0 || BE32(b, 0x38 + 0x30 * k) != 0) return null;
        return AtomType.WavData;
    }

    // Returns true when the rest of the cluster must not be scanned.
    private bool Candidate(ReadOnlySpan<byte> b, int p, long sector)
    {
        if (p % SectorSource.SectorSize == 4 && Is(b, p, "ftyp"u8) && b[p - 4] == 0)
        {
            bool cr3 = Is(b, p + 4, "crx "u8);
            Add(new Atom(sector, cr3 ? AtomType.Cr3 : AtomType.Ftyp, p));
            if (cr3) return true;
            if (Is(b, p + 0x1C, "frea"u8) && Is(b, p + 0x24, "tima"u8)) _names[(int)CameraProfile.Boblov]++;
        }
        else if (Is(b, p, "mdat"u8)) Add(new Atom(sector, AtomType.Mdat, p));
        else if (Is(b, p, "uuid"u8)) Add(new Atom(0, AtomType.Uuid, p));
        else if (p > 3 && Is(b, p, "moov\0"u8) && b[p - 4] == 0) Add(new Atom(sector, AtomType.Moov, p));
        else if (Is(b, p, "TSIL"u8) && Is(b, p + 7, "HOFNIMANI"u8))
        {
            Atoms.Clear();
            Atoms.Add(new Atom(sector, AtomType.WavData));
            return true;
        }
        else if (Is(b, p, "RVFR\0"u8))
        {
            if (BE32(b, p - 4) == 0x10) Add(new Atom(sector, AtomType.Rvfr, p));
        }
        else if (CameraName(b, p) is { } camera) _names[(int)camera]++;
        return false;
    }

    private static CameraProfile? CameraName(ReadOnlySpan<byte> b, int p)
    {
        if (IsIgnoreCase(b, p, "Canon "u8)) return CameraProfile.Canon;
        if (IsIgnoreCase(b, p, "Catch AVCC"u8)) return CameraProfile.ICatch;
        if (IsIgnoreCase(b, p, "LEICA SL"u8)) return CameraProfile.Hero23; // same recovery routine in gpr64
        if (Is(b, p, "GoPro Max"u8)) return CameraProfile.GoProMax;
        if (Is(b, p, "PMW-F3\""u8)) return CameraProfile.SonyPmw;
        if (IsIgnoreCase(b, p, "Panasonic"u8)) return CameraProfile.Panasonic;
        if (Is(b, p, "ILME-FX3"u8) || Is(b, p, "ILCE-7"u8)) return CameraProfile.SonyIlmeFx3;
        if (Is(b, p, "DSC-RX0\0"u8)) return CameraProfile.Sony;
        if (IsIgnoreCase(b, p, "INSTA360"u8)) return CameraProfile.Insta360;
        if (IsIgnoreCase(b, p, "Yuneec AVC"u8)) return CameraProfile.DjiHvc;
        return null;
    }

    private void Add(Atom atom)
    {
        if (Atoms.Count < MaxAtoms - 1) Atoms.Add(atom);
    }

    // For each value of a pattern's fourth byte, how far the scan can move without missing a pattern.
    private static byte[] BuildSkip()
    {
        var skip = new byte[256];
        Array.Fill(skip, (byte)4);
        foreach (string pattern in Patterns)
            for (int j = 0; j < 4; j++)
                foreach (char c in new[] { pattern[j], char.ToUpperInvariant(pattern[j]), char.ToLowerInvariant(pattern[j]) })
                    skip[c] = Math.Min(skip[c], (byte)(3 - j));
        return skip;
    }
}
