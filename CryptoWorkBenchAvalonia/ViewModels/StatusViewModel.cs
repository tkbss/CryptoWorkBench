using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Specialized;
using System.ComponentModel;
using CryptoScript.Model.Planning;
using System.Text;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using CryptoScript.ErrorListner;
using CryptoWorkBenchAvalonia.Models;
using CryptoWorkBenchAvalonia.Services.Automation;
using CryptoWorkBenchAvalonia.Shell;
using CryptoWorkBench.Automation.Abstractions;
using System.Globalization;

namespace CryptoWorkBenchAvalonia.ViewModels
{
    public class StatusViewModel : ViewModelBase
    {
        string _statusString=string.Empty;
        private const int HistoryLimit = 1024;
        private sealed class DisplayCollection : ObservableCollection<DiagnosticDisplayItem>
        {
            // Both collections commit their contents before either one calls an observer.
            // If reentry supersedes an undelivered delta, readers need the latest snapshot.
            private NotifyCollectionChangedEventArgs? pending;

            private void Record(NotifyCollectionChangedEventArgs change) =>
                pending = pending == null ? change : new(NotifyCollectionChangedAction.Reset);

            internal void Append(DiagnosticDisplayItem item)
            {
                Items.Add(item);
                Record(new(NotifyCollectionChangedAction.Add, item, Count - 1));
            }

            internal void Evict(DiagnosticDisplayItem item)
            {
                int index = Items.IndexOf(item);
                if (index < 0) return;
                Items.RemoveAt(index);
                Record(new(NotifyCollectionChangedAction.Remove, item, index));
            }

            internal void Replace(IEnumerable<DiagnosticDisplayItem> items, bool notifyWhenEmpty = false)
            {
                var snapshot = items.ToArray();
                if (!notifyWhenEmpty && Count == 0 && snapshot.Length == 0) return;
                Items.Clear();
                foreach (var item in snapshot) Items.Add(item);
                Record(new(NotifyCollectionChangedAction.Reset));
            }

            internal void NotifyObservers()
            {
                var change = pending;
                if (change == null) return;
                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                if (pending != change) return;
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                if (pending != change) return;
                pending = null;
                OnCollectionChanged(change);
            }
        }
        private readonly DisplayCollection diagnostics = new(), visibleDiagnostics = new();
        private readonly HashSet<DiagnosticDisplayItem> live = new();
        private readonly Queue<Guid> publications = new();
        private readonly HashSet<Guid> published = new();
        internal int RetainedPublications => published.Count;
        private int epoch;
        private DiagnosticFilter filter;
        public ReadOnlyObservableCollection<DiagnosticDisplayItem> Diagnostics { get; }
        public ReadOnlyObservableCollection<DiagnosticDisplayItem> VisibleDiagnostics { get; }
        public bool HasDiagnostics => diagnostics.Count > 0;
        public DiagnosticFilter Filter
        {
            get => filter;
            set
            {
                if (filter == value) return;
                Publish(() =>
                {
                    filter = value;
                    visibleDiagnostics.Replace(diagnostics.Where(Visible));
                    visibleDiagnostics.NotifyObservers();
                    if (filter == value) RaisePropertyChanged(nameof(Filter));
                });
            }
        }
        private bool Visible(DiagnosticDisplayItem item) => Filter == DiagnosticFilter.All ||
            (Filter == DiagnosticFilter.Warnings ? item.IsWarning : item.IsError);
        private void NotifyDiagnostics()
        {
            try { diagnostics.NotifyObservers(); }
            finally { visibleDiagnostics.NotifyObservers(); }
        }

        public void ClearDiagnostics() => Publish(() =>
        {
            epoch++;
            published.Clear();
            publications.Clear();
            live.Clear();
            diagnostics.Replace(Array.Empty<DiagnosticDisplayItem>(), notifyWhenEmpty: true);
            visibleDiagnostics.Replace(Array.Empty<DiagnosticDisplayItem>());
            NotifyDiagnostics();
        });

        internal void ClearLiveAnalysis()
        {
            if (live.Count > 0) ReplaceLive(Array.Empty<DiagnosticDisplayItem>());
        }

        private void ReplaceLive(DiagnosticDisplayItem[] entries, Func<bool>? current = null) => Publish(() =>
        {
            if (current?.Invoke() == false) return;
            var history = diagnostics.Where(item => !live.Contains(item)).ToArray();
            live.Clear();
            live.UnionWith(entries);
            diagnostics.Replace(history.Concat(entries));
            visibleDiagnostics.Replace(diagnostics.Where(Visible));
            NotifyDiagnostics();
        });

        private void AppendHistory(DiagnosticDisplayItem item, Func<bool>? current = null)
        {
            if (current?.Invoke() == false) return;
            if (diagnostics.Count - live.Count >= HistoryLimit)
            {
                var oldest = diagnostics.First(d => !live.Contains(d));
                diagnostics.Evict(oldest);
                visibleDiagnostics.Evict(oldest);
            }
            diagnostics.Append(item);
            if (Visible(item)) visibleDiagnostics.Append(item);
            NotifyDiagnostics();
        }

