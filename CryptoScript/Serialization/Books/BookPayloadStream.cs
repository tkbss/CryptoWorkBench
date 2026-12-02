using System.Security.Cryptography;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

internal sealed record PayloadDigest(long Length, string Sha256);

internal sealed class BookPayloadStream(Stream stream, long limit, CancellationToken token) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long count;
    private uint crc = uint.MaxValue;
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++) c = (c >> 1) ^ ((c & 1) == 0 ? 0 : 0xedb88320u);
            table[i] = c;
        }
        return table;
    }

    private void Account(ReadOnlySpan<byte> bytes)
    {
        token.ThrowIfCancellationRequested();
        Check(bytes.Length <= limit - count, "ScriptBook payload exceeds its budget.");
        count += bytes.Length;
        hash.AppendData(bytes);
        foreach (byte b in bytes) crc = Table[(byte)(crc ^ b)] ^ (crc >> 8);
    }

    internal PayloadDigest Finish() => new(count, Convert.ToHexString(hash.GetHashAndReset()));
    internal uint Crc => ~crc;
    internal long Remaining => limit - count;
    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = stream.Read(buffer, offset, count);
        Account(buffer.AsSpan(offset, n));
        return n;
    }
    public override int Read(Span<byte> buffer)
    {
        int n = stream.Read(buffer);
        Account(buffer[..n]);
        return n;
    }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> bytes) { Account(bytes); stream.Write(bytes); }
    public override void Flush() => stream.Flush();
    protected override void Dispose(bool disposing) { if (disposing) hash.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => stream.CanRead;
    public override bool CanWrite => stream.CanWrite;
    public override bool CanSeek => false;
    public override long Length => count;
    public override long Position { get => count; set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
