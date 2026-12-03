using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using CryptoScript.ErrorListner;
using CryptoScript.Model;
using CryptoScript.Serialization.Books;
using CryptoScript.Variables;
using Microsoft.Win32.SafeHandles;

namespace CryptoScriptUnitTest;

[NonParallelizable]
public class BookPersistenceTests
{
    private DirectoryInfo? ownedChild;
    private string directory = null!;
    private string A => Path.Combine(directory, "A.sbk");
    private string B => Path.Combine(directory, "B.sbk");
    private readonly ScriptBookFiles files = new(new());
    [SetUp]
    public void Setup()
    {
        ownedChild = null;
        directory = null!;
        ownedChild = Directory.CreateTempSubdirectory("P3-");
        directory = PhysicalDirectory(ownedChild.FullName);
    }

    [TearDown]
    public void Cleanup()
    {
        var child = ownedChild;
        ownedChild = null;
        directory = null!;
        child?.Delete(recursive: true);
    }

    private static string PhysicalDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return WindowsPhysicalDirectory(path);

        nint resolved = realpath(path, 0);
        if (resolved == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            return Marshal.PtrToStringUTF8(resolved)!;
        }
        finally
        {
            free(resolved);
        }
    }

    private static string WindowsPhysicalDirectory(string path)
    {
        const uint fileFlagBackupSemantics = 0x02000000; // Allows opening a directory.
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, 0,
            FileMode.Open, fileFlagBackupSemantics, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());

        var buffer = new StringBuilder(260);
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (length < buffer.Capacity) break;
            buffer.EnsureCapacity(checked((int)length)); // Required size includes the terminator.
        }

        string finalPath = buffer.ToString();
        if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + finalPath[8..];
        return finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? finalPath[4..] : finalPath;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint securityAttributes, FileMode disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint buffer);

    [DllImport("libc")]
    private static extern void free(nint buffer);

    private static void Run(VariableDictionary store, string text) =>
        new CryptoScriptRunner(store).Execute(StoreAdmissionTests.Parse(text));

    private static byte[] ReadGraphBytes(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var entry = zip.GetEntry("variables.json")!.Open();
        using var data = new MemoryStream();
        entry.CopyTo(data);
        return data.ToArray();
    }

    [Test]
    public void EditorOnlySavePreservesLargeEscapedLanguageVariable()
    {
        var wide = new ScriptBookFiles(new(RecordBytes: 4 << 20));
        var original = wide.Create();
        Run(original.Store, "VAR v=\"" + new string('é', 60000) + "\"");
        original.Edit("Print(v)");
        wide.Save(original, A);
        var graph = ReadGraphBytes(A);
        Assert.That(graph.Length - 2, Is.EqualTo(720237));
        string value = original.Store.Get("v").Value;

        var book = files.Open(A);
        Assert.That(book.Store.Get("v").Value, Is.EqualTo(value));
        book.Edit("Print(v)\r\n");
        files.Save(book, A);
        var reopened = new ScriptBookFiles(new()).Open(A);
        Assert.That(ReadGraphBytes(A), Is.EqualTo(graph));
        Assert.That(reopened.Source, Is.EqualTo("Print(v)\r\n"));
        Assert.That(reopened.Store.Get("v").Value, Is.EqualTo(value));
        Assert.That(reopened.Store.Revision, Is.EqualTo(original.Store.Revision));
        Assert.That(book.Dirty || reopened.Dirty, Is.False);
        TestContext.Out.WriteLine($"R1 language VAR: {graph.Length - 2} record bytes; editor, full VAR and graph bytes match after Save/Open.");
    }

    [Test]
    public void SingleRecordLimitCountsEncodedBytesIncludingEscapes()
    {
        int limit = new BookStorageLimits().RecordBytes;
        var book = files.Create();
        // A surrogate pair straddles an encoder segment. Include other escaped text too.
        string prefix = new string('a', 2047) + "🚀é\"\\\n";
        var variable = new StringVariableDeclaration { Id = "v", Value = prefix };
        book.Store.Add(variable);
        files.Save(book, A);
        int prefixRecordBytes = ReadGraphBytes(A).Length - 2;

        foreach (int size in new[] { limit - 1, limit })
        {
            variable.Value = prefix + new string('a', size - prefixRecordBytes);
            files.Save(book, A);
            byte[] graph = ReadGraphBytes(A);
            Assert.That(graph.Length - 2, Is.EqualTo(size));
            var reopened = new ScriptBookFiles(new()).Open(A);
            Assert.That(reopened.Store.Get("v").Value, Is.EqualTo(variable.Value));
            TestContext.Out.WriteLine($"Single escaped record: {size} bytes; Save/Open passed.");
        }

        var prior = File.ReadAllBytes(A);
        var saved = book.Saved;
        string priorValue = variable.Value;
        variable.Value += "a";
        Assert.Throws<InvalidDataException>(() => files.Save(book, A));
        Assert.That(book.Dirty, Is.True);
        Assert.That(book.Saved, Is.SameAs(saved));
        Assert.That(book.Store.Get("v").Value, Is.EqualTo(priorValue + "a"));
        Assert.That(File.ReadAllBytes(A), Is.EqualTo(prior));
        Assert.That(new ScriptBookFiles(new()).Open(A).Store.Get("v").Value, Is.EqualTo(priorValue));
        Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
        TestContext.Out.WriteLine($"Single escaped record: {limit + 1} bytes; refused, live value retained, predecessor identical and readable.");
    }

    [TestCase(349475)]
    [TestCase(349476)]
    public void FormerAsciiWriterBoundaryRoundTrips(int length)
    {
        var book = files.Create();
        var text = new string('a', length);
        book.Store.Add(new StringVariableDeclaration { Id = "v", Value = text });
        files.Save(book, A);
        Assert.That(new ScriptBookFiles(new()).Open(A).Store.Get("v").Value, Is.EqualTo(text));
        TestContext.Out.WriteLine($"R1 ASCII {length} chars: {ReadGraphBytes(A).Length - 2} record bytes; Save/Open passed.");
    }

    [Test]
    public void RealLanguageGraphSurvivesInvalidEditorAndRemainsUsable()
    {
        var book = files.Create();
        var a = book.Store;
        string input = Path.Combine(directory, "input.bin");
        File.WriteAllBytes(input, new byte[16]);
        Run(a, $"PATH source=\"{input.Replace('\\', '/')}\" " +
            "VAR runtimeOnly=1 runtimeOnly=2 PARAM scalar=0x(01) " +
            "KEY k=GenerateKey(AES-CBC,128) PARAM cmac=Parameters(AES-CMAC) " +
            "PATH container=MacPack(cmac,k,source) VAL yes=MacVerify(cmac,k,container)");
        File.WriteAllBytes(input, Enumerable.Repeat((byte)1, 16).ToArray());
        var key = (KeyVariableDeclaration)a.Get("k");
        key.KeyAttributes = [new() { ID = null, Data = null, Length = 0 }];
        key.DerivationMechanism = "KDF-HKDF";
        key.KeySize = "0128";
        key.Usage = KeyUsagePolicy.Restricted(KeyUsage.Encrypt | KeyUsage.Decrypt | KeyUsage.WrapKey |
            KeyUsage.UnwrapKey | KeyUsage.MacGenerate | KeyUsage.MacVerify);
        Run(a, "VAL no=MacVerify(cmac,k,container) " +
            "PARAM split=Parameters(SECRET_SPLIT,#PARTS:2) SECRET shared=Share(split,k) " +
            "SECRET imported=Secret(split,0x(01AABB),0x(02CCDD)) " +
            "TR31H hdr=CreateHeader(KBVID:D,KEYU:D0,ALGO:A,MODEU:B,EXP:E) " +
            "PARAM first=#MECH:WRAP-AES-TR31 #BLKH:hdr PARAM second=#MECH:WRAP-AES-TR31 #BLKH:hdr " +
            "hdr=CreateHeader(KBVID:D,KEYU:K0,ALGO:A,MODEU:B,EXP:E) " +
            "PARAM bad=Parameters(AES-ECB,#PAD:PKCS-7) PARAM good=Parameters(AES-ECB) " +
            "PARAM gcm=Parameters(AES-GCM) VAR cipher=Encrypt(gcm,k,0x(00112233))");
        book.Edit("\uFEFFPrint(runtimeOnly)\r\nVAR unfinished = (\n// 🚀\r");
        files.Save(book, A);
        using (var zip = ZipFile.OpenRead(A))
        using (var stream = zip.GetEntry("script.cscr")!.Open())
        {
            using var exact = new MemoryStream();
            stream.CopyTo(exact);
            Assert.That(exact.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes(book.Source)));
        }
        File.Delete(input);
        File.Delete(a.Get("container").Value);
        int prints = 0;
        void Printed(string _) => prints++;
        OutputOperations.PrintEvent += Printed;
        ScriptBook restored;
        try { restored = new ScriptBookFiles(new()).Open(A); }
        finally { OutputOperations.PrintEvent -= Printed; }
        var b = restored.Store;
        Assert.That(prints, Is.Zero);
        Assert.That(restored.Source, Is.EqualTo(book.Source));
        Assert.That((restored.SourceRevision, b.Revision, restored.Dirty), Is.EqualTo((book.SourceRevision, a.Revision, false)));
        Assert.That((b.BookId, b.VariableStateId), Is.EqualTo((a.BookId, a.VariableStateId)));
        Assert.That(b.SessionGeneration, Is.Not.EqualTo(a.SessionGeneration));
        Assert.That(b.GetVariables().Select(v => v.Id), Is.EqualTo(a.GetVariables().Select(v => v.Id)));
        foreach (var before in a.GetVariables())
        {
            var after = b.Get(before.Id);
            Assert.That(after, Is.Not.SameAs(before));
            Assert.That((after.GetType(), after.Type?.GetType(), after.Type?.Id, after.Type?.Text, after.Text, after.ValueFormat, after.Value),
                Is.EqualTo((before.GetType(), before.Type?.GetType(), before.Type?.Id, before.Type?.Text, before.Text, before.ValueFormat, before.Value)));
        }
        var bk = (KeyVariableDeclaration)b.Get("k");
        Assert.That((bk.KeyType, bk.Usage, bk.KeySize, bk.DerivationMechanism, bk.Kcv, bk.Kcvc, bk.Kcvk),
            Is.EqualTo((key.KeyType, key.Usage, key.KeySize, key.DerivationMechanism, key.Kcv, key.Kcvc, key.Kcvk)));
        Assert.That(bk.KeyAttributes.Single().ID, Is.Null);
        Assert.That(((StringVariableDeclaration)b.Get("cipher")).GMAC, Is.EqualTo(((StringVariableDeclaration)a.Get("cipher")).GMAC));
        Assert.That(b.Get("scalar"), Is.TypeOf<StringVariableDeclaration>());
        Assert.That((b.Get("yes").Value, b.Get("no").Value), Is.EqualTo(("true", "false")));
        Assert.That(((ParameterVariableDeclaration)b.Get("bad")).OriginalExplicitPadding, Is.EqualTo("PKCS-7"));
        var shared = ((SecretVariableDeclaration)b.Get("shared")).SecretSet;
        Assert.That(shared.OriginalKeyMetadata!.DerivationMechanism, Is.EqualTo(key.DerivationMechanism));
        Assert.That(shared.OriginalKeyMetadata.Usage, Is.EqualTo(key.Usage));
        Assert.That(shared.OriginalKeyMetadata.Attributes.Single().Data, Is.Null);
        Assert.That(((SecretVariableDeclaration)b.Get("imported")).SecretSet.OriginalKeyMetadata, Is.Null);
        var header = ((ParameterVariableDeclaration)b.Get("first")).HeaderReference;
        Assert.That(header, Is.SameAs(((ParameterVariableDeclaration)b.Get("second")).HeaderReference));
        Assert.That(header, Is.Not.SameAs(b.Get("hdr")));
        Assert.That(header!.Id, Is.EqualTo("hdr"));

        int restoredCount = b.GetVariables().Count();
        File.WriteAllBytes(input, new byte[16]);
        foreach (var store in new[] { a, b })
        {
            var failure = Assert.Throws<SemanticErrorException>(() => Run(store, "scalar=0x(02)"));
            Assert.That(failure!.SemanticError!.DiagnosticCode, Is.EqualTo(SemanticDiagnosticCode.InvalidAssignmentInitializer));
            Run(store, "scalar=Parameters(AES-CBC) runtimeOnly=3 " +
                "VAR plain=Decrypt(gcm,k,cipher) KEY recovered=Restore(shared) KEY imp=Restore(imported) " +
                "VAR wrapped=Wrap(first,k,k) KEY unwrapped=Unwrap(second,k,wrapped) Print(yes) Print(no)");
            Assert.That(store.Get("plain").Value.ToUpperInvariant(), Is.EqualTo("0X(00112233)"));
            Assert.That(store.Get("recovered").Value, Is.EqualTo(key.Value).IgnoreCase);
            Assert.That(store.Get("unwrapped").Value, Is.EqualTo(key.Value).IgnoreCase);
            Assert.That(store.Get("imp").Value, Is.EqualTo("0x(6666)").IgnoreCase);
            var rejected = Assert.Throws<SemanticErrorException>(() => Run(store, "PATH rejected=Encrypt(bad,k,source)"));
            Assert.That(rejected!.SemanticError!.Message, Does.Contain("padding").IgnoreCase);
            Run(store, "PATH encrypted=Encrypt(good,k,source)");
            File.Delete(store.Get("encrypted").Value);
        }
        TestContext.Out.WriteLine($"restored roots={restoredCount}; saved runtime revision={restored.Saved!.RuntimeRevision}; exact source bytes={restored.Saved.Script.Length}; Open Print events={prints}; paired controls passed.");
    }

    [TestCase(false)] [TestCase(true)]
    public void ForkAndReloadRespectIdentity(bool saveAs)
    {
        var a = files.Create();
        Run(a.Store, "VAR orphan=1");
        a.Edit("draft");
        files.Save(a, A);
        var old = a.Store;
        Run(a.Store, "orphan=2");
        files.Save(a, B, saveAs ? BookSaveMode.SaveAs : BookSaveMode.SaveCopy);
        var b = files.Open(B);
        Assert.That(ReferenceEquals(b, a), Is.EqualTo(saveAs));
        Assert.That(b.Store.BookId, Is.Not.EqualTo(old.BookId));
        Assert.That(b.Store.VariableStateId, Is.Not.EqualTo(old.VariableStateId));
        Assert.That(b.Store.Get("orphan").Value, Is.EqualTo("2"));
        Run(b.Store, "orphan=3");
        b.Edit("changed");
        Assert.That(files.Open(Path.Combine(directory, ".", "B.sbk")), Is.SameAs(b));
        files.Reload(b, false);
        Assert.That(b.Source, Is.EqualTo("changed"));
        files.Save(b, B);
        b.Edit("discard me");
        var prior = b.Store;
        files.Reload(b, true);
        Assert.That(b.Source, Is.EqualTo("changed"));
        Assert.That(b.Store.SessionGeneration, Is.Not.EqualTo(prior.SessionGeneration));
        Assert.That(b.Store.Get("orphan").Value, Is.EqualTo("3"));
        Assert.That(new ScriptBookFiles(new()).Open(A).Store.Get("orphan").Value, Is.EqualTo("1"));
    }

    [Test]
    public void StaleAndDirtyCapturesAreOrderedAtExchange()
    {
        var b = files.Create();
        b.Edit("first");
        files.Save(b, A);
        var alias = Path.Combine(directory, ".", "A.sbk");
        Assert.Throws<IOException>(() => files.Save(b, A, boundary: phase =>
        {
            if (phase != BookFileBoundary.Validated) return;
            b.Edit("newer");
            files.Save(b, alias);
        }));
        Assert.That(new ScriptBookFiles(new()).Open(A).Source, Is.EqualTo("newer"));
        files.Save(b, A, boundary: phase =>
        {
            if (phase == BookFileBoundary.Validated) { b.Edit("later"); Run(b.Store, "VAR later=1"); }
        });
        Assert.That(b.Dirty, Is.True);
        var disk = new ScriptBookFiles(new()).Open(A);
        Assert.That(disk.Source, Is.EqualTo("newer"));
        Assert.That(disk.Store.Contains("later"), Is.False);
    }

    [Test]
    public void OverwriteBindsToObservedVersionAndFaultsRespectExchange()
    {
        var b = files.Create();
        b.Edit("first");
        files.Save(b, A);
        var second = new ScriptBookFiles(new());
        var external = second.Open(A);
        external.Edit("external");
        second.Save(external, A);
        b.Edit("mine");
        var conflict = Assert.Throws<BookConflictException>(() => files.Save(b, A))!.Conflict;
        external.Edit("external again");
        second.Save(external, A);
        conflict = Assert.Throws<BookConflictException>(() => files.Save(b, A, overwrite: conflict))!.Conflict;
        var oldBytes = File.ReadAllBytes(A);
        Assert.Throws<IOException>(() => files.Save(b, A, overwrite: conflict, boundary: phase =>
        {
            if (phase == BookFileBoundary.BeforeExchange) throw new IOException("Simulated disk full", unchecked((int)0x80070070));
        }));
        Assert.That(File.ReadAllBytes(A), Is.EqualTo(oldBytes));
        Assert.That(new ScriptBookFiles(new()).Open(A).Source, Is.EqualTo("external again"));
        Assert.That(b.Dirty, Is.True);
        files.Save(b, A, overwrite: conflict, boundary: phase =>
        {
            if (phase == BookFileBoundary.AfterExchange) throw new IOException("Lost acknowledgement");
        });
        Assert.That(b.Saved!.Generation, Is.GreaterThan(external.Saved!.Generation));
        Assert.That(new ScriptBookFiles(new()).Open(A).Source, Is.EqualTo("mine"));
        Assert.That(b.Dirty, Is.False);
        Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
    }

    [TestCase("trailing")] [TestCase("truncated")] [TestCase("duplicate")] [TestCase("hash")]
    [TestCase("version")] [TestCase("reference")] [TestCase("type")] [TestCase("unreachable")]
    [TestCase("duplicateField")] [TestCase("malformedRoot")] [TestCase("missingHeader")] [TestCase("cycle")]
    public void DamagedArchiveCannotDisplaceEitherLiveStore(string damage)
    {
        var b = files.Create();
        var other = files.Create();
        Run(other.Store, "VAR kept=5");
        Run(b.Store, "VAR first=1 VAR second=2");
        files.Save(b, A);
        b.Edit("dirty");
        var identity = b.Store;
        if (damage == "trailing") { using var tail = File.Open(A, FileMode.Append); tail.WriteByte(1); }
        else if (damage == "truncated") { using var raw = File.OpenWrite(A); raw.SetLength(raw.Length - 3); }
        else
        {
            var entries = new Dictionary<string, byte[]>();
            using (var original = ZipFile.OpenRead(A))
                foreach (var e in original.Entries)
                {
                    using var data = new MemoryStream();
                    using var s = e.Open();
                    s.CopyTo(data);
                    entries.Add(e.FullName, data.ToArray());
                }
            var manifest = JsonNode.Parse(entries["manifest.json"])!;
            var graph = JsonNode.Parse(entries["variables.json"])!.AsArray();
            switch (damage)
            {
                case "version": manifest["graphVersion"] = 90; break;
                case "hash": manifest["script"]!["sha256"] = "wrong"; break;
                case "reference": graph[1]!["objectId"] = 1; break;
                case "cycle":
                case "missingHeader":
                    graph[1]!["representation"] = "parameters";
                    graph[1]!["declared"] = "PARAM";
                    graph[1]!["payload"] = JsonNode.Parse("""{"mechanism":"","originalExplicitPadding":null,"value":{"text":"","parameters":[],"explicitParameterNames":[],"headerReference":"2","source":{"text":"","typeText":""}}}""");
                    if (damage == "missingHeader") graph[1]!["payload"]!["value"]!["headerReference"] = "999";
                    break;
                case "type": graph[1]!["declared"] = "VAL"; break;
                case "unreachable": graph[1]!["binding"] = null; break;
                case "malformedRoot": graph[1]!["payload"]!.AsObject().Remove("gmac"); break;
            }
            string json = graph.ToJsonString();
            if (damage == "duplicateField") json = json.Replace("\"format\":", "\"format\":\"\",\"format\":");
            entries["variables.json"] = Encoding.UTF8.GetBytes(json);
            manifest["variables"]!["length"] = entries["variables.json"].Length;
            manifest["variables"]!["sha256"] = Convert.ToHexString(SHA256.HashData(entries["variables.json"]));
            entries["manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            using var file = File.Create(A);
            using var zip = new ZipArchive(file, ZipArchiveMode.Create);
            foreach (var (name, bytes) in entries) { using var s = zip.CreateEntry(name).Open(); s.Write(bytes); }
            if (damage == "duplicate") zip.CreateEntry("SCRIPT.CSCR");
        }
        Assert.Catch(() => files.Reload(b, true));
        Assert.That(b.Store, Is.SameAs(identity));
        Assert.That((b.Source, b.Store.Get("second").Value, other.Store.Get("kept").Value), Is.EqualTo(("dirty", "2", "5")));
    }

    [Test]
    public void ConfiguredLimitsAndStrictEncodingKeepLastGoodFile()
    {
        var adapter = new ScriptBookFiles(new(SourceUnits: 4, SourceBytes: 6, Objects: 1));
        var b = adapter.Create();
        foreach (string text in new[] { "abc", "abcd", "ééa", "ééé" }) { b.Edit(text); adapter.Save(b, A); }
        var original = File.ReadAllBytes(A);
        foreach (var text in new[] { "abcde", "éééa", "\uD800" })
        {
            b.Edit(text);
            Assert.Catch(() => adapter.Save(b, A));
            Assert.That(File.ReadAllBytes(A), Is.EqualTo(original));
        }
        b.Edit("ok");
        Run(b.Store, "VAR v=0 VAR w=0");
        Assert.Throws<InvalidDataException>(() => adapter.Save(b, A));
        Assert.That(File.ReadAllBytes(A), Is.EqualTo(original));
        Assert.That(b.Dirty, Is.True);
    }
    [Test]
    public void ExecutableEditorIsNeverDispatchedDuringFileCommands()
    {
        var b = files.Create();
        b.Store.Add(new StringVariableDeclaration { Id = "orphan", Value = "sentinel" });
        b.Edit("Print(orphan) Delete(orphan)");
        files.Save(b, A);
        var other = new ScriptBookFiles(new());
        var opened = other.Open(A);
        other.Reload(opened, true);
        Assert.That(opened.Store.Get("orphan").Value, Is.EqualTo("sentinel"));
        Assert.That(opened.Source, Is.EqualTo(b.Source));
    }

    [Test]
    public void WorkingReservationsAreSharedAndReleasedOnFailure()
    {
        var adapter = new ScriptBookFiles(new(TransactionBytes: 32L << 20));
        var book = adapter.Create();
        adapter.Save(book, A, boundary: phase =>
        {
            if (phase != BookFileBoundary.Validated) return;
            Assert.Throws<InvalidDataException>(() => adapter.Save(book, B, BookSaveMode.SaveCopy));
        });
        adapter.Save(book, B, BookSaveMode.SaveCopy);
        Assert.That(adapter.Open(B).Dirty, Is.False);
    }

    [Test]
    public void SaveAsRejectsEditsAndCopyOverwriteIsExplicit()
    {
        var book = files.Create();
        files.Save(book, A);
        var old = book.Store;
        Assert.Throws<IOException>(() => files.Save(book, B, BookSaveMode.SaveAs, boundary: phase =>
        {
            if (phase == BookFileBoundary.Validated) Run(book.Store, "VAR late=3");
        }));
        Assert.That(book.Store, Is.SameAs(old));
        Assert.That(File.Exists(B), Is.False);
        File.WriteAllText(B, "external");
        var conflict = Assert.Throws<BookConflictException>(() => files.Save(book, B, BookSaveMode.SaveCopy))!;
        Assert.That(File.ReadAllText(B), Is.EqualTo("external"));
        files.Save(book, B, BookSaveMode.SaveCopy, conflict.Conflict);
        Assert.That(files.Open(B).Store.Get("late").Value, Is.EqualTo("3"));
        Assert.That(book.Dirty, Is.True);
        Assert.That(book.Path, Is.EqualTo(A));
    }

    [TestCase(false)] [TestCase(true)]
    public async Task TwoThreadsPublishEitherCompletionOrder(bool newerFirst)
    {
        var b = files.Create();
        files.Save(b, A);
        b.Edit("S1");
        using var firstReady = new ManualResetEventSlim();
        using var secondReady = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        Task SavePaused(ManualResetEventSlim ready, ManualResetEventSlim release) => Task.Run(() =>
        {
            files.Save(b, Path.Combine(directory, ".", "A.sbk"), boundary: phase =>
            {
                if (phase != BookFileBoundary.Validated) return;
                ready.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            });
        });
        var s1 = SavePaused(firstReady, releaseFirst);
        Assert.That(firstReady.Wait(TimeSpan.FromSeconds(10)), Is.True);
        b.Edit("S2");
        var s2 = SavePaused(secondReady, releaseSecond);
        Assert.That(secondReady.Wait(TimeSpan.FromSeconds(10)), Is.True);
        try
        {
            if (newerFirst)
            {
                releaseSecond.Set();
                await s2;
                releaseFirst.Set();
                Assert.ThrowsAsync<IOException>(async () => await s1);
            }
            else
            {
                releaseFirst.Set();
                await s1;
                Assert.That(b.Dirty, Is.True);
                releaseSecond.Set();
                await s2;
            }
        }
        finally { releaseFirst.Set(); releaseSecond.Set(); }
        var reopened = new ScriptBookFiles(new()).Open(A);
        Assert.That((reopened.Source, reopened.Saved!.Generation, b.Dirty), Is.EqualTo(("S2", b.Saved!.Generation, false)));
    }

    [TestCase("directory")] [TestCase("archive")] [TestCase("manifest")] [TestCase("graph")]
    [TestCase("total")] [TestCase("depth")] [TestCase("objects")]
    public void RealFileBudgetBoundaries(string dimension)
    {
        var book = files.Create();
        Run(book.Store, "VAR x=0 VAR y=0");
        book.Edit("body");
        files.Save(book, A);
        int size = checked((int)new FileInfo(A).Length);
        using var archive = ZipFile.OpenRead(A);
        var sizes = archive.Entries.ToDictionary(e => e.FullName, e => (int)e.Length);
        int central = archive.Entries.Sum(e => 46 + e.FullName.Length);
        int threshold = dimension switch
        {
            "directory" => central, "archive" => size, "manifest" => sizes["manifest.json"],
            "graph" => sizes["variables.json"], "total" => sizes.Values.Sum(), "depth" => 4, _ => 2
        };
        for (int delta = -1; delta <= 1; delta++)
        {
            int n = threshold + delta;
            var limits = dimension switch
            {
                "directory" => new BookStorageLimits(DirectoryBytes: n),
                "archive" => new(ArchiveBytes: n), "manifest" => new(ManifestBytes: n),
                "graph" => new(GraphBytes: n), "total" => new(TotalBytes: n),
                "depth" => new(Depth: n), _ => new(Objects: n)
            };
            if (delta < 0) Assert.Catch(() => new ScriptBookFiles(limits).Open(A));
            else Assert.That(new ScriptBookFiles(limits).Open(A).Source, Is.EqualTo(book.Source));
        }
    }
    [Test]
    public void FailureDuringActualStagingRetainsReadablePredecessor()
    {
        bool full = false;
        var adapter = new ScriptBookFiles(new())
        {
            BeforeArchiveWrite = position =>
            {
                if (full && position > 30) throw new IOException("Disk full", unchecked((int)0x80070070));
            }
        };
        var book = adapter.Create();
        book.Edit("previous");
        adapter.Save(book, A);
        var bytes = File.ReadAllBytes(A);
        book.Edit("edited");
        full = true;
        var failure = Assert.Throws<IOException>(() => adapter.Save(book, A));
        Assert.That(failure!.HResult, Is.EqualTo(unchecked((int)0x80070070)));
        Assert.That(book.Dirty, Is.True);
        Assert.That(File.ReadAllBytes(A), Is.EqualTo(bytes));
        Assert.That(new ScriptBookFiles(new()).Open(A).Source, Is.EqualTo("previous"));
        Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
    }

    [Test]
    public void FixedValTypeMetadataAndNullTypeSurvive()
    {
        var book = files.Create();
        book.Store.Add(new ValVariableDeclaration(false, "custom value id", "type source") { Id = "ok" });
        book.Store.Add(new StringVariableDeclaration { Id = "raw", Type = null, Text = "legacy", Value = "12" });
        book.Store.Add(new BlockHeaderVariableDeclaration { Id = "legacyHeader", Value = "raw header" });
        files.Save(book, A);
        var store = new ScriptBookFiles(new()).Open(A).Store;
        Assert.That((store.Get("ok").Type!.Id, store.Get("ok").Type!.Text), Is.EqualTo(("custom value id", "type source")));
        Assert.That(store.Get("raw").Type, Is.Null);
        Assert.That(store.Get("legacyHeader").Value, Is.EqualTo("raw header"));
    }

    [TestCase("length")] [TestCase("localName")] [TestCase("overlap")] [TestCase("zip64")]
    [TestCase("link")] [TestCase("encrypted")] [TestCase("spanning")]
    public void LocalAndCentralHeaderAttacksFailBeforeOpening(string damage)
    {
        var book = files.Create();
        book.Edit("abc");
        files.Save(book, A);
        byte[] bytes = File.ReadAllBytes(A);
        int end = bytes.Length - 22;
        int central = BitConverter.ToInt32(bytes, end + 16);
        switch (damage)
        {
            case "length": bytes[central + 24] ^= 1; break;
            case "localName": bytes[30] = (byte)'!'; break;
            case "overlap": bytes[central + 42] = 1; break;
            case "zip64": bytes[central + 6] = 45; break;
            case "link": bytes[central + 41] = 0xa0; break;
            case "encrypted": bytes[central + 8] |= 1; break;
            case "spanning": bytes[end + 4] = 1; break;
        }
        File.WriteAllBytes(A, bytes);
        Assert.Throws<InvalidDataException>(() => new ScriptBookFiles(new()).Open(A));
    }

    [Test]
    public void CompressedExtentRequiresExactlyOneCompleteStream()
    {
        byte[] plain = Encoding.UTF8.GetBytes(new string('Q', 16000));
        using var memory = new MemoryStream();
        memory.Write(new byte[30]);
        using (var compressed = new DeflateStream(memory, CompressionLevel.Optimal, true)) compressed.Write(plain);
        int packed = (int)memory.Length - 30;
        memory.WriteByte(0);
        void Decode(int n)
        {
            using var raw = new BookZipInput(memory, new("", 0, 20, 0, 8, 0, (uint)n, (uint)plain.Length));
            using var actual = new MemoryStream();
            raw.CopyTo(actual);
            Assert.That(actual.ToArray(), Is.EqualTo(plain));
        }
        Decode(packed);
        Assert.Throws<InvalidDataException>(() => Decode(packed - 1));
        Assert.Throws<InvalidDataException>(() => Decode(packed + 1));
    }
    [Test]
    public void FactoryPathLiteralsRetainTheirIndependentDeclarationTypes()
    {
        var b = files.Create();
        Run(b.Store, @"PARAM location=C:\review\missing");
        Run(b.Store, @"VAR other=C:\review\missing");
        files.Save(b, A);
        var restored = new ScriptBookFiles(new()).Open(A).Store;
        foreach (string name in new[] { "location", "other" })
        {
            Assert.That(restored.Get(name), Is.TypeOf<PathVariableDeclaration>());
            Assert.That(restored.Get(name).Type!.Name, Is.EqualTo(b.Store.Get(name).Type!.Name));
            Assert.That(restored.Get(name).Value, Is.EqualTo(@"C:\review\missing"));
        }
    }

    [Test]
    public void GraphRecordsTolerateShortReads()
    {
        var b = files.Create();
        Run(b.Store, "VAR a=1 VAR b=2");
        using var memory = new MemoryStream();
        using var budget = new BookReservation(new());
        using (InterpreterExecution.Enter(b.Store)) BookGraphCodec.Write(memory, b.Store, new(), budget, default);
        using var stream = new ShortReadStream(memory.ToArray());
        var decoded = BookGraphCodec.Read(stream, new(), budget, default);
        Assert.That(decoded.Select(v => v.Id), Is.EqualTo(new[] { "a", "b" }));
    }

    private sealed class ShortReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(3, count));
    }

    [Test]
    public void ChangedDiskAfterLostAcknowledgementCannotMarkClean()
    {
        var b = files.Create();
        b.Edit("one");
        files.Save(b, A);
        var previous = b.Saved;
        b.Edit("two");
        Assert.Throws<IOException>(() => files.Save(b, A, boundary: phase =>
        {
            if (phase != BookFileBoundary.AfterExchange) return;
            File.WriteAllText(A, "another writer");
            throw new IOException("Lost acknowledgement");
        }));
        Assert.That(b.Saved, Is.SameAs(previous));
        Assert.That(b.Dirty, Is.True);
        Assert.Throws<BookConflictException>(() => files.Save(b, A));
    }
}
