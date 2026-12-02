using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using CryptoScript.Model;
using CryptoScript.SecretSharing;
using CryptoScript.Serialization.Books;
using CryptoScript.Variables;

namespace CryptoScriptUnitTest;

[NonParallelizable]
public class BookPersistenceMeasurementTests
{
    [TestCase(2, TestName = "P3MaximumTwo")]
    [TestCase(3, TestName = "P3MaximumThree")]
    [TestCase(4, TestName = "P3MaximumFour")]
    [Category("P3Measurement")]
    [Explicit("Run each P3 memory qualification in its own test process.")]
    public void MeasureMaximumRoots(int count)
    {
        string directory = Directory.CreateTempSubdirectory("P3-measure-").FullName;
        try { Measure(count, directory); }
        finally { Directory.Delete(directory, true); }
    }

    private static void Measure(int count, string directory)
    {
        const int shareBytes = 131072;
        string path = Path.Combine(directory, "maximum.sbk");
        CancellationTokenSource? early = null;
        var files = new ScriptBookFiles(new())
        {
            BeforeArchiveWrite = offset => { if (offset >= 1 << 20) early?.Cancel(); }
        };
        var b = files.Create();
        b.Edit("Print(neverRun)");
        new CryptoScriptRunner(b.Store).Execute(StoreAdmissionTests.Parse(
            "TR31H hdr=CreateHeader(KBVID:D,KEYU:D0,ALGO:A,MODEU:B,EXP:E) " +
            "PARAM p=#MECH:WRAP-AES-TR31 #BLKH:hdr hdr=CreateHeader(KBVID:D,KEYU:K0,ALGO:A,MODEU:B,EXP:E)"));
        files.Save(b, path);
        var priorFile = File.ReadAllBytes(path);
        var destinationFiles = new ScriptBookFiles(new());
        var destination = destinationFiles.Open(path);
        var random = new Random(400);
        var input = new byte[shareBytes];
        var descriptor = new SecretDescriptor(SecretDescriptor.Split, 255, 255, shareBytes * 8);
        for (int i = 0; i < count; i++)
        {
            var shares = new List<SecretShare>();
            for (int x = 1; x <= 255; x++)
            {
                random.NextBytes(input);
                shares.Add(new SecretShare(x, input));
            }
            b.Store.Add(new SecretVariableDeclaration(new SecretSet(descriptor, shares)) { Id = $"secret{i}" });
        }

        if (count == 2)
        {
            early = new CancellationTokenSource();
            var cancelTimer = Stopwatch.StartNew();
            Assert.Throws<OperationCanceledException>(() => files.Save(b, path, token: early.Token));
            TestContext.Out.WriteLine($"P3_CANCEL after 1 MiB of staged output; elapsedMs={cancelTimer.ElapsedMilliseconds}");
            early.Dispose();
            early = null;
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(priorFile));
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        long baseRss = process.WorkingSet64, baseLive = GC.GetTotalMemory(false);
        long maxRss = baseRss, maxLive = baseLive;
        long baseCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
        long basePrivate = process.PrivateMemorySize64;
        long maxPrivate = basePrivate;
        var gcPause = GC.GetTotalPauseDuration();
        int[] collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        using var stop = new ManualResetEventSlim();
        var monitor = new Thread(() =>
        {
            while (!stop.IsSet)
            {
                process.Refresh();
                maxRss = Math.Max(maxRss, process.WorkingSet64);
                maxLive = Math.Max(maxLive, GC.GetTotalMemory(false));
                maxPrivate = Math.Max(maxPrivate, process.PrivateMemorySize64);
                stop.Wait(5);
            }
        }) { IsBackground = true };
        long reservation, graph = 0, stagedAtFailure = 0;
        long baselineAlloc = GC.GetTotalAllocatedBytes(true);
        var timer = Stopwatch.StartNew();
        monitor.Start();
        long savedMs;
        try
        {
            if (count < 4)
            {
                reservation = files.Save(b, path).PeakReservationBytes;
                savedMs = timer.ElapsedMilliseconds;
                destinationFiles.Reload(destination, true);
                Assert.That(destination.Source, Is.EqualTo(b.Source));
                using var zip = ZipFile.OpenRead(path);
                graph = zip.GetEntry("variables.json")!.Length;
                for (int i = 0; i < count; i++)
                {
                    var before = ((SecretVariableDeclaration)b.Store.Get($"secret{i}")).SecretSet;
                    var after = ((SecretVariableDeclaration)destination.Store.Get($"secret{i}")).SecretSet;
                    Assert.That(after.Shares.Count, Is.EqualTo(255));
                    for (int j = 0; j < after.Shares.Count; j++)
                    {
                        Assert.That(after.Shares[j].X, Is.EqualTo(before.Shares[j].X));
                        Assert.That(after.Shares[j].Bytes.SequenceEqual(before.Shares[j].Bytes), Is.True);
                    }
                }
            }
            else
            {
                var rejection = Assert.Throws<InvalidDataException>(() => files.Save(b, path))!;
                reservation = (long)rejection.Data["PeakReservationBytes"]!;
                stagedAtFailure = (long)rejection.Data["StagedFileBytes"]!;
                savedMs = timer.ElapsedMilliseconds;
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(priorFile));
                Assert.That(b.Dirty, Is.True);
                Assert.That(new ScriptBookFiles(new()).Open(path).Store.Get("p"), Is.TypeOf<ParameterVariableDeclaration>());
            }
        }
        finally { timer.Stop(); stop.Set(); monitor.Join(); }
        long allocated = GC.GetTotalAllocatedBytes(true) - baselineAlloc;
        var collectionDelta = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - collections[i]).ToArray();
        double pauseMs = (GC.GetTotalPauseDuration() - gcPause).TotalMilliseconds;
        process.Refresh();
        long processPeakRss = process.PeakWorkingSet64;
        long retainedAfterCollection = GC.GetTotalMemory(true) - baseLive;
        long gcCommitDeltaAfterCollection = GC.GetGCMemoryInfo().TotalCommittedBytes - baseCommitted;
        process.Refresh();
        long nonGcCommitDeltaAfterCollection = process.PrivateMemorySize64 - basePrivate - gcCommitDeltaAfterCollection;
        GC.KeepAlive(b);
        GC.KeepAlive(destination);
        TestContext.Out.WriteLine("P3_METRIC " + JsonSerializer.Serialize(new
        {
            roots = count, sharesPerRoot = 255, bytesPerShare = shareBytes,
            outcome = count == 4 ? "graph limit; prior file retained" : "round-trip",
            fileBytes = new FileInfo(path).Length, graphBytes = graph, stagedAtFailure, saveReservationBytes = reservation,
            allocatedBytes = allocated, baselineRssBytes = baseRss, sampledPeakRssDelta = maxRss - baseRss,
            sampledManagedDelta = maxLive - baseLive, retainedAfterCollection, collectionDelta, pauseMs,
            gcCommitDeltaAfterCollection, privateCommitDelta = maxPrivate - basePrivate,
            nonGcCommitDeltaAfterCollection, processPeakRss,
            saveMs = savedMs, totalMs = timer.ElapsedMilliseconds, runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            fileSystem = new DriveInfo(Path.GetPathRoot(path)!).DriveFormat
        }));
        if (count == 4)
        {
            var reference = new BookStorageLimits(GraphBytes: 200 << 20, TotalBytes: 204 << 20, ArchiveBytes: 205 << 20);
            string expanded = Path.Combine(directory, "reference.sbk");
            using (var file = File.Create(expanded))
            using (var lease = InterpreterExecution.Enter(b.Store))
            using (var budget = new BookReservation(reference))
                BookArchive.Write(file, b.Source, b.SourceRevision, b.Store, b.Store.BookId, b.Store.VariableStateId,
                    1, reference, budget, default);
            using var zip = ZipFile.OpenRead(expanded);
            TestContext.Out.WriteLine($"P3_REFERENCE expanded test budget only; four-root file={zip.Entries.Sum(e => e.CompressedLength)} compressed payload bytes; archive={new FileInfo(expanded).Length}; graph={zip.GetEntry("variables.json")!.Length}");
        }
    }
}
