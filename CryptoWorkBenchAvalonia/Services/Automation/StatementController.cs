using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CryptoScript.Model;
using CryptoScript.Model.Planning;
using CryptoWorkBench.Automation.Abstractions;

namespace CryptoWorkBenchAvalonia.Services.Automation;

internal enum StatementCommand
{
    RunAll, RunStatement, RunLine, RunSelectedStatements, RunSelectedLines,
    StepStatement, StepLine, Stop, ResetState, ResetAndRunAll
}

internal sealed record StatementDocument(Guid Editor, object Version, StatementText Text, int Caret,
    SourceSpan Selection, SourceSpan Line, SourceSpan SelectedLines, long SelectionGeneration)
{
    internal Func<bool>? DestinationCurrent { get; init; }
    internal long ProjectionGeneration { get; init; }
}
internal enum PositionKind { First, At, Resume, End, Choose }
internal sealed record StatementPosition(PositionKind Kind, int Offset = 0);
internal sealed record DisplayedTarget(StatementDocument Ticket, SourceAnalysis Analysis);
internal interface IStatementPresenter
{
    StatementDocument Capture();
    bool Current(StatementDocument ticket);
    Task<StatementDocument> DisplayAsync(DisplayedTarget target, bool expand, CancellationToken cancellation);
    Task<bool> ConfirmResetAsync(StatementDocument ticket, CancellationToken cancellation);
    bool PlaceCaret(int offset);
    void Publish(StatementReceipt receipt);
}

internal sealed class StatementReceipt(StatementCommand command, StatementDocument source, Guid store, Guid session)
{
    internal StatementCommand Command { get; } = command;
    internal StatementDocument Source { get; } = source;
    internal Guid Store { get; } = store;
    internal Guid Process { get; } = CryptoScript.Variables.VariableDictionary.ProcessInstanceId;
    internal long Sequence { get; init; }
    internal Guid Book { get; init; }
    internal Guid Session { get; } = session;
    internal Guid? Job { get; set; }
    internal string Outcome { get; set; } = "Refused";
    internal SourceAnalysis? Plan { get; set; }
    internal StatementProgress Progress { get; } = new();
    internal volatile bool EvaluationAdmitted;
    internal bool ResetCommitted { get; set; }
    internal long? Before { get; set; }
    internal long? AfterClear { get; set; }
    internal long? After { get; set; }
    internal bool StopRequested { get; set; }
    internal StatementDocument? Displayed { get; set; }
    internal bool? CleanupFailed { get; set; }
    internal bool StateChanged => After.HasValue && Before.HasValue && Before != After;
    internal SourceSpan? FirstUnentered => Command != StatementCommand.ResetState &&
        Plan != null && Progress.Entered < Plan.Statements.Count
        ? Plan.Statements[Progress.Entered].Span : null;
    internal bool ProjectionRecaptured { get; set; }
    internal bool PresentationFailed { get; set; }
    internal ExecutionPresentation? Execution { get; set; }
    internal StatementPosition Next { get; set; } = new(PositionKind.First);
    internal SourceSpan? Interrupted => Progress.Entered > Progress.Returned ? Plan?.Statements[Progress.Entered-1].Span : null;
}

