using CryptoScript.ErrorListner;
using CryptoScript.Model;
using CryptoScript.Model.Ast;
using CryptoWorkBenchAvalonia.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CryptoWorkBench.Automation.Abstractions;

namespace CryptoWorkBenchAvalonia.Services.Automation;

// Host-local copies, deliberately not the external execution/retention contract.
internal sealed record ExecutionPresentation(bool Succeeded, string Status,
    Guid? RunnerId, IReadOnlyList<SemanticError> Diagnostics, SemanticError? Error,
    IReadOnlyList<VariableModel> Variables, IReadOnlyList<ExecutionOutput> Output,
    IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics, bool CaptureFailed, bool EffectsPossible)
{
    // Succeeded/Status describe the script; capture is an independent host step.
    internal bool HostSucceeded => Succeeded && !CaptureFailed;
    internal string PresentationStatus => CaptureFailed
        ? Status + " Variable state capture failed; displayed variables are stale."
        : Status;
    internal ExecutionState Outcome { get; init; }
    internal Func<DiagnosticLocation?, SourcePosition?>? ResolveLocation { get; init; }
    internal Guid PresentationId { get; } = Guid.NewGuid();
    internal Guid ExecutionId { get; init; }
}
internal sealed record ExecutionOutput(string Kind, string Text)
{
    internal SourcePosition? Source { get; init; }
}
internal sealed record SyntaxDiagnostic(string Line, string Column, string Symbol, string Message);

/// <summary>Runs one parse unit within an already admitted host operation.</summary>
internal sealed class WorkbenchExecutionPipeline
{
    internal CryptoScript.Variables.VariableDictionary Store { get; init; } = CryptoScript.Variables.VariableDictionary.Instance();
    internal InterpreterExecution.HostAdmission? HostAdmission { get; init; }
    internal Guid ExecutionId { get; init; } = Guid.NewGuid();
    internal EditorCoordinator.ExecutionIntent? EditorIntent { get; init; }
    internal void CancelStaleDestination() => CancellationObserved?.Invoke(CancellationReason.User);
    internal CancellationToken ExecutionToken { get; init; }
    internal Action? ValidateJob { get; init; }
    internal Action<ExecutionPresentation>? Publish { get; init; }
    internal Action<bool>? WaitingForUser { get; init; }
    internal Action<CancellationReason>? CancellationObserved { get; init; }
    internal Action<ExecutionPresentation>? CaptureStatementEvaluation { private get; set; }
    internal Action? BeforeRunnerStart { get; set; }
    internal async Task<ExecutionPresentation> ExecuteAsync(string text, PasswordRequestHandler passwordHost,
        CancellationToken token, CryptoScriptRunner? testRunner = null,
        IEnumerable<StatementNode?>? testStatements = null)
    {
        ValidateJob?.Invoke();
        if (Publish is not null) token = ExecutionToken;
        if (token.IsCancellationRequested)
            return Finish(FinalizePresentation(false, "Script execution cancelled.", null,
                Array.Empty<SemanticError>(), null, Array.Empty<ExecutionOutput>(),
                Array.Empty<SyntaxDiagnostic>(), false) with { Outcome = ExecutionState.Cancelled });
        string? syntax = null;
        IReadOnlyList<SyntaxDiagnostic> syntaxDiagnostics = Array.Empty<SyntaxDiagnostic>();
        var context = InterpreterExecution.AccessState(HostAdmission, () =>
        {
            SyntaxErrorList.Instance().Clear();
            SyntaxErrorListner.SyntaxErrorOccured = false;
            LexerErrorListener.LexerErrorOccured = false;
            SyntaxErrorListner.ErrorMessage = new();
            var parsed = ParserBuilder.StringBuild(text).program();
            syntaxDiagnostics = Array.AsReadOnly(SyntaxErrorList.Instance().Select(e =>
                new SyntaxDiagnostic(e.Line, e.Column, e.Symbol, e.Message)).ToArray());
            if (SyntaxErrorListner.SyntaxErrorOccured || LexerErrorListener.LexerErrorOccured)
            {
                syntax = SyntaxErrorListner.ErrorMessage.ToString();
                if (syntax.Length == 0)
                    syntax = string.Join(Environment.NewLine, syntaxDiagnostics.Select(e =>
                        $"SYNTAX ERROR: Token {e.Symbol} (line {e.Line}, column {e.Column}) : {e.Message}"));
            }
            SyntaxErrorListner.SyntaxErrorOccured = false;
            return parsed;
        });
        if (syntax is not null)
            return Finish(FinalizePresentation(false, syntax, null, Array.Empty<SemanticError>(), null,
                Array.Empty<ExecutionOutput>(), syntaxDiagnostics, false) with { Outcome = ExecutionState.SyntaxError });

        return await ExecuteRunnerAsync(passwordHost, token, testRunner, context, testStatements, null, null)
            .ConfigureAwait(false);
    }

    internal Task<ExecutionPresentation> ExecutePlanAsync(IReadOnlyList<StatementNode> nodes, StatementProgress progress,
        PasswordRequestHandler passwordHost)
    {
        ValidateJob?.Invoke();
        if (HostAdmission is null) throw new ExecutionBusyException();
        return ExecuteRunnerAsync(passwordHost, ExecutionToken, null, null, null, nodes, progress);
    }

