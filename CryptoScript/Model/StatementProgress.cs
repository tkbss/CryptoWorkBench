namespace CryptoScript.Model;

/// <summary>Runner-owned progress. Read after the admitted call has drained.</summary>
public sealed class StatementProgress
{
    // A desktop frame may sample these two counters while the evaluator owns the list below.
    private int entered, returned;
    public int Entered => Volatile.Read(ref entered);
    public int Returned => Volatile.Read(ref returned);
    // The renderer samples this bounded window. A slot tag distinguishes a wrapped or
    // not-yet-published result. Consumers never read a growing evaluator-owned list live.
    public const int RecentResultCapacity = 1024;
    private readonly int[] recent = new int[RecentResultCapacity];
    private int errorAt;
    internal void RecordAttributedError(int index) => Volatile.Write(ref errorAt, index);

    public bool? RecentReturnHadError(int index)
    {
        if (index <= 0 || index > Returned) return null;
        int tag = Volatile.Read(ref recent[(index - 1) % recent.Length]);
        return tag == index ? false : tag == -index ? true : null;
    }

    public Guid ExecutionId { get; private set; }
    private readonly List<long> revisions = new();
    public IReadOnlyList<long> ReturnedRevisions => revisions.AsReadOnly();

    private readonly Dictionary<int, Ast.SourcePosition> operations = new();
    public Ast.SourcePosition? OperationSource(int id) => operations.GetValueOrDefault(id);
    internal void RecordOperation(int id, Ast.SourcePosition? position)
    {
        if (position is not null) operations.Add(id, position);
    }

    internal void Enter(Guid execution, int index) { ExecutionId = execution; Volatile.Write(ref entered, index); }
    internal void Return(int index, long revision)
    {
        revisions.Add(revision);
        Volatile.Write(ref recent[(index - 1) % recent.Length], Volatile.Read(ref errorAt) == index ? -index : index);
        Volatile.Write(ref returned, index);
    }
}
