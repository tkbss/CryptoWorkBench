namespace CryptoScript.Serialization.Books;

// ZipArchive back-patches local headers on this seekable, private output. Check the
// resulting extent on every write, including the central directory and final record.
internal sealed class BookZipOutput(Stream file, int maximum, CancellationToken token, Action<long>? beforeWrite) : Stream
{
    public override void Write(ReadOnlySpan<byte> bytes)
    {
        if (beforeWrite != null)
        {
            using var callback = Model.InterpreterExecution.HostCallback();
            beforeWrite(file.Position);
        }
        token.ThrowIfCancellationRequested();
        BookStorageLimits.Check(file.Position <= maximum - (long)bytes.Length, "Archive exceeds budget.");
        file.Write(bytes);
    }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() => file.Flush();
    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => true;
    public override long Length => file.Length;
    public override long Position { get => file.Position; set => file.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
    public override void SetLength(long value)
    {
        BookStorageLimits.Check(value <= maximum, "Archive exceeds budget.");
        file.SetLength(value);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
