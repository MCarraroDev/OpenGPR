using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenGPR.Core;

/// <summary>Read-only sector access to an image file or to a drive (\.\X:).</summary>
internal sealed partial class SectorSource : IDisposable
{
    // shortcut: 512-byte sectors only, read the size from the device when a 4Kn card has to be supported.
    public const int SectorSize = 512;
    private const uint IoctlDiskGetLengthInfo = 0x7405C;

    private readonly SafeFileHandle _handle;

    public long SectorCount { get; }

    public SectorSource(string path, bool isImage)
    {
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, isImage ? FileShare.Read : FileShare.ReadWrite);
        try
        {
            long length;
            if (isImage) length = RandomAccess.GetLength(_handle);
            else if (!DeviceIoControl(_handle, IoctlDiskGetLengthInfo, 0, 0, out length, sizeof(long), out _, 0)) throw new Win32Exception();
            SectorCount = length / SectorSize;
        }
        catch
        {
            _handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Returns the bytes read. As in gpr64 the first 8 bytes are cleared first and an unreadable sector keeps
    /// the previous content of the buffer: the recovered bytes depend on it.
    /// </summary>
    public int Read(byte[] buffer, long sector, int count)
    {
        buffer.AsSpan(0, 8).Clear();
        if (sector < 0) return 0;
        int bytes = (int)Math.Clamp(SectorCount - sector, 0, count) * SectorSize;
        try
        {
            if (ReadExactly(buffer.AsSpan(0, bytes), sector)) return bytes;
        }
        catch (IOException) { }

        int good = 0;
        for (int o = 0; o < bytes; o += SectorSize)
        {
            try
            {
                if (ReadExactly(buffer.AsSpan(o, SectorSize), sector + o / SectorSize)) good += SectorSize;
            }
            catch (IOException) { }
        }
        return good;
    }

    private bool ReadExactly(Span<byte> target, long sector)
    {
        for (long offset = sector * SectorSize; target.Length > 0;)
        {
            int n = RandomAccess.Read(_handle, target, offset);
            if (n == 0) return false;
            target = target[n..];
            offset += n;
        }
        return true;
    }

    public void Dispose() => _handle.Dispose();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, nint input, int inputSize,
        out long output, int outputSize, out int returned, nint overlapped);
}
