using Antlr4.Runtime;
using Antlr4.Runtime.Misc;
using CryptoScript.Model.Ast;
using P = CryptoScriptParser;

namespace CryptoScript.Model.Planning;

/// <summary>Certify original top-level boundaries before a strict executable parse.</summary>
internal static class StatementPlanner
{
    public static SourceAnalysis Analyze(string text, StatementTarget target, SourceSpan range,
        CancellationToken cancellation = default) => Analyze(text, target, range, new AnalysisBudget(), cancellation);

    internal static SourceAnalysis Analyze(StatementText text, StatementTarget target, SourceSpan range,
        AnalysisBudget budget, CancellationToken cancellation, string? workerExecutable = null, TimeSpan? workerTimeout = null,
        Action<System.Diagnostics.Process>? workerStarted = null, RegionalProofCache? proofs = null, int priority = 0)
    {
        if (range.Start < 0 || range.End < range.Start || range.End > text.Length)
            throw new ArgumentOutOfRangeException(nameof(range));
        var read = new RegionReader(text, budget, cancellation, workerExecutable != null);
        using var worker = workerExecutable is null ? null : new RegionalWorker(workerExecutable,cancellation,
            workerTimeout ?? TimeSpan.FromSeconds(8),workerStarted);
        var selected = new List<CertifiedStatement>();
        var issues = new List<SourceIssue>();
        int? ordinal = 1;
        int? bucket = null;
        int? successor = null;
        int parses = 0;
        SourceIssue? interruptedRegion = null;
        bool reachedEof = false;
        SourceAnalysis Finish(AnalysisOutcome result) => new(result,
            result == AnalysisOutcome.Certified ? selected.AsReadOnly() : Array.Empty<CertifiedStatement>(),
            issues.AsReadOnly(), successor, read.Input.Furthest, parses, read.Input.Work)
        { CharacterReads = read.Input.CharacterReads, SlicedUnits = read.Input.SlicedUnits, ReachedEof = reachedEof, RetainedBytes = read.Input.RetainedBytes + 128L * issues.Count, RequestBytes = read.Input.RequestBytes, ResponseBytes = read.Input.ResponseBytes, WorkerCpu = read.Input.WorkerCpu,
            WorkerAllocatedBytes = read.Input.WorkerAllocatedBytes, WorkerPeakWorkingSet = read.Input.WorkerPeakWorkingSet,
            MaxRuleDepth = read.Input.MaxRuleDepth, Predictions = read.Input.Predictions, ReachSets = read.Input.ReachSets };
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int end = target switch
                {
                    StatementTarget.StartingInRange or StatementTarget.Touched => range.End,
                    StatementTarget.AtCaret when range.Start < text.Length => range.Start + 1,
                    _ => text.Length
                };
                int start = read.NextStart(end, target == StatementTarget.RemainingLine ? bucket : null);
                if (start == text.Length) { reachedEof = true; break; }
                if (PastTarget(start)) break;
                var region = read.Read();
                var span = new SourceSpan(start, region.End);
                bool touched = target switch
                {
                    StatementTarget.All => true,
                    StatementTarget.Next or StatementTarget.RemainingLine => start >= range.Start,
                    StatementTarget.AtCaret => start <= range.Start && range.Start < span.End,
                    StatementTarget.StartingInRange => start >= range.Start && start < range.End,
                    _ => range.Start < range.End && start < range.End && span.End > range.Start
                };
                // Every skipped construct must have a proven exit. Only a top-level FN with
                // a genuine balanced close permits continuing after a strict syntax failure.
                try
                {
                    if (region.TooLarge)
                        throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "regional envelope", start,
                            region.Count > budget.RegionTokens ? "tokens" : "nesting",
                            region.Count > budget.RegionTokens ? region.Count : region.Depth,
                            region.Count > budget.RegionTokens ? budget.RegionTokens : worker == null ? budget.InProcessDepth : AnalysisBudget.WorkerDepth);
                    StatementNode? node = null;
                    long bound = 256L * region.Count + 4L * (region.End - start) * region.Depth + 128;
                    if (touched && read.Input.RetainedBytes + bound > RegionalWorkerProtocol.FrameLimit * 2L)
                        throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "plan retention", start,
                            "retained bytes", read.Input.RetainedBytes + bound, RegionalWorkerProtocol.FrameLimit * 2L);
                    StatementNode? Parse()
                    {
                        parses++;
                        long spanWork = 1L + region.End - start;
                        if (worker != null) spanWork = region.Count + (spanWork + 15) / 16;
                        read.Input.Charge(spanWork * (region.Depth + 1));
                        try
                        {
                            return worker is null ? RegionalParser.ParseRegion(region.Tokens, read.Input, region.Depth, touched)
                                : worker.Parse(region.Tokens, read.Input, region.Depth, touched);
                        }
                        catch (OperationCanceledException)
                        {
                            interruptedRegion = new(AnalysisOutcome.Cancelled, span, worker == null ? "regional parse" : "regional worker",
                                region.Line, region.Tokens[0].Column + 1)
                            {
                                FirstToken = new(start, region.Tokens[0].StopIndex + 1),
                                LastToken = new(region.LastStart, region.End)
                            };
                            throw;
                        }
                    }
                    node = proofs == null ? Parse() : proofs.Resolve(span, touched, touched ? bound : 128, priority, cancellation, Parse);
                    if (touched) read.Input.RetainedBytes += bound;
                    if (touched)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        selected.Add(new(span, region.Line, region.Tokens[0].Column + 1, ordinal, node!)
                        {
                            FirstToken = new(start, region.Tokens[0].StopIndex + 1),
                            LastToken = new(region.LastStart, region.End),
                            TokenCount = region.Count
                        });
                        bucket ??= region.Line;
                    }
                }
                catch (Exception error) when (error is ParseCanceledException or RecognitionException or AnalysisRefusal)
                {
                    var kind = error is AnalysisRefusal refusal ? refusal.Issue(text.Length).Outcome : AnalysisOutcome.SyntaxError;
                    var issue = error is AnalysisRefusal detail ? detail.Issue(text.Length) : new SourceIssue(kind, span, "strict syntax");
                    issues.Add(issue with { Span = span, Line = region.Line, Column = region.Tokens[0].Column + 1,
                        Scope = target == StatementTarget.All ? "document" : "region",
                        FirstToken = new(start, region.Tokens[0].StopIndex + 1),
                        LastToken = new(region.LastStart, region.End) });
                    if (kind == AnalysisOutcome.AnalysisUnavailable || touched || !region.Quarantinable || (target == StatementTarget.Touched && span.Start < range.End && span.End > range.Start))
                        return Finish(kind);
                    ordinal = null;
                }
                ordinal++;
                if (touched)
                {
                    // This is a resume anchor. A later Step must independently certify its target.
                    successor = span.End;
                    if (target is StatementTarget.AtCaret or StatementTarget.Next ||
                        target == StatementTarget.Touched && range.End <= span.End) break;
                }
            }
            if (reachedEof) successor = null;
            if (successor is int offset)
            {
                // Short trivia lookahead gives an exact next start without touching a large token.
                bool boundedRange = target is StatementTarget.StartingInRange or StatementTarget.Touched or StatementTarget.RemainingLine;
                int limit = !boundedRange && text.Length - (long)offset <= read.Input.Remaining ? text.Length :
                    (int)Math.Min(text.Length, offset + Math.Min(128L, read.Input.Remaining));
                while (offset < limit && read.Input.ReadAt(offset) is ' ' or '\t' or '\r' or '\n')
                {
                    read.Input.Charge(offset: offset);
                    offset++;
                }
                reachedEof = offset == text.Length;
                successor = offset == text.Length ? null : offset;
            }
            if (target == StatementTarget.All) successor = null;
            return Finish(selected.Count != 0 || target == StatementTarget.All ? AnalysisOutcome.Certified : AnalysisOutcome.NoTarget);
        }
        catch (OperationCanceledException interrupted)
        {
            int offset = read.Input.WorkOffset;
            var issue = interruptedRegion ?? read.Input.Locate(new(AnalysisOutcome.Cancelled,
                new(offset, (int)Math.Min((long)offset + 1, text.Length)), "source analysis"));
            issues.Add(issue with { Scope = target == StatementTarget.All ? "document" : "region" });
            interrupted.Data[typeof(SourceAnalysis)] = Finish(AnalysisOutcome.Cancelled);
            throw;
        }
        catch (AnalysisRefusal failure)
        {
            var issue = failure.Issue(text.Length);
            if (target == StatementTarget.All && issue.Outcome == AnalysisOutcome.BoundaryUncertain)
                issue = issue with { Outcome = AnalysisOutcome.SyntaxError };
            issues.Add(read.Input.Locate(issue with { Scope = target == StatementTarget.All ? "document" : "region" }));
            return Finish(issue.Outcome);
        }

        bool PastTarget(int start) => target switch
        {
            StatementTarget.AtCaret => start > range.Start,
            StatementTarget.Touched or StatementTarget.StartingInRange => start >= range.End,
            StatementTarget.RemainingLine when bucket.HasValue => read.Line != bucket,
            _ => false
        };
    }

    private sealed record Region(List<IToken> Tokens, int Line, int End, bool Quarantinable, bool TooLarge, int Depth, int Count, int LastStart);

    private sealed class RegionReader
    {
        private readonly StatementText text;
        private readonly AnalysisBudget budget;
        private readonly bool contained;
        private readonly CryptoScriptLexer lexer;
        private CommonToken? pending;
        private int position;
        private int lineStart;
        private int line = 1;
        internal int Line => line;
        internal AnalysisInput Input { get; }

        internal RegionReader(StatementText text, AnalysisBudget budget, CancellationToken cancellation, bool contained)
        {
            this.contained = contained;
            this.text = text;
            this.budget = budget;
            Input = new(text, budget.Work, cancellation, contained);
            lexer = new(Input);
            lexer.RemoveErrorListeners();
            lexer.AddErrorListener(new LexicalDamage());
        }

        private void Advance(int end, bool tokenBody = false)
        {
            while (position < end)
            {
                if (!contained || !tokenBody || (position & 15) == 0) Input.Charge(offset: position);
                char ch = Input.ReadAt(position++);
                if (ch == '\r' || (ch == '\n' && (position == 1 || Input.ReadAt(position-2) != '\r'))) line++;
                if (ch is '\r' or '\n') lineStart = position;
            }
        }

        internal int NextStart(int end = int.MaxValue, int? startLine = null)
        {
            if (pending != null) return pending.StartIndex;
            while (position < text.Length && position < end && (startLine == null || line == startLine) && Input.ReadAt(position) is ' ' or '\t' or '\r' or '\n') Advance(position + 1);
            return position;
        }

        private CommonToken Peek()
        {
            if (pending != null) return pending;
            int start = NextStart();
            var raw = lexer.NextToken();
            if (raw.StartIndex != start) throw new AnalysisRefusal(AnalysisOutcome.BoundaryUncertain, "lexical gap", start);
            return pending = new CommonToken(raw) { Line = line, Column = start - lineStart };
        }

        internal Region Read()
        {
            var tokens = new List<IToken>();
            int first = Peek().Type, startLine = line, end = position;
            bool tooLarge = false;
            int count = 0, maxDepth = 1, lastStart = position;
            int Take()
            {
                var token = Peek();
                if (token.Type == TokenConstants.EOF) throw new AnalysisRefusal(AnalysisOutcome.BoundaryUncertain, "unfinished region", position);
                if (++count <= budget.RegionTokens) tokens.Add(token);
                else tooLarge = true;
                lastStart = token.StartIndex;
                end = token.StopIndex + 1;
                pending = null;
                Advance(end, tokenBody: true);
                return token.Type;
            }
            void Require(int type)
            {
                if (Peek().Type != type) throw new AnalysisRefusal(AnalysisOutcome.SyntaxError, "expected grammar token", position);
                Take();
            }
            void Balanced(int open, int close)
            {
                Require(open);
                int depth = 1;
                while (depth > 0)
                {
                    int token = Take();
                    if (token == open) depth++;
                    if (token == close) depth--;
                    maxDepth = Math.Max(maxDepth, depth);
                    if (depth > (contained ? AnalysisBudget.WorkerDepth : budget.InProcessDepth)) tooLarge = true;
                    // Crossed unlike delimiters cannot establish a restart.
                    if (open == P.T__5 && token is P.T__2 or P.T__3 ||
                        open == P.T__2 && token is P.T__5 or P.T__6)
                        throw new AnalysisRefusal(AnalysisOutcome.BoundaryUncertain, "crossed delimiter", position);
                }
            }
            bool call = first == P.FN;
            if (call)
            {
                Take();
                Balanced(P.T__5, P.T__6);
            }
            else
            {
                bool declaration = first is >= P.T_KEY and <= P.T_TR31H;
                if (declaration) Take();
                Require(P.ID);
                Require(P.T__0);
                int rhs = Peek().Type;
                if (rhs == P.FN) { Take(); Balanced(P.T__5, P.T__6); }
                else if (rhs == P.T__2) Balanced(P.T__2, P.T__3);
                else if (rhs is P.HEX_STRING or P.BASE64_STRING or P.NORMAL_STRING or P.INT or P.PATH_VALUE or P.TR31_STRING) Take();
                else if (rhs is P.PARAM_TYPE or P.P_POLYNOM or P.P_SHAREFORMAT)
                {
                    do { Take(); Require(P.T__1); Take(); } while (Peek().Type is P.PARAM_TYPE or P.P_POLYNOM or P.P_SHAREFORMAT);
                }
                else if (!declaration || (rhs != TokenConstants.EOF && rhs != P.ID && rhs is not (>= P.T_KEY and <= P.T_TR31H)))
                    throw new AnalysisRefusal(AnalysisOutcome.SyntaxError, "initializer", position);
            }
            return new(tokens, startLine, end, call, tooLarge, maxDepth, count, lastStart);
        }
    }

    private sealed class LexicalDamage : IAntlrErrorListener<int>
    {
        public void SyntaxError(TextWriter output, IRecognizer recognizer, int symbol, int line, int column,
            string message, RecognitionException error) =>
            throw new AnalysisRefusal(AnalysisOutcome.SyntaxError, "lexer", ((Lexer)recognizer).TokenStartCharIndex);
    }
}
