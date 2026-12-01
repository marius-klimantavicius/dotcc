using System.Collections.Generic;
using System.Linq;
using System.Text;
using DotCC.Ir;

namespace DotCC.Backends;

internal sealed partial class CSharpBackend
{
    private bool _hasInlineArgumentDomains;
    // C profiles commonly leave declarations/references in `if (0 && ...)`
    // branches. C# still binds unreachable source, so omit only branches whose
    // condition is provably effect-free and whose body has no possible entry.
    // This deliberately does not fold general arithmetic, casts or variables.
    private static bool? ConstantTruth(CExpr expression) => expression switch
    {
        LitInt { Value: { } value } => value != 0,
        LitBool literal => literal.Value,
        NullPtr or Cast { Target.Unqualified: CType.Pointer, Operand: LitInt { Value: 0 } } => false,
        EnumConstRef enumeration => enumeration.Sym.ConstValue != 0,
        Paren parenthesized => ConstantTruth(parenthesized.Inner),
        ComptimeFold { Resolved: { } resolved } => ConstantTruth(resolved),
        Cast cast when cast.Target.Unqualified == CType.Bool => ConstantTruth(cast.Operand),
        Unary { Op: UnOp.LogNot } unary => ConstantTruth(unary.Operand) is { } truth ? !truth : null,
        Binary { Op: BinOp.LogAnd } binary => ConstantTruth(binary.Left) switch
        {
            false => false,
            true => ConstantTruth(binary.Right),
            null => null,
        },
        Binary { Op: BinOp.LogOr } binary => ConstantTruth(binary.Left) switch
        {
            true => true,
            false => ConstantTruth(binary.Right),
            null => null,
        },
        CondExpr conditional => ConstantTruth(conditional.Cond) is { } chooseThen
            ? ConstantTruth(chooseThen ? conditional.Then : conditional.Else) : null,
        _ => null,
    };

    // A C label (including a case label nested in another statement) can enter
    // a branch without evaluating its condition. Unknown control nodes are
    // retained conservatively. A nested switch's own section labels cannot be
    // entered from outside that switch, but ordinary labels in its bodies can.
    private static bool CanDiscardBranch(CStmt? statement) => statement switch
    {
        null => true,
        Labeled or CaseLabelStmt => false,
        Block block => block.Stmts.All(CanDiscardBranch),
        Seq sequence => sequence.Stmts.All(CanDiscardBranch),
        If conditional => CanDiscardBranch(conditional.Then) && CanDiscardBranch(conditional.Else),
        While loop => CanDiscardBranch(loop.Body),
        DoWhile loop => CanDiscardBranch(loop.Body),
        For loop => CanDiscardBranch(loop.Init) && CanDiscardBranch(loop.Body),
        Switch selection => selection.Sections.All(section => section.Body.All(CanDiscardBranch)),
        DeclStmt or ArrayDecl or ExprStmt or Return or Break or Continue or Goto or FallthroughMarker => true,
        _ => false,
    };

    // Labels targeted only inside an unreachable arm cannot introduce an
    // entry into it. GNU statement expressions with enclosing transfers and
    // nested switch case labels retain the conservative behavior.
    private Block? _functionBody;
    private Dictionary<string, int>? _functionJumps;
    private bool _hasExpressionJump;

    private bool CanOmitArm(CStmt? arm)
    {
        if (CanDiscardBranch(arm)) return true;
        if (_functionBody is null || arm is not Block) return false;
        if (_functionJumps is null)
        {
            _functionJumps = new();
            WalkAddressStatements(_functionBody, statement =>
            {
                if (statement is Goto jump)
                    _functionJumps[jump.Label] = _functionJumps.GetValueOrDefault(jump.Label) + 1;
            }, expression => _hasExpressionJump |= expression is StatementExpression { RequiresEnclosingControlFlow: true });
        }
        if (_hasExpressionJump) return false;

        var labels = new HashSet<string>();
        var jumps = new Dictionary<string, int>();
        bool ordinary = true;
        WalkAddressStatements(arm, statement =>
        {
            if (statement is Labeled label) labels.Add(label.Name);
            else if (statement is Goto jump) jumps[jump.Label] = jumps.GetValueOrDefault(jump.Label) + 1;
            else if (statement is not (Block or Seq or If or While or DoWhile or For or Switch or DeclStmt
                or ArrayDecl or ExprStmt or Return or Break or Continue or FallthroughMarker)) ordinary = false;
        }, _ => { });
        return ordinary && labels.All(label => jumps.GetValueOrDefault(label) == _functionJumps.GetValueOrDefault(label));
    }

