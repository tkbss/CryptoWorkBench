using CryptoScript.Model;
using CryptoScript.Model.Planning;
using CryptoScript.Variables;
using CryptoWorkBenchAvalonia.Services.Automation;
using CryptoWorkBenchAvalonia.Shell;
using CryptoWorkBench.Automation.Abstractions;
using NUnit.Framework;

namespace CryptoWorkBenchGuiTest;

[NonParallelizable]
public sealed class StatementControllerTests
{
    private sealed class Presenter(string text) : IStatementPresenter
    {
        internal StatementDocument Document = new(Guid.NewGuid(),new object(),text,0,new(),new(0,text.Length),new(0,text.Length),0);
        internal List<SourceSpan> Displayed = new();
        internal int Confirmations;
        internal Action? AfterDisplay, BeforeConfirm;
        internal bool Consent = true;
        internal bool Live = true;
        internal bool ThrowOnPublish;
        public StatementDocument Capture() => Document;
        public bool PlaceCaret(int offset)
        {
            Document = Document with { Caret = offset, Selection = new(offset, offset), SelectionGeneration = Document.SelectionGeneration + 1 };
            return true;
        }
        public bool Current(StatementDocument ticket) => Live && Document == ticket;
        public Task<StatementDocument> DisplayAsync(DisplayedTarget target, bool expand, CancellationToken token)
        {
            Displayed = target.Analysis.Statements.Select(x=>x.Span).ToList();
            if (expand) Document = Document with { Selection = new(Displayed[0].Start,Displayed[^1].End), SelectionGeneration = Document.SelectionGeneration+1 };
            var result = Document;
            AfterDisplay?.Invoke();
            return Task.FromResult(result);
        }
        public Task<bool> ConfirmResetAsync(StatementDocument ticket,CancellationToken cancellation)
        { Confirmations++; BeforeConfirm?.Invoke(); return Task.FromResult(Consent); }
        public void Publish(StatementReceipt receipt)
        { if (ThrowOnPublish) throw new InvalidOperationException("presentation"); }
    }

    internal static string DesktopWorker
    {
        get
        {
            var output = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            var root = output;
            while (root != null && !File.Exists(Path.Combine(root.FullName, "CryptoWorkBench.sln"))) root = root.Parent;
            return Path.Combine(root!.FullName, "CryptoWorkBenchAvalonia.Desktop", "bin", output.Parent!.Name,
                output.Name, OperatingSystem.IsWindows() ? "CryptoWorkBenchAvalonia.Desktop.exe" : "CryptoWorkBenchAvalonia.Desktop");
        }
    }

    internal static RevisionStatementIndex WorkerIndex(StatementText source) => new(source, DesktopWorker);

