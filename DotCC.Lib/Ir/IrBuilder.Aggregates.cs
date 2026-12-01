#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>
/// Aggregate-initializer lowering for the typed IR: brace initializers, C99
/// designated initializers (<c>.field =</c> / <c>[i] =</c>), nested-brace and
/// multi-dimensional arrays, struct-element arrays, compound literals, and the
/// C23 empty initializer. Everything resolves against the TARGET <see cref="CType"/>
/// (the binder knows the field/element types), so a value's lowering — including
/// a bare function name decaying to <c>&amp;fn</c> — falls out of the typed nodes
/// rather than any text rewriting.
/// </summary>
internal sealed partial class IrBuilder
{
    // A typedef can supply the entire array declarator. Keep its shape for
    // indexing/sizeof, and use the same flattened storage as explicit arrays.
    private ArrayDecl BuildFixedLocalArray(string name, CType type, int alignment, Item? initializer, bool zero = false)
    {
        var total = 1;
        var dimensions = new List<int>();
        var element = type.Unqualified;
        while (element.Unqualified is CType.Array array)
        {
            var count = array.Count ?? throw new IrUnsupportedException("unsized local array typedef");
            dimensions.Add(count);
            total = checked(total * count);
            element = array.Element;
        }
        var symbol = _symbols.Declare(new Symbol { Name = name, Alignment = alignment,
            Kind = SymKind.Var, Type = type, Storage = Storage.Auto });
        return new ArrayDecl(symbol, element,
            new LitInt(total.ToString(System.Globalization.CultureInfo.InvariantCulture), total) { Type = CType.Int },
            initializer is { } init ? BuildArrayElems(element, dimensions, ParseInitList(init))
                : zero ? BuildArrayElems(element, dimensions, []) : null);
    }

    // ---- structured brace-initializer tree -------------------------------
    // A brace initializer parses into a small structured tree so designators and
    // nesting survive into the type-directed interpretation below. Leaf values are
    // built to CExpr eagerly (BuildExpr needs no target type); the target type is
    // applied when the tree is interpreted against a struct/array.

    private abstract record Init;
    private sealed record InitVal(CExpr Value) : Init;
    private sealed record InitGroup(IReadOnlyList<Init> Items) : Init;
    // Member expressions need the selected aggregate field types, so retain
    // the designators until their containing array/field supplies that type.
    private sealed record InitMembers(Item Members) : Init;
    private sealed record InitPatchMembers(Item Members) : Init;
    private sealed record InitMember(string Path, Item Value) : Init;
    private sealed record InitAt(int Index, Init Value) : Init;
    private sealed record InitRange(int First, int Last, Init Value) : Init;
    private sealed record InitRepeated(Init Value) : Init;

    /// <summary>Parse an <c>InitList</c> (its element list, with the optional
    /// trailing comma) into the structured init tree.</summary>
    private List<Init> ParseInitList(Item initList)
    {
        if (initList.Content is C.DeclItemListEmptyHead or C.DeclItemTailEmptyInit or C.DeclItemGnuAttributesEmpty)
        {
            if (_gate?.GnuExtensions != true) Gate(2023, "empty initializer", initList);
            return [];
        }
        if (initList.Content is C.StrSeqOne or C.StrSeqCons or C.StrArrayInitParens)
        {
            var segments = CollectStrSegments(initList);
            return new List<Init> { new InitVal(new LitStr(segments)
                { Type = new CType.Array(CType.Char, DotCC.EmitHelpers.StringByteLength(segments)) }) };
        }
        var items = new List<Init>();
        // A C23 #embed element expands IN PLACE to its file bytes as integer
        // constants — so `{ #embed "f" }` fills a char array, `{ 1, #embed "f", 2 }`
        // splices into a mixed list, and a non-char element type takes one int per
        // byte. This serves every initializer-list shape; string and embed
        // initializers converge on the same array node.
        void AddElem(Init e)
        {
            if (e is InitRange range)
            {
                for (int index = range.First; index <= range.Last; index++)
                    items.Add(new InitAt(index, range.Value));
            }
            else if (e is InitVal { Value: EmbedData ed })
            {
                GuardEmbedSize(ed.Bytes.Count);
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                foreach (var b in ed.Bytes)
                {
                    items.Add(new InitVal(new LitInt(b.ToString(inv), b) { Type = CType.Int, IsEmbeddedByte = true }));
                }
            }
            else { items.Add(e); }
        }
        // The grammar is left-recursive: a flat initializer can contain many
        // thousands of elements without any nesting in the C source. Keep that
        // spine on the heap, pushing the right side first for source order.
        var pending = new Stack<(Item Node, bool Members)>();
        pending.Push((initList, false));
        while (pending.TryPop(out var next))
        {
            var n = next.Node;
            if (next.Members)
            {
                foreach (var (path, value) in ParseMemberInits(n)) items.Add(new InitMember(path, value));
                continue;
            }
            switch (n.Content)
            {
                case C.InitListCons c:
                    pending.Push((c.Arg2, false));
                    pending.Push((c.Arg0, false));
                    break;
                case C.InitListMember c:
                    pending.Push((c.Arg2, true));
                    pending.Push((c.Arg0, false));
                    break;
                case C.InitListAfterMembers c:
                    pending.Push((c.Arg2, false));
                    pending.Push((c.Arg0, true));
                    break;
                case C.InitListTrail t: pending.Push((t.Arg0, false)); break; // trailing comma — no element
                case C.InitListOne o: AddElem(ParseInitElem(o.Arg0)); break;
                default: AddElem(ParseInitElem(n)); break;
            }
        }
        return items;
    }

    /// <summary>Upper bound on a single <c>#embed</c>'s byte count. The bytes
    /// ultimately materialise as a <c>new byte[]{…}</c> source-text literal, so
    /// the ceiling limits source size and any startup copy. Exceeding it
    /// is a loud error, never a silent truncation.</summary>
    private const int MaxEmbedBytes = 4 * 1024 * 1024;

    private static void GuardEmbedSize(int count)
    {
        if (count > MaxEmbedBytes)
        {
            throw new IrUnsupportedException(
                $"#embed payload is {count} bytes, exceeding dotcc's {MaxEmbedBytes}-byte source-emit limit");
        }
    }

    private Init ParseInitElem(Item it) => it.Content switch
    {
        C.InitElemExpr e => new InitVal(BuildExpr(e.Arg0)),
        C.InitElemNest nest => new InitGroup(ParseInitList(nest.Arg1)),
        C.InitElemEmpty => Gated(_gate?.GnuExtensions == true ? 1990 : 2023, "empty initializer",
            it, new InitGroup([])),
        C.InitElemMembers members => Gated(1999, "designated aggregate initializers", it, new InitMembers(members.Arg1)),
        C.InitElemDesignated d => Gated(1999, "array designators", it,
            ParseArrayDesignation(d.Arg0, ParseInitElem(d.Arg2))),
        C.InitElemRange d => BuildRangeInitializer(d.Arg1, d.Arg3, d.Arg6),
        C.InitElemArrayMembers d => Gated(1999, "array member designators", it,
            ParseArrayDesignation(d.Arg0, new InitPatchMembers(d.Arg1))),
        _ => new InitVal(BuildExpr(it)),
    };

