using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using CryptoScript.Model.Planning;
using CryptoWorkBenchAvalonia.Services;
using CryptoWorkBenchAvalonia.Services.Automation;

namespace CryptoWorkBenchAvalonia.Shell;

/// <summary>One presenter for the logical editor, including when its view is reparented.</summary>
internal sealed partial class DockStatementPresenter : IStatementPresenter, IDisposable
{
    private readonly DockEditorSession session;
    private readonly WorkbenchAutomationService service;
    private readonly PasswordDialogHost passwords;
    private readonly StatementController controller;
    private long generation;
    private bool disposed;
    private object? textVersion;
    private StatementText text = string.Empty;
    private CancellationTokenSource? background, availability;
    private readonly ContextMenu menu;
    private readonly MenuItem group = new() { Header = "Execution" };

    internal DockStatementPresenter(DockEditorSession session, WorkbenchAutomationService service, Func<StatementText, RevisionStatementIndex>? createIndex = null)
    {
        this.session = session;
        this.service = service;
        passwords = new(() => TopLevel.GetTopLevel(session.Editor) as Window);
        controller = new(service, this, passwords.RequestAsync, createIndex);
        session.Editor.TextArea.SelectionChanged += Changed;
        session.Editor.TextArea.Caret.PositionChanged += Changed;
        session.Editor.TextChanged += DocumentChanged;
        menu = session.Editor.ContextMenu ?? new ContextMenu();
        foreach (StatementCommand command in Enum.GetValues<StatementCommand>())
        {
            var item = new MenuItem { Header = Label(command), Tag = command };
            item.Click += async (_, _) => await DispatchAsync(command);
            group.Items.Add(item);
        }
        menu.Items.Add(group);
        session.Editor.ContextMenu = menu;
        AttachExecutionControls();
        menu.Opened += MenuOpened;
        InspectDocument();
    }

    internal async Task<StatementReceipt> InvokeAsync(StatementCommand command)
    {
        var operation = controller.InvokeAsync(command);
        RefreshEnabled();
        if (controller.Running) live.Start();
        try { return await operation; }
        finally
        {
            if (!disposed && !controller.Running)
            {
                live.Stop();
                RefreshEnabled();
                ScheduleTargets();
            }
        }
    }

    private static string Label(StatementCommand command) => command switch
    {
        StatementCommand.RunAll => "Run All",
        StatementCommand.RunStatement => "Run Statement",
        StatementCommand.RunLine => "Run Line",
        StatementCommand.RunSelectedStatements => "Run Selected Statements",
        StatementCommand.RunSelectedLines => "Run Selected Lines",
        StatementCommand.StepStatement => "Step Statement",
        StatementCommand.StepLine => "Step Line",
        StatementCommand.ResetState => "Reset Book State",
        StatementCommand.ResetAndRunAll => "Reset & Run All",
        _ => "Stop"
    };

    private void Changed(object? sender, EventArgs args)
    {
        generation++;
        InvalidateTargets();
    }
    private void DocumentChanged(object? sender, EventArgs args)
    {
        if (disposed) return;
        var version = session.Editor.Document.Version;
        var destination = session.ViewModel.CaptureDestination();
        bool CurrentEdit() => !disposed && ReferenceEquals(session.Editor.Document.Version, version) && destination();

        generation++;
        marks.Clear();
        InvalidateTargets();
        if (!CurrentEdit()) return;
        session.ViewModel.Status.ClearLiveAnalysis();
        if (!CurrentEdit()) return;
        controller.DocumentChanged();
        if (!CurrentEdit()) return;
        session.ViewModel.Status.StatusString = "Source edited";
        if (CurrentEdit()) InspectDocument();
    }

    internal Task PendingInspection { get; private set; } = Task.CompletedTask;
    private void InspectDocument() => PendingInspection = InspectDocumentAsync();

    internal Task<bool> InspectTargetAsync(StatementCommand command, StatementDocument snapshot, CancellationToken token) =>
        controller.HasTargetAsync(command, snapshot, token);

