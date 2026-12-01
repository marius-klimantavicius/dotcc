using System.Text;
using System.Linq;
using DotCC.Ir;

namespace DotCC.Backends;

internal sealed partial class CSharpBackend
{
    // GNU C can jump from the loop step into an if-body at its terminal
    // break. This is also the pattern used by Linux's scoped cleanup guards.
    // Jumping directly to the loop exit has the same effects and avoids
    // entering the nested C# block.
    private static bool PostExitsLoop(For loop) =>
        loop.Post is { } post
        && CFlowFacts.StatementValue(post) is StatementExpression { Value: null, Body.Stmts: [Goto jump] }
        && loop.Body is If { Then: Block branch }
        && branch.Stmts.LastOrDefault() is Labeled { Body: Break } label
        && jump.Label == label.Name;

    private (string Condition, string[] Preparation) PrepareLoopCondition(CExpr expression)
    {
        var outer = _pending.ToArray();
        _pending.Clear();
        var canHoist = _canHoist;
        // Statement storage is safe in the per-test block. Enable the existing
        // lazy branch lowering when it is needed, without changing ordinary
        // comma conditions that already have an inline representation.
        _canHoist = HasLazyEffects(expression);
        try
        {
            if (ConditionOutcome(expression, out var evaluate) is { } known)
            {
                if (evaluate is not null)
                {
                    _canHoist = true;
                    _pending.Add(RenderStmtExpr(evaluate));
                }
                return (known ? "true" : "false", _pending.ToArray());
            }
            var condition = LoopCondition(expression);
            return (condition, _pending.ToArray());
        }
        finally
        {
            _pending.Clear();
            _pending.AddRange(outer);
            _canHoist = canHoist;
        }
    }

    private void RenderWhile(StringBuilder output, While loop, int indent)
    {
        var (condition, preparation) = PrepareLoopCondition(loop.Cond);
        var pad = Pad(indent);
        if (preparation.Length == 0)
        {
            output.Append(pad).Append("while (").Append(condition).Append(")\n");
            WithNormalBreak(() => Nested(output, loop.Body, indent));
            return;
        }
        // Some value carriers need real statement storage even when comma
        // hoisting is disabled. Those statements belong to each test, before
        // the body and after any continue, including the final false test.
        output.Append(pad).Append("while (true)\n").Append(pad).Append("{\n");
        foreach (var statement in preparation) output.Append(Pad(indent + 1)).Append(statement).Append(";\n");
        output.Append(Pad(indent + 1)).Append("if (!(").Append(condition).Append(")) break;\n");
        WithNormalBreak(() => Nested(output, loop.Body, indent + 1));
        output.Append(pad).Append("}\n");
    }

    private void RenderDoWhile(StringBuilder output, DoWhile loop, int indent)
    {
        var (condition, preparation) = PrepareLoopCondition(loop.Cond);
        var pad = Pad(indent);
        if (preparation.Length == 0)
        {
            output.Append(pad).Append("do\n");
            WithNormalBreak(() => Nested(output, loop.Body, indent));
            output.Append(pad).Append("while (").Append(condition).Append(");\n");
            return;
        }
        var test = "__dotcc_do_test" + _clCounter++;
        var inner = Pad(indent + 1);
        output.Append(pad).Append("while (true)\n").Append(pad).Append("{\n");
        WithNormalBreak(() => Nested(output, loop.Body, indent + 1), test);
        output.Append(inner).Append(test).Append(":\n");
        foreach (var statement in preparation) output.Append(inner).Append(statement).Append(";\n");
        output.Append(inner).Append("if (!(").Append(condition).Append(")) break;\n");
        output.Append(pad).Append("}\n");
    }

    // Expose proven constant conditions to C# reachability and omit references
    // in unevaluated operands of constant short-circuit expressions.
    private string LoopCondition(CExpr condition) => KnownCondition(condition) switch
    {
        false => "false",
        true => "true",
        _ => $"Cond.B({Expr(DecayEnum(condition))})",
    };
}
