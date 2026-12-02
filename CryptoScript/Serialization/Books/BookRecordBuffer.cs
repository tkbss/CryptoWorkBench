using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

// Stream one JSON record at a time to the private archive. The writer can request
// more scratch than it commits. Only bytes passed to Advance belong to the record.
internal sealed class BookRecordBuffer(Stream output, int maximum) : IBufferWriter<byte>, IDisposable
{
    // Fits a quoted 48 KiB Base64 share segment or a worst-case escaped text segment.
    private readonly byte[] bytes = ArrayPool<byte>.Shared.Rent(128 * 1024);
    private int length;
    private bool needsSeparator;
    public void Advance(int count)
    {
        Check(count >= 0 && count <= bytes.Length && count <= maximum - length, "Graph record exceeds budget.");
        if (count == 0) return;
        if (needsSeparator)
        {
            output.WriteByte((byte)',');
            needsSeparator = false;
        }
        output.Write(bytes.AsSpan(0, count));
        length += count;
    }
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Check(sizeHint >= 0 && sizeHint <= bytes.Length, "JSON encoder segment exceeds scratch capacity.");
        return bytes;
    }
    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    internal void EndRecord()
    {
        length = 0;
        needsSeparator = true;
    }
    public void Dispose() => ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
}

// System.Text.Json normally substitutes malformed UTF-16 on write. Metadata must
// survive exactly, including strings supplied by mutable runtime declarations.
internal sealed class BookStringConverter : JsonConverter<string>
{
    private static readonly UTF8Encoding Strict = new(false, true);
    public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.GetString() ?? throw new JsonException();
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        _ = Strict.GetByteCount(value);
        // Segment the token, preserving the serializer's escaping and any split
        // surrogate pair. Encoder scratch stays bounded even for very long values.
        const int segmentChars = 2048;
        var remaining = value.AsSpan();
        while (remaining.Length > segmentChars)
        {
            writer.WriteStringValueSegment(remaining[..segmentChars], isFinalSegment: false);
            remaining = remaining[segmentChars..];
        }
        writer.WriteStringValueSegment(remaining, isFinalSegment: true);
    }
}