    private async Task InspectDocumentAsync()
    {
        background?.Cancel();
        using var request = new CancellationTokenSource();
        background = request;
        try
        {
            if (disposed) return;
            var snapshot = Capture();
            var plan = await controller.InspectDocumentAsync(snapshot, request.Token, debounce: true);
            bool CurrentInspection() => !disposed && !request.IsCancellationRequested && background == request &&
                session.ViewModel.OutputDocumentId == snapshot.Editor && ReferenceEquals(session.Editor.Document.Version, snapshot.Version) &&
                snapshot.DestinationCurrent?.Invoke() == true;
            if (plan != null && CurrentInspection())
            {
                session.ViewModel.Status.AppendPlanIssues(plan, new(snapshot.Editor, (ITextSourceVersion)snapshot.Version, 1), null, current: CurrentInspection);
            }
        }
        catch (OperationCanceledException) { }
        finally { if (background == request) background = null; }
    }

    public bool PlaceCaret(int offset)
    {
        return service.EditorCoordinator.RunGui(() =>
        {
            session.Editor.Select(offset, 0);
            session.Editor.CaretOffset = offset;
            session.Editor.TextArea.Caret.BringCaretToView();
        });
    }

    public StatementDocument Capture()
    {
        var editor = session.Editor;
        var doc = editor.Document;
        if (!ReferenceEquals(doc.Version, textVersion))
        {
            textVersion = doc.Version;
            var immutable = doc.CreateSnapshot();
            text = new(immutable.TextLength, immutable.GetCharAt, immutable.GetText);
        }
        int start = editor.SelectionStart, end = start + editor.SelectionLength;
        var line = doc.GetLineByOffset(editor.CaretOffset);
        var first = doc.GetLineByOffset(start);
        var last = doc.GetLineByOffset(Math.Max(start, end-1));
        return new(session.ViewModel.OutputDocumentId ?? Guid.Empty, doc.Version, text, editor.CaretOffset,
            new(start, end), new(line.Offset, line.EndOffset), new(first.Offset, last.EndOffset), generation)
        {
            DestinationCurrent = session.ViewModel.CaptureDestination(),
            ProjectionGeneration = session.ViewModel.StatementProjectionGeneration
        };
    }

    public bool Current(StatementDocument ticket) => !disposed && session.Started && session.View.IsVisible &&
        session.ViewModel.OutputDocumentId == ticket.Editor && ReferenceEquals(session.Editor.Document.Version, ticket.Version)
        && generation == ticket.SelectionGeneration;

    public async Task<StatementDocument> DisplayAsync(DisplayedTarget target, bool expand, CancellationToken token)
    {
        if (!Current(target.Ticket)) return target.Ticket;
        var statements = target.Analysis.Statements;
        if (statements.Count == 0) return target.Ticket;
        var first = statements[0].Span;
        var last = statements[^1].Span;
        if (expand && !service.EditorCoordinator.RunGui(() => session.Editor.Select(first.Start, last.End - first.Start)))
            throw new CryptoScript.Model.ExecutionBusyException();
        var displayed = Capture();
        string message = $"Target [{first.Start}, {last.End}) · {statements.Count} statement(s)";
        session.ViewModel.Status.StatusString = message;
        if (Current(displayed)) Avalonia.Automation.AutomationProperties.SetHelpText(session.Editor, message);
        // Yield through render before dispatch. A subsequent caret/selection change expires this ticket.
        await UiDispatch.InvokeAsync(() => token.ThrowIfCancellationRequested(), DispatcherPriority.Background);
        return displayed;
    }

    public async Task<bool> ConfirmResetAsync(StatementDocument ticket, CancellationToken token) =>
        await EditorReplaceConfirmation.ShowAsync(session.Editor, "Reset CryptoScript state?",
            "Clear all variables in this editor, including runtime-only bindings?", "Editor", ticket.Editor.ToString(),
            "Source", "The document and its saved file are preserved.", "Reset", token) == true;

    private long publishedSequence;

