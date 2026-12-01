using DotCC.Ir;
using System.Linq;

namespace DotCC.Backends;

internal sealed partial class CSharpBackend
{
    private static bool ForInitializerNeedsStorage(CStmt initializer)
    {
        if (initializer is DeclStmt declaration && declaration.Decls.Any(ReferencesOwnStorage)) return true;
        bool storage = false;
        foreach (var expression in AddressStatementExpressions(initializer))
            VaListLifetimeValidator.Walk(expression, node =>
            {
                if (node is CommaOp or StatementExpression or Unary { Op: UnOp.AddrOf, Operand.IsLValue: false }) storage = true;
            });
        // A for initializer runs once. Give comma side effects and compound
        // objects statement storage in the loop's enclosing scope, retaining their lifetime across
        // the body and post expression without a delegate capturing addressed locals.
        return storage;
    }

    private static bool ReferencesOwnStorage(LocalDecl declaration)
    {
        if (declaration.Init is not { } initializer) return false;
        bool found = false;
        VaListLifetimeValidator.Walk(initializer, node =>
        {
            if (node is VarRef variable && variable.Sym == declaration.Sym) found = true;
        });
        return found;
    }
}
