using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CryptoScript.Variables;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

internal sealed record BookManifest(int FormatVersion, int GraphVersion, Guid BookId, Guid VariableStateId,
    long Generation, long SourceRevision, long RuntimeRevision, PayloadDigest Script, PayloadDigest Variables);

internal sealed record BookImage(string Source, VariableDictionary Store, BookManifest Manifest);

internal static class BookArchive
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Write(FileStream output, string source, long sourceRevision, VariableDictionary store,
        Guid book, Guid state, long generation, BookStorageLimits limits, BookReservation reservation, CancellationToken token,
        Action<long>? beforeWrite = null)
    {
        Check(source.Length <= limits.SourceUnits && Utf8.GetByteCount(source) <= limits.SourceBytes, "Source exceeds budget.");
        using var bounded = new BookZipOutput(output, limits.ArchiveBytes, token, beforeWrite);
        using (var zip = new ZipArchive(bounded, ZipArchiveMode.Create, leaveOpen: true))
        {
            long remaining = limits.TotalBytes;
            PayloadDigest Entry(string name, int limit, Action<Stream> write)
            {
                using var raw = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                using var measured = new BookPayloadStream(raw, Math.Min(limit, remaining), token);
                write(measured);
                var digest = measured.Finish();
                remaining -= digest.Length;
                return digest;
            }
            var script = Entry("script.cscr", limits.SourceBytes, s => s.Write(Utf8.GetBytes(source)));
            var graph = Entry("variables.json", limits.GraphBytes, s => BookGraphCodec.Write(s, store, limits, reservation, token));
            var manifest = new BookManifest(1, 1, book, state, generation, sourceRevision, store.Revision, script, graph);
            Entry("manifest.json", limits.ManifestBytes, s => JsonSerializer.Serialize(s, manifest, BookGraphCodec.Json));
        }
        Check(output.Length <= limits.ArchiveBytes, "Archive exceeds budget.");
        output.Flush(true);
    }

    internal static long? InspectGeneration(FileStream file, BookStorageLimits limits, CancellationToken token)
    {
        // A conflicting external file can be arbitrary text or damaged. Its byte
        // fingerprint still identifies the exact version the owner may overwrite.
        try
        {
            var entry = BookZipDirectory.Validate(file, limits)["manifest.json"];
            using var raw = new BookZipInput(file, entry);
            using var measured = new BookPayloadStream(raw, entry.Size, token);
            var m = JsonSerializer.Deserialize<BookManifest>(measured, BookGraphCodec.Json);
            return m is { FormatVersion: 1, GraphVersion: 1, Generation: > 0 and < long.MaxValue } &&
                measured.Length == entry.Size && measured.Crc == entry.Crc ? m.Generation : null;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException) { return null; }
    }

    internal static BookImage Read(FileStream file, BookStorageLimits limits, BookReservation reservation, CancellationToken token)
    {
        var directory = BookZipDirectory.Validate(file, limits);
        T Entry<T>(string name, PayloadDigest? expected, Func<BookPayloadStream, T> read)
        {
            var entry = directory[name];
            using var raw = new BookZipInput(file, entry);
            using var measured = new BookPayloadStream(raw, entry.Size, token);
            var result = read(measured);
            Check(measured.ReadByte() == -1 && measured.Length == entry.Size && measured.Crc == entry.Crc,
                "ZIP payload length or CRC mismatch.");
            var digest = measured.Finish();
            Check(expected == null || expected == digest, "ScriptBook payload fingerprint mismatch.");
            return result;
        }
        var manifest = Entry("manifest.json", null, s => JsonSerializer.Deserialize<BookManifest>(s, BookGraphCodec.Json))
            ?? throw new InvalidDataException("Missing ScriptBook manifest.");
        Check(manifest.FormatVersion == 1 && manifest.GraphVersion == 1 && manifest.BookId != Guid.Empty &&
            manifest.VariableStateId != Guid.Empty && manifest.Generation is > 0 and < long.MaxValue &&
            manifest.SourceRevision is >= 0 and < long.MaxValue && manifest.RuntimeRevision is >= 0 and < long.MaxValue &&
            manifest.Script.Length == directory["script.cscr"].Size &&
            manifest.Variables.Length == directory["variables.json"].Size, "Invalid ScriptBook manifest.");
        var source = Entry("script.cscr", manifest.Script, s =>
        {
            var bytes = new byte[manifest.Script.Length];
            s.ReadExactly(bytes);
            Check(Utf8.GetCharCount(bytes) <= limits.SourceUnits, "Editor source exceeds budget.");
            return Utf8.GetString(bytes);
        });
        var roots = Entry("variables.json", manifest.Variables, s => BookGraphCodec.Read(s, limits, reservation, token));
        token.ThrowIfCancellationRequested();
        return new(source, VariableDictionary.RestoreBook(manifest.BookId, manifest.VariableStateId,
            manifest.RuntimeRevision, roots), manifest);
    }
}
