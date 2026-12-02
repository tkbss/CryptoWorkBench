using System.Buffers;
using System.Text.Json;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

// Only one array element is resident. TryParseValue handles UTF-8, escaping and nested
// delimiters, including when the input stream splits a token across multiple reads.
internal sealed class GraphRecordReader(Stream input, BookStorageLimits limits, CancellationToken token) : IDisposable
{
    private readonly byte[] buffer = ArrayPool<byte>.Shared.Rent(limits.RecordBytes);
    private int start, end;
    private bool opened, finished, eof;
    internal long Remaining => input is BookPayloadStream payload ? payload.Remaining + end - start : long.MaxValue;
    internal int LastLength { get; private set; }

    private bool Fill()
    {
        if (eof) return false;
        if (start != 0)
        {
            Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
            end -= start;
            start = 0;
        }
        Check(end < limits.RecordBytes, "Graph record exceeds the transaction profile.");
        int read = input.Read(buffer, end, limits.RecordBytes - end);
        end += read;
        eof = read == 0;
        return !eof;
    }

    private int Peek()
    {
        while (true)
        {
            if (start == end && !Fill()) return -1;
            byte b = buffer[start];
            if (b is not (9 or 10 or 13 or 32)) return b;
            start++;
        }
    }

    private bool BeginRecord()
    {
        token.ThrowIfCancellationRequested();
        if (finished) return false;
        if (!opened)
        {
            Check(Peek() == '[', "Expected graph array.");
            start++;
            opened = true;
        }
        else if (Peek() != ']')
        {
            Check(Peek() == ',', "Missing graph separator.");
            start++;
            Check(Peek() != ']', "Trailing graph separator.");
        }
        if (Peek() == ']')
        {
            start++;
            Check(Peek() == -1, "Trailing graph data.");
            finished = true;
            return false;
        }
        return true;
    }

    internal void ReadShareChunk(Span<byte> destination)
    {
        int encoded = checked(4 * ((destination.Length + 2) / 3));
        Check(BeginRecord() && Peek() == '"', "Missing share segment.");
        Check(encoded + 2 <= limits.RecordBytes, "Share segment exceeds record budget.");
        while (end - start < encoded + 2) Check(Fill(), "Truncated share segment.");
        var bytes = buffer.AsSpan(start + 1, encoded);
        Check(buffer[start + encoded + 1] == '"' &&
            System.Buffers.Text.Base64.DecodeFromUtf8(bytes, destination, out int consumed, out int written)
                == OperationStatus.Done && consumed == encoded && written == destination.Length, "Invalid share segment.");
        start += encoded + 2;
    }

    internal JsonDocument? Next()
    {
        if (!BeginRecord()) return null;
        Check(limits.Depth >= 2, "Graph depth exceeds budget.");
        while (true)
        {
            var reader = new Utf8JsonReader(buffer.AsSpan(start, end - start), eof,
                new JsonReaderState(new JsonReaderOptions { MaxDepth = limits.Depth - 1 }));
            if (JsonDocument.TryParseValue(ref reader, out var document))
            {
                LastLength = checked((int)reader.BytesConsumed);
                start += LastLength;
                return document;
            }
            Check(Fill(), "Incomplete graph record.");
        }
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
}
