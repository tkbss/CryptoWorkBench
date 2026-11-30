using System.Buffers.Binary;
using System.Diagnostics;
using CryptoScript.Model.Ast;
using CryptoScript.Model.Planning;
using NUnit.Framework;

namespace CryptoWorkBenchGuiTest;

[NonParallelizable]
public sealed class StatementWorkerTests
{
    private static readonly string Worker = StatementControllerTests.DesktopWorker;

    [Test]
    public async Task CancelledPermitWaitsLeaveSameIndexAvailable()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var holder = new RevisionStatementIndex("Print(0)", Worker, _ =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
        });
        int launches = 0;
        using var next = new RevisionStatementIndex("Print(1)", Worker, _ => launches++);
        var held = holder.AnalyzeAsync(StatementTarget.All, new());
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            for (int i = 0; i < 4; i++)
            {
                using var stop = new CancellationTokenSource();
                var waiting = next.AnalyzeAsync(StatementTarget.AtCaret, new(), stop.Token);
                stop.Cancel();
                Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
            }
            Assert.That(launches, Is.Zero);
        }
        finally { release.Set(); await held; }
        var retry = await next.AnalyzeAsync(StatementTarget.AtCaret, new());
        Assert.That(retry.Outcome, Is.EqualTo(AnalysisOutcome.Certified));
        Assert.That(launches, Is.EqualTo(1));
    }

    [Test]
    public async Task CancellationDuringSourceReadsPreservesMeasuredWorkAndPosition()
    {
        using var stop = new CancellationTokenSource();
        string body = "\r\n" + new string(' ', 2048) + "Print(1)";
        int reads = 0;
        var text = new StatementText(body.Length, i =>
        {
            reads++;
            if (i == 700) stop.Cancel();
            return body[i];
        }, body.Substring);
        using var index = new RevisionStatementIndex(text, Worker);
        var error = Assert.CatchAsync<OperationCanceledException>(async () =>
            await index.AnalyzeAsync(StatementTarget.All, new(), stop.Token));
        var partial = (SourceAnalysis)error!.Data[typeof(SourceAnalysis)]!;
        var issue = partial.Issues.Single();
        Assert.That(issue.Outcome, Is.EqualTo(AnalysisOutcome.Cancelled));
        Assert.That((issue.Span.Start, issue.Line, issue.Column), Is.EqualTo((700, 2, 699)));
        Assert.That(issue.Scope, Is.EqualTo("document"));
        Assert.That(partial.ExaminedUnits, Is.EqualTo(701));
        Assert.That(partial.CharacterReads, Is.EqualTo(reads));
        Assert.That((await index.AnalyzeAsync(StatementTarget.All, new())).Outcome, Is.EqualTo(AnalysisOutcome.Certified));
    }

    [TestCase(64)]
    [TestCase(8192)]
    public void SourceMeterMatchesOriginalUtf16Reads(int spaces)
    {
        string data = "Print(1)\r\n" + new string(' ', spaces) + "Print(2)";
        int furthest = 0;
        long reads = 0, sliced = 0;
        var source = new StatementText(data.Length, i =>
        {
            reads++;
            furthest = Math.Max(furthest, i + 1);
            return data[i];
        }, (i, count) =>
        {
            sliced += count;
            furthest = Math.Max(furthest, i + count);
            return data.Substring(i, count);
        });
        var result = StatementPlanner.Analyze(source, StatementTarget.All, new(), new(Work: 4096), default, Worker);
        Assert.That((result.ExaminedUnits, result.CharacterReads, result.SlicedUnits), Is.EqualTo((furthest, reads, sliced)));
        if (spaces == 64) { Assert.That(result.Outcome, Is.EqualTo(AnalysisOutcome.Certified)); return; }
        var issue = result.Issues.Single();
        Assert.That(issue.Scope, Is.EqualTo("document"));
        Assert.That(issue.Span.Start, Is.EqualTo(furthest - 1));
        Assert.That((issue.Line, issue.Column), Is.EqualTo((2, issue.Span.Start - 9)));
        Assert.That(issue.Observed, Is.GreaterThan(issue.Limit!.Value));
    }

    [TestCase(CryptoScriptParser.P_POLYNOM, CryptoScriptParser.NORMAL_STRING, "\"SHAMIR-GF256-11D\"", true)]
    [TestCase(CryptoScriptParser.P_POLYNOM, CryptoScriptParser.NORMAL_STRING, "\"X-Y\"", false)]
    [TestCase(CryptoScriptParser.P_SHAREFORMAT, CryptoScriptParser.NORMAL_STRING, "\"Y-X\"", true)]
    [TestCase(CryptoScriptParser.P_SHAREFORMAT, CryptoScriptParser.ID, "X", false)]
    [TestCase(CryptoScriptParser.PARAM_TYPE, CryptoScriptParser.HEX_STRING, "0x(01)", true)]
    [TestCase(CryptoScriptParser.PARAM_TYPE, CryptoScriptParser.FN, "Print", false)]
    public void ParameterValueMustMatchItsGrammarRole(int parameter, int token, string value, bool valid) =>
        Assert.That(SourceBoundNode.IsParameterValue(parameter, token, value), Is.EqualTo(valid));

    [TestCase("PARAM p=#POLYNOM:\"SHAMIR-GF256-11B\" #SHAREFORMAT:\"X-Y\"")]
    [TestCase("VAR a=1 Print(a) a=2")]
    [TestCase("VAR empty= VAR a=Print(Compare(0x(01),0x(02)))")]
    [TestCase("PARAM p=#MECH:AES-CBC #IV:0x(01) p=#MACLEN:8")]
    [TestCase("TR31H h={KBVID:D;KEYU:D0;ALGO:A;MODEU:B;EXP:E;}")]
    [TestCase("PATH p=/tmp/Print(a)\rPrint(p)")]
    [TestCase("Print(\"😀\")\rPrint(\r\n Compare(0x(01),0x(02)))")]
    public void WorkerPreservesWholeGrammarAstAndOriginalCoordinates(string source)
    {
        var plan = StatementPlanner.Analyze(source, StatementTarget.All, new(), new(), default, Worker);
        Assert.That(plan.Outcome, Is.EqualTo(AnalysisOutcome.Certified));
        var parser = CryptoScript.Model.ParserBuilder.StringBuild(source);
        var full = parser.program().statement();
        Assert.That(full.Length, Is.EqualTo(plan.Statements.Count));
        // The full parser's own line counter differs on bare CR. For that fixture compare text shapes
        // against the canonical regional parser; the independent physical coordinate oracle runs separately.
        var normalized = StatementPlanner.Analyze(source, StatementTarget.All, new());
        for (int i = 0; i < full.Length; i++)
        {
            var expected = source.Contains('\r') ? normalized.Statements[i].Node : CryptoScript.Model.AntlrToStatement.Map(full[i])!;
            Assert.That(Encode(plan.Statements[i].Node), Is.EqualTo(Encode(expected)));
            Assert.That(plan.Statements[i].Span, Is.EqualTo(new SourceSpan(full[i].Start.StartIndex, full[i].Stop.StopIndex + 1)));
        }
    }

    private static byte[] Encode(StatementNode node)
    {
        using var buffer = new MemoryStream();
        RegionalWorkerProtocol.Write(buffer, new WorkerResponse(1,AnalysisOutcome.Certified,node,0,0,0,0,0,0));
        return buffer.ToArray();
    }

    [TestCase("timeout")]
    [TestCase("cancel")]
    [TestCase("unexpected exit")]
    public void TerminationDrainsChildAndNextAnalysisSucceeds(string cause)
    {
        using var cancellation = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        int id = 0;
        void Started(Process process)
        {
            id = process.Id;
            if (cause == "cancel") cancellation.Cancel();
            else if (cause == "unexpected exit") process.Kill();
            Assert.That(process.WaitForExit(5000), Is.True);
        }
        SourceAnalysis Analyze() => StatementPlanner.Analyze("Print(1)", StatementTarget.All, new(), new(),
            cancellation.Token, Worker, cause == "timeout" ? TimeSpan.FromMilliseconds(25) : TimeSpan.FromSeconds(8), Started);
        if (cause == "cancel") Assert.Throws<OperationCanceledException>(() => Analyze());
        else Assert.That(Analyze().Outcome, Is.EqualTo(cause == "timeout" ? AnalysisOutcome.ResourceLimit : AnalysisOutcome.AnalysisUnavailable));
        clock.Stop();
        Assert.That(id,Is.Positive);
        Assert.Throws<ArgumentException>(()=>Process.GetProcessById(id));
        TestContext.Out.WriteLine($"workerTermination={cause} elapsedMs={clock.Elapsed.TotalMilliseconds:F1} childExited=true");
        Assert.That(StatementPlanner.Analyze("Print(1)", StatementTarget.All, new(), new(), default, Worker).Outcome,
            Is.EqualTo(AnalysisOutcome.Certified));
    }

    [Test]
    public void MalformedFramesAndForeignCoordinatesAreRejected()
    {
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, RegionalWorkerProtocol.FrameLimit + 1);
        Assert.Throws<InvalidDataException>(() => RegionalWorkerProtocol.Read<WorkerResponse>(new MemoryStream(prefix)));
        BinaryPrimitives.WriteInt32LittleEndian(prefix, 12);
        Assert.Throws<EndOfStreamException>(() => RegionalWorkerProtocol.Read<WorkerResponse>(new MemoryStream(prefix)));
        var original = new WorkerRequest(12,[new(CryptoScriptParser.FN,4,8,1,4,"Print")],true,1,500);
        var call = new FunctionCallExpressionNode("Print","Print()",[]) { Source=new(9,5) };
        var reply = new WorkerResponse(12,AnalysisOutcome.Certified,new FunctionCallStatementNode(call),4,9,100,3,0,0);
        Assert.Throws<InvalidDataException>(() => RegionalWorker.Validate(reply,original));
        Assert.Throws<InvalidDataException>(() => RegionalWorker.Validate(reply with { Id=8 },original));
        Assert.Throws<InvalidDataException>(() => RegionalWorker.Validate(reply with { End=7 },original));
        Assert.Throws<InvalidDataException>(() => RegionalWorker.Validate(reply with { Work=long.MaxValue },original));
    }

    [Test]
    public void OversizedOutboundFrameIsRefusedBeforeFirstPipeByte()
    {
        using var pipe=new MemoryStream();
        var refusal=Assert.Throws<AnalysisRefusal>(()=>RegionalWorkerProtocol.Write(pipe,new string('x',RegionalWorkerProtocol.FrameLimit/2)));
        Assert.That(refusal!.Issue(0).Outcome,Is.EqualTo(AnalysisOutcome.ResourceLimit));
        Assert.That(pipe.Length,Is.Zero);
    }

    [Test]
    public void ForeignAndDisconnectedCallRowsCannotAuthorizeAnAst()
    {
        var position=new SourcePosition(1,1);
        var call=new FunctionCallExpressionNode("Print","Print()",[]) {Source=position};
        var request=new WorkerRequest(1,[new(CryptoScriptParser.FN,0,4,1,0,"Print"), new(CryptoScriptParser.T__5,5,5,1,5,"("), new(CryptoScriptParser.T__6,6,6,1,6,")")],true,1,100);
        var response=new WorkerResponse(1,AnalysisOutcome.Certified,new FunctionCallStatementNode(call),0,7,1,1,0,0);
        var frame=WorkerFrame.Pack(response);
        Assert.That(frame.Unpack(request).Node,Is.InstanceOf<FunctionCallStatementNode>());
        Assert.Throws<InvalidDataException>(()=>(frame with { Calls=[] }).Unpack(request));
        Assert.Throws<InvalidDataException>(()=>(frame with { Calls=[call with {Source=new(2,1)}] }).Unpack(request));
        Assert.Throws<InvalidDataException>(()=>(frame with { Result=response with {Node=null} }).Unpack(request));
    }

    [TestCase("scalar")]
    [TestCase("identifier")]
    [TestCase("type")]
    [TestCase("contextual-parameter")]
    [TestCase("contextual-header")]
    [TestCase("assignment-value")]
    [TestCase("omit")]
    [TestCase("reorder")]
    [TestCase("ownership")]
    [TestCase("duplicate")]
    [TestCase("function")]
    [TestCase("build")]
    [TestCase("profile")]
    [TestCase("protocol")]
    public void SourceBoundFrameRejectsAlteredMapperFields(string field)
    {
        var request = FrameConsistencyFixture.Request(field);
        Assert.Throws<InvalidDataException>(() => FrameConsistencyFixture.Altered(request,field).Unpack(request));
    }

    [Test]
    public async Task BackgroundSharesAnInFlightExplicitRegion()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int launches = 0;
        using var index = new RevisionStatementIndex("Print(1)",Worker, _ =>
        {
            Interlocked.Increment(ref launches);
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        });
        var foreground = index.AnalyzeAsync(StatementTarget.AtCaret,new());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var background = index.AnalyzeAsync(StatementTarget.All,new(),backgroundDiagnostics:true);
        release.Set();
        var plans = await Task.WhenAll(foreground,background);
        Assert.That(plans.All(plan=>plan.Outcome==AnalysisOutcome.Certified),Is.True);
        Assert.That(plans.Sum(plan=>plan.ParsedRegions),Is.EqualTo(1));
        Assert.That(launches,Is.EqualTo(1));
    }

    [Test]
    public async Task LargeMappedDocumentReusesItsCertificateAcrossMenuAndLocalOffsets()
    {
        var text = "VAR data=0x(" + new string('A',500000) + ") Print(1)";
        int launches=0;
        using var index = new RevisionStatementIndex(text,Worker,_=>Interlocked.Increment(ref launches));
        var all = await index.AnalyzeAsync(StatementTarget.All,new(),backgroundDiagnostics:true);
        Assert.That(all.Outcome,Is.EqualTo(AnalysisOutcome.Certified));
        for(int i=0;i<40;i++)
        {
            var position = new SourceSpan(i+16,i+16);
            var selected = await index.AnalyzeAsync(StatementTarget.AtCaret,position,speculative:i%2==0);
            Assert.That(selected.Statements.Single(),Is.SameAs(all.Statements[0]));
            Assert.That(selected.Work,Is.Zero);
        }
        Assert.That(launches,Is.EqualTo(1));
    }

    [TestCase(255)]
    [TestCase(256)]
    public void FlatArgumentsPreserveLegacyMap(int count)
    {
        var source = "Print("+string.Join(",",Enumerable.Range(0,count))+")";
        var expected = (FunctionCallStatementNode)CryptoScript.Model.AntlrToStatement.Map(CryptoScript.Model.ParserBuilder.StringBuild(source).program().statement(0))!;
        var result = StatementPlanner.Analyze(source,StatementTarget.All,new(),new(),default,Worker);
        var actual = (FunctionCallStatementNode)result.Statements.Single().Node;
        Assert.That(actual.Call.Arguments,Is.EqualTo(expected.Call.Arguments));
        Assert.That(actual.Call.Arguments.Count,Is.EqualTo(count));
    }

    [Test]
    public void LoneSurrogateSurvivesWorkerRoundTrip()
    {
        string literal = "\"" + (char)0xD800 + "\"";
        var result = StatementPlanner.Analyze("VAR x="+literal, StatementTarget.All, new(), new(), default, Worker);
        var node = (VariableDeclarationStatementNode)result.Statements.Single().Node;
        Assert.That(((LiteralInitializerNode)node.Declaration.Initializer!).RawText, Is.EqualTo(literal));
    }

    [Test]
    public void LongSingleTokenHonorsCancellationBeforeWorkerLaunch()
    {
        string raw = "Print(\"" + new string('x',100000) + "\")";
        using var cancellation = new CancellationTokenSource();
        int high = 0;
        var source = new StatementText(raw.Length, i =>
        {
            high = Math.Max(high,i);
            if (i == 4096) cancellation.Cancel();
            return raw[i];
        }, raw.Substring);
        Assert.Throws<OperationCanceledException>(() => StatementPlanner.Analyze(source,StatementTarget.All,new(),
            new(),cancellation.Token,Worker,workerStarted:_=>Assert.Fail("Unexpected child")));
        Assert.That(high,Is.EqualTo(4096));
    }

    [TestCase(2)]
    [TestCase(8)]
    [TestCase(16)]
    [TestCase(17)]
    [TestCase(24)]
    [TestCase(40)]
    [TestCase(80)]
    [TestCase(170)]
    [TestCase(171)]
    [TestCase(256)]
    [TestCase(257)]
    public void WorkerQualificationAtStructuralBoundary(int depth)
    {
        string text=string.Concat(Enumerable.Repeat("Print(",depth))+"0x(01)"+new string(')',depth);
        var clock=Stopwatch.StartNew();
        int launched=0;
        var plan=StatementPlanner.Analyze(text,StatementTarget.All,new(),new(),default,Worker,workerStarted:_=>launched++);
        Assert.That(plan.Outcome,Is.EqualTo(depth <= AnalysisBudget.WorkerDepth ? AnalysisOutcome.Certified : AnalysisOutcome.ResourceLimit));
        Assert.That(launched,Is.EqualTo(depth <= AnalysisBudget.WorkerDepth ? 1 : 0));
        TestContext.Out.WriteLine($"childAnalysis depth={depth} outcome={plan.Outcome} work={plan.Work} allocatedBytes={plan.WorkerAllocatedBytes} processPeak={plan.WorkerPeakWorkingSet} rules={plan.MaxRuleDepth} predictions={plan.Predictions} reachSets={plan.ReachSets} cpuMs={plan.WorkerCpu.TotalMilliseconds:F1} requestBytes={plan.RequestBytes} responseBytes={plan.ResponseBytes} elapsedMs={clock.Elapsed.TotalMilliseconds:F1}");
    }

    [TestCase("typical")]
    [TestCase("wide")]
    [TestCase("literal8k")]
    [TestCase("literal64k")]
    [TestCase("literal500k")]
    [TestCase("adjacent")]
    [TestCase("large-document-local")]
    [TestCase("malformed")]
    [TestCase("unfinished")]
    public void MeasureResourceEnvelope(string scenario)
    {
        string source = scenario switch
        {
            "wide" => "Print("+string.Join(",",Enumerable.Repeat("1",250))+")",
            "literal8k" => "VAR x=\""+new string('x',8192)+"\"",
            "literal64k" => "VAR x=\""+new string('x',65536)+"\"",
            "literal500k" => "VAR x=\""+new string('x',500000)+"\"",
            "adjacent" => string.Join(" ",Enumerable.Repeat("Print(1)",192)),
            "large-document-local" => "Print(1) "+new string(' ',2000000)+"Print(",
            "malformed" => "Print(,) Print(1)",
            "unfinished" => "Print(1) Print(",
            _ => "VAR a=1 Print(a) a=2"
        };
        using var parent=Process.GetCurrentProcess();
        var cpu=parent.TotalProcessorTime;
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        var clock=Stopwatch.StartNew();
        var target=scenario=="large-document-local"?StatementTarget.AtCaret:StatementTarget.All;
        var plan=StatementPlanner.Analyze(source,target,new(),new(),default,Worker);
        clock.Stop();
        long bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
        parent.Refresh();
        var expected=scenario switch
        {
            "malformed" or "unfinished" => AnalysisOutcome.SyntaxError,
            _ => AnalysisOutcome.Certified
        };
        Assert.That(plan.Outcome,Is.EqualTo(expected));
        TestContext.Out.WriteLine($"profile scenario={scenario} units={source.Length} outcome={plan.Outcome} regions={plan.ParsedRegions} work={plan.Work} elapsedMs={clock.Elapsed.TotalMilliseconds:F3} parentCpuMs={(parent.TotalProcessorTime-cpu).TotalMilliseconds:F3} workerCpuMs={plan.WorkerCpu.TotalMilliseconds:F3} parentAllocated={bytes} childAllocated={plan.WorkerAllocatedBytes} childPeak={plan.WorkerPeakWorkingSet} requestBytes={plan.RequestBytes} responseBytes={plan.ResponseBytes}");
    }

    [Test]
    public async Task RevisionChurnRetiresWorkersAndKeepsCurrentCertificates()
    {
        using var parent=Process.GetCurrentProcess();
        int opening=parent.HandleCount;
        var clock=Stopwatch.StartNew();
        int obsolete=0;
        long bytes=0;
        for (int revision=0; revision<24; revision++)
        {
            string text=$"Print({revision}) "+string.Join(" ",Enumerable.Repeat("Print(1)",192));
            using var index=StatementControllerTests.WorkerIndex(text);
            var background=index.AnalyzeAsync(StatementTarget.All,new(),backgroundDiagnostics:true);
            var local=await index.AnalyzeAsync(StatementTarget.AtCaret,new());
            Assert.That(local.Outcome,Is.EqualTo(AnalysisOutcome.Certified));
            Assert.That(((FunctionCallStatementNode)local.Statements[0].Node).Call.CallText,Is.EqualTo($"Print({revision})"));
            bytes+=local.RequestBytes+local.ResponseBytes;
            index.Dispose();
            try { await background; }
            catch (OperationCanceledException) { obsolete++; }
            Assert.ThrowsAsync<OperationCanceledException>(async()=>await index.AnalyzeAsync(StatementTarget.Next,new()));
        }
        parent.Refresh();
        TestContext.Out.WriteLine($"churn revisions=24 backgroundCancelled={obsolete} elapsedMs={clock.Elapsed.TotalMilliseconds:F3} localPipeBytes={bytes} handlesBefore={opening} handlesAfter={parent.HandleCount}");
    }

    [Test]
    public async Task CachedFullPlanAgreesWithRegionalSelectors()
    {
        const string source="  Print(1)\r\n Print(2) Print(3)  ";
        using var index=StatementControllerTests.WorkerIndex(source);
        await index.AnalyzeAsync(StatementTarget.All,new(),backgroundDiagnostics:true);
        foreach(var target in Enum.GetValues<StatementTarget>().Where(t=>t!=StatementTarget.All))
        foreach(var range in new[]{new SourceSpan(0,0),new(2,2),new(10,11),new(9,23),new(source.Length,source.Length)})
        {
            var expected=StatementPlanner.Analyze(source,target,range);
            var actual=await index.AnalyzeAsync(target,range);
            Assert.That(actual.Outcome,Is.EqualTo(expected.Outcome));
            Assert.That(actual.Statements.Select(s=>s.Span),Is.EqualTo(expected.Statements.Select(s=>s.Span)));
            Assert.That(actual.ParsedRegions,Is.Zero);
            Assert.That(actual.RequestBytes,Is.Zero);
        }
    }

    [Test]
    public async Task RevisionCacheEvictionAndIndependentBackgroundRetainOriginalEffectsPlan()
    {
        string text=string.Join(" ",Enumerable.Repeat("Print(1)",48))+" "+new string(' ',2200000);
        using var index=StatementControllerTests.WorkerIndex(text);
        var background=index.AnalyzeAsync(StatementTarget.All,new(),backgroundDiagnostics:true);
        var first=await index.AnalyzeAsync(StatementTarget.AtCaret,new(0,0));
        for (int i=1;i<=33;i++)
            Assert.That((await index.AnalyzeAsync(StatementTarget.AtCaret,new(i*9,i*9))).Statements.Single().Span.Start,Is.EqualTo(i*9));
        Assert.That((await background).Outcome,Is.EqualTo(AnalysisOutcome.ResourceLimit));
        var again=await index.AnalyzeAsync(StatementTarget.AtCaret,new(0,0));
        Assert.That(again,Is.Not.SameAs(first));
        Assert.That(again.Statements.Single().Span,Is.EqualTo(first.Statements.Single().Span));
    }
}