    // Linux user-access macros jump from a nested scope to the first label
    // in an otherwise skipped error block. Expose its entry in the enclosing
    // scope, retaining the block itself for its declarations and cleanups.
    private void EmitBlockItem(StringBuilder output, CStmt statement, int indent)
    {
        if (statement is If { Else: null, Then: Block { Stmts: [Labeled entry, ..] } body } branch
            && KnownCondition(branch.Cond) == false)
        {
            var past = "__dotcc_skip_handler" + _clCounter++;
            var pad = Pad(indent);
            output.Append(pad).Append("goto ").Append(past).Append(";\n");
            output.Append(pad).Append(DotCC.EmitHelpers.Id(entry.Name)).Append(":\n");
            Stmt(output, body with { Stmts = body.Stmts.Skip(1).Prepend(entry.Body).ToArray() }, indent);
            output.Append(pad).Append(past).Append(": ;\n");
            return;
        }
        Stmt(output, statement, indent);
    }

    // A store immediately followed by a side-effect-free test supplies a
    // value at this program point, even if the local changes again later.
    // Substitute it only while proving the test, never while emitting an arm.
    private CStmt FoldTestAfterStore(CStmt? previous, CStmt statement)
    {
        if (statement is not If branch || !IsPure(branch.Cond)) return statement;
        var (symbol, value) = previous switch
        {
            ExprStmt { Expr: Assign { CompoundOp: null, Target: VarRef variable } assignment } =>
                (variable.Sym, assignment.Value),
            DeclStmt { Decls: [var declaration] } => (declaration.Sym, declaration.Init),
            _ => (null, null),
        };
        if (symbol is not { IsGlobal: false, Kind: SymKind.Var } || value is null ||
            symbol.Type.IsVolatile || symbol.Type.IsAtomic) return statement;
        var stored = _foldConstant(new Cast(symbol.Type, value) { Type = symbol.Type });
        long? bits = stored switch
        {
            LitInt integer => integer.Value,
            NullPtr or Cast { Target.Unqualified: CType.Pointer, Operand: LitInt { Value: 0 } } => 0,
            _ => null,
        };
        if (bits is null) return statement;
        var saved = symbol.GnuFoldedLocal;
        try
        {
            symbol.GnuFoldedLocal = bits;
            return KnownCondition(branch.Cond) is { } takeThen
                ? branch with { Cond = new LitInt(takeThen ? "1" : "0", takeThen ? 1 : 0) { Type = CType.Int } }
                : statement;
        }
        finally { symbol.GnuFoldedLocal = saved; }
    }

    private bool TryEmitConstantIf(StringBuilder output, If conditional, int indent)
    {
        var known = ConditionOutcome(conditional.Cond, out var evaluate);
        if (known is not { } chooseThen
            || !CanOmitArm(chooseThen ? conditional.Else : conditional.Then)) return false;
        var selected = chooseThen ? conditional.Then : conditional.Else;
        if (evaluate is not null)
        {
            if (!CanDiscardBranch(selected)) return false;
            var statements = new List<CStmt> { new ExprStmt(evaluate) };
            if (selected is not null) statements.Add(selected);
            Stmt(output, new Block(statements), indent);
        }
        else if (selected is not null)
            Stmt(output, selected, indent);
        else
            output.Append(Pad(indent)).Append(";\n");
        return true;
    }

    // A decisive right operand fixes the truth value, though evaluating the
    // left operand may still have observable effects.
    private bool? ConditionOutcome(CExpr condition, out CExpr? evaluate)
    {
        evaluate = null;
        if (KnownCondition(condition) is { } known) return known;
        var operand = CFlowFacts.StatementValue(condition);
        bool negate = false;
        while (operand is Unary { Op: UnOp.LogNot } logicalNot)
        {
            negate = !negate;
            operand = CFlowFacts.StatementValue(logicalNot.Operand);
        }
        if (operand is Call { SemanticTarget: null, CalleeSym.ConstantReturnTruth: { } always })
        {
            // Arguments can have side effects even when the return value is fixed.
            evaluate = operand;
            return negate ? !always : always;
        }
        if (CFlowFacts.StatementValue(condition) is StatementExpression
                { RequiresEnclosingControlFlow: false, Value: { } result }
            && KnownCondition(result) is { } truth)
        {
            evaluate = condition;
            return truth;
        }
        if (CFlowFacts.StatementValue(condition) is Binary { Op: BinOp.LogOr or BinOp.LogAnd } logical
            && KnownCondition(logical.Right) is { } right && right == (logical.Op == BinOp.LogOr))
        {
            if (!IsPure(logical.Left)) evaluate = logical.Left;
            return right;
        }
        return null;
    }

