using System.Linq;
using CryptoScript.Model;
using CryptoScript.Model.Ast;
using CryptoScript.Variables;
using CryptoWorkBenchAvalonia.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CryptoWorkBenchAvalonia.Services.Automation;

/// <summary>The shared host coordinator. No editor/viewmodel or transport ownership.</summary>
public sealed partial class WorkbenchAutomationService
{
    public static WorkbenchAutomationService Shared { get; } = new();
    public bool IsBusy => InterpreterHostQueue.IsBusy;

    internal Task<T> RunAsync<T>(Func<WorkbenchExecutionPipeline, Task<T>> operation, CancellationToken token,
        string requestIdentity = "local-host-operation", Func<bool>? validateIntent = null, EditorCoordinator.OperationTicket? native = null) =>
        RunGuiAsync(operation, token, requestIdentity, validateIntent, native);

    internal Task<ExecutionPresentation> ExecuteSubmissionAsync(string text, PasswordRequestHandler password,
        CancellationToken token = default, CryptoScriptRunner? testRunner = null,
        IEnumerable<StatementNode?>? testStatements = null) =>
        RunAsync(p => p.ExecuteAsync(text, password, token, testRunner, testStatements), token, "submission\0" + text);

    internal async Task<bool> ExecuteScriptBookAsync(WorkbenchExecutionPipeline admittedPipeline,
        IEnumerable<string> lines, PasswordRequestHandler password,
        Func<string, int, Task> beforeLine, Func<string, int, ExecutionPresentation?, Task<bool>> afterLine,
        CancellationToken token, Func<CryptoScriptRunner>? testRunnerFactory = null,
        IEnumerable<StatementNode?>? testStatements = null)
    {
        lock (sync) if (current.Value is { } job && job.Result.Source == CryptoWorkBench.Automation.Abstractions.ExecutionSource.GuiLine)
            job.Result = job.Result with { Source = CryptoWorkBench.Automation.Abstractions.ExecutionSource.ScriptBookFile };
        int number = 0;
        foreach (string line in lines)
        {
            if (admittedPipeline.ExecutionToken.IsCancellationRequested || token.IsCancellationRequested)
            {
                lock (sync) if (current.Value is { } cancelled) cancelled.Outcome = CryptoWorkBench.Automation.Abstractions.ExecutionState.Cancelled;
                return false;
            }
            ++number;
            ExecutionPresentation? result = null;
            if (!line.StartsWith("out:", StringComparison.Ordinal))
            {
                lock (sync) if (current.Value is { } unit) unit.SourceLineOffset = number - 1;
                await beforeLine(line, number).ConfigureAwait(false);
                // A UI/lifecycle callback can invalidate an accepted editor
                // before its parse unit starts. Observe the service-owned token
                // here, not only at the top of the next physical-line loop.
                if (admittedPipeline.ExecutionToken.IsCancellationRequested || token.IsCancellationRequested)
                {
                    lock (sync) if (current.Value is { } cancelled) cancelled.Outcome = CryptoWorkBench.Automation.Abstractions.ExecutionState.Cancelled;
                    return false;
                }
                result = await admittedPipeline.ExecuteAsync(line, password, token,
                    testRunnerFactory?.Invoke(), testStatements).ConfigureAwait(false);
            }
            bool presented = await afterLine(line, number, result).ConfigureAwait(false);
            if (!presented || result is { HostSucceeded: false }) return false;
        }
        return true;
    }

    internal bool InPresentationObserver => InterpreterHostQueue.InObservation;

    internal void ObservePresentation(Action action)
    {
        // Detached capture models have no subscribers. They are populated under
        // the interpreter lease before first publication on the dispatcher.
        if (editorBridge.Coordinator is { } owner && Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
            (editorBridge.Registered || owner.Pending != 0 || owner.Active))
            owner.Observe(action, propagate: true);
        else action();
    }

    internal long PresentationVersion
    {
        get { lock (sync) return active is { Effects: true } ? checked(version + 1) : version; }
    }

    internal long DraftRevision
    {
        get { lock (sync) return checked(InterpreterHostQueue.StateRevision + (active is { Effects: true } ? 1 : 0)); }
    }

