using Org.BouncyCastle.Utilities.Zlib;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

// A directory length alone is insufficient: require the deflate end marker and its
// exact compressed extent even if a shorter prefix has a matching manifest/CRC.
internal sealed class BookZipInput : Stream
{
    private readonly Stream file;
    private readonly ZStream? inflater;
    private long remaining;
    private bool finished, lookahead;

    internal BookZipInput(Stream file, BookZipDirectory.Entry entry)
    {
        this.file = file;
        remaining = entry.Packed;
        file.Position = entry.DataStart;
        if (entry.Method == 8)
        {
            inflater = new ZStream { next_in = new byte[64 * 1024] };
            Check(inflater.inflateInit(true) == 0, "Cannot initialize ZIP decoder.");
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0 || finished) return 0;
        if (inflater == null)
        {
            int copy = (int)Math.Min(count, remaining);
            file.ReadExactly(buffer.AsSpan(offset, copy));
            remaining -= copy;
            return copy;
        }
        inflater.next_out = buffer;
        inflater.next_out_index = offset;
        inflater.avail_out = count;
        do
        {
            if (inflater.avail_in == 0 && remaining > 0)
            {
                int n = (int)Math.Min(remaining, inflater.next_in.Length);
                file.ReadExactly(inflater.next_in.AsSpan(0, n));
                remaining -= n;
                inflater.next_in_index = 0;
                inflater.avail_in = n;
            }
            // The raw JZlib decoder can look one byte ahead to select a short final
            // Huffman code. That sentinel must still be unused at STREAM_END.
            if (remaining == 0 && inflater.avail_in == 0 && !lookahead)
            {
                inflater.next_in[0] = 0;
                inflater.next_in_index = 0;
                inflater.avail_in = 1;
                lookahead = true;
            }
            long before = inflater.total_in;
            int status = inflater.inflate(0);
            if (status == 1)
            {
                Check(remaining == 0 && inflater.avail_in == (lookahead ? 1 : 0), "Trailing compressed data.");
                finished = true;
                break;
            }
            Check(status == 0 && (inflater.total_in != before || inflater.avail_out != count), "Invalid or incomplete Deflate stream.");
        } while (inflater.avail_out == count);
        return count - inflater.avail_out;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && inflater != null)
        {
            Array.Clear(inflater.next_in);
            inflater.inflateEnd();
        }
        base.Dispose(disposing);
    }
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
}
