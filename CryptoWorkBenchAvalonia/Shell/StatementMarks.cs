using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using CryptoScript.ErrorListner;
using CryptoScript.Model.Planning;
using CryptoWorkBenchAvalonia.Services.Automation;

namespace CryptoWorkBenchAvalonia.Shell;

// Screen coordinates are derived from AvaloniaEdit's current layout, including wraps and scroll.
internal sealed class StatementMarks : IBackgroundRenderer, IDisposable
{
    internal enum Result { Completed, Error, Interrupted }
    private const int Capacity = CryptoScript.Model.StatementProgress.RecentResultCapacity;
    private int sampledReturns;
    private const double SymbolSize = 16;
    private readonly TextEditor editor;
    private readonly Margin gutter;
    private readonly Dictionary<SourceSpan, Result> outcomes = new();
    private readonly Queue<SourceSpan> order = new();
    private IReadOnlyList<CertifiedStatement>? targets;
    private SourceSpan? running;
    private long started;
    internal IReadOnlyDictionary<SourceSpan, Result> Outcomes => outcomes;
    internal SourceSpan? Running => running;
    internal SourceSpan? Target => targets is { Count: > 0 } ? targets[0].Span : null;
    public KnownLayer Layer => KnownLayer.Background;
    private TextView View => editor.TextArea.TextView;

    internal StatementMarks(TextEditor editor)
    {
        this.editor = editor;
        gutter = new(this) { Width = 70, IsHitTestVisible = false };
        editor.TextArea.LeftMargins.Insert(0, gutter);
        View.BackgroundRenderers.Add(this);
        View.VisualLinesChanged += ViewChanged;
        View.ScrollOffsetChanged += ViewChanged;
    }

    private sealed class Margin(StatementMarks owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawMarks(context, true);
    }

    private void ViewChanged(object? sender, EventArgs args) => gutter.InvalidateVisual();

    private void Invalidate()
    {
        View.InvalidateLayer(Layer);
        gutter.InvalidateVisual();
    }

    internal void SetTarget(IReadOnlyList<CertifiedStatement>? statements)
    {
        if (ReferenceEquals(targets, statements)) return;
        targets = statements;
        Invalidate();
    }

    internal void Clear()
    {
        outcomes.Clear();
        order.Clear();
        running = null;
        targets = null;
        Invalidate();
    }

    private void BeginHistory(StatementReceipt receipt)
    {
        if (started == receipt.Sequence) return;
        if (receipt.ResetCommitted || receipt.Command == StatementCommand.RunAll && receipt.EvaluationAdmitted)
        {
            outcomes.Clear();
            order.Clear();
        }
        sampledReturns = 0;
        started = receipt.Sequence;
    }

    internal bool Sample(StatementReceipt receipt)
    {
        bool begun = receipt.Sequence != started;
        BeginHistory(receipt);
        int entered = receipt.Progress.Entered;
        SourceSpan? active = receipt.Plan is { } plan && entered > receipt.Progress.Returned && entered <= plan.Statements.Count
            ? plan.Statements[entered - 1].Span : null;
        int returned = receipt.Progress.Returned;
        bool advanced = returned != sampledReturns;
        if (advanced && receipt.Plan is { } source)
        {
            for (int i = Math.Max(sampledReturns, returned - Capacity); i < returned; i++)
                if (receipt.Progress.RecentReturnHadError(i + 1) is bool error)
                    Remember(source.Statements[i].Span, error ? Result.Error : Result.Completed);
            sampledReturns = returned;
        }
        if (!begun && !advanced && running == active) return false;
        running = active;
        Invalidate();
        return true;
    }

    internal void Finish(StatementReceipt receipt)
    {
        BeginHistory(receipt);
        running = null;
        if (receipt.Plan is { } plan && receipt.Progress.Entered > 0)
        {
            var errors = receipt.Execution?.Diagnostics
                .Where(d => d.Severity == SemanticDiagnosticSeverity.Error && d.Location?.ExecutionId == receipt.Progress.ExecutionId)
                .Select(d => d.Location?.StatementIndex).ToHashSet();
            for (int i = Math.Max(0, receipt.Progress.Entered - Capacity); i < receipt.Progress.Entered; i++)
            {
                Result result;
                if (errors?.Contains(i + 1) == true) result = Result.Error;
                else if (i < receipt.Progress.Returned) result = Result.Completed;
                else if (receipt.Outcome == "Cancelled") result = Result.Interrupted;
                else result = Result.Error;
                Remember(plan.Statements[i].Span, result);
            }
        }
        Invalidate();
    }

    private void Remember(SourceSpan span, Result result)
    {
        if (!outcomes.ContainsKey(span))
        {
            if (order.Count == Capacity) outcomes.Remove(order.Dequeue());
            order.Enqueue(span);
        }
        outcomes[span] = result;
    }

    private IBrush Brush(string key) => editor.TryFindResource(key, editor.ActualThemeVariant, out var value) &&
        value is IBrush brush ? brush : Brushes.Gray;

    public void Draw(TextView textView, DrawingContext context) => DrawMarks(context, false);

