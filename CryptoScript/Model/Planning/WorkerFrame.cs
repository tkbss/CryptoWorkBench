using CryptoScript.Model.Ast;

namespace CryptoScript.Model.Planning;

// Keep serializer recursion independent of CryptoScript call depth on both sides of the pipe.
// Each call has one row. A nested argument references an earlier row by original source position.
internal sealed record WorkerFrame(WorkerResponse Result, FunctionCallExpressionNode[] Calls)
{
    public Guid Build { get; init; }
    public string? Profile { get; init; }
    public int Protocol { get; init; }
    public bool ScalarBinding { get; init; }

    private static WorkerFrame Stamp(WorkerFrame frame) => frame with
    {
        Build = RegionalWorkerProtocol.BuildId, Profile = AnalysisBudget.Profile, Protocol = RegionalWorkerProtocol.Version
    };

    internal static WorkerFrame Pack(WorkerResponse response, WorkerRequest? request = null)
    {
        if (request != null && response.Node != null && IsScalarBinding(request.Tokens))
        {
            // The parent already owns every scalar code unit. Verify the mapper agreed before eliding it.
            new SourceBoundNode(request.Tokens, default).Validate(response.Node);
            return Stamp(new(response with { Node = null }, []) { ScalarBinding = true });
        }
        var rows = new List<FunctionCallExpressionNode>();
        FunctionCallExpressionNode Flatten(FunctionCallExpressionNode root)
        {
            var pending = new Stack<(FunctionCallExpressionNode Call, bool Finish)>();
            pending.Push((root, false));
            while (pending.TryPop(out var visit))
            {
                if (visit.Finish)
                    rows.Add(WithChildren(visit.Call, Reference));
                else
                {
                    pending.Push((visit.Call, true));
                    foreach (var arg in visit.Call.Arguments)
                        if (arg is NestedCallArgumentNode nested) pending.Push((nested.Call, false));
                }
            }
            return Reference(root);
        }
        var node = ChangeRoot(response.Node, Flatten);
        return Stamp(new(response with { Node = node }, rows.ToArray()));
    }

    private static bool IsScalarBinding(WorkerToken[] t) =>
        (t.Length == 3 && t[0].Kind == CryptoScriptParser.ID ||
         t.Length == 4 && t[0].Kind is >= CryptoScriptParser.T_KEY and <= CryptoScriptParser.T_TR31H && t[1].Kind == CryptoScriptParser.ID)
        && t[^2].Text == "=" && SourceBoundNode.IsLiteral(t[^1].Kind);

    internal WorkerResponse Unpack(WorkerRequest request, CancellationToken cancellation = default)
    {
        if (Build != RegionalWorkerProtocol.BuildId || Profile != AnalysisBudget.Profile || Protocol != RegionalWorkerProtocol.Version ||
            Calls == null || Calls.Length > request.Tokens.Length || Result.Id != request.Id)
            throw new InvalidDataException();
        if (ScalarBinding)
        {
            var t = request.Tokens;
            if (!request.Map || Result.Outcome != AnalysisOutcome.Certified || Result.Node != null || Calls.Length != 0 || !IsScalarBinding(t))
                throw new InvalidDataException();
            var literal = new LiteralInitializerNode(t[^1].Text);
            var parameters = new ParameterListInitializerNode(Array.Empty<ParameterInitializerNode>());
            var raw = string.Concat(t.Select(token => token.Text));
            StatementNode binding = t.Length == 3 ? new AssignmentStatementNode(t[0].Text, literal, parameters, null, raw)
                : new VariableDeclarationStatementNode(new(t[1].Text, t[0].Text, literal, parameters, null), raw);
            var scalar = Result with { Node = binding };
            RegionalWorker.Validate(scalar, request, cancellation);
            return scalar;
        }
        var complete = new Dictionary<SourcePosition, FunctionCallExpressionNode>();
        var seen = new HashSet<SourcePosition>();
        FunctionCallExpressionNode Resolve(FunctionCallExpressionNode reference)
        {
            if (reference.Arguments.Count != 0 || reference.CallText != "" || reference.Source == null ||
                !complete.Remove(reference.Source, out var call) || call.Name != reference.Name)
                throw new InvalidDataException();
            return call;
        }
        foreach (var row in Calls)
        {
            cancellation.ThrowIfCancellationRequested();
            if (row.Source == null || !seen.Add(row.Source)) throw new InvalidDataException();
            complete.Add(row.Source, WithChildren(row, Resolve));
        }
        var node = ChangeRoot(Result.Node, Resolve);
        if (complete.Count != 0) throw new InvalidDataException();
        var result = Result with { Node = node };
        RegionalWorker.Validate(result, request, cancellation);
        return result;
    }

    private static FunctionCallExpressionNode Reference(FunctionCallExpressionNode call) =>
        new(call.Name, "", Array.Empty<FunctionCallArgumentNode>()) { Source = call.Source };

    private static FunctionCallExpressionNode WithChildren(FunctionCallExpressionNode call,
        Func<FunctionCallExpressionNode, FunctionCallExpressionNode> convert) =>
        call with { Arguments = Array.AsReadOnly(call.Arguments.Select(arg => arg is NestedCallArgumentNode child
            ? new NestedCallArgumentNode(convert(child.Call)) : arg).ToArray()) };

    private static StatementNode? ChangeRoot(StatementNode? node, Func<FunctionCallExpressionNode, FunctionCallExpressionNode> convert) =>
        node switch
        {
            FunctionCallStatementNode statement => statement with { Call = convert(statement.Call) },
            AssignmentStatementNode { Initializer: FunctionCallExpressionNode call } a => a with { Initializer = convert(call) },
            VariableDeclarationStatementNode { Declaration.Initializer: FunctionCallExpressionNode call } d =>
                d with { Declaration = d.Declaration with { Initializer = convert(call) } },
            _ => node
        };
}