    private async Task<ExecutionPresentation> ExecuteRunnerAsync(PasswordRequestHandler passwordHost,
        CancellationToken token, CryptoScriptRunner? testRunner, CryptoScriptParser.ProgramContext? context,
        IEnumerable<StatementNode?>? testStatements, IReadOnlyList<StatementNode>? nodes, StatementProgress? progress)
    {
        var syntaxDiagnostics = Array.Empty<SyntaxDiagnostic>();
        var runner = testRunner ?? new CryptoScriptRunner(Store);
        var previousExecution = runner.ExecutionId;
        var pending = new List<Task<PasswordResponse>>();
        Task<PasswordResponse> Request(object sender, PasswordRequestEventArgs request)
        {
            WaitingForUser?.Invoke(true);
            async Task<PasswordResponse> AwaitResponse()
            {
                try { return await passwordHost(sender, request).ConfigureAwait(false); }
                finally { WaitingForUser?.Invoke(false); }
            }
            var task = AwaitResponse();
            pending.Add(task);
            return task;
        }
        var output = new List<ExecutionOutput>();
        void Print(OutputOperations.PrintResult result) { lock (output) output.Add(new("print", result.Text) { Source = result.Source }); }
        void Info(string text) { lock (output) output.Add(new("info", text)); }
        runner.PasswordRequested += Request;
        var observer = new OutputOperations.Observer(Print, Info);
        using var collection = observer.Subscribe();
        bool succeeded = false;
        ExecutionState outcome = ExecutionState.Failed;
        string status;
        SemanticError? error = null;
        try
        {
            try
            {
                BeforeRunnerStart?.Invoke();
                var runnerTask = nodes is not null
                    ? runner.ExecuteTrackedAsync(HostAdmission!, nodes, progress!, token, observer)
                    : (HostAdmission, testStatements) switch
                {
                    ({ } host, null) => runner.ExecuteAsync(host, context!, token, observer),
                    ({ } host, { } supplied) => runner.ExecuteAsync(host, supplied, token, observer),
                    (null, null) => runner.ExecuteAsync(context!, token, observer),
                    _ => runner.ExecuteAsync(testStatements!, token, observer)
                };
                await runnerTask.ConfigureAwait(false);
                succeeded = true;
                outcome = ExecutionState.Completed;
                status = "Line successfull parsed";
            }
            catch (SecurePasswordCancelledException)
            {
                CancellationObserved?.Invoke(CancellationReason.User);
                outcome = ExecutionState.Cancelled; status = "Script execution cancelled by user.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { outcome = ExecutionState.Cancelled; status = "Script execution cancelled."; }
            catch (Exception failure)
            {
                status = failure is SemanticErrorException ? "Script execution aborted (semantic error)." : "Script execution failed.";
                error = (failure as SemanticErrorException)?.SemanticError;
                outcome = failure is SemanticErrorException ? ExecutionState.Aborted : ExecutionState.Failed;
            }
        }
        finally
        {
            // Cancellation may finish the runner before a host callback returns.
            // Keep both admission and the core host gate until all callbacks unwind.
            // Dispose is idempotent, including races with the runner's late observer.
            foreach (var response in pending)
            {
                try { (await response.ConfigureAwait(false))?.Dispose(); }
                catch { /* Observe faults without retaining host exception text. */ }
            }
            runner.PasswordRequested -= Request;
            WaitingForUser?.Invoke(false);
        }
        var diagnostics = runner.Diagnostics.Select(Copy).ToArray();
        var errorCopy = error is null ? null : Copy(error);
        if (error is not null)
        {
            int index = runner.Diagnostics.ToList().FindIndex(item => ReferenceEquals(item, error));
            if (index >= 0) errorCopy = diagnostics[index];
        }
        return Finish(FinalizePresentation(succeeded, status, runner.RunnerId, Array.AsReadOnly(diagnostics), errorCopy,
            output.AsReadOnly(), syntaxDiagnostics, runner.ExecutionId != previousExecution) with { Outcome = outcome });
    }

    internal ExecutionPresentation PublishReset() =>
        Finish(FinalizePresentation(true, "State reset.", null, Array.Empty<SemanticError>(), null,
            Array.Empty<ExecutionOutput>(), Array.Empty<SyntaxDiagnostic>(), false) with { Outcome = ExecutionState.Completed });

    private ExecutionPresentation Finish(ExecutionPresentation result)
    {
        result = result with { ExecutionId = ExecutionId };
        CaptureStatementEvaluation?.Invoke(result);
        Publish?.Invoke(result);
        return result;
    }

    private ExecutionPresentation FinalizePresentation(bool succeeded, string status, Guid? runnerId,
        IReadOnlyList<SemanticError> diagnostics, SemanticError? error,
        IReadOnlyList<ExecutionOutput> output, IReadOnlyList<SyntaxDiagnostic> syntaxDiagnostics, bool executionStarted)
    {
        IReadOnlyList<VariableModel> variables = Array.Empty<VariableModel>();
        bool captureFailed = false;
        try { variables = InterpreterExecution.AccessState(HostAdmission, () => VariablePresentationCapture.Capture(Store)); }
        catch (Exception)
        {
            // Capture is attempted once. Preserve the already completed script
            // outcome and diagnostics without exposing a raw capture exception.
            captureFailed = true;
        }
        return new(succeeded, status, runnerId, diagnostics, error, variables, output, syntaxDiagnostics,
            captureFailed, EffectsPossible: executionStarted);
    }

    private static SemanticError Copy(SemanticError source) => new()
    {
        Severity = source.Severity,
        DiagnosticCode = source.DiagnosticCode,
        Location = source.Location is null ? null : source.Location with { },
        Message = source.Message,
        Type = source.Type,
        Identifier = source.Identifier,
        FunctionName = source.FunctionName,
        FunctionCall = source.FunctionCall,
        Value = source.Value,
        ErrorCode = source.ErrorCode
    };
}
