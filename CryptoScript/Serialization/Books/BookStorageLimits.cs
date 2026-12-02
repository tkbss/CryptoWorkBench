namespace CryptoScript.Serialization.Books;

// Internal qualification profile. Desktop/public limits require the owner's measurements decision.
internal sealed record BookStorageLimits(
    int SourceUnits = 262144, int SourceBytes = 1 << 20, int ManifestBytes = 16 << 10,
    int GraphBytes = 128 << 20, int TotalBytes = 130 << 20, int ArchiveBytes = 132 << 20,
    int Objects = 65536, int Depth = 64, int DirectoryBytes = 16 << 10,
    int RecordBytes = 1 << 20, long TransactionBytes = 256L << 20)
{
    internal static void Check(bool condition, string error)
    {
        if (!condition) throw new InvalidDataException(error);
    }
}

// Charges retained decoded storage until the validated graph is handed to its new owner.
// A fixed working reservation covers bounded JSON, UTF-8, codec and compression scratch.
internal sealed class BookReservation : IDisposable
{
    private static readonly object Sync = new();
    private static long outstanding;
    private static readonly HashSet<BookReservation> Active = new();
    private static long ceiling = long.MaxValue;
    private long held;
    internal long Peak { get; private set; }
    private readonly BookStorageLimits limits;

    internal BookReservation(BookStorageLimits limits)
    {
        this.limits = limits;
        lock (Sync)
        {
            long working = checked(16L * limits.RecordBytes + 4L * limits.SourceBytes + limits.ManifestBytes);
            CheckCapacity(working, Math.Min(ceiling, limits.TransactionBytes));
            Active.Add(this);
            ceiling = Math.Min(ceiling, limits.TransactionBytes);
            Charge(working);
        }
    }

    private static void CheckCapacity(long bytes, long cap) =>
        BookStorageLimits.Check(bytes >= 0 && bytes <= cap - outstanding, "ScriptBook transaction memory budget exceeded.");

    internal void Charge(long bytes)
    {
        lock (Sync)
        {
            CheckCapacity(bytes, ceiling);
            outstanding += bytes;
            held += bytes;
            Peak = Math.Max(Peak, held);
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (!Active.Remove(this)) return;
            outstanding -= held;
            held = 0;
            ceiling = Active.Count == 0 ? long.MaxValue : Active.Min(r => r.limits.TransactionBytes);
        }
    }
}
