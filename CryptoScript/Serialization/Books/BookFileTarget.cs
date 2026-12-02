using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CryptoScript.Variables;
using Microsoft.Win32.SafeHandles;

namespace CryptoScript.Serialization.Books;

internal sealed record BookFingerprint(long Length, string Sha256, ulong FileIndex, uint Volume, long? Generation);
internal sealed record BookConflict(string Path, BookFingerprint? Observed);
internal sealed class BookConflictException(BookConflict conflict) : IOException("ScriptBook has changed on disk.")
{
    internal BookConflict Conflict { get; } = conflict;
}

internal static class BookFileTarget
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Canonical(string path)
    {
        path = SnapshotByteFilePublisher.ValidatePath(new PathVariableDeclaration { Value = path });
        SnapshotByteFilePublisher.ValidateTarget(path, null);
        if (OperatingSystem.IsWindows())
        {
            // Resolve junctions, short names and case aliases via the actual directory/file handle.
            bool exists = File.Exists(path);
            using var handle = CreateFile(exists ? path : Path.GetDirectoryName(path)!, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Cannot resolve the ScriptBook path.", new Win32Exception());
            var buffer = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) throw new IOException("Cannot resolve the ScriptBook path.");
            string final = buffer.ToString();
            if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) final = @"\\" + final[8..];
            else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
            return exists ? final : Path.Combine(final, Path.GetFileName(path));
        }
        string parent = Path.GetDirectoryName(path)!;
        var resolved = RealPath(parent, IntPtr.Zero);
        if (resolved == IntPtr.Zero) throw new IOException("Cannot resolve the ScriptBook directory.");
        try { return Path.Combine(Marshal.PtrToStringUTF8(resolved)!, Path.GetFileName(path)); }
        finally { Free(resolved); }
    }

    internal static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    internal static BookFingerprint Fingerprint(FileStream stream, long? generation, CancellationToken token)
    {
        ulong index = 0;
        uint volume = 0;
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info)) throw new IOException("Cannot identify the ScriptBook.");
            if (info.Links != 1) throw new IOException("Ambiguous hard-linked ScriptBook target.");
            index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            volume = info.Volume;
        }
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        stream.Position = 0;
        return new(stream.Length, Convert.ToHexString(hash.GetHashAndReset()), index, volume, generation);
    }

    internal static BookFingerprint? Observe(string path, BookStorageLimits limits, CancellationToken token)
    {
        SnapshotByteFilePublisher.ValidateTarget(path, null);
        try
        {
            using var file = OpenRead(path);
            return Fingerprint(file, BookArchive.InspectGeneration(file, limits, token), token);
        }
        catch (FileNotFoundException) { return null; }
    }

    internal static IDisposable Lock(string path, CancellationToken token)
    {
        var key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        var mutex = new Mutex(false, "CryptoScriptBook-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        try
        {
            do { token.ThrowIfCancellationRequested(); } while (!mutex.WaitOne(50));
        }
        catch (AbandonedMutexException) { /* The caller always verifies the actual disk baseline. */ }
        catch { mutex.Dispose(); throw; }
        return new LockLease(mutex);
    }

    private sealed class LockLease(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);
    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr memory);
}