        internal void AppendPlanIssues(SourceAnalysis plan, OutputSource source, Guid? job, bool replaceLive = true, Func<bool>? current = null)
        {
            int generation = epoch;
            bool Current() => generation == epoch && current?.Invoke() != false;
            if (!Current()) return;
            var entries = plan.Issues.Distinct().Take(HistoryLimit).Select((issue, index) =>
            {
                var category = issue.Outcome switch
                {
                    AnalysisOutcome.ResourceLimit => DiagnosticCategory.ResourceLimit,
                    AnalysisOutcome.Cancelled => DiagnosticCategory.Cancelled,
                    AnalysisOutcome.AnalysisUnavailable => DiagnosticCategory.AnalysisUnavailable,
                    _ => DiagnosticCategory.SyntaxError
                };
                string message = $"{issue.Outcome} during {issue.Stage}";
                if (category != DiagnosticCategory.SyntaxError)
                    message += $" ({issue.Scope}, {issue.Dimension ?? "worker"} {issue.Observed}/{issue.Limit}, {issue.Profile}, protocol {issue.Protocol}, build {issue.Build}, interval [{issue.Span.Start},{issue.Span.End}))";
                return new DiagnosticDisplayItem(category, category == DiagnosticCategory.Cancelled ? SemanticDiagnosticSeverity.Warning : SemanticDiagnosticSeverity.Error, message, source.DocumentId,
                    job, source.Version, issue.Line, issue.Column, index + 1, null);
            }).ToArray();
            if (replaceLive)
            {
                if (live.Count != 0 || entries.Length != 0) ReplaceLive(entries, Current);
            }
            else foreach (var item in entries)
            {
                if (!Current()) break;
                Publish(() => AppendHistory(item, Current));
            }
        }

        internal void AppendExecution(ExecutionPresentation result, OutputSource? source, int? bookLine, Func<bool> current)
        {
            if (!current() || !published.Add(result.PresentationId)) return;
            publications.Enqueue(result.PresentationId);
            if (publications.Count > HistoryLimit) published.Remove(publications.Dequeue());
            int generation = epoch;
            bool Current() => generation == epoch && current();
            void Add(DiagnosticCategory category, SemanticDiagnosticSeverity severity, string text, int? line = null, int? column = null)
            {
                if (!Current()) return;
                Publish(() =>
                {
                    if (Current()) AppendHistory(new(category, severity, text, source?.DocumentId,
                        result.ExecutionId == Guid.Empty ? null : result.ExecutionId, source?.Version,
                        line, column, diagnostics.Count + 1, bookLine), Current);
                });
            }
            foreach (var syntax in result.SyntaxDiagnostics)
            {
                int? line = null, column = null;
                if (source?.FirstLine is > 0 && int.TryParse(syntax.Line, NumberStyles.Integer, CultureInfo.InvariantCulture, out int localLine) && localLine > 0)
                {
                    long mapped = (long)source.FirstLine.Value + localLine - 1;
                    if (mapped <= int.MaxValue) line = (int)mapped;
                    if (line.HasValue && int.TryParse(syntax.Column, NumberStyles.Integer, CultureInfo.InvariantCulture, out int localColumn) && localColumn >= 0 && localColumn < int.MaxValue)
                        column = localColumn + 1;
                }
                Add(DiagnosticCategory.SyntaxError, SemanticDiagnosticSeverity.Error,
                    $"SYNTAX ERROR: Token {syntax.Symbol} (line {syntax.Line}, column {syntax.Column}) : {syntax.Message}", line, column);
            }
            bool exceptionSeen = false;
            void Semantic(SemanticError item)
            {
                var position = result.ResolveLocation?.Invoke(item.Location);
                Add(item.Severity == SemanticDiagnosticSeverity.Warning
                    ? DiagnosticCategory.SemanticWarning : DiagnosticCategory.SemanticError,
                item.Severity, SemanticDiagnosticFormatter.Format(item),
                position?.Line ?? (bookLine.HasValue && source?.FirstLine is > 0 ? source.FirstLine : null), position?.Column);
            }
            foreach (var item in result.Diagnostics)
            {
                exceptionSeen |= ReferenceEquals(item, result.Error);
                Semantic(item);
            }
            if (result.Error != null && !exceptionSeen) Semantic(result.Error);
            if (result.Outcome == ExecutionState.Failed)
                Add(DiagnosticCategory.ExecutionError, SemanticDiagnosticSeverity.Error, result.Status);
            if (result.CaptureFailed)
                Add(DiagnosticCategory.ExecutionError, SemanticDiagnosticSeverity.Error,
                    "Variable state capture failed; displayed variables are stale.");
        }

        /// <summary>Append in source order; only an already transported exception instance is omitted.</summary>
        public void AppendDiagnostics(IEnumerable<SemanticError> source,
            SemanticError? exceptionDiagnostic = null, int? scriptBookLine = null) =>
            AppendDiagnostics(source, exceptionDiagnostic, scriptBookLine, null);

        internal void AppendDiagnostics(IEnumerable<SemanticError> source, SemanticError? exceptionDiagnostic,
            int? scriptBookLine, Func<bool>? current)
        {
            ArgumentNullException.ThrowIfNull(source);
            bool exceptionSeen = false;
            foreach (var diagnostic in source)
            {
                if (current?.Invoke() == false) return;
                exceptionSeen |= ReferenceEquals(diagnostic, exceptionDiagnostic);
                Publish(() => AppendHistory(new DiagnosticDisplayItem(diagnostic, scriptBookLine)));
            }
            if (exceptionDiagnostic is not null && !exceptionSeen && current?.Invoke() != false)
                Publish(() => AppendHistory(new DiagnosticDisplayItem(exceptionDiagnostic, scriptBookLine)));
        }

        public string StatusString { get => _statusString; set => SetProperty(ref _statusString, value); }
        public StatusViewModel()
        {
            Diagnostics = new ReadOnlyObservableCollection<DiagnosticDisplayItem>(diagnostics);
            VisibleDiagnostics = new(visibleDiagnostics);
            diagnostics.CollectionChanged += (_, _) => { RaisePropertyChanged(nameof(HasDiagnostics)); };
            StatusString = "Ready";
        }
    }
}
