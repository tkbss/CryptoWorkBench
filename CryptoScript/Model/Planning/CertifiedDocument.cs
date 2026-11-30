namespace CryptoScript.Model.Planning;

// Only constructed from a complete successful preflight on this immutable revision.
// Returning a slice keeps a large selection bounded without copying its nodes on every gesture.
internal sealed class CertifiedDocument(SourceAnalysis full)
{
    internal SourceAnalysis Select(StatementTarget target, SourceSpan range, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var entries = full.Statements;
        int count = entries.Count;
        if (target == StatementTarget.All) return full;
        int first = LowerBound(i => entries[i].Span.Start >= range.Start);
        int end = first;

        switch (target)
        {
            case StatementTarget.AtCaret:
                first = LowerBound(i => entries[i].Span.End > range.Start);
                end = first < count && entries[first].Span.Start <= range.Start ? first + 1 : first;
                break;
            case StatementTarget.Touched when range.Start < range.End:
                first = LowerBound(i => entries[i].Span.End > range.Start);
                end = LowerBound(i => entries[i].Span.Start >= range.End);
                break;
            case StatementTarget.StartingInRange:
                end = LowerBound(i => entries[i].Span.Start >= range.End);
                break;
            case StatementTarget.Next:
                end = Math.Min(first + 1, count);
                break;
            case StatementTarget.RemainingLine when first < count:
                int line = entries[first].StartLine;
                end = LowerBound(i => entries[i].StartLine > line);
                break;
        }
        if (first == end) return new(AnalysisOutcome.NoTarget, [], [], null, 0, 0, 0) { ReachedEof = first == count };
        return new(AnalysisOutcome.Certified, new Slice(entries, first, end-first), [],
            end < count ? entries[end].Span.Start : null, 0, 0, 0);

        int LowerBound(Func<int, bool> match)
        {
            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (match(mid)) hi = mid;
                else lo = mid + 1;
            }
            return lo;
        }
    }

    private sealed class Slice(IReadOnlyList<CertifiedStatement> source, int first, int length) : IReadOnlyList<CertifiedStatement>
    {
        public int Count => length;
        public CertifiedStatement this[int index] => (uint)index < length ? source[first+index] : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<CertifiedStatement> GetEnumerator()
        {
            for (int i=0; i<length; i++) yield return source[first+i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
