using System.Security.Cryptography;

namespace OpenGPR.Core;

/// <summary>Output file whose MD5 covers the bytes in the order they are written, rewrites included.</summary>
internal sealed class HashedFile(string path, bool create) : IDisposable
{
    private readonly FileStream _file = new(path, create ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

    public long Length => _file.Length;

    public void WriteAt(long position, ReadOnlySpan<byte> data)
    {
        _file.Position = position;
        _file.Write(data);
        _md5.AppendData(data);
    }

    public int ReadAt(long position, Span<byte> target)
    {
        _file.Position = position;
        return _file.ReadAtLeast(target, target.Length, throwOnEndOfStream: false);
    }

    public void SetLength(long length) => _file.SetLength(length);

    public byte[] FinishHash() => _md5.GetHashAndReset();

    public void Dispose()
    {
        _file.Dispose();
        _md5.Dispose();
    }
}
