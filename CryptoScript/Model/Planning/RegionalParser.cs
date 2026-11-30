using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Dfa;
using Antlr4.Runtime.Tree;

namespace CryptoScript.Model.Planning;

/// <summary>Strict production rules with analysis-local prediction caches and accounting.</summary>
internal sealed class RegionalParser : CryptoScriptParser
{
    internal RegionalParser(ITokenStream tokens, AnalysisInput meter, int structuralDepth) : base(tokens)
    {
        var dfa = new DFA[Atn.NumberOfDecisions];
        for (int i = 0; i < dfa.Length; i++) dfa[i] = new DFA(Atn.GetDecisionState(i), i);
        Interpreter = new MeteredPrediction(this, dfa, meter);
        ErrorHandler = new BailErrorStrategy();
        RemoveErrorListeners();
        AddParseListener(new RuleBudget(meter, structuralDepth));
    }

    internal static Ast.StatementNode? ParseRegion(IList<IToken> tokens, AnalysisInput meter, int depth, bool map)
    {
        var parser = new RegionalParser(new AnalysisTokenStream(tokens,meter),meter,depth);
        var program = parser.program();
        var statements = program.statement();
        if (parser.NumberOfSyntaxErrors != 0 || statements.Length != 1 ||
            statements[0].Start.StartIndex != tokens[0].StartIndex || statements[0].Stop.StopIndex != tokens[^1].StopIndex)
            throw new AnalysisRefusal(AnalysisOutcome.SyntaxError,"strict parse",tokens[0].StartIndex);
        meter.Charge();
        if (!map) return null;
        return AntlrToStatement.Map(statements[0]) ?? throw new AnalysisRefusal(AnalysisOutcome.SyntaxError,"mapping",tokens[0].StartIndex);
    }

    // Covers token-stream operations in adaptive prediction as well as ordinary parser consumption.
    private sealed class AnalysisTokenStream(IList<IToken> tokens, AnalysisInput input)
        : CommonTokenStream(new ListTokenSource(tokens))
    {
        public override IToken LT(int k) { input.Charge(); return base.LT(k); }
        public override void Consume() { input.Charge(); base.Consume(); }
        public override void Seek(int index) { input.Charge(); base.Seek(index); }
    }

    private sealed class MeteredPrediction(Parser parser, DFA[] decisions, AnalysisInput meter) :
        ParserATNSimulator(parser, parser.Atn, decisions, new PredictionContextCache())
    {
        public override int AdaptivePredict(ITokenStream tokens, int decision, ParserRuleContext context)
        {
            meter.Predictions++;
            meter.Charge();
            return base.AdaptivePredict(tokens, decision, context);
        }

        protected override ATNConfigSet ComputeReachSet(ATNConfigSet closure, int symbol, bool fullContext)
        {
            meter.Charge(1L + closure.Count);
            meter.ReachSets++;
            var result = base.ComputeReachSet(closure, symbol, fullContext);
            meter.Charge(1L + (result?.Count ?? 0));
            return result!;
        }
    }

    private sealed class RuleBudget(AnalysisInput meter, int structuralDepth) : IParseTreeListener
    {
        private int depth;
        public void EnterEveryRule(ParserRuleContext context)
        {
            meter.Charge();
            meter.MaxRuleDepth = Math.Max(meter.MaxRuleDepth, ++depth);
            // Four enclosing productions per nested FN plus fixed program/declaration scaffolding.
            if (depth > 8 + 4 * structuralDepth)
                throw new AnalysisRefusal(AnalysisOutcome.ResourceLimit, "parser rule depth", meter.Index);
        }
        public void ExitEveryRule(ParserRuleContext context) => depth--;
        public void VisitTerminal(ITerminalNode node) => meter.Charge();
        public void VisitErrorNode(IErrorNode node) =>
            throw new AnalysisRefusal(AnalysisOutcome.SyntaxError, "recovered token", meter.Index);
    }
}
