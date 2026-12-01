#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private CStmt BuildGnuCleanupDeclaration(Item attributes, Item declaration)
    {
        var prototype = declaration.Content switch
        {
            C.DeclFunctionProto function => function.Arg0,
            C.DeclExternFunctionProto function => function.Arg1,
            _ => (Item?)null,
        };
        if (prototype is { } functionSignature)
        {
            RegisterProto(functionSignature, blockScope: true, attributes: attributes);
            return EmptyStmt(SrcPos.From(declaration));
        }

        string? cleanup = null;
        void Read(Item item)
        {
            switch (item.Content)
            {
                case C.AttrListCons list: Read(list.Arg0); Read(list.Arg2); break;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') == "unused": break;
                case C.AttrCall call when Tok(call.Arg0).Trim('_') == "cleanup"
                    && call.Arg2.Content is C.Var function:
                    if (cleanup is not null)
                        throw new IrUnsupportedException("duplicate GNU cleanup attribute");
                    cleanup = Tok(function.Arg0);
                    break;
                case C.AttrCall call: throw new IrUnsupportedException("unsupported GNU local declaration attribute: " + Tok(call.Arg0));
                case C.AttrIdent name: throw new IrUnsupportedException("unsupported GNU local declaration attribute: " + Tok(name.Arg0));
                default: throw new IrUnsupportedException("unsupported GNU local declaration attribute");
            }
        }
        if (attributes.Content is not C.GnuFunctionAttrs list)
            throw new IrUnsupportedException("unsupported GNU local declaration attributes");
        Read(list.Arg3);
        var built = BuildDeclStmt(declaration);
        return cleanup is null ? built : AddCleanup(built, cleanup);
    }

    private CStmt AddCleanup(CStmt declaration, string cleanup)
    {
        if (HasScopeCleanup(declaration))
            throw new IrUnsupportedException("duplicate GNU cleanup attribute");
        return declaration switch
        {
            DeclStmt locals when locals.Decls.Count != 0 => locals with
            {
                ScopeCleanup = new Block(locals.Decls.Reverse()
                    .Select(local => CleanupCall(local.Sym, cleanup)).ToArray()),
            },
            ArrayDecl array => array with { ScopeCleanup = CleanupCall(array.Sym, cleanup) },
            Seq multi => multi with { Stmts = multi.Stmts.Select(item => AddCleanup(item, cleanup)).ToArray() },
            _ => throw new IrUnsupportedException("GNU cleanup requires an automatic object"),
        };
    }

    private static bool HasGnuCleanupAttribute(Item attributes) => attributes.Content switch
    {
        C.GnuFunctionAttrs list => HasGnuCleanupAttribute(list.Arg3),
        C.AttrListCons pair => HasGnuCleanupAttribute(pair.Arg0) || HasGnuCleanupAttribute(pair.Arg2),
        C.AttrCall call => Tok(call.Arg0).Trim('_') == "cleanup",
        _ => false,
    };

    private (string? Function, int Alignment) PeelCleanupAttributes(ref Item type)
    {
        string? cleanup = null;
        int alignment = 0;
        while (type.Content is C.TypeGnuAttributes attributed && HasGnuCleanupAttribute(attributed.Arg1))
        {
            alignment = Math.Max(alignment, ReadGnuObjectAttributes(attributed.Arg1, allowSection: false,
                allowCleanup: function =>
                {
                    if (cleanup is not null) throw new IrUnsupportedException("duplicate GNU cleanup attribute");
                    cleanup = function;
                }).Alignment);
            type = attributed.Arg0;
        }
        return (cleanup, alignment);
    }

    private CStmt CleanupCall(Symbol local, string cleanup)
    {
        var functionSymbol = _symbols.Resolve(cleanup);
        if (functionSymbol is not { Kind: SymKind.Func, Type: CType.Func signature }
            || signature.Variadic || signature.Params.Count != 1)
            throw new IrUnsupportedException("GNU cleanup requires a declared one-parameter function");
        _referencedFuncs.Add(cleanup);
        var pointerType = new CType.Pointer(local.Type);
        if (signature.Params[0].Unqualified is not CType.Pointer parameter
            || (parameter.Pointee.Unqualified != CType.Void
                && !CompatibleGlobalTypes(parameter.Pointee.Unqualified, local.Type.Unqualified)))
            throw new IrUnsupportedException("GNU cleanup parameter must accept the declared object's address");
        local.AddressTaken = true;
        var address = new Unary(UnOp.AddrOf, new VarRef(local) { Type = local.Type, IsLValue = true })
            { Type = pointerType };
        return new ExprStmt(new Call(cleanup, new CExpr[] { address }, signature.Params, functionSymbol)
            { Type = signature.Return });
    }

    private static bool HasScopeCleanup(CStmt statement) => statement switch
    {
        { ScopeCleanup: not null } => true,
        Seq sequence => sequence.Stmts.Any(HasScopeCleanup),
        _ => false,
    };

    private static List<CStmt> RewriteScopeCleanups(List<CStmt> statements)
    {
        for (var index = 0; index < statements.Count; index++)
        {
            if (statements[index] is not Seq sequence || !HasScopeCleanup(sequence)) continue;
            statements.RemoveAt(index);
            statements.InsertRange(index, sequence.Stmts);
            index--;
        }
        for (var index = statements.Count - 1; index >= 0; index--)
        {
            if (statements[index] is not { ScopeCleanup: { } cleanup } declaration) continue;
            var tail = new Block(statements.Skip(index + 1).ToArray());
            statements.RemoveRange(index, statements.Count - index);
            statements.Add(declaration with { ScopeCleanup = null });
            statements.Add(new DeferGuard(tail, cleanup, OnErrorOnly: false) { Pos = declaration.Pos });
        }
        return statements;
    }
}
