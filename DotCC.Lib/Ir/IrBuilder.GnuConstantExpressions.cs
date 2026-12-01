using System.Collections.Generic;
using DotCC.Backends;
using LALR.CC.LexicalGrammar;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private readonly Dictionary<Symbol, long> _gnuAutoConstants = new();
    private readonly Dictionary<Symbol, CExpr> _pointerInitializers = new();
    private readonly HashSet<Symbol> _foldedNullPointers = new();

    private void RecordLocalInitializer(Symbol symbol, CExpr? initializer)
    {
        if (FoldIntegerInitializer(symbol, initializer) is { } integer) _gnuAutoConstants.Add(symbol, integer);
        else if (initializer is not null && symbol.Type is { IsVolatile: false, IsAtomic: false, Unqualified: CType.Pointer }
            && Unparen(initializer) is Call or Cast or NullPtr)
            _pointerInitializers.Add(symbol, initializer);
    }

    private readonly List<ComptimeFold> _gnuConstantQueries = new();
    private readonly List<ComptimeFold> _gnuInlineConstantQueries = new();
    private Dictionary<Symbol, FuncDef>? _constantInlineReturns;
    private readonly HashSet<Symbol> _evaluatingInlineReturns = new();

    private CExpr BuildTypesCompatible(Item first, Item second)
    {
        var left = RemoveTypeofQualifiers(ResolveType(first)).Unqualified;
        var right = RemoveTypeofQualifiers(ResolveType(second)).Unqualified;
        return BooleanInteger(CompatibleGlobalTypes(left, right));
    }

    private CExpr BuildChooseExpr(Item condition, Item whenTrue, Item whenFalse)
    {
        var selector = BuildExpr(condition);
        if (!selector.Type.IsInteger || ConstEval(selector) is not { } value)
            throw new IrUnsupportedException("__builtin_choose_expr requires an integer constant selector");
        return BuildExpr(value != 0 ? whenTrue : whenFalse);
    }

    private CExpr BuildConstantP(Item operand)
    {
        var expression = BuildExpr(operand);
        while (expression is Paren p) expression = p.Inner;
        if (expression is LitFloat or LitStr or LitU16Str or LitU32Str || ConstEval128(expression) is not null)
            return BooleanInteger(true);
        if (expression is VarRef { Sym: { Kind: SymKind.Param, Type: { IsInteger: true, IsVolatile: false, IsAtomic: false } } })
            return new ComptimeFold(expression) { Type = CType.Int, Resolved = BooleanInteger(false) };
        if (_gnuAutoConstants.Count == 0) return BooleanInteger(false);
        bool readsCandidate = false, writes = false;
        VaListLifetimeValidator.Walk(expression, node =>
        {
            readsCandidate |= node is VarRef variable && _gnuAutoConstants.ContainsKey(variable.Sym);
            writes |= node is Assign or Call or IndirectCall or StatementExpression
                or Unary { Op: UnOp.PreInc or UnOp.PostInc or UnOp.PreDec or UnOp.PostDec };
        });
        if (!readsCandidate || writes) return BooleanInteger(false);
        // Use zero in required constant contexts during binding. Revisit
        // runtime queries once the whole defining function has been checked.
        return new ComptimeFold(expression) { Type = CType.Int, Resolved = BooleanInteger(false) };
    }

    private void FinishGnuConstantQueries()
    {
        foreach (var (symbol, constant) in _gnuAutoConstants)
            if (!symbol.AddressTaken) symbol.GnuFoldedLocal = constant;
        if (_gnuConstantQueries.Count != 0)
        {
            foreach (var query in _gnuConstantQueries)
                if (query.Inner is VarRef { Sym.Kind: SymKind.Param }) _gnuInlineConstantQueries.Add(query);
                else query.Resolved = BooleanInteger(ConstEval128(query.Inner) is not null);
        }
        _gnuConstantQueries.Clear();
        _gnuAutoConstants.Clear();
    }

    // A static inline's read-only parameter can be constant at each direct
    // call site even when the calls pass different values. Resolve that GNU
    // query without duplicating the body. An escaped callback or unknown
    // caller keeps its original conservative result.
    internal void PrepareCSharpConstantEvaluation()
    {
        _constantInlineReturns = Functions.Where(function => function.Sym.Storage == Storage.Static
            && function.Sym.IsInline && function.Sym.IntrinsicOverride is null && !function.Variadic
            && function.Body.Stmts is [Return { Value: { } value }]
            && (value.Type.IsInteger || value.Type.Unqualified is CType.Pointer))
            .ToDictionary(function => function.Sym);
        foreach (var function in _constantInlineReturns.Values)
        {
            var result = ((Return)function.Body.Stmts[0]).Value!;
            var type = ((CType.Func)function.Sym.Type.Unqualified).Return;
            var folded = FoldMacroConstant(new Cast(type, result) { Type = type });
            if (folded is LitInt { Value: { } integer }) function.Sym.ConstantReturnTruth = integer != 0;
            else if (folded is not null && IsFoldedNull(folded)) function.Sym.ConstantReturnTruth = false;
        }
        foreach (var (symbol, initializer) in _pointerInitializers)
            if (!symbol.AddressTaken && FoldMacroConstant(initializer) is { } folded && IsFoldedNull(folded))
                _foldedNullPointers.Add(symbol);
        FinishInlineConstantQueries();
    }

    private void FinishInlineConstantQueries()
    {
        if (_gnuInlineConstantQueries.Count == 0 && !_hasGnuCallError) return;
        bool ReadOnlyInteger(Symbol parameter) => !parameter.AddressTaken && parameter.Type is
            { IsInteger: true, IsVolatile: false, IsAtomic: false };
        var candidates = Functions.Where(function => function.Sym.Storage == Storage.Static
            && function.Sym.IsInline && function.Params.Any(ReadOnlyInteger)).Select(function => function.Sym).ToHashSet();
        var calls = new Dictionary<Symbol, List<IReadOnlyList<CExpr>>>();
        var escaped = new HashSet<Symbol>();
        var assigned = new HashSet<Symbol>();
        void Record(CExpr expression)
        {
            if (expression is VarRef { Sym.Kind: SymKind.Func } reference && candidates.Contains(reference.Sym))
                escaped.Add(reference.Sym);
            CExpr? changed = expression switch
            {
                Assign assignment => assignment.Target,
                Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } unary => unary.Operand,
                _ => null,
            };
            if (changed is not null && Unparen(changed) is VarRef { Sym.Kind: SymKind.Param } variable)
                assigned.Add(variable.Sym);
            if (expression is not Call { CalleeSym: { } symbol } call || !candidates.Contains(symbol)) return;
            if (!calls.TryGetValue(symbol, out var sites)) calls.Add(symbol, sites = []);
            sites.Add(call.Args);
        }
        foreach (var global in Globals)
            if (global.Init is { } initializer) VaListLifetimeValidator.Walk(initializer, Record);
        foreach (var function in Functions) VaListLifetimeValidator.Walk(function.Body, Record);

        var known = new Dictionary<Symbol, long[]>();
        long[]? Domain(Symbol parameter, int index, List<IReadOnlyList<CExpr>> sites)
        {
            var values = new HashSet<long>();
            foreach (var args in sites)
            {
                if (index >= args.Count) return null;
                var value = Unparen(args[index]);
                if (value is VarRef variable && known.TryGetValue(variable.Sym, out var forwarded))
                {
                    foreach (long item in forwarded)
                    {
                        var literal = new LitInt(item.ToString(System.Globalization.CultureInfo.InvariantCulture), item)
                            { Type = variable.Type.Unqualified };
                        if (FoldIntegerStore(parameter.Type, literal) is not { } converted) return null;
                        values.Add(converted);
                    }
                }
                else if (FoldIntegerStore(parameter.Type, value) is { } constant) values.Add(constant);
                else return null;
                if (values.Count > 16) return null;
            }
            return values.ToArray();
        }
        bool changed;
        do
        {
            changed = false;
            foreach (var function in Functions)
            {
                if (escaped.Contains(function.Sym) || !calls.TryGetValue(function.Sym, out var sites)) continue;
                for (int index = 0; index < function.Params.Count; index++)
                {
                    var parameter = function.Params[index];
                    if (known.ContainsKey(parameter) || assigned.Contains(parameter) || !ReadOnlyInteger(parameter)
                        || Domain(parameter, index, sites) is not { } values) continue;
                    known.Add(parameter, values);
                    changed = true;
                }
            }
        } while (changed);
        foreach (var (parameter, values) in known)
        {
            parameter.GnuInlineArgumentValues = values;
            if (values.Length == 1) parameter.GnuFoldedLocal = values[0];
        }
        foreach (var query in _gnuInlineConstantQueries)
            if (query.Inner is VarRef variable && known.ContainsKey(variable.Sym)) query.Resolved = BooleanInteger(true);
        _gnuInlineConstantQueries.Clear();
    }

    private long? FoldIntegerInitializer(Symbol symbol, CExpr? initializer)
    {
        var type = symbol.Type;
        return initializer != null && type.IsInteger && !type.IsVolatile && !type.IsAtomic
            ? FoldIntegerStore(type, initializer) : null;
    }

    private long? FoldIntegerStore(CType type, CExpr value) =>
        FoldMacroConstant(new Cast(type.Unqualified, value) { Type = type.Unqualified }) is { } folded
            ? ConstEval(folded) : null;

    private static bool IsFoldedNull(CExpr value) => value is NullPtr or LitInt { Value: 0 }
        or Cast { Target.Unqualified: CType.Pointer, Operand: LitInt { Value: 0 } };

    private CExpr? FoldConstantInlineReturn(Call call)
    {
        if (call.SemanticTarget is not null || call.CalleeSym is not { } symbol || _constantInlineReturns is null
            || !_constantInlineReturns.TryGetValue(symbol, out var function)
            || function.Params.Count != call.Args.Count || !call.Args.All(CSharpBackend.IsPure)
            || !_evaluatingInlineReturns.Add(symbol)) return null;

        var previous = function.Params.Select(parameter => parameter.GnuFoldedLocal).ToArray();
        try
        {
            for (int i = 0; i < function.Params.Count; i++)
            {
                var parameter = function.Params[i];
                parameter.GnuFoldedLocal = parameter.Type is { IsInteger: true, IsVolatile: false, IsAtomic: false }
                    ? FoldIntegerStore(parameter.Type, call.Args[i]) : null;
            }
            var result = ((Return)function.Body.Stmts[0]).Value!;
            return FoldMacroConstant(new Cast(call.Type, result) { Type = call.Type });
        }
        finally
        {
            for (int i = 0; i < function.Params.Count; i++) function.Params[i].GnuFoldedLocal = previous[i];
            _evaluatingInlineReturns.Remove(symbol);
        }
    }

    // GNU statement expressions can compute a constant through a few branches
    // and assignments, as in Linux's mapping from sizeof to BPF instruction
    // widths. Only write temporary integer locals declared by this expression.
    private CExpr? FoldIntegerStatementExpression(StatementExpression expression)
    {
        if (expression.Value is null || !expression.Type.IsInteger || expression.RequiresEnclosingControlFlow)
            return null;
        var locals = new Dictionary<Symbol, long?>();
        bool AssignLocal(Symbol symbol, CExpr value)
        {
            if (FoldIntegerStore(symbol.Type, value) is not { } constant) return false;
            symbol.GnuFoldedLocal = constant;
            return true;
        }
        bool Execute(CStmt? statement)
        {
            switch (statement)
            {
                case null: return true;
                case Block block: return block.Stmts.All(Execute);
                case Seq sequence: return sequence.Stmts.All(Execute);
                case DeclStmt { ScopeCleanup: null } declaration:
                    foreach (var (symbol, initializer) in declaration.Decls)
                    {
                        if (initializer is null || symbol.Storage != Storage.Auto || symbol.AddressTaken
                            || !symbol.Type.IsInteger || symbol.Type.IsVolatile || symbol.Type.IsAtomic) return false;
                        locals.Add(symbol, symbol.GnuFoldedLocal);
                        if (!AssignLocal(symbol, initializer)) return false;
                    }
                    return true;
                case ExprStmt { Expr: Assign { CompoundOp: null, Target: VarRef target } assignment }
                    when locals.ContainsKey(target.Sym):
                    return AssignLocal(target.Sym, assignment.Value);
                case If branch when FoldMacroConstant(branch.Cond) is { } folded && ConstEval(folded) is { } condition:
                    return Execute(condition != 0 ? branch.Then : branch.Else);
                default: return false;
            }
        }
        try { return Execute(expression.Body) ? FoldMacroConstant(expression.Value) : null; }
        finally
        {
            foreach (var (symbol, previous) in locals) symbol.GnuFoldedLocal = previous;
        }
    }

    private static CExpr BooleanInteger(bool result)
        => new LitInt(result ? "1" : "0", result ? 1 : 0) { Type = CType.Int };
}