    private InitRange BuildRangeInitializer(Item first, Item last, Item initializer)
    {
        var lower = ConstEval(BuildExpr(first));
        var upper = ConstEval(BuildExpr(last));
        if (lower is null || upper is null || lower < 0 || upper < lower || upper >= int.MaxValue)
            throw new IrUnsupportedException("GNU array designator range needs ordered constant bounds");
        return new InitRange((int)lower.Value, (int)upper.Value, new InitRepeated(ParseInitElem(initializer)));
    }

    private Init ParseArrayDesignation(Item item, Init value)
    {
        // The left-recursive path is consumed from its last dimension back to
        // the first, retaining each bound check until the target array is known.
        while (true)
        {
            Item index;
            Item? prefix;
            switch (item.Content)
            {
                case C.ArrayDesignatorOne one: index = one.Arg1; prefix = null; break;
                case C.ArrayDesignatorCons cons: index = cons.Arg2; prefix = cons.Arg0; break;
                default: throw new IrUnsupportedException("invalid array designation");
            }
            int position = ConstEval(BuildExpr(index)) is { } ix && ix >= 0 && ix <= int.MaxValue ? (int)ix
                : throw new IrUnsupportedException("array designator index must be a constant non-negative integer");
            value = new InitAt(position, value);
            if (prefix is not { } previous) return value;
            item = previous;
        }
    }

    // ---- struct / union aggregates ---------------------------------------

    /// <summary>Build a positional struct/union aggregate initializer — zips the
    /// brace elements onto the fields in declaration order, recursing into a nested
    /// brace over a struct/union-typed field. Trailing fields the list doesn't
    /// reach are omitted (C# zero-fills them — C's partial-init rule). This is the
    /// one place the legacy emitter's positional <c>BuildAggregateInit</c> and the
    /// struct-array element builder converge.</summary>
    private StructInit BuildStructPositional(CType type, IReadOnlyList<Init> items)
    {
        if (items.Any(item => item is InitMember)) return BuildStructMixed(type, items);
        // C's universal {0} initializer zeroes the complete aggregate, including
        // nested arrays. Avoid interpreting its one scalar as an array pointer.
        if (items is [InitVal { Value: LitInt { Value: 0 } }])
            return new StructInit(System.Array.Empty<FieldInit>()) { Type = type };
        // Anonymous bit-fields (padding) take no initializer in C — drop them so the
        // positional values land on the accessible members in declaration order.
        var fields = StructFieldsOf(type).Where(f => !f.IsAnonBitField).ToList();
        var members = new List<FieldInit>(Math.Min(items.Count, fields.Count));
        for (var i = 0; i < items.Count && i < fields.Count; i++)
        {
            var field = fields[i];
            var value = TryBuildStaticFlexibleMember(type, field, items[i], out var flexible)
                ? flexible : BuildFieldInitializer(field.Type, items[i]);
            members.Add(new FieldInit(field.Name, field.Type, value));
        }
        return new StructInit(members) { Type = type };
    }

    private CExpr BuildFieldInitializer(CType type, Init initializer)
    {
        if (initializer is InitRepeated repeated)
            return CheckRepeatedInitializer(BuildFieldInitializer(type, repeated.Value));
        // stdarg's cursor has a managed ref-like representation rather than
        // native struct fields. C's braced zero initialization still means its
        // empty state, before va_start/va_copy establishes a borrowed cursor.
        if (type.Unqualified is CType.Named { Name: "VaList" }
            && initializer is InitGroup { Items: [InitVal { Value: LitInt { Value: 0 } }] })
            return new DefaultLit { Type = type };
        if (type.Unqualified is CType.Array array)
        {
            var dimensions = new List<int>();
            for (CType current = array; current.Unqualified is CType.Array dimension; current = dimension.Element)
                dimensions.Add(dimension.Count ?? throw new IrUnsupportedException("inline array initializer requires a constant extent"));
            if (dimensions.Any(count => count <= 0))
                throw new IrUnsupportedException("initializer for flexible or zero-length array member");
            if (TryInlineStringInitializer(array, initializer, out var stringValues))
                return new InlineArrayInit(array.FlatElement, stringValues) { Type = type };
            var items = initializer is InitGroup group ? group.Items
                : throw new IrUnsupportedException("inline array member initializer requires braces: "
                    + type.Describe() + " from " + (initializer is InitVal leaf ? leaf.Value.GetType().Name : initializer.GetType().Name));
            var values = BuildArrayElems(array.FlatElement, dimensions, items);
            if (values.Count > dimensions.Aggregate(1, (left, right) => checked(left * right)))
                throw new IrUnsupportedException("too many initializers for inline array member");
            return new InlineArrayInit(array.FlatElement, values) { Type = type };
        }
        return initializer switch
        {
            InitMembers members => BuildStructDesignated(type, members.Members),
            InitVal value => value.Value,
            InitGroup group when type.Unqualified is CType.Named named && _structFields.ContainsKey(named.Name)
                => BuildStructPositional(type, group.Items),
            InitGroup { Items.Count: 0 } => new DefaultLit { Type = type },
            InitGroup { Items.Count: 1 } group => BuildFieldInitializer(type, group.Items[0]),
            _ => throw new IrUnsupportedException("invalid initializer for aggregate member"),
        };
    }

    private CExpr CheckRepeatedInitializer(CExpr expression)
    {
        // GNU evaluates a range's initializer once. Constants and relocations
        // can be emitted at every destination without observable evaluation.
        bool IsConstant(CExpr value) => value switch
        {
            StructInit aggregate => aggregate.Members.All(field => IsConstant(field.Value)),
            InlineArrayInit array => array.Elems.All(IsConstant),
            DefaultLit or LitStr or LitU16Str or LitU32Str => true,
            _ => TryEvalTop(value, allowCalls: false) is not null,
        };
        if (!IsConstant(expression))
            throw new IrUnsupportedException("GNU array designator range requires a constant initializer");
        return expression;
    }

