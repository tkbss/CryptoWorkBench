namespace CryptoScript.Model.Planning;

/// <summary>Owns results for exactly one immutable document revision. Never owns runtime authority.</summary>
public sealed class RevisionStatementIndex : IDisposable
{
    private readonly StatementText text;
    private readonly string? workerExecutable;
    private readonly Action<System.Diagnostics.Process>? workerStarted;
    internal RevisionStatementIndex(StatementText text, string? workerExecutable = null,
        Action<System.Diagnostics.Process>? workerStarted = null) =>
        (this.text, this.workerExecutable, this.workerStarted) = (text, workerExecutable, workerStarted);

    public static RevisionStatementIndex ForDesktop(StatementText text) => new(text,
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "CryptoWorkBenchAvalonia.Desktop.exe" : "CryptoWorkBenchAvalonia.Desktop"));

    private sealed class Lane
    {
        internal readonly SemaphoreSlim Serial = new(1, 1);
        internal readonly Dictionary<(StatementTarget, SourceSpan), SourceAnalysis> Cache = new();
        internal long Remaining = 8_000_000;
        internal long Retained;
    }

    private readonly Lane local = new(), background = new(), menu = new();
    private readonly RegionalProofCache proofs = new();
    // A retired revision must drain before its successor allocates another frame in the same lane.
    private static readonly SemaphoreSlim foregroundPass = new(1), backgroundPass = new(1), menuPass = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object sync = new();
    private CertifiedDocument? certified;
    private bool retired;
    private int users;

    // Read-only UI query on a complete immutable proof. No admission, worker or budget booking.
    public SourceAnalysis? SelectCertified(StatementTarget target, SourceSpan range) =>
        Volatile.Read(ref certified)?.Select(target, range, CancellationToken.None);

    public async Task<SourceAnalysis> AnalyzeAsync(StatementTarget target, SourceSpan range,
        CancellationToken cancellation = default, bool backgroundDiagnostics = false, bool speculative = false)
    {
        if (range.Start < 0 || range.End < range.Start || range.End > text.Length)
            throw new ArgumentOutOfRangeException(nameof(range));
        var lane = backgroundDiagnostics ? background : speculative ? menu : local;
        var permit = backgroundDiagnostics ? backgroundPass : speculative ? menuPass : foregroundPass;
        CancellationTokenSource linked;
        lock (sync)
        {
            if (retired) throw new OperationCanceledException();
            linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
            users++;
        }
        try
        {
            await lane.Serial.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                var ready = Volatile.Read(ref certified);
                if (ready != null) return ready.Select(target, range, linked.Token);
                var key = (target, target == StatementTarget.All ? default : range);
                if (lane.Cache.TryGetValue(key, out var cached)) return cached;
                var budget = new AnalysisBudget(Work: Math.Min(lane.Remaining, 2_000_000));
                if (budget.Work <= 0)
                    return new(AnalysisOutcome.ResourceLimit, [], [new SourceIssue(AnalysisOutcome.ResourceLimit, range, "revision budget") { Scope = "revision lane", Dimension = "charged work units", Observed = 8_000_000, Limit = 8_000_000 }], null, 0, 0, 0);
                SourceAnalysis result;
                await permit.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    result = await Task.Run(() =>
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        // The lane is exclusive. Charge only a started pass; keep its
                        // reservation if interruption prevents the final work measurement.
                        lane.Remaining -= budget.Work;
                        return StatementPlanner.Analyze(text, target, range, budget, linked.Token, workerExecutable,
                            workerStarted: workerStarted, proofs: proofs, priority: backgroundDiagnostics ? 2 : speculative ? 1 : 0);
                    }, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (error.Data[typeof(SourceAnalysis)] is SourceAnalysis partial)
                {
                    // Host scan work is measured. A stopped child cannot return its final debit.
                    if (!partial.Issues.Any(issue => issue.Stage == "regional worker"))
                        lane.Remaining += Math.Max(0, budget.Work - partial.Work);
                    throw;
                }
                finally { permit.Release(); }
                lane.Remaining += Math.Max(0, budget.Work - result.Work);
                linked.Token.ThrowIfCancellationRequested();
                if (result.Outcome == AnalysisOutcome.AnalysisUnavailable ||
                    result.Issues.Any(issue => issue.Transient))
                {
                    // Failed attempts still consume this lane's finite admission allowance.
                    lane.Remaining = Math.Max(0, lane.Remaining - Math.Min(budget.Work, 32_768));
                    return result;
                }
                long weight = result.RetainedBytes;
                if (target == StatementTarget.All && result.Outcome == AnalysisOutcome.Certified &&
                    weight <= RegionalWorkerProtocol.FrameLimit)
                {
                    Volatile.Write(ref certified, new CertifiedDocument(result));
                    return result;
                }
                if (lane.Cache.Count == 32 || lane.Retained + weight > 2_000_000)
                {
                    lane.Cache.Clear();
                    lane.Retained = 0;
                }
                if (weight <= 2_000_000)
                {
                    lane.Cache[key] = result;
                    lane.Retained += weight;
                }
                return result;
            }
            finally { lane.Serial.Release(); }
        }
        finally
        {
            linked.Dispose();
            lock (sync) { if (--users == 0 && retired) lifetime.Dispose(); }
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (retired) return;
            retired = true;
            lifetime.Cancel();
            if (users == 0) lifetime.Dispose();
        }
    }
}
