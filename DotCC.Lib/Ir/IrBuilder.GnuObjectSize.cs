using System;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    // Fold the remaining bytes when the source expression establishes object
    // provenance. A pointer variable alone has no bound in the C type system.
    private long? GnuPointerExtent(CExpr expression, bool subobject)
    {
        var pointer = Unparen(expression);
        switch (pointer)
        {
            case LitStr literal:
                return EmitHelpers.StringByteLength(literal.Segments);
            case Cast { Target.Unqualified: CType.Pointer, Operand.Type.Unqualified: CType.Pointer or CType.Array } cast:
                return GnuPointerExtent(cast.Operand, subobject);
            case Unary { Op: UnOp.AddrOf } address:
                return GnuAddressExtent(Unparen(address.Operand), subobject);
            case Binary { Op: BinOp.Add or BinOp.Sub } arithmetic:
            {
                var origin = arithmetic.Left;
                var index = arithmetic.Right;
                if (arithmetic.Op == BinOp.Add && origin.Type.IsInteger) (origin, index) = (index, origin);
                return GnuOffsetExtent(origin, index, subobject, arithmetic.Op == BinOp.Sub);
            }
            default:
                return SourceObjectType(pointer).Unqualified is CType.Array { Count: not null, RuntimeCount: null }
                    ? GnuAddressExtent(pointer, subobject) : null;
        }
    }

    private long? GnuAddressExtent(CExpr value, bool subobject)
    {
        switch (value)
        {
            case Index index:
                return GnuOffsetExtent(index.Base, index.Idx, subobject);
            case Unary { Op: UnOp.Deref } indirect:
                return GnuPointerExtent(indirect.Operand, subobject);
            case Member member when !subobject:
            {
                var owner = StructCanonical(MemberOwnerType(member.Base.Type, member.Arrow));
                if (owner is null) return null;
                int? offset;
                try { offset = OffsetOfConstPath(owner, [member.Field]); }
                catch (IrUnsupportedException) { return null; }
                long? remaining = member.Arrow ? GnuPointerExtent(member.Base, false) : GnuAddressExtent(Unparen(member.Base), false);
                return remaining is { } size && offset is { } delta && size >= delta ? size - delta : null;
            }
            case Member { Type.Unqualified: CType.Array { Count: 0 } }:
                return null; // GNU trailing zero-length arrays can have additional storage.
            case VarRef or Member:
                return GnuFixedSize(SourceObjectType(value));
            default:
                return null;
        }
    }

    private long? GnuOffsetExtent(CExpr pointer, CExpr index, bool subobject, bool subtract = false)
    {
        var element = pointer.Type.Unqualified switch
        {
            CType.Pointer p => p.Pointee,
            CType.Array array => array.Element,
            _ => null,
        };
        if (element is null || GnuFixedSize(element) is not { } width || ConstEval(index) is not { } count
            || GnuPointerExtent(pointer, subobject) is not { } size) return null;
        var offset = (Int128)count * width * (subtract ? -1 : 1);
        return offset >= 0 && offset <= size ? size - (long)offset : null;
    }

    private int? GnuFixedSize(CType type)
    {
        if (type.Unqualified is CType.Array { Count: null } or CType.Array { RuntimeCount: not null } or CType.Func) return null;
        if (type.Unqualified is CType.VoidType) return 1;
        try
        {
            RequireCompleteObject(type, "__builtin_object_size");
            return Layout(type).Size;
        }
        catch (IrUnsupportedException) { return null; }
    }
}
