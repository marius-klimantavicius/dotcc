using System;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private bool TryGnuScalarAlignment(Item attributes, out int alignment, bool allowSection = false)
    {
        var found = false;
        var strongest = 0;
        System.Collections.Generic.List<Item>? sections = null;
        bool Walk(Item item)
        {
            switch (item.Content)
            {
                case C.AttrListCons list: return Walk(list.Arg0) && Walk(list.Arg2);
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') is "unused" or "used": return true;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') == "aligned":
                    found = true;
                    strongest = Math.Max(strongest, GnuMaximumNaturalAlignment);
                    return true;
                case C.AttrCall call when Tok(call.Arg0).Trim('_') == "aligned":
                    found = true;
                    strongest = Math.Max(strongest, CheckedAlignment(ConstEval(BuildExpr(call.Arg2))
                        ?? throw new IrUnsupportedException("GNU aligned requires a constant integer")));
                    return true;
                case C.AttrCall call when allowSection && Tok(call.Arg0).Trim('_') == "section":
                    (sections ??= new()).Add(call.Arg2);
                    return true;
                default: return false;
            }
        }
        var supported = attributes.Content is C.GnuFunctionAttrs attrs && Walk(attrs.Arg3);
        alignment = strongest;
        if (supported && found && sections is not null)
            foreach (var section in sections)
                _resolvedSection = MergeSections(_resolvedSection, ReadSectionName(section));
        return supported && found;
    }

    private CType WithScalarAlignment(CType type, int alignment, Item source)
    {
        if (alignment == 0) return type;
        if (type.Unqualified is CType.Named named && _structFields.ContainsKey(named.Name)
            && SizeOfConst(type) is long size && size % alignment == 0 && alignment >= AlignOfConst(type))
            return type with { AlignmentOverride = alignment };
        if (type.Unqualified is not (CType.Prim or CType.LongDoubleStorage16 or CType.Pointer or CType.Func or CType.Enum))
            throw new IrUnsupportedException($"GNU aligned type attribute on '{type.Describe()}' at "
                + $"{SourceFileOrigin.Of(source)?.Name ?? "<source>"}:{source.Position.Line}:{source.Position.Column}");
        return type with { AlignmentOverride = alignment };
    }
}
