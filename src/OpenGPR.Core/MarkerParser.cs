using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace OpenGPR.Core;

/// <summary>
/// Finds NAL units, GoPro "GP" headers and other frame starts in one cluster. The duplicated entries and the slots
/// written without advancing are part of gpr64's behaviour: the candidate search counts list positions.
/// </summary>
internal sealed class MarkerParser
{
    /// <summary>Extra bytes a buffer needs after the cluster, because the rules look ahead.</summary>
    public const int LookAhead = 0x10003;
    private const int Slots = 0x500;

    private readonly byte[] _tail = new byte[0x200];
    private int _n, _g;
    private long _sector;

    public Marker[] Primary { get; } = new Marker[Slots];
    public Marker[] GoPro { get; } = new Marker[Slots];
    public int GoProHeaders { get; private set; }

    public void Parse(byte[] b, long sector, int size)
    {
        Array.Clear(Primary);
        Array.Clear(GoPro);
        _n = _g = 0;
        _sector = sector;

        for (int o = 0; o < 0x38; o += 8)
            if (LE32(b, o) + 2 == LE32(b, o + 0x38) && LE32(b, o + 0x38) + 2 == LE32(b, o + 0x70))
            {
                Put(o, Marker.Telemetry, BE32(b, o + 4), 0);
                return;
            }
        if (LE32(b, 0x20) + 1 == LE32(b, 0x24) && LE32(b, 0x30) + 4 == LE32(b, 0x40)) return;

        for (int p = 0; p < size; p++)
        {
            switch (b[p])
            {
                case 0:
                    if (!ParseZero(b, p, size)) continue;
                    break;
                case 0xFF when (p & 7) == 0 && BE32(b, p) == 0xFFD8FFDB && b[p + 4] == 0:
                    Put(p, Marker.Jpeg, BE32(b, p + 4));
                    Advance();
                    break;
                case 4 when BE32(b, p) == 0x04000035:
                    Put(p, 0x50000000);
                    Advance();
                    break;
                case (byte)'G' when b[p + 1] == 'P' && BE32(b, p + 4) < 0x300000:
                    ParseGoPro(b, p);
                    break;
                // shortcut: AAC frames without a length prefix (0x21 ..) are not listed, add an AAC-LC parser if a file
                // with audio in the primary list picks different clusters than gpr64.
            }
        }
        b.AsSpan(size - _tail.Length, _tail.Length).CopyTo(_tail);
    }

    // Returns false where gpr64 skips the remaining rules for this position.
    private bool ParseZero(byte[] b, int p, int size)
    {
        uint length = BE32(b, p), id = BE32(b, p + 4);
        byte n = b[p + 3];

        if (n == 2 && BE32(b, p + 1) == 0x209 && (b[p + 5] & 0x10) != 0)
        {
            int k = 6;
            uint unit;
            do
            {
                unit = BE32(b, p + k);
                if (unit > 0x2F) break;
                k += 4 + (int)unit;
            } while (k < 0x80);
            int sps = b[p + 9];
            uint len = sps == 0x11 ? BE32(b, p + 0x36) + 0x3A : BE32(b, p + 10 + sps) + 0x0E + (uint)sps;
            if (p >= 0x10 && b[p - 0x10] == 'G' && b[p - 0x0F] == 'P') len = BE32(b, p - 0x0C);
            if (p > 8 && BE32(b, p - 4) == 0x52564944) len = BE32(b, p - 8); // "RVID"
            Primary[_n].UnitLength = (uint)k + 4 + unit;
            Put(p, Marker.AccessUnit, id, len);
            Advance();
            return false;
        }

        uint t24 = id >> 8, t16 = id >> 16;
        bool shortLength = b[p + 1] < 0x30;
        if (shortLength && (b[p + 4] & 0x9B) == 1 && IsAvcSlice(b[p + 5], t16) && BE32(b, p + 1) != 0x45055014)
        {
            Put(p, Marker.Nal, id, length + 4);
            if (p > 0xA0)
                for (int s = p - 0x9C; s <= p - 0x81; s++) // step back over the SEI in front of the slice
                    if (b[s] == 6 && b[s + 1] == 5 && b[s + 2] == 0x70 && BE32(b, s - 4) == p - s) Primary[_n].Offset = (uint)s - 4;
            Advance();
        }
        if (shortLength)
        {
            bool c1 = (t24 & 0xFDFFF0) == 0x0001D0 || t24 is 0x2601AC or 0x2601AF;
            if (c1) PutNal(p, id, length);
            if (t16 is 0x2601 or 0x0C01 or 0x0201 or 0x0001) PutNal(p, id, length);
            if (c1) PutNal(p, id, length);
            if (t24 is 0x2801AF or 0x0002D0 or 0x0201D0) PutNal(p, id, length);
        }
        if (length == 0x23 && id == 0x40010C01)
        {
            Put(p, Marker.Nal, id, length + 4);
            Advance();
        }
        if (length is > 0x100 and < 0x200 && b[p + 4] == 0x21 && b[p + 5] is 0x1A or 0x11)
        {
            Put(p + 4, 0x40000000, id, length);
            Advance();
        }
        if (id == 0xF2E1)
        {
            Put(p + 4, 0x60000080, id, length);
            Advance();
        }
        if (length < 0x100)
        {
            if ((n == 0x17 && t24 == 0x40010C) || (n == 0x10 && t16 == 0x6764))
            {
                Put(p, Marker.Nal, id, (p > 3 ? BE32(b, p - 4) : length) + 4);
                Advance();
            }
            if (n is >= 1 and <= 4 && t24 == 0 && BE32(b, p + 8) == 0)
            {
                Put(p, 0x600000F0u + n, id, 0x14);
                Advance();
                return false;
            }
            if (n is >= 5 and <= 0x2F && b[p + n + 4] == 0 && b[p + n + 5] < 0x30)
            {
                Put(p, 0x600000F0, id, n + 4u);
                Advance();
            }
        }

        if (shortLength && (b[p + 4] & 0xFB) == 0x61) ParseSliceAfterField(b, p, size, length);

        if (length is 0x1B3 or 0x1B6)
        {
            Put(p, length);
            Advance();
        }
        else if (length == 0x100)
        {
            Put(p, length);
            if (b[p + 4] < 8 && t24 > 0x200) Advance();
        }
        return true;
    }

