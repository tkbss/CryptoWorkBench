using CryptoScript.Model;
using CryptoScript.Variables;

namespace CryptoScript.Serialization.Books;

internal enum BookSaveMode { Save, SaveAs, SaveCopy }
internal sealed record BookSaveResult(BookManifest Manifest, long PeakReservationBytes);
internal enum BookFileBoundary { Captured, Validated, BeforeExchange, AfterExchange }

internal sealed class ScriptBook
{
    internal ScriptBook(ScriptBookFiles files, VariableDictionary store) { Files = files; Store = store; }
    internal ScriptBookFiles Files { get; }
    internal VariableDictionary Store { get; private set; }
    internal string Source { get; private set; } = "";
    internal long SourceRevision { get; private set; }
    internal string? Path { get; private set; }
    internal BookManifest? Saved { get; private set; }
    internal BookFingerprint? Baseline { get; private set; }
    internal bool Dirty
    {
        get { lock (Files.Sync) return Saved == null || SourceRevision != Saved.SourceRevision || Store.Revision != Saved.RuntimeRevision; }
    }
    internal void Edit(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (Files.Sync)
        {
            if (source == Source) return;
            SourceRevision = checked(SourceRevision + 1);
            Source = source;
        }
    }

    internal void Adopt(BookImage image)
    {
        Store = image.Store;
        Source = image.Source;
        SourceRevision = image.Manifest.SourceRevision;
    }

    internal void MarkSaved(string path, BookManifest manifest, BookFingerprint fingerprint)
        => (Path, Saved, Baseline) = (path, manifest, fingerprint);
}

// Core file adapter. The desktop supplies an explicit target and presents conflict choices.
// Open and Reload have separate semantics, and neither depends on a parser or runner.
internal sealed class ScriptBookFiles(BookStorageLimits limits)
{
    internal Action<long>? BeforeArchiveWrite { private get; init; }
    internal object Sync { get; } = new();
    private readonly Dictionary<string, ScriptBook> open = new(BookFileTarget.Comparer);
    internal ScriptBook Create() => new(this, new VariableDictionary());

    internal ScriptBook Open(string path, CancellationToken token = default)
    {
        path = BookFileTarget.Canonical(path);
        lock (Sync)
        {
            if (open.TryGetValue(path, out var existing)) return existing;
            var (image, disk) = Read(path, token);
            var book = new ScriptBook(this, image.Store);
            book.Adopt(image);
            book.MarkSaved(path, image.Manifest, disk);
            open.Add(path, book);
            return book;
        }
    }

    internal void Reload(ScriptBook book, bool discardChanges, CancellationToken token = default)
    {
        lock (Sync)
        {
            Verify(book);
            var path = book.Path ?? throw new InvalidOperationException("The book has no file.");
            if (book.Dirty && !discardChanges) return;
            var store = book.Store;
            var revision = store.Revision;
            var (image, disk) = Read(path, token);
            lock (InterpreterExecution.Gate)
            {
                if (store.Revision != revision) throw new IOException("Book changed during reload.");
                token.ThrowIfCancellationRequested();
                store.Retire();
                book.Adopt(image);
                book.MarkSaved(path, image.Manifest, disk);
            }
        }
    }

    private (BookImage, BookFingerprint) Read(string path, CancellationToken token)
    {
        using var reservation = new BookReservation(limits);
        using var file = BookFileTarget.OpenRead(path);
        var image = BookArchive.Read(file, limits, reservation, token);
        return (image, BookFileTarget.Fingerprint(file, image.Manifest.Generation, token));
    }

    private void Verify(ScriptBook book)
    {
        if (book.Files != this) throw new ArgumentException("Book belongs to another workspace.");
    }

