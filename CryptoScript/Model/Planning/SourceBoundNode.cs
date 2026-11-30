using CryptoScript.Model.Ast;
using P = CryptoScriptParser;

namespace CryptoScript.Model.Planning;

// Consume the original descriptors in lockstep with an already mapped node. This checks
// ownership and contextual roles without invoking ANTLR or resolving runtime values.
internal sealed class SourceBoundNode(WorkerToken[] tokens, CancellationToken cancellation)
{
    private int at;
    private WorkerToken Token => at < tokens.Length ? tokens[at] : throw new InvalidDataException();
    private static void Require(bool condition) { if (!condition) throw new InvalidDataException(); }
    private void Take(string value, int kind)
    {
        cancellation.ThrowIfCancellationRequested();
        Require(Token.Kind == kind && Token.Text == value);
        at++;
    }
    private void Punctuation(string value) { Require(Token.Text == value); at++; }
    internal static bool IsLiteral(int kind) => kind is P.HEX_STRING or P.BASE64_STRING or P.NORMAL_STRING or P.INT or P.PATH_VALUE or P.TR31_STRING;
    private void Literal(string value) { Require(IsLiteral(Token.Kind)); Take(value, Token.Kind); }
    private void Raw(string value, int from)
    {
        int consumed = 0;
        for (int i = from; i < at; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var text = tokens[i].Text.AsSpan();
            Require(value.AsSpan(consumed).StartsWith(text, StringComparison.Ordinal));
            consumed += text.Length;
        }
        Require(consumed == value.Length);
    }

    internal void Validate(StatementNode node)
    {
        switch (node)
        {
            case VariableDeclarationStatementNode declaration:
                var d = declaration.Declaration;
                Require(Token.Kind is >= P.T_KEY and <= P.T_TR31H);
                Take(d.TypeName, Token.Kind);
                Binding(d.Identifier, d.Initializer, d.Parameters, d.Tr31Header, allowEmpty: true);
                Raw(declaration.RawText, 0);
                break;
            case AssignmentStatementNode a:
                Binding(a.Identifier, a.Initializer, a.Parameters, a.Tr31Header, allowEmpty: false);
                Raw(a.RawText, 0);
                break;
            case FunctionCallStatementNode statement: Call(statement.Call); break;
            default: throw new InvalidDataException();
        }
        Require(at == tokens.Length);
    }
    private void Binding(string name, ExpressionNode? initializer, ParameterListInitializerNode parameters, Tr31HeaderInitializerNode? header, bool allowEmpty)
    {
        Take(name, P.ID);
        Punctuation("=");
        int forms = (initializer == null ? 0 : 1) + (parameters.Items.Count == 0 ? 0 : 1) + (header == null ? 0 : 1);
        Require(forms == 1 || allowEmpty && forms == 0);
        switch (initializer)
        {
            case LiteralInitializerNode literal: Literal(literal.RawText); break;
            case FunctionCallExpressionNode call: Call(call); break;
            case null: break;
            default: throw new InvalidDataException();
        }
        foreach (var parameter in parameters.Items)
        {
            int start = at;
            Require(IsParameter(Token.Kind));
            Parameter(parameter.TypeName!, parameter.RawValue!);
            Raw(parameter.RawText, start);
        }
        if (header != null)
        {
            int start = at;
            Punctuation("{");
            var fields = header.Fields ?? throw new InvalidDataException();
            Require(fields.Count > 0);
            foreach (var field in fields)
            {
                Header(field.Name, field.RawValue);
                Punctuation(";");
            }
            Punctuation("}");
            Raw(header.RawText, start);
        }
    }
    private static bool IsParameter(int kind) => kind is P.PARAM_TYPE or P.P_POLYNOM or P.P_SHAREFORMAT;
    private void PairName(string name)
    {
        Take(name, Token.Kind);
        Punctuation(":");
    }

    private void Parameter(string name, string value)
    {
        int kind = Token.Kind;
        PairName(name);
        Require(IsParameterValue(kind, Token.Kind, value));
        Take(value, Token.Kind);
    }

