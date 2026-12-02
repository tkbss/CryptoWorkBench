using System.Buffers.Binary;
using System.Text;
using static CryptoScript.Serialization.Books.BookStorageLimits;

namespace CryptoScript.Serialization.Books;

// Validate the bounded classic ZIP directory before handing it to ZipArchive.
// The V1 writer uses seekable output, fixed ASCII names and no optional ZIP fields.
internal static class BookZipDirectory
{
    private static ushort U16(ReadOnlySpan<byte> data, int i) => BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
    private static uint U32(ReadOnlySpan<byte> data, int i) => BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
    internal sealed record Entry(string Name, uint Offset, ushort Version, ushort Flags, ushort Method, uint Crc, uint Packed, uint Size)
    {
        internal long DataStart => (long)Offset + 30 + Name.Length;
    }

    internal static Dictionary<string, Entry> Validate(Stream file, BookStorageLimits limits)
    {
        Check(file.Length is >= 22 && file.Length <= limits.ArchiveBytes, "Invalid archive length.");
        file.Position = file.Length - 22;
        Span<byte> end = stackalloc byte[22];
        file.ReadExactly(end);
        Check(U32(end, 0) == 0x06054b50 && U32(end, 4) == 0 && U16(end, 8) == 3 &&
            U16(end, 10) == 3 && U16(end, 20) == 0, "Invalid ZIP end record.");
        uint dirSize = U32(end, 12), dirStart = U32(end, 16);
        Check(dirSize <= limits.DirectoryBytes && (long)dirStart + dirSize == file.Length - 22, "Invalid ZIP directory extent.");
        var directory = new byte[dirSize];
        file.Position = dirStart;
        file.ReadExactly(directory);
        var entries = new List<Entry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        int pos = 0;
        long total = 0;
        while (pos < directory.Length)
        {
            var h = directory.AsSpan(pos);
            Check(entries.Count < 3 && h.Length >= 46 && U32(h, 0) == 0x02014b50, "Invalid ZIP directory entry.");
            int n = U16(h, 28);
            Check(n <= 14 && h.Length >= 46 + n && U16(h, 30) == 0 && U16(h, 32) == 0 && U16(h, 34) == 0,
                "Unsupported ZIP entry fields.");
            string name = Encoding.ASCII.GetString(h.Slice(46, n));
            int max = name switch
            {
                "manifest.json" => limits.ManifestBytes,
                "variables.json" => limits.GraphBytes,
                "script.cscr" => limits.SourceBytes,
                _ => throw new InvalidDataException("Unexpected ZIP entry.")
            };
            var e = new Entry(name, U32(h, 42), U16(h, 6), U16(h, 8), U16(h, 10), U32(h, 16), U32(h, 20), U32(h, 24));
            uint attributes = U32(h, 38);
            Check(names.Add(name) && e.Version <= 20 && e.Size <= max && (e.Flags & ~(e.Method == 8 || e.Size == 0 ? 0x806 : 0x800)) == 0 &&
                e.Method is 0 or 8 && (e.Method != 0 || e.Packed == e.Size) &&
                (attributes & 0x410) == 0 && ((attributes >> 28) is 0 or 8), $"Invalid ZIP entry {e.Name} size {e.Size}, compression {e.Method}, flags {e.Flags:X}, attributes {attributes:X}.");
            entries.Add(e);
            total += e.Size;
            pos += 46 + n;
        }
        Check(entries.Count == 3 && total <= limits.TotalBytes, "Invalid ZIP payload total.");
        long next = 0;
        Span<byte> local = stackalloc byte[30];
        Span<byte> nameBytes = stackalloc byte[14];
        foreach (var e in entries.OrderBy(e => e.Offset))
        {
            Check(e.Offset == next, "Gap or overlap in ZIP entries.");
            file.Position = e.Offset;
            file.ReadExactly(local);
            Check(U32(local, 0) == 0x04034b50 && U16(local, 4) == e.Version && U16(local, 6) == e.Flags && U16(local, 8) == e.Method &&
                U32(local, 14) == e.Crc && U32(local, 18) == e.Packed && U32(local, 22) == e.Size &&
                U16(local, 26) == e.Name.Length && U16(local, 28) == 0, "ZIP headers disagree.");
            var name = nameBytes[..e.Name.Length];
            file.ReadExactly(name);
            Check(Encoding.ASCII.GetString(name) == e.Name, "ZIP names disagree.");
            next = file.Position + e.Packed;
        }
        Check(next == dirStart, "Unexpected data before ZIP directory.");
        return entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
    }
}
