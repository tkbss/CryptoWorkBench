using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CryptoScript.Model.Planning;
using CryptoWorkBenchAvalonia.Services.Automation;

namespace CryptoWorkBenchAvalonia.Shell;

internal sealed partial class DockStatementPresenter
{
    private readonly Dictionary<StatementCommand, Button> buttons = new();
    private readonly Dictionary<StatementCommand, MenuItem> items = new();
    private readonly HashSet<StatementCommand> targets = new();
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer live = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private StatementMarks marks = null!;
    internal StatementMarks Marks => marks;
    private WrapPanel toolbar = null!;
    private bool workspaceUpdateQueued;
    private static readonly StatementCommand[] inspected = [StatementCommand.RunStatement, StatementCommand.RunLine,
        StatementCommand.RunSelectedStatements, StatementCommand.RunSelectedLines];

    private static readonly KeyModifiers Primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    private static readonly (StatementCommand Command, Key Key, KeyModifiers Mods, string Icon)[] gestures =
    [
        (StatementCommand.RunAll, Key.F5, 0, "M3 1 L17 10 3 19 Z"),
        (StatementCommand.RunStatement, Key.F7, 0, "F0 M10 0 A10 10 0 1 1 10 20 A10 10 0 1 1 10 0 Z M10 2 A8 8 0 1 1 10 18 A8 8 0 1 1 10 2 Z M8 5.5 L15 10 8 14.5 Z"),
        (StatementCommand.RunLine, Key.F7, KeyModifiers.Shift, "M2 2 L11 7 2 12 Z M2 14 H16 V16 H2 Z"),
        (StatementCommand.RunSelectedStatements, Key.F7, Primary, "M1 1 H5 V3 H3 V13 H5 V15 H1 Z M13 1 H17 V15 H13 V13 H15 V3 H13 Z M6 4 L12 8 6 12 Z"),
        (StatementCommand.RunSelectedLines, Key.F7, Primary | KeyModifiers.Shift, "M1 1 H5 V3 H3 V13 H5 V15 H1 Z M13 1 H17 V15 H13 V13 H15 V3 H13 Z M5 5 H13 V7 H5 Z M5 10 H13 V12 H5 Z"),
        (StatementCommand.StepStatement, Key.F8, 0, "M2 2 L12 8 2 14 Z M14 2 H16 V14 H14 Z"),
        (StatementCommand.StepLine, Key.F8, KeyModifiers.Shift, "M2 2 L11 7 2 12 Z M13 2 H15 V12 H13 Z M2 14 H16 V16 H2 Z"),
        (StatementCommand.Stop, Key.F5, KeyModifiers.Shift, "M3 2 H15 V14 H3 Z")
    ];

    private void AttachExecutionControls()
    {
        toolbar = session.View.FindControl<WrapPanel>("ExecutionToolbar")!;
        marks = new(session.Editor);
        foreach (var item in group.Items.OfType<MenuItem>()) items.Add((StatementCommand)item.Tag!, item);
        foreach (var (command, key, mods, icon) in gestures)
        {
            string shortcut = ((mods & Primary) != 0 ? OperatingSystem.IsMacOS() ? "⌘+" : "Ctrl+" : "") +
                (mods.HasFlag(KeyModifiers.Shift) ? "Shift+" : "") + key;
            string name = $"{Label(command)} ({shortcut})";
            bool groupStart = command is StatementCommand.RunStatement or StatementCommand.StepStatement or StatementCommand.Stop;
            var button = new Button
            {
                Tag = command, Width = 36, Height = 36, Padding = new Thickness(0), ClipToBounds = false,
                Margin = new Thickness(command == StatementCommand.RunAll ? 8 : groupStart ? 16 : 4, 4, 0, 4),
                Content = new PathIcon { Width = 24, Height = 24, Data = Geometry.Parse(icon) }
            };
            button.Classes.Add("execution");
            if (groupStart)
                button.Classes.Add("groupStart");
            if (command == StatementCommand.RunAll) button.Classes.Add("runAll");
            if (command == StatementCommand.Stop) button.Classes.Add("stop");
            ToolTip.SetTip(button, name);
            AutomationProperties.SetName(button, name);
            items[command].InputGesture = new KeyGesture(key, mods);
            button.Click += async (_, _) =>
            {
                if (!button.IsEnabled) return;
                if (button.IsKeyboardFocusWithin && TopLevel.GetTopLevel(button)?.IsEnabled == true)
                    session.Editor.TextArea.Focus();
                await DispatchAsync(command);
            };
            buttons.Add(command, button);
            toolbar.Children.Add(button);
        }
        session.Editor.Classes.Add("executionEditor");
        toolbar.IsVisible = true;
        debounce.Tick += InspectTargets;
        live.Tick += ShowLive;
        session.Editor.TextArea.AddHandler(InputElement.KeyDownEvent, OnExecutionKey, RoutingStrategies.Tunnel);
        toolbar.AddHandler(InputElement.KeyDownEvent, OnExecutionKey, RoutingStrategies.Tunnel);
        service.EditorCoordinator.WorkspaceChanged += WorkspaceChanged;
        InvalidateTargets();
    }

