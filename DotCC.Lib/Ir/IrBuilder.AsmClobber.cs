using LALR.CC.LexicalGrammar;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private CStmt BuildAsmClobber(Item instructions, Item clobber, SrcPos pos)
    {
        if (!AsmTextEquals(instructions, "") || !AsmTextEquals(clobber, "memory"))
            throw new IrUnsupportedException("inline asm requires an empty template and a single memory clobber");
        return CompilerFence(pos);
    }

    private CStmt BuildAsmOperand(Item instructions, Item constraint, Item operand, SrcPos pos)
    {
        if (!AsmTextEquals(instructions, "") || !AsmTextEquals(constraint, "+rm") ||
            BuildExpr(operand) is not VarRef { Sym: { IsGlobal: false }, IsLValue: true } variable ||
            !variable.Type.IsInteger || variable.Type.IsConst || variable.Type.IsVolatile || variable.Type.IsAtomic)
            throw new IrUnsupportedException("empty inline asm with an output requires one '+rm' ordinary local integer");
        // The empty template leaves the operand untouched.
        return CompilerFence(pos);
    }

    private bool AsmTextEquals(Item text, string expected)
        => EmitHelpers.StringByteValues(CollectStrSegments(text)).SequenceEqual(expected.Select(c => (int)c));

    private CStmt BuildAsmTiedOperand(Item instructions, Item outputConstraint, Item output,
        Item inputConstraint, Item input, SrcPos pos)
    {
        if (!AsmTextEquals(instructions, "") || !AsmTextEquals(outputConstraint, "=r") || !AsmTextEquals(inputConstraint, "0") ||
            BuildExpr(output) is not VarRef { Sym.IsGlobal: false, IsLValue: true } variable ||
            BuildExpr(input) is not VarRef source || !ReferenceEquals(variable.Sym, source.Sym) ||
            (!variable.Type.IsInteger && !variable.Type.IsPointerLowered) ||
            variable.Type.IsConst || variable.Type.IsVolatile || variable.Type.IsAtomic)
            throw new IrUnsupportedException("empty inline asm with a tied input requires one ordinary local integer or pointer");
        return CompilerFence(pos);
    }

    private CStmt BuildAsmInputClobber(Item instructions, Item constraint, Item operand, Item clobber, SrcPos pos)
    {
        if (!AsmTextEquals(instructions, "") || !AsmTextEquals(constraint, "r") || !AsmTextEquals(clobber, "memory"))
            throw new IrUnsupportedException("empty inline asm with a memory clobber supports one 'r' input");
        var value = BuildExpr(operand);
        if (!value.Type.IsInteger && !value.Type.IsPointerLowered)
            throw new IrUnsupportedException("inline asm 'r' input requires an integer or pointer");
        return new Seq([new ExprStmt(value) { Pos = pos }, CompilerFence(pos)]) { Pos = pos };
    }

    private static CStmt CompilerFence(SrcPos pos)
    {
        // Use the existing compiler fence lowering. The CLR implements it
        // with a full memory barrier, which is stronger than the C clobber.
        var order = new LitInt("5", 5) { Type = CType.Int };
        return new ExprStmt(new Call("atomic_signal_fence", [order]) { Type = CType.Void }) { Pos = pos };
    }
}
