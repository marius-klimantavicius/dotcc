using System.Text;
using DotCC.Ir;

namespace DotCC.Backends;

internal sealed partial class CSharpBackend
{
    private bool HasLazyEffects(CExpr expression)
    {
        var comma = false;
        var statementExpression = false;
        var addressedLocal = false;
        var branchStorage = false;
        VaListLifetimeValidator.Walk(expression, node =>
        {
            if (node is CommaOp) comma = true;
            if (node is StatementExpression) statementExpression = true;
            if (node is StatementExpression { RequiresEnclosingControlFlow: true }) branchStorage = true;
            if (node is StackArray or Member { Arrow: false, Type.Unqualified: CType.Array, Base.IsLValue: false }
                or Unary { Op: UnOp.AddrOf, Operand.IsLValue: false })
                branchStorage = true;
            if (node is NullCoalesce coalesce && (IsAlignedOptional(coalesce.Left.Type)
                || coalesce.Left.Type.Unqualified is CType.Optional { Inner.Unqualified: CType.ErrorSetType }))
                branchStorage = true;
            if (node is VarRef { Sym.IsGlobal: false, Sym.AddressTaken: true }) addressedLocal = true;
            // Indexing a fixed buffer takes its address in C#, even without an
            // explicit C address-of operator on the enclosing automatic struct.
            if (node is Member { Arrow: false, Type.Unqualified: CType.Array } member)
            {
                var owner = CFlowFacts.StatementValue(member.Base);
                while (owner is Member { Arrow: false } nested)
                    owner = CFlowFacts.StatementValue(nested.Base);
                if (owner is VarRef { Sym.IsGlobal: false }) addressedLocal = true;
            }
        });
        // Array literals and array members of returned/temporary aggregates need
        // addressable storage in their selected branch. A
        // conditional's common-type inference otherwise turns it into Span<T>,
        // and hoisting both arms would also execute unselected side effects.
        return branchStorage || (comma || statementExpression) && addressedLocal;
    }

    // Keep lazy comma/statement-expression effects in their original branch,
    // without a delegate capturing C stack locals that may be addressed elsewhere.
    private string RenderLazyConditional(CondExpr expression)
    {
        var condition = Expr(DecayEnum(expression.Cond));
        var prefixes = _pending.ToArray();
        _pending.Clear();
        var name = "__conditional" + _clCounter++;
        var body = new StringBuilder();
        var isVoid = expression.Type.Unqualified is CType.VoidType;
        void Arm(CExpr value)
        {
            if (isVoid) Stmt(body, new ExprStmt(value), 1);
            else
            {
                var rendered = Hoist(body, Pad(1), () => Coerced(value, expression.Type));
                body.Append(Pad(1)).Append(name).Append(" = ").Append(rendered).Append(";\n");
            }
        }
        try
        {
            body.Append("if (Cond.B(").Append(condition).Append("))\n{\n");
            Arm(expression.Then);
            body.Append("}\nelse\n{\n");
            Arm(expression.Else);
            body.Append("}");
        }
        finally
        {
            _pending.Clear();
            _pending.AddRange(prefixes);
        }
        if (!isVoid) _pending.Add(Cs(expression.Type) + " " + name + " = default");
        _pending.Add(body.ToString());
        return isVoid ? "((global::System.Action)(static () => { }))()" : name;
    }

    private (string, int) RenderLazyLogical(Binary expression)
    {
        var truth = new Unary(UnOp.LogNot, new Unary(UnOp.LogNot, expression.Right) { Type = CType.Int }) { Type = CType.Int };
        CExpr Literal(int value) => new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
        var conditional = expression.Op == BinOp.LogAnd
            ? new CondExpr(expression.Left, truth, Literal(0)) { Type = CType.Int }
            : new CondExpr(expression.Left, Literal(1), truth) { Type = CType.Int };
        return (RenderLazyConditional(conditional), PPrimary);
    }
}