    private static (WorkbenchAutomationService Host, Presenter View, StatementController Control) Session(string text)
    {
        var host = new WorkbenchAutomationService(TimeProvider.System,new VariableDictionary());
        var view = new Presenter(text);
        return (host,view,new(host,view,(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)), WorkerIndex));
    }
    private static string[] Prints(StatementReceipt receipt) => receipt.Execution!.Output.Select(x=>x.Text).ToArray();

    [Test]
    public Task ActivatedDockMenuRoutesSelectedStatement() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var editor = host.Session.Editor;
        editor.Document.Text = "Print(1) Print(2)";
        editor.Select(15, 1);
        var menu = editor.ContextMenu!;
        var group = menu.Items.OfType<Avalonia.Controls.MenuItem>().Single(item => Equals(item.Header, "Execution"));
        var commands = group.Items.OfType<Avalonia.Controls.MenuItem>().ToDictionary(item => (StatementCommand)item.Tag!);
        Assert.That(commands, Has.Count.EqualTo(10));
        Assert.That(commands.Keys, Is.EquivalentTo(Enum.GetValues<StatementCommand>()));
        menu.Open(editor);
        try
        {
            var selected = commands[StatementCommand.RunSelectedStatements];
            await DockEditorTests.Wait(() => selected.IsEnabled && commands[StatementCommand.RunSelectedLines].IsEnabled);
            Assert.That(commands[StatementCommand.Stop].IsEnabled, Is.False);
            selected.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
            await DockEditorTests.Wait(() => host.Status.StatusString.StartsWith("Run Selected Statements · Completed", StringComparison.Ordinal));
            Assert.That(editor.SelectedText, Is.EqualTo("Print(2)"));
            Assert.That(host.Session.Output.Entries.Select(entry => entry.Text), Is.EqualTo(new[] { "out: 2" }));
        }
        finally { menu.Close(); }
    });

    [Test]
    public Task OlderExecutionReceiptPreservesCurrentStatus()=>B1EditorIntegrationTests.Ui(async ()=>
    {
        await using var host=new DockToolTests.Host();
        var editor=host.Session.Editor;
        editor.Document.Text="Print(1) Print(2)";
        using var presenter=host.ReplaceStatementPresenter(WorkerIndex);
        editor.CaretOffset=0;
        var first=await presenter.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(first.Outcome,Is.EqualTo("Completed"));
        editor.CaretOffset=14;
        await presenter.InvokeAsync(StatementCommand.RunStatement);
        var before=host.Status.StatusString;
        presenter.Publish(first);
        Assert.That(host.Status.StatusString,Is.EqualTo(before));
        Assert.That(host.Session.Output.Entries.Select(x=>x.Text),Is.EqualTo(new[]{"out: 1","out: 2"}));
    });
    [Test]
    public Task RetirementDuringIssueNotificationStopsTheBatch()=>B1EditorIntegrationTests.Ui(async ()=>{
        await using var h=new DockToolTests.Host();
        var editor=h.Session.Editor;
        editor.Document.Text="Print(,) Print(,) Print(1)";
        editor.CaretOffset=editor.Document.Text.LastIndexOf("Print",StringComparison.Ordinal);
        using var p=h.ReplaceStatementPresenter(WorkerIndex);
        await p.PendingInspection;
        int jobIssues=0;
        ((System.Collections.Specialized.INotifyCollectionChanged)h.Status.Diagnostics).CollectionChanged+=(_,change)=>{
            if(change.NewItems==null)return;
            foreach(var item in change.NewItems.OfType<CryptoWorkBenchAvalonia.Models.DiagnosticDisplayItem>()){
                if(item.ExecutionId.HasValue && item.Category.ToString()=="SyntaxError" && ++jobIssues==1)p.Dispose();
            }
        };
        var result=await p.InvokeAsync(StatementCommand.RunStatement);
        TestContext.Out.WriteLine($"issues={jobIssues} entered={result.Progress.Entered}");
        Assert.That(result.Progress.Entered,Is.EqualTo(1));
        Assert.That(jobIssues,Is.EqualTo(1),"issue delivery continued after presenter retirement");
    });
    [TestCase("RunLine")]
    [TestCase("StepLine")]
    [TestCase("RunSelectedStatements")]
    [TestCase("RunSelectedLines")]
    [TestCase("RunStatement")]
    public async Task ProvenRangeIgnoresUnrelatedTrivia(string name)
    {
        var command = Enum.Parse<StatementCommand>(name);
        foreach (int spaces in new[] { 64, 2_100_000 })
        foreach (int end in new[] { 8, 10 })
        foreach (bool inspect in new[] { false, true })
        {
            var (_, view, control) = Session("Print(1)\r\n" + new string(' ', spaces) + "Print(2)");
            view.Document = view.Document with { Line = new(0, 8), Selection = new(0, end), SelectedLines = new(0, 8) };
            if (inspect) await control.InspectDocumentAsync(view.Document, default);
            var receipt = await control.InvokeAsync(command);
            Assert.That(receipt.Outcome, Is.EqualTo("Completed"));
            Assert.That(receipt.Plan!.Statements.Select(s => s.Span), Is.EqualTo(new[] { new SourceSpan(0, 8) }));
            Assert.That((receipt.Progress.Entered, receipt.Progress.Returned), Is.EqualTo((1, 1)));
            Assert.That(Prints(receipt), Is.EqualTo(new[] { "out: 1" }));
            Assert.That(receipt.After, Is.EqualTo(0));
        }
    }

    [TestCase("Print(\r\n1)\r\nPrint(2)", "Completed", 1)]
    [TestCase("Print(\r\nPrint(2)", "BoundaryUncertain", 0)]
    [TestCase("Print(1)@\nPrint(2)", "SyntaxError", 0)]
    public async Task BoundedLineStillProvesItsWholeTarget(string source, string outcome, int entries)
    {
        var (_, view, control) = Session(source);
        view.Document = view.Document with { Line = new(0, source.IndexOfAny(['\r','\n'])) };
        var result = await control.InvokeAsync(StatementCommand.RunLine);
        Assert.That(result.Outcome, Is.EqualTo(outcome));
        Assert.That(result.Progress.Entered, Is.EqualTo(entries));
        if (entries > 0) Assert.That(Prints(result), Is.EqualTo(new[] { "out: 1" }));
    }

    [TestCase("caret")]
    [TestCase("revision")]
    [TestCase("marker")]
    [TestCase("return")]
    public async Task CompletedStepPreservesNewerEditorIntent(string cutover)
    {
        var (host, view, control) = Session("Print(1) Print(2)");
        void Move(string ignored)
        {
            view.Document = view.Document with { Caret = 13, SelectionGeneration = view.Document.SelectionGeneration + 1 };
            if (cutover == "revision") view.Document = view.Document with { Version = new object() };
            if (cutover is "revision" or "marker") control.DocumentChanged();
        }
        if (cutover == "return") host.AdmissionCheckpoint = phase =>
        {
            if (phase == "statement-evaluation-returned") Move("");
        };
        else OutputOperations.PrintEvent += Move;
        StatementReceipt first;
        try { first = await control.InvokeAsync(StatementCommand.StepStatement); }
        finally { OutputOperations.PrintEvent -= Move; host.AdmissionCheckpoint = null; }
        Assert.That(first.Progress.Returned, Is.EqualTo(1));
        Assert.That(Prints(first), Is.EqualTo(new[]{"out: 1"}));
        Assert.That(view.Document.Caret, Is.EqualTo(13));
        var second = await control.InvokeAsync(StatementCommand.StepStatement);
        Assert.That(second.Progress.Entered, Is.EqualTo(1));
        Assert.That(second.Plan!.Statements.Single().Span.Start, Is.EqualTo(9));
        Assert.That(Prints(second), Is.EqualTo(new[]{"out: 2"}));
    }

    [TestCase(127)]
    [TestCase(128)]
    [TestCase(129)]
    [TestCase(512)]
    public async Task ColdAndIndexedStepReachSameEof(int whitespace)
    {
        string source = "Print(1)" + new string(' ', whitespace) + "\r\n";
        foreach (bool indexed in new[]{false,true})
        {
            var (_, view, control) = Session(source);
            if (indexed) await control.InspectDocumentAsync(view.Document, default);
            var last = await control.InvokeAsync(StatementCommand.StepStatement);
            Assert.That(Prints(last), Is.EqualTo(new[]{"out: 1"}));
            Assert.That(last.Next.Kind, Is.EqualTo(PositionKind.End));
            Assert.That((await control.InvokeAsync(StatementCommand.StepStatement)).Progress.Entered, Is.Zero);
        }
    }

    [TestCase("Print(")]
    [TestCase("Print(2)")]
    public async Task TrailingTriviaDoesNotInventTarget(string suffix)
    {
        var (_,_,control) = Session("Print(1)" + new string(' ', 129) + suffix);
        var first = await control.InvokeAsync(StatementCommand.StepStatement);
        Assert.That(Prints(first), Is.EqualTo(new[]{"out: 1"}));
        var second = await control.InvokeAsync(StatementCommand.StepStatement);
        if (suffix == "Print(2)") Assert.That(Prints(second), Is.EqualTo(new[]{"out: 2"}));
        else Assert.That((second.Job,second.Progress.Entered), Is.EqualTo(((Guid?)null,0)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task IdenticalIndexRetriesInterruptedPreflight(bool reset)
    {
        var (host,view,_) = Session("Print(1)");
        await host.ExecuteSubmissionAsync("VAR old=2",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        int starts = 0;
        var control = new StatementController(host, view, (_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)),
            text => new RevisionStatementIndex(text, DesktopWorker, p => { if (++starts == 1) { p.Kill(); p.WaitForExit(); } }));
        var command = reset ? StatementCommand.ResetAndRunAll : StatementCommand.RunStatement;
        var failed = await control.InvokeAsync(command);
        Assert.That((failed.Outcome, failed.Progress.Entered, view.Confirmations, host.Store.Revision),
            Is.EqualTo(("AnalysisUnavailable",0,0,1L)));
        var success = await control.InvokeAsync(command);
        Assert.That(Prints(success), Is.EqualTo(new[]{"out: 1"}));
        Assert.That(starts, Is.EqualTo(2));
        Assert.That(success.ResetCommitted, Is.EqualTo(reset));
        Assert.That(view.Confirmations, Is.EqualTo(reset ? 1 : 0));
    }

    [TestCase("hex")]
    [TestCase("base64")]
    [TestCase("quoted")]
    public async Task LargeScalarRunsThroughSameEvaluator(string kind)
    {
        string body = new('A', 500000);
        string literal = kind == "hex" ? "0x("+body+")" : kind == "base64" ? "b64("+body+")" : "\""+body+"\"";
        string source = "VAR payload="+literal;
        var (legacy,_,_) = Session(source);
        var ordinary = await legacy.ExecuteSubmissionAsync(source,(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        var (host,_,control) = Session(source);
        var result = await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(result.Execution!.Outcome, Is.EqualTo(ordinary.Outcome));
        Assert.That((result.Outcome,result.Progress.Returned), Is.EqualTo(("Completed",1)));
        Assert.That(host.Store.Get("payload").Value == legacy.Store.Get("payload").Value, Is.True);
        Assert.That(result.Plan!.ResponseBytes, Is.LessThan(1024));
    }

    [TestCase(17)]
    [TestCase(40)]
    public async Task NestedSourceReachesTheSameSemanticDecisionAsLegacy(int depth)
    {
        string source=string.Concat(Enumerable.Repeat("Print(",depth))+"1"+new string(')',depth);
        var (legacy,_,_)=Session(source);
        var before=await legacy.ExecuteSubmissionAsync(source,(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        var (_,_,control)=Session(source);
        var result=await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(result.Plan!.Outcome,Is.EqualTo(AnalysisOutcome.Certified));
        Assert.That(result.Progress.Entered,Is.EqualTo(1));
        Assert.That(result.Execution!.Outcome,Is.EqualTo(before.Outcome));
        Assert.That(result.Execution.Diagnostics.Select(d=>d.DiagnosticCode),Is.EqualTo(before.Diagnostics.Select(d=>d.DiagnosticCode)));
        Assert.That(Prints(result),Is.EqualTo(before.Output.Select(o=>o.Text)));
    }

    [Test]
    public Task DockShutdownDrainsPendingAnalysisBeforeAdmission() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host=new DockToolTests.Host();
        Assert.That(host.Session.LoadText(host.Service.CaptureSaveIntent()!,"Print(1)"),Is.True);
        var started=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release=new ManualResetEventSlim();
        using var dock=host.ReplaceStatementPresenter(source=>
            new RevisionStatementIndex(source,DesktopWorker,process=>
            {
                started.TrySetResult(process.Id);
                if(!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }));
        var operation=dock.InvokeAsync(StatementCommand.RunAll);
        int pid=await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            host.Service.BeginShutdown();
            dock.Dispose();
        }
        finally { release.Set(); }
        var receipt=await operation.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(receipt.Job,Is.Null);
        Assert.That(receipt.Progress.Entered,Is.Zero);
        Assert.That(receipt.Outcome,Is.EqualTo("Cancelled"));
        Assert.That(host.Session.Output.Entries,Is.Empty);
        Assert.Throws<ArgumentException>(()=>System.Diagnostics.Process.GetProcessById(pid));
    });

    [Test]
    public Task DockRunAndStepLatencyOnCertifiedRevision() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host=new DockToolTests.Host();
        var text=string.Join(" ",Enumerable.Repeat("Print(1)",24));
        Assert.That(host.Session.LoadText(host.Service.CaptureSaveIntent()!,text),Is.True);
        host.Session.Editor.CaretOffset=0;
        using var dock=host.ReplaceStatementPresenter(WorkerIndex);
        async Task Measure(StatementCommand command,string phase)
        {
            var clock=System.Diagnostics.Stopwatch.StartNew();
            var result=await dock.InvokeAsync(command);
            clock.Stop();
            Assert.That(result.Progress.Returned,Is.EqualTo(1));
            Assert.That(Prints(result),Is.EqualTo(new[]{"out: 1"}));
            TestContext.Out.WriteLine($"latency command={command} phase={phase} ms={clock.Elapsed.TotalMilliseconds:F3} regions={result.Plan!.ParsedRegions} requestBytes={result.Plan.RequestBytes}");
        }
        await Measure(StatementCommand.RunStatement,"cold");
        Assert.That((await dock.InvokeAsync(StatementCommand.RunAll)).Progress.Returned,Is.EqualTo(24));
        host.Session.Editor.CaretOffset=0;
        for(int i=0;i<12;i++) await Measure(StatementCommand.StepStatement,"indexed");
        for(int i=0;i<12;i++) await Measure(StatementCommand.RunStatement,"indexed");
    });

    [Test]
    public async Task EmptyRunAndPureResetHaveSeparateNoOpReceipts()
    {
        var (host,view,control) = Session("");
        var run = await control.InvokeAsync(StatementCommand.RunAll);
        Assert.That((run.Outcome,run.Progress.Entered,run.Next.Kind),Is.EqualTo(("Completed",0,PositionKind.End)));
        var reset = await control.InvokeAsync(StatementCommand.ResetState);
        Assert.That(reset.ResetCommitted,Is.True);
        Assert.That(reset.AfterClear,Is.EqualTo(0));
        Assert.That(reset.StateChanged,Is.False);
        Assert.That(reset.Plan!.ParsedRegions,Is.Zero);
        Assert.That((host.Store.Revision,view.Confirmations),Is.EqualTo((0L,0)));
    }

    [Test]
    public async Task UnavailableWorkerCannotPromptOrClearButPureResetNeedsNoParser()
    {
        var (host,view,_) = Session("Print(1)");
        var control = new StatementController(host,view,(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)),
            source => new RevisionStatementIndex(source, Path.Combine(TestContext.CurrentContext.TestDirectory,"absent-worker")));
        await host.ExecuteSubmissionAsync("VAR old=1",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        var refused = await control.InvokeAsync(StatementCommand.ResetAndRunAll);
        Assert.That((refused.Outcome,refused.Job,view.Confirmations),Is.EqualTo(("AnalysisUnavailable",(Guid?)null,0)));
        Assert.That(host.Store.Contains("old"),Is.True);
        var pure=await control.InvokeAsync(StatementCommand.ResetState);
        Assert.That((pure.ResetCommitted,pure.Plan!.ParsedRegions,view.Confirmations),Is.EqualTo((true,0,1)));
        Assert.That(host.Store.Contains("old"),Is.False);
    }

    [Test]
    public async Task FileAndPrintCommitBeforeDuplicateWithSideEffectingInitializer()
    {
        string file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
        try
        {
            string source=$"PATH dest=\"{file.Replace('\\','/')}\"\nVAR x=2 Save(dest,x) Print(x) VAR x=Print(9) Print(3)";
            var (host,_,control)=Session(source);
            var receipt=await control.InvokeAsync(StatementCommand.RunAll);
            Assert.That(receipt.Outcome,Is.EqualTo("Aborted"));
            Assert.That(receipt.Progress.Returned,Is.EqualTo(4));
            Assert.That(receipt.Progress.Entered,Is.EqualTo(5));
            Assert.That(receipt.Execution!.Diagnostics.Select(x=>x.DiagnosticCode.ToString()),Is.EqualTo(new[]{"InvalidDeclaration"}));
            Assert.That(Prints(receipt),Is.EqualTo(new[]{"out: 2"}));
            Assert.That(File.ReadAllBytes(file),Is.Not.Empty);
            Assert.That(host.Store.Get("x").Value,Is.EqualTo("2"));
        }
        finally { File.Delete(file); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SecureCallbackStopKeepsPriorEffectsAndAdmissionUntilDrain(bool cleanupFault)
    {
        var (host,view,_) = Session("VAR data=2 Print(data) SecureSave(path,data) Print(3)");
        var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
        host.Store.Add(new PathVariableDeclaration {Id="path",Type=new CryptoTypePath(),Value=file});
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PasswordResponse> Wait(object sender,PasswordRequestEventArgs request)
        {
            using var observe = request.CancellationToken.Register(() =>
            {
                cancelled.TrySetResult();
                if (cleanupFault) throw new InvalidOperationException("callback cleanup fixture");
            });
            arrived.TrySetResult();
            await drain.Task;
            return PasswordResponse.UserCancelled(request.RequestId);
        }
        var control = new StatementController(host,view,Wait,WorkerIndex);
        var operation = control.InvokeAsync(StatementCommand.RunAll);
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            view.Document = view.Document with { Caret = 1, SelectionGeneration = 1 };
            control.Stop();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(host.IsBusy,Is.True);
            Assert.That(operation.IsCompleted,Is.False);
        }
        finally {drain.TrySetResult();}
        var receipt=await operation;
        Assert.That(receipt.Outcome,Is.EqualTo("Cancelled"));
        Assert.That((receipt.Progress.Entered,receipt.Progress.Returned),Is.EqualTo((3,2)));
        Assert.That(Prints(receipt),Is.EqualTo(new[]{"out: 2"}));
        Assert.That(receipt.Next.Offset, Is.EqualTo(receipt.Plan!.Statements[2].Span.Start));
        Assert.That(receipt.Interrupted,Is.Not.Null);
        Assert.That(receipt.FirstUnentered,Is.Not.Null);
        Assert.That(receipt.CleanupFailed,Is.EqualTo(cleanupFault));
        Assert.That(host.Store.Get("data").Value,Is.EqualTo("2"));
        Assert.That(File.Exists(file),Is.False);
        Assert.That(host.IsBusy,Is.False);
    }

    [Test]
    public async Task AllSelectionStepsAndBackwardJumpUseOneLiveStore()
    {
        var (host,view,control) = Session("VAR a=1 Print(a) a=2");
        var all = await control.InvokeAsync(StatementCommand.RunAll);
        Assert.That(Prints(all),Is.EqualTo(new[]{"out: 1"}));
        Assert.That(all.Progress.ReturnedRevisions,Is.EqualTo(new long[]{1,1,2}));
        Assert.That(all.Next.Kind,Is.EqualTo(PositionKind.End));
        var repeat = await control.InvokeAsync(StatementCommand.RunAll);
        Assert.That(repeat.Outcome,Is.EqualTo("Aborted"));
        Assert.That(repeat.Execution!.Diagnostics.Single().DiagnosticCode.ToString(),Is.EqualTo("InvalidDeclaration"));
        Assert.That(repeat.Interrupted,Is.EqualTo(new SourceSpan(0,7)));
        Assert.That(host.Store.Get("a").Value,Is.EqualTo("2"));
        view.Document = view.Document with { Selection = new(14,15) };
        var selection = await control.InvokeAsync(StatementCommand.RunSelectedStatements);
        Assert.That(view.Displayed,Is.EqualTo(new[]{new SourceSpan(8,16)}));
        Assert.That(Prints(selection),Is.EqualTo(new[]{"out: 2"}));
        Assert.That(selection.After,Is.EqualTo(2));
        view.Document = view.Document with { Caret = 14 };
        // The entire physical line includes the declaration and therefore aborts on its duplicate.
        var line = await control.InvokeAsync(StatementCommand.StepLine);
        Assert.That(line.Outcome,Is.EqualTo("Aborted"));
        Assert.That(line.Progress.Entered,Is.EqualTo(1));
        view.Document = view.Document with { Caret = 14, SelectionGeneration = 3 };
        Assert.That((await control.InvokeAsync(StatementCommand.StepStatement)).Progress.Returned,Is.EqualTo(1));
    }

    [Test]
    public async Task LineSelectionUsesStartBucketsAndHalfOpenEndpoints()
    {
        var (_,view,control) = Session("Print(\n 1) Print(2)\n\nPrint(3)");
        view.Document=view.Document with { Line=new(7,19),SelectedLines=new(0,19),Selection=new(1,20),Caret=8 };
        Assert.That(Prints(await control.InvokeAsync(StatementCommand.RunStatement)),Is.EqualTo(new[]{"out: 1"}));
        Assert.That(Prints(await control.InvokeAsync(StatementCommand.RunLine)),Is.EqualTo(new[]{"out: 2"}));
        Assert.That(Prints(await control.InvokeAsync(StatementCommand.RunSelectedLines)),Is.EqualTo(new[]{"out: 1","out: 2"}));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OriginalRegionalWitnessReachesAdmittedRunner(bool suffix)
    {
        var source = suffix ? "Print(,)\r\nPrint(0x(02))" : "Print(0x(01)) " +
            string.Concat(Enumerable.Repeat("Print(",512)) + "0x(02)" + new string(')',512);
        var (_,view,control) = Session(source);
        view.Document=view.Document with { Caret=suffix?11:2 };
        var receipt = await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(receipt.Job,Is.Not.Null);
        Assert.That(receipt.Progress.Returned,Is.EqualTo(1));
        Assert.That(Prints(receipt),Is.EqualTo(new[]{suffix?"out: 0x(02)":"out: 0x(01)"}));
        Assert.That(view.Displayed.Single(),Is.EqualTo(suffix?new SourceSpan(10,23):new SourceSpan(0,13)));
        Assert.That(receipt.Execution!.Output.Single().Source!.Line,Is.EqualTo(suffix?2:1));
        Assert.That(receipt.Plan!.Issues.Count,Is.EqualTo(suffix?1:0));
        Assert.That(receipt.After,Is.Zero);
        TestContext.Out.WriteLine($"span={view.Displayed.Single()} bytesUTF16={source.Length*2} examined={receipt.Plan.ExaminedUnits} parses={receipt.Plan.ParsedRegions} returned={receipt.Progress.Returned} output={Prints(receipt).Single()}");
    }

    [Test]
    public async Task PrefixAfterBackgroundRefusalTailEditAndCacheHitEntersOncePerJob()
    {
        string tail = string.Concat(Enumerable.Repeat("Print(",512)) + "1" + new string(')',512);
        var (_,view,control) = Session("Print(0x(01)) " + tail);
        var background = control.InspectDocumentAsync(view.Document,default);
        var cold = await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That((await background)!.Outcome,Is.EqualTo(AnalysisOutcome.ResourceLimit));
        var warm = await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(warm.Plan,Is.SameAs(cold.Plan));
        view.Document=view.Document with {Version=new object(),Text="Print(0x(01)) "+tail+" "};
        control.DocumentChanged();
        var edited=await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(edited.Plan,Is.Not.SameAs(warm.Plan));
        Assert.That(new[]{cold.Job,warm.Job,edited.Job}.Distinct().Count(),Is.EqualTo(3));
        foreach (var item in new[]{cold,warm,edited})
        {
            Assert.That((item.Progress.Entered,item.Progress.Returned),Is.EqualTo((1,1)));
            Assert.That(Prints(item),Is.EqualTo(new[]{"out: 0x(01)"}));
            Assert.That(item.Plan!.ExaminedUnits,Is.LessThan(30));
            Assert.That(item.Displayed!.Version,Is.SameAs(item.Source.Version));
        }
    }

    [Test]
    public async Task SelectionAndStepsRespectExclusiveEndAndPhysicalLine()
    {
        var (_,view,control)=Session("Print(1)  Print(2) Print(3)\n\nPrint(4)");
        view.Document=view.Document with {Selection=new(2,19),Caret=2};
        var selection=await control.InvokeAsync(StatementCommand.RunSelectedStatements);
        Assert.That(Prints(selection),Is.EqualTo(new[]{"out: 1","out: 2"}));
        Assert.That(selection.Displayed!.Selection,Is.EqualTo(new SourceSpan(0,18)));
        view.Document=view.Document with {Caret=9,Selection=new(9,9)};
        Assert.That((await control.InvokeAsync(StatementCommand.RunStatement)).Outcome,Is.EqualTo("NoTarget"));
        view.Document=view.Document with {Caret=14,Line=new(0,27)};
        Assert.That(Prints(await control.InvokeAsync(StatementCommand.StepLine)),Is.EqualTo(new[]{"out: 1","out: 2","out: 3"}));
        var last=await control.InvokeAsync(StatementCommand.StepStatement);
        Assert.That(Prints(last),Is.EqualTo(new[]{"out: 4"}));
        Assert.That(control.Available(StatementCommand.StepStatement,view.Document),Is.False);
    }

    [Test]
    public async Task ResourceRejectedInteriorSuppressesBothSelectionEndpoints()
    {
        string text="Print(1) "+string.Concat(Enumerable.Repeat("Print(",257))+"2"+new string(')',257)+" Print(3)";
        var (host,view,control)=Session(text);
        view.Document=view.Document with {Selection=new(1,text.Length-1)};
        var receipt=await control.InvokeAsync(StatementCommand.RunSelectedStatements);
        Assert.That((receipt.Outcome,receipt.Progress.Entered,host.Store.Revision),Is.EqualTo(("ResourceLimit",0,0L)));
        Assert.That(receipt.Displayed,Is.Null);
        Assert.That(receipt.Job,Is.Null);
        Assert.That(receipt.Plan!.Statements,Is.Empty);
    }

    [TestCase("Print(1) Print(,) Print(3)")]
    [TestCase("Print(1) Print(\nPrint(3)")]
    [TestCase("Print(1) @ Print(3)")]
    public async Task DamagedSelectionCannotExecuteItsPrefix(string source)
    {
        var (_,view,control) = Session(source);
        view.Document=view.Document with { Selection=new(0,source.Length) };
        var receipt=await control.InvokeAsync(StatementCommand.RunSelectedStatements);
        Assert.That(receipt.Progress.Entered,Is.Zero);
        Assert.That(receipt.Job,Is.Null);
        Assert.That(receipt.Plan!.Statements,Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidResetPreflightPreservesStateMarkerAndFile(bool resource)
    {
        string text=resource? "Print(1) "+string.Concat(Enumerable.Repeat("Print(",257))+"1"+new string(')',257):"Print(1) Print(";
        var (host,view,control)=Session(text);
        await host.ExecuteSubmissionAsync("VAR old=2",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        var before=view.Document;
        var root=host.Store.Get("old");
        var path=Path.GetTempFileName();
        try
        {
            File.WriteAllText(path,text);
            var bytes=File.ReadAllBytes(path);
            var res=await control.InvokeAsync(StatementCommand.ResetAndRunAll);
            Assert.That(res.Plan!.Outcome,Is.EqualTo(resource?AnalysisOutcome.ResourceLimit:AnalysisOutcome.SyntaxError));
            Assert.That(view.Document,Is.EqualTo(before));
            Assert.That((view.Confirmations,res.ResetCommitted,res.Progress.Entered),(Is.EqualTo((0,false,0))));
            Assert.That(host.Store.Get("old"),Is.SameAs(root));
            Assert.That(host.Store.Revision,Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(path),Is.EqualTo(bytes));
            var pure=await control.InvokeAsync(StatementCommand.ResetState);
            Assert.That(pure.ResetCommitted,Is.True);
            Assert.That(host.Store.Contains("old"),Is.False);
            Assert.That(pure.AfterClear,Is.EqualTo(2));
        }
        finally {File.Delete(path);}
    }

    [TestCase("decline")]
    [TestCase("version")]
    [TestCase("state")]
    [TestCase("stop")]
    public async Task ResetDialogDoesNotHoldAdmissionAndAStaleAnswerCannotClear(string change)
    {
        var (host,view,control)=Session("VAR newName=3");
        await host.ExecuteSubmissionAsync("VAR old=2",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        view.Consent=change!="decline";
        view.BeforeConfirm=()=>
        {
            Assert.That(host.IsBusy,Is.False);
            if(change=="version")view.Document=view.Document with { Version=new object() };
            if(change=="state")host.Mutate(()=>host.Store.Get("old").Value="4");
            if(change=="stop")control.Stop();
        };
        var res=await control.InvokeAsync(StatementCommand.ResetAndRunAll);
        Assert.That(view.Confirmations,Is.EqualTo(1));
        Assert.That(res.ResetCommitted,Is.False);
        Assert.That(res.Progress.Entered,Is.Zero);
        Assert.That(host.Store.Contains("old"),Is.True);
        Assert.That(host.Store.Contains("newName"),Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DisplayTicketExpiresEvenWhenTextIsIdentical(bool replaceRevision)
    {
        var (_,view,control)=Session("Print(1) Print(1)");
        view.Document=view.Document with { Selection=new(7,8) };
        view.AfterDisplay=()=>view.Document=replaceRevision?view.Document with { Version=new object() }:
            view.Document with { SelectionGeneration=view.Document.SelectionGeneration+1 };
        var res=await control.InvokeAsync(StatementCommand.RunSelectedStatements);
        Assert.That(res.Outcome,Is.EqualTo("Stale"));
        Assert.That(res.Job,Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StopAtOutputHasExactReturnedPrefix(bool late)
    {
        var (_,_,control)=Session(late?"Print(1)":"Print(1) Print(2)");
        void Cancel(string _) => control.Stop();
        OutputOperations.PrintEvent+=Cancel;
        try
        {
            var res=await control.InvokeAsync(StatementCommand.RunAll);
            Assert.That(res.StopRequested,Is.True);
            Assert.That(res.Outcome,Is.EqualTo(late?"Completed":"Cancelled"));
            Assert.That(res.Progress.Returned,Is.EqualTo(1));
            Assert.That(res.Progress.Entered,Is.EqualTo(1));
            Assert.That(late?res.Next.Kind==PositionKind.End:res.Next.Offset==9,Is.True);
        }
        finally {OutputOperations.PrintEvent-=Cancel;}
    }

    [Test]
    public async Task ResetCutoverSurvivesStopAndSemanticContinuationUsesCoreRules()
    {
        var (host,_,control)=Session("VAR r=Check(0x(AABB)) VAR r=2 Print(r)");
        await host.ExecuteSubmissionAsync("VAR old=2",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        host.AdmissionCheckpoint=phase=>{if(phase=="statement-reset-committed")control.Stop();};
        var interrupted=await control.InvokeAsync(StatementCommand.ResetAndRunAll);
        Assert.That(interrupted.ResetCommitted,Is.True);
        Assert.That(interrupted.Progress.Entered,Is.Zero);
        Assert.That(host.Store.Contains("old"),Is.False);
        host.AdmissionCheckpoint=null;
        var res=await control.InvokeAsync(StatementCommand.ResetAndRunAll);
        Assert.That(res.Progress.Returned,Is.EqualTo(3));
        Assert.That(Prints(res),Is.EqualTo(new[]{"out: 2"}));
        Assert.That(res.Execution!.Diagnostics.Single().DiagnosticCode.ToString(),Is.EqualTo("KeyCheckValueNotFound"));
    }

    private sealed class CaptureFault : VariableDeclaration
    {
        internal bool Broken=true;
        public override string Value {get=>Broken?throw new InvalidOperationException("fixture"):"";set{}}
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeliveryFailuresPreserveEvaluationAndCoreRevision(bool capture)
    {
        var (host,view,control)=Session("VAR prior=1 Print(prior)");
        var fault=new CaptureFault {Id="metadata"};
        if(capture)host.Store.Add(fault);else view.ThrowOnPublish=true;
        var res=await control.InvokeAsync(StatementCommand.RunAll);
        Assert.That(res.Execution!.CaptureFailed,Is.EqualTo(capture));
        Assert.That(res.PresentationFailed,Is.EqualTo(!capture));
        Assert.That(res.Progress.Returned,Is.EqualTo(2));
        Assert.That(res.Next.Kind,Is.EqualTo(PositionKind.End));
        Assert.That(host.Store.Get("prior").Value,Is.EqualTo("1"));
        fault.Broken=false;
        Assert.That(host.Refresh().Select(x=>x.Identifier),Does.Contain("prior"));
    }
    [Test]
    public Task McpLeaseAndGuiPlanCannotAcquireEachOthersEditor() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var h = new B1EditorIntegrationTests.Host("Print(1)");
        h.Service.ActivateMcp();
        var caller = h.Service.IssueCredential("statement-fixture", WorkbenchAutomationService.LocalCaller.Permissions.Add(AutomationPermissions.EditorControl));
        var original = h.Registration.Snapshot();
        var view = new Presenter(original.Text);
        view.Document = view.Document with { Editor=original.EditorId,Version=h.Editor.Document.Version };
        var control = new StatementController(h.Service,view,(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)), WorkerIndex);
        AcquireEditorV2 Acquire() => new("2",h.Service.InstanceId,original.EditorId,Guid.NewGuid(),original.Revision);
        var lease = (await h.Service.AcquireEditorAsync(caller,Acquire(),default)).Result!;
        try
        {
            var denied = await control.InvokeAsync(StatementCommand.RunAll);
            Assert.That(denied.Outcome,Is.EqualTo("Busy"));
            Assert.That(denied.Job,Is.Null);
        }
        finally { await h.Service.ReleaseEditorAsync(caller,new("2",h.Service.InstanceId,original.EditorId,lease.LeaseId),default); }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Hold(string value)
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }
        OutputOperations.PrintEvent += Hold;
        try
        {
            var running = control.InvokeAsync(StatementCommand.RunAll);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That((await h.Service.AcquireEditorAsync(caller,Acquire(),default)).Error?.Code,Is.EqualTo(AutomationErrorCode.Busy));
                Assert.That((await h.Service.GetVariablesAsync(caller,default)).Data!.Stale,Is.True);
                Assert.That((await control.InvokeAsync(StatementCommand.RunAll)).Outcome,Is.EqualTo("Busy"));
            }
            finally { release.Set(); }
            Assert.That((await running).Outcome,Is.EqualTo("Completed"));
        }
        finally {OutputOperations.PrintEvent -= Hold;release.Set();}
    });

    [Test]
    public async Task NestedDiagnosticKeepsOriginAndPositionWithoutChangingWireProjection()
    {
        var (_,view,control)=Session("Print(\"😀\")\rPrint(\r\n Unknown())");
        view.Document=view.Document with { Caret=13 };
        var receipt=await control.InvokeAsync(StatementCommand.RunStatement);
        Assert.That(receipt.Outcome,Is.EqualTo("Aborted"));
        var result=receipt.Execution!;
        var diagnostic=result.Diagnostics.First(x=>x.Location?.FunctionName=="Unknown");
        Assert.That(diagnostic.Location!.ParentOperationId,Is.Not.Null);
        Assert.That(result.ResolveLocation!(diagnostic.Location),Is.EqualTo(new CryptoScript.Model.Ast.SourcePosition(3,2)));
    }
    [Test]
    public async Task RetiredConfirmationCannotClearReopenedEditorWithSameId()
    {
        var (original,old,controller)=Session("VAR newName=1");
        var (replacement,fresh,_)=Session("VAR newName=1");
        fresh.Document=fresh.Document with { Editor=old.Document.Editor };
        await original.ExecuteSubmissionAsync("VAR saved=1",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        await replacement.ExecuteSubmissionAsync("VAR saved=2",(_,q)=>Task.FromResult(PasswordResponse.UserCancelled(q.RequestId)));
        old.BeforeConfirm=()=>old.Live=false;
        var result=await controller.InvokeAsync(StatementCommand.ResetAndRunAll);
        Assert.That(result.Outcome,Is.EqualTo("Stale"));
        Assert.That(result.Job,Is.Null);
        Assert.That(result.ResetCommitted,Is.False);
        Assert.That(original.Store.Get("saved").Value,Is.EqualTo("1"));
        Assert.That(replacement.Store.Get("saved").Value,Is.EqualTo("2"));
        Assert.That(result.Session,Is.Not.EqualTo(replacement.Store.SessionGeneration));
    }

    [Test]
    public Task ColdPureResetUsesIndependentDocumentProbeAfterClear() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        Assert.That(host.Session.LoadText(host.Service.CaptureSaveIntent()!,"  Print(1)"),Is.True);
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        var reset = await presenter.InvokeAsync(StatementCommand.ResetState);
        Assert.That(reset.ResetCommitted,Is.True);
        Assert.That(reset.Next,Is.EqualTo(new StatementPosition(PositionKind.At,2)));
        Assert.That(reset.Progress.Entered,Is.Zero);
        Assert.That(host.Session.Output.Entries,Is.Empty);
    });

    [Test]
    public Task DockRecapturesAfterInitialProjectionFaultWithoutReplaying() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host=new DockToolTests.Host();
        Assert.That(host.Session.LoadText(host.Service.CaptureSaveIntent()!,"Print(1)"),Is.True);
        var fault = new TransientCaptureFault {Id="transient"};
        host.Service.Mutate(()=>host.Service.Store.Add(fault));
        fault.Armed=true;
        using var presenter=host.ReplaceStatementPresenter(WorkerIndex);
        var receipt=await presenter.InvokeAsync(StatementCommand.RunAll);
        Assert.That(receipt.Execution!.CaptureFailed,Is.True);
        Assert.That(receipt.ProjectionRecaptured,Is.True);
        Assert.That(host.Variables.IsSnapshotStale,Is.False);
        Assert.That(host.Variables.DataVariables.Select(v=>v.Identifier),Does.Contain("transient"));
        Assert.That(host.Session.Output.Entries.Count,Is.EqualTo(1));
        Assert.That(receipt.Progress.Returned,Is.EqualTo(1));
    });

    [Test]
    public Task LiveDockDiagnosticsFollowEditsAndPreserveHistory() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var editor = host.Session.Editor;
        editor.Document.Text = "Print(missing)";
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        await presenter.InvokeAsync(StatementCommand.RunAll);
        var historical = host.Status.Diagnostics.ToArray();
        Assert.That(historical, Is.Not.Empty);
        int notifications = 0;
        ((System.Collections.Specialized.INotifyCollectionChanged)host.Status.Diagnostics).CollectionChanged += (_,_) => notifications++;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        long allocated = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        int handles = process.HandleCount;
        var times = new List<double>();
        foreach (int i in Enumerable.Range(1,48))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            editor.Document.Text = "Print(" + new string(' ', i);
            await presenter.PendingInspection.WaitAsync(TimeSpan.FromSeconds(8));
            var live = host.Status.Diagnostics.Except(historical).Single();
            Assert.That(live.SourceRevision, Is.SameAs(editor.Document.Version));
            Assert.That(historical.All(host.Status.Diagnostics.Contains), Is.True);
            editor.Document.Text = "Print(1)" + new string(' ', i);
            Assert.That(host.Session.NavigateDiagnostic(live).ToString(), Is.EqualTo("Stale"));
            await presenter.PendingInspection.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.That(host.Status.Diagnostics, Is.EqualTo(historical));
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        process.Refresh();
        TestContext.Out.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { pairs = times.Count, p50ms = times[23],
            p95ms = times[45], maxMs = times[^1], notifications, host.Status.RetainedPublications, versions = host.Status.Diagnostics.Select(d => d.SourceRevision).Distinct().Count(),
            allocated = GC.GetTotalAllocatedBytes(true)-allocated, cpuMs = (process.TotalProcessorTime-cpu).TotalMilliseconds,
            handles, finalHandles = process.HandleCount, process.PeakWorkingSet64, process.PrivateMemorySize64 }));
        Assert.That(notifications,Is.EqualTo(96));
        Assert.That(host.Status.RetainedPublications,Is.EqualTo(1));
    });

    [TestCase(false)]
    [TestCase(true)]
    public Task DockMenuInspectionsLeaveForegroundCapacity(bool full) => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var editor = host.Session.Editor;
        editor.Document.Text = "Print(1) " + (full ? "Print(2)" : string.Concat(Enumerable.Repeat("Print(",257)) + "1" + new string(')',257));
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        if (full) await presenter.PendingInspection;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 4; ++i)
        {
            editor.CaretOffset = 13+i;
            bool available = await presenter.InspectTargetAsync(StatementCommand.RunStatement,presenter.Capture(),default);
            Assert.That(available, Is.EqualTo(full));
        }
        editor.CaretOffset = 0;
        var result = await presenter.InvokeAsync(StatementCommand.RunStatement);
        Assert.That((result.Progress.Returned,Prints(result).Single()),Is.EqualTo((1,"out: 1")));
        TestContext.Out.WriteLine($"full={full} elapsedMs={timer.Elapsed.TotalMilliseconds} foregroundWork={result.Plan!.Work}");
    });

    [Test]
    public Task DockPersistentCaptureFailureInhibitsVariableWrites() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        host.Session.Editor.Document.Text = "Print(1)";
        await host.Session.ViewModel.ParseLineAsync("VAR retained=1");
        var row = host.Variables.DataVariables.Single(v => v.Identifier == "retained");
        host.Variables.SelectedVariable = row;
        var fault = new CaptureFault { Id="fault", Broken=false };
        host.Service.Mutate(() => host.Service.Store.Add(fault));
        fault.Broken=true;
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        var result = await presenter.InvokeAsync(StatementCommand.RunAll);
        Assert.That((result.Execution!.CaptureFailed,result.ProjectionRecaptured,host.Variables.IsSnapshotStale),Is.EqualTo((true,false,true)));
        Assert.That(host.Variables.InspectorSelection(), Is.Null);
        var before = host.Service.Store.Revision;
        row.Value = "2";
        host.Variables.ModifyValueCommand.Execute(row);
        Assert.That((host.Service.Store.Revision,host.Service.Store.Get("retained").Value),Is.EqualTo((before,"1")));
        Assert.That(result.Progress.Returned,Is.EqualTo(1));
        Assert.That(host.Session.Output.Entries.Count, Is.EqualTo(1));
    });

    [Test]
    public Task DockLateReceiptPreservesNewerProjectionAndStatus() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        host.Session.Editor.Document.Text = "VAR original=1 Print(1)";
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        var first = await presenter.InvokeAsync(StatementCommand.RunAll);
        host.Session.Editor.Document.Text = "VAR newer=2";
        await presenter.InvokeAsync(StatementCommand.RunAll);
        host.Status.StatusString = "newer status";
        presenter.Publish(first);
        Assert.That(host.Variables.DataVariables.Select(v=>v.Identifier),Does.Contain("newer"));
        Assert.That(host.Status.StatusString,Is.EqualTo("newer status"));
        Assert.That(host.Session.Output.Entries.Count,Is.EqualTo(1));
        var oldDocument = host.Session.Editor.Document;
        host.Session.Editor.Document = new AvaloniaEdit.Document.TextDocument(oldDocument.Text);
        Assert.That(first.Source.DestinationCurrent!(),Is.False);
        host.Status.StatusString = "newer status";
        presenter.Publish(first);
        Assert.That(host.Status.StatusString,Is.EqualTo("newer status"));
    });

    [Test]
    public Task ReentrantNewerProjectionCannotLoseHistoricalOutput() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        host.Session.Editor.Document.Text = "VAR a=1 Print(1) Print(2)";
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        var changes = (System.Collections.Specialized.INotifyCollectionChanged)host.Session.Output.Entries;
        void Newer(object? sender,System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
        {
            changes.CollectionChanged -= Newer;
            host.Variables.ApplyVariables([]);
            host.Status.StatusString = "new projection";
        }
        changes.CollectionChanged += Newer;
        var receipt = await presenter.InvokeAsync(StatementCommand.RunAll);
        Assert.That(receipt.Progress.Returned,Is.EqualTo(3));
        Assert.That(host.Session.Output.Entries.Select(x=>x.Text),Is.EqualTo(new[]{"out: 1","out: 2"}));
        Assert.That(host.Variables.DataVariables,Is.Empty);
        Assert.That(host.Status.StatusString,Is.EqualTo("new projection"));
    });

    [TestCase(1)]
    [TestCase(128)]
    [TestCase(1024)]
    public async Task VariableCountPreservesCaretTargeting(int count)
    {
        var (host,view,control) = Session("Print(1)");
        for (int i=0;i<count;i++) host.Store.Add(new CaptureFault {Id="v"+i, Broken=false});
        foreach (var cmd in new[]{StatementCommand.RunStatement, StatementCommand.StepStatement})
        {
            var samples = new List<double>();
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            long allocated = GC.GetTotalAllocatedBytes(true);
            var cpu = process.TotalProcessorTime;
            for (int i=0;i<7;i++)
            {
                view.Document = view.Document with { Caret = i % 6, SelectionGeneration = view.Document.SelectionGeneration + 1 };
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var result = await control.InvokeAsync(cmd);
                Assert.That(result.Progress.Returned,Is.EqualTo(1));
                samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            TestContext.Out.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { count, command=cmd.ToString(),
                medianMs=samples[3], p95ms=samples[^1], maxMs=samples[^1], allocated=GC.GetTotalAllocatedBytes(true)-allocated,
                cpuMs=(process.TotalProcessorTime-cpu).TotalMilliseconds }));
        }
    }

    [TestCase("budget")]
    [TestCase("worker")]
    [TestCase("syntax")]
    public Task DockReportsAnalysisCategoryWithoutLiteralContents(string failure) => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        const string secret = "DO_NOT_DISPLAY_LITERAL";
        var editor = host.Session.Editor;
        editor.Document.Text = failure switch
        {
            "budget" => string.Concat(Enumerable.Repeat("Print(",257)) + "\""+secret+"\"" + new string(')',257),
            "worker" => "Print(\""+secret+"\")",
            _ => "Print(\""+secret+"\""
        };
        using var presenter = host.ReplaceStatementPresenter(
            s=> failure == "worker" ? new RevisionStatementIndex(s,DesktopWorker, process => {process.Kill();process.WaitForExit();}) : WorkerIndex(s));
        var receipt = await presenter.InvokeAsync(StatementCommand.RunAll);
        var issue = receipt.Plan!.Issues.First();
        Assert.That((receipt.Job,receipt.Progress.Entered), Is.EqualTo(((Guid?)null,0)));
        var diagnostic = host.Status.Diagnostics.First();
        Assert.That(diagnostic.Category.ToString(),Is.EqualTo(failure == "worker" ? "AnalysisUnavailable" : failure == "budget" ? "ResourceLimit" : "SyntaxError"));
        Assert.That(diagnostic.Text,Does.Not.Contain(secret));
        if (failure == "budget")
        {
            Assert.That((issue.Dimension,issue.Observed,issue.Limit),Is.EqualTo(("nesting",257L,256L)));
            Assert.That(issue.Protocol,Is.EqualTo(2));
            Assert.That(issue.FirstToken,Is.Not.Null);
            Assert.That(diagnostic.Text,Does.Contain(issue.Build));
        }
    });

    private sealed class TransientCaptureFault : VariableDeclaration
    {
        internal bool Armed;
        public override string Value
        {
            get
            {
                if (!Armed) return "ok";
                Armed=false;
                throw new InvalidOperationException("first projection");
            }
            set { }
        }
    }

    [Test]
    public Task RealSingleSessionPresenterExpandsAndPublishesCanonicalPosition() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        const string source = "Print(0x(01))\rPrint(0x(02))";
        Assert.That(host.Session.LoadText(host.Service.CaptureSaveIntent()!,source),Is.True);
        using var presenter = host.ReplaceStatementPresenter(WorkerIndex);
        var editor = host.Session.Editor;
        var revision = editor.Document.Version;
        editor.Select(22,1);
        var receipt = await presenter.InvokeAsync(StatementCommand.RunSelectedStatements);
        Assert.That(receipt.Outcome,Is.EqualTo("Completed"));
        Assert.That(editor.SelectedText,Is.EqualTo("Print(0x(02))"));
        var output=host.Session.Output.Entries.Single();
        Assert.That((output.SourceLine,output.SourceColumn,output.Text),Is.EqualTo((2,1,"out: 0x(02)")));
        Assert.That(output.SourceRevision,Is.SameAs(revision));
        Assert.That(editor.Document.Version,Is.SameAs(revision));
        Assert.That(host.Session.ViewModel.Status.StatusString,Does.Contain("returned/entered"));
    });
}
