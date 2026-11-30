using System.Collections.Specialized;
using CryptoScript.Model.Planning;
using CryptoWorkBenchAvalonia.Models;
using CryptoWorkBenchAvalonia.Services.Automation;
using CryptoWorkBenchAvalonia.Shell;
using NUnit.Framework;

namespace CryptoWorkBenchGuiTest;

[NonParallelizable]
public sealed class StatementPresenterCorrectionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public Task CommittedJobErrorsRemainVisibleDuringNotification(bool retire) => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var editor = host.Session.Editor;
        editor.Document.Text = "Print(,) Print(,) Print(1)";
        editor.CaretOffset = editor.Document.Text.LastIndexOf("Print", StringComparison.Ordinal);
        var version = editor.Document.Version;
        using var presenter = host.ReplaceStatementPresenter(StatementControllerTests.WorkerIndex);
        await presenter.PendingInspection;
        bool observed = false, visibleObserved = false;
        ((INotifyCollectionChanged)host.Status.VisibleDiagnostics).CollectionChanged += (_, _) =>
        {
            if (!host.Status.Diagnostics.Any(row => row.ExecutionId.HasValue)) return;
            visibleObserved = true;
            var eligible = host.Status.Diagnostics.Where(row => host.Status.Filter == DiagnosticFilter.All || row.IsError);
            Assert.That(host.Status.VisibleDiagnostics, Is.EqualTo(eligible));
        };
        ((INotifyCollectionChanged)host.Status.Diagnostics).CollectionChanged += (_, change) =>
        {
            if (observed || change.NewItems?.OfType<DiagnosticDisplayItem>().Any(row =>
                row.ExecutionId.HasValue && row.Category == DiagnosticCategory.SyntaxError) != true) return;
            observed = true;
            Assert.That(host.Status.VisibleDiagnostics, Is.EqualTo(host.Status.Diagnostics));
            if (retire) presenter.Dispose();
            else host.Status.Filter = DiagnosticFilter.Errors;
        };

        var receipt = await presenter.InvokeAsync(StatementCommand.RunStatement);
        Assert.That((observed, visibleObserved), Is.EqualTo((true, true)));
        Assert.That((receipt.Progress.Entered, receipt.Progress.Returned), Is.EqualTo((1, 1)));
        Assert.That(host.Session.Output.Entries.Single().Text, Is.EqualTo("out: 1"));
        var rows = host.Status.Diagnostics.Where(row => row.Category == DiagnosticCategory.SyntaxError &&
            row.ExecutionId.HasValue).ToArray();
        Assert.That(rows, Has.Length.EqualTo(retire ? 1 : 2));
        Assert.That(rows.All(row => row.ExecutionId == receipt.Job && ReferenceEquals(row.SourceRevision, version)), Is.True);
        Assert.That(host.Status.VisibleDiagnostics.Where(row => rows.Contains(row)), Is.EqualTo(rows));
    });

    [Test]
    public Task ReplacementOwnsStatusAndInspectionAfterLiveClear() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var editor = host.Session.Editor;
        editor.Document.Text = "Print(,)";
        using var original = host.ReplaceStatementPresenter(StatementControllerTests.WorkerIndex);
        await original.PendingInspection;
        Assert.That(host.Status.Diagnostics, Is.Not.Empty);
        var firstInspection = original.PendingInspection;
        DockStatementPresenter? replacement = null;
        const string status = "Current editor status";
        var changes = (INotifyCollectionChanged)host.Status.Diagnostics;
        void OnClear(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (replacement != null || args.Action != NotifyCollectionChangedAction.Reset || host.Status.Diagnostics.Count != 0) return;
            original.Dispose();
            replacement = new DockStatementPresenter(host.Session, host.Service, StatementControllerTests.WorkerIndex);
            host.Status.StatusString = status;
        }
        changes.CollectionChanged += OnClear;
        try
        {
            editor.Document.Text = "Print(2)";
            Assert.That(replacement, Is.Not.Null);
            Assert.That(host.Status.StatusString, Is.EqualTo(status));
            Assert.That(original.PendingInspection, Is.SameAs(firstInspection));
            await replacement!.PendingInspection;
            Assert.That(host.Status.Diagnostics, Is.Empty);
        }
        finally
        {
            changes.CollectionChanged -= OnClear;
            replacement?.Dispose();
        }
    });

    [Test]
    public Task RegisteredEditorDeclinesReentrantEditThenInspectsNextEdit() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var editor = host.Session.Editor;
        editor.Document.Text = "Print(,)";
        using var presenter = host.ReplaceStatementPresenter(StatementControllerTests.WorkerIndex);
        await presenter.PendingInspection;
        bool? admitted = null;
        var changes = (INotifyCollectionChanged)host.Status.Diagnostics;
        void OnClear(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (admitted == null && args.Action == NotifyCollectionChangedAction.Reset)
                admitted = host.Service.EditorCoordinator.RunGui(() => editor.Document.Text = "Print(3)");
        }
        changes.CollectionChanged += OnClear;
        try
        {
            editor.Document.Text = "Print(2)";
            Assert.That(admitted, Is.False);
            Assert.That(editor.Document.Text, Is.EqualTo("Print(2)"));
            Assert.That(host.Status.StatusString, Is.EqualTo("Source edited"));
            await presenter.PendingInspection;
            Assert.That(host.Status.Diagnostics, Is.Empty);
            editor.Document.Text = "Print(";
            await presenter.PendingInspection;
            Assert.That(host.Status.Diagnostics.Single().SourceRevision, Is.SameAs(editor.Document.Version));
        }
        finally { changes.CollectionChanged -= OnClear; }
    });

    [Test]
    public Task HistoryEvictionCommitsBothViewsBeforeFilterReentry() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var host = new DockToolTests.Host();
        var status = host.Status;
        var source = new OutputSource(Guid.NewGuid(), host.Session.Editor.Document.Version, 1);
        var issues = Enumerable.Range(0, 1024)
            .Select(i => new SourceIssue(AnalysisOutcome.SyntaxError, new(i, i + 1), "syntax", 1, i + 1)).ToArray();
        var plan = new SourceAnalysis(AnalysisOutcome.SyntaxError, [], issues, null, 0, 0, 0);
        status.AppendPlanIssues(plan, source, Guid.NewGuid(), replaceLive: false);
        var old = status.Diagnostics.ToArray();
        var job = Guid.NewGuid();
        bool observed = false;
        ((INotifyCollectionChanged)status.Diagnostics).CollectionChanged += (_, _) =>
        {
            if (observed) return;
            observed = true;
            Assert.That(status.VisibleDiagnostics, Is.EqualTo(status.Diagnostics));
            Assert.That(status.Diagnostics, Has.Count.EqualTo(1024));
            status.Filter = DiagnosticFilter.Warnings;
        };
        status.AppendPlanIssues(plan with { Issues = [issues[0]] }, source, job, replaceLive: false);
        Assert.That(observed, Is.True);
        Assert.That(status.VisibleDiagnostics, Is.Empty);
        status.Filter = DiagnosticFilter.Errors;
        Assert.That(status.VisibleDiagnostics.Take(1023), Is.EqualTo(old.Skip(1)));
        Assert.That(status.VisibleDiagnostics.Last().ExecutionId, Is.EqualTo(job));
        Assert.That(status.VisibleDiagnostics, Is.EqualTo(status.Diagnostics));
    });
}
