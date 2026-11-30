using System.Diagnostics;
using CryptoScript.Model;
using CryptoScript.Model.Ast;
using CryptoScript.Model.Planning;
using NUnit.Framework;

namespace CryptoScriptUnitTest;

[NonParallelizable]
public sealed class StatementCertificationTests
{
    [TestCase("VAR a=1 Print(a) a=2")]
    [TestCase("VAR a=\nPrint(0x(01))")]
    [TestCase("VAR empty= VAR next=1")]
    [TestCase("PARAM p=#MECH:AES-CBC #IV:0x(01) p=#MACLEN:8 Print(p)")]
    [TestCase("PATH p=/tmp/Print(0x(01))\r\nPrint(p)")]
    [TestCase("TR31H h={KBVID:D;KEYU:D0;ALGO:A;MODEU:B;EXP:E;}")]
    [TestCase("Print(\"x\ny\") Print(Compare(0x(01),0x(02)))")]
    [TestCase(" \t\r\n\n")]
    public void TopLevelIntervalsAgreeWithWholeProductionGrammar(string source)
    {
        var parser = ParserBuilder.StringBuild(source);
        var context = parser.program();
        Assert.That(parser.NumberOfSyntaxErrors, Is.Zero);
        var full = StatementPlanner.Analyze(source, StatementTarget.All, new(0,source.Length));
        Assert.That(full.Outcome, Is.EqualTo(AnalysisOutcome.Certified));
        var expected = context.statement().Select(s => new SourceSpan(s.Start.StartIndex,s.Stop.StopIndex+1)).ToArray();
        Assert.That(full.Statements.Select(s => s.Span), Is.EqualTo(expected));
        foreach (var span in expected)
        {
            var one = StatementPlanner.Analyze(source, StatementTarget.AtCaret, new(span.End-1,span.End-1));
            Assert.That(one.Statements.Single().Span, Is.EqualTo(span));
        }
    }

    [TestCase("Print(\nPrint(0x(02))", "Print(0x", AnalysisOutcome.BoundaryUncertain)]
    [TestCase("VAR a=\"\nPrint(0x(01))", "Print(0x", AnalysisOutcome.SyntaxError)]
    [TestCase("@ Print(0x(01))", "Print(0x", AnalysisOutcome.SyntaxError)]
    [TestCase("// comment Print(0x(01))", "Print(0x", AnalysisOutcome.SyntaxError)]
    public void UnprovedTargetIsRefused(string text, string marker, AnalysisOutcome refusal)
    {
        int at = text.LastIndexOf(marker, StringComparison.Ordinal);
        var plan = StatementPlanner.Analyze(text, StatementTarget.AtCaret, new(at,at));
        Assert.That(plan.Outcome, Is.EqualTo(refusal));
        Assert.That(plan.Statements, Is.Empty);
    }

    [Test]
    public void CutsThroughOpaquePathOrNestedCallSelectTheirOwner()
    {
        const string source = "PATH p=/tmp/Print(a)\rPrint(Compare(0x(01),0x(02)))";
        foreach (var (index,start) in new[]{(15,0),(29,21)})
        {
            var plan = StatementPlanner.Analyze(source, StatementTarget.Touched, new(index,index+1));
            Assert.That(plan.Statements.Single().Span.Start, Is.EqualTo(start));
        }
    }

    [Test]
    public void CoordinatesUseUtf16OffsetsAtAllDepths()
    {
        const string source = "Print(\"😀\")\rPrint(DES3-RETAIL)Print(\r\n Compare(0x(01),0x(02)))";
        var plan = StatementPlanner.Analyze(source, StatementTarget.All, new(0,0));
        var second = (FunctionCallStatementNode)plan.Statements[1].Node;
        var third = (FunctionCallStatementNode)plan.Statements[2].Node;
        Assert.That(second.Call.Source, Is.EqualTo(new SourcePosition(2,1)));
        Assert.That(third.Call.Source, Is.EqualTo(new SourcePosition(2,19)));
        Assert.That(((NestedCallArgumentNode)third.Call.Arguments.Single()).Call.Source, Is.EqualTo(new SourcePosition(3,2)));
        Assert.That(plan.Statements[1].Span.Start, Is.EqualTo(12));
    }

    [Test]
    public void RegionalWorkSurvivesBackgroundExhaustionAndRetirement()
    {
        const string prefix = "Print(0x(01))";
        string text = prefix + " " + string.Concat(Enumerable.Repeat("Print(",512)) + "1" + new string(')',512);
        using var index = new RevisionStatementIndex(text);
        var background = index.AnalyzeAsync(StatementTarget.All, new(0,0), backgroundDiagnostics:true);
        var foreground = index.AnalyzeAsync(StatementTarget.AtCaret, new(2,2));
        Task.WaitAll(background,foreground);
        Assert.That(background.Result.Outcome, Is.EqualTo(AnalysisOutcome.ResourceLimit));
        Assert.That(background.Result.Statements, Is.Empty);
        Assert.That(foreground.Result.Statements.Single().Span, Is.EqualTo(new SourceSpan(0,prefix.Length)));
        Assert.That(foreground.Result.ParsedRegions, Is.EqualTo(1));
        Assert.That(foreground.Result.ExaminedUnits, Is.LessThan(30));
        Assert.That(index.AnalyzeAsync(StatementTarget.AtCaret,new(2,2)).Result, Is.SameAs(foreground.Result));
        index.Dispose();
        Assert.ThrowsAsync<OperationCanceledException>(async()=>await index.AnalyzeAsync(StatementTarget.All,new()));
    }

    [TestCase(2)]
    [TestCase(8)]
    [TestCase(16)]
    [TestCase(17)]
    public void MeasureRealRegionalParserAndMapper(int depth)
    {
        var source = string.Concat(Enumerable.Repeat("Print(", depth)) + "0x(01)" + new string(')',depth);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        var plan = StatementPlanner.Analyze(source,StatementTarget.All,new());
        timer.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread()-allocated;
        TestContext.Out.WriteLine($"depth={depth} source={source.Length} outcome={plan.Outcome} parsed={plan.ParsedRegions} rulesDepth={plan.MaxRuleDepth} predictions={plan.Predictions} reachSets={plan.ReachSets} work={plan.Work} wallTicks={timer.ElapsedTicks} allocatedBytes={bytes} processPeak={Process.GetCurrentProcess().PeakWorkingSet64}");
        Assert.That(plan.Outcome, Is.EqualTo(depth > 16 ? AnalysisOutcome.ResourceLimit : AnalysisOutcome.Certified));
        Assert.That(plan.ParsedRegions, Is.EqualTo(depth > 16 ? 0 : 1));
    }

    [Test]
    public void SingleTokenAndMappingHaveMeteredRefusal()
    {
        var source = "Print(\"" + new string('x',40000) + "\")";
        var plan = StatementPlanner.Analyze(source,StatementTarget.All,new(),new AnalysisBudget(Work:512),default);
        Assert.That(plan.Outcome, Is.EqualTo(AnalysisOutcome.ResourceLimit));
        Assert.That(plan.ParsedRegions, Is.Zero);
        Assert.That(plan.ExaminedUnits, Is.LessThan(512));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(()=> StatementPlanner.Analyze(source,StatementTarget.All,new(),cancelled.Token));
    }
}
