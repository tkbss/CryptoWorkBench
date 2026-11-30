using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CryptoScript.Model;
using CryptoScript.Model.Planning;
using CryptoWorkBenchAvalonia.Services.Automation;
using CryptoWorkBenchAvalonia.Shell;
using NUnit.Framework;

namespace CryptoWorkBenchGuiTest;

[NonParallelizable]
public sealed class StatementInteractionTests
{
    [Test]
    public Task EditorGesturesUseActualCaretAndSelection() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var h = new DockToolTests.Host();
        var editor = h.Session.Editor;
        editor.Text = "Print(1) Print(2)\nPrint(\n3)";
        var toolbar = h.Session.View.FindControl<WrapPanel>("ExecutionToolbar")!;
        var buttons = toolbar.Children.OfType<Button>().ToDictionary(b => (StatementCommand)b.Tag!);
        Assert.That(buttons.Keys, Is.EqualTo(new[] { StatementCommand.RunAll, StatementCommand.RunStatement, StatementCommand.RunLine,
            StatementCommand.RunSelectedStatements, StatementCommand.RunSelectedLines, StatementCommand.StepStatement,
            StatementCommand.StepLine, StatementCommand.Stop }));
        editor.TextArea.Focus();
        async Task Invoke(StatementCommand command, Key key, RawInputModifiers mods, params string[] output)
        {
            await DockEditorTests.Wait(() => buttons[command].IsEnabled);
            int count = h.Session.Output.Entries.Count;
            var physical = Enum.Parse<PhysicalKey>(key.ToString());
            h.Window.KeyPress(key, mods, physical, null);
            h.Window.KeyRelease(key, mods, physical, null);
            await DockEditorTests.Wait(() => h.Session.Output.Entries.Count >= count + output.Length);
            Assert.That(h.Session.Output.Entries.Skip(count).Select(e => e.Text), Is.EqualTo(output));
        }
        var primary = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        editor.CaretOffset = 13;
        await Invoke(StatementCommand.RunAll, Key.F5, 0, "out: 1", "out: 2", "out: 3");
        await Invoke(StatementCommand.RunStatement, Key.F7, 0, "out: 2");
        await Invoke(StatementCommand.RunLine, Key.F7, RawInputModifiers.Shift, "out: 1", "out: 2");
        Assert.That(editor.CaretOffset, Is.EqualTo(13));
        int three = editor.Text.IndexOf('3');
        editor.Select(three, 1);
        await Invoke(StatementCommand.RunSelectedStatements, Key.F7, primary, "out: 3");
        Assert.That(editor.SelectedText, Is.EqualTo("Print(\n3)"));
        editor.Select(14, 1);
        await Invoke(StatementCommand.RunSelectedLines, Key.F7, primary | RawInputModifiers.Shift, "out: 1", "out: 2");
        Assert.That(editor.SelectedText, Is.EqualTo("Print(1) Print(2)"));
        editor.Select(13, 0); editor.CaretOffset = 13;
        await Invoke(StatementCommand.StepStatement, Key.F8, 0, "out: 2");
        Assert.That(editor.CaretOffset, Is.EqualTo(editor.Text.LastIndexOf("Print", StringComparison.Ordinal)));
        await Invoke(StatementCommand.StepLine, Key.F8, RawInputModifiers.Shift, "out: 3");
        Assert.That(buttons[StatementCommand.StepStatement].IsEnabled, Is.False);
        editor.CaretOffset = three;
        await Invoke(StatementCommand.RunStatement, Key.F7, 0, "out: 3");
        Assert.That(buttons[StatementCommand.RunLine].IsEnabled, Is.False);
        var span = h.Session.Statements!.Marks.Target;
        Assert.That(span, Is.EqualTo(new SourceSpan(18, editor.Text.Length)));

