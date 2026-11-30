using Antlr4.Runtime;
using Antlr4.Runtime.Misc;

namespace CryptoScript.Model.Planning;

// Direct UTF-16 indexing. AntlrInputStream(string) copies the entire input, including an unrelated tail.
internal sealed class AnalysisInput(StatementText source, long allowance, CancellationToken cancellation, bool contained = false) : ICharStream
{
    public int Index { get; private set; }
    public int Size => source.Length;
    public string SourceName => "editor";
    internal long Remaining => Math.Max(0, allowance - Work);
    internal long RetainedBytes { get; set; } = 128;
    internal long RequestBytes { get; set; }
    internal long ResponseBytes { get; set; }
    internal TimeSpan WorkerCpu { get; set; }
    internal long WorkerAllocatedBytes { get; set; }
    internal long WorkerPeakWorkingSet { get; set; }
    internal int MaxRuleDepth { get; set; }
    internal int Predictions { get; set; }
    internal int ReachSets { get; set; }
    internal int Furthest { get; private set; }
    internal int WorkOffset { get; private set; }
    internal long CharacterReads { get; private set; }
    internal long SlicedUnits { get; private set; }
    // Only sequential first reads extend this sparse physical-coordinate index. A refusal
    // can resolve an earlier lexer/lookahead offset with at most one block of rereads.
    private const int BlockSize = 512;
    private readonly List<(int Line, int Column, bool AfterCr)> checkpoints = [(1, 1, false)];
    private (int Line, int Column, bool AfterCr) frontier = (1, 1, false);
    private int tracked;

    private static (int Line, int Column, bool AfterCr) Advance((int Line, int Column, bool AfterCr) at, char ch) =>
        ch switch
        {
            '\r' => (at.Line + 1, 1, true),
            '\n' => (at.Line + (at.AfterCr ? 0 : 1), 1, false),
            _ => (at.Line, at.Column + 1, false)
        };

    internal char ReadAt(int offset)
    {
        WorkOffset = offset;
        char ch = source[offset];
        CharacterReads++;
        Furthest = Math.Max(Furthest, offset + 1);
        if (offset == tracked)
        {
            frontier = Advance(frontier, ch);
            if (++tracked % BlockSize == 0) checkpoints.Add(frontier);
        }
        return ch;
    }

    internal SourceIssue Locate(SourceIssue issue)
    {
        int offset = issue.Span.Start;
        if (offset > tracked) return issue;
        var location = offset == tracked ? frontier : checkpoints[offset / BlockSize];
        if (offset != tracked)
            for (int i = offset - offset % BlockSize; i < offset; i++)
                location = Advance(location, ReadAt(i));
        return issue with { Line = location.Line, Column = location.Column };
    }

    internal long Work { get; private set; }

    internal void Charge(long amount = 1, int? offset = null)
    {
        WorkOffset = offset ?? Index;
        cancellation.ThrowIfCancellationRequested();
        Work += amount;
        if (Work > allowance) throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "source work", offset ?? Index, "work units", Work, allowance);
    }

    public int LA(int i)
    {
        if (i == 0) return 0;
        long target = (long)Index + (i < 0 ? i : i - 1);
        Charge(offset: (int)Math.Clamp(target, 0, Size));
        if (target < 0 || target >= Size) return IntStreamConstants.EOF;
        return ReadAt((int)target);
    }

    public void Consume()
    {
        if (!contained || (Index & 15) == 0) Charge();
        if (Index >= Size) throw new InvalidOperationException("Consume at EOF.");
        Index++;
    }

    public int Mark() => -1;
    public void Release(int marker) { }
    public void Seek(int index) { Charge(); Index = Math.Clamp(index, 0, Size); }
    public string GetText(Interval interval)
    {
        int end = Math.Min(interval.b, Size - 1);
        int length = Math.Max(0, end - interval.a + 1);
        if (contained && length > RegionalWorkerProtocol.FrameLimit / 2)
            throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "scalar bytes", interval.a, "UTF-16 bytes",
                2L * length, RegionalWorkerProtocol.FrameLimit);
        Charge(1L + (contained ? (length + 15L) / 16 : length));
        string slice = source.Substring(interval.a, length);
        SlicedUnits += length;
        if (length > 0) Furthest = Math.Max(Furthest, end + 1);
        return slice;
    }
}