    private bool TryInlineStringInitializer(CType.Array array, Init initializer, out List<CExpr> values)
    {
        values = new List<CExpr>();
        var literal = initializer switch
        {
            InitVal value => value.Value,
            InitGroup { Items: [InitVal value] } => value.Value,
            _ => null,
        };
        while (literal is Paren parenthesized) literal = parenthesized.Inner;
        if (literal is LitStr or LitU16Str or LitU32Str && array.Element.Unqualified is not CType.Array)
        {
            var name = (array.Element.Unqualified as CType.Prim)?.Name;
            var characters = literal switch
            {
                LitStr text when name is "char" or "signed char" or "unsigned char" or "char8_t"
                    => DotCC.EmitHelpers.StringByteValues(text.Segments),
                LitU16Str text when name is "char16_t" or "wchar_t"
                    => DotCC.EmitHelpers.StringU16Values(text.Segments),
                LitU32Str text when name is "char32_t"
                    => DotCC.EmitHelpers.StringU32Values(text.Segments),
                _ => throw new IrUnsupportedException("string literal is incompatible with inline array element type"),
            };
            var count = array.Count ?? checked(characters.Count + 1);
            // C allows an exact-size character array without the terminator;
            // every actual character must still fit. Shorter literals include
            // their terminator and zero-fill the remaining inline storage.
            if (characters.Count > count)
                throw new IrUnsupportedException($"string literal is too long for inline array member [{count}]");
            for (var index = 0; index < count; ++index)
            {
                var value = index < characters.Count ? characters[index] : 0;
                values.Add(new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int });
            }
            return true;
        }
        if (array.Element.Unqualified is CType.Array inner && initializer is InitGroup group && ContainsString(group))
        {
            if (group.Items.Count > array.Count)
                throw new IrUnsupportedException("too many string initializers for inline array member");
            foreach (var item in group.Items)
            {
                var row = (InlineArrayInit)BuildFieldInitializer(inner, item);
                values.AddRange(row.Elems);
            }
            var total = 1;
            for (CType current = array; current.Unqualified is CType.Array dimension; current = dimension.Element)
                total = checked(total * dimension.Count!.Value);
            while (values.Count < total) values.Add(Zero);
            return true;
        }
        return false;
    }

    private static bool ContainsString(Init initializer) => initializer switch
    {
        InitVal { Value: LitStr or LitU16Str or LitU32Str } => true,
        InitGroup group => group.Items.Any(ContainsString),
        _ => false,
    };

    /// <summary>Build a C99 designated struct/union initializer
    /// (<c>{ .x = 1, .y = 2 }</c>). The user named the fields, so each member's
    /// field type comes from the struct table (driving the store coercion) and the
    /// order may differ from declaration — C# object initializers allow both, and
    /// omitted fields take their zero default.</summary>
    private StructInit BuildStructDesignated(CType type, Item memberList)
    {
        StructFieldsOf(type); // Validate the target before interpreting designators.
        var members = new List<FieldInit>();
        foreach (var (field, valueItem) in ParseMemberInits(memberList))
            SetDesignatedMember(type, members, field, valueItem);
        return new StructInit(members) { Type = type };
    }

    /// <summary>Resolve promoted names through actual anonymous storage. Several
    /// designators into the same anonymous struct share its initializer; choosing
    /// another union member discards the previous active member's initializer.
    /// A repeated designator replaces its earlier value, as in C.</summary>
    private void SetDesignatedMember(CType type, List<FieldInit> members, string field, Item valueItem)
    {
        var canonical = ((CType.Named)type.Unqualified).Name;
        var separator = field.IndexOf('.');
        var outer = separator >= 0 ? field[..separator] : field;
        if (_promoted.TryGetValue(canonical, out var promoted) && promoted.TryGetValue(outer, out var path))
        {
            SelectUnionMember(path.Hidden);
            var index = members.FindIndex(member => member.Name == path.Hidden);
            var nestedType = new CType.Named(path.Nested);
            var nestedMembers = index >= 0 && members[index].Value is StructInit previous
                ? previous.Members.ToList() : new List<FieldInit>();
            SetDesignatedMember(nestedType, nestedMembers, field, valueItem);
            Store(index, new FieldInit(path.Hidden, nestedType, new StructInit(nestedMembers) { Type = nestedType }));
            return;
        }
        if (separator >= 0)
        {
            var outerFields = StructFieldsOf(type);
            int selectedIndex = outerFields.FindIndex(member => member.Name == outer);
            if (selectedIndex < 0)
                throw new IrUnsupportedException($"unknown initializer member '{outer}' in struct/union '{canonical}'");
            var selectedField = outerFields[selectedIndex];
            SelectUnionMember(outer);
            var index = members.FindIndex(member => member.Name == outer);
            var nested = index >= 0 && members[index].Value is StructInit previous
                ? previous.Members.ToList() : new List<FieldInit>();
            SetDesignatedMember(selectedField.Type, nested, field[(separator + 1)..], valueItem);
            Store(index, new FieldInit(outer, selectedField.Type, new StructInit(nested) { Type = selectedField.Type }));
            return;
        }
        var fields = StructFieldsOf(type);
        var fieldIndex = fields.FindIndex(member => member.Name == field);
        if (fieldIndex < 0)
            throw new IrUnsupportedException($"unknown initializer member '{field}' in struct/union '{canonical}'");
        var definition = fields[fieldIndex];
        SelectUnionMember(field);
        int memberIndex = members.FindIndex(member => member.Name == field);
        var previousValue = memberIndex < 0 ? null : members[memberIndex].Value;
        var value = valueItem.Content switch
        {
            C.MemberInitArraySelect array => SetDesignatedArrayMember(definition.Type, previousValue,
                ParseArrayDesignation(array.Arg2, ParseInitElem(array.Arg4))),
            C.MemberInitArrayMembers array => SetDesignatedArrayMember(definition.Type, previousValue,
                ParseArrayDesignation(array.Arg2, new InitPatchMembers(array.Arg3))),
            _ => TryBuildStaticFlexibleMember(type, definition, valueItem, out var flexible)
                ? flexible : BuildDeclaratorInitializer(definition.Type, valueItem),
        };
        Store(memberIndex, new FieldInit(field, definition.Type, value));

        void SelectUnionMember(string name)
        {
            if (_structIsUnion.GetValueOrDefault(canonical) && members.Count != 0 && members[0].Name != name)
                members.Clear();
        }
        void Store(int index, FieldInit member)
        {
            if (index < 0) members.Add(member);
            else members[index] = member;
        }
    }

    private InlineArrayInit SetDesignatedArrayMember(CType field, CExpr? previous, Init initializer)
    {
        if (field.Unqualified is not CType.Array array)
            throw new IrUnsupportedException("array designator applied to a non-array member");
        var dimensions = new List<int>();
        for (CType current = array; current.Unqualified is CType.Array dimension; current = dimension.Element)
            dimensions.Add(dimension.Count is > 0 ? dimension.Count.Value
                : throw new IrUnsupportedException("array designator on a flexible or zero-length member"));
        var previousValues = (previous as InlineArrayInit)?.Elems;
        var values = dimensions.Count == 1
            ? DesignatedArrayValues(array.FlatElement, [initializer], dimensions[0], previousValues)
            : MultidimensionalDesignatedArrayValues(array.FlatElement, [initializer], dimensions, previousValues);
        return new InlineArrayInit(array.FlatElement, values) { Type = field };
    }

    /// <summary>The struct/union fields named by <paramref name="type"/>, or throw
    /// if it isn't a known aggregate.</summary>
    private List<StructField> StructFieldsOf(CType type)
    {
        var canonical = (type.Unqualified as CType.Named)?.Name
            ?? throw new IrUnsupportedException("aggregate initializer for a non-struct type");
        if (_externalTypes.ContainsKey(canonical))
            throw new IrUnsupportedException("aggregate initializer requires member definitions; externalTypes supplies no members: " + canonical);
        return _structFields.TryGetValue(canonical, out var fields) ? fields
            : throw new IrUnsupportedException($"aggregate initializer for unknown struct/union '{canonical}'");
    }

    /// <summary>Collect a <c>MemberInitList</c>'s <c>.field = value</c> items, in
    /// source order.</summary>
    private List<(string field, Item value)> ParseMemberInits(Item memberList)
    {
        var outp = new List<(string, Item)>();
        void Add(Item mi, string prefix = "")
        {
            while (mi.Content is C.MemberInitNested nested)
            {
                prefix += Tok(nested.Arg1) + ".";
                mi = nested.Arg2;
            }
            switch (mi.Content)
            {
                case C.MemberInit m: outp.Add((prefix + Tok(m.Arg1), m.Arg3)); break;
                case C.MemberInitBrace m: outp.Add((prefix + Tok(m.Arg1), m.Arg4)); break;
                case C.MemberInitDesignated m: outp.Add((prefix + Tok(m.Arg1), m.Arg4)); break;
                case C.MemberInitEmpty m: outp.Add((prefix + Tok(m.Arg1), mi)); break;
                case C.MemberInitArraySelect m: outp.Add((prefix + Tok(m.Arg1), mi)); break;
                case C.MemberInitArrayMembers m: outp.Add((prefix + Tok(m.Arg1), mi)); break;
                default: throw new IrUnsupportedException(TypeName(mi.Content));
            }
        }
        var pending = new Stack<Item>();
        pending.Push(memberList);
        while (pending.TryPop(out var n))
        {
            switch (n.Content)
            {
                case C.MemberInitListCons c: pending.Push(c.Arg2); pending.Push(c.Arg0); break;
                case C.MemberInitListTrail t: pending.Push(t.Arg0); break;
                case C.MemberInitListOne o: Add(o.Arg0); break;
                default: Add(n); break;
            }
        }
        return outp;
    }

    // ---- array aggregates ------------------------------------------------

    /// <summary>Interpret a brace initializer against an array TARGET, returning the
    /// dense element list codegen lays into a <c>stackalloc</c>. Dispatches on the
    /// element type and shape: a struct element type maps each top-level group to a
    /// <see cref="StructInit"/>; C99 array designators (<c>[i] =</c>) fill a sparse
    /// 1-D array; constant dimensions flatten a nested/flat scalar initializer with
    /// C's per-dimension zero-fill; an implicit <c>[]</c> takes the values as-is.</summary>
    /// <param name="dims">The constant dimension sizes, or null when implicit
    /// (<c>[]</c>) or non-constant.</param>
    private List<CExpr> BuildArrayElems(CType elem, IReadOnlyList<int>? dims, IReadOnlyList<Init> items)
    {
        // Braces do not turn a string initializer into one scalar element.
        // Complete an omitted character-array bound from its encoded code
        // units plus the terminator, before declaring the array's symbol.
        // Pointer arrays keep the ordinary scalar initializer path.
        if (dims is null
            && elem.Unqualified is CType.Prim { Name: "char" or "signed char" or "unsigned char" or "char8_t" or "char16_t" or "wchar_t" or "char32_t" }
            && TryInlineStringInitializer(new CType.Array(elem, null), new InitGroup(items), out var inferredString))
            return inferredString;
        if (items.Any(i => i is InitAt))
        {
            if (dims is { Count: > 1 }) return MultidimensionalDesignatedArrayValues(elem, items, dims);
            return DesignatedArrayValues(elem, items, dims is { Count: 1 } ? dims[0] : -1);
        }
        var elemName = (elem.Unqualified as CType.Named)?.Name;
        if (elemName is not null && _structFields.ContainsKey(elemName))
        {
            if (items is [InitVal { Value: LitInt { Value: 0 } }])
            {
                int count = dims is { Count: > 0 } ? dims.Aggregate(1, (left, right) => checked(left * right)) : 1;
                return Enumerable.Range(0, count).Select(_ => (CExpr)new DefaultLit { Type = elem }).ToList();
            }
            if (dims is { Count: > 1 } && items.Any(item => item is InitGroup))
            {
                // These braces initialize array rows, not the fields of one
                // struct. Compatible aggregate expressions without braces
                // retain the flat element-copy path below (brace elision).
                // Retain each row's extent while descending so a short
                // row is zero-filled before the following row starts.
                if (items.Count > dims[0])
                    throw new IrUnsupportedException("too many initializers for aggregate array dimension");
                var inner = dims.Skip(1).ToList();
                var values = new List<CExpr>();
                foreach (var item in items)
                {
                    if (item is not InitGroup row)
                        throw new IrUnsupportedException("multidimensional aggregate array rows require braces");
                    values.AddRange(BuildArrayElems(elem, inner, row.Items));
                }
                var total = dims.Aggregate(1, (left, right) => checked(left * right));
                while (values.Count < total) values.Add(new DefaultLit { Type = elem });
                return values;
            }
            // A struct/union element can initialize its members with braces or
            // copy an already-typed aggregate value (a variable/call/literal).
            var outp = new List<CExpr>(items.Count);
            foreach (var it in items)
            {
                switch (it)
                {
                    case InitMembers members:
                        outp.Add(BuildStructDesignated(elem, members.Members));
                        break;
                    case InitGroup group:
                        outp.Add(BuildStructPositional(elem, group.Items));
                        break;
                    case InitVal value when value.Value.Type.Unqualified.Equals(elem.Unqualified):
                        outp.Add(value.Value);
                        break;
                    default:
                        throw new IrUnsupportedException($"each element of a '{elemName}' array initializer must be a brace group or a compatible aggregate expression");
                }
            }
            if (dims is { Count: > 0 })
            {
                var count = dims.Aggregate(1, (left, right) => checked(left * right));
                if (outp.Count > count)
                    throw new IrUnsupportedException("too many initializers for aggregate array");
                while (outp.Count < count) outp.Add(new DefaultLit { Type = elem });
            }
            return outp;
        }
        if (dims is { Count: > 0 })
        {
            // A string initializes one character-array subobject, not a scalar
            // pointer in the flattened backing store. Reuse the same target-
            // directed rule as inline array fields, including row zero-fill.
            // Arrays of character pointers still contain ordinary pointer values.
            if (elem.Unqualified is CType.Prim { Name: "char" or "signed char" or "unsigned char" or "char8_t" or "char16_t" or "wchar_t" or "char32_t" }
                && TryInlineStringInitializer((CType.Array)MakeArrayType(elem, dims), new InitGroup(items), out var strings))
                return strings;
            return FlattenScalarArray(elem, items, dims);
        }
        // implicit `[]` scalar array — the values as written.
        return items.Select(it => it is InitVal v ? v.Value
            : throw new IrUnsupportedException("nested brace in an implicitly-sized scalar array")).ToList();
    }

    private List<CExpr> MultidimensionalDesignatedArrayValues(CType elem, IReadOnlyList<Init> items, IReadOnlyList<int> dims,
        IReadOnlyList<CExpr>? previous = null)
    {
        var strides = new int[dims.Count];
        int total = 1;
        for (int dimension = dims.Count - 1; dimension >= 0; --dimension)
        {
            strides[dimension] = total;
            total = checked(total * dims[dimension]);
        }
        CExpr zero = elem.Unqualified is CType.Named named && _structFields.ContainsKey(named.Name)
            ? new DefaultLit { Type = elem } : Zero;
        var values = Enumerable.Range(0, total).Select(index => index < previous?.Count ? previous[index] : zero).ToList();
        int cursor = 0;
        foreach (var item in items)
        {
            int offset = cursor, depth = dims.Count;
            Init value = item;
            if (item is InitAt)
            {
                offset = 0;
                depth = 0;
                while (value is InitAt at)
                {
                    if (depth >= dims.Count)
                        throw new IrUnsupportedException("too many array designators for the target dimensions");
                    if (at.Index >= dims[depth])
                        throw new IrUnsupportedException($"array designator index {at.Index} is out of bounds for [{dims[depth]}]");
                    offset = checked(offset + at.Index * strides[depth++]);
                    value = at.Value;
                }
            }
            else if (item is InitGroup)
            {
                // An undesignated brace group selects the next complete row.
                // Reject irregular partial-row bracing rather than relocating it.
                if (cursor % strides[0] != 0)
                    throw new IrUnsupportedException("array initializer brace group is not at a row boundary");
                depth = 1;
            }
            if (offset >= total)
                throw new IrUnsupportedException("too many initializers for array");
            if (depth < dims.Count)
            {
                var rowType = MakeArrayType(elem, dims.Skip(depth).ToArray());
                var row = (InlineArrayInit)BuildFieldInitializer(rowType, value);
                for (int index = 0; index < row.Elems.Count; ++index) values[offset + index] = row.Elems[index];
                cursor = offset + row.Elems.Count;
            }
            else
            {
                values[offset] = ApplyArrayInitializer(elem, values[offset], value);
                cursor = offset + 1;
            }
        }
        return values;
    }

    /// <summary>Build the dense, zero-filled value list for a 1-D array with
    /// C99 array designators: a <c>[i] =</c> moves the cursor to <c>i</c>, an
    /// undesignated value fills the cursor, both advance it (a later write to the
    /// same index wins). <paramref name="declaredSize"/> is the constant size, or
    /// -1 to derive it from the highest index touched (the implicit form).</summary>
    private List<CExpr> DesignatedArrayValues(CType elem, IReadOnlyList<Init> items, int declaredSize,
        IReadOnlyList<CExpr>? previous = null)
    {
        var slots = new Dictionary<int, CExpr>();
        int cursor = 0, maxIndex = -1;
        foreach (var it in items)
        {
            switch (it)
            {
                case InitAt d:
                    cursor = d.Index;
                    var existing = slots.GetValueOrDefault(cursor) ?? (cursor < previous?.Count ? previous[cursor] : null);
                    slots[cursor] = ApplyArrayInitializer(elem, existing, d.Value);
                    break;
                default: slots[cursor] = BuildFieldInitializer(elem, it); break;
            }
            if (cursor > maxIndex) { maxIndex = cursor; }
            cursor++;
        }
        var size = declaredSize >= 0 ? declaredSize : maxIndex + 1;
        if (maxIndex >= size) { throw new IrUnsupportedException($"array designator index {maxIndex} is out of bounds for [{size}]"); }
        var outp = new List<CExpr>(size);
        for (var i = 0; i < size; i++) { outp.Add(slots.TryGetValue(i, out var v) ? v : i < previous?.Count ? previous[i]
            : elem.Unqualified is CType.Named named && _structFields.ContainsKey(named.Name)
                ? new DefaultLit { Type = elem } : Zero); }
        return outp;
    }

    private CExpr ApplyArrayInitializer(CType type, CExpr? previous, Init initializer)
    {
        if (initializer is not InitPatchMembers patch) return BuildFieldInitializer(type, initializer);
        // [i].field selects only that member. Repeated designators must retain
        // sibling values already initialized at i, while [i] = {...} replaces
        // the complete element through the ordinary path above.
        if (previous is not (null or DefaultLit or StructInit) && previous != Zero)
            throw new IrUnsupportedException("member designation after a non-braced aggregate value");
        var members = previous is StructInit aggregate ? aggregate.Members.ToList() : new List<FieldInit>();
        foreach (var (field, value) in ParseMemberInits(patch.Members))
            SetDesignatedMember(type, members, field, value);
        return new StructInit(members) { Type = type };
    }

    /// <summary>Flatten a (possibly nested) scalar array initializer against the
    /// constant dimensions, applying C's per-dimension zero-fill, to exactly
    /// product(dims) values. Handles the fully-flat (<c>{1,2,3,4,5,6}</c>) and
    /// fully-nested (<c>{{1,2,3},{4,5,6}}</c>) shapes; an irregular mix fails
    /// loudly rather than miscompile.</summary>
    private List<CExpr> FlattenScalarArray(CType elem, IReadOnlyList<Init> items, IReadOnlyList<int> dims)
    {
        var total = 1;
        foreach (var d in dims) { total *= d; }
        var outp = new List<CExpr>(total);
        if (items.All(i => i is InitVal))
        {
            foreach (var it in items) { outp.Add(((InitVal)it).Value); }
            if (outp.Count > total) { throw new IrUnsupportedException("too many initializers for array"); }
        }
        else
        {
            FlattenNested(items, dims, 0, outp);
        }
        while (outp.Count < total) { outp.Add(Zero); }   // zero-fill the tail
        return outp;
    }

    private void FlattenNested(IReadOnlyList<Init> items, IReadOnlyList<int> dims, int dimIdx, List<CExpr> outp)
    {
        if (items.Count > dims[dimIdx]) { throw new IrUnsupportedException("too many initializers for an array dimension"); }
        if (dimIdx == dims.Count - 1)
        {
            foreach (var it in items)
            {
                if (it is InitVal v) { outp.Add(v.Value); }
                else { throw new IrUnsupportedException("irregular nested array initializer"); }
            }
            for (var k = items.Count; k < dims[dimIdx]; k++) { outp.Add(Zero); }
        }
        else
        {
            var subSize = 1;
            for (var i = dimIdx + 1; i < dims.Count; i++) { subSize *= dims[i]; }
            foreach (var it in items)
            {
                if (it is InitGroup g) { FlattenNested(g.Items, dims, dimIdx + 1, outp); }
                else { throw new IrUnsupportedException("irregular nested array initializer (mixed braces and scalars)"); }
            }
            for (var k = items.Count; k < dims[dimIdx]; k++)
            {
                for (var z = 0; z < subSize; z++) { outp.Add(Zero); }
            }
        }
    }

    /// <summary>The integer constant 0 — the zero-fill element. C# converts the
    /// int literal to any scalar element type in an array initializer.</summary>
    private static LitInt Zero => new("0", 0) { Type = CType.Int };

    /// <summary>Build the nested C array type from outer→inner dimensions
    /// (<c>[2][3]</c> → <c>Array(Array(elem, 3), 2)</c>). The nesting is what lets a
    /// partial subscript yield an inner array (and stride correctly); the storage
    /// and the backend's flat-pointer projection still collapse to one pointer.</summary>
    private static CType MakeArrayType(CType elem, IReadOnlyList<int> dims)
    {
        var t = elem;
        for (var i = dims.Count - 1; i >= 0; i--) { t = new CType.Array(t, dims[i]); }
        return t;
    }

    /// <summary>A pointer-to-array declaration <c>T (*p)[N]…</c> — a pointer whose
    /// pointee is an array (a row pointer into a 2-D array). Lowered to a flat
    /// pointer that strides by the array's extent; the type carries the nested array
    /// pointee so subscript striding and <c>sizeof</c> resolve.</summary>
    private DeclStmt BuildPtrToArr(Item typeItem, Item nameItem, Item dimsItem, Item? initItem)
    {
        var (declarator, qualifiers) = QualifiedCallbackName(nameItem);
        nameItem = declarator.Content is C.FnPtrScalarName name ? name.Arg0
            : throw new IrUnsupportedException("pointer-to-array declaration requires a scalar name");
        var elem = ResolveType(typeItem);
        var dims = TryConstDims(dimsItem) ?? throw new IrUnsupportedException("pointer-to-array needs constant dimensions");
        var type = new CType.Pointer(MakeArrayType(elem, dims)).WithQuals(qualifiers);
        var sym = _symbols.Declare(new Symbol { Name = Tok(nameItem), Kind = SymKind.Var, Type = type, Storage = Storage.Auto, Alignment = DeclarationAlignment(typeItem, type) });
        return new DeclStmt(new[] { new LocalDecl(sym, initItem is { } ii ? BuildExpr(ii) : null) });
    }

    /// <summary>The constant dimension sizes of an <c>ArrDims</c> node, or null when
    /// any dimension isn't an integer constant expression (a VLA-ish extent).</summary>
    private List<int>? TryConstDims(Item arrDims)
    {
        var outp = new List<int>();
        foreach (var d in BuildArrDims(arrDims))
        {
            if (ConstEval(d) is { } n)
            {
                if (n < 0 || n > int.MaxValue)
                    throw new CompileException("array bound is negative or exceeds the supported maximum");
                outp.Add((int)n);
            }
            else { return null; }
        }
        return outp;
    }

    // ---- compound literals (C99 / C23) -----------------------------------

    /// <summary>A struct/union (or scalar) compound literal <c>(T){ … }</c> — an
    /// unnamed object usable in any expression position. A struct lowers to a
    /// <see cref="StructInit"/> (<c>new T { … }</c>); a scalar/pointer/enum to a
    /// single-value cast (<c>(T)(v)</c>).</summary>
    private CExpr BuildCompoundLit(Item typeItem, Item initListItem)
    {
        var type = ResolveType(typeItem);
        if ((type.Unqualified as CType.Named)?.Name is { } canonical && _structFields.ContainsKey(canonical))
        {
            return BuildStructPositional(type, ParseInitList(initListItem));
        }
        var items = ParseInitList(initListItem);
        if (items is [InitVal one]) { return new Cast(type, one.Value) { Type = type }; }
        throw new IrUnsupportedException($"compound literal of non-aggregate type '{type.Describe()}' needs exactly one value");
    }

    private CExpr BuildCompoundLitDesignated(Item typeItem, Item memberList) =>
        BuildStructDesignated(ResolveType(typeItem), memberList);

    private CExpr BuildCompoundLitEmpty(Item typeItem) =>
        new DefaultLit { Type = ResolveType(typeItem) };

    /// <summary>An array compound literal <c>(T[]){…}</c> / <c>(T[N]){…}</c> — a
    /// <see cref="StackArray"/> value (codegen: a <c>stackalloc</c>, valid in
    /// initializer position).</summary>
    private CExpr BuildArrayCompoundLit(Item elemTypeItem, Item? dimsItem, Item initListItem)
    {
        var elem = ResolveType(elemTypeItem);
        var dims = dimsItem is { } di ? TryConstDims(di) : null;
        var elems = BuildArrayElems(elem, dims, ParseInitList(initListItem));
        return new StackArray(elem, elems) { Type = new CType.Array(elem, elems.Count) };
    }

    // ---- file-scope / static-local arrays --------------------------------

    /// <summary>Complete only the omitted outer bound. Explicit row groups each
    /// initialize one subarray; a flat scalar list fills consecutive rows. A
    /// string initializes a character row as a whole, including any zero fill.</summary>
    private List<int> InferOuterArrayDimensions(CType elem, IReadOnlyList<int>? inner, IReadOnlyList<Init> items)
    {
        if (inner is not { Count: > 0 } || inner.Any(count => count <= 0))
            throw new IrUnsupportedException("inferred outer array extent requires positive constant inner dimensions");
        if (items.Count == 0)
            throw new IrUnsupportedException("inferred multidimensional array requires a nonempty initializer");
        // Extents count array elements, independently of whether each element
        // is scalar or an aggregate. BuildArrayElems interprets the completed
        // target shape (including struct/union rows and their zero fill).
        var rowSize = inner.Aggregate(1, (left, right) => checked(left * right));
        if (items.Any(item => item is InitAt))
        {
            var strides = new int[inner.Count + 1];
            strides[0] = rowSize;
            for (int depth = 1; depth < strides.Length; ++depth)
                strides[depth] = strides[depth - 1] / inner[depth - 1];
            int cursor = 0, maximum = 0;
            foreach (var item in items)
            {
                int offset = cursor, depth = strides.Length;
                Init value = item;
                if (item is InitAt)
                {
                    offset = 0;
                    depth = 0;
                    while (value is InitAt at)
                    {
                        if (depth >= strides.Length)
                            throw new IrUnsupportedException("too many array designators for the target dimensions");
                        if (depth > 0 && at.Index >= inner[depth - 1])
                            throw new IrUnsupportedException("array designator exceeds an explicit inner bound");
                        offset = checked(offset + at.Index * strides[depth++]);
                        value = at.Value;
                    }
                }
                else if (item is InitGroup)
                {
                    if (cursor % rowSize != 0)
                        throw new IrUnsupportedException("array initializer brace group is not at a row boundary");
                    depth = 1;
                }
                int extent = value is InitGroup && depth < strides.Length ? strides[depth - 1] : 1;
                cursor = checked(offset + extent);
                maximum = System.Math.Max(maximum, cursor);
            }
            return new[] { checked(1 + (maximum - 1) / rowSize) }.Concat(inner).ToList();
        }
        var characterRows = inner.Count == 1
            && elem.Unqualified is CType.Prim { Name: "char" or "signed char" or "unsigned char" or "char8_t" or "char16_t" or "wchar_t" or "char32_t" }
            && ContainsString(new InitGroup(items));
        var outer = items.Any(item => item is InitGroup) || characterRows
            ? items.Count : 1 + (items.Count - 1) / rowSize;
        // Existing target-directed lowering validates row contents and bounds;
        // it also rejects irregular mixed brace/scalar shapes explicitly.
        return new[] { outer }.Concat(inner).ToList();
    }

    // A C file-scope array (and a block-scope `static` array, which shares its
    // static storage duration) persists for the program lifetime, so it can't be a
    // block `stackalloc`. Both lower to a pinned global field (a PinnedArray init);
    // a static local additionally gets a program-unique mangled name + an alias
    // symbol so the function body's references resolve to that field.

    /// <summary>Build a file-scope array <see cref="GlobalVar"/> (a pinned backing
    /// store). When <paramref name="csName"/> is non-null this is a static local —
    /// the field takes that mangled name and an alias symbol is registered so
    /// in-function uses resolve to it; otherwise it's a file-scope name.</summary>
    private void BuildAttributedGlobalArray(Item type, Item name, Item? dimensions, Item? initializer, Item attributes)
    {
        var placement = ReadGnuObjectAttributes(attributes, allowSection: true);
        _declaringInternalGlobal |= DeclarationStorage(type) == Storage.Static;
        BuildGlobalArr(type, name, dimensions, initializer, null, alignment: placement.Alignment, section: placement.Section);
    }

    private void BuildEmptyGlobalArray(Item type, Item name, Item? dimensions)
    {
        if (_gate?.GnuExtensions != true) Gate(2023, "empty initializer", name);
        BuildGlobalArr(type, name, dimensions, null, null, empty: true);
    }

    private void BuildGlobalArr(Item typeItem, Item nameItem, Item? dimsItem, Item? initItem, string? csName,
        bool inferOuter = false, int alignment = 0, string? section = null, bool empty = false)
    {
        _sawThreadLocalSpec = false;
        var element = csName is not null ? ResolveStaticLocalType(typeItem) : ResolveType(typeItem);
        var threadLocal = _sawThreadLocalSpec;
        BuildGlobalArr(element, nameItem, dimsItem, initItem, csName,
            Math.Max(alignment, DeclarationAlignment(typeItem, element)), inferOuter, threadLocal, section, empty);
    }

    private void BuildGlobalArr(CType elem, Item nameItem, Item? dimsItem, Item? initItem, string? csName,
        int alignment = 0, bool inferOuter = false, bool threadLocal = false, string? section = null, bool empty = false)
    {
        var name = Tok(nameItem);
        var placement = ReadArrayPlacement(ref dimsItem, allowSection: true);
        section = MergeSections(section, placement.Section);
        alignment = Math.Max(alignment, placement.Alignment);
        var dims = dimsItem is { } di ? TryConstDims(di) ?? throw new IrUnsupportedException("file-scope array requires a constant bound") : null;

        // An object's identifier is in scope in its own initializer. In
        // particular, intrusive static lists take addresses inside this array.
        var provisionalType = inferOuter ? new CType.Array(MakeArrayType(elem, dims is { } innerDimensions ? innerDimensions : System.Array.Empty<int>()), null)
            : dims is { Count: > 0 } ? MakeArrayType(elem, dims) : new CType.Array(elem, null);
        var declaration = csName is null ? RegisterScalarGlobal(new Symbol
        {
            Name = name, Type = provisionalType, Kind = SymKind.Var, Storage = Storage.Static,
            IsGlobal = true, IsThreadLocal = threadLocal, Alignment = alignment,
        }, SrcPos.From(nameItem), section) : null;
        if (csName is null && declaration is null) return;
        var local = csName is not null ? new Symbol
        {
            Name = name, Type = provisionalType, Kind = SymKind.Var, Storage = Storage.Static,
            IsGlobal = true, IsThreadLocal = threadLocal, Alignment = alignment, TargetName = csName,
        } : null;
        if (local is not null) _symbols.DeclareAlias(local);

        // A typedef naming a row contributes its own dimensions to the
        // allocation and initializer, just like explicit trailing brackets.
        if (elem.Unqualified is CType.Array)
        {
            inferOuter |= dims is null;
            dims = dims is null ? [] : [.. dims];
            while (elem.Unqualified is CType.Array row)
            {
                dims.Add(row.Count ?? throw new IrUnsupportedException("array element has incomplete type"));
                elem = row.Element;
            }
        }
        CType arrType;
        CExpr init;
        if (initItem is not null || empty)
        {
            var items = initItem is null ? [] : ParseInitList(initItem);
            if (inferOuter) dims = InferOuterArrayDimensions(elem, dims, items);
            var elems = BuildArrayElems(elem, dims, items);
            arrType = dims is { Count: >= 1 } ? MakeArrayType(elem, dims) : new CType.Array(elem, elems.Count);
            init = new PinnedArray(elem, elems, null) { Type = new CType.Pointer(elem) };
        }
        else if (dims is { Count: >= 1 })
        {
            var total = 1;
            foreach (var d in dims) { total *= d; }
            arrType = MakeArrayType(elem, dims);
            init = new PinnedArray(elem, null, new LitInt(total.ToString(System.Globalization.CultureInfo.InvariantCulture), total) { Type = CType.Int }) { Type = new CType.Pointer(elem) };
        }
        else
        {
            throw new IrUnsupportedException($"file-scope array '{name}' needs a constant size or an initializer");
        }

        if (local is not null)
        {
            local.Type = arrType;
            BindSection(local, section);
            RegisterStaticLocal(local, init);
        }
        else
        {
            declaration!.Symbol.Type = arrType;
            DefineRegisteredGlobal(declaration, init, initItem is not null || empty, SrcPos.From(nameItem));
        }
    }

    /// <summary>Register a global-array symbol and its <see cref="GlobalVar"/>. A
    /// non-null <paramref name="csName"/> marks a static local (mangled field name +
    /// alias symbol); otherwise it's a file-scope name.</summary>
    private void AddGlobalArray(string name, CType arrType, CExpr init, string? csName, int alignment = 0, bool threadLocal = false, bool hasInitializer = true, SrcPos position = default)
    {
        if (csName is not null)
        {
            var sym = new Symbol { Name = name, Alignment = alignment, Kind = SymKind.Var, Type = arrType, Storage = Storage.Static, IsGlobal = true, IsThreadLocal = threadLocal, TargetName = csName };
            RegisterStaticLocal(sym, init);
        }
        else
        {
            var declaration = RegisterScalarGlobal(new Symbol { Name = name, Alignment = alignment, Kind = SymKind.Var, Type = arrType, Storage = Storage.Static, IsGlobal = true, IsThreadLocal = threadLocal }, position);
            if (declaration is not null)
                DefineRegisteredGlobal(declaration, init, hasInitializer, position);
        }
    }

    /// <summary>A file-scope / static-local char array initialized from a string
    /// literal (<c>char tag[] = "…"</c>) — a pinned byte array of the decoded bytes
    /// plus the NUL, zero-padded to an explicit size (or truncated, C's rule).</summary>
    private void BuildGlobalCharArr(Item typeItem, Item nameItem, Item strSeqItem, Item? dimsItem, string? csName,
        bool wide = false, int alignment = 0, string? section = null)
    {
        _sawThreadLocalSpec = false;
        var elem = csName is not null ? ResolveStaticLocalType(typeItem) : ResolveType(typeItem);
        var threadLocal = _sawThreadLocalSpec;
        var placement = ReadArrayPlacement(ref dimsItem, allowSection: true);
        section = MergeSections(section, placement.Section);
        alignment = Math.Max(alignment, placement.Alignment);
        var bytes = WideArrValues(elem, strSeqItem, wide);
        bytes.Add(0);   // NUL
        var dims = dimsItem is { } di ? TryConstDims(di) : null;
        var total = dims is { Count: >= 1 } ? dims.Aggregate(1, (a, b) => a * b) : bytes.Count;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var elems = new List<CExpr>(total);
        for (var i = 0; i < total; i++)
        {
            var v = i < bytes.Count ? bytes[i] : 0;   // zero-pad beyond the string
            elems.Add(new LitInt(v.ToString(inv), v) { Type = CType.Int });
        }
        var previousSection = _resolvedSection;
        _resolvedSection = MergeSections(previousSection, section);
        try
        {
            AddGlobalArray(Tok(nameItem), new CType.Array(elem, total),
                new PinnedArray(elem, elems, null) { Type = new CType.Pointer(elem) }, csName,
                Math.Max(alignment, DeclarationAlignment(typeItem, elem)), threadLocal);
        }
        finally { _resolvedSection = previousSection; }
    }

    /// <summary>An <c>extern T a[N];</c> / <c>extern T a[];</c> declaration — storage
    /// lives in another TU (or a later same-TU definition), so emit no field; just
    /// register the name's type so same-TU references resolve (a sized extent keeps
    /// the array type for <c>sizeof</c>; an incomplete one decays to a pointer).</summary>
    private void BuildExternArr(Item typeItem, Item nameItem, Item? dimsItem, bool outerIncomplete = false)
    {
        _sawThreadLocalSpec = false;
        var element = ResolveType(typeItem);
        DeclarationAlignment(typeItem, element);
        BuildExternArr(element, nameItem, dimsItem, _sawThreadLocalSpec, outerIncomplete);
    }

    private void BuildExternArr(CType elem, Item nameItem, Item? dimsItem, bool threadLocal = false, bool outerIncomplete = false)
    {
        var placement = ReadArrayPlacement(ref dimsItem, allowSection: true);
        var dims = dimsItem is { } di ? TryConstDims(di) : null;
        CType type = dims is { Count: >= 1 } ? MakeArrayType(elem, dims) : new CType.Pointer(elem);
        // Only the outer dimension is unknown: preserve the complete row type
        // so decay, indexing, and sizeof(row) keep the correct byte stride.
        if (outerIncomplete) type = new CType.Array(type, 0);
        var symbol = _symbols.Declare(new Symbol { Name = Tok(nameItem), Kind = SymKind.Var, Type = type, Storage = Storage.Extern,
            IsGlobal = true, IsThreadLocal = threadLocal, Alignment = placement.Alignment });
        BindSection(symbol, placement.Section);
        _externalArrayLinkageTypes[symbol] = outerIncomplete
            ? new CType.Array(((CType.Array)type).Element, null)
            : dims is { Count: >= 1 } ? type : new CType.Array(elem, null);
        symbol.DeclaredArrayType = (CType.Array)_externalArrayLinkageTypes[symbol];
    }

    private (int Alignment, string? Section) ReadArrayPlacement(ref Item? dimensions, bool allowSection)
    {
        int alignment = 0;
        string? section = null;
        while (dimensions?.Content is C.ArrDimsGnuAttributes attributed)
        {
            var placement = ReadGnuObjectAttributes(attributed.Arg1, allowSection);
            section = MergeSections(section, placement.Section);
            alignment = Math.Max(alignment, placement.Alignment);
            dimensions = attributed.Arg0;
        }
        return (alignment, section);
    }

    /// <summary>A block-scope <c>static T a[…]</c> — a pinned global field under a
    /// program-unique mangled name, with the statement itself emitting nothing.</summary>
    private CStmt BuildStaticLocalArr(Item typeItem, Item nameItem, Item? dimsItem, Item? initItem, bool inferOuter = false)
    {
        var csName = $"{_symbols.Escape(Tok(nameItem))}__s{_staticLocalSeq++}";
        BuildGlobalArr(typeItem, nameItem, dimsItem, initItem, csName, inferOuter);
        return new DeclStmt(System.Array.Empty<LocalDecl>());
    }

    /// <summary>A block-scope <c>static char a[] = "…"</c> — a pinned global char
    /// array under a mangled name (the statement emits nothing).</summary>
    private CStmt BuildStaticLocalCharArr(Item typeItem, Item nameItem, Item strSeqItem, Item? dimsItem, bool wide = false)
    {
        var csName = $"{_symbols.Escape(Tok(nameItem))}__s{_staticLocalSeq++}";
        BuildGlobalCharArr(typeItem, nameItem, strSeqItem, dimsItem, csName, wide);
        return new DeclStmt(System.Array.Empty<LocalDecl>());
    }
}
