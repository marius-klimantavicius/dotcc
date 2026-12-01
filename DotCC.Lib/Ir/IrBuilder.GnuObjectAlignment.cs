#nullable enable
using System;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private const int GnuMaximumNaturalAlignment = 16;

    private int GnuObjectAlignment(Item attributes)
        => ReadGnuObjectAttributes(attributes, allowSection: false).Alignment;

    private (int Alignment, string? Section) ReadGnuObjectAttributes(Item attributes, bool allowSection,
        Action<string>? allowCleanup = null, Action? registerPacked = null, Action<string>? allowAlias = null,
        Action? allowWeak = null)
    {
        var alignment = 0;
        string? section = null;
        string? cleanup = null;
        void Walk(Item item)
        {
            switch (item.Content)
            {
                case C.GnuObjectAttrsPair pair:
                    Walk(pair.Arg0);
                    Walk(pair.Arg1);
                    break;
                case C.GnuFunctionAttrs list:
                    Walk(list.Arg3);
                    break;
                case C.AttrListCons pair:
                    Walk(pair.Arg0);
                    Walk(pair.Arg2);
                    break;
                case C.AttrCall call when Tok(call.Arg0).Trim('_') == "aligned":
                    alignment = Math.Max(alignment, CheckedAlignment(ConstEval(BuildExpr(call.Arg2))
                        ?? throw new IrUnsupportedException("GNU aligned requires a constant integer")));
                    break;
                case C.AttrCall call when allowSection && Tok(call.Arg0).Trim('_') == "section":
                    section = MergeSections(section, ReadSectionName(call.Arg2));
                    break;
                case C.AttrCall call when Tok(call.Arg0).Trim('_') == "visibility":
                    // The managed link has no native dynamic symbol table or GOT.
                    var visibility = TryStringLiteral(call.Arg2);
                    if (visibility is not ("default" or "hidden" or "internal" or "protected"))
                        throw UnsupportedAttribute(call.Arg0);
                    break;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') is "unused" or "used" or "nonstring":
                    break;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') == "aligned":
                    alignment = Math.Max(alignment, GnuMaximumNaturalAlignment);
                    break;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') == "packed" && registerPacked is not null:
                    registerPacked();
                    break;
                case C.AttrIdent name when Tok(name.Arg0).Trim('_') == "weak" && allowWeak is not null:
                    allowWeak();
                    break;
                case C.AttrCall call when Tok(call.Arg0).Trim('_') == "counted_by" && call.Arg2.Content is C.Var:
                    // The annotation feeds bounds instrumentation. It does not
                    // add storage or change the array's C layout.
                    break;
                case C.AttrCall call when allowCleanup is not null && Tok(call.Arg0).Trim('_') == "cleanup"
                    && call.Arg2.Content is C.Var function:
                    if (cleanup is not null) throw new IrUnsupportedException("duplicate GNU cleanup attribute");
                    cleanup = Tok(function.Arg0);
                    break;
                case C.AttrCall call when allowAlias is not null && Tok(call.Arg0).Trim('_') == "alias":
                    allowAlias(TryStringLiteral(call.Arg2) ?? throw UnsupportedAttribute(call.Arg0));
                    break;
                case C.AttrIdent name:
                    throw UnsupportedAttribute(name.Arg0);
                case C.AttrCall call:
                    throw UnsupportedAttribute(call.Arg0);
                default:
                    throw new IrUnsupportedException("unsupported GNU object attribute list");
            }
        }
        Walk(attributes);
        if (cleanup is not null) allowCleanup!(cleanup);
        return (alignment, section);
    }
}
