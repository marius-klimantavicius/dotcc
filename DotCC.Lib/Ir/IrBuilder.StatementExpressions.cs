#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private readonly Stack<Dictionary<string, string>> _localLabelScopes = new();
    private HashSet<string>? _statementExpressionLabels;
    private int _localLabelCounter;
    private int _statementResultCounter;

    private void DeclareLocalLabels(Item item, Dictionary<string, string> labels)
    {
        while (true)
        {
            var (name, next) = item.Content switch
            {
                C.GnuLocalLabelOne one => (Tok(one.Arg0), (Item?)null),
                C.GnuLocalLabelCons more => (Tok(more.Arg0), more.Arg2),
                _ => throw new IrUnsupportedException("invalid GNU local label list"),
            };
            var target = "__dotcc_local_label_" + _localLabelCounter++;
            if (!labels.TryAdd(name, target))
                throw new IrUnsupportedException("duplicate GNU local label " + name);
            _statementExpressionLabels?.Add(target);
            if (next is null) return;
            item = next;
        }
    }

    private string ResolveLocalLabel(string name)
    {
        foreach (var labels in _localLabelScopes)
            if (labels.TryGetValue(name, out var target)) return target;
        return name;
    }

    private static void RejectStatementExpressionStorage(CExpr expression)
    {
        bool UsesValueTemporary(CExpr node) => node switch
        {
            StatementExpression => true,
            Paren p => UsesValueTemporary(p.Inner),
            Member { Arrow: false } member => UsesValueTemporary(member.Base),
            CommaOp comma => UsesValueTemporary(comma.Items[^1]),
            _ => false,
        };
        if (UsesValueTemporary(expression))
            throw new IrUnsupportedException("statement expression used as an lvalue");
    }

    private void ValidateGnuObjectAttribute(Item item)
    {
        if (item.Content is C.GnuObjectAttrsPair pair)
        {
            ValidateGnuObjectAttribute(pair.Arg0);
            ValidateGnuObjectAttribute(pair.Arg1);
            return;
        }
        if (item.Content is not C.GnuFunctionAttrs attributes)
            throw new IrUnsupportedException("unsupported GNU attribute on object or parameter");
        void Validate(Item current)
        {
            switch (current.Content)
            {
                case C.AttrListCons list: Validate(list.Arg0); Validate(list.Arg2); break;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') is "unused" or "used" or "nonstring": break;
                case C.AttrCall call when Tok(call.Arg0).Trim('_') == "counted_by" && call.Arg2.Content is C.Var: break;
                case C.AttrIdent name: throw UnsupportedAttribute(name.Arg0);
                case C.AttrCall call: throw UnsupportedAttribute(call.Arg0);
                default: throw new IrUnsupportedException("unsupported GNU attribute on object or parameter");
            }
        }
        Validate(attributes.Arg3);
    }

    private static IrUnsupportedException UnsupportedAttribute(Item name) => new(
        $"unsupported GNU attribute on object or parameter: {Tok(name)} at {SourceFileOrigin.Of(name)?.Name ?? "<source>"}:{name.Position.Line}");

    private CExpr BuildStatementExpression(Item item)
    {
        var outerLabels = _statementExpressionLabels;
        var labels = new HashSet<string>(StringComparer.Ordinal);
        _statementExpressionLabels = labels;
        Block body;
        try { body = BuildBlock(item); }
        finally { _statementExpressionLabels = outerLabels; }
        bool needsEnclosingFlow = false;
        bool RequireEnclosingFlow()
        {
            needsEnclosingFlow = true;
            return true;
        }
        // Transfers out of the expression need an emitted block in the
        // enclosing function. Transfers wholly inside it also work in a delegate.
        bool Supported(CStmt statement, int loops = 0, int switches = 0) => statement switch
        {
            DeclStmt or ExprStmt => true,
            ArrayDecl => RequireEnclosingFlow(),
            Block block => block.Stmts.All(child => Supported(child, loops, switches)),
            Seq sequence => sequence.Stmts.All(child => Supported(child, loops, switches)),
            If conditional => Supported(conditional.Then, loops, switches) &&
                (conditional.Else is null || Supported(conditional.Else, loops, switches)),
            While loop => Supported(loop.Body, loops + 1, switches),
            DoWhile loop => Supported(loop.Body, loops + 1, switches),
            For loop => (loop.Init is null || Supported(loop.Init, loops, switches))
                && Supported(loop.Body, loops + 1, switches),
            Switch choice => choice.Sections.All(section => section.Body.All(child => Supported(child, loops, switches + 1))),
            DeferGuard guard => Supported(guard.Body, loops, switches) && Supported(guard.Cleanup, loops, switches),
            Goto jump => labels.Contains(jump.Label) || RequireEnclosingFlow(),
            Labeled label => labels.Contains(label.Name) && Supported(label.Body, loops, switches),
            Return => RequireEnclosingFlow(),
            Break => loops > 0 || switches > 0,
            Continue => loops > 0,
            _ => false,
        };
        if (body.Stmts.FirstOrDefault(statement => !Supported(statement)) is { } unsupported)
            throw new IrUnsupportedException($"statement expression with control flow or non-scalar declarations: {unsupported.GetType().Name} at {unsupported.Pos}");
        // A label on the trailing expression can be jumped to before the
        // expression produces the block's value.
        Symbol? captured = null;
        (CStmt? Tail, CExpr? Value) ExtractValue(CStmt? statement, bool withinCleanup = false)
        {
            if (statement is ExprStmt expression)
            {
                if (!withinCleanup) return (null, expression.Expr);
                // Evaluate the value while the guarded locals are in scope and
                // carry the result out after their cleanups have run.
                var type = DecayParam(expression.Expr.Type.Unqualified);
                if (type is CType.VoidType or CType.NoReturnType) return (expression, null);
                _symbols.EnterScope();
                try
                {
                    captured = _symbols.Declare(new Symbol
                    {
                        Name = "__dotcc_statement_result_" + _statementResultCounter++,
                        Kind = SymKind.Var, Type = type, Storage = Storage.Auto,
                    });
                }
                finally { _symbols.ExitScope(); }
                var target = new VarRef(captured) { Type = type, IsLValue = true };
                return (expression with { Expr = new Assign(null, target, expression.Expr) { Type = type } }, target);
            }
            if (statement is DeferGuard { Body: Block { Stmts.Count: > 0 } guardedBody } guard)
            {
                var (last, guardedResult) = ExtractValue(guardedBody.Stmts[^1], withinCleanup: true);
                if (guardedResult is null) return (statement, null);
                var statements = guardedBody.Stmts.Take(guardedBody.Stmts.Count - 1).Append(last!).ToArray();
                return (guard with { Body = guardedBody with { Stmts = statements } }, guardedResult);
            }
            if (statement is not Labeled label) return (statement, null);
            var (tail, result) = ExtractValue(label.Body, withinCleanup);
            return (label with { Body = tail ?? EmptyStmt(label.Pos) }, result);
        }
        var (tail, value) = ExtractValue(body.Stmts.LastOrDefault());
        var statements = value is null ? body.Stmts : body.Stmts.Take(body.Stmts.Count - 1)
            .Concat(tail is null ? Array.Empty<CStmt>() : new[] { tail }).ToArray();
        if (captured is not null)
            statements = statements.Prepend(new DeclStmt([new LocalDecl(captured, null)])).ToArray();
        return new StatementExpression(new Block(statements), value)
        {
            Type = value?.Type.Unqualified ?? CType.Void,
            IsLValue = false,
            RequiresEnclosingControlFlow = needsEnclosingFlow,
        };
    }
}