    internal static bool IsParameterValue(int kind, int valueKind, string value) =>
        kind switch
        {
            P.P_POLYNOM => valueKind == P.NORMAL_STRING && value is "\"SHAMIR-GF256-11B\"" or "\"SHAMIR-GF256-11D\"",
            P.P_SHAREFORMAT => valueKind == P.NORMAL_STRING && value is "\"X-Y\"" or "\"Y-X\"" or "\"SEPARATE-X\"",
            P.PARAM_TYPE => valueKind is P.MECHANISM or P.PADDING or P.HEX_STRING or P.BASE64_STRING or
                P.ID or P.VARIANT_VALUE or P.NORMAL_STRING or P.INT,
            _ => false
        };

    private void Header(string name, string value)
    {
        Require(Token.Kind is P.ID or P.TR31_FIELD_NAME or P.TR31_OPT_BLOCK_DATA);
        PairName(name);
        Require(Token.Kind is P.ID or P.FN or P.TR31_FIELD_VALUE or P.INT or P.NUM or P.KV_00 or P.NORMAL_STRING or P.HEX_STRING);
        Take(value, Token.Kind);
    }

    private void Option(string name, string value)
    {
        PairName(name);
        Require(IsLiteral(Token.Kind) || Token.Kind is P.ID or P.FN or P.MECHANISM or P.PADDING or P.VARIANT_VALUE);
        Take(value, Token.Kind);
    }
    private void Open(FunctionCallExpressionNode call)
    {
        Require(call.Source?.Line == Token.Line && call.Source.Column == Token.Column + 1);
        Take(call.Name, P.FN);
        Punctuation("(");
    }
    private bool HasFunctionTopic(int start) => tokens[start + 2].Kind == P.FN &&
        start + 3 < tokens.Length && tokens[start + 3].Text != "(";

    private void Call(FunctionCallExpressionNode root)
    {
        var stack = new Stack<(FunctionCallExpressionNode Call, int Next, int Start)>();
        int start = at;
        Open(root);
        stack.Push((root, 0, start));
        while (stack.TryPop(out var row))
        {
            cancellation.ThrowIfCancellationRequested();
            if (row.Next == row.Call.Arguments.Count)
            {
                Punctuation(")");
                Raw(row.Call.CallText, row.Start);
                continue;
            }
            if (row.Next != 0) Punctuation(",");
            stack.Push((row.Call, row.Next + 1, row.Start));
            var argument = row.Call.Arguments[row.Next];
            if (row.Call.Name == "CreateHeader")
                Require((argument is HeaderAttributeArgumentNode) == (row.Call.Arguments[0] is HeaderAttributeArgumentNode));
            switch (argument)
            {
                case NestedCallArgumentNode nested:
                    int child = at;
                    Open(nested.Call);
                    stack.Push((nested.Call, 0, child));
                    break;
                case LiteralArgumentNode literal: Literal(literal.RawText); break;
                case MechanismArgumentNode mechanism: Take(mechanism.RawText, P.MECHANISM); break;
                case VariableArgumentNode variable:
                    Require(Token.Kind == P.ID || Token.Kind == P.FN && row.Call.Name is "Load" or "SecureLoad" or "Delete" or "SecureSave");
                    Require(!(row.Call.Name == "Info" && !HasFunctionTopic(row.Start) && variable.Identifier is "tr31" or "tr31attributes"));
                    Take(variable.Identifier, Token.Kind);
                    break;
                case InfoArgumentNode info:
                    Require(Token.Kind == P.INFO || row.Call.Name == "Info" &&
                        (row.Next == 0 && Token.Kind == P.FN || Token.Kind == P.ID && !HasFunctionTopic(row.Start) && Token.Text is "tr31" or "tr31attributes"));
                    Take(info.RawText, Token.Kind);
                    break;
                case HeaderAttributeArgumentNode field:
                    Require(row.Call.Name == "CreateHeader");
                    Header(field.Name, field.RawValue);
                    break;
                case SecureOptionArgumentNode option:
                    Require(row.Call.Name == "SecureSave" && Token.Kind is P.SOPT_SECUREMODE or P.SOPT_SECUREKDF or
                        P.SOPT_ARGONMEM or P.SOPT_ARGONITER or P.SOPT_ARGONLANES or P.SOPT_PBKDFITER);
                    Option(option.Name, option.RawValue);
                    break;
                case ParameterArgumentNode param:
                    if (Token.Kind == P.P_ONCONFLICT) Option(param.TypeName, param.RawValue);
                    else Parameter(param.TypeName, param.RawValue);
                    break;
                default: throw new InvalidDataException();
            }
        }
    }
}