    private static bool IsAvcSlice(byte b5, uint t16) =>
        b5 >= 0xE0 || b5 is 0x88 or 0x9A or 0x9B or 0x9E or 0x9F or 0xA8 or 0xA9 or 0xAA or 0xB8 or 0xB9 || t16 is 0x2500 or 0x0100 or 0x2100;

    // A 0x61/0x65 slice that follows a "00 00 4x 0C" field at a fixed distance, possibly in the previous cluster.
    private void ParseSliceAfterField(byte[] b, int p, int size, uint length)
    {
        byte[] w = b;
        int q = p;
        bool early = p < 0x4E;
        if (early)
        {
            w = [.. _tail, .. b.AsSpan(0, 0x200)];
            q = p + 0x200;
        }
        bool b48 = BE32(w, q - 0x4B) == 0x480C, b49 = BE32(w, q - 0x4C) == 0x490C;
        if (BE32(w, q - 0x4A) != 0x470C && !b48 && !b49) return;
        int k = b49 ? 0x4D : b48 ? 0x4C : 0x4B, offset = q - k;
        uint id = BE32(b, q + 4); // with the joined window gpr64 reads 0x200 too far
        long sector = _sector;
        if (early && offset < 0x200)
        {
            offset = size - k + p;
            sector -= size / SectorSource.SectorSize;
        }
        Put(offset, Marker.Nal, id, length + 4);
        Primary[_n].Sector = sector;
        Advance();
    }

    private void ParseGoPro(byte[] b, int p)
    {
        uint t = BE32(b, p) & 0xFFFF;
        if (t is not (1 or 2 or 3 or 0x301 or 0x400 or 0x500 or 0x600 or 0xF01 or 0x1001 or 0x1002 or 0x1003)) return;
        bool extended = t is 0x301 or 0xF01;
        GoPro[_g] = new Marker
        {
            Sector = _sector,
            Offset = (uint)(extended ? p + 0xCC : p),
            Type = t switch { 0x400 => 0x7FFFFFF0, 0x600 => 0x7F000001, 0x500 => 0x7F000002, >= 0x1001 => 0x7FFFFFFC, _ => 0x7FFFFFFF },
            Id = BE32(b, extended ? p + 0x9C : p + 0x14),
            Length = BE32(b, p + 4),
        };
        if (_g + 1 < Slots) _g++;
        GoProHeaders++;
    }

    private void PutNal(int p, uint id, uint length)
    {
        Put(p, Marker.Nal, id, length + 4);
        if (length + 4 > 0x30) Advance();
    }

    private void Put(int offset, uint type, uint id, uint length)
    {
        Put(offset, type, id);
        Primary[_n].Length = length;
    }

    private void Put(int offset, uint type, uint id)
    {
        Put(offset, type);
        Primary[_n].Id = id;
    }

    // Fields that a rule does not set keep what an earlier rule left in the slot.
    private void Put(int offset, uint type)
    {
        ref Marker m = ref Primary[_n];
        m.Sector = _sector;
        m.Offset = (uint)offset;
        m.Type = type;
    }

    private void Advance()
    {
        if (_n + 1 < Slots) _n++;
    }

    private static uint BE32(byte[] b, int o) => BinaryPrimitives.ReverseEndianness(LE32(b, o));
    private static uint LE32(byte[] b, int o) => MemoryMarshal.Read<uint>(b.AsSpan(o, 4));
}
