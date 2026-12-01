using System;
using System.Collections.Generic;
using LALR.CC.LexicalGrammar;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private void BuildAggregateTypeDeclaration(Item type, Item declaration)
    {
        // Do not resolve the inner type first: that would register an unpacked
        // definition before its postfix layout attributes have been collected.
        var attributes = new List<Item>();
        while (type.Content is C.TypeGnuAttributes attributed)
        {
            attributes.Add(attributed.Arg1);
            type = attributed.Arg0;
        }
        // A bare tag can share this reduced Type path with the older explicit
        // forward-declaration productions. Preserve its normal tag binding.
        if (attributes.Count == 0 && type.Content is C.TypeStruct structure)
        { ReferenceAggregate(structure.Arg1, isUnion: false, declaresTag: true); return; }
        if (attributes.Count == 0 && type.Content is C.TypeUnion unionReference)
        { ReferenceAggregate(unionReference.Arg1, isUnion: true, declaresTag: true); return; }
        // An incomplete enum tag is legal in GNU C. Its later definition
        // registers the enumerators and underlying type as usual.
        if (attributes.Count == 0 && type.Content is C.TypeEnum enumReference)
        { ResolveEnumTag(Tok(enumReference.Arg1), declaresTag: true); return; }
        if (attributes.Count == 0 && type.Content is C.TypeTaggedEnum or C.TypeAnonymousEnum)
        { ResolveType(type); return; }
        if (attributes.Count == 1 && (IsGnuPackedOnly(attributes[0]) || GnuEnumModeBytes(attributes[0]) != 0)
            && type.Content is C.TypeTaggedEnum or C.TypeAnonymousEnum)
        { ResolveGnuAttributedType(type, attributes[0]); return; }
        var (tag, members, union) = type.Content switch
        {
            C.TypeTaggedStruct aggregate => (Tok(aggregate.Arg1), aggregate.Arg4, false),
            C.TypeTaggedUnion aggregate => (Tok(aggregate.Arg1), aggregate.Arg4, true),
            _ => throw new IrUnsupportedException($"standalone type declaration ({TypeName(type.Content)}) requires an "
                + $"aggregate definition at {SourceFileOrigin.Of(type)?.Name ?? "<source>"}:{type.Position.Line}:{type.Position.Column}"),
        };
        int alignment = 0, pack = SourcePacking.Of(declaration);
        foreach (var attribute in attributes)
        {
            alignment = Math.Max(alignment, GnuAggregateAlignment(attribute));
            if (GnuAggregatePack(attribute, declaration) == 1) pack = 1;
        }
        BuildStructDef(tag, members, null, union, alignment, pack, pragmaPack: SourcePacking.Of(declaration));
    }

    private static bool IsGnuPackedOnly(Item attribute) =>
        attribute.Content is C.GnuFunctionAttrs { Arg3.Content: C.AttrIdent name } &&
        Tok(name.Arg0).Trim('_') == "packed";

    private static bool HasGnuAggregateLayout(Item attribute)
    {
        bool Check(Item item) => item.Content switch
        {
            C.AttrListCons list => Check(list.Arg0) && Check(list.Arg2),
            C.AttrCall call => Tok(call.Arg0).Trim('_') == "aligned",
            C.AttrIdent name => Tok(name.Arg0).Trim('_') is "packed" or "aligned",
            _ => false,
        };
        return attribute.Content is C.GnuFunctionAttrs attrs && Check(attrs.Arg3);
    }

    private static int GnuEnumModeBytes(Item attribute)
    {
        if (attribute.Content is not C.GnuFunctionAttrs { Arg3.Content: C.AttrCall call } ||
            Tok(call.Arg0).Trim('_') != "mode" || call.Arg2.Content is not C.Var mode)
            return 0;
        return Tok(mode.Arg0).Trim('_') switch
        {
            "byte" or "QI" => 1,
            "HI" => 2,
            "SI" => 4,
            "DI" => 8,
            _ => 0,
        };
    }
}
