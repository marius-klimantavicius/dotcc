using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private readonly HashSet<string> _transparentUnions = new(StringComparer.Ordinal);

    private void BuildAttributedUnionTypedef(Item members, Item names, Item attributes, Item declaration)
    {
        if (attributes.Content is C.GnuFunctionAttrs { Arg3.Content: C.AttrIdent attribute }
            && Tok(attribute.Arg0).Trim('_') == "transparent_union")
        {
            BuildAggregateTypedef(null, members, names, union: true, pack: SourcePacking.Of(declaration), transparent: true);
            return;
        }
        BuildAggregateTypedef(null, members, names, union: true, GnuAggregateAlignment(attributes),
            pack: GnuAggregatePack(attributes, declaration), pragmaPack: SourcePacking.Of(declaration));
    }

    private void RegisterTransparentUnion(string name)
    {
        var fields = _structFields[name];
        static int Mode(CType input) => input.Unqualified switch
        {
            CType.Pointer or CType.Func => 1,
            CType.Prim { Integer: true } or CType.Enum => 2,
            CType.Prim { Integer: false } => 3,
            _ => 0,
        };
        if (fields.Count == 0 || Mode(fields[0].Type) is 0 || SizeOfConst(fields[0].Type) is not long size
            || fields.Any(f => f.BitWidth is not null || Mode(f.Type) != Mode(fields[0].Type) || SizeOfConst(f.Type) != size))
            throw new IrUnsupportedException("GNU transparent union requires members with the same machine representation");
        _transparentUnions.Add(name);
    }

    private CExpr BindTransparentUnionArgument(CExpr argument, CType parameterType)
    {
        if (parameterType.Unqualified is not CType.Named parameter || !_transparentUnions.Contains(parameter.Name)
            || CompatibleGlobalTypes(argument.Type.Unqualified, parameter))
            return argument;

        var fields = _structFields[parameter.Name];
        var type = LvalueConvert(argument.Type);
        var index = fields.FindIndex(f => CompatibleGlobalTypes(f.Type.Unqualified, type));
        if (index < 0 && IsNullPointerConstant(argument))
            index = fields.FindIndex(f => f.Type.Unqualified is CType.Pointer or CType.Func);
        if (index < 0 && type is CType.Pointer pointer)
        {
            index = fields.FindIndex(f => f.Type.Unqualified is CType.Pointer candidate
                && (candidate.Pointee.Unqualified is CType.VoidType || pointer.Pointee.Unqualified is CType.VoidType
                    || CompatibleGlobalTypes(candidate.Pointee.Unqualified, pointer.Pointee.Unqualified)));
        }
        if (index < 0)
            throw new IrUnsupportedException("argument type " + type.Describe() + " does not match a GNU transparent union member");
        var field = fields[index];
        CheckQualifierDiscard(argument, field.Type, argument.Pos, "passing argument to a GNU transparent union");
        return new StructInit([new FieldInit(field.Name, field.Type, argument)]) { Type = parameter, Pos = argument.Pos };
    }
}
