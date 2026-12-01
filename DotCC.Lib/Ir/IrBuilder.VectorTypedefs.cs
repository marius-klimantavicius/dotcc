using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private void BuildAttributedTypedef(Item typeItem, Item nameItem, Item attributeItem)
    {
        if (attributeItem.Content is C.GnuFunctionAttrs { Arg3.Content: C.AttrIdent marker }
            && Tok(marker.Arg0).Trim('_') == "transparent_union")
        {
            if (typeItem.Content is C.TypeAnonUnion anonymous)
            {
                var alias = Tok(nameItem);
                _typedefs[UserTypedefName(alias)] = DefineTypedefAggregate(null, anonymous.Arg3,
                    nameItem, alias, union: true, pack: SourcePacking.Of(typeItem), transparent: true);
                return;
            }
            if (ResolveType(typeItem).Unqualified is not CType.Named named || !_structIsUnion.GetValueOrDefault(named.Name))
                throw new IrUnsupportedException("GNU transparent_union requires a complete union");
            RegisterTransparentUnion(named.Name);
            _typedefs[UserTypedefName(Tok(nameItem))] = named;
            return;
        }
        if (typeItem.Content is C.TypeTaggedStruct or C.TypeTaggedUnion or C.TypeAnonStruct or C.TypeAnonUnion
            && HasGnuAggregateLayout(attributeItem))
        {
            _typedefs[UserTypedefName(Tok(nameItem))] = ResolveGnuAttributedType(typeItem, attributeItem);
            return;
        }
        if (TryGnuScalarAlignment(attributeItem, out var alignment))
        {
            _typedefs[UserTypedefName(Tok(nameItem))] = WithScalarAlignment(ResolveType(typeItem), alignment, attributeItem);
            return;
        }
        if (attributeItem.Content is not C.GnuFunctionAttrs attributes ||
            attributes.Arg3.Content is not C.AttrCall attribute ||
            Tok(attribute.Arg0).Trim('_') != "vector_size")
            throw new IrUnsupportedException($"unsupported GNU typedef attribute for '{Tok(nameItem)}'");
        var element = ResolveType(typeItem);
        if (element.Unqualified is not CType.Prim { Bytes: > 0 })
            throw new IrUnsupportedException("GNU vector_size requires a primitive arithmetic element type");
        if (ConstEval(BuildExpr(attribute.Arg2)) is not { } bytes || bytes <= 0 || bytes > int.MaxValue ||
            bytes % element.SizeOf != 0 || (bytes & (bytes - 1)) != 0)
            throw new IrUnsupportedException("GNU vector_size requires a positive power-of-two byte size divisible by its element size");
        // Use the ordinary per-unit typedef registry. A block-local typedef of
        // the same name shadows this through the existing symbol lookup order.
        _typedefs[UserTypedefName(Tok(nameItem))] = new CType.UnsupportedVector(element, (int)bytes);
    }

    private static CType RequireSupportedTypedef(CType type, string name)
    {
        if (type.Unqualified is CType.UnsupportedVector vector)
            throw new IrUnsupportedException("GNU vector_size(" + vector.Bytes + ") typedef '" + name +
                "' is used; vector type lowering is not implemented");
        return type;
    }
}