    private void DrawMarks(DrawingContext context, bool margin)
    {
        if (!View.VisualLinesValid || View.VisualLines.Count == 0) return;
        int first = View.VisualLines[0].FirstDocumentLine.Offset;
        int last = View.VisualLines[^1].LastDocumentLine.EndOffset;
        bool Visible(SourceSpan span) => span.Start <= last && span.End > first;
        IEnumerable<Rect> Rects(SourceSpan span) =>
            BackgroundGeometryBuilder.GetRectsForSegment(View, new SimpleSegment(span.Start, span.End - span.Start));

        void DrawPosition(SourceSpan span, bool active)
        {
            string ink = active ? "ExecutionRunningInk" : "ExecutionTargetInk";
            var pen = new Pen(Brush(ink), 1.8);
            var fill = Brush(active ? "ExecutionRunningFill" : "ExecutionTargetFill");
            foreach (var rect in Rects(span))
            {
                if (margin)
                {
                    if (span.Start >= first)
                    {
                        double y = rect.Center.Y;
                        context.DrawLine(pen, new(3, y - 7), new(12, y));
                        context.DrawLine(pen, new(12, y), new(3, y + 7));
                        if (active) context.DrawLine(pen, new(15, y - 7), new(15, y + 7));
                    }
                    break;
                }
                // Leave the historical underline/tint visible beneath the certified target.
                double band = !active && outcomes.TryGetValue(span, out var prior)
                    ? prior == Result.Completed ? 1.8 : 3 : 0;
                context.DrawRectangle(fill, null, new Rect(rect.X, rect.Y, rect.Width, Math.Max(0, rect.Height - band)));
                context.DrawLine(pen, new(rect.Left, rect.Top + 1), new(rect.Left, rect.Bottom - 1));
            }
        }

        // Two neighboring statements can share the same gutter location. Draw each
        // distinct outcome once there; the text decoration identifies its exact owner.
        var rows = margin ? new Dictionary<double, HashSet<Result>>() : null;
        foreach (var (span, result) in outcomes)
        {
            if (!Visible(span) || span == running) continue;
            if (!margin && result == Result.Completed &&
                editor.Document.GetLineByOffset(span.Start).Offset == span.Start &&
                editor.Document.GetLineByOffset(span.End - 1).EndOffset == span.End) continue;

            var pen = new Pen(ResultInk(result), 1.6);
            foreach (var rect in Rects(span))
            {
                if (rows != null)
                {
                    if (span.Start >= first)
                    {
                        if (!rows.TryGetValue(rect.Center.Y, out var results))
                            rows.Add(rect.Center.Y, results = new());
                        results.Add(result);
                    }
                    break;
                }
                if (result != Result.Completed)
                    context.DrawRectangle(Brush(result == Result.Error ? "ExecutionErrorFill" : "ExecutionInterruptedFill"), null, rect);
                context.DrawLine(pen, new(rect.Left, rect.Bottom - 1), new(rect.Right, rect.Bottom - 1));
            }
        }
        if (rows != null)
        {
            foreach (var (y, results) in rows)
            {
                double width = SymbolSize;
                double x = 19;
                foreach (Result result in results.OrderBy(value => value))
                {
                    DrawSymbol(context, result, x, y, width);
                    x += width + 1;
                }
            }
        }
        if (targets is { Count: > 0 } current)
        {
            int lo = 0, hi = current.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (current[mid].Span.End <= first) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo; i < current.Count && current[i].Span.Start <= last; i++)
                if (current[i].Span != running) DrawPosition(current[i].Span, false);
        }

        if (running is { } entered && Visible(entered)) DrawPosition(entered, true);
    }

    private IBrush ResultInk(Result result) => Brush(result switch
    {
        Result.Completed => "ExecutionSuccess",
        Result.Error => "ExecutionErrorInk",
        _ => "ExecutionInterruptedInk"
    });

    private void DrawSymbol(DrawingContext context, Result result, double x, double y, double width)
    {
        var pen = new Pen(ResultInk(result), 2);
        double left = x + 1, right = x + width - 1;
        switch (result)
        {
            case Result.Completed:
                var bend = new Point(left + (right - left) * .33, y + 6);
                context.DrawLine(pen, new(left, y), bend);
                context.DrawLine(pen, bend, new(right, y - 7));
                break;
            case Result.Error:
                context.DrawLine(pen, new(left, y - 7), new(right, y + 7));
                context.DrawLine(pen, new(left, y + 7), new(right, y - 7));
                break;
            case Result.Interrupted:
                context.DrawLine(pen, new(left + 1, y - 7), new(left + 1, y + 7));
                context.DrawLine(pen, new(right - 1, y - 7), new(right - 1, y + 7));
                break;
        }
    }

    public void Dispose()
    {
        View.VisualLinesChanged -= ViewChanged;
        View.ScrollOffsetChanged -= ViewChanged;
        View.BackgroundRenderers.Remove(this);
        editor.TextArea.LeftMargins.Remove(gutter);
        Invalidate();
    }
}