        var other = new TextBox();
        var dialog = new Window { Content = other };
        try
        {
            dialog.Show(h.Window); other.Focus();
            int count = h.Session.Output.Entries.Count;
            dialog.KeyPress(Key.F5, 0, PhysicalKey.F5, null);
            Assert.That(h.Session.Output.Entries.Count, Is.EqualTo(count));
        }
        finally { dialog.Close(); }
    });

    [Test]
    public Task MarksFollowActualReturningAndAbortingDiagnostics() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var h = new DockToolTests.Host();
        var p = h.Session.Statements!;
        var editor = h.Session.Editor;
        editor.Text = "KEY missing=Check(0x(AA)) Print(1) Unknown() Print(9)";
        var result = await p.InvokeAsync(StatementCommand.RunAll);
        Assert.That((result.Outcome, result.Progress.Entered, result.Progress.Returned), Is.EqualTo(("Aborted", 3, 2)));
        var spans = result.Plan!.Statements.Select(s => s.Span).ToArray();
        Assert.That(p.Marks.Outcomes.Keys, Is.EquivalentTo(spans.Take(3)));
        Assert.That(p.Marks.Outcomes[spans[0]], Is.EqualTo(StatementMarks.Result.Error));
        Assert.That(p.Marks.Outcomes[spans[1]], Is.EqualTo(StatementMarks.Result.Completed));
        Assert.That(p.Marks.Outcomes[spans[2]], Is.EqualTo(StatementMarks.Result.Error));
        editor.CaretOffset = spans[1].Start + 2;
        Assert.That(p.Marks.Outcomes.Count, Is.EqualTo(3));
        editor.Text = "Print(1) Print(";
        Assert.That(p.Marks.Outcomes, Is.Empty);
        editor.CaretOffset = 4;
        await p.InvokeAsync(StatementCommand.RunStatement);
        var mark = p.Marks.Outcomes.Single();
        var refused = await p.InvokeAsync(StatementCommand.ResetAndRunAll);
        Assert.That(refused.Progress.Entered, Is.Zero);
        Assert.That(p.Marks.Outcomes.Single(), Is.EqualTo(mark));
        await p.InvokeAsync(StatementCommand.ResetState);
        Assert.That(p.Marks.Outcomes, Is.Empty);
    });

    [Test]
    public Task PasswordCancellationMarksOnlyTheEnteredStatement() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var h = new DockToolTests.Host();
        var editor = h.Session.Editor;
        var p = h.Session.Statements!;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        editor.Text = $"PATH dest=\"{path.Replace('\\','/')}\" VAR sample=2 SecureSave(dest,sample) Print(9)";
        var running = p.InvokeAsync(StatementCommand.RunAll);
        await DockEditorTests.Wait(() => h.Window.OwnedWindows.OfType<CryptoWorkBenchAvalonia.Views.PasswordDialog>().Any());
        var modal = h.Window.OwnedWindows.OfType<CryptoWorkBenchAvalonia.Views.PasswordDialog>().Single();
        try
        {
            await DockEditorTests.Wait(() => p.Marks.Running.HasValue);
            modal.KeyPress(Key.F5, 0, PhysicalKey.F5, null);
            Assert.That(running.IsCompleted, Is.False);
        }
        finally { modal.Close(); }
        var result = await running;
        var spans = result.Plan!.Statements.Select(s => s.Span).ToArray();
        Assert.That((result.Outcome, result.Progress.Entered, result.Progress.Returned), Is.EqualTo(("Cancelled", 3, 2)));
        Assert.That(p.Marks.Outcomes[spans[2]], Is.EqualTo(StatementMarks.Result.Interrupted));
        Assert.That(p.Marks.Outcomes.ContainsKey(spans[3]), Is.False);
        Assert.That(File.Exists(path), Is.False);
        editor.CaretOffset = spans[3].Start + 2;
        Assert.That((await p.InvokeAsync(StatementCommand.RunStatement)).Progress.Returned, Is.EqualTo(1));
    });

    [Test]
    public Task ActualEntryHighlightsOneSpanAndStopKeepsCompletedPrefix() => B1EditorIntegrationTests.Ui(async () =>
    {
        await using var h = new DockToolTests.Host();
        var editor = h.Session.Editor;
        editor.Text = "Print(1) Print(2) Print(3)";
        var p = h.Session.Statements!;
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Hold(string value)
        {
            if (!value.Contains('2')) return;
            admitted.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
        }
        OutputOperations.PrintEvent += Hold;
        try
        {
            editor.TextArea.Focus();
            var running = p.InvokeAsync(StatementCommand.RunAll);
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await DockEditorTests.Wait(() => p.Marks.Running == new SourceSpan(9, 17));
            Assert.That(p.Marks.Outcomes[new(0, 8)], Is.EqualTo(StatementMarks.Result.Completed));
            Assert.That(p.Marks.Outcomes.ContainsKey(new(18, 26)), Is.False);
            h.Window.KeyPress(Key.F5, RawInputModifiers.Shift, PhysicalKey.F5, null);
            release.Set();
            var stopped = await running;
            Assert.That(stopped.Outcome, Is.EqualTo("Cancelled"));
            Assert.That(stopped.Progress.Returned, Is.EqualTo(2));
            Assert.That(p.Marks.Outcomes.Keys, Is.EquivalentTo(new[] {new SourceSpan(0, 8), new SourceSpan(9, 17)}));
            Assert.That(p.Marks.Running, Is.Null);
            Assert.That((await p.InvokeAsync(StatementCommand.RunAll)).Progress.Returned, Is.EqualTo(3));
        }
        finally { release.Set(); OutputOperations.PrintEvent -= Hold; }
    });
}
