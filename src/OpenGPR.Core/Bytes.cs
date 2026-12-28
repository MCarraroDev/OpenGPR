using System.Buffers.Binary;
using System.Text;

namespace OpenGPR.Core;

/// <summary>Big-endian reads that return zero outside the buffer: offsets come from damaged files.</summary>
internal static class Bytes
{
    public static ReadOnlySpan<byte> JpegEnd => [0xFF, 0xD9];

    public static ushort BE16(ReadOnlySpan<byte> b, long o) => Fits(b, o, 2) ? BinaryPrimitives.ReadUInt16BigEndian(b[(int)o..]) : (ushort)0;
    public static uint BE24(ReadOnlySpan<byte> b, long o) => Fits(b, o, 3) ? (uint)(b[(int)o] << 16 | b[(int)o + 1] << 8 | b[(int)o + 2]) : 0;
    public static uint BE32(ReadOnlySpan<byte> b, long o) => Fits(b, o, 4) ? BinaryPrimitives.ReadUInt32BigEndian(b[(int)o..]) : 0;
    public static long BE64(ReadOnlySpan<byte> b, long o) => Fits(b, o, 8) ? BinaryPrimitives.ReadInt64BigEndian(b[(int)o..]) : 0;
    public static uint LE32(ReadOnlySpan<byte> b, long o) => Fits(b, o, 4) ? BinaryPrimitives.ReadUInt32LittleEndian(b[(int)o..]) : 0;

    public static bool Is(ReadOnlySpan<byte> b, long o, ReadOnlySpan<byte> text) =>
        Fits(b, o, text.Length) && b.Slice((int)o, text.Length).SequenceEqual(text);

    public static bool IsIgnoreCase(ReadOnlySpan<byte> b, long o, ReadOnlySpan<byte> text) =>
        Fits(b, o, text.Length) && Ascii.EqualsIgnoreCase(b.Slice((int)o, text.Length), text);

    private static bool Fits(ReadOnlySpan<byte> b, long o, int n) => o >= 0 && o <= b.Length - n;
}
