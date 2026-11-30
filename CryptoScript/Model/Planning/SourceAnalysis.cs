using CryptoScript.Model.Ast;

namespace CryptoScript.Model.Planning;

public enum StatementTarget { All, AtCaret, Touched, StartingInRange, Next, RemainingLine }
public enum AnalysisOutcome { Certified, NoTarget, SyntaxError, BoundaryUncertain, ResourceLimit, AnalysisUnavailable, Cancelled }
public readonly record struct SourceSpan(int Start, int End);
public sealed record SourceIssue(AnalysisOutcome Outcome, SourceSpan Span, string Stage, int? Line = null, int? Column = null)
{
    public SourceSpan? FirstToken { get; init; }
    public SourceSpan? LastToken { get; init; }
    public string Scope { get; init; } = "region";
    public string? Dimension { get; init; }
    public long? Observed { get; init; }
    public long? Limit { get; init; }
    public int Protocol => RegionalWorkerProtocol.Version;
    public string Profile => AnalysisBudget.Profile;
    public string Build => RegionalWorkerProtocol.Build;
    public bool Transient => Outcome == AnalysisOutcome.AnalysisUnavailable ||
        Stage is "worker deadline" or "worker resource limit" or "worker drain";
}
public sealed record CertifiedStatement(SourceSpan Span, int StartLine, int StartColumn, int? Ordinal, StatementNode Node)
{
    public SourceSpan FirstToken { get; init; }
    public SourceSpan LastToken { get; init; }
    public int TokenCount { get; init; }
    public int Protocol => RegionalWorkerProtocol.Version;
    public string Profile => AnalysisBudget.Profile;
    public string Build => RegionalWorkerProtocol.Build;
}
public sealed record SourceAnalysis(AnalysisOutcome Outcome, IReadOnlyList<CertifiedStatement> Statements,
    IReadOnlyList<SourceIssue> Issues, int? Successor, int ExaminedUnits, int ParsedRegions, long Work)
{
    public long CharacterReads { get; init; }
    public long SlicedUnits { get; init; }
    public bool ReachedEof { get; init; }
    public long RetainedBytes { get; init; } = 128;
    public long RequestBytes { get; init; }
    public long ResponseBytes { get; init; }
    public TimeSpan WorkerCpu { get; init; }
    public long WorkerAllocatedBytes { get; init; }
    public long WorkerPeakWorkingSet { get; init; }
    public int MaxRuleDepth { get; init; }
    public int Predictions { get; init; }
    public int ReachSets { get; init; }
}

// Development profile only. Enabling a public command requires the independent F2 qualification.
internal sealed record AnalysisBudget(long Work = 2_000_000, int RegionTokens = RegionalWorkerProtocol.FrameLimit / 256, int InProcessDepth = 16)
{
    internal const int MaxTokens = RegionalWorkerProtocol.FrameLimit / 256;
    internal const string Profile = "regional-f2-v1";
    // Reserve half of a measured 1 MiB worker stack at a conservative 2 KiB per nested level.
    internal const int WorkerDepth = (1024 * 1024 / 2) / 2048;
}
internal sealed class AnalysisRefusal(AnalysisOutcome outcome, string stage, int offset, string? dimension = null, long? observed = null, long? limit = null) : Exception
{
    internal SourceIssue Issue(int length) =>
        new(outcome, new(Math.Clamp(offset, 0, length), (int)Math.Clamp((long)offset + 1, 0, length)), stage) { Dimension = dimension, Observed = observed, Limit = limit };
}