// Created per logical editor. All command and presenter calls originate on its dispatcher.
internal sealed class StatementController(WorkbenchAutomationService service, IStatementPresenter presenter,
    PasswordRequestHandler passwordHost, Func<StatementText, RevisionStatementIndex>? createIndex = null)
{
    // F2 requires a calibrated envelope or a qualified contained worker before public exposure.
    internal static bool ProductionEnabled => true;
    private CancellationTokenSource? active;
    private StatementDocument? document;
    private long markerGeneration;
    private long commandSequence;
    private StatementDocument? exhausted;
    private bool partialLine;
    internal StatementReceipt? ActiveReceipt { get; private set; }
    private RevisionStatementIndex? index;

    internal bool Running => active != null;

    internal bool Available(StatementCommand command, StatementDocument snapshot)
    {
        if (!presenter.Current(snapshot)) return false;
        Observe(snapshot);
        if (command == StatementCommand.Stop) return Running;
        if (Running || service.IsBusy || service.IsStopping) return false;
        if (command is StatementCommand.RunSelectedStatements or StatementCommand.RunSelectedLines)
            return snapshot.Selection.Start < snapshot.Selection.End;
        if (command is StatementCommand.StepStatement or StatementCommand.StepLine)
            return !StepBlocked(command, snapshot);
        return true;
    }

    private bool StepBlocked(StatementCommand command, StatementDocument snapshot) =>
        SameIntent(exhausted, snapshot) && (!partialLine || command == StatementCommand.StepLine);

    private static bool SameIntent(StatementDocument? first, StatementDocument other) =>
        first != null && first.Editor == other.Editor && ReferenceEquals(first.Version, other.Version) &&
        first.SelectionGeneration == other.SelectionGeneration && first.Caret == other.Caret && first.Selection == other.Selection;

    private void Observe(StatementDocument snapshot)
    {
        if (document != null && (snapshot.Editor != document.Editor || !ReferenceEquals(snapshot.Version, document.Version)))
        {
            markerGeneration++;
            exhausted = null;
            index?.Dispose();
            index = null;
            initialPosition = null;
            initialProbe = null;
        }
        document = snapshot;
    }

    internal async Task<bool> HasTargetAsync(StatementCommand command, StatementDocument snapshot, CancellationToken token = default) =>
        presenter.Current(snapshot) && (await PlanAsync(command, snapshot, token, speculative: true)).Outcome == AnalysisOutcome.Certified;

    private SourceAnalysis? initialPosition;
    private Task<SourceAnalysis>? initialProbe;
    private RevisionStatementIndex Index(StatementDocument source) =>
        index ??= (createIndex ?? RevisionStatementIndex.ForDesktop)(source.Text);

    internal async Task<SourceAnalysis?> InspectDocumentAsync(StatementDocument snapshot, CancellationToken token, bool debounce = false)
    {
        if (!presenter.Current(snapshot)) return null;
        Observe(snapshot);
        var sourceIndex = Index(snapshot);
        async Task<SourceAnalysis> InspectFirst()
        {
            if (debounce) await Task.Delay(150, token);
            return await sourceIndex.AnalyzeAsync(StatementTarget.Next, new(), token, backgroundDiagnostics: true);
        }
        initialProbe = InspectFirst();
        var first = await initialProbe;
        if (index != sourceIndex || token.IsCancellationRequested) return null;
        initialPosition = first;

        var analysis = await sourceIndex.AnalyzeAsync(StatementTarget.All, new(), token, backgroundDiagnostics: true);
        return index == sourceIndex && !token.IsCancellationRequested ? analysis : null;
    }

    private static StatementPosition InitialMarker(SourceAnalysis? first) =>
        first?.Statements.Count > 0 ? new(PositionKind.At, first.Statements[0].Span.Start)
            : new(first?.Outcome == AnalysisOutcome.NoTarget ? PositionKind.End : PositionKind.Choose);

    internal void DocumentChanged()
    {
        document = null;
        index?.Dispose();
        index = null;
        initialPosition = null;
        initialProbe = null;
        markerGeneration++;
        exhausted = null;
        if (active != null && !service.IsBusy) active.Cancel();
    }

    internal void Stop() => active?.Cancel();

    internal async Task<StatementReceipt> InvokeAsync(StatementCommand command, CancellationToken cancellation = default)
    {
        var snapshot = presenter.Capture();
        Observe(snapshot);
        var ticket = snapshot;
        long originatingMarker = markerGeneration;
        var receipt = new StatementReceipt(command, snapshot, service.Store.VariableStateId, service.Store.SessionGeneration) { Book = service.Store.BookId, Sequence = ++commandSequence };
        if (command == StatementCommand.Stop)
        {
            receipt.StopRequested = Running;
            Stop();
            receipt.Outcome = receipt.StopRequested ? "StopRequested" : "NoTarget";
            return receipt;
        }
        if (Running) { receipt.Outcome = "Busy"; return receipt; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        active = operation;
        ActiveReceipt = receipt;
        bool Current() => !operation.IsCancellationRequested && presenter.Current(ticket);
        try
        {
            bool reset = command is StatementCommand.ResetState or StatementCommand.ResetAndRunAll;
            var before = service.CaptureStatementState(reset);
            receipt.Before = before.Revision;
            var analysis = await PlanAsync(command, snapshot, operation.Token);
            receipt.Plan = analysis;
            operation.Token.ThrowIfCancellationRequested();
            if (!Current()) { receipt.Outcome = "Stale"; return receipt; }
            if (command != StatementCommand.ResetState)
            {
                if (analysis.Outcome != AnalysisOutcome.Certified) { receipt.Outcome = analysis.Outcome.ToString(); return receipt; }
                ticket = await presenter.DisplayAsync(new(ticket, analysis),
                    command is StatementCommand.RunSelectedStatements or StatementCommand.RunSelectedLines, operation.Token);
                receipt.Displayed = ticket;
                if (!ReferenceEquals(snapshot.Version, ticket.Version) || snapshot.Editor != ticket.Editor || !Current())
                { receipt.Outcome = "Stale"; return receipt; }
            }
            if (reset && before.Nonempty && !await presenter.ConfirmResetAsync(ticket, operation.Token))
            { receipt.Outcome = "Declined"; return receipt; }
            operation.Token.ThrowIfCancellationRequested();
            if (!Current()) { receipt.Outcome = "Stale"; return receipt; }

            await service.RunAsync(async pipeline =>
            {
                receipt.Job = pipeline.ExecutionId;
                pipeline.CaptureStatementEvaluation = result =>
                {
                    receipt.Execution = result;
                    receipt.Outcome = result.Outcome.ToString();
                };
                if (service.AccessJobState(() => service.Store.Revision) != before.Revision)
                { receipt.After = service.AccessJobState(() => service.Store.Revision); receipt.Outcome = "Stale"; return false; }
                try
                {
                    pipeline.ExecutionToken.ThrowIfCancellationRequested();
                    if (reset)
                    {
                        service.CommitStatementReset(receipt, pipeline.ExecutionToken);
                        service.AdmissionCheckpoint?.Invoke("statement-reset-committed");
                    }
                    if (command == StatementCommand.ResetState)
                    {
                        receipt.Execution = pipeline.PublishReset();
                        receipt.Outcome = "Completed";
                    }
                    else
                    {
                        receipt.EvaluationAdmitted = true;
                        receipt.Execution = await pipeline.ExecutePlanAsync(analysis.Statements.Select(x => x.Node).ToArray(),
                            receipt.Progress, passwordHost).ConfigureAwait(false);
                        receipt.Outcome = receipt.Execution.Outcome.ToString();
                        service.AdmissionCheckpoint?.Invoke("statement-evaluation-returned");
                        receipt.Execution = receipt.Execution with { ResolveLocation = location =>
                        {
                            if (location?.OperationId is int id && receipt.Progress.OperationSource(id) is { } op) return op;
                            if (location?.StatementIndex is not int idx || idx < 1 || idx > analysis.Statements.Count) return null;
                            var statement = analysis.Statements[idx-1];
                            return new(statement.StartLine, statement.StartColumn);
                        } };
                    }
                    return true;
                }
                finally { receipt.After = service.AccessJobState(() => service.Store.Revision); }
            }, operation.Token, command.ToString(), Current);
            // A pure reset never starts a parse or holds admission for indexing. Its independent
            // document-open/edit probe can resolve the marker after the clear has committed.
            if (command == StatementCommand.ResetState && receipt.ResetCommitted && initialProbe is { } pending &&
                receipt.Plan?.Outcome == AnalysisOutcome.BoundaryUncertain && presenter.Current(ticket))
            {
                try { receipt.Plan = await pending.WaitAsync(operation.Token); }
                catch (OperationCanceledException) { }
            }
            if (receipt.Outcome == "Refused" && operation.IsCancellationRequested) receipt.Outcome = "Cancelled";
        }
        catch (OperationCanceledException error)
        {
            receipt.Outcome = "Cancelled";
            receipt.Plan ??= error.Data[typeof(SourceAnalysis)] as SourceAnalysis;
            if (receipt.Plan == null && receipt.Job == null)
                receipt.Plan = new(AnalysisOutcome.Cancelled, [],
                    [new(AnalysisOutcome.Cancelled, new(snapshot.Caret, snapshot.Caret), "analysis admission") { Scope = command is StatementCommand.RunAll or StatementCommand.ResetAndRunAll ? "document" : "region" }], null, 0, 0, 0);
        }
        catch (ExecutionBusyException) { receipt.Outcome = presenter.Current(ticket) ? "Busy" : "Stale"; }
        catch (Exception)
        {
            if (receipt.Execution == null) receipt.Outcome = receipt.Progress.Returned > 0 ? "DeliveryFailed" : "Failed";
            receipt.PresentationFailed = true;
        }
        finally
        {
            receipt.StopRequested = operation.IsCancellationRequested;
            if (receipt.Job is Guid id) receipt.CleanupFailed = service.StatementCleanupFailed(id);
            try
            {
                UpdateReceiptPosition(receipt);
                if (command is StatementCommand.StepLine or StatementCommand.StepStatement &&
                    markerGeneration == originatingMarker && presenter.Current(ticket) && (snapshot.DestinationCurrent?.Invoke() ?? true))
                    await AdvanceStepAsync(receipt, ticket, operation.Token);
                if (receipt.ResetCommitted) exhausted = null;
                presenter.Publish(receipt);
            }
            catch (Exception) { receipt.PresentationFailed = true; }
            finally { ActiveReceipt = null; active = null; }
        }
        return receipt;
    }

    internal SourceAnalysis? CachedTarget(StatementCommand command, StatementDocument snapshot)
    {
        if (document == null || !ReferenceEquals(document.Version, snapshot.Version)) return null;
        var (target, range) = TargetFor(command, snapshot);
        return index?.SelectCertified(target, range);
    }

    private static (StatementTarget, SourceSpan) TargetFor(StatementCommand command, StatementDocument snapshot)
    {
        StatementTarget target = command switch
        {
            StatementCommand.RunAll or StatementCommand.ResetAndRunAll => StatementTarget.All,
            StatementCommand.RunLine or StatementCommand.StepLine or StatementCommand.RunSelectedLines => StatementTarget.StartingInRange,
            StatementCommand.RunSelectedStatements => StatementTarget.Touched,
            StatementCommand.ResetState => StatementTarget.Next,
            _ => StatementTarget.AtCaret
        };

        SourceSpan range = command switch
        {
            StatementCommand.RunLine or StatementCommand.StepLine => snapshot.Line,
            StatementCommand.RunSelectedLines => snapshot.SelectedLines,
            StatementCommand.RunSelectedStatements => snapshot.Selection,
            StatementCommand.ResetState => new(),
            _ => new(snapshot.Caret, snapshot.Caret)
        };
        return (target, range);
    }

    internal Task<SourceAnalysis> InspectTargetPlanAsync(StatementCommand command, StatementDocument snapshot, CancellationToken token) =>
        PlanAsync(command, snapshot, token, speculative: true);

    private async Task<SourceAnalysis> PlanAsync(StatementCommand command, StatementDocument snapshot, CancellationToken token, bool speculative = false)
    {
        var (target, range) = TargetFor(command, snapshot);
        if ((command is StatementCommand.StepLine or StatementCommand.StepStatement && StepBlocked(command, snapshot))
            || (command is StatementCommand.RunSelectedLines or StatementCommand.RunSelectedStatements && snapshot.Selection.Start == snapshot.Selection.End))
            return new(AnalysisOutcome.NoTarget, [], [], null, 0, 0, 0);
        if (command == StatementCommand.ResetState)
            return initialPosition ?? new(snapshot.Text.Length == 0 ? AnalysisOutcome.NoTarget : AnalysisOutcome.BoundaryUncertain,
                [], [], null, 0, 0, 0);
        var sourceIndex = Index(snapshot);
        var plan = await sourceIndex.AnalyzeAsync(target, range, token, speculative: speculative);
        if (sourceIndex == index && target == StatementTarget.All && plan.Outcome == AnalysisOutcome.Certified)
            initialPosition = plan.Statements.Count > 0 ? plan with { Statements = [plan.Statements[0]] }
                : plan with { Outcome = AnalysisOutcome.NoTarget };
        return plan;
    }

    // A receipt describes progress. Only a Step may change the editor's actual insertion point.
    private static void UpdateReceiptPosition(StatementReceipt receipt)
    {
        if (receipt.Plan is not { } plan) return;
        if (receipt.ResetCommitted && receipt.Command == StatementCommand.ResetState)
            receipt.Next = InitialMarker(plan);
        else if (receipt.Progress.Returned < plan.Statements.Count)
            receipt.Next = new(PositionKind.At, plan.Statements[receipt.Progress.Returned].Span.Start);
        else if (receipt.Outcome == "Completed")
            receipt.Next = plan.Successor is int offset ? new(PositionKind.Resume, offset) : new(PositionKind.End);
    }

    private async Task AdvanceStepAsync(StatementReceipt receipt, StatementDocument ticket, CancellationToken token)
    {
        if (receipt.Plan is not { } plan || receipt.Progress.Entered == 0) return;
        if (receipt.Progress.Returned < plan.Statements.Count)
        {
            if (receipt.Progress.Returned > 0)
            {
                bool moved = presenter.PlaceCaret(plan.Statements[receipt.Progress.Returned].Span.Start);
                // Repeating a partially completed physical line requires deliberate repositioning.
                if (receipt.Command == StatementCommand.StepLine || !moved)
                {
                    exhausted = presenter.Capture();
                    partialLine = moved;
                }
            }
            return;
        }

        // A resume offset can lie in trivia. Certify the actual successor before moving.
        partialLine = false;
        exhausted = ticket;
        if (plan.Successor is not int anchor) return;
        receipt.Next = new(PositionKind.Choose);
        try
        {
            var next = await Index(ticket).AnalyzeAsync(StatementTarget.Next, new(anchor, anchor), token);
            if (!presenter.Current(ticket) || ticket.DestinationCurrent?.Invoke() == false) return;
            if (next.Outcome == AnalysisOutcome.NoTarget && next.ReachedEof)
                receipt.Next = new(PositionKind.End);
            else if (next.Outcome == AnalysisOutcome.Certified && next.Statements.Count == 1)
            {
                int offset = next.Statements[0].Span.Start;
                if (!presenter.PlaceCaret(offset)) return;
                receipt.Next = new(PositionKind.At, offset);
                exhausted = null;
            }
        }
        catch (OperationCanceledException) { /* The drained receipt keeps its actual effects. */ }
    }
}