    public void Publish(StatementReceipt receipt)
    {
        if (disposed) return;
        var origin = new OutputSource(receipt.Source.Editor, (ITextSourceVersion)receipt.Source.Version, 1);
        bool OriginCurrent() => !disposed && session.Started && session.ViewModel.OutputDocumentId == receipt.Source.Editor &&
            service.Store.BookId == receipt.Book && service.Store.SessionGeneration == receipt.Session &&
            service.Store.VariableStateId == receipt.Store && receipt.Source.DestinationCurrent?.Invoke() == true;
        if (!OriginCurrent()) return;
        if (receipt.Sequence <= publishedSequence)
        {
            if (receipt.Execution is { } previous) session.Output.Publish(previous, origin, OriginCurrent);
            return;
        }
        publishedSequence = receipt.Sequence;
        if (ReferenceEquals(session.Editor.Document.Version, receipt.Source.Version))
            marks.Finish(receipt);
        long expectedGeneration = receipt.Source.ProjectionGeneration;
        void Begun(long ownGeneration) => expectedGeneration = ownGeneration;
        bool ProjectionCurrent()
        {
            if (publishedSequence != receipt.Sequence || !OriginCurrent() || session.ViewModel.StatementProjectionGeneration != expectedGeneration) return false;
            try { return receipt.After == null || service.Store.Revision == receipt.After; }
            catch (CryptoScript.Model.ExecutionBusyException) { return false; }
        }
        if (!ProjectionCurrent())
        {
            if (receipt.Execution is { } historical) session.Output.Publish(historical, origin, OriginCurrent);
            return;
        }
        try
        {
            if (receipt.Execution is { } result && !session.ViewModel.PresentStatementExecution(result, origin, ProjectionCurrent, OriginCurrent, Begun))
                receipt.PresentationFailed = true;
        }
        catch (Exception) { receipt.PresentationFailed = true; }
        if (!OriginCurrent()) return;
        if ((receipt.PresentationFailed || receipt.CleanupFailed == true) && ProjectionCurrent())
        {
            session.ViewModel.MarkStatementProjectionStale();
            try
            {
                service.RecaptureStatementProjection(ProjectionCurrent, snapshot =>
                    session.ViewModel.ApplyStatementProjection(snapshot, ProjectionCurrent, Begun));
                receipt.ProjectionRecaptured = ProjectionCurrent() && !session.ViewModel.StatementProjectionStale;
            }
            catch (Exception) { if (ProjectionCurrent()) session.ViewModel.MarkStatementProjectionStale(); }
        }
        bool StatusCurrent() => ProjectionCurrent() && ReferenceEquals(session.Editor.Document.Version, receipt.Source.Version);
        if (!StatusCurrent()) return;
        if (receipt.Plan != null)
            session.ViewModel.Status.AppendPlanIssues(receipt.Plan, origin, receipt.Job, replaceLive: false, current: StatusCurrent);
        if (!StatusCurrent()) return;
        session.ViewModel.Status.StatusString = $"{Label(receipt.Command)} · {receipt.Outcome} · " +
            $"{receipt.Progress.Returned}/{receipt.Progress.Entered} returned/entered" +
            (receipt.Command is StatementCommand.StepLine or StatementCommand.StepStatement && receipt.Progress.Returned > 0 &&
                Current(receipt.Displayed ?? receipt.Source) ? receipt.Next.Kind switch
                {
                    PositionKind.End => " · End of script",
                    PositionKind.Choose => " · Successor unavailable",
                    _ => ""
                } : "") +
            (receipt.Interrupted is { } interrupted
                ? $" · Interrupted [{interrupted.Start}, {interrupted.End}), partial effects possible" : "") +
            (receipt.ResetCommitted ? receipt.AfterClear == receipt.Before ? " · State already empty" : " · State cleared" : "") +
            (receipt.StateChanged ? $" · Unsaved state revision {receipt.After}" : "") +
            (receipt.ProjectionRecaptured ? " · Variable projection recaptured" :
                receipt.PresentationFailed || receipt.CleanupFailed == true ? " · Variable projection stale" : "");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        textVersion = null;
        text = string.Empty;
        background?.Cancel();
        controller.DocumentChanged();
        controller.Stop();
        availability?.Cancel();
        DetachExecutionControls();
        menu.Opened -= MenuOpened;
        menu.Items.Remove(group);
        session.Editor.TextArea.SelectionChanged -= Changed;
        session.Editor.TextArea.Caret.PositionChanged -= Changed;
        session.Editor.TextChanged -= DocumentChanged;
        passwords.Dispose();
    }
}
