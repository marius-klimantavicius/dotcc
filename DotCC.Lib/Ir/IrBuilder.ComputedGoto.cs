using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private sealed class ComputedGotoLabels
    {
        public Dictionary<string, LitInt> Addresses { get; } = new(StringComparer.Ordinal);
        public List<SwitchSection> Targets { get; } = new()
        {
            new([new SwitchLabel(null)],
                [new ExprStmt(new Call("__dotcc_unreachable", []) { Type = CType.Void })]),
        };
    }

    private ComputedGotoLabels? _computedGoto;
    private long _nextLabelAddress;

    private CExpr BuildLabelAddress(Item name)
    {
        if (_gate is { GnuExtensions: false } || _computedGoto is not { } labels)
            throw new IrUnsupportedException("label addresses require a GNU C function");
        var label = ResolveLocalLabel(Tok(name));
        if (!labels.Addresses.TryGetValue(label, out var address))
        {
            var value = checked(++_nextLabelAddress);
            address = new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value)
                { Type = CType.ULong };
            labels.Addresses.Add(label, address);
            labels.Targets.Add(new SwitchSection([new SwitchLabel(address)], [new Goto(label)]));
        }
        // Label values are opaque within the function. The integer carries
        // the identity through void* storage and static jump-table initializers.
        var type = new CType.Pointer(CType.Void);
        return new Cast(type, address) { Type = type };
    }

    private CStmt BuildComputedGoto(Item operand)
    {
        if (_gate is { GnuExtensions: false } || _computedGoto is not { } labels)
            throw new IrUnsupportedException("computed goto requires a GNU C function");
        var target = BuildExpr(operand);
        if (target.Type.Unqualified is not CType.Pointer)
            throw new IrUnsupportedException("computed goto requires a label pointer");
        // Keep the shared list until binding has found forward label-address
        // expressions. Existing switch and goto codegen then handles the edges.
        return new Switch(new Cast(CType.ULong, target) { Type = CType.ULong }, labels.Targets);
    }
}
