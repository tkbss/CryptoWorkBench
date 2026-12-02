namespace CryptoScript.Serialization.Books;

// Only outstanding captures retain a coordinator. Generations from an unrelated
// file (including an externally supplied high generation) cannot advance this path.
internal sealed class BookSaveTicket : IDisposable
{
    private sealed class Target { internal long Issued, Committed; internal int Active; }
    private static readonly Dictionary<string, Target> Targets = new(BookFileTarget.Comparer);
    private readonly string path;
    private readonly Target target;
    internal long Generation { get; }

    private BookSaveTicket(string path, Target target, long generation)
        => (this.path, this.target, Generation) = (path, target, generation);

    internal static BookSaveTicket Issue(string path, long predecessor)
    {
        lock (Targets)
        {
            if (!Targets.TryGetValue(path, out var target)) target = new();
            long generation = checked(Math.Max(target.Issued, predecessor) + 1);
            BookStorageLimits.Check(generation < long.MaxValue, "File generation exhausted.");
            target.Issued = generation;
            target.Active++;
            Targets[path] = target;
            return new(path, target, generation);
        }
    }

    // Both calls are made under the OS publication mutex.
    internal void CheckOrder()
    {
        if (Generation <= target.Committed) throw new IOException("Superseded ScriptBook save.");
    }
    internal void Commit() => target.Committed = Generation;

    public void Dispose()
    {
        lock (Targets)
            if (--target.Active == 0) Targets.Remove(path);
    }
}