    private async void OnExecutionKey(object? sender, KeyEventArgs args)
    {
        if (args.Handled || disposed || !session.View.IsEffectivelyEnabled ||
            (!session.Editor.TextArea.IsFocused && !toolbar.IsKeyboardFocusWithin)) return;
        foreach (var (command, key, mods, _) in gestures)
        {
            if (args.Key != key || args.KeyModifiers != mods) continue;
            args.Handled = true;
            await DispatchAsync(command);
            return;
        }
    }

    private async Task DispatchAsync(StatementCommand command)
    {
        if (disposed || !session.View.IsEffectivelyEnabled || !items[command].IsEnabled) return;
        var snapshot = Capture();
        if (command != StatementCommand.Stop && !service.EditorCoordinator.CanStartGui) return;
        if (controller.Available(command, snapshot)) await InvokeAsync(command);
    }

    private void MenuOpened(object? sender, EventArgs args)
    {
        RefreshEnabled();
        ScheduleTargets();
    }

    private void WorkspaceChanged()
    {
        if (workspaceUpdateQueued || disposed) return;
        workspaceUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            workspaceUpdateQueued = false;
            if (disposed) return;
            RefreshEnabled();
            if (!controller.Running && targets.Count == 0) ScheduleTargets();
        });
    }

    private void RefreshEnabled()
    {
        if (disposed) return;
        var source = Capture();
        foreach (var (command, item) in items)
        {
            bool enabled = command == StatementCommand.Stop ? controller.Running :
                service.EditorCoordinator.CanStartGui && controller.Available(command, source) &&
                (command is StatementCommand.RunAll or StatementCommand.ResetAndRunAll or StatementCommand.ResetState || targets.Contains(command));
            item.IsEnabled = enabled;
            if (buttons.TryGetValue(command, out var button)) button.IsEnabled = enabled;
        }
    }

    private void InvalidateTargets()
    {
        availability?.Cancel();
        targets.Clear();
        marks?.SetTarget(null);
        var source = Capture();
        foreach (var command in inspected)
            if (controller.CachedTarget(command, source) is { } proof) ApplyProof(command, source, proof);
        RefreshEnabled();
        ScheduleTargets();
    }

    private void ScheduleTargets()
    {
        debounce.Stop();
        if (!disposed && !controller.Running) debounce.Start();
    }

    private async void InspectTargets(object? sender, EventArgs args)
    {
        debounce.Stop();
        if (disposed || controller.Running || !service.EditorCoordinator.CanStartGui) return;
        availability?.Cancel();
        using var request = new CancellationTokenSource();
        availability = request;
        var source = Capture();
        try
        {
            foreach (var command in inspected)
            {
                if (!controller.Available(command, source)) continue;
                var plan = await controller.InspectTargetPlanAsync(command, source, request.Token);
                if (request.IsCancellationRequested || !Current(source) || controller.Running) return;
                ApplyProof(command, source, plan);
            }
            RefreshEnabled();
        }
        catch (OperationCanceledException) { }
        finally { if (availability == request) availability = null; }
    }

    private void ApplyProof(StatementCommand command, StatementDocument source, SourceAnalysis plan)
    {
        if (plan.Outcome != AnalysisOutcome.Certified || plan.Statements.Count == 0) return;
        targets.Add(command);
        if (command == StatementCommand.RunStatement) targets.Add(StatementCommand.StepStatement);
        if (command == StatementCommand.RunLine) targets.Add(StatementCommand.StepLine);
        var targetCommand = source.Selection.Start == source.Selection.End ? StatementCommand.RunStatement : StatementCommand.RunSelectedStatements;
        if (command == targetCommand) marks.SetTarget(plan.Statements);
    }

    private void ShowLive(object? sender, EventArgs args)
    {
        var receipt = controller.ActiveReceipt;
        if (disposed || receipt == null || !receipt.EvaluationAdmitted ||
            !ReferenceEquals(receipt.Source.Version, session.Editor.Document.Version) ||
            receipt.Source.DestinationCurrent?.Invoke() != true) return;
        if (marks.Sample(receipt))
            session.ViewModel.Status.StatusString = $"{Label(receipt.Command)} · {receipt.Progress.Returned}/{receipt.Progress.Entered} returned/entered";
    }

    private void DetachExecutionControls()
    {
        service.EditorCoordinator.WorkspaceChanged -= WorkspaceChanged;
        debounce.Stop();
        live.Stop();
        session.Editor.TextArea.RemoveHandler(InputElement.KeyDownEvent, OnExecutionKey);
        toolbar.RemoveHandler(InputElement.KeyDownEvent, OnExecutionKey);
        toolbar.Children.Clear();
        session.Editor.Classes.Remove("executionEditor");
        toolbar.IsVisible = false;
        marks.Dispose();
    }
}