    internal BookSaveResult Save(ScriptBook book, string path, BookSaveMode mode = BookSaveMode.Save,
        BookConflict? overwrite = null, CancellationToken token = default, Action<BookFileBoundary>? boundary = null)
    {
        Verify(book);
        path = BookFileTarget.Canonical(path);
        var temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, $".scriptbook-{Guid.NewGuid():N}.tmp");
        using var reservation = new BookReservation(limits);
        FileStream? staged = null;
        bool renamed = false;
        BookSaveTicket? ticket = null;
        try
        {
            VariableDictionary origin;
            string? originalPath;
            BookFingerprint? expected;
            lock (Sync)
            {
                origin = book.Store;
                originalPath = book.Path;
                bool same = BookFileTarget.Comparer.Equals(path, originalPath);
                if (mode == BookSaveMode.Save ? originalPath != null && !same : same)
                    throw new InvalidOperationException("Invalid destination for this file command.");
                if (open.TryGetValue(path, out var other) && other != book)
                    throw new IOException("Destination is associated with another open book.");
                if (overwrite != null && !BookFileTarget.Comparer.Equals(overwrite.Path, path))
                    throw new InvalidOperationException("Overwrite decision belongs to another file.");
                expected = overwrite == null ? (same ? book.Baseline : null) : overwrite.Observed;
                ticket = BookSaveTicket.Issue(path, Math.Max(expected?.Generation ?? 0, same ? book.Saved!.Generation : 0));
                using var admission = InterpreterExecution.Enter(origin);
                staged = SnapshotByteFilePublisher.CreatePrivateFile(temporary, forHandlePublication: true, readBack: true);
                if (OperatingSystem.IsMacOS()) SnapshotFilePermissions.RemoveInheritedMacAcl(staged);
                bool fork = mode != BookSaveMode.Save;
                BookArchive.Write(staged, book.Source, book.SourceRevision, origin,
                    fork ? Guid.NewGuid() : origin.BookId, fork ? Guid.NewGuid() : origin.VariableStateId,
                    ticket.Generation, limits, reservation, token, BeforeArchiveWrite);
            }

            boundary?.Invoke(BookFileBoundary.Captured);
            var image = BookArchive.Read(staged, limits, reservation, token);
            var fingerprint = BookFileTarget.Fingerprint(staged, image.Manifest.Generation, token);
            boundary?.Invoke(BookFileBoundary.Validated);
            using var publication = BookFileTarget.Lock(path, token);
            lock (Sync)
            {
                if (origin != book.Store || (open.TryGetValue(path, out var other) && other != book))
                    throw new IOException("Stale ScriptBook session.");
                bool same = BookFileTarget.Comparer.Equals(path, book.Path);
                if (!BookFileTarget.Comparer.Equals(originalPath, book.Path) && !(same && mode == BookSaveMode.Save))
                    throw new IOException("Stale ScriptBook destination.");
                ticket.CheckOrder();
                // A later capture may follow an earlier successful Save of the same session.
                if (mode == BookSaveMode.Save && same && overwrite == null) expected = book.Baseline;
                boundary?.Invoke(BookFileBoundary.BeforeExchange);
                var actual = BookFileTarget.Observe(path, limits, token);
                if (actual != expected) throw new BookConflictException(new(path, actual));
                lock (InterpreterExecution.Gate)
                {
                    origin.EnsureLive();
                    if (mode == BookSaveMode.SaveAs && (InterpreterExecution.IsBusy ||
                        book.SourceRevision != image.Manifest.SourceRevision || origin.Revision != image.Manifest.RuntimeRevision))
                        throw new IOException("Book changed during Save As.");
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            if (!FileEncryption.FilePublication.TryRenameWindows(staged, path, replace: actual != null))
                                throw new IOException("ScriptBook target already exists.");
                            renamed = true;
                        }
                        else
                        {
                            SnapshotFilePublication.Publish(temporary, path, actual == null
                                ? VariableSnapshotWriteMode.CreateNew : VariableSnapshotWriteMode.ReplaceExisting);
                            renamed = actual != null;
                        }
                        staged.Dispose();
                        boundary?.Invoke(BookFileBoundary.AfterExchange);
                    }
                    catch
                    {
                        // A lost acknowledgement can follow a successful namespace exchange.
                        staged.Dispose();
                        if (BookFileTarget.Observe(path, limits, CancellationToken.None) != fingerprint) throw;
                    }
                    ticket.Commit();
                    if (mode == BookSaveMode.SaveAs)
                    {
                        origin.Retire();
                        if (originalPath != null) open.Remove(originalPath);
                        book.Adopt(image);
                    }
                    if (mode != BookSaveMode.SaveCopy)
                    {
                        book.MarkSaved(path, image.Manifest, fingerprint);
                        open[path] = book;
                    }
                }
            }
            return new(image.Manifest, reservation.Peak);
        }
        catch (InvalidDataException error)
        {
            error.Data["PeakReservationBytes"] = reservation.Peak;
            if (staged is { CanSeek: true }) error.Data["StagedFileBytes"] = staged.Length;
            throw;
        }
        finally
        {
            ticket?.Dispose();
            staged?.Dispose();
            if (staged != null && !renamed) File.Delete(temporary);
        }
    }
}
