using Antlr4.Runtime;
using CryptoScript.Model;
using CryptoScript.Model.Ast;
using CryptoScript.Model.Planning;

internal static class FrameConsistencyFixture
{
    internal static string Source(string field) => field switch
    {
        "scalar" or "identifier" or "type" => "VAR result=1",
        "contextual-parameter" => "PARAM p=#SHAREFORMAT:\"X-Y\"",
        "contextual-header" => "CreateHeader(KBVID:D)",
        "assignment-value" => "sample=1",
        _ => "Print(1,2)"
    };

    internal static WorkerRequest Request(string field)
    {
        var lexer = new CryptoScriptLexer(new AntlrInputStream(Source(field)));
        var tokens = lexer.GetAllTokens().Select(t => new WorkerToken(t.Type,t.StartIndex,t.StopIndex,t.Line,t.Column,t.Text)).ToArray();
        return new(1,tokens,true,1,2_000_000);
    }

    internal static WorkerFrame Altered(WorkerRequest request, string field)
    {
        var node = AntlrToStatement.Map(ParserBuilder.StringBuild(Source(field)).program().statement(0));
        if (node is VariableDeclarationStatementNode binding)
        {
            var d = binding.Declaration;
            node = binding with { Declaration = field switch
            {
                "contextual-parameter" => d with { Parameters = d.Parameters with { Items = [] } },
                "scalar" => d with { Initializer = new LiteralInitializerNode("2") },
                "identifier" => d with { Identifier = "other" },
                _ => d with { TypeName = "KEY" }
            }};
        }
        if (node is AssignmentStatementNode assignment && field == "assignment-value")
            node = assignment with { Initializer = null };
        if (node is FunctionCallStatementNode call)
        {
            var c = call.Call;
            node = call with { Call = field switch
            {
                "contextual-header" => c with { Arguments = [new ParameterArgumentNode("KBVID", "D")] },
                "omit" => c with { Arguments = [c.Arguments[0]] },
                "reorder" => c with { Arguments = [c.Arguments[1],c.Arguments[0]] },
                "duplicate" => c with { Arguments = [c.Arguments[0],c.Arguments[0]] },
                "function" => c with { Name = "Other" },
                "ownership" => c with { Source = new(1,2) },
                _ => c
            }};
        }
        var frame = WorkerFrame.Pack(new(request.Id,AnalysisOutcome.Certified,node,request.Tokens[0].Start,
            request.Tokens[^1].Stop+1,1,1,0,0));
        return field switch
        {
            "build" => frame with { Build = Guid.Empty },
            "profile" => frame with { Profile = "other" },
            "protocol" => frame with { Protocol = -1 },
            _ => frame
        };
    }
}