    private void ValidateStateAccess(long? expectedVersion, Func<bool>? validate)
    {
        if (InPresentationObserver) throw new ExecutionBusyException();
        lock (sync) if (stopping || epochClose != null || (expectedVersion.HasValue && expectedVersion != version)) throw new ExecutionBusyException();
        if (editorBridge.Registered)
        {
            if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) throw new ExecutionBusyException();
            var owner = EditorCoordinator;
            if (!owner.CanStartGui && !(owner.Active && owner.Phase == EditorControlPhase.Gui && validate != null))
                throw new ExecutionBusyException();
        }
        else if (GuiOwnsSlotOrDraining) throw new ExecutionBusyException();
        EnsureRecovered();
        if (validate != null && !validate()) throw new ExecutionBusyException();
    }

    internal void ReadVariableValue(VariableDeclaration declaration, Func<bool> validate, Action<string> present) =>
        InterpreterHostQueue.RunState(Store, () =>
        {
            ValidateStateAccess(null, validate);
            if (!ReferenceEquals(Store.Get(declaration.Id), declaration)) throw new ExecutionBusyException();
            return declaration.Value;
        }, present);

    internal IReadOnlyList<VariableModel> Mutate(Action mutation,
        Action<IReadOnlyList<VariableModel>>? present = null, long? expectedVersion = null,
        Func<bool>? validate = null) => InterpreterHostQueue.RunState(Store, () =>
    {
        ValidateStateAccess(expectedVersion, validate);
        IReadOnlyList<VariableModel> captured;
        try { mutation(); }
        finally { AdvanceVersion(); captured = CaptureMutation(); }
        return captured;
    }, present);

    internal static IReadOnlyList<VariableModel> ClearAdmitted() => Shared.ClearAdmittedState();

    internal (long Revision, bool Nonempty) CaptureStatementState(bool checkNonempty = false) => InterpreterHostQueue.RunState(Store, () =>
    {
        ValidateStateAccess(null, null);
        return (Store.Revision, checkNonempty && Store.HasBindings);
    });

    internal void RecaptureStatementProjection(Func<bool> originCurrent, Action<IReadOnlyList<VariableModel>> present) =>
        InterpreterHostQueue.RunState(Store, () =>
        {
            ValidateStateAccess(null, originCurrent);
            return CaptureMutation();
        }, snapshot =>
        {
            if (!originCurrent()) throw new ExecutionBusyException();
            present(snapshot);
        });

    internal bool? StatementCleanupFailed(Guid id)
    {
        lock (sync)
        {
            if (!jobs.TryGetValue(new JobKey(LocalCaller, id), out var job)) return null;
            if (job.CleanupFailed)
            {
                faulted = true;
                variables = variables with { Stale = true };
            }
            return job.CleanupFailed;
        }
    }

    internal void CommitStatementReset(StatementReceipt receipt, CancellationToken token) => AccessJobState(() =>
    {
        var job = current.Value ?? throw new ExecutionBusyException();
        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            if (job.InspectorRead || job.Admission is null || !ReferenceEquals(active, job) || Store.Revision != receipt.Before)
                throw new ExecutionBusyException();
            InterpreterExecution.ClearState(job.Admission);
            receipt.ResetCommitted = true;
            receipt.AfterClear = Store.Revision;
            job.Effects |= receipt.AfterClear != receipt.Before;
        }
        NotifyInspectorReset();
        return true;
    });

    internal T AccessJobState<T>(Func<T> read) => InterpreterExecution.AccessState(current.Value?.Admission, read);

    internal IReadOnlyList<VariableModel> ClearAdmittedState() => AccessJobState(() =>
    {
        var job = current.Value ?? throw new ExecutionBusyException();
        if (job.InspectorRead) throw new InvalidOperationException("Inspector reads cannot reset the workspace.");
        InterpreterExecution.ClearState(job.Admission ?? throw new ExecutionBusyException());
        NotifyInspectorReset();
        lock (sync) job.Effects = true;
        return CaptureMutation();
    });
}