    private bool? KnownCondition(CExpr condition)
    {
        bool? Fold() => ConstantTruth(condition) ?? (_foldConstant(condition) is { } folded ? ConstantTruth(folded) : null);
        var direct = Fold();
        if (direct is not null || !_hasInlineArgumentDomains) return direct;

        Symbol? parameter = null;
        bool combination = false;
        VaListLifetimeValidator.Walk(condition, expression =>
        {
            if (expression is not VarRef { Sym: { GnuInlineArgumentValues.Length: > 1 } symbol }) return;
            if (parameter != null && parameter != symbol) combination = true;
            parameter = symbol;
        });
        if (combination || parameter?.GnuInlineArgumentValues is not { } values) return null;
        var saved = parameter.GnuFoldedLocal;
        try
        {
            bool? result = null;
            foreach (long value in values)
            {
                parameter.GnuFoldedLocal = value;
                if (Fold() is not { } answer || result is { } previous && previous != answer) return null;
                result = answer;
            }
            return result;
        }
        finally { parameter.GnuFoldedLocal = saved; }
    }

    private Switch FoldConstantSwitch(Switch selection)
    {
        var type = CType.IntegerPromote(selection.Subject.Type);
        long? Value(CExpr expression) => _foldConstant(new Cast(type, expression) { Type = type }) is { } folded
            && TryConstInt(folded, out var value) ? value : null;
        if (!type.IsInteger) return selection;
        long? subject = Value(selection.Subject);
        var operand = selection.Subject;
        while (operand is Paren parenthesized) operand = parenthesized.Inner;
        var domain = operand is VarRef variable ? variable.Sym.GnuInlineArgumentValues : null;
        if (subject is null && domain is null) return selection;

        int fallback = -1;
        var cases = new Dictionary<long, int>();
        for (int index = 0; index < selection.Sections.Count; ++index)
        {
            var section = selection.Sections[index];
            if (!section.Body.All(CanDiscardBranch)) return selection;
            foreach (var label in section.Labels)
            {
                if (label.CaseExpr is null)
                {
                    if (fallback != -1) return selection;
                    fallback = index;
                    continue;
                }
                if (label.HiExpr is not null || Value(label.CaseExpr) is not { } value || !cases.TryAdd(value, index)) return selection;
            }
        }
        int End(int start)
        {
            int end = start;
            while (end >= 0 && end < selection.Sections.Count)
            {
                if (selection.Sections[end++].Body.Any(TerminatesAfterFolding)) break;
            }
            return end;
        }
        // C permits storage declared before a case label to be used after the
        // label skips initialization. Keep those bodies when pruning a case.
        bool DeclaresInSwitch(CStmt statement) => statement is DeclStmt or ArrayDecl
            || statement is Seq sequence && sequence.Stmts.Any(DeclaresInSwitch);
        if (subject is null)
        {
            if (fallback < 0 || selection.Sections[fallback].Body.Any(DeclaresInSwitch)) return selection;
            foreach (long value in domain!)
            {
                int entry = cases.GetValueOrDefault(value, fallback);
                if (entry <= fallback && fallback < End(entry)) return selection;
            }
            var reachable = selection.Sections.ToArray();
            var unreachable = new ExprStmt(new Call("__dotcc_unreachable", []) { Type = CType.Void });
            reachable[fallback] = reachable[fallback] with { Body = [unreachable] };
            return selection with { Sections = reachable };
        }

        int first = cases.GetValueOrDefault(subject.Value, fallback);
        if (first < 0) return selection;
        int end = End(first);
        if (selection.Sections.Take(first).Any(section => section.Body.Any(DeclaresInSwitch))
            || fallback > first && fallback < end) return selection;
        var sections = selection.Sections.Skip(first).Take(end - first).ToArray();
        // The dispatch is proven, so make its entry exhaustive for C#'s
        // definite return analysis. Surviving labels handle fallthrough.
        sections[0] = sections[0] with { Labels = [new SwitchLabel(null)] };
        return selection with { Sections = sections };
    }

    private bool TerminatesAfterFolding(CStmt statement) => statement switch
    {
        Block block => block.Stmts.Any(TerminatesAfterFolding),
        Seq sequence => sequence.Stmts.Any(TerminatesAfterFolding),
        If conditional when ConditionOutcome(conditional.Cond, out _) is { } chooseThen =>
            (chooseThen ? conditional.Then : conditional.Else) is { } chosen && TerminatesAfterFolding(chosen),
        _ => Terminates(statement),
    };
}
