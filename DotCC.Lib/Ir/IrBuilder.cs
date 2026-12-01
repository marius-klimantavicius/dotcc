#nullable enable

using System;
using System.Collections.Generic;
using Item = global::LALR.CC.LexicalGrammar.Item;

namespace DotCC.Ir;

/// <summary>Thrown when the IR builder meets a parse-tree node it doesn't yet
/// lower. Carries the node type name so the backend fails loudly on an
/// unsupported construct rather than silently miscompiling. A subclass of
/// <see cref="DotCC.CompileException"/> so callers catch the one public
/// compile-error type regardless of whether the cause was a parse error, an
/// invalid type, or an unsupported construct.</summary>
public class IrUnsupportedException : DotCC.CompileException
{
    public IrUnsupportedException(string node) : base($"dotcc does not yet support: {node}") { }
}

/// <summary>
/// Builds the typed IR from the raw LALR parse tree (driven by the
/// LALR.CC-generated <see cref="C.IdentityVisitor"/>, which leaves each reduced
/// <c>Item.Content</c> holding its raw grammar record). A TOP-DOWN recursive walk with full
/// scope/type context — the opposite of the legacy bottom-up string emitter.
/// This is the sole backend: it covers the whole C surface dotcc supports.
/// A parse-tree node it doesn't yet lower raises
/// <see cref="IrUnsupportedException"/> (fail loudly, never silently miscompile).
/// </summary>
internal sealed partial class IrBuilder
{
    internal bool StableAnonymousNames { get; set; }
    private readonly Dictionary<object, string> _anonymousNames = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _anonymousNameOccurrences = new(StringComparer.Ordinal);

    private string AnonymousAggregateName(Item origin, bool isUnion)
    {
        if (!StableAnonymousNames) return NameAnonymousAggregate($"__Anon{_anonAggrSeq++}");
        var identity = (object?)origin.Content ?? origin;
        if (_anonymousNames.TryGetValue(identity, out var existing)) return NameAnonymousAggregate(existing);
        var source = SourceFileOrigin.Of(origin)?.Identity ?? TranslationUnitIdentity ?? _file;
        var location = source + "\n" + SourceFileOrigin.PositionKey(origin)
            + (isUnion ? "\nunion" : "\nstruct");
        var occurrence = _anonymousNameOccurrences.GetValueOrDefault(location);
        _anonymousNameOccurrences[location] = occurrence + 1;
        var key = location + "\n" + occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var name = "__Anon" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        _anonymousNames.Add(identity, name);
        return NameAnonymousAggregate(name);
    }

    private readonly SymbolTable _symbols;
    // Typedef name → its underlying type. Unlike the legacy emitter (which emits
    // `using` aliases and resolves names textually), the IR resolves a typedef
    // name straight to its CType — so `size_t x` becomes `ulong x` with the right
    // SizeOf, no alias directive needed. Populated in declaration order, so a
    // chained typedef (`typedef size_t mysize;`) resolves through the table.
    private readonly Dictionary<string, CType> _typedefs = new(StringComparer.Ordinal);
    // Struct/union name → its fields, so member access can resolve a field's
    // type. Keyed by the canonical (tag, or anonymous-typedef alias) name.
    private readonly Dictionary<string, List<StructField>> _structFields = new(StringComparer.Ordinal);
    // Whether each registered aggregate is a union — drives the compile-time layout
    // model (offsetof folding) and is set alongside every _structFields entry.
    private readonly Dictionary<string, bool> _structIsUnion = new(StringComparer.Ordinal);
    // Byte-packed structs (Zig `packed struct`): the compile-time layout model drops
    // inter-field padding + aligns to 1 for these, so `@sizeOf`/`offsetof` match the
    // emitted [StructLayout(Sequential, Pack=1)] runtime layout. (Zig front-end only.)
    private readonly HashSet<string> _packedStructs = new(StringComparer.Ordinal);
    // Enum tag → its resolved CType.Enum, so `enum Tag` as a type resolves to the
    // real enum (not plain int). Anonymous-but-typedef'd enums are reached through
    // _typedefs instead (the alias maps to the same CType.Enum).
    private readonly Dictionary<string, CType.Enum> _enumTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedTypes = new(StringComparer.Ordinal);
    private string _file = "";
    // Every `setjmp(env)` call built in the CURRENT function, by reference identity
    // (records are value-equal, so a reference comparer is required to tell two
    // textually-identical calls apart — and the tracked object is the post-clone one
    // BuildExpr actually puts in the tree), mapped to its source position. A recogniser
    // (the `if`-guard SetjmpGuardOf, the value-capture rewrite, the switch-subject
    // wrap) REMOVES the call it consumes; anything left once the body is built is a
    // setjmp in a shape dotcc can't model (a loop/ternary condition, a nested
    // sub-expression, a bare discarded call) — which would otherwise silently lower to
    // the always-0 runtime stub and turn a `longjmp` into an uncaught exception. So a
    // survivor is a loud CompileException (RejectStraySetjmp), never a silent
    // miscompile.
    private readonly Dictionary<Call, SrcPos> _setjmpCalls =
        new(ReferenceEqualityComparer.Instance);
    // Monotonic id for the goto-restart label + synthetic capture var of a
    // value-capturing setjmp (SetjmpCapture) — program-unique across all functions.
    private int _setjmpSeq;
    // The name of the function currently being built — the value of the C99
    // predefined identifier `__func__` inside its body.
    private string _currentFnName = "";
    // The declared return type of the function currently being built — lets a
    // `return <const T*>` from a `T*`-returning function trip the const-discard check.
    private CType? _currentRet;

    public List<FuncDef> Functions { get; } = new();
    internal IEnumerable<Symbol> FunctionPointerCandidates => Functions.Select(f => f.Sym)
        .Concat(_protoOnlyFuncs.Values).Distinct();
    public List<GlobalVar> Globals { get; } = new();
    public List<StructTypeDef> Types { get; } = new();
    public List<EnumTypeDef> Enums { get; } = new();
    internal List<(string Name, CType Underlying, long Value)> EnumConstants { get; } = new();
    public List<Diagnostic> Diagnostics { get; } = new();

    /// <summary>Zig test-mode manifest: each <c>test "name" {}</c> block, lowered to a runnable
    /// <c>anyerror!void</c> function that is recorded in <see cref="Functions"/> like any other,
    /// paired with its display name (in source order). Populated ONLY when the Zig front-end runs
    /// in test mode (<c>dotcc zig test</c>); empty otherwise. The backend hands it to the shell so
    /// the emitted program's entry point runs each test and reports pass/fail instead of calling
    /// <c>main</c>.</summary>
    public List<(string Name, Symbol Sym)> Tests { get; } = new();

    /// <summary>The Zig front-end's flat error set: each <c>error.Foo</c> name → its stable
    /// <c>ushort</c> code (1-based). Populated by <c>ZigFrontend.AddUnits</c> after lowering all
    /// units; consumed by the backend to emit the <c>__zigErrorName</c> code→name table that
    /// backs <c>@errorName</c> (Milestone X, part 1). Null/empty for a C-only program or a Zig
    /// program that never names an error.</summary>
    public IReadOnlyDictionary<string, int>? ZigErrorCodes { get; set; }
    internal bool ZigManagedFunctionPointers { get; set; }

    /// <summary>
    /// Functions a native import (`-l`) library must resolve: declared by prototype,
    /// defined in NO translation unit, actually called, and NOT from a synthetic
    /// system header (those are runtime-provided via <c>using static Libc</c>, flagged
    /// by the reserved line band). Variadic candidates ARE included — the emit pass
    /// (<c>Compiler.ComputeImportCandidates</c>) warns and skips them, since a varargs
    /// signature can't become a function pointer. Empty unless the program calls an
    /// undefined non-system prototype; computed on demand (cheap, post-build).
    /// </summary>
    public IReadOnlyDictionary<string, Symbol> ProtoOnlyReferenced
    {
        get
        {
            var result = new Dictionary<string, Symbol>(StringComparer.Ordinal);
            foreach (var (name, sym) in _protoOnlyFuncs)
            {
                if (!_referencedFuncs.Contains(name)) { continue; }
                if (sym.FromSystemHeader) { continue; }
                result[name] = sym;
            }
            return result;
        }
    }

    /// <summary>
    /// Extern DATA objects (<c>extern int verbosity;</c>) referenced but defined in
    /// NO translation unit — these would need a native data import, which V1 import
    /// mode does not support, so the emit pass warns and skips them. Distinct from a
    /// normal whole-program extern that another TU's definition satisfies. Sorted for
    /// deterministic diagnostics.
    /// </summary>
    public IReadOnlyList<string> ExternDataReferenced
    {
        get
        {
            var result = new List<string>();
            foreach (var name in _referencedExternData)
            {
                if (!_definedGlobalNames.Contains(name)) { result.Add(name); }
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }
    }

    // Dialect-gating sink (the emit-pass half of -pedantic). Non-null only under
    // -pedantic / -pedantic-errors; the builder calls RequireMin at each construct
    // that postdates the selected -std=, mirroring the legacy emit-pass gate. A C
    // feature is structurally accepted by the one union grammar regardless of
    // dialect, so this is the rejection layer — and a pure no-op on the default path.
    private readonly DotCC.DialectGate? _gate;

    /// <param name="names">The target's identifier policy, threaded into the
    /// symbol table so <see cref="Symbol.TargetName"/> is escaped/uniquified for the
    /// backend that will consume this IR (Compiler.BuildIr supplies the C# policy
    /// unless the wat backend injects its own, so names are target-legal and
    /// flat-local shadowing is resolved). Neutral mechanism stays in
    /// <see cref="SymbolTable"/>; only the policy varies — and which policy applies
    /// is the compiler's decision, keeping this namespace backend-free.</param>
    /// <summary>C23 <c>#embed</c> payloads, keyed by the content-hash the
    /// preprocessor's <c>OnEmbed</c> stamped onto each synthetic EMBED token.
    /// <see cref="BuildEmbed"/> resolves the carrier back to its raw file bytes
    /// here. Shared with the <see cref="CPreprocessor"/> that populated it
    /// (Compiler.BuildIr threads one dictionary through both), so identical
    /// embeds across TUs dedup by hash.</summary>
    private readonly IReadOnlyDictionary<string, byte[]> _embeds;

    // Whether to emit the const-discarding-pointer-conversion warning (gcc
    // -Wdiscarded-qualifiers). On by default; `-Wno-discarded-qualifiers` clears it.
    // Does NOT affect the write-to-const ERROR — that's a constraint violation, not
    // a suppressible warning.
    private readonly WarningFlags _warnings;

    internal IrBuilder(DotCC.DialectGate? gate, INameLegalizer names,
        IReadOnlyDictionary<string, byte[]>? embeds = null, WarningFlags warnings = WarningFlags.Default)
    {
        _gate = gate;
        _symbols = new SymbolTable(names);
        _embeds = embeds ?? new Dictionary<string, byte[]>();
        _warnings = warnings;
        // <uchar.h> char16_t is a pre-registered type name (Compiler.PredefinedTypeNames)
        // rather than a real typedef, so seed its resolution here — straight to the
        // Char16 Prim (→ C# char) instead of the verbatim CType.Named fallback the
        // other seeded library names take.
        _typedefs["char16_t"] = CType.Char16;
        // <wchar.h> wchar_t is likewise a pre-registered type name (not a real
        // typedef) — seed it to the WChar Prim (→ C# char; dotcc's MSVC-shaped
        // 16-bit wchar_t). See CType.WChar.
        _typedefs["wchar_t"] = CType.WChar;
        // <uchar.h> char32_t is likewise a pre-registered type name — seed it to the
        // Char32 Prim (→ C# uint; a 32-bit UTF-32 code unit). See CType.Char32.
        _typedefs["char32_t"] = CType.Char32;
        // <uchar.h> char8_t (C23) — seed it to the Char8 Prim (→ C# byte; an 8-bit
        // UTF-8 code unit, like dotcc's char). See CType.Char8.
        _typedefs["char8_t"] = CType.Char8;
    }

    /// <summary>Flag a feature introduced in <paramref name="era"/> (ISO year) when
    /// the active dialect predates it. No-op when the gate is off or new enough.</summary>
    private void Gate(int era, string feature, Item it) => _gate?.RequireMin(era, feature, it.Position.Line);
    private void Gate(int era, string feature, SrcPos pos) => _gate?.RequireMin(era, feature, pos.Line);
    /// <summary>Gate a feature, then return an already-built value — for gating in
    /// expression-bodied switch arms (the value is built eagerly; gating only
    /// records, so evaluation order is irrelevant).</summary>
    private T Gated<T>(int era, string feature, Item it, T value) { Gate(era, feature, it); return value; }

    /// <summary>Walk one translation unit's parse tree, appending its functions
    /// / globals to the accumulated lists (file-scope symbols persist across
    /// units so a whole-program call resolves).</summary>
    public void AddUnit(Item root, string file)
    {
        _file = file;
        _anonymousTypedefOccurrences.Clear();
        if (TranslationUnitIdentity is not null) _anonymousNameOccurrences.Clear();
        FlattenFns(root, BuildTopLevel);
        FinishWeakFunctionDefinitions();
    }

    // ---- top level -------------------------------------------------------

    private void FlattenFns(Item it, Action<Item> onFn)
    {
        // A translation unit with thousands of top-level declarations (Lua, with all
        // its #included prototypes) nests FnsCons thousands deep — recursing would
        // overflow dotcc's own stack. Flatten with an explicit stack (pushing the
        // right child first so the left is processed first), preserving source order.
        var stack = new Stack<Item>();
        stack.Push(it);
        var ordered = new List<Item>();
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            switch (n.Content)
            {
                case C.FnsCons c: stack.Push(c.Arg1); stack.Push(c.Arg0); break;
                case C.FnsOne o: stack.Push(o.Arg0); break;
                default: ordered.Add(n); break;
            }
        }
        foreach (var f in ordered) { onFn(f); }
    }

    private void ValidateGnuFormatAttribute(Item item)
    {
        if (item.Content is C.GnuFunctionAttrs attrs)
        {
            ValidateGnuFunctionAttrs(attrs.Arg3);
            return;
        }
        throw new IrUnsupportedException("unsupported GNU attribute list");
    }

    private void ValidateGnuFunctionAttrs(Item item)
    {
        switch (item.Content)
        {
            case C.AttrListCons a: ValidateGnuFunctionAttrs(a.Arg0); ValidateGnuFunctionAttrs(a.Arg2); break;
            case C.AttrNoreturn: _pendingAttrNoreturn = true; break;
            case C.AttrIdent a:
                switch (Tok(a.Arg0).Trim('_'))
                {
                    case "noreturn": _pendingAttrNoreturn = true; break;
                    case "weak": _pendingAttrWeak = true; break;
                    case "unused": break; // diagnostic-only annotation
                    case "warn_unused_result": _pendingAttrNodiscard = ""; break;
                    case "deprecated": _pendingAttrDeprecated ??= ""; break;
                    case "always_inline": break; // optimization hint; no observable C behavior
                    case "noinline": case "no_instrument_function": case "no_profile_instrument_function":
                    case "no_stack_protector": case "cold": break;
                    case "used": case "nonstring": break;
                    case "gnu_inline": _pendingAttrGnuInline = true; break;
                    // Native headers use these optimizer promises. Leaving
                    // calls effectful and potentially throwing is conservative.
                    case "nothrow": case "leaf": case "const": case "pure": break;
                    case "nonnull": break; // diagnostic/optimization promise; no runtime checks
                    case "malloc": break; // allocation/aliasing optimization hint
                    default: throw new IrUnsupportedException($"unsupported GNU attribute: {Tok(a.Arg0)} at "
                        + $"{SourceFileOrigin.Of(a.Arg0)?.Name ?? "<source>"}:{a.Arg0.Position.Line}");
                }
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "alloc_size":
                ValidateAllocationSizeIndex(a.Arg2);
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "deprecated":
                _pendingAttrDeprecated ??= TryStringLiteral(a.Arg2)
                    ?? throw new IrUnsupportedException("GNU deprecated requires a string literal");
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "no_sanitize" && TryStringLiteral(a.Arg2) is not null:
                break; // This backend does not insert native C sanitizer checks.
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "section":
                _pendingSection = MergeSections(_pendingSection, ReadSectionName(a.Arg2));
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') is "error" or "warning":
                _pendingCallDiagnostic = ReadCallDiagnostic(a.Arg2, Tok(a.Arg0).Trim('_') == "error");
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "nonnull":
                ValidateAttributeArgumentIndex(a.Arg2, "nonnull");
                break;
            case C.AttrCallTwo a when Tok(a.Arg0).Trim('_') == "nonnull":
                ValidateAttributeArgumentIndex(a.Arg2, "nonnull");
                ValidateAttributeArgumentIndex(a.Arg4, "nonnull");
                break;
            case C.AttrCallThree a when Tok(a.Arg0).Trim('_') == "nonnull":
                ValidateAttributeArgumentIndex(a.Arg2, "nonnull");
                ValidateAttributeArgumentIndex(a.Arg4, "nonnull");
                ValidateAttributeArgumentIndex(a.Arg6, "nonnull");
                break;
            case C.AttrCallFour a when Tok(a.Arg0).Trim('_') == "nonnull":
                ValidateAttributeArgumentIndex(a.Arg2, "nonnull");
                ValidateAttributeArgumentIndex(a.Arg4, "nonnull");
                ValidateAttributeArgumentIndex(a.Arg6, "nonnull");
                ValidateAttributeArgumentIndex(a.Arg8, "nonnull");
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "visibility":
                // Default visibility is already the ordinary external export
                // contract. Other visibility modes need explicit link semantics.
                if (TryStringLiteral(a.Arg2) != "default")
                    throw new IrUnsupportedException("GNU visibility requires the supported default visibility contract");
                break;
            case C.AttrCallTwo a when Tok(a.Arg0).Trim('_') == "alloc_size":
                ValidateAllocationSizeIndex(a.Arg2);
                ValidateAllocationSizeIndex(a.Arg4);
                break;
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "assume_aligned":
            case C.AttrCallTwo aligned when Tok(aligned.Arg0).Trim('_') == "assume_aligned":
                break; // The backend makes no alignment assumptions about returned pointers.
            case C.AttrCall a when Tok(a.Arg0).Trim('_') == "counted_by" && a.Arg2.Content is C.Var:
                break;
            case C.AttrCallThree a when Tok(a.Arg0).Trim('_') == "format":
                // The format archetype is a name, not a variable expression.
                // Parse it through the same argument grammar as alloc_size so
                // mixed attribute lists do not compete with a special production.
                if (a.Arg2.Content is not C.Var archetype ||
                    Tok(archetype.Arg0) is not ("printf" or "__printf__" or "scanf" or "__scanf__" or
                        "strftime" or "__strftime__" or "strfmon" or "__strfmon__" or "gnu_printf" or "gnu_scanf"))
                    throw new IrUnsupportedException("unsupported GNU format archetype");
                break;
            case C.AttrCall a: throw new IrUnsupportedException($"unsupported GNU attribute: {Tok(a.Arg0)} at "
                + $"{SourceFileOrigin.Of(a.Arg0)?.Name ?? "<source>"}:{a.Arg0.Position.Line}");
            default: throw new IrUnsupportedException("unsupported GNU attribute: " + TypeName(item.Content));
        }
    }

    private void ValidateAllocationSizeIndex(Item expression)
        => ValidateAttributeArgumentIndex(expression, "alloc_size");

    private void ValidateAttributeArgumentIndex(Item expression, string attribute)
    {
        // These indices describe diagnostic/optimization promises, not runtime
        // operations or ABI changes.
        // Accept only integer constant argument positions, never arbitrary
        // expressions whose side effects might otherwise be silently dropped.
        if (ConstEval(BuildExpr(expression)) is not { } index || index <= 0 || index > int.MaxValue)
            throw new IrUnsupportedException($"GNU {attribute} requires positive constant argument positions");
    }

    private void BuildTopLevel(Item fn)
    {
        _resolvedSection = null;
        _signatureCallDiagnostic = null;
        _globalDeclarationSyntax = fn;
        _declaringInternalGlobal = fn.Content is C.GlobalStaticDeclList or C.GlobalStaticEmptyInit or C.GlobalStaticArrIncomplete
            or C.GlobalStaticSizedArrayEmpty or C.GlobalStaticUnsizedArrayEmpty
            or C.GlobalAttributedStaticDeclList or C.GlobalAttributedStaticArr or C.GlobalAttributedStaticArrInit
            or C.GlobalPreAttributedStaticStructInit or C.GlobalPreAttributedStaticStructDesignated
            or C.GlobalStaticArr or C.GlobalStaticArrInit or C.GlobalStaticArrInitImplicit or C.GlobalStaticArrInitOuterImplicit
            or C.GlobalStaticAttributedArrInitImplicit
            or C.GlobalStaticFnPtrScalarInit or C.GlobalStaticFnPtrArray or C.GlobalStaticFnPtrArrayInit
            or C.GlobalAttributedStaticFnPtrArrayInit
            or C.GlobalStaticCharArrStr or C.GlobalStaticCharArrStrSized
            or C.GlobalStaticAttributedCharArrStr
            or C.GlobalStaticU16CharArrStr or C.GlobalStaticU16CharArrStrSized
            or C.GlobalStaticWCharArrStr or C.GlobalStaticWCharArrStrSized
            or C.GlobalStaticU32CharArrStr or C.GlobalStaticU32CharArrStrSized
            or C.GlobalStaticU8CharArrStr or C.GlobalStaticU8CharArrStrSized
            or C.GlobalStaticStructInit or C.GlobalStaticStructDesignated;
        if (TryBuildOrderedGlobalDeclaration(fn)) return;
        switch (fn.Content)
        {
            // C23 `[[attr]]` prepending a file-scope declaration — gate C23,
            // collect the attrs dotcc lowers (`noreturn` → [DoesNotReturn],
            // `deprecated` → [Obsolete]; every other attr is ACCEPTED + IGNORED),
            // then unwrap to the inner declaration, which applies them if it
            // declares a function (ApplyFnMarkers). Chained specs recurse and
            // accumulate; a non-function declaration ignores them (the clear).
            case C.AttrFn a:
                Gate(2023, "[[attributes]]", fn);
                CollectDeclAttrs(a.Arg1);
                BuildTopLevel(a.Arg4);
                _pendingAttrNoreturn = false;
                _pendingAttrDeprecated = null;
                _pendingAttrNodiscard = null;
                break;
            case C.GnuFormatFn a:
            {
                var noreturn = _pendingAttrNoreturn;
                var weak = _pendingAttrWeak;
                var gnuInline = _pendingAttrGnuInline;
                var nodiscard = _pendingAttrNodiscard;
                var deprecated = _pendingAttrDeprecated;
                var weakApplications = _weakFunctionAttributeApplications;
                var weakDataApplications = _weakDataAttributeApplications;
                var section = _pendingSection;
                var sectionApplications = _sectionApplications;
                var callDiagnostic = _pendingCallDiagnostic;
                var diagnosticApplications = _callDiagnosticApplications;
                var alignment = _pendingGlobalAlignment;
                var alignmentApplications = _globalAlignmentApplications;
                var objectAlignment = TryGnuScalarAlignment(a.Arg0, out var requested, allowSection: true);
                if (objectAlignment)
                {
                    _pendingGlobalAlignment = Math.Max(_pendingGlobalAlignment, requested);
                    _pendingSection = MergeSections(_pendingSection, _resolvedSection);
                }
                else ValidateGnuFormatAttribute(a.Arg0);
                var requiresWeakSymbol = _pendingAttrWeak;
                var requiresSection = _pendingSection is not null;
                var requiresDiagnostic = _pendingCallDiagnostic is not null;
                BuildTopLevel(a.Arg1);
                if (requiresWeakSymbol && weakApplications == _weakFunctionAttributeApplications
                    && weakDataApplications == _weakDataAttributeApplications)
                    throw new IrUnsupportedException("GNU weak attribute requires a function or file-scope data declaration");
                if (requiresSection && sectionApplications == _sectionApplications)
                    throw new IrUnsupportedException("GNU section attribute requires a function or a file-scope object");
                if (requiresDiagnostic && diagnosticApplications == _callDiagnosticApplications)
                    throw new IrUnsupportedException("GNU call diagnostic attribute requires a function");
                if (objectAlignment && requested != 0 && alignmentApplications == _globalAlignmentApplications)
                    throw new IrUnsupportedException("GNU aligned attribute requires an object declaration");
                _pendingGlobalAlignment = alignment;
                _pendingSection = section;
                _pendingCallDiagnostic = callDiagnostic;
                _pendingAttrNoreturn = noreturn;
                _pendingAttrWeak = weak;
                _pendingAttrGnuInline = gnuInline;
                _pendingAttrNodiscard = nodiscard;
                _pendingAttrDeprecated = deprecated;
                break;
            }
            case C.EmptyTranslationUnit:
            case C.EmptyDeclaration: break;
            case C.TypedefFunction t:
            {
                var sig = ExtractFnSig(t.Arg1);
                _typedefs[UserTypedefName(sig.Name)] = FunctionTypedefType(sig);
                break;
            }
            case C.FuncDef d: BuildFuncDef(d.Arg0, d.Arg1); break;
            case C.ExternFnDef d: BuildFuncDef(d.Arg1, d.Arg2, spelledExtern: true); break;
            case C.FuncProto p: RegisterProto(p.Arg0); break;
            case C.ExternFnProto p: RegisterProto(p.Arg1); break;
            case C.GlobalDeclList g: BuildGlobalDecls(g.Arg0, g.Arg1, Storage.Static); break;
            case C.GlobalStaticDeclList g: BuildGlobalDecls(g.Arg1, g.Arg2, Storage.Static, isStatic: true); break;
            case C.GlobalEmptyInit g: BuildGlobalStructInit(g.Arg0, g.Arg1, null); break;
            case C.GlobalStaticEmptyInit g: BuildGlobalStructInit(g.Arg1, g.Arg2, null); break;
            case C.GlobalUnsizedArrayEmpty g: BuildEmptyGlobalArray(g.Arg0, g.Arg1, null); break;
            case C.GlobalSizedArrayEmpty g: BuildEmptyGlobalArray(g.Arg0, g.Arg1, g.Arg2); break;
            case C.GlobalStaticUnsizedArrayEmpty g: BuildEmptyGlobalArray(g.Arg1, g.Arg2, null); break;
            case C.GlobalStaticSizedArrayEmpty g: BuildEmptyGlobalArray(g.Arg1, g.Arg2, g.Arg3); break;
            case C.GlobalArrIncomplete g: DeclareTentativeArray(g.Arg0, g.Arg1); break;
            case C.GlobalStaticArrIncomplete g: DeclareTentativeArray(g.Arg1, g.Arg2); break;
            case C.GlobalArrOuterIncomplete g:
                var arrayStorage = DeclarationStorage(g.Arg0);
                if (arrayStorage == Storage.Extern) BuildExternArr(g.Arg0, g.Arg1, g.Arg4, outerIncomplete: true);
                else
                {
                    _declaringInternalGlobal |= arrayStorage == Storage.Static;
                    DeclareTentativeArray(g.Arg0, g.Arg1, g.Arg4);
                }
                break;
            case C.GlobalAttributedStaticDeclList g:
                BuildGlobalDecls(g.Arg2, g.Arg3, Storage.Static, isStatic: true, attributes: g.Arg1);
                break;
            case C.GlobalAttributedStaticArr g: BuildAttributedGlobalArray(g.Arg2, g.Arg3, g.Arg4, null, g.Arg1); break;
            case C.GlobalAttributedStaticArrInit g: BuildAttributedGlobalArray(g.Arg2, g.Arg3, g.Arg4, g.Arg7, g.Arg1); break;
            // File-scope arrays — pinned global backing store (plain and `static`
            // lower identically; internal linkage is a no-op for a never-exported
            // variable). Sized, brace-initialized, and implicit-`[]` forms.
            case C.GlobalArr g: BuildGlobalArr(g.Arg0, g.Arg1, g.Arg2, null, null); break;
            case C.GlobalStaticArr g: BuildGlobalArr(g.Arg1, g.Arg2, g.Arg3, null, null); break;
            case C.GlobalArrInit g: BuildGlobalArr(g.Arg0, g.Arg1, g.Arg2, g.Arg5, null); break;
            case C.GlobalStaticArrInit g: BuildGlobalArr(g.Arg1, g.Arg2, g.Arg3, g.Arg6, null); break;
            case C.GlobalArrInitImplicit g: BuildGlobalArr(g.Arg0, g.Arg1, null, g.Arg6, null); break;
            case C.GlobalStaticArrInitImplicit g: BuildGlobalArr(g.Arg1, g.Arg2, null, g.Arg7, null); break;
            case C.GlobalAttributedArrInitImplicit g: BuildAttributedGlobalArray(g.Arg0, g.Arg1, null, g.Arg7, g.Arg4); break;
            case C.GlobalStaticAttributedArrInitImplicit g: BuildAttributedGlobalArray(g.Arg1, g.Arg2, null, g.Arg8, g.Arg5); break;
            case C.GlobalArrInitOuterImplicit g: BuildGlobalArr(g.Arg0, g.Arg1, g.Arg4, g.Arg7, null, inferOuter: true); break;
            case C.GlobalStaticArrInitOuterImplicit g: BuildGlobalArr(g.Arg1, g.Arg2, g.Arg5, g.Arg8, null, inferOuter: true); break;
            case C.GlobalFnPtrScalarInit g: BuildGlobalFnPtrArray(g.Arg0, g.Arg2, scalarInitializer: true); break;
            case C.GlobalStaticFnPtrScalarInit g: BuildGlobalFnPtrArray(g.Arg1, g.Arg3, scalarInitializer: true); break;
            case C.GlobalFnPtrArray g: BuildGlobalFnPtrArray(g.Arg0, null); break;
            case C.GlobalAttributedFnPtr g: BuildAttributedGlobalCallback(g.Arg0, g.Arg3, g.Arg4, g.Arg7); break;
            case C.GlobalAttributedFnPtrNoArgs g: BuildAttributedGlobalCallback(g.Arg0, g.Arg3, g.Arg4, null); break;
            case C.ExternFnPtrDeclaration g: BuildGlobalFnPtrArray(g.Arg1, null, isExtern: true); break;
            case C.GlobalStaticFnPtrArray g: BuildGlobalFnPtrArray(g.Arg1, null); break;
            case C.GlobalFnPtrArrayInit g: BuildGlobalFnPtrArray(g.Arg0, g.Arg3); break;
            case C.GlobalStaticFnPtrArrayInit g: BuildGlobalFnPtrArray(g.Arg1, g.Arg4); break;
            case C.GlobalAttributedStaticFnPtrArrayInit g:
            {
                var placement = ReadGnuObjectAttributes(g.Arg1, allowSection: true);
                BuildGlobalFnPtrArray(g.Arg2, g.Arg5, explicitAlignment: placement.Alignment, section: placement.Section);
                break;
            }
            // File-scope char arrays from a string literal.
            case C.GlobalCharArrStr g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg5, null, null); break;
            case C.GlobalCharArrStrSized g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg4, g.Arg2, null); break;
            case C.GlobalStaticCharArrStr g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg6, null, null); break;
            case C.GlobalStaticAttributedCharArrStr g:
            {
                var placement = ReadGnuObjectAttributes(g.Arg5, allowSection: true);
                BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg7, null, null,
                    alignment: placement.Alignment, section: placement.Section);
                break;
            }
            case C.GlobalStaticCharArrStrSized g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg5, g.Arg3, null); break;
            // char16_t file-scope arrays from a u"…" literal (same shapes, u16 decode).
            case C.GlobalU16CharArrStr g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg5, null, null, wide: true); break;
            case C.GlobalU16CharArrStrSized g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg4, g.Arg2, null, wide: true); break;
            case C.GlobalStaticU16CharArrStr g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg6, null, null, wide: true); break;
            case C.GlobalStaticU16CharArrStrSized g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg5, g.Arg3, null, wide: true); break;
            // wchar_t file-scope arrays from an L"…" literal (same shapes, 16-bit decode).
            case C.GlobalWCharArrStr g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg5, null, null, wide: true); break;
            case C.GlobalWCharArrStrSized g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg4, g.Arg2, null, wide: true); break;
            case C.GlobalStaticWCharArrStr g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg6, null, null, wide: true); break;
            case C.GlobalStaticWCharArrStrSized g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg5, g.Arg3, null, wide: true); break;
            // char32_t file-scope arrays from a U"…" literal (same shapes, 32-bit decode).
            case C.GlobalU32CharArrStr g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg5, null, null, wide: true); break;
            case C.GlobalU32CharArrStrSized g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg4, g.Arg2, null, wide: true); break;
            case C.GlobalStaticU32CharArrStr g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg6, null, null, wide: true); break;
            case C.GlobalStaticU32CharArrStrSized g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg5, g.Arg3, null, wide: true); break;
            // char8_t file-scope arrays from a u8"…" literal (same shapes, UTF-8 byte decode).
            case C.GlobalU8CharArrStr g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg5, null, null, wide: true); break;
            case C.GlobalU8CharArrStrSized g: BuildGlobalCharArr(g.Arg0, g.Arg1, g.Arg4, g.Arg2, null, wide: true); break;
            case C.GlobalStaticU8CharArrStr g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg6, null, null, wide: true); break;
            case C.GlobalStaticU8CharArrStrSized g: BuildGlobalCharArr(g.Arg1, g.Arg2, g.Arg5, g.Arg3, null, wide: true); break;
            // `extern T a[N];` / `extern T a[];` — declaration only (storage elsewhere).
            case C.ExternArr g: BuildExternArr(g.Arg1, g.Arg2, g.Arg3); break;
            case C.ExternArrIncomplete g: BuildExternArr(g.Arg1, g.Arg2, null); break;
            case C.ExternArrOuterIncomplete g: BuildExternArr(g.Arg1, g.Arg2, g.Arg5, outerIncomplete: true); break;
            // `static T x = { … };` at file scope — a once-initialised struct/union field.
            case C.GlobalStaticStructInit g: BuildGlobalStructInit(g.Arg1, g.Arg2, g.Arg5); break;
            case C.GlobalPreAttributedStaticStructInit g:
            {
                var placement = ReadGnuObjectAttributes(g.Arg1, allowSection: true);
                BuildGlobalStructInit(g.Arg2, g.Arg3, g.Arg6, placement.Alignment, placement.Section);
                break;
            }
            case C.GlobalStructInit g: BuildGlobalStructInit(g.Arg0, g.Arg1, g.Arg4); break;
            case C.GlobalStaticStructDesignated g: BuildGlobalStructDesignated(g.Arg1, g.Arg2, g.Arg5); break;
            case C.GlobalPreAttributedStaticStructDesignated g:
            {
                var placement = ReadGnuObjectAttributes(g.Arg1, allowSection: true);
                BuildGlobalStructDesignated(g.Arg2, g.Arg3, g.Arg6, placement.Alignment, placement.Section);
                break;
            }
            case C.GlobalStructDesignated g: BuildGlobalStructDesignated(g.Arg0, g.Arg1, g.Arg4); break;
            // `extern T x;` declares the name + type for resolution but emits no
            // field — the definition lives in another TU (dotcc whole-program model).
            case C.ExternVarDecl g: BuildGlobalDecls(g.Arg1, g.Arg2, Storage.Extern); break;
            case C.ExternAttributedVarDecl g:
                BuildGlobalDecls(g.Arg2, g.Arg3, Storage.Extern, attributes: g.Arg1);
                break;
            // Bind each typedef declarator, preserving pointer and array shape.
            // ResolveType's TypeName case sees through each alias everywhere.
            case C.TypedefAlias t: BuildTypedefList(t.Arg1, t.Arg2); break;
            case C.TypedefPreAttributedAlias t: BuildTypedefList(t.Arg2, t.Arg3, attributes: t.Arg1); break;
            case C.TypedefAttributedAlias t: BuildAttributedTypedef(t.Arg1, t.Arg2, t.Arg3); break;
            // enum definitions — register a real C# enum (tagged/typedef'd) or, for
            // an anonymous un-typedef'd enum, plain int constants.
            case C.EnumDefAnonymous e: RegisterEnum(null, null, e.Arg2); break;
            case C.EnumDef e: RegisterEnum(Tok(e.Arg1), null, e.Arg3); break;
            case C.EnumDefTyped e: RegisterEnum(Tok(e.Arg1), e.Arg3, e.Arg5); break;
            case C.TypedefEnum e: BuildEnumTypedef(Tok(e.Arg2), e.Arg4, e.Arg6); break;
            case C.TypedefEnumAnon e: BuildEnumTypedef(null, e.Arg3, e.Arg5); break;
            // struct/union definitions.
            case C.TypedefAttributedStruct s: BuildAggregateTypedef(Tok(s.Arg3), s.Arg6, s.Arg8, false, GnuAggregateAlignment(s.Arg2), pack: GnuAggregatePack(s.Arg2, fn), pragmaPack: SourcePacking.Of(fn)); break;
            case C.TypedefAttributedUnion s: BuildAggregateTypedef(Tok(s.Arg3), s.Arg6, s.Arg8, true, GnuAggregateAlignment(s.Arg2), pack: GnuAggregatePack(s.Arg2, fn), pragmaPack: SourcePacking.Of(fn)); break;
            case C.AttributedStruct s: BuildStructDef(Tok(s.Arg2), s.Arg5, null, false, GnuAggregateAlignment(s.Arg1), pack: GnuAggregatePack(s.Arg1, fn), pragmaPack: SourcePacking.Of(fn)); break;
            case C.AttributedUnion s: BuildStructDef(Tok(s.Arg2), s.Arg5, null, true, GnuAggregateAlignment(s.Arg1), pack: GnuAggregatePack(s.Arg1, fn), pragmaPack: SourcePacking.Of(fn)); break;
            case C.AggregateTypeDeclaration d: BuildAggregateTypeDeclaration(d.Arg0, fn); break;
            case C.StructDef s: BuildStructDef(Tok(s.Arg1), s.Arg4, null, isUnion: false, pack: SourcePacking.Of(fn)); break;
            case C.UnionDef s: BuildStructDef(Tok(s.Arg1), s.Arg4, null, isUnion: true, pack: SourcePacking.Of(fn)); break;
            case C.TypedefStruct s: BuildAggregateTypedef(Tok(s.Arg2), s.Arg5, s.Arg7, false, pack: SourcePacking.Of(fn)); break;
            case C.TypedefUnion s: BuildAggregateTypedef(Tok(s.Arg2), s.Arg5, s.Arg7, true, pack: SourcePacking.Of(fn)); break;
            case C.TypedefStructAnon s: BuildAggregateTypedef(null, s.Arg4, s.Arg6, false, pack: SourcePacking.Of(fn)); break;
            case C.TypedefUnionAnon s: BuildAggregateTypedef(null, s.Arg4, s.Arg6, true, pack: SourcePacking.Of(fn)); break;
            case C.TypedefStructAnonPostAttribute s:
                BuildAggregateTypedef(null, s.Arg4, s.Arg7, false, GnuAggregateAlignment(s.Arg6),
                    pack: GnuAggregatePack(s.Arg6, fn), pragmaPack: SourcePacking.Of(fn));
                break;
            case C.TypedefUnionAnonPostAttribute s:
                BuildAttributedUnionTypedef(s.Arg4, s.Arg7, s.Arg6, fn);
                break;
            case C.TypedefUnionAnonAliasAttribute s:
                BuildAttributedUnionTypedef(s.Arg4, s.Arg6, s.Arg7, fn);
                break;
            // Both forward-declaration productions share this syntax node.
            // Preserve the keyword: an opaque union still has a distinct C
            // identity/kind even though its managed placeholder has no fields.
            case C.StructFwd s: ReferenceAggregate(s.Arg1, isUnion: Tok(s.Arg0) == "union"); break;
            // `_Static_assert(expr[, "msg"]);` at file scope — a compile-time-only
            // assertion, EVALUATED here (C11 §6.7.10) via the unified comptime
            // interpreter. A holding assertion emits nothing; a zero or non-constant
            // controlling expression is a collected compile error. The message-less
            // arity gates C23 (it postdates the two-arg C11 form).
            case C.StaticAssert sa: Gate(2011, "_Static_assert", fn); CheckStaticAssert(sa.Arg2, sa.Arg4, SrcPos.From(fn)); break;
            case C.StaticAssertNoMsg sa: Gate(2023, "_Static_assert with no message", fn); CheckStaticAssert(sa.Arg2, null, SrcPos.From(fn)); break;
            // `typedef Ret (*Name)(params);` — record Name → fn-ptr type.
            case C.TypedefFnPtr t: _typedefs[UserTypedefName(Tok(t.Arg4))] = FnPtrType(t.Arg1, t.Arg7); break;
            case C.TypedefFnPtrNoArgs t: _typedefs[UserTypedefName(Tok(t.Arg4))] = FnPtrType(t.Arg1, null); break;
            default: throw new IrUnsupportedException(TypeName(fn.Content));
        }
    }

    /// <summary>File-scope variable declaration. Each declarator becomes a
    /// generated globals-struct field;
    /// Repeated tentative declarations share storage; an <c>extern</c> declaration
    /// emits storage only when it has an initializer.</summary>
    private void BuildGlobalDecls(Item typeItem, Item listItem, Storage storage, bool isStatic = false, Item? attributes = null)
    {
        _sawNoreturnSpec = false;
        _sawInlineSpec = false;
        _sawThreadLocalSpec = false; // consumed below: set by THIS declaration's spec resolution
        _sawConstexprSpec = false;   // same discipline
        var (alignment, section) = attributes is { } list ? ReadGnuObjectAttributes(list, allowSection: true) : (0, null);
        WalkDeclList(typeItem, listItem, (name, initItem, type) =>
        {
            if (type.Unqualified is CType.Func { IsFunctionType: true } functionType)
            {
                var symbol = RegisterTypedefFunction(name, functionType, initItem, typeItem, isStatic);
                BindSection(symbol, section);
                return;
            }
            // Array typedefs use ordinary declarators but still own array
            // storage; do not lower their adjusted C# pointer as a scalar slot.
            if (type.Unqualified is CType.Array array)
            {
                if (_sawConstexprSpec)
                    throw new IrUnsupportedException("constexpr array typedef objects are not supported");
                var arrayDeclaration = RegisterScalarGlobal(new Symbol
                {
                    Name = name, Kind = SymKind.Var, Storage = storage, IsGlobal = true,
                    Type = type, Alignment = Math.Max(alignment, DeclarationAlignment(typeItem, type)),
                    IsThreadLocal = _sawThreadLocalSpec,
                    IsWeak = _resolvedWeakData,
                }, SrcPos.From(typeItem), section);
                if (arrayDeclaration is not null && storage != Storage.Extern)
                {
                    var count = 1;
                    var dimensions = new List<int>();
                    for (CType current = array; current.Unqualified is CType.Array dimension; current = dimension.Element)
                    {
                        if (dimension.Count is not { } bound)
                            throw new IrUnsupportedException("file-scope array typedef requires complete constant bounds");
                        dimensions.Add(bound);
                        count = checked(count * bound);
                    }
                    var length = new LitInt(count.ToString(System.Globalization.CultureInfo.InvariantCulture), count) { Type = CType.Int };
                    var values = initItem is { } arrayInit
                        ? BuildArrayElems(array.FlatElement, dimensions, ParseInitList(arrayInit)) : null;
                    var initializer = new PinnedArray(array.FlatElement, values, values is null ? length : null)
                        { Type = new CType.Pointer(array.FlatElement) };
                    DefineRegisteredGlobal(arrayDeclaration, initializer, false, SrcPos.From(typeItem));
                }
                return;
            }
            var declaration = RegisterScalarGlobal(new Symbol
            {
                Name = name, Kind = SymKind.Var, Storage = storage, IsGlobal = true, Alignment = Math.Max(alignment, DeclarationAlignment(typeItem, type)),
                // A constexpr object is const-qualified (C23 §6.7.1p5 implies it),
                // so the standard write-to-const error covers assignments.
                Type = _sawConstexprSpec ? type.WithQuals(TypeQual.Const) : type,
                IsThreadLocal = _sawThreadLocalSpec,
                IsConstexpr = _sawConstexprSpec,
                IsWeak = _resolvedWeakData,
            }, SrcPos.From(typeItem), section);
            if (declaration is null) return;
            var sym = declaration.Symbol;
            if (storage != Storage.Extern || initItem is not null)
            {
                CExpr? gInit = null;
                if (initItem is { } ii) { gInit = BuildStaticAggregateInitializer(sym.Type, () => BuildDeclaratorInitializer(sym.Type, ii)); EnsureNotEmbed(gInit); CheckQualifierDiscard(gInit, sym.Type, SrcPos.From(ii), "initialization"); }
                // The lazy per-thread storage constructor applies constant scalar
                // initializers independently for every thread and program owner.
                if (sym.IsThreadLocal && gInit is not null && ConstEval(gInit) is null)
                {
                    Diagnostics.Add(new Diagnostic(Severity.Error,
                        $"'{name}': _Thread_local requires a supported constant integer initializer",
                        SrcPos.From(typeItem), _file));
                }
                if (sym.IsConstexpr) { BindConstexpr(sym, gInit, SrcPos.From(typeItem)); }
                DefineRegisteredGlobal(declaration, gInit, initItem is not null, SrcPos.From(typeItem));
            }
        }, allowPlacement: true, registerAlias: isStatic || _declaringInternalGlobal
            ? RegisterInternalObjectAlias : null, allowWeakData: !_declaringInternalGlobal && !isStatic);
    }

    private void RegisterInternalObjectAlias(string name, string target, CType type)
    {
        if (_symbols.Resolve(target) is not { Kind: SymKind.Var, IsGlobal: true } symbol
            || !_internalGlobals.Contains(symbol) || !CompatibleGlobalTypes(type, symbol.Type))
            throw new IrUnsupportedException($"GNU object alias '{name}' requires a compatible local target '{target}'");
        if (_symbols.Resolve(name) is not null)
            throw new IrUnsupportedException($"duplicate object alias '{name}'");
        _symbols.DeclareAlias(name, symbol);
    }

    /// <summary>A prototype declares the function (so calls resolve + we know its
    /// signature) but emits no body.</summary>
    // ---- function markers (inline / noreturn / deprecated) ----------------
    // _sawNoreturnSpec/_sawInlineSpec: the signature's spec resolution saw the
    // `_Noreturn` (C11; the C23 lowercase `noreturn` arrives pre-promoted onto the
    // same terminal) / `inline` (C99) function specifier — reset by
    // RegisterProto/BuildFuncDef immediately before ExtractFnSig so only THIS
    // declaration's specifiers count. _pendingAttrNoreturn/_pendingAttrDeprecated:
    // the recognized attrs of an enclosing C23 `[[…]]` specifier (BuildTopLevel's
    // AttrFn case), consumed by the wrapped function declaration and cleared on unwind.
    private bool _sawNoreturnSpec;
    private bool _sawInlineSpec;
    private bool _sawGnuInlineSpec;
    private string? _sawNodiscardSpec;
    private string? _sawDeprecatedSpec;
    // TLS specifier on a file-scope or block-static declaration. Automatic
    // block declarations still reject TLS without an explicit storage class.
    private bool _sawThreadLocalSpec;
    private bool _allowBlockThreadLocal;

    private CType ResolveStaticLocalType(Item item)
    {
        var previous = _allowBlockThreadLocal;
        _allowBlockThreadLocal = true;
        _sawThreadLocalSpec = false;
        try { return ResolveType(item); }
        finally { _allowBlockThreadLocal = previous; }
    }
    // `constexpr` (C23) seen by a declaration's spec resolution — reset + consumed
    // by BuildGlobalDecls (file scope) and BuildDeclList (block scope; C23 allows
    // both). The declared symbol binds its ConstEval'd value.
    private bool _sawConstexprSpec;
    private bool _pendingAttrNoreturn;
    private bool _pendingAttrGnuInline;
    private string? _pendingAttrDeprecated;
    // The recognized C23 `[[nodiscard]]` / `[[nodiscard("reason")]]` of an enclosing
    // `[[…]]` specifier (null = absent, "" = message-less), consumed by the wrapped
    // function declaration (ApplyFnMarkers → Symbol.Nodiscard) and cleared on unwind.
    private string? _pendingAttrNodiscard;

    /// <summary>Record the function/storage specifiers a resolved spec run may
    /// carry — `_Noreturn` (gated C11) and `inline` for the enclosing function
    /// symbol, `_Thread_local` (gated C11) for the enclosing file-scope variable
    /// declaration. Shared by <see cref="ResolveSpecs"/> and
    /// <see cref="SpecsThenName"/> so both the spec-multiset and the
    /// typedef-name routes behave identically. Block-static TLS uses hoisted
    /// per-thread storage while preserving lexical visibility.</summary>
    private void RecordDeclSpecs(List<string> specs, SrcPos pos)
    {
        if (specs.Contains("_Noreturn")) { Gate(2011, "_Noreturn", pos); _sawNoreturnSpec = true; }
        if (specs.Contains("inline")) { _sawInlineSpec = true; } // no gate — pre-C99 rejection is structural (rule 2)
        if (specs.Contains("_Thread_local"))
        {
            Gate(2011, "_Thread_local", pos);
            if (_symbols.AtFileScope || _allowBlockThreadLocal) { _sawThreadLocalSpec = true; }
            else
            {
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    "'_Thread_local' at block scope requires an explicit supported storage class (static)",
                    pos, _file));
            }
        }
        if (specs.Contains("constexpr"))
        {
            // No Gate: the spelling only becomes a keyword via rule-2 promotion
            // under -std=c23, so a pre-C23 dialect rejects structurally (the ID
            // never reaches here). C23 §6.7.1p5 forbids combining with
            // _Thread_local.
            if (specs.Contains("_Thread_local"))
            {
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    "'constexpr' may not be used with '_Thread_local'", pos, _file));
            }
            _sawConstexprSpec = true;
        }
    }

    /// <summary>Bind a C23 <c>constexpr</c> object's compile-time value onto its
    /// symbol: the initializer must exist, fold via <see cref="ConstEval"/>, and be
    /// representable in the declared type (all three are C23 constraints; the first
    /// and last use gcc's exact wording). The value lands in
    /// <see cref="Symbol.ConstValue"/>, which the comptime interpreter substitutes
    /// at every use in a constant expression. V1 is the integer family — a float/
    /// pointer/struct/array constexpr (legal C23) is a loud unsupported cut.</summary>
    private void BindConstexpr(Symbol sym, CExpr? init, SrcPos pos)
    {
        if (!sym.Type.IsInteger)
        {
            throw new IrUnsupportedException(
                $"'{sym.Name}': only integer constexpr objects are supported (float/pointer/struct/array constexpr is not built yet)");
        }
        if (init is null)
        {
            Diagnostics.Add(new Diagnostic(Severity.Error,
                "'constexpr' requires an initialized data declaration", pos, _file));
            return;
        }
        if (ConstEval(init) is not { } v)
        {
            Diagnostics.Add(new Diagnostic(Severity.Error,
                "initializer element is not constant", pos, _file));
            return;
        }
        if (!ConstexprRepresentable(v, sym.Type))
        {
            Diagnostics.Add(new Diagnostic(Severity.Error,
                "'constexpr' initializer not representable in type of object", pos, _file));
            return;
        }
        sym.ConstValue = v;
    }

    /// <summary>C23 §6.7.1p6: a constexpr initializer must be exactly representable
    /// in the object's type. Derived from <see cref="CType.Prim"/>'s width +
    /// signedness; 8-byte types accept any <c>long</c> bit pattern, and non-Prim
    /// integer types (enum) skip the check.</summary>
    private static bool ConstexprRepresentable(long v, CType t) => t.Unqualified switch
    {
        CType.Prim { Bytes: 8 } => true,
        CType.Prim { Signed: true, Bytes: var b } => v >= -(1L << (b * 8 - 1)) && v < 1L << (b * 8 - 1),
        CType.Prim { Signed: false, Bytes: var b } => v >= 0 && v < 1L << (b * 8),
        _ => true,
    };

    /// <summary>Walk a DECLARATION's <c>AttrList</c> collecting the attributes that
    /// stick to the declared function symbol: `noreturn` (a bare ID pre-C23; the
    /// promoted `_Noreturn` keyword under c23) → [DoesNotReturn], `deprecated` (bare
    /// or with a string-literal message) → [Obsolete], and `nodiscard` (bare or with
    /// a reason) → the -Wunused-result discard warning. The remaining C23 standard
    /// attributes carry nothing HERE: `maybe_unused` has teeth only on a block-scope
    /// declaration (handled on the built DeclStmt — see the `C.AttrStmt` case, not
    /// this decl path; on a function/global C# never warns, so it's a true no-op),
    /// `fallthrough` attaches to a statement (<see cref="AttrListHasFallthrough"/>),
    /// and `unsequenced` / `reproducible` are purity hints with no teeth-bearing .NET
    /// counterpart — mapping them to the vestigial [Pure] (the JIT ignores it) would
    /// be cosmetic, so they are recognized-standard-but-DELIBERATELY-inert. Vendor
    /// namespaced attrs (`gnu::aligned(N)`, …) are likewise accepted + ignored.</summary>
    private void CollectDeclAttrs(Item it)
    {
        switch (it.Content)
        {
            case C.AttrListCons c: CollectDeclAttrs(c.Arg0); CollectDeclAttrs(c.Arg2); break;
            case C.AttrNoreturn: _pendingAttrNoreturn = true; break;
            case C.AttrIdent a when Tok(a.Arg0) == "noreturn": _pendingAttrNoreturn = true; break;
            case C.AttrIdent a when Tok(a.Arg0) == "deprecated": _pendingAttrDeprecated ??= ""; break;
            case C.AttrCall a when Tok(a.Arg0) == "deprecated":
                _pendingAttrDeprecated ??= TryStringLiteral(a.Arg2) ?? "";
                break;
            case C.AttrIdent a when Tok(a.Arg0) == "nodiscard": _pendingAttrNodiscard ??= ""; break;
            case C.AttrCall a when Tok(a.Arg0) == "nodiscard":
                _pendingAttrNodiscard ??= TryStringLiteral(a.Arg2) ?? "";
                break;
            default: break; // all other attribute shapes: accepted + ignored
        }
    }

    /// <summary>True when an <c>AttrList</c> contains the C23 <c>[[fallthrough]]</c>
    /// attribute (a bare identifier). Recognized structurally — like the attributes in
    /// <see cref="CollectDeclAttrs"/> — but kept separate: fallthrough attaches to a
    /// statement (a switch fall-through point), not to a declared symbol, so it drives
    /// <see cref="CheckImplicitFallthrough"/> rather than a <c>_pendingAttr*</c> flag.</summary>
    private bool AttrListHasFallthrough(Item it) => it.Content switch
    {
        C.AttrListCons c => AttrListHasFallthrough(c.Arg0) || AttrListHasFallthrough(c.Arg2),
        C.AttrIdent a => Tok(a.Arg0) == "fallthrough",
        _ => false,
    };

    /// <summary>True when an <c>AttrList</c> contains the C23 <c>[[maybe_unused]]</c>
    /// attribute (a bare identifier). Kept separate from <see cref="CollectDeclAttrs"/>
    /// for the same reason as fallthrough: it attaches to the STATEMENT (a block-scope
    /// declaration whose local(s) might go unread), not to a declared function symbol,
    /// so it rides the built <see cref="DeclStmt"/> — see the <c>C.AttrStmt</c> case.</summary>
    private bool AttrListHasMaybeUnused(Item it) => it.Content switch
    {
        C.AttrListCons c => AttrListHasMaybeUnused(c.Arg0) || AttrListHasMaybeUnused(c.Arg2),
        C.AttrIdent a => Tok(a.Arg0) == "maybe_unused",
        _ => false,
    };

    /// <summary>The decoded UTF-8 text of a string-literal expression item, or null
    /// when the expression isn't a plain string literal. Structural (AST) recognition;
    /// adjacent segments concatenate and escapes decode through the same
    /// single-source-of-truth decoder as string lowering.</summary>
    private string? TryStringLiteral(Item e)
    {
        if (e.Content is not C.Str s) { return null; }
        var bytes = DotCC.EmitHelpers.StringByteValues(CollectStrSegments(s.Arg0));
        var arr = new byte[bytes.Count];
        for (var i = 0; i < bytes.Count; i++) { arr[i] = (byte)bytes[i]; }
        return System.Text.Encoding.UTF8.GetString(arr);
    }

    /// <summary>Apply the collected function markers to a just-declared function
    /// symbol: the `_Noreturn` specifier seen by this signature's spec resolution
    /// and any recognized attribute from an enclosing `[[…]]` specifier. Additive —
    /// a marker spelled on either the prototype or the definition sticks to the
    /// shared symbol, so the emitted method carries it either way.</summary>
    private void ApplyFnMarkers(Symbol sym)
    {
        if (_sawNoreturnSpec || _pendingAttrNoreturn) { sym.IsNoReturn = true; }
        RememberWeakFunctionDeclaration(sym.Name, sym.Storage == Storage.Static);
        BindSection(sym);
        BindCallDiagnostic(sym);
        if (_sawInlineSpec) { sym.IsInline = true; }
        if ((_pendingAttrDeprecated ?? _sawDeprecatedSpec) is { } dep && sym.Deprecated is null) { sym.Deprecated = dep; }
        if ((_pendingAttrNodiscard ?? _sawNodiscardSpec) is { } nd && sym.Nodiscard is null) { sym.Nodiscard = nd; }
    }

    /// <summary>Warn (gcc <c>-Wunused-result</c>, on by default — the attribute's
    /// whole purpose is to diagnose the discard) when a call whose callee is declared
    /// C23 <c>[[nodiscard]]</c> has its non-void result thrown away in statement
    /// position. A <c>(void)f()</c> cast suppresses it for free: <see cref="BuildCast"/>
    /// lowers <c>(void)expr</c> to the operand with its <see cref="CType"/> set to
    /// <see cref="CType.Void"/>, so the discarded value is void-typed here and the
    /// check skips — exactly C's suppression idiom. gcc-verbatim wording.</summary>
    private void CheckNodiscardDiscarded(CExpr discarded, SrcPos pos)
    {
        if (discarded is Call { CalleeSym: { Nodiscard: { } reason } sym } call
            && call.Type.Unqualified is not CType.VoidType)
        {
            var suffix = reason.Length > 0 ? $": \"{reason}\"" : "";
            Diagnostics.Add(new Diagnostic(Severity.Warning,
                $"ignoring return value of '{sym.Name}', declared with attribute 'nodiscard'{suffix}",
                pos, _file));
        }
    }

    private void RegisterProto(Item fnSig, bool blockScope = false, Item? attributes = null)
    {
        _resolvedSection = null;
        _signatureCallDiagnostic = null;
        _sawNoreturnSpec = false;
        _sawInlineSpec = false;
        _sawGnuInlineSpec = false;
        _sawWeakSpec = false;
        _sawNodiscardSpec = null;
        _sawDeprecatedSpec = null;
        if (attributes is { } list) ValidateGnuSignatureAttributes(list);
        var sig = ExtractFnSig(fnSig);
        if (blockScope && sig.IsStatic)
            throw new IrUnsupportedException("block-scope function declaration cannot specify static storage");
        // The reduction's position is its leftmost leaf token (LALR.CC propagates
        // children[0].Position up), and the whole declaration lives in one file —
        // so the band check is reliable without inspecting the name token.
        var sym = DeclareFunc(sig, fromSystemHeader: fnSig.Position.Line >= SrcPos.SyntheticLineBase);
        ApplyFnMarkers(sym);
        BindFunctionOverride(sym, sig, fnSig);
        // Import-mode candidate tracking: a prototype not (yet) defined in any TU
        // is a potential native `-l` import. A definition seen later retracts it
        // (BuildFuncDef). System-header protos are flagged above and excluded at
        // ProtoOnlyReferenced — they're runtime-provided via `using static Libc`.
        if (!_fnDefSites.ContainsKey(sig.Name)) { _protoOnlyFuncs[sig.Name] = sym; }
    }

    /// <summary>One already-built function DEFINITION: its parse subtrees (retained
    /// so the structural fingerprint is computed lazily — only names that actually
    /// collide across TUs pay for the structural walk) and the symbol it bound.</summary>
    private sealed class FnDefSite
    {
        public required Item Sig;
        public required Item Block;
        public required Symbol Sym;
        public required string Unit;
        public FuncDef? Definition;
        public string? PrintCache;
        /// <summary>Position-free structural dump of the definition — identical
        /// text ⇔ the same post-expansion tokens, i.e. the same header re-included.</summary>
        public string Print => PrintCache ??= Fingerprint(Sig, Block);
    }

    private static string Fingerprint(Item sig, Item block) => SyntaxIdentity.Of(sig) + "" + SyntaxIdentity.Of(block);

    // Definitions seen so far, by C name — the whole-program merge's handling of
    // C internal linkage. Even identical static bodies in different TUs name
    // distinct functions: their addresses must retain separate identities.
    private readonly Dictionary<string, List<FnDefSite>> _fnDefSites = new(StringComparer.Ordinal);
    private readonly Dictionary<(string File, string Name), Symbol> _staticFunctionSymbols = new();

    // ---- import-mode candidate tracking (native `-l` linking) ----------------
    // _protoOnlyFuncs: functions DECLARED (prototype) but defined in NO translation
    // unit — potential native imports. _referencedFuncs: every name actually called
    // (a conservative superset; filtered by the proto-only set). A function that is
    // proto-only AND referenced AND not from a synthetic header AND non-variadic is
    // what an `-l` library must resolve. See ProtoOnlyReferenced.
    private readonly Dictionary<string, Symbol> _protoOnlyFuncs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _referencedFuncs = new(StringComparer.Ordinal);
    // Extern DATA (`extern int x;`) read/written through its extern symbol, and the
    // names some TU actually DEFINES. An extern referenced but defined nowhere would
    // need a native data import — unsupported in V1 (the emit pass warns). See
    // ExternDataReferenced.
    private readonly HashSet<string> _referencedExternData = new(StringComparer.Ordinal);
    private readonly HashSet<string> _definedGlobalNames = new(StringComparer.Ordinal);

    private void BuildFuncDef(Item fnSig, Item block, bool spelledExtern = false)
    {
        _resolvedSection = null;
        _signatureCallDiagnostic = null;
        _sawNoreturnSpec = false;
        _sawInlineSpec = false;
        _sawGnuInlineSpec = false;
        _sawWeakSpec = false;
        _sawNodiscardSpec = null;
        _sawDeprecatedSpec = null;
        var sig = ExtractFnSig(fnSig);
        if (_sawInlineSpec && (_sawGnuInlineSpec || _pendingAttrGnuInline) && (spelledExtern || sig.IsExtern))
            throw new IrUnsupportedException("GNU extern inline definition of '" + sig.Name + "'");
        if (_staticFunctionSymbols.ContainsKey((FunctionUnitIdentity, sig.Name))) sig = sig with { IsStatic = true };
        RememberWeakFunctionDeclaration(sig.Name, sig.IsStatic);
        RequireCompleteObject(sig.Return, "function return");
        foreach (var parameter in sig.Params) RequireCompleteObject(parameter.Type, "function parameter");
        // A definition means this name is no longer a pure prototype → not an import.
        _protoOnlyFuncs.Remove(sig.Name);
        Symbol funcSym;
        if (_fnDefSites.TryGetValue(sig.Name, out var sites))
        {
            var print = Fingerprint(fnSig, block);
            if (TryBindWeakFunctionDefinition(sig, sites, out var weakSymbol))
            {
                funcSym = weakSymbol;
            }
            else
            {
            foreach (var site in sites)
            {
                if (!sig.IsStatic && site.Print == print)
                {
                    // Identical re-definition: one emitted copy serves all TUs —
                    // re-bind this TU's references to it and build nothing.
                    site.Sym.IsMacroGenerated &= sig.MacroGenerated;
                    _symbols.DeclareAlias(site.Sym);
                    BindFunctionOverride(site.Sym, sig, fnSig);
                    return;
                }
            }
            var paramTypes = new List<CType>(sig.Params.Count);
            foreach (var (t, _) in sig.Params) { paramTypes.Add(t); }
            if (sig.IsStatic)
            {
                // New definition has INTERNAL linkage: a fresh per-TU function
                // under a uniquified TargetName.
                funcSym = DeclareFunc(sig);
            }
            else
            {
                // New definition has EXTERNAL linkage — it owns the canonical global
                // name. Legal only if every prior definition of this name was
                // `static` (internal linkage, TU-local); two external definitions
                // are a genuine multiple-definition link error. The motivating case
                // is chibi's core `static sexp_string_hash` (sexp.c) coexisting with
                // srfi/69's exported `sexp_string_hash` (hash.c, pulled into eval.c
                // by the static-clibs include) — legal C the whole-program merge
                // must not reject.
                foreach (var site in sites)
                {
                    if (site.Sym.Storage != Storage.Static)
                    {
                        throw new IrUnsupportedException(
                            $"duplicate definition of external function '{sig.Name}' (a real linker would reject this too)");
                    }
                }
                // A prior `static` definition holds the canonical name (the first
                // occurrence keeps it). It is TU-local, so move it aside to `__1`
                // (never assigned by the static-uniquify scheme above, which starts
                // at __2); its callers hold the Symbol, so the rename rides through.
                // The external then claims the canonical name.
                var canonical = _symbols.Escape(sig.Name);
                foreach (var site in sites)
                {
                    if (site.Sym.TargetName == canonical) { site.Sym.TargetName = $"{canonical}__1"; }
                }
                funcSym = _symbols.Declare(new Symbol
                {
                    Name = sig.Name,
                    Kind = SymKind.Func,
                    Type = new CType.Func(sig.Return, paramTypes, sig.Variadic),
                    Storage = Storage.None,
                    IsGlobal = true,
                });
            }
            }
            sites.Add(new FnDefSite { Sig = fnSig, Block = block, Sym = funcSym, Unit = FunctionUnitIdentity, PrintCache = print });
        }
        else
        {
            funcSym = DeclareFunc(sig, fromSystemHeader: fnSig.Position.Line >= SrcPos.SyntheticLineBase);
            _fnDefSites[sig.Name] = new List<FnDefSite> { new() { Sig = fnSig, Block = block, Sym = funcSym, Unit = FunctionUnitIdentity } };
        }

        funcSym.IsMacroGenerated = sig.MacroGenerated;
        ApplyFnMarkers(funcSym);
        _pendingSection = null;
        _resolvedSection = null;
        _pendingCallDiagnostic = null;
        _signatureCallDiagnostic = null;
        // A function's linkage annotation does not apply to declarations in its body.
        _pendingAttrWeak = false;
        _pendingAttrGnuInline = false;
        _sawWeakSpec = false;
        _sawNodiscardSpec = null;
        _sawDeprecatedSpec = null;
        BindFunctionOverride(funcSym, sig, fnSig);
        if (_functionReplacements.ContainsKey(funcSym))
        {
            AddFunctionDefinition(BuildFunctionReplacement(funcSym));
            return;
        }
        _symbols.BeginFunction();
        _setjmpCalls.Clear(); // per-function stray-setjmp tracking (see the field)
        _currentFnName = sig.Name; // drives the `__func__` predefined identifier
        _currentRet = (funcSym.Type as CType.Func)?.Return; // drives return const-discard
        EnterCScope(); // parameter scope
        var paramSyms = new List<Symbol>(sig.Params.Count);
        foreach (var (pType, pName) in sig.Params)
        {
            paramSyms.Add(_symbols.Declare(new Symbol { Name = pName, Kind = SymKind.Param, Type = pType }));
        }
        _computedGoto = new ComputedGotoLabels();
        Block built;
        try { built = BuildBlock(block); }
        finally { _computedGoto = null; }
        FinishGnuConstantQueries();
        // Reject a setjmp in an unmodeled position BEFORE malloc-promote — it may re-clone
        // a stray call's containing expression and orphan the tracked reference.
        RejectStraySetjmp();
        var body = PromoteMallocs(built);
        ExitCScope();

        AddFunctionDefinition(new FuncDef(funcSym, paramSyms, body, sig.Variadic));
    }

    /// <summary>After a function body is built, any <c>setjmp</c> call NOT claimed by a
    /// recogniser (<see cref="SetjmpGuardOf"/>, <see cref="RewriteSetjmpCaptures"/>, the
    /// switch-subject wrap) is in a shape dotcc can't faithfully model — it would lower to
    /// the always-0 runtime stub and a `longjmp` at it would become an uncaught exception.
    /// Reject it loudly (constraint: no silent miscompiles), naming the supported shapes.</summary>
    private void RejectStraySetjmp()
    {
        if (_setjmpCalls.Count == 0) { return; }
        // Report the earliest stray for a stable message; positions are line/column.
        SrcPos where = default;
        var first = true;
        string name = "setjmp";
        foreach (var (call, pos) in _setjmpCalls)
        {
            if (first || pos.Line < where.Line || (pos.Line == where.Line && pos.Column < where.Column))
            { where = pos; name = call.Callee; first = false; }
        }
        _setjmpCalls.Clear();
        throw new DotCC.CompileException(
            $"{name} at {where}: this use of {name} is not supported. dotcc recognises setjmp/sigsetjmp only as "
            + "an `if` guard — `if (setjmp(env))` / `if (setjmp(env) == 0)` — as a value capture "
            + "— `T r = setjmp(env);` (or `r = setjmp(env);`) followed by a `switch`/`if` on `r` — "
            + "or a `switch (setjmp(env)) { … }`. Rewrite the call into one of these shapes "
            + "(setjmp in a loop/ternary condition, a nested sub-expression, or a discarded call "
            + "cannot be modeled as structured control flow).");
    }

    private Symbol DeclareFunc(FnSig sig, bool fromSystemHeader = false)
    {
        var key = (FunctionUnitIdentity, sig.Name);
        if (_staticFunctionSymbols.TryGetValue(key, out var localFunction))
            return _symbols.DeclareAlias(localFunction);
        if (sig.IsStatic)
        {
            var name = _symbols.Escape(sig.Name);
            if (_fnDefSites.TryGetValue(sig.Name, out var sites)) name += "__" + (sites.Count + 1);
            var function = new Symbol
            {
                Name = sig.Name, Kind = SymKind.Func,
                Type = new CType.Func(sig.Return, sig.Params.Select(parameter => parameter.Type).ToList(), sig.Variadic),
                Storage = Storage.Static, IsGlobal = true, FromSystemHeader = fromSystemHeader, TargetName = name,
            };
            _staticFunctionSymbols.Add(key, function);
            return _symbols.DeclareAlias(function);
        }
        var existing = _symbols.Resolve(sig.Name);
        // A previous TU's internal function is not a declaration of this TU's
        // external function. Reuse only a genuine external definition, if any.
        if (existing is { Kind: SymKind.Func, Storage: Storage.Static })
            existing = _fnDefSites.TryGetValue(sig.Name, out var definitions)
                ? definitions.FirstOrDefault(site => site.Sym.Storage != Storage.Static)?.Sym : null;
        if (existing is { Kind: SymKind.Func }) { return existing; } // re-declaration (proto then def)
        var paramTypes = new List<CType>(sig.Params.Count);
        foreach (var (t, _) in sig.Params) { paramTypes.Add(t); }
        return _symbols.Declare(new Symbol
        {
            Name = sig.Name,
            Kind = SymKind.Func,
            Type = new CType.Func(sig.Return, paramTypes, sig.Variadic),
            Storage = sig.IsStatic ? Storage.Static : Storage.None,
            IsGlobal = true,
            FromSystemHeader = fromSystemHeader,
        });
    }

    // ---- function signatures --------------------------------------------

    private readonly record struct FnSig(CType Return, string Name, List<ParamInfo> Params, bool Variadic,
        bool IsStatic, bool MacroGenerated = false, bool IsExtern = false);

    private FnSig ExtractFnSig(Item it) => ApplyOrderedFunctionStorage(it, ExtractFnSigCore(it));

    private FnSig ExtractFnSigCore(Item it) => it.Content switch
    {
        C.FnSig n => new(ResolveType(n.Arg0), Tok(n.Arg1), BuildParams(n.Arg3, out var v0), v0, false, FunctionMacroOrigin.Contains(n.Arg1)),
        C.FnSigNoArgs n => new(ResolveType(n.Arg0), Tok(n.Arg1), new(), false, false, FunctionMacroOrigin.Contains(n.Arg1)),
        C.FnSigVoidArgs n => new(ResolveType(n.Arg0), Tok(n.Arg1), new(), false, false, FunctionMacroOrigin.Contains(n.Arg1)),
        C.FnSigStaticDeclarator n => ExtractFnSig(n.Arg1) with { IsStatic = true },
        C.FnSigAttributed n => ExtractAttributedFunction(n.Arg0, n.Arg1),
        C.FnSigPostAttributed n => ExtractAttributedFunction(n.Arg1, n.Arg0),
        C.FnSigNoreturnStatic n => ExtractSpecifierBeforeStorage(n.Arg2, noreturn: true),
        C.FnSigNoreturnExtern n => ExtractSpecifierBeforeStorage(n.Arg2, noreturn: true, isStatic: false),
        C.FnSigInlineStatic n => ExtractSpecifierBeforeStorage(n.Arg2, noreturn: false),
        // Parenthesized declarator name `T (name)(args)` — identical to
        // `T name(args)`; the parens are pure grouping around the name (public
        // headers wrap API names so a same-named function-like macro can't expand
        // at the declaration). Name is Arg2, the param list Arg5.
        C.FnSigParen n => new(ResolveType(n.Arg0), Tok(n.Arg2), BuildParams(n.Arg5, out var vp), vp, false, FunctionMacroOrigin.Contains(n.Arg2)),
        C.FnSigParenNoArgs n => new(ResolveType(n.Arg0), Tok(n.Arg2), new(), false, false, FunctionMacroOrigin.Contains(n.Arg2)),
        C.FnSigParenVoidArgs n => new(ResolveType(n.Arg0), Tok(n.Arg2), new(), false, false, FunctionMacroOrigin.Contains(n.Arg2)),
        // Function returning a function pointer: `Ret (*name(params))(fnPtrParams)`
        // (e.g. <signal.h>'s `void (*signal(int, void(*)(int)))(int)`). The result
        // type is the function-pointer `Ret (*)(fnPtrParams)`; name + params are the
        // outer declarator's.
        C.FnSigRetFnPtr n => new(FnPtrType(n.Arg0, n.Arg9), Tok(n.Arg3), BuildParams(n.Arg5, out var vr), vr, false, FunctionMacroOrigin.Contains(n.Arg3)),
        C.FnSigRetFnPtrNoArgs n => new(FnPtrType(n.Arg0, null), Tok(n.Arg3), BuildParams(n.Arg5, out var vrn), vrn, false, FunctionMacroOrigin.Contains(n.Arg3)),
        C.FnSigRetFnPtrVoid n => new(FnPtrType(n.Arg0, null), Tok(n.Arg3), BuildParams(n.Arg5, out var vrv), vrv, false, FunctionMacroOrigin.Contains(n.Arg3)),
        _ => throw new IrUnsupportedException(TypeName(it.Content)),
    };

    private FnSig ExtractAttributedFunction(Item attributes, Item signature)
    {
        ValidateGnuSignatureAttributes(attributes);
        return ExtractFnSig(signature);
    }

    private FnSig ExtractSpecifierBeforeStorage(Item signature, bool noreturn, bool isStatic = true)
    {
        var result = ExtractFnSig(signature) with { IsStatic = isStatic, IsExtern = !isStatic };
        if (noreturn) _sawNoreturnSpec = true;
        else _sawInlineSpec = true;
        return result;
    }

    private CType MinimumArrayParameter(Item type, Item minimum, Item source)
    {
        Gate(1999, "static array parameter bound", source);
        // Static bounds are a caller contract, not additional callee storage.
        // Side-effecting/VLA bounds require entry-time evaluation, which this
        // pointer adjustment does not implement; do not silently erase them.
        if (ConstEval(BuildExpr(minimum)) is not { } count || count <= 0)
            throw new IrUnsupportedException("static array parameter requires a positive constant bound");
        return new CType.Pointer(ResolveType(type));
    }

    private List<ParamInfo> BuildParams(Item paramList, out bool variadic)
    {
        var acc = new List<ParamInfo>();
        var vararg = false;
        var unnamed = 0;
        void Walk(Item it)
        {
            switch (it.Content)
            {
                // A param whose TYPE resolves to an array (an array-typedef
                // alias like chibi's `sexp_abi_identifier_t`) decays to a
                // pointer exactly like the explicit `T name[]` forms below
                // (C99 §6.7.5.3p7 applies through a typedef too).
                case C.ParamRegister p: Walk(p.Arg1); break;
                case C.ParamGnuAttributes p: ValidateGnuObjectAttribute(p.Arg1); Walk(p.Arg0); break;
                case C.ParamGnuPrefixAttributes p: ValidateGnuObjectAttribute(p.Arg0); Walk(p.Arg1); break;
                case C.ParamAttributedPointer p when p.Arg0.Content is C.ParamUnnamed inner:
                {
                    var pointee = ResolveGnuAttributedType(inner.Arg0, p.Arg1);
                    acc.Add(new(PointerType(pointee), Tok(p.Arg3)));
                    break;
                }
                case C.Param p: acc.Add(new(DecayParam(ResolveType(p.Arg0)), Tok(p.Arg1))); break;
                case C.ParamGrouped p: acc.Add(new(DecayParam(ResolveType(p.Arg0)), Tok(p.Arg2))); break;
                case C.ParamUnnamed p: acc.Add(new(DecayParam(ResolveType(p.Arg0)), "_p" + unnamed++)); break;
                case C.ParamArrayUnsized p: acc.Add(new(new CType.Pointer(ResolveType(p.Arg0)), Tok(p.Arg1))); break;
                case C.ParamArrayMinimum p: acc.Add(new(MinimumArrayParameter(p.Arg0, p.Arg4, it), Tok(p.Arg1))); break;
                case C.ParamConstArrayMinimum p: acc.Add(new(MinimumArrayParameter(p.Arg0, p.Arg5, it).WithQuals(TypeQual.Const), Tok(p.Arg1))); break;
                case C.ParamArraySized p: acc.Add(new(new CType.Pointer(ResolveType(p.Arg0)), Tok(p.Arg1))); break;
                case C.ParamArrayRowsSized p: acc.Add(new(ArrayRowParameter(p.Arg0, p.Arg5), Tok(p.Arg1))); break;
                case C.ParamArrayRowsUnsized p: acc.Add(new(ArrayRowParameter(p.Arg0, p.Arg4), Tok(p.Arg1))); break;
                case C.ParamUnnamedArrayUnsized p: acc.Add(new(new CType.Pointer(ResolveType(p.Arg0)), "_p" + unnamed++)); break;
                case C.ParamUnnamedArraySized p: acc.Add(new(new CType.Pointer(ResolveType(p.Arg0)), "_p" + unnamed++)); break;
                case C.ParamUnnamedArrayRowsUnsized p: acc.Add(new(ArrayRowParameter(p.Arg0, p.Arg3), "_p" + unnamed++)); break;
                case C.ParamUnnamedArrayRowsSized p: acc.Add(new(ArrayRowParameter(p.Arg0, p.Arg4), "_p" + unnamed++)); break;
                case C.ParamPointerToArray p:
                {
                    var (name, type) = NamedArrayPointerParameter(p.Arg0, p.Arg3, p.Arg5);
                    acc.Add(new(type, name));
                    break;
                }
                case C.ParamUnnamedPointerToArray p: acc.Add(new(ArrayRowParameter(p.Arg0, p.Arg4), "_p" + unnamed++)); break;
                case C.ParamPointerToIncompleteArray p:
                {
                    var (name, type) = NamedArrayPointerParameter(p.Arg0, p.Arg3, null);
                    acc.Add(new(type, name));
                    break;
                }
                case C.ParamUnnamedPointerToIncompleteArray p: acc.Add(new(new CType.Pointer(new CType.Array(ResolveType(p.Arg0), null)), "_p" + unnamed++)); break;
                // Function-pointer parameter: `Ret (*name)(paramTypes)`.
                case C.ParamCallback p:
                {
                    var (name, type) = CallbackParameter(p.Arg0);
                    acc.Add(new(type, Tok(name)));
                    break;
                }
                case C.ParamFunction p: acc.Add(new(FnPtrType(p.Arg0, p.Arg3), Tok(p.Arg1))); break;
                case C.ParamFunctionNoArgs p: acc.Add(new(FnPtrType(p.Arg0, null), Tok(p.Arg1))); break;
                case C.ParamFunctionParen p: acc.Add(new(FnPtrType(p.Arg0, p.Arg5), Tok(p.Arg2))); break;
                case C.ParamFunctionParenNoArgs p: acc.Add(new(FnPtrType(p.Arg0, null), Tok(p.Arg2))); break;
                default: throw new IrUnsupportedException(TypeName(it.Content));
            }
        }
        CType ArrayRowParameter(Item element, Item dimensions)
        {
            var dims = TryConstDims(dimensions) ?? throw new IrUnsupportedException("array parameter inner dimensions must be constant");
            return new CType.Pointer(MakeArrayType(ResolveType(element), dims));
        }
        var pending = new Stack<Item>();
        pending.Push(paramList);
        while (pending.TryPop(out var parameter))
        {
            switch (parameter.Content)
            {
                case C.ParamsCons cons: pending.Push(cons.Arg2); pending.Push(cons.Arg0); break;
                case C.ParamsOne one: pending.Push(one.Arg0); break;
                case C.ParamsVararg variable: pending.Push(variable.Arg0); vararg = true; break;
                default: Walk(parameter); break;
            }
        }
        variadic = vararg;
        return acc;
    }

    /// <summary>Array-to-pointer decay for a parameter type (C99 §6.7.5.3p7).
    /// Only relevant when the type ARRIVES as an array — i.e. through an
    /// array-typedef alias; the explicit <c>T name[]</c> productions decay at
    /// their own case arms.</summary>
    private static CType DecayParam(CType t)
        => t switch
        {
            CType.Array a => new CType.Pointer(a.Element),
            CType.Func { IsFunctionType: true } f => f with { IsFunctionType = false },
            _ => t,
        };

    private static CType.Func FunctionTypedefType(FnSig sig) =>
        new(sig.Return, sig.Params.Select(p => p.Type).ToArray(), sig.Variadic) { IsFunctionType = true };

    private Symbol RegisterTypedefFunction(string name, CType.Func type, Item? initializer, Item source, bool isStatic = false)
    {
        if (initializer is not null) throw new IrUnsupportedException("function declaration cannot have an initializer: " + name);
        var sig = new FnSig(type.Return, name,
            type.Params.Select((t, i) => new ParamInfo(t, "_p" + i)).ToList(), type.Variadic, isStatic);
        var sym = DeclareFunc(sig, source.Position.Line >= SrcPos.SyntheticLineBase);
        ApplyFnMarkers(sym);
        BindFunctionOverride(sym, sig, source);
        if (!_fnDefSites.ContainsKey(name)) _protoOnlyFuncs[name] = sym;
        return sym;
    }

    private static CType PointerType(CType type) => type.Unqualified is CType.Func { IsFunctionType: true } f
        ? f with { IsFunctionType = false } : new CType.Pointer(type);

    // ---- enums -----------------------------------------------------------

    /// <summary>Register an enum definition. Enumerator values auto-increment from
    /// the previous (starting at 0), with an explicit <c>= expr</c> overriding (a
    /// constant integer expression). A TAGGED or TYPEDEF-named enum becomes a real
    /// C# enum: each enumerator is a <see cref="SymKind.EnumConst"/> typed AS the
    /// enum (so it renders <c>EnumName.Member</c> and decays to its underlying int
    /// only at C's plain-int contexts), and an <see cref="EnumTypeDef"/> is emitted.
    /// An ANONYMOUS, un-typedef'd enum has no C# name, so its enumerators stay plain
    /// int constants (named constants) rather than synthesizing a type. Returns the
    /// enum's <see cref="CType"/> — the <see cref="CType.Enum"/>, or
    /// <see cref="CType.Int"/> for the anonymous form — so a typedef caller can alias
    /// the name to it.</summary>
    private CType RegisterEnum(string? tag, Item? baseType, Item enumList, string? typedefName = null,
        bool packed = false, int modeBytes = 0)
    {
        var underlying = baseType is { } bt ? ResolveType(bt) : CType.Int;
        if (baseType is { } baseItem) { Gate(2023, "enum with a fixed underlying type", baseItem); }
        // The C# enum name: the tag, else the typedef alias; anonymous + un-typedef'd
        // ⇒ null ⇒ plain int constants.
        var enumName = tag is not null ? DeclareAggregateTag(tag)
            : typedefName is not null && StableAnonymousNames ? AnonymousTypedefName(enumList, typedefName) : typedefName;
        if (tag is not null) _taggedAggregates.Add(enumName!);
        CType.Enum? enumType = enumName is null ? null : new CType.Enum(enumName, underlying);
        var members = new List<EnumMember>();
        var symbols = new List<Symbol>();
        System.Int128 next = 0;
        System.Int128 minimum = 0, maximum = 0;
        var pending = new Stack<Item>();
        pending.Push(enumList);
        while (pending.TryPop(out var item))
        {
            switch (item.Content)
            {
                case C.EnumListCons c: pending.Push(c.Arg2); pending.Push(c.Arg0); break;
                case C.EnumListOne o: pending.Push(o.Arg0); break;
                case C.EnumListTrail t: pending.Push(t.Arg0); break;  // trailing `,` — no member
                case C.EnumItem e: Add(Tok(e.Arg0), null); break;
                case C.EnumItemInit e: Add(Tok(e.Arg0), e.Arg2); break;
                default: throw new IrUnsupportedException(TypeName(item.Content));
            }
        }
        void Add(string name, Item? valueItem)
        {
            if (valueItem is { } vi)
            {
                next = ConstEval128(RequireNoRuntimeIntrinsic(BuildExpr(vi), "non-constant enum initializer"))
                    ?? throw new IrUnsupportedException("non-constant enum initializer for " + name);
            }
            minimum = System.Int128.Min(minimum, next);
            maximum = System.Int128.Max(maximum, next);
            CType literalType = next >= int.MinValue && next <= int.MaxValue ? CType.Int
                : next >= 0 && next <= uint.MaxValue ? CType.UInt
                : next <= long.MaxValue ? CType.Long : CType.ULong;
            var storageType = enumType is null ? literalType : underlying;
            if (next < long.MinValue || next > ulong.MaxValue ||
                next > long.MaxValue && baseType is not null
                    && storageType.Unqualified is not CType.Prim { Integer: true, Signed: false, Bytes: 8 })
                throw new IrUnsupportedException("out-of-range enum initializer for " + name);
            var bits = unchecked((long)next);
            var symbol = new Symbol
            {
                Name = name, Kind = SymKind.EnumConst,
                Type = enumType is null ? storageType
                    : next > long.MaxValue && baseType is null ? enumType with { Underlying = CType.ULong } : enumType,
                ConstValue = bits, IsGlobal = true,
            };
            _symbols.Declare(symbol);
            symbols.Add(symbol);
            if (enumType is not null) { members.Add(new EnumMember(name, bits)); }
            next++;
        }
        if (baseType is null && (packed || modeBytes != 0 || minimum < int.MinValue || maximum > int.MaxValue))
        {
            if (minimum < 0 && maximum > long.MaxValue)
                throw new IrUnsupportedException("enum values require more than 64 bits");
            underlying = EnumStorage(minimum, maximum, packed, modeBytes);
            if (enumType is not null) enumType = enumType with { Underlying = underlying };
        }
        if (enumType is not null)
        {
            if (baseType is null)
                enumType = enumType with { BitFieldSigned = minimum < 0 };
            if (tag is not null) { _enumTypes[enumName!] = enumType; }
            var duplicate = members.FindIndex(member => member.Name == tag || member.Name == enumName);
            if (duplicate >= 0)
                members[duplicate] = members[duplicate] with
                {
                    TargetName = OwnTypeMemberName(members[duplicate].Name, members.Select(member => member.Name)),
                };
            if (Enums.All(e => e.Name != enumName)) { Enums.Add(new EnumTypeDef(enumName!, underlying, members)); }
            foreach (var symbol in symbols) symbol.Type = enumType;
        }
        if (_symbols.AtFileScope)
            foreach (var symbol in symbols)
                EnumConstants.Add((symbol.Name, enumType is null ? symbol.Type : underlying, symbol.ConstValue));
        return (CType?)enumType ?? underlying;
    }

    private static CType EnumStorage(System.Int128 minimum, System.Int128 maximum, bool packed, int modeBytes)
    {
        var bytes = minimum >= 0
            ? maximum <= byte.MaxValue ? 1 : maximum <= ushort.MaxValue ? 2 : maximum <= uint.MaxValue ? 4 : 8
            : minimum >= sbyte.MinValue && maximum <= sbyte.MaxValue ? 1
            : minimum >= short.MinValue && maximum <= short.MaxValue ? 2
            : minimum >= int.MinValue && maximum <= int.MaxValue ? 4 : 8;
        if (modeBytes != 0 && bytes > modeBytes)
            throw new IrUnsupportedException("enum value does not fit the requested GNU mode");
        bytes = modeBytes != 0 ? modeBytes : packed ? bytes : Math.Max(4, bytes);
        return (bytes, minimum < 0) switch
        {
            (1, true) => CType.SChar, (1, false) => CType.UChar,
            (2, true) => CType.Short, (2, false) => CType.UShort,
            (4, true) => CType.Int, (4, false) => CType.UInt,
            (8, true) => CType.Long, _ => CType.ULong,
        };
    }

    private static System.Int128 EnumConstantValue(Symbol symbol, CType type)
    {
        var storage = type.Unqualified is CType.Enum enumeration ? enumeration.Underlying : type;
        return storage.Unqualified is CType.Prim { Integer: true, Signed: false, Bytes: 8 }
            ? unchecked((ulong)symbol.ConstValue) : (System.Int128)symbol.ConstValue;
    }

    /// <summary>The constant byte size of a type — the layout model for a user
    /// aggregate (so the size is exact for an array bound), else the type's own
    /// <see cref="CType.SizeOf"/>.</summary>
    internal long? SizeOfConst(CType t) => t.Unqualified switch
    {
        CType.Named n when n.IsExternal || _structFields.ContainsKey(n.Name) => Layout(t).Size,
        CType.Optional or CType.ErrorUnion => Layout(t).Size,
        CType.Tuple { Elements.Count: 2 } => Layout(t).Size,
        CType.Array array => array.RuntimeCount is null ? SizeOfConst(array.Element) * array.StorageCount : null,
        _ => t.SizeOf,
    };

    // ---- compile-time C-ABI layout (for offsetof / sizeof folding) --------
    // The .NET blittable layout dotcc emits (sequential structs, explicit unions,
    // natural alignment on this LP64 target) matches the C ABI for the types it
    // models, so size/offset can be computed at compile time — which an array bound
    // like `char padding[offsetof(T, m)]` requires (Lua's alignment-union trick).

    /// <summary>The ABI alignment (in bytes) of a type — the comptime value of Zig's
    /// <c>@alignOf(T)</c> (Milestone T, part 4). A pure compile-time constant on this LP64 target, so
    /// the Zig front-end folds it straight to a literal; surfaced here because <see cref="Layout"/> is
    /// private and the layout model (natural alignment, struct = max field alignment) lives in this
    /// type.</summary>
    internal int AlignOfConst(CType t) => Math.Max(Layout(t).Align, NamedAlignment(t));

    private static int NamedAlignment(CType type) => type.Unqualified switch
    {
        CType.Named => type.AlignmentOverride,
        CType.Array array => NamedAlignment(array.Element),
        _ => 0,
    };

    // ---- structs / unions ------------------------------------------------

    /// <summary>Define a struct/union. <paramref name="tag"/> is the C tag (null
    /// for an anonymous <c>typedef struct {…} Alias</c>); <paramref name="alias"/>
    /// the typedef name if any. Emits a C# struct under a canonical name, records
    /// its fields for member-type resolution, and maps the typedef alias to it.</summary>
    private void BuildStructDef(string? tag, Item memberList, string? alias, bool isUnion, int alignment = 0, int pack = 0, int? pragmaPack = null, bool tagged = true)
    {
        var canonical = tag ?? alias ?? throw new IrUnsupportedException("struct with neither tag nor typedef name");
        RejectExternalDefinition(canonical);
        canonical = tagged && tag is not null ? DeclareAggregateTag(canonical) : AggregateName(canonical);
        if (tagged) _taggedAggregates.Add(canonical);
        if (_emittedTypes.Add(canonical))
        {
            // Shared headers can repeat this named definition in later source
            // units. Build its nested types and promotion routes only once:
            // rebuilding would route later member accesses through fresh hidden
            // fields absent from the already-emitted canonical definition.
            _structPacks[canonical] = pack;
            var fields = BuildStructFields(memberList, canonical, pragmaPack);
            _structFields[canonical] = fields;
            _structIsUnion[canonical] = isUnion;
            _structAlignments[canonical] = alignment;
            _structPacks[canonical] = pack;
            Types.Add(new StructTypeDef(canonical, fields, isUnion, Alignment: alignment, Pack: pack));
        }
        // `struct Tag` and the typedef alias both resolve to the canonical type.
        if (alias is not null) { _typedefs[UserTypedefName(alias)] = new CType.Named(canonical); }
    }

    // ---- shared aggregate API for a second frontend (Zig) -----------------
    // The struct/enum field tables (_structFields / _structIsUnion / _enumTypes) are
    // private to the C build, but the registries they feed (Types / Enums) and the
    // layout/field-type model are frontend-neutral. These `internal` shims let the Zig
    // frontend register the SAME def records and resolve field types through the SAME
    // tables — no duplication, no behavior change for C, AOT-clean. The first shared-code
    // addition since the IFrontend seam (Zig Milestone D); see ZigLowering.

    /// <summary>Register a Zig struct/union under <paramref name="name"/>: add it to the
    /// emitted <see cref="Types"/> list AND the field/union layout tables so member access
    /// and <c>sizeof</c>/<c>offsetof</c> resolve through the same compile-time model the C
    /// frontend uses. Idempotent on the name — a second registration of the SAME shape is ignored,
    /// but one that would silently REDEFINE an existing aggregate (same name, different fields or
    /// union-ness) throws: the emitted C# has one type per name, so the second definition would be
    /// dropped and every use of it would read the first one's layout. Two Zig modules each declaring
    /// <c>struct Options {…}</c> is the way to hit this (a container type is registered under its plain
    /// source name — module-qualified naming is the real fix, see docs/plans/deferred.md); a loud error
    /// beats a silent miscompile.</summary>
    private readonly HashSet<string> _zigAggregateRegistrations = new(StringComparer.Ordinal);

    internal void RegisterStructType(string name, List<StructField> fields, bool isUnion, AggregateLayout layout = AggregateLayout.Default)
    {
        if (_structFields.ContainsKey(name)
            && (!_zigAggregateRegistrations.Contains(name) || Types.Any(t => t.Name == name && t.Layout != layout)))
            throw new IrUnsupportedException("conflicting Zig/C source storage origins or aggregate layouts for '" + name + "'");
        _zigAggregateRegistrations.Add(name);
        if (_structFields.TryGetValue(name, out var already)
            && (isUnion != _structIsUnion[name] || !already.SequenceEqual(fields)))
        {
            throw new IrUnsupportedException(
                $"two different aggregates are both named '{name}' — the emitted C# can only carry one, so the "
                + "second definition would be silently dropped (Zig: two modules declaring a same-named "
                + "struct/union; module-qualified type naming is the fix)");
        }
        if (_emittedTypes.Add(name))
        {
            _structFields[name] = fields;
            _structIsUnion[name] = isUnion;
            if (layout == AggregateLayout.Packed) { _packedStructs.Add(name); }
            Types.Add(new StructTypeDef(name, fields, isUnion, layout));
        }
    }

    /// <summary>Register a Zig enum under <paramref name="name"/> with the given underlying
    /// integer type and members, mapping the name to its <see cref="CType.Enum"/> (so the
    /// name resolves as a real enum type) and emitting an <see cref="EnumTypeDef"/>. Returns
    /// the <see cref="CType.Enum"/>. Idempotent on the name.</summary>
    internal CType.Enum RegisterEnumType(string name, CType underlying, List<EnumMember> members, bool nonExhaustive = false)
    {
        var enumType = new CType.Enum(name, underlying);
        _enumTypes[name] = enumType;
        if (Enums.All(e => e.Name != name)) { Enums.Add(new EnumTypeDef(name, underlying, members) { IsNonExhaustive = nonExhaustive }); }
        return enumType;
    }

    /// <summary>The full declared field list of the registered struct/union
    /// <paramref name="name"/> (in declaration order), or <c>null</c> when no aggregate is
    /// registered under that name. Lets the Zig frontend enumerate a struct's fields to
    /// materialize defaults for any omitted from a <c>.{…}</c> literal.</summary>
    internal IReadOnlyList<StructField>? StructFieldsOf(string name) =>
        _structFields.TryGetValue(name, out var fields) ? fields : null;

    /// <summary>The declared type of <paramref name="field"/> on the struct/union that
    /// <paramref name="structType"/> names (pointer levels peeled, mirroring
    /// <see cref="MemberType"/>), or <c>null</c> when the type isn't a registered aggregate
    /// or has no such field — so the Zig frontend can raise a precise diagnostic rather than
    /// silently defaulting to <see cref="CType.Int"/> as the C member access does.</summary>
    internal CType? StructFieldType(CType structType, string field)
    {
        var t = structType.Unqualified;
        while (t is CType.Pointer p) { t = p.Pointee.Unqualified; }
        if (t is CType.Named n && _structFields.TryGetValue(n.Name, out var fields))
        {
            foreach (var f in fields) { if (f.Name == field) { return f.Type; } }
        }
        return null;
    }

    /// <summary>Promoted (anonymous-aggregate) field map: per owning struct/union,
    /// each promoted inner field name → (the hidden container field, the nested
    /// aggregate's type name). A C11 anonymous <c>struct {…};</c> / <c>union {…};</c>
    /// member lifts its fields into the parent — dotcc keeps them in a generated
    /// nested type and rewrites <c>v.i</c> to <c>v.hidden.i</c> at access time.</summary>
    private readonly Dictionary<string, Dictionary<string, (string Hidden, string Nested)>> _promoted = new(StringComparer.Ordinal);

    /// <summary>Parse a struct/union member list into <see cref="StructField"/>s for
    /// the <paramref name="owner"/> aggregate. Scalar/pointer, array (incl.
    /// multi-dim / flexible / non-primitive), bit-field, and C11 anonymous
    /// struct/union members are supported.</summary>
    private List<StructField> BuildStructFields(Item memberList, string owner, int? pragmaPack = null)
    {
        var fields = new List<StructField>();
        StructField AlignedField(Item specifier, Item name, CType fieldType, bool flexible = false) =>
            new(Tok(name), fieldType, IsFlexibleArray: flexible, Alignment: DeclarationAlignment(specifier, fieldType));
        void Member(Item m)
        {
            if (SourcePacking.Of(m) != (pragmaPack ?? _structPacks.GetValueOrDefault(owner)))
                throw new IrUnsupportedException("#pragma pack changes between members of one aggregate are not supported");
            switch (m.Content)
            {
                case C.AnonymousTypedefMember am: AddExistingAnonymousMember(ResolveTypeName(Tok(am.Arg0)), owner, fields); break;
                case C.AnonymousStructTagMember am: AddExistingAnonymousMember(ReferenceAggregate(am.Arg1, false), owner, fields); break;
                case C.AnonymousUnionTagMember am: AddExistingAnonymousMember(ReferenceAggregate(am.Arg1, true), owner, fields); break;
                case C.AnonymousTypedMember am:
                    Gate(2011, "anonymous struct/union member", m);
                    AddExistingAnonymousMember(ResolveType(am.Arg0), owner, fields);
                    break;
                case C.MemberStaticAssert assertion:
                    Gate(2011, "_Static_assert", m);
                    CheckStaticAssert(assertion.Arg2, assertion.Arg4, SrcPos.From(m));
                    break;
                case C.MemberStaticAssertNoMsg assertion:
                    if (_gate?.GnuExtensions != true) Gate(2023, "_Static_assert with no message", m);
                    CheckStaticAssert(assertion.Arg2, null, SrcPos.From(m));
                    break;
                case C.StructAttributedMember sm:
                {
                    var alignment = GnuObjectAlignment(sm.Arg0);
                    var start = fields.Count;
                    Member(sm.Arg1);
                    for (var index = start; index < fields.Count; index++)
                        fields[index] = fields[index] with { Alignment = Math.Max(fields[index].Alignment, alignment) };
                    break;
                }
                case C.StructMemberList sm:
                {
                    HashSet<string>? packed = null;
                    WalkDeclList(sm.Arg0, sm.Arg1, (name, _, type) => fields.Add(new StructField(name, type,
                        IsFlexibleArray: type is CType.Array { Count: 0 }, Alignment: DeclarationAlignment(sm.Arg0, type))
                        { IsPacked = packed?.Contains(name) == true }), aggregateMembers: true,
                        registerPacked: name => (packed ??= new(StringComparer.Ordinal)).Add(name));
                    break;
                }
                // C11 anonymous struct/union member — its fields are promoted into
                // the parent. Held in a generated nested aggregate + a hidden field;
                // each inner name is recorded so `parent.inner` routes through it.
                case C.AnonStructMember am: Gate(2011, "anonymous struct/union member", m); AddAnonMember(am.Arg3, owner, fields, isUnion: false, SourcePacking.Of(m)); break;
                case C.AnonUnionMember am: Gate(2011, "anonymous struct/union member", m); AddAnonMember(am.Arg3, owner, fields, isUnion: true, SourcePacking.Of(m)); break;
                case C.AttributedAnonStructMember am:
                    Gate(2011, "anonymous struct/union member", m);
                    AddAnonMember(am.Arg4, owner, fields, isUnion: false, SourcePacking.Of(m), am.Arg1);
                    break;
                case C.AttributedAnonUnionMember am:
                    Gate(2011, "anonymous struct/union member", m);
                    AddAnonMember(am.Arg4, owner, fields, isUnion: true, SourcePacking.Of(m), am.Arg1);
                    break;
                // A NAMED member of a nested aggregate type — `struct {…} m;` /
                // `struct Tag {…} m;` (and union forms). Define the (tagged or
                // synthesized) type, then add `m` of that type — no promotion.
                case C.NamedNestedStruct nm: AddNamedNested(null, nm.Arg3, Tok(nm.Arg5), fields, isUnion: false, pack: SourcePacking.Of(m)); break;
                case C.NamedNestedUnion nm: AddNamedNested(null, nm.Arg3, Tok(nm.Arg5), fields, isUnion: true, pack: SourcePacking.Of(m)); break;
                case C.NamedNestedTaggedStruct nm: AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg6), fields, isUnion: false, pack: SourcePacking.Of(m)); break;
                case C.NamedNestedTaggedUnion nm: AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg6), fields, isUnion: true, pack: SourcePacking.Of(m)); break;
                case C.PointerNestedStruct nm: AddNamedNested(null, nm.Arg3, Tok(nm.Arg6), fields, isUnion: false, pointer: true, pack: SourcePacking.Of(m)); break;
                case C.PointerNestedUnion nm: AddNamedNested(null, nm.Arg3, Tok(nm.Arg6), fields, isUnion: true, pointer: true, pack: SourcePacking.Of(m)); break;
                case C.PointerNestedTaggedStruct nm: AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg7), fields, isUnion: false, pointer: true, pack: SourcePacking.Of(m)); break;
                case C.PointerNestedTaggedUnion nm: AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg7), fields, isUnion: true, pointer: true, pack: SourcePacking.Of(m)); break;
                case C.ArrayNestedStruct nm: AddNamedNested(null, nm.Arg3, Tok(nm.Arg5), fields, isUnion: false, dimensions: nm.Arg6, pack: SourcePacking.Of(m)); break;
                case C.ArrayNestedUnion nm: AddNamedNested(null, nm.Arg3, Tok(nm.Arg5), fields, isUnion: true, dimensions: nm.Arg6, pack: SourcePacking.Of(m)); break;
                case C.ArrayNestedTaggedStruct nm: AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg6), fields, isUnion: false, dimensions: nm.Arg7, pack: SourcePacking.Of(m)); break;
                case C.ArrayNestedTaggedUnion nm: AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg6), fields, isUnion: true, dimensions: nm.Arg7, pack: SourcePacking.Of(m)); break;
                case C.FlexArrayNestedStruct nm: Gate(1999, "flexible array member", m); AddNamedNested(null, nm.Arg3, Tok(nm.Arg5), fields, isUnion: false, flexible: true, pack: SourcePacking.Of(m)); break;
                case C.FlexArrayNestedUnion nm: Gate(1999, "flexible array member", m); AddNamedNested(null, nm.Arg3, Tok(nm.Arg5), fields, isUnion: true, flexible: true, pack: SourcePacking.Of(m)); break;
                case C.FlexArrayNestedTaggedStruct nm: Gate(1999, "flexible array member", m); AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg6), fields, isUnion: false, flexible: true, pack: SourcePacking.Of(m)); break;
                case C.FlexArrayNestedTaggedUnion nm: Gate(1999, "flexible array member", m); AddNamedNested(Tok(nm.Arg1), nm.Arg4, Tok(nm.Arg6), fields, isUnion: true, flexible: true, pack: SourcePacking.Of(m)); break;
                // `T name[N]…;` — a fixed-size array member (codegen: a `fixed`
                // buffer for a primitive element, an [InlineArray] wrapper for a
                // non-primitive one). Multi-dimensional bounds give a nested array
                // type so `s.m[i][j]` strides; bounds must be constant expressions.
                case C.StructPtrToArrMember sm:
                {
                    var dims = TryConstDims(sm.Arg5) ?? throw new IrUnsupportedException("non-constant pointer-to-array member bound");
                    var (name, quals) = QualifiedCallbackName(sm.Arg3);
                    if (name.Content is not C.FnPtrScalarName scalar)
                        throw new IrUnsupportedException("pointer-to-array member requires a scalar name");
                    fields.Add(AlignedField(sm.Arg0, scalar.Arg0,
                        new CType.Pointer(MakeArrayType(ResolveType(sm.Arg0), dims)).WithQuals(quals)));
                    break;
                }
                case C.StructArrMember sm:
                {
                    var bounds = sm.Arg2;
                    var alignment = 0;
                    while (bounds.Content is C.ArrDimsGnuAttributes attributed)
                    {
                        alignment = Math.Max(alignment, GnuObjectAlignment(attributed.Arg1));
                        bounds = attributed.Arg0;
                    }
                    var dims = TryConstDims(bounds) ?? throw new IrUnsupportedException("non-constant struct array bound");
                    var field = AlignedField(sm.Arg0, sm.Arg1, MakeArrayType(ResolveType(sm.Arg0), dims));
                    fields.Add(field with { Alignment = Math.Max(field.Alignment, alignment) });
                    break;
                }
                // C99 flexible array member: contributes alignment but no element
                // storage. The backend exposes its over-allocated tail by pointer.
                case C.StructFlexArrMember sm:
                    Gate(1999, "flexible array member", m);
                    fields.Add(AlignedField(sm.Arg0, sm.Arg1, new CType.Array(ResolveType(sm.Arg0), 0), flexible: true));
                    break;
                case C.StructFlexArrayRowsMember sm:
                {
                    Gate(1999, "flexible array member", m);
                    var dimensions = TryConstDims(sm.Arg4) ?? throw new IrUnsupportedException("non-constant flexible array row extent");
                    var row = MakeArrayType(ResolveType(sm.Arg0), dimensions);
                    fields.Add(AlignedField(sm.Arg0, sm.Arg1, new CType.Array(row, 0), flexible: true));
                    break;
                }
                case C.StructAttributedFlexArrMember sm:
                {
                    Gate(1999, "flexible array member", m);
                    var field = AlignedField(sm.Arg0, sm.Arg1, new CType.Array(ResolveType(sm.Arg0), 0), flexible: true);
                    var attributes = ReadGnuObjectAttributes(sm.Arg4, allowSection: false);
                    fields.Add(field with { Alignment = Math.Max(field.Alignment, attributes.Alignment) });
                    break;
                }
                // `Ret (*name)(params);` — a function-pointer member. Same
                // FnPtrType lowering as the typedef/param fn-ptr forms (codegen
                // emits a `delegate*` field).
                case C.StructFnPtrFormatMember sm:
                    ValidateGnuFormatAttribute(sm.Arg1);
                    fields.Add(BuildCallbackMember(sm.Arg0));
                    break;
                case C.StructFnPtrMember sm:
                    fields.Add(BuildCallbackMember(sm.Arg0));
                    break;
                case C.StructFnPtrReturningFnPtr sm:
                    fields.Add(AlignedField(sm.Arg0, sm.Arg5, FnPtrType(FnPtrType(sm.Arg0, sm.Arg12), sm.Arg8)));
                    break;
                case C.StructFnPtrReturningFnPtrNoReturnArgs sm:
                    fields.Add(AlignedField(sm.Arg0, sm.Arg5, FnPtrType(FnPtrType(sm.Arg0, null), sm.Arg8)));
                    break;
                case C.StructFnPtrReturningFnPtrNoArgs sm:
                    fields.Add(AlignedField(sm.Arg0, sm.Arg5, FnPtrType(FnPtrType(sm.Arg0, sm.Arg11), null)));
                    break;
                case C.StructFnPtrReturningFnPtrEmpty sm:
                    fields.Add(AlignedField(sm.Arg0, sm.Arg5, FnPtrType(FnPtrType(sm.Arg0, null), null)));
                    break;
                case C.StructBitFieldList sm:
                {
                    var type = ResolveType(sm.Arg0);
                    void AddBitFields(Item item)
                    {
                        switch (item.Content)
                        {
                            case C.BitFieldListOne one: AddBitFields(one.Arg0); break;
                            case C.BitFieldListCons cons: AddBitFields(cons.Arg0); AddBitFields(cons.Arg2); break;
                            case C.BitFieldNamed named:
                                AddBitField(Tok(named.Arg0), named.Arg2);
                                break;
                            case C.BitFieldAnonymous anonymous:
                                AddBitField("", anonymous.Arg1);
                                break;
                            default: throw new IrUnsupportedException(TypeName(item.Content));
                        }
                    }
                    void AddBitField(string name, Item width)
                    {
                        var value = ConstEval(BuildExpr(width)) ?? throw new IrUnsupportedException("non-constant bit-field width");
                        fields.Add(new StructField(name, type, (int)value));
                    }
                    AddBitFields(sm.Arg1);
                    break;
                }
                default: throw new IrUnsupportedException(TypeName(m.Content));
            }
        }
        // The grammar represents a flat field list as a deep MembersCons tree.
        // Keep its traversal off the call stack; Member itself has a large frame
        // and ordinary Valkey headers already contain hundreds of fields.
        var pendingMembers = new Stack<Item>();
        pendingMembers.Push(memberList);
        while (pendingMembers.TryPop(out var member))
        {
            switch (member.Content)
            {
                case C.MembersCons cons:
                    pendingMembers.Push(cons.Arg1);
                    pendingMembers.Push(cons.Arg0);
                    break;
                case C.MembersEmpty:
                    break;
                case C.MembersConsWithSemicolons cons:
                    pendingMembers.Push(cons.Arg2);
                    pendingMembers.Push(cons.Arg0);
                    break;
                default:
                    Member(member);
                    break;
            }
        }
        if (_promoted.TryGetValue(owner, out var promotedMembers))
            foreach (var field in fields)
                if (!field.IsAnonymousAggregate && promotedMembers.ContainsKey(field.Name))
                    throw new IrUnsupportedException("ambiguous anonymous member: " + field.Name);
        var sourceOwner = GeneratedAggregateOrigins.GetValueOrDefault(owner, owner);
        var duplicate = fields.FindIndex(field => field.Name == owner || field.Name == sourceOwner);
        if (duplicate >= 0)
            fields[duplicate] = fields[duplicate] with
            {
                TargetName = OwnTypeMemberName(fields[duplicate].Name, fields.Select(field => field.Name)),
            };
        foreach (var field in fields) RequireCompleteObject(field.Type, "member '" + owner + "." + field.Name + "'");
        return fields;
    }

    private static string OwnTypeMemberName(string member, IEnumerable<string> siblings)
    {
        var used = new HashSet<string>(siblings, StringComparer.Ordinal);
        var name = "__dotcc_member_" + member;
        while (used.Contains(name)) name += "_";
        return name;
    }

    /// <summary>Add a C11 anonymous struct/union member: build it as a generated
    /// nested aggregate type, add a hidden container field to the parent, and record
    /// each inner field as promoted (so <c>parent.inner</c> rewrites to
    /// <c>parent.hidden.inner</c> at access time, keeping the union's overlap /
    /// the struct's sequential layout).</summary>
    private void AddAnonMember(Item innerMemberList, string owner, List<StructField> parentFields, bool isUnion,
        int pragmaPack, Item? attributes = null)
    {
        var nested = AnonymousAggregateName(innerMemberList, isUnion);
        var alignment = attributes is null ? 0 : GnuAggregateAlignment(attributes);
        var pack = attributes is null ? pragmaPack : GnuAggregatePack(attributes, innerMemberList);
        BuildStructDef(nested, innerMemberList, null, isUnion, alignment, pack, pragmaPack, tagged: false);
        AddExistingAnonymousMember(new CType.Named(nested), owner, parentFields);
    }

    private void AddExistingAnonymousMember(CType type, string owner, List<StructField> parentFields)
    {
        if (type.Unqualified is not CType.Named named || !_structFields.TryGetValue(named.Name, out var innerFields))
            throw new IrUnsupportedException("anonymous member requires a complete struct or union type");
        var nested = named.Name;
        var hidden = "__anon_" + nested;
        parentFields.Add(new StructField(hidden, type, IsAnonymousAggregate: true));
        if (!_promoted.TryGetValue(owner, out var pm)) _promoted[owner] = pm = new(StringComparer.Ordinal);
        void Promote(string field)
        {
            if (field.Length == 0) return; // unnamed bitfield padding
            if (!pm.TryAdd(field, (hidden, nested)))
                throw new IrUnsupportedException("ambiguous anonymous member: " + field);
        }
        foreach (var f in innerFields)
            if (!f.IsAnonymousAggregate) Promote(f.Name);
        if (_promoted.TryGetValue(nested, out var innerPromoted))
            foreach (var name in innerPromoted.Keys) Promote(name);
    }

    /// <summary>Add a NAMED member of a nested aggregate type (<c>struct {…} m;</c>
    /// or a tagged <c>struct Tag {…} m;</c>, and union forms). Defines the nested
    /// type (under its tag, or a synthesized name) and adds <paramref name="member"/>
    /// of that type — unlike an anonymous member, the fields are NOT promoted.</summary>
    private void AddNamedNested(string? tag, Item innerMemberList, string member, List<StructField> parentFields, bool isUnion, bool pointer = false, Item? dimensions = null, bool flexible = false, int pack = 0)
    {
        var typeName = tag is null ? AnonymousAggregateName(innerMemberList, isUnion) : DeclareAggregateTag(tag);
        if (tag is not null) _taggedAggregates.Add(typeName);
        if (_emittedTypes.Add(typeName))
        {
            _structPacks[typeName] = pack;
            var inner = BuildStructFields(innerMemberList, typeName);
            _structFields[typeName] = inner;
            _structIsUnion[typeName] = isUnion;
            _structPacks[typeName] = pack;
            Types.Add(new StructTypeDef(typeName, inner, isUnion, Pack: pack));
        }
        CType memberType = new CType.Named(typeName);
        if (flexible) memberType = new CType.Array(memberType, 0);
        if (dimensions is { } dims)
            memberType = MakeArrayType(memberType, TryConstDims(dims) ?? throw new IrUnsupportedException("non-constant nested aggregate array bound"));
        parentFields.Add(new StructField(member, pointer ? new CType.Pointer(memberType) : memberType, IsFlexibleArray: flexible));
    }

    /// <summary>The CType of <paramref name="field"/> read off the struct/union
    /// that <paramref name="baseExpr"/>'s type names (pointer levels peeled), or
    /// <see cref="CType.Int"/> when unknown (e.g. an as-yet-unregistered struct).</summary>
    private CType MemberType(CExpr baseExpr, string field, bool arrow)
    {
        if (StructCanonical(MemberOwnerType(baseExpr.Type, arrow)) is { } external && _externalTypes.ContainsKey(external))
            throw new IrUnsupportedException("member access requires a C member definition; externalTypes supplies no members: " + external + "." + field);
        if (StructCanonical(MemberOwnerType(baseExpr.Type, arrow)) is { } name
            && _structFields.TryGetValue(name, out var fields))
        {
            var owner = MemberOwnerType(baseExpr.Type, arrow);
            if (arrow && owner.Unqualified is CType.Pointer pointer) owner = pointer.Pointee;
            foreach (var f in fields)
                if (f.Name == field) return f.Type.WithQuals(owner.Quals & (TypeQual.Const | TypeQual.Volatile));
        }
        return CType.Int;
    }

    /// <summary>Build a function-pointer type <c>Ret (*)(params)</c> →
    /// <see cref="CType.Func"/> (codegen lowers it to <c>delegate*&lt;params, Ret&gt;</c>).
    /// A lone <c>void</c> parameter list means no parameters.</summary>
    private CType.Func FnPtrType(Item retItem, Item? paramListItem)
        => FnPtrType(ResolveType(retItem), paramListItem);

    private CType.Func FnPtrType(CType ret, Item? paramListItem)
    {
        var ptypes = new List<CType>();
        var variadic = false;
        if (paramListItem is { } pl)
        {
            var ps = BuildParams(pl, out variadic);
            if (!(ps.Count == 1 && ps[0].Type is CType.VoidType))
            {
                foreach (var p in ps) { ptypes.Add(p.Type); }
            }
        }
        return new CType.Func(ret, ptypes, variadic);
    }

    // ---- types -----------------------------------------------------------

    private CType ResolveType(Item it) => it.Content switch
    {
        C.TypeStoragePre t => ResolveType(t.Arg1),
        C.TypeStoragePost t => ResolveType(t.Arg0),
        C.TypeFromSpec t => ResolveSpecs(CollectSpecs(t.Arg0), SrcPos.From(it)),
        C.TypePtr t => PointerType(ResolveType(t.Arg0)),
        C.TypeGnuAttributes t => ResolveGnuAttributedType(t.Arg0, t.Arg1),
        // `int * const p` — the POINTER is const (can't repoint); the pointee is
        // unchanged. Flag the Pointer so `p = q` trips the const check while
        // `*p = v` (pointee write) does not. `* volatile` / `* restrict` have no
        // C# model, so they stay plain pointers (dropped).
        C.TypePtrQualConst t => PointerType(ResolveType(t.Arg0)).WithQuals(TypeQual.Const),
        C.TypePtrQualVolatile t => PointerType(ResolveType(t.Arg0)),
        // `const T` / `T const` — leading or trailing const qualifier. Carries the
        // flag on the type; drives the const-correctness check.
        C.TypeConstPre t => ResolveType(t.Arg1).WithQuals(TypeQual.Const),
        C.TypeConstPost t => ResolveType(t.Arg0).WithQuals(TypeQual.Const),
        // `volatile T` / `T volatile` — leading or trailing qualifier prefix. Carry
        // the flag; codegen fences reads/writes of a volatile scalar lvalue
        // (Volatile.Read/Write).
        C.TypeVolatile t => ResolveType(t.Arg1).WithQuals(TypeQual.Volatile),
        C.TypeVolatilePost t => ResolveType(t.Arg0).WithQuals(TypeQual.Volatile),
        // `_Atomic T` / `_Atomic(T)` (C11). Codegen lowers reads/writes of an atomic
        // scalar lvalue to seq-cst Atomic.Load/Store/*Fetch (Interlocked-backed).
        C.TypeAtomic t => AtomicType(ResolveType(t.Arg1), it),
        C.TypeAtomicParen t => AtomicType(ResolveType(t.Arg2), it),
        // `_Alignas(Type) T` / `_Alignas(constexpr) T` (C11 §6.7.5) — the
        // specifier validates the requested alignment. Declaration binders retain
        // it on fields/symbols for shared layout and aligned storage emission.
        C.TypeAlignasType t => AlignasType(t.Arg2, t.Arg4, it),
        C.TypeAlignasExpr t => AlignasExpr(t.Arg2, t.Arg4, it),
        C.TypeAlignasTypePost t => AlignasType(t.Arg3, t.Arg0, it),
        C.TypeAlignasExprPost t => AlignasExpr(t.Arg3, t.Arg0, it),
        C.TypePtrQualRestrict t => PointerType(ResolveType(t.Arg0)),
        C.TypeName t => ResolveTypeName(Tok(t.Arg0)),
        // `enum Tag` as a type — the registered real C# enum, or plain int if the
        // tag is unknown (forward/opaque) or names an anonymous int-constant enum.
        C.TypeEnum te => ResolveEnumTag(Tok(te.Arg1)),
        C.TypeTaggedEnum t => RegisterEnum(Tok(t.Arg1), null, t.Arg3),
        C.TypeAnonymousEnum t => RegisterEnum(null, null, t.Arg2),
        // `struct Tag` / `union Tag` as a type — the canonical C# struct name.
        C.TypeStruct t => ReferenceAggregate(t.Arg1, isUnion: false),
        C.TypeUnion t => ReferenceAggregate(t.Arg1, isUnion: true),
        C.TypeTaggedStruct t => ResolveTaggedAggregate(Tok(t.Arg1), t.Arg4, isUnion: false, SourcePacking.Of(it)),
        C.TypeTaggedUnion t => ResolveTaggedAggregate(Tok(t.Arg1), t.Arg4, isUnion: true, SourcePacking.Of(it)),
        // Inline anonymous aggregate used as a type — `union { int i; float f; } u;`
        // (a NAMED member/var of an unnamed aggregate). Synthesize a struct name.
        C.TypeAnonStruct t => ResolveAnonAggregate(it, t.Arg3, isUnion: false),
        C.TypeAnonUnion t => ResolveAnonAggregate(it, t.Arg3, isUnion: true),
        // `TypeSpecList TYPE_NAME` — a function-specifier run (inline / _Noreturn)
        // immediately preceding a typedef-name: `static inline Cell *bump(…)`,
        // Lua's `l_sinline Table *gettable(…)`. The run contributes only its
        // function-specifier facts, recorded for the enclosing function symbol:
        // `inline` (→ [MethodImpl(AggressiveInlining)]) and `_Noreturn` (gated C11,
        // → [DoesNotReturn]). The TYPE_NAME is the whole base type.
        C.TypeSpecThenName t => SpecsThenName(t, it),
        C.TypeAttributedSpecifierName t => AttributedSpecifierType(t.Arg0, ResolveTypeName(Tok(t.Arg1)), it),
        C.TypeAttributedSpecifierStruct t => AttributedSpecifierType(t.Arg0, ReferenceAggregate(t.Arg2, false), it),
        C.TypeAttributedSpecifierUnion t => AttributedSpecifierType(t.Arg0, ReferenceAggregate(t.Arg2, true), it),
        C.TypeAttributedSpecifierEnum t => AttributedSpecifierType(t.Arg0, ResolveEnumTag(Tok(t.Arg2)), it),
        C.TypeAttributedSpecifierRun t => AttributedSpecifierRun(t.Arg0, t.Arg1, it),
        C.TypeSpecThenStruct t => SpecsThenType(t.Arg0, ReferenceAggregate(t.Arg2, false), it),
        C.TypeSpecThenUnion t => SpecsThenType(t.Arg0, ReferenceAggregate(t.Arg2, true), it),
        C.TypeSpecThenEnum t => SpecsThenType(t.Arg0, ResolveEnumTag(Tok(t.Arg2)), it),
        // C23 `typeof(expr)` / `typeof(type)` — the expr form reads the operand's
        // synthesized CType (qualifiers dropped, as `typeof_unqual` does); the type
        // form unwraps to that type. The expr isn't evaluated (only its type taken).
        C.TypeofExpr t => TypeofResult(t.Arg0, TypeofOperand(BuildExpr(t.Arg2))),
        C.TypeofType t => TypeofResult(t.Arg0, ResolveType(t.Arg2)),
        C.TypeofArrayType t => TypeofResult(t.Arg0, MakeArrayType(ResolveType(t.Arg2),
            TryConstDims(t.Arg3) ?? throw new IrUnsupportedException("typeof array type requires constant bounds"))),
        // A function-pointer type `Ret (*)(params)` — abstract declarator (a cast
        // target, a typedef target, a sizeof operand): lowers to CType.Func.
        C.TypeFnPtr t => FnPtrType(t.Arg0, t.Arg5),
        C.TypeFnPtrNoArgs t => FnPtrType(t.Arg0, null),
        C.TypeFnPtrVoid t => FnPtrType(t.Arg0, null),
        C.TypeQualifiedFnPtr t => QualifiedFnPtrType(t.Arg0, t.Arg6, t.Arg3),
        C.TypeQualifiedFnPtrNoArgs t => QualifiedFnPtrType(t.Arg0, null, t.Arg3),
        C.TypeQualifiedFnPtrVoid t => QualifiedFnPtrType(t.Arg0, null, t.Arg3),
        _ => throw new IrUnsupportedException(TypeName(it.Content)),
    };

    /// <summary>Per-occurrence synthetic name for an inline anonymous aggregate
    /// type, cached by source position so the same type item always resolves to
    /// the same <see cref="CType.Named"/> (the field that holds it and every
    /// member access agree on one synthesized struct).</summary>
    private readonly Dictionary<object, CType> _anonAggregates = new(ReferenceEqualityComparer.Instance);
    private int _anonAggrSeq;

    // typeof preserves a function designator. A subsequent star forms a
    // callback, whereas typeof on the callback variable itself adds a level.
    private static CType TypeofOperand(CExpr operand)
    {
        var value = Unparen(operand);
        if (value.Type.Unqualified is CType.Func function &&
            (value is VarRef { Sym.Kind: SymKind.Func } or Unary { Op: UnOp.Deref, Operand.Type.Unqualified: CType.Func }))
            return function with { IsFunctionType = true };
        return operand.Type;
    }

    private static CType TypeofResult(Item keyword, CType type)
        => Tok(keyword) == "typeof_unqual" ? RemoveTypeofQualifiers(type) : type;

    private static CType RemoveTypeofQualifiers(CType type)
        => type is CType.Array array
            ? array with { Quals = TypeQual.None, Element = RemoveTypeofQualifiers(array.Element) }
            : type with { Quals = TypeQual.None };

    private List<string> AttributedDeclarationSpecs(Item inner, ref int alignment)
    {
        switch (inner.Content)
        {
            case C.TypeStoragePre storage: return AttributedDeclarationSpecs(storage.Arg1, ref alignment);
            case C.TypeStoragePost storage: return AttributedDeclarationSpecs(storage.Arg0, ref alignment);
            case C.TypeGnuAttributes attributes:
                if (TryGnuScalarAlignment(attributes.Arg1, out var requested, allowSection: true))
                    alignment = Math.Max(alignment, requested);
                else ValidateGnuSignatureAttributes(attributes.Arg1);
                return AttributedDeclarationSpecs(attributes.Arg0, ref alignment);
            case C.TypeFromSpec run:
                return CollectSpecs(run.Arg0);
            case C.TypeConstPre q: return QualifiedSpecs(q.Arg1, "const", ref alignment);
            case C.TypeConstPost q: return QualifiedSpecs(q.Arg0, "const", ref alignment);
            case C.TypeVolatile q: return QualifiedSpecs(q.Arg1, "volatile", ref alignment);
            case C.TypeVolatilePost q: return QualifiedSpecs(q.Arg0, "volatile", ref alignment);
            case C.TypeAtomic q: return QualifiedSpecs(q.Arg1, "_Atomic", ref alignment);
            case C.TypeAlignasExpr q: Gate(2011, "_Alignas", inner); return AttributedDeclarationSpecs(q.Arg4, ref alignment);
            case C.TypeAlignasType q: Gate(2011, "_Alignas", inner); return AttributedDeclarationSpecs(q.Arg4, ref alignment);
            case C.TypeAlignasExprPost q: Gate(2011, "_Alignas", inner); return AttributedDeclarationSpecs(q.Arg0, ref alignment);
            case C.TypeAlignasTypePost q: Gate(2011, "_Alignas", inner); return AttributedDeclarationSpecs(q.Arg0, ref alignment);
            case C.TypeAttributedSpecifierRun continuation:
                var specs = AttributedDeclarationSpecs(continuation.Arg0, ref alignment);
                specs.AddRange(CollectSpecs(continuation.Arg1));
                return specs;
            default:
                throw new IrUnsupportedException("multiple base types in declaration");
        }
    }

    private List<string> QualifiedSpecs(Item inner, string qualifier, ref int alignment)
    {
        var specs = AttributedDeclarationSpecs(inner, ref alignment);
        specs.Add(qualifier);
        return specs;
    }

    private CType AttributedSpecifierRun(Item inner, Item following, Item source)
    {
        int alignment = 0;
        var specs = AttributedDeclarationSpecs(inner, ref alignment);
        specs.AddRange(CollectSpecs(following));
        var type = ResolveSpecs(specs, SrcPos.From(source));
        if (specs.Contains("_Atomic")) type = AtomicType(type, source);
        return type with { AlignmentOverride = Math.Max(type.AlignmentOverride, alignment) };
    }

    private CType AttributedSpecifierType(Item inner, CType type, Item source)
    {
        int alignment = 0;
        var specs = AttributedDeclarationSpecs(inner, ref alignment);
        if (specs.Any(spec => spec is not ("inline" or "_Noreturn" or "_Thread_local" or "const" or "volatile")))
            throw new IrUnsupportedException("multiple base types in declaration");
        RecordDeclSpecs(specs, SrcPos.From(source));
        if (specs.Contains("const")) type = type.WithQuals(TypeQual.Const);
        if (specs.Contains("volatile")) type = type.WithQuals(TypeQual.Volatile);
        return type with { AlignmentOverride = Math.Max(type.AlignmentOverride, alignment) };
    }

    private CType ResolveGnuAttributedType(Item inner, Item attributes)
    {
        var enumMode = GnuEnumModeBytes(attributes);
        if (enumMode != 0)
        {
            if (inner.Content is C.TypeTaggedEnum tagged)
                return RegisterEnum(Tok(tagged.Arg1), null, tagged.Arg3, modeBytes: enumMode);
            if (inner.Content is C.TypeAnonymousEnum anonymous)
                return RegisterEnum(null, null, anonymous.Arg2, modeBytes: enumMode);
        }
        if (IsGnuPackedOnly(attributes))
        {
            if (inner.Content is C.TypeTaggedEnum tagged)
                return RegisterEnum(Tok(tagged.Arg1), null, tagged.Arg3, packed: true);
            if (inner.Content is C.TypeAnonymousEnum anonymous)
                return RegisterEnum(null, null, anonymous.Arg2, packed: true);
        }
        if (inner.Content is C.TypeTaggedStruct or C.TypeTaggedUnion or C.TypeAnonStruct or C.TypeAnonUnion
            && HasGnuAggregateLayout(attributes))
        {
            var pack = GnuAggregatePack(attributes, inner);
            var aggregateAlignment = GnuAggregateAlignment(attributes);
            return inner.Content switch
            {
                C.TypeTaggedStruct tagged => ResolveTaggedAggregate(Tok(tagged.Arg1), tagged.Arg4, false, pack, aggregateAlignment),
                C.TypeTaggedUnion tagged => ResolveTaggedAggregate(Tok(tagged.Arg1), tagged.Arg4, true, pack, aggregateAlignment),
                C.TypeAnonStruct anonymous => ResolveAnonAggregate(inner, anonymous.Arg3, false, pack, aggregateAlignment),
                C.TypeAnonUnion anonymous => ResolveAnonAggregate(inner, anonymous.Arg3, true, pack, aggregateAlignment),
                _ => throw new IrUnsupportedException("invalid attributed aggregate definition"),
            };
        }
        var type = ResolveType(inner);
        if (TryGnuScalarAlignment(attributes, out var alignment, allowSection: true))
            return type.Unqualified is CType.Named or CType.Array
                ? type with { AlignmentOverride = Math.Max(type.AlignmentOverride, alignment) }
                : WithScalarAlignment(type, alignment, attributes);
        ValidateGnuSignatureAttributes(attributes);
        return type;
    }

    private void ValidateGnuSignatureAttributes(Item attributes)
    {
        var pending = _pendingAttrNoreturn;
        var weak = _pendingAttrWeak;
        var gnuInline = _pendingAttrGnuInline;
        var nodiscard = _pendingAttrNodiscard;
        var deprecated = _pendingAttrDeprecated;
        var section = _pendingSection;
        var callDiagnostic = _pendingCallDiagnostic;
        ValidateGnuFormatAttribute(attributes);
        _sawNoreturnSpec |= _pendingAttrNoreturn;
        _sawWeakSpec |= _pendingAttrWeak;
        _sawGnuInlineSpec |= _pendingAttrGnuInline;
        _sawNodiscardSpec ??= _pendingAttrNodiscard;
        _sawDeprecatedSpec ??= _pendingAttrDeprecated;
        _resolvedSection = MergeSections(_resolvedSection, _pendingSection);
        _signatureCallDiagnostic ??= _pendingCallDiagnostic;
        _pendingAttrNoreturn = pending;
        _pendingAttrWeak = weak;
        _pendingAttrGnuInline = gnuInline;
        _pendingAttrNodiscard = nodiscard;
        _pendingAttrDeprecated = deprecated;
        _pendingSection = section;
        _pendingCallDiagnostic = callDiagnostic;
    }

    private CType ResolveAnonAggregate(Item typeItem, Item? memberListItem, bool isUnion, int? pack = null,
        int alignment = 0)
    {
        var identity = (object?)typeItem.Content ?? typeItem;
        if (_anonAggregates.TryGetValue(identity, out var cached)) { return cached; }
        var name = AnonymousAggregateName(typeItem, isUnion);
        var named = new CType.Named(name);
        _anonAggregates[identity] = named;
        if (!_emittedTypes.Add(name)) return named;
        _structPacks[name] = pack ?? SourcePacking.Of(typeItem);
        var fields = memberListItem is { } members ? BuildStructFields(members, name, SourcePacking.Of(typeItem)) : [];
        _structFields[name] = fields;
        _structIsUnion[name] = isUnion;
        _structAlignments[name] = alignment;
        Types.Add(new StructTypeDef(name, fields, isUnion, Alignment: alignment, Pack: _structPacks[name]));
        return named;
    }

    private CType ResolveTaggedAggregate(string tag, Item memberList, bool isUnion, int pack = 0, int alignment = 0)
    {
        var name = DeclareAggregateTag(tag);
        if (!_emittedTypes.Contains(name)) BuildStructDef(tag, memberList, null, isUnion,
            pack: pack, alignment: alignment, pragmaPack: SourcePacking.Of(memberList));
        return new CType.Named(name);
    }

    /// <summary>Resolve a type-name token: a user/library typedef resolves to its
    /// underlying type; an unknown name (a predefined opaque type like
    /// <c>FILE</c> / <c>jmp_buf</c>'s target) stays a <see cref="CType.Named"/>
    /// whose spelling the backend emits verbatim.</summary>
    private CType ResolveTypeName(string name)
    {
        if (name == "__dotcc_unmanaged_va_list")
            return new CType.Named("NativeVaList") { IsExternal = true, ExternalLayout = new(16, 8) };
        var type = _symbols.Resolve(name) is { Kind: SymKind.Typedef } local ? local.Type
            : _typedefs.TryGetValue(name, out var t) ? t : new CType.Named(name);
        return RequireSupportedTypedef(type, name);
    }

    /// <summary>Resolve a `TypeSpecList TYPE_NAME` type: the run's surviving facts
    /// are the function/storage specifiers (`_Noreturn`, `inline`,
    /// `_Thread_local` — see <see cref="RecordDeclSpecs"/>); the typedef-name is
    /// the whole base type.</summary>
    private CType SpecsThenName(C.TypeSpecThenName t, Item it)
        => SpecsThenType(t.Arg0, ResolveTypeName(Tok(t.Arg1)), it);

    private CType SpecsThenType(Item specList, CType type, Item source)
    {
        var specs = CollectSpecs(specList);
        RecordDeclSpecs(specs, SrcPos.From(source));
        if (specs.Contains("const")) type = type.WithQuals(TypeQual.Const);
        if (specs.Contains("volatile")) type = type.WithQuals(TypeQual.Volatile);
        return type;
    }

    private List<string> CollectSpecs(Item it)
    {
        var acc = new List<string>();
        void Walk(Item node)
        {
            switch (node.Content)
            {
                case C.TypeSpecListCons c: Walk(c.Arg0); Walk(c.Arg1); break;
                case C.TypeSpecListOne o: Walk(o.Arg0); break;
                case C.TypeSpecListConst q: Walk(q.Arg0); acc.Add("const"); break;
                case C.TypeSpecListVolatile q: Walk(q.Arg0); acc.Add("volatile"); break;
                default: acc.Add(SpecKeyword(node.Content)); break;
            }
        }
        Walk(it);
        return acc;
    }

    private static string SpecKeyword(object spec) => spec switch
    {
        C.TsInt => "int",
        C.TsChar => "char",
        C.TsFloat => "float",
        C.TsDouble => "double",
        C.TsVoid => "void",
        C.TsShort => "short",
        C.TsLong => "long",
        C.TsUnsigned => "unsigned",
        C.TsSigned => "signed",
        C.TsBool => "_Bool",
        C.TsFloat128 => "Float128",
        C.TsInt128 => "__int128",
        C.TsInline => "inline",
        C.TsNoreturn => "_Noreturn",
        C.TsThreadLocal => "_Thread_local",
        C.TsConstexpr => "constexpr",
        C.TsComplex => "_Complex",
        _ => throw new IrUnsupportedException(TypeName(spec)),
    };

    /// <summary>Resolve a declaration-specifier multiset to a <see cref="CType"/>.
    /// Order-insensitive; covers the slice (int/char/short/long/long long with
    /// signedness, float/double/long double, void, _Bool). Qualifiers
    /// (<c>const</c>/<c>volatile</c>) are NOT specifiers — they're Type prefix/
    /// postfix productions that flag the resolved <see cref="CType"/>.</summary>
    /// <summary>Apply the <c>_Atomic</c> qualifier (C11), flagging it under an
    /// older -std=.</summary>
    private CType AtomicType(CType inner, Item it)
    {
        Gate(2011, "_Atomic", it);
        return inner.WithQuals(TypeQual.Atomic);
    }

    /// <summary>`_Alignof(Type)` (C11 §6.5.3.4) — fold to the layout model's ABI
    /// alignment as a <c>size_t</c>-typed literal (an integer constant expression,
    /// so it flows into <c>_Static_assert</c> / array bounds / case labels like an
    /// enum constant). Gated C11.</summary>
    private CExpr FoldAlignof(C.AlignofType a, Item it)
    {
        if (Tok(a.Arg0) != "__alignof__") Gate(2011, "_Alignof", it);
        return FoldAlignment(ResolveType(a.Arg2), it);
    }

    private CExpr FoldGnuAlignof(C.GnuAlignofExpr operand, Item it)
    {
        if (Tok(operand.Arg0) != "__alignof__")
            throw new IrUnsupportedException("_Alignof requires a type name");
        var expression = Unparen(BuildExpr(operand.Arg1));
        if (expression is VarRef variable)
            return FoldAlignment(expression.Type, it, variable.Sym.Alignment);
        if (expression is Member member
            && StructCanonical(MemberOwnerType(member.Base.Type, member.Arrow)) is { } owner
            && _structFields.TryGetValue(owner, out var fields))
        {
            var field = fields.FirstOrDefault(f => f.Name == member.Field);
            if (field.BitWidth is not null)
                throw new IrUnsupportedException("__alignof__ applied to a bit-field");
            return FoldAlignment(expression.Type, it, field.Alignment, _structPacks.GetValueOrDefault(owner));
        }
        return FoldAlignment(expression.Type, it);
    }

    private CExpr FoldAlignment(CType type, Item it, int alignment = 0, int pack = 0)
    {
        RuntimeLayoutUses.Add(new(type, "_Alignof", new SrcPos(it.Position.Line, it.Position.Column)));
        long align;
        try { align = Math.Max(AlignOfConst(type), alignment); }
        catch (IrUnsupportedException exception)
        {
            throw new IrUnsupportedException("_Alignof: " + exception.Message);
        }
        if (pack != 0) align = Math.Min(align, pack);
        return new LitInt(align.ToString(System.Globalization.CultureInfo.InvariantCulture), align) { Type = CType.SizeT };
    }

    /// <summary>C11 §6.5.1.1 `_Generic(ctrl, T1: e1, …, default: eD)` — type-generic
    /// selection, resolved entirely at lowering time (exactly as a native C compiler
    /// does): the controlling expression is built ONLY for its synthesized type —
    /// C says it is NOT evaluated, so its IR is discarded — the type undergoes
    /// lvalue conversion (<see cref="LvalueConvert"/>), and the single compatible
    /// association's expression is lowered in its place. There is no _Generic IR
    /// node; the selection IS the selected arm (so an ICE arm composes with
    /// `_Static_assert`/ConstEval for free). Constraint violations — no compatible
    /// association without a `default`, duplicate compatible association types,
    /// duplicate `default` — are collected diagnostics (gcc-shaped wording).
    /// Compatibility is structural CType equality on unqualified association types;
    /// an enum-typed controlling expression falls back to its integer backing when
    /// no association names the enum itself (C leaves the compatible integer type
    /// implementation-defined; dotcc's enums are int-backed).</summary>
    private CExpr BuildGenericSelect(C.GenericSelect g, Item it)
    {
        Gate(2011, "_Generic", it);
        // Building the controlling expr may touch builder side-state (AddressTaken,
        // referenced-function tracking) even though the node is discarded —
        // semantically harmless (worst case a pessimized nint global).
        var ctrl = LvalueConvert(BuildExpr(g.Arg2).Type);

        // Collect associations in source order.
        var typed = new List<(CType Type, Item Expr, Item Assoc)>();
        Item? defaultArm = null;
        void Add(Item assoc)
        {
            switch (assoc.Content)
            {
                case C.GenericAssocType a:
                    typed.Add((ResolveType(a.Arg0).Unqualified, a.Arg2, assoc));
                    break;
                case C.GenericAssocDefault a:
                    if (defaultArm is not null)
                    {
                        Diagnostics.Add(new Diagnostic(Severity.Error,
                            "duplicate 'default' case in '_Generic'", SrcPos.From(assoc), _file));
                    }
                    defaultArm = a.Arg2;
                    break;
            }
        }
        void Walk(Item node)
        {
            if (node.Content is C.GenericAssocCons c) { Walk(c.Arg0); Add(c.Arg2); }
            else { Add(node); }
        }
        Walk(g.Arg4);

        // §6.5.1.1p2: no two associations may specify compatible types. With
        // structural compatibility that's plain CType equality.
        for (var i = 0; i < typed.Count; i++)
        {
            for (var j = i + 1; j < typed.Count; j++)
            {
                if (typed[i].Type.Equals(typed[j].Type))
                {
                    // gcc-verbatim (it names no type here either).
                    Diagnostics.Add(new Diagnostic(Severity.Error,
                        "'_Generic' specifies two compatible types",
                        SrcPos.From(typed[j].Assoc), _file));
                }
            }
        }

        foreach (var (t, expr, _) in typed)
        {
            if (ctrl.Equals(t)) { return BuildExpr(expr); }
        }
        // Enum fallback: `_Generic(color, int: …)` — the enum's backing integer.
        if (ctrl is CType.Enum en)
        {
            foreach (var (t, expr, _) in typed)
            {
                if (en.Underlying.Unqualified.Equals(t)) { return BuildExpr(expr); }
            }
        }
        if (defaultArm is not null) { return BuildExpr(defaultArm); }
        Diagnostics.Add(new Diagnostic(Severity.Error,
            $"'_Generic' selector of type '{ctrl.Describe()}' is not compatible with any association",
            SrcPos.From(it), _file));
        return new LitInt("0", 0) { Type = CType.Int }; // error recovery — compile still fails on the diagnostic
    }

    /// <summary>C11 §6.3.2.1 lvalue conversion, as `_Generic` applies it to the
    /// controlling expression's type (C17 semantics, matching gcc/clang): the
    /// top-level qualifiers drop, an array of T decays to pointer-to-T (element
    /// qualifiers survive — they are part of the pointee type). A function
    /// designator needs no wrapping: dotcc's <see cref="CType.Func"/> already IS
    /// the function-pointer type.</summary>
    private static CType LvalueConvert(CType t) => t.Unqualified switch
    {
        CType.Array a => new CType.Pointer(a.Element),
        var u => u,
    };

    /// <summary>Alignment belongs to the complete declared object, including
    /// its pointer/array declarator, rather than to the inner type specifier.
    /// Validate the strongest request only after that object type is known.</summary>
    private int DeclarationAlignment(Item type, CType? declaredType = null)
    {
        var requested = RequestedDeclarationAlignment(type);
        if (requested != 0)
            CheckAlignasStrictEnough(requested, declaredType ?? ResolveType(type), type);
        var complete = declaredType ?? ResolveType(type);
        return Math.Max(requested, Math.Max(complete.AlignmentOverride, NamedAlignment(complete)));
    }

    private int RequestedDeclarationAlignment(Item type) => type.Content switch
    {
        C.TypeStoragePre s => RequestedDeclarationAlignment(s.Arg1),
        C.TypeStoragePost s => RequestedDeclarationAlignment(s.Arg0),
        C.TypeAlignasExpr a => Math.Max(CheckedAlignment(ConstEval(BuildExpr(a.Arg2)) ?? 0), RequestedDeclarationAlignment(a.Arg4)),
        C.TypeAlignasType a => Math.Max(AlignOfConst(ResolveType(a.Arg2)), RequestedDeclarationAlignment(a.Arg4)),
        C.TypeAlignasExprPost a => Math.Max(CheckedAlignment(ConstEval(BuildExpr(a.Arg3)) ?? 0), RequestedDeclarationAlignment(a.Arg0)),
        C.TypeAlignasTypePost a => Math.Max(AlignOfConst(ResolveType(a.Arg3)), RequestedDeclarationAlignment(a.Arg0)),
        C.TypePtr p => RequestedDeclarationAlignment(p.Arg0),
        C.TypeGnuAttributes p => RequestedDeclarationAlignment(p.Arg0),
        C.TypeAttributedSpecifierRun p => RequestedDeclarationAlignment(p.Arg0),
        C.TypeAttributedSpecifierName p => RequestedDeclarationAlignment(p.Arg0),
        C.TypePtrQualConst p => RequestedDeclarationAlignment(p.Arg0),
        C.TypePtrQualVolatile p => RequestedDeclarationAlignment(p.Arg0),
        C.TypePtrQualRestrict p => RequestedDeclarationAlignment(p.Arg0),
        C.TypeConstPre p => RequestedDeclarationAlignment(p.Arg1),
        C.TypeConstPost p => RequestedDeclarationAlignment(p.Arg0),
        C.TypeVolatile p => RequestedDeclarationAlignment(p.Arg1),
        C.TypeVolatilePost p => RequestedDeclarationAlignment(p.Arg0),
        C.TypeAtomic p => RequestedDeclarationAlignment(p.Arg1),
        C.TypeAtomicParen p => RequestedDeclarationAlignment(p.Arg2),
        _ => 0,
    };

    private static int CheckedAlignment(long alignment)
    {
        if (alignment < 0 || (alignment != 0 && (alignment & (alignment - 1)) != 0))
            throw new IrUnsupportedException("requested alignment is not a positive power of 2");
        if (alignment > 65536)
            throw new IrUnsupportedException("requested alignment must be no greater than 65536");
        return (int)alignment;
    }

    private int GnuAggregateAlignment(Item attribute)
    {
        if (attribute.Content is not C.GnuFunctionAttrs attrs)
            throw new IrUnsupportedException("unsupported GNU aggregate attribute");
        int Walk(Item item) => item.Content switch
        {
            C.AttrListCons list => Math.Max(Walk(list.Arg0), Walk(list.Arg2)),
            C.AttrCall a when Tok(a.Arg0).Trim('_') == "aligned" =>
                CheckedAlignment(ConstEval(BuildExpr(a.Arg2)) ?? throw new IrUnsupportedException("non-constant GNU alignment")),
            C.AttrIdent a when Tok(a.Arg0).Trim('_') == "packed" => 0,
            C.AttrIdent a when Tok(a.Arg0).Trim('_') == "aligned" => GnuMaximumNaturalAlignment,
            C.AttrIdent a when Tok(a.Arg0).Trim('_') is "unused" or "deprecated" => 0,
            C.AttrCall a when Tok(a.Arg0).Trim('_') == "deprecated" && TryStringLiteral(a.Arg2) is not null => 0,
            C.AttrIdent a => throw UnsupportedAttribute(a.Arg0),
            C.AttrCall a => throw UnsupportedAttribute(a.Arg0),
            _ => throw new IrUnsupportedException("unsupported GNU aggregate attribute"),
        };
        return Walk(attrs.Arg3);
    }

    private static int GnuAggregatePack(Item attribute, Item declaration)
    {
        // GNU packed caps member alignment at one byte. An accompanying aligned
        // attribute independently raises the aggregate alignment/tail padding.
        // Reuse the same layout/storage model as #pragma pack(1), including
        // flexible tails and nested aggregate fields, rather than only changing
        // sizeof constants or dropping the annotation.
        bool Packed(Item item) => item.Content switch
        {
            C.AttrListCons list => Packed(list.Arg0) || Packed(list.Arg2),
            C.AttrIdent name => Tok(name.Arg0).Trim('_') == "packed",
            _ => false,
        };
        return attribute.Content is C.GnuFunctionAttrs attrs && Packed(attrs.Arg3)
            ? 1 : SourcePacking.Of(declaration);
    }

    private CType AlignasType(Item operandType, Item inner, Item it)
    {
        Gate(2011, "_Alignas", it);
        var t = ResolveType(inner);
        CheckedAlignment(AlignOfConst(ResolveType(operandType)));
        return t;
    }

    /// <summary>`_Alignas(constexpr) T` — the integer form (C11 §6.7.5). Accepted
    /// and retained by declaration binding; a non-constant, non-power-of-2, or weaker-than-
    /// natural alignment is a constraint violation (gcc rejects all three).
    /// <c>_Alignas(0)</c> is C11's explicit no-effect case. Gated C11.</summary>
    private CType AlignasExpr(Item alignExpr, Item inner, Item it)
    {
        Gate(2011, "_Alignas", it);
        var t = ResolveType(inner);
        if (ConstEval(BuildExpr(alignExpr)) is not { } align)
        {
            Diagnostics.Add(new Diagnostic(Severity.Error,
                "requested alignment is not an integer constant", SrcPos.From(it), _file));
        }
        else if (align != 0)   // `_Alignas(0)` has no effect (§6.7.5p6)
        {
            if (align < 0 || (align & (align - 1)) != 0)
            {
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    "requested alignment is not a positive power of 2", SrcPos.From(it), _file));
            }
        }
        return t;
    }

    /// <summary>C11 §6.7.5p4: an alignment specifier shall not request an alignment
    /// LESS strict than the declared type's natural one.</summary>
    private void CheckAlignasStrictEnough(long requested, CType declared, Item it)
    {
        if (requested < AlignOfConst(declared))
        {
            Diagnostics.Add(new Diagnostic(Severity.Error,
                $"_Alignas alignment {requested} is less strict than the type's natural alignment", SrcPos.From(it), _file));
        }
    }

    private CType ResolveSpecs(List<string> specs, SrcPos pos)
    {
        int u = 0, s = 0, sh = 0, lng = 0, baseCount = 0;
        var quals = TypeQual.None;
        var isComplex = false;
        string? base_ = null;
        foreach (var k in specs)
        {
            switch (k)
            {
                case "const": quals |= TypeQual.Const; break;
                case "volatile": quals |= TypeQual.Volatile; break;
                case "unsigned": u++; break;
                case "signed": s++; break;
                case "short": sh++; break;
                case "long": lng++; break;
                // C99 _Complex — every width widens to the double-backed Complex.
                case "_Complex": isComplex = true; break;
                case "inline" or "_Noreturn" or "_Thread_local" or "constexpr": break; // ignored for type purposes here
                case "void": base_ = "void"; baseCount++; break;
                case "char": base_ = "char"; baseCount++; break;
                case "int": base_ = "int"; baseCount++; break;
                case "float": base_ = "float"; baseCount++; break;
                case "double": base_ = "double"; baseCount++; break;
                case "_Bool": base_ = "_Bool"; baseCount++; break;
                case "Float128": base_ = "Float128"; baseCount++; break;
                case "__int128": base_ = "__int128"; baseCount++; break;
            }
        }

        // Reject the ill-formed specifier multisets the C standard forbids (the
        // legacy emitter diagnosed these; the messages match its/clang's intent).
        // A purely permissive resolver would silently mis-type `long long long` or
        // `short double`. Order matters only for which message a multi-error combo
        // reports first.
        if (u >= 1 && s >= 1) { throw new DotCC.CompileException("cannot combine `signed` and `unsigned`"); }
        if (u >= 2) { throw new DotCC.CompileException("duplicate `unsigned`"); }
        if (s >= 2) { throw new DotCC.CompileException("duplicate `signed`"); }
        if (sh >= 1 && lng >= 1) { throw new DotCC.CompileException("cannot combine `short` and `long`"); }
        if (sh >= 2) { throw new DotCC.CompileException("duplicate `short`"); }
        if (lng >= 3) { throw new DotCC.CompileException("more than two `long` in a type"); }
        if (baseCount >= 2) { throw new DotCC.CompileException("multiple base types in a declaration"); }
        if (base_ == "_Bool" && (u > 0 || s > 0 || sh > 0 || lng > 0 || isComplex))
        { throw new DotCC.CompileException("`_Bool` cannot be combined with other type specifiers"); }
        if (base_ == "Float128" && (u > 0 || s > 0 || sh > 0 || lng > 0 || isComplex))
        { throw new DotCC.CompileException("`_Float128` cannot be combined with other type specifiers"); }
        // `__int128` takes signed/unsigned (like `int`) but no size or `_Complex` modifier.
        if (base_ == "__int128" && (sh > 0 || lng > 0 || isComplex))
        { throw new DotCC.CompileException("`__int128` cannot be combined with `short`, `long`, or `_Complex`"); }
        if (base_ == "float" && (u > 0 || s > 0 || sh > 0 || lng > 0))
        { throw new DotCC.CompileException("`float` cannot take size or sign modifiers"); }
        if (base_ == "double" && lng >= 2)
        { throw new DotCC.CompileException("`long long double` is not a valid type"); }
        if (base_ == "double" && (u > 0 || s > 0 || sh > 0))
        { throw new DotCC.CompileException("`double` cannot take sign or `short` modifiers"); }
        if (isComplex && base_ is not ("float" or "double"))
        { throw new DotCC.CompileException("`_Complex` requires a `float`, `double`, or `long double` base"); }

        // Dialect gates: type-spec features newer than the selected -std=.
        RecordDeclSpecs(specs, pos);
        if (base_ == "_Bool") { Gate(1999, "_Bool", pos); }
        if (lng >= 2) { Gate(1999, "long long", pos); }
        if (isComplex) { Gate(1999, "_Complex", pos); }

        CType t = base_ switch
        {
            "void" => CType.Void,
            "_Bool" => CType.Bool,
            "Float128" => CType.Float128,
            "__int128" => u > 0 ? CType.UInt128 : CType.Int128,  // signed is the default
            "float" => CType.Float,
            "double" => lng >= 1 ? SourceLongDouble : CType.Double,
            "char" => u > 0 ? CType.UChar : s > 0 ? CType.SChar : CType.Char,
            _ => sh > 0 ? (u > 0 ? CType.UShort : CType.Short)
                 : lng >= 2 ? (u > 0 ? CType.ULongLong : CType.LongLong)
                 : lng == 1 ? (u > 0 ? CType.ULong : CType.Long)
                 : (u > 0 ? CType.UInt : CType.Int),
        };
        if (isComplex)
        {
            SourceAbiValidation.NumericType(t);
            return CType.Complex.WithQuals(quals);
        }
        return t.WithQuals(quals);
    }

    // ---- statements ------------------------------------------------------

    private Block BuildBlock(Item it)
    {
        var stmts = new List<CStmt>();
        switch (it.Content)
        {
            case C.Block b:
                EnterCScope();
                Dictionary<string, string>? labels = null;
                // C90 requires all declarations to precede statements in a block; a
                // declaration after a statement ("mixed declarations") is C99+.
                var sawNonDecl = false;
                FlattenStmts(b.Arg2, x =>
                {
                    if (x.Content is C.StmtGnuLocalLabels local)
                    {
                        if (sawNonDecl || stmts.Count != 0)
                            throw new IrUnsupportedException("GNU local labels must precede block declarations and statements");
                        if (labels is null) _localLabelScopes.Push(labels = new(StringComparer.Ordinal));
                        DeclareLocalLabels(local.Arg1, labels);
                        return;
                    }
                    if (x.Content is C.StmtDecl) { if (sawNonDecl) { Gate(1999, "mixed declarations and code", x); } }
                    else { sawNonDecl = true; }
                    stmts.Add(BuildStmt(x));
                });
                // Desugar a value-capturing `T r = setjmp(env); …rest…` — the rest of THIS
                // block is the goto-restart body, so recognition is necessarily block-level.
                stmts = RewriteSetjmpCaptures(stmts);
                stmts = RewriteScopeCleanups(stmts);
                if (labels is not null) _localLabelScopes.Pop();
                ExitCScope();
                break;
            case C.BlockEmpty:
                break;
            default:
                throw new IrUnsupportedException(TypeName(it.Content));
        }
        return new Block(stmts);
    }

    /// <summary>A statement that emits nothing (a hoisted local type definition,
    /// a bare <c>;</c>). An empty block is dropped wholesale by codegen.</summary>
    private static CStmt EmptyStmt(SrcPos pos) => new Block(System.Array.Empty<CStmt>()) { Pos = pos };

    private void FlattenStmts(Item it, Action<Item> onStmt)
    {
        // Iterative walk of the statement list (a large function body — Lua's
        // luaV_execute — would otherwise recurse one frame per statement).
        while (true)
        {
            switch (it.Content)
            {
                case C.StmtsCons c: onStmt(c.Arg0); it = c.Arg1; continue;
                case C.StmtsOne o: onStmt(o.Arg0); break;
                default: onStmt(it); break;
            }
            break;
        }
    }

    private CStmt BuildStmt(Item it)
    {
        var section = _resolvedSection;
        _resolvedSection = null;
        try { return BuildStatement(it); }
        finally { _resolvedSection = section; }
    }

    private CStmt BuildStatement(Item it)
    {
        var pos = SrcPos.From(it);
        switch (it.Content)
        {
            case C.Block: return BuildBlock(it);
            case C.BlockEmpty: return BuildBlock(it);
            case C.StmtDecl d: return BuildDeclStmt(d.Arg0) with { Pos = pos };
            case C.StmtGnuDeclaration d: return BuildGnuCleanupDeclaration(d.Arg0, d.Arg1) with { Pos = pos };
            case C.StmtGnuAttribute attribute:
                if (attribute.Arg0.Content is C.GnuFunctionAttrs { Arg3.Content: C.AttrIdent name }
                    && Tok(name.Arg0).Trim('_') == "fallthrough")
                    return new FallthroughMarker { Pos = pos };
                throw new IrUnsupportedException("unsupported GNU null statement attribute");
            case C.StmtStaticDecl s: return BuildStmtStaticDecl(s) with { Pos = pos };
            case C.StmtAttributedStaticDecl s: return BuildStaticLocalDecls(s.Arg2, s.Arg3, s.Arg1) with { Pos = pos };
            case C.StmtStaticStructInit s: return BuildStmtStaticStructInit(s.Arg1, s.Arg2, s.Arg5, designated: false) with { Pos = pos };
            case C.StmtStaticStructDesignated s: return BuildStmtStaticStructInit(s.Arg1, s.Arg2, s.Arg5, designated: true) with { Pos = pos };
            case C.StmtStaticEmptyInit s: return BuildOrderedEmptyStatic(new(s.Arg1, s.Arg2, OrderedDeclarationKind.Empty)) with { Pos = pos };
            // Block-scope `static` arrays — pinned global storage under a mangled
            // name (same static storage duration as a file-scope array).
            case C.StmtStaticArr s: return BuildStaticLocalArr(s.Arg1, s.Arg2, s.Arg3, null) with { Pos = pos };
            case C.StmtStaticArrInit s: return BuildStaticLocalArr(s.Arg1, s.Arg2, s.Arg3, s.Arg6) with { Pos = pos };
            case C.StmtStaticArrInitImplicit s: return BuildStaticLocalArr(s.Arg1, s.Arg2, null, s.Arg7) with { Pos = pos };
            case C.StmtStaticArrInitOuterImplicit s: return BuildStaticLocalArr(s.Arg1, s.Arg2, s.Arg5, s.Arg8, inferOuter: true) with { Pos = pos };
            // Block-scope `static char a[] = "…"` / sized — pinned global char array.
            case C.StmtStaticCharArrStr s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg6, null) with { Pos = pos };
            case C.StmtStaticCharArrStrSized s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg5, s.Arg3) with { Pos = pos };
            case C.StmtStaticU16CharArrStr s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg6, null, wide: true) with { Pos = pos };
            case C.StmtStaticU16CharArrStrSized s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg5, s.Arg3, wide: true) with { Pos = pos };
            case C.StmtStaticWCharArrStr s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg6, null, wide: true) with { Pos = pos };
            case C.StmtStaticWCharArrStrSized s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg5, s.Arg3, wide: true) with { Pos = pos };
            case C.StmtStaticU32CharArrStr s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg6, null, wide: true) with { Pos = pos };
            case C.StmtStaticU32CharArrStrSized s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg5, s.Arg3, wide: true) with { Pos = pos };
            case C.StmtStaticU8CharArrStr s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg6, null, wide: true) with { Pos = pos };
            case C.StmtStaticU8CharArrStrSized s: return BuildStaticLocalCharArr(s.Arg1, s.Arg2, s.Arg5, s.Arg3, wide: true) with { Pos = pos };
            // Block-scope aggregate TYPE definitions (`struct cD { … };` inside a
            // function body — the block-scope enum forms are handled below). A
            // type has no storage, so C allows this; dotcc hoists the definition
            // into the top-level type section (deduped by tag, exactly as a
            // file-scope definition) and the statement emits nothing.
            case C.StmtStructDef s: BuildStructDef(Tok(s.Arg1), s.Arg4, null, isUnion: false, pack: SourcePacking.Of(it)); return EmptyStmt(pos);
            case C.StmtUnionDef s: BuildStructDef(Tok(s.Arg1), s.Arg4, null, isUnion: true, pack: SourcePacking.Of(it)); return EmptyStmt(pos);
            case C.StmtAggregateTypeDeclaration d: BuildAggregateTypeDeclaration(d.Arg0, it); return EmptyStmt(pos);
            // Block-scope `_Static_assert(expr[, "msg"]);` — compile-time only,
            // evaluated exactly like the file-scope forms; a holding assertion
            // emits nothing. The message-less arity gates C23.
            case C.StaticAssertStmt s: Gate(2011, "_Static_assert", it); CheckStaticAssert(s.Arg2, s.Arg4, pos); return EmptyStmt(pos);
            case C.StaticAssertStmtNoMsg s: Gate(2023, "_Static_assert with no message", it); CheckStaticAssert(s.Arg2, null, pos); return EmptyStmt(pos);
            // C23 `[[attr]]` prepending a statement / block-scope declaration —
            // gate C23, then unwrap to the inner statement. Two recognized attrs
            // carry meaning here; every other shape is accepted + ignored:
            //   `[[fallthrough]];` arrives as a wrapped EMPTY statement and leaves a
            //     FallthroughMarker so BuildSwitch's -Wimplicit-fallthrough check
            //     sees the fall-through was intended.
            //   `[[maybe_unused]]` on a block-scope declaration rides the built
            //     DeclStmt (MaybeUnused=true) so the backend suppresses C#'s
            //     unused-local warning — the faithful lowering of "don't warn if
            //     unused". Only a sole DeclStmt is flagged (the common `int x;` /
            //     `int x = e;` case); a multi-kind split (Seq / ArrayDecl / Block)
            //     leaves the attribute inert (a documented V1 limit).
            case C.AttrStmt s:
                Gate(2023, "[[attributes]]", it);
                if (AttrListHasFallthrough(s.Arg1)) { return new FallthroughMarker { Pos = pos }; }
                var inner = BuildStmt(s.Arg4);
                if (inner is DeclStmt decl && AttrListHasMaybeUnused(s.Arg1)) { return decl with { MaybeUnused = true }; }
                return inner;
            case C.StmtExpr e:
            {
                var stmtExpr = BuildExpr(e.Arg0);
                CheckNodiscardDiscarded(stmtExpr, pos);
                return new ExprStmt(stmtExpr) { Pos = pos };
            }
            case C.StmtAsmClobber a: return BuildAsmClobber(a.Arg2, a.Arg6, pos);
            case C.StmtVolatileAsmClobber a: return BuildAsmClobber(a.Arg3, a.Arg7, pos);
            case C.StmtAsmOperand a: return BuildAsmOperand(a.Arg2, a.Arg4, a.Arg6, pos);
            case C.StmtVolatileAsmOperand a: return BuildAsmOperand(a.Arg3, a.Arg5, a.Arg7, pos);
            case C.StmtAsmInputClobber a: return BuildAsmInputClobber(a.Arg3, a.Arg6, a.Arg8, a.Arg11, pos);
            case C.StmtAsmTiedOperand a: return BuildAsmTiedOperand(a.Arg2, a.Arg4, a.Arg6, a.Arg9, a.Arg11, pos);
            case C.StmtEmpty: return new Block(System.Array.Empty<CStmt>()) { Pos = pos };
            case C.StmtIf s:
            {
                var cond = BuildExpr(s.Arg2);
                var then = BuildStmt(s.Arg4);
                return SetjmpGuardOf(cond, then, null, pos) ?? new If(cond, then, null) { Pos = pos };
            }
            case C.StmtIfElse s:
            {
                var cond = BuildExpr(s.Arg2);
                var then = BuildStmt(s.Arg4);
                var els = BuildStmt(s.Arg6);
                return SetjmpGuardOf(cond, then, els, pos) ?? new If(cond, then, els) { Pos = pos };
            }
            case C.StmtWhile s: return new While(BuildExpr(s.Arg2), BuildStmt(s.Arg4)) { Pos = pos };
            case C.StmtDoWhile s: return new DoWhile(BuildStmt(s.Arg1), BuildExpr(s.Arg4)) { Pos = pos };
            case C.StmtReturn s:
            {
                var rv = BuildExpr(s.Arg1);
                if (_currentRet is { } rt) { CheckQualifierDiscard(rv, rt, pos, "return"); }
                return new Return(rv) { Pos = pos };
            }
            case C.StmtReturnVoid: return new Return(null) { Pos = pos };
            case C.StmtBreak: return new Break { Pos = pos };
            case C.StmtContinue: return new Continue { Pos = pos };
            case C.StmtForDecl s: return BuildForDecl(s) with { Pos = pos };
            case C.StmtForExpr s:
                return new For(new ExprStmt(BuildCommaExpr(s.Arg2)), BuildForCond(s.Arg4), BuildForPost(s.Arg6), BuildStmt(s.Arg8)) { Pos = pos };
            case C.StmtForNoInit s:
                return new For(null, BuildForCond(s.Arg3), BuildForPost(s.Arg5), BuildStmt(s.Arg7)) { Pos = pos };
            case C.StmtSwitch s: return BuildSwitch(s, pos);
            // A case/default label NESTED in a switch body statement (Duff's device).
            // BuildSwitch handles the top-level ones; a nested one reaches here.
            case C.CaseLabel cl: return new CaseLabelStmt(RequireNoRuntimeIntrinsic(BuildExpr(cl.Arg1), "case label"), BuildStmt(cl.Arg3)) { Pos = pos };
            case C.CaseRangeLabel cl:
                var range = BuildCaseRange(cl);
                return new CaseLabelStmt(range.CaseExpr, BuildStmt(cl.Arg5)) { HiExpr = range.HiExpr, Pos = pos };
            case C.DefaultLabel dl: return new CaseLabelStmt(null, BuildStmt(dl.Arg2)) { Pos = pos };
            case C.StmtGoto s: return new Goto(ResolveLocalLabel(Tok(s.Arg1))) { Pos = pos };
            case C.StmtComputedGoto s: return BuildComputedGoto(s.Arg2) with { Pos = pos };
            case C.StmtLabel s:
                var label = ResolveLocalLabel(Tok(s.Arg0));
                _statementExpressionLabels?.Add(label);
                return new Labeled(label, BuildStmt(s.Arg2)) { Pos = pos };
            case C.StmtAttributedExpressionLabel s:
                if (s.Arg2.Content is not C.GnuFunctionAttrs { Arg3.Content: C.AttrIdent annotation }
                    || Tok(annotation.Arg0).Trim('_') is not ("unused" or "hot" or "cold"))
                    throw new IrUnsupportedException("unsupported GNU label attribute");
                return new Labeled(ResolveLocalLabel(Tok(s.Arg0)), new ExprStmt(BuildCommaExpr(s.Arg3))) { Pos = pos };
            // A block-scope enum definition has no storage — register its
            // constants and emit nothing (an empty block).
            case C.StmtEnumDefAnonymous s: RegisterEnum(null, null, s.Arg2); return EmptyStmt(pos);
            case C.StmtEnumDef s: RegisterEnum(Tok(s.Arg1), null, s.Arg3); return new Block(System.Array.Empty<CStmt>()) { Pos = pos };
            case C.StmtEnumDefTyped s: RegisterEnum(Tok(s.Arg1), s.Arg3, s.Arg5); return new Block(System.Array.Empty<CStmt>()) { Pos = pos };
            default: throw new IrUnsupportedException(TypeName(it.Content));
        }
    }

    /// <summary>Build a <see cref="Switch"/>. The grammar parses <c>case E:</c> /
    /// <c>default:</c> as statement-level labels whose body is the following
    /// statement (stacked labels nest: <c>case 0: case 1: stmt</c> is
    /// <c>CaseLabel(0, CaseLabel(1, stmt))</c>), so the body is a flat statement
    /// list with labels sprinkled in. Walk it, opening a new section whenever a
    /// label follows body statements and stacking consecutive labels into one
    /// section.</summary>
    private CStmt BuildSwitch(C.StmtSwitch s, SrcPos pos)
    {
        var subject = BuildExpr(s.Arg2);
        var raw = new List<Item>();
        if (s.Arg4.Content is C.Block b) { FlattenStmts(b.Arg2, raw.Add); }

        var sections = new List<SwitchSection>();
        var labels = new List<SwitchLabel>();
        var body = new List<CStmt>();
        var open = false;   // a section has been started (≥1 label seen)
        // goto labels fused onto a case label (`lbl: case 'Q': stmt` — legal C,
        // both name the same statement; chibi main.c). C# requires the label
        // AFTER the case labels, so they're deferred here and re-attached to the
        // section's first statement (the same program point).
        var pendingLabels = new List<string>();

        void Flush()
        {
            if (open || body.Count > 0) { sections.Add(new SwitchSection(labels, body)); }
            labels = new List<SwitchLabel>();
            body = new List<CStmt>();
            open = false;
        }

        void Walk(Item it)
        {
            switch (it.Content)
            {
                case C.CaseLabel cl:
                    if (body.Count > 0) { Flush(); }   // label after body → new section
                    open = true;
                    labels.Add(new SwitchLabel(RequireNoRuntimeIntrinsic(BuildExpr(cl.Arg1), "case label")));
                    Walk(cl.Arg3);
                    break;
                case C.CaseRangeLabel cl:
                    if (body.Count > 0) { Flush(); }
                    open = true;
                    labels.Add(BuildCaseRange(cl));
                    Walk(cl.Arg5);
                    break;
                case C.DefaultLabel dl:
                    if (body.Count > 0) { Flush(); }
                    open = true;
                    labels.Add(new SwitchLabel(null));
                    Walk(dl.Arg2);
                    break;
                case C.StmtLabel ls when LeadsToCase(ls.Arg2):
                    // Defer the goto label past the case labels it shares a
                    // statement with; the next plain statement picks it up.
                    pendingLabels.Add(Tok(ls.Arg0));
                    Walk(ls.Arg2);
                    break;
                default:
                    // Prelude declarations still introduce storage and names,
                    // even though case dispatch skips their initializer code.
                    // Keep an unlabeled section: a named goto can also reach
                    // statements here, so discarding all prelude code is wrong.
                    var st = BuildStmt(it);
                    for (var i = pendingLabels.Count - 1; i >= 0; i--)
                    {
                        st = new Labeled(pendingLabels[i], st) { Pos = st.Pos };
                    }
                    pendingLabels.Clear();
                    body.Add(st);
                    break;
            }
        }

        EnterCScope();
        foreach (var it in raw) { Walk(it); }
        Flush();
        ExitCScope();
        if ((_warnings & WarningFlags.ImplicitFallthrough) != 0) { CheckImplicitFallthrough(sections); }
        // `switch (setjmp(env)) { … }` — a value-capturing setjmp whose region is exactly
        // this switch. Rewrite the subject to a synthetic capture var reset to 0 and wrap
        // the switch in a goto-restart SetjmpCapture (real C's "returns twice"), so a
        // `longjmp(env, v)` re-runs the switch with the matching case reached.
        if (IsSetjmpCall(subject, out var env, out var call))
        {
            _setjmpCalls.Remove(call);
            var sym = _symbols.Declare(new Symbol { Name = "__sjval" + _setjmpSeq, Kind = SymKind.Var, Type = CType.Int, Storage = Storage.Auto });
            var vref = new VarRef(sym) { Type = CType.Int, IsLValue = true };
            var decl = new DeclStmt(new[] { new LocalDecl(sym, ZeroLit()) }) { Pos = pos };
            var sw = new Switch(vref, sections) { Pos = pos };
            var cap = new SetjmpCapture(env, vref, sw, _setjmpSeq++) { Pos = pos };
            return new Block(new CStmt[] { decl, cap }) { Pos = pos };
        }
        return new Switch(subject, sections) { Pos = pos };
    }

    /// <summary>gcc/clang <c>-Wimplicit-fallthrough</c> (opt-in): warn on a NON-EMPTY
    /// switch section that falls through into the next label without a C23
    /// <c>[[fallthrough]];</c> marker. The last section is exempt (nothing follows to
    /// fall INTO), and a genuinely empty section — stacked labels like
    /// <c>case 0: case 1:</c> — is merged into the next by <see cref="BuildSwitch"/>, so
    /// neither of those fires. A section that ends control flow (break/return/goto/
    /// <c>unreachable()</c>) doesn't fall through. The warning fires EXACTLY when the
    /// backend would synthesize an implicit <c>goto case</c> and no marker excused it —
    /// so it can't disagree with the emitted code. gcc-verbatim wording.</summary>
    private void CheckImplicitFallthrough(IReadOnlyList<SwitchSection> sections)
    {
        for (var i = 0; i < sections.Count - 1; i++)   // last section: nothing to fall INTO
        {
            if (sections[i].Labels.Count == 0) { continue; } // skipped switch prelude, not a case
            var body = sections[i].Body;
            if (body.Count == 0) { continue; }                  // empty (stacked labels) — fine
            var last = body[^1];
            if (EndsWithFallthrough(last)) { continue; }        // explicit [[fallthrough]]; — fine
            if (StmtTerminates(last)) { continue; }             // break/return/goto/unreachable — fine
            Diagnostics.Add(new Diagnostic(Severity.Warning, "this statement may fall through", last.Pos, _file));
        }
    }

    /// <summary>True when a statement's effective last statement is a
    /// <see cref="FallthroughMarker"/> — recursing into a trailing lone <c>{ … }</c>
    /// block so <c>case X: { …; [[fallthrough]]; }</c> is recognized as well as the
    /// brace-less <c>case X: …; [[fallthrough]];</c>. Mirrors the block-recursion in
    /// <see cref="StmtTerminates"/>.</summary>
    private static bool EndsWithFallthrough(CStmt s) => s switch
    {
        FallthroughMarker => true,
        Block b => b.Stmts.Count > 0 && EndsWithFallthrough(b.Stmts[^1]),
        _ => false,
    };

    /// <summary>Does control flow leave this statement without falling out the bottom?
    /// The IR-side mirror of <c>CSharpBackend.Terminates</c> (kept in step with it), used
    /// by the <c>-Wimplicit-fallthrough</c> check so the warning matches the code the
    /// backend actually synthesizes. <c>unreachable()</c> lowers to a <c>throw</c>, so a
    /// case ending in it terminates too.</summary>
    private static bool StmtTerminates(CStmt s) => s switch
    {
        Break or Continue or Return or Goto or ZigErrorThrow => true,
        ExprStmt es => CFlowFacts.TerminatesExpression(es.Expr),
        Block b => b.Stmts.Count > 0 && StmtTerminates(b.Stmts[^1]),
        If f => f.Else is { } e && StmtTerminates(f.Then) && StmtTerminates(e),
        Labeled l => StmtTerminates(l.Body),
        DeferGuard g => StmtTerminates(g.Body),
        _ => false,
    };

    /// <summary>True when an expression is (a paren-chain around) the C23
    /// <c>unreachable()</c> call — which both backends lower to a <c>throw</c>. Mirrors
    /// <c>CSharpBackend.IsUnreachableCall</c>.</summary>
    private static bool IsUnreachableExpr(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        return e is Call { Callee: "__dotcc_unreachable" };
    }

    /// <summary>True when a statement is a <c>case</c>/<c>default</c> label,
    /// possibly under a stack of goto labels (<c>a: b: case 1: stmt</c>) — the
    /// shape <see cref="BuildSwitch"/> must split so the goto labels land AFTER
    /// the case labels in the emitted section (C# label placement).</summary>
    private SwitchLabel BuildCaseRange(C.CaseRangeLabel label) => new(
        RequireNoRuntimeIntrinsic(BuildExpr(label.Arg1), "case range"),
        RequireNoRuntimeIntrinsic(BuildExpr(label.Arg3), "case range"));

    private static bool LeadsToCase(Item it) => it.Content switch
    {
        C.CaseLabel or C.CaseRangeLabel or C.DefaultLabel => true,
        C.StmtLabel ls => LeadsToCase(ls.Arg2),
        _ => false,
    };

    /// <summary>Recognise the <c>setjmp</c>/<c>longjmp</c> guard idiom in an
    /// <c>if</c> and desugar it to a <see cref="SetjmpGuard"/>. Returns null when
    /// the condition is not a setjmp guard (the caller then builds a plain <see
    /// cref="If"/>). Recognition runs on the already-built IR — never on emitted
    /// text:
    /// <list type="bullet">
    ///   <item><c>if (setjmp(env)) recovery [else normal]</c> — setjmp is truthy
    ///     ONLY on the longjmp re-entry, so the then-branch is the recovery.</item>
    ///   <item><c>if (setjmp(env) == 0) normal [else recovery]</c> — the compare
    ///     is true on the direct (zero) return, so the then-branch is normal.</item>
    ///   <item><c>if (setjmp(env) != 0) recovery [else normal]</c> — the inverse.</item>
    /// </list></summary>
    private CStmt? SetjmpGuardOf(CExpr cond, CStmt then, CStmt? els, SrcPos pos)
    {
        if (SignalJumpShortCircuitGuardOf(cond, then, els, pos) is { } conditional) return conditional;
        if (SetjmpNegatedGuardOf(cond, then, els, pos) is { } negated) return negated;
        if (SetjmpAssignmentGuardOf(cond, then, els, pos) is { } capture) return capture;
        // Bare `if (setjmp(env)) …` — truthy only on the longjmp re-entry, so the
        // then-branch is the recovery (catch) and the absent/else side is the
        // normal (try) path.
        if (IsSetjmpCall(cond, out var bareEnv, out var bareCall))
        {
            _setjmpCalls.Remove(bareCall);
            return new SetjmpGuard(bareEnv, TryBody: els, CatchBody: then) { Pos = pos };
        }
        // `setjmp(env) == 0` / `!= 0`, either operand order.
        if (cond is Binary { Op: BinOp.Eq or BinOp.Ne } b)
        {
            CExpr? env = null;
            Call? call = null;
            if (IsSetjmpCall(b.Left, out var e1, out var c1) && IsZeroLit(b.Right)) { env = e1; call = c1; }
            else if (IsSetjmpCall(b.Right, out var e2, out var c2) && IsZeroLit(b.Left)) { env = e2; call = c2; }
            if (env is not null && call is not null)
            {
                _setjmpCalls.Remove(call);
                // `== 0` is true on the direct (zero) return; `!= 0` is true on the
                // re-entry. The "true on direct return" branch is the try (normal)
                // body; the other is the catch (recovery).
                var trueOnDirect = b.Op == BinOp.Eq;
                var tryBody = trueOnDirect ? then : els;
                var catchBody = trueOnDirect ? els : then;
                return new SetjmpGuard(env, tryBody, catchBody) { Pos = pos };
            }
        }
        return null;
    }

    /// <summary>True when the name <c>setjmp</c> is shadowed by a local variable/parameter in
    /// the current scope — then a <c>setjmp(...)</c> call is an ordinary indirect call through
    /// that variable (e.g. a function pointer named <c>setjmp</c>, chibi/Lua-style), NOT the libc
    /// <c>setjmp</c>, so none of the setjmp recognition/rejection applies to it.</summary>
    private bool SetjmpShadowed() => _symbols.Resolve("setjmp") is { Kind: SymKind.Var or SymKind.Param };

    /// <summary>True when <paramref name="e"/> is a direct call to the libc <c>setjmp</c>
    /// (parens peeled, and not shadowed by a local of that name); yields the env-token argument
    /// expression and the <see cref="Call"/> node itself (so the recogniser can claim it out of
    /// <see cref="_setjmpCalls"/>).</summary>
    private bool IsSetjmpCall(CExpr e, out CExpr env, out Call call)
    {
        while (e is Paren p) { e = p.Inner; }
        if (e is Call { Callee: "setjmp", Args: { Count: 1 } a } c && !SetjmpShadowed())
        {
            env = a[0];
            call = c;
            return true;
        }
        if (e is Call { Args: { Count: 2 } } signal && IsSignalSetjmpCall(signal))
        {
            env = SignalJumpEnvironment(signal);
            call = signal;
            return true;
        }
        env = null!;
        call = null!;
        return false;
    }

    /// <summary>True for the integer literal <c>0</c> (parens peeled) — the RHS of
    /// a recognised <c>setjmp(env) == 0</c> guard.</summary>
    private static bool IsZeroLit(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        return e is LitInt { Value: 0 };
    }

    /// <summary>The <c>int</c>-typed literal <c>0</c> — the value a captured setjmp
    /// starts at (its direct return) before the goto-restart body re-runs it.</summary>
    private static CExpr ZeroLit() => new LitInt("0", 0) { Type = CType.Int };

    /// <summary>Recognise a VALUE-CAPTURING <c>setjmp</c> at block level and desugar the
    /// capture PLUS the rest of the block into a goto-restart <see cref="SetjmpCapture"/>:
    /// <list type="bullet">
    ///   <item><c>T r = setjmp(env); …rest…</c> — the decl becomes <c>T r = 0;</c>, and the
    ///     rest of the block is the re-runnable body.</item>
    ///   <item><c>r = setjmp(env); …rest…</c> — same, for a pre-declared simple <c>r</c>
    ///     (a VarRef target only; a side-effecting lvalue is left as a stray → rejected).</item>
    /// </list>
    /// The rest re-runs on each matching <c>longjmp</c> with <c>r</c> holding the jump value, so
    /// the <c>switch</c>/<c>if</c> on <c>r</c> in the rest reaches the recovery path — real C's
    /// "returns twice". Recurses so a SECOND value-capture in the same block nests cleanly.
    /// The bare <c>switch (setjmp(env))</c> form is handled where the switch is built
    /// (<see cref="BuildSwitch"/>), since its region is self-contained.</summary>
    private List<CStmt> RewriteSetjmpCaptures(List<CStmt> stmts)
    {
        for (var i = 0; i < stmts.Count; i++)
        {
            // An assignment inside an if condition retains its handler for the
            // remainder of this block, just like a standalone value capture.
            if (stmts[i] is Seq { Stmts: [var resetGuard, SetjmpCapture guard] })
            {
                var tail = RewriteSetjmpCaptures(stmts.GetRange(i + 1, stmts.Count - i - 1));
                var result = stmts.GetRange(0, i);
                result.Add(resetGuard);
                tail.Insert(0, guard.Body);
                result.Add(guard with { Body = new Block(tail) { Pos = guard.Pos } });
                return result;
            }
            // Shape #1: `T r = setjmp(env);` (a sole-declarator decl).
            if (stmts[i] is DeclStmt { Decls: { Count: 1 } ds } declStmt
                && ds[0].Init is { } init && IsSetjmpCall(init, out var env1, out var call1))
            {
                _setjmpCalls.Remove(call1);
                var target = new VarRef(ds[0].Sym) { Type = ds[0].Sym.Type, IsLValue = true };
                var reset = declStmt with { Decls = new[] { ds[0] with { Init = ZeroLit() } } };
                return BuildCaptureTail(stmts, i, env1, target, reset);
            }
            // Shape #2: `r = setjmp(env);` into a pre-declared SIMPLE var (VarRef only —
            // a Member/Index/Deref target could double-evaluate a side effect across the
            // reset + the catch write, so it's left unrecognised and rejected loudly).
            if (stmts[i] is ExprStmt { Expr: Assign { CompoundOp: null, Target: VarRef tgt, Value: { } rhs } } es
                && IsSetjmpCall(rhs, out var env2, out var call2))
            {
                _setjmpCalls.Remove(call2);
                var reset = es with { Expr = new Assign(null, tgt, ZeroLit()) { Type = tgt.Type, Pos = es.Pos } };
                return BuildCaptureTail(stmts, i, env2, tgt, reset);
            }
        }
        return stmts;
    }

    /// <summary>Build the <c>pre… ; reset ; SetjmpCapture(rest)</c> statement list for a
    /// value-capturing setjmp found at index <paramref name="i"/>. The rest of the block
    /// (statements after the capture) is recursively rewritten — so nested captures nest —
    /// and becomes the re-runnable body.</summary>
    private List<CStmt> BuildCaptureTail(List<CStmt> stmts, int i, CExpr env, CExpr target, CStmt reset)
    {
        var pos = stmts[i].Pos;
        var tail = RewriteSetjmpCaptures(stmts.GetRange(i + 1, stmts.Count - i - 1));
        var result = stmts.GetRange(0, i);
        var resetAfterArm = reset is ExprStmt;
        if (!resetAfterArm) result.Add(reset);
        result.Add(new SetjmpCapture(env, target, new Block(tail) { Pos = pos }, _setjmpSeq++)
            { Pos = pos, ResetTargetAfterArm = resetAfterArm });
        return result;
    }

    /// <summary>A declaration in statement position. The grammar wraps the
    /// concrete declaration kind (plain, array, fn-ptr, …) inside
    /// <c>StmtDecl.Arg0</c>; dispatch on it.</summary>
    private CStmt BuildDeclStmt(Item it) => BuildOrderedLocalDeclaration(it) ?? (it.Content switch
    {
        C.Decl => BuildDecl(it),
        // `auto x = E;` (C23 type inference) and `auto Type x …` (redundant
        // pre-C23 storage class). See BuildDeclAutoInfer / BuildDeclList.
        C.DeclAutoInfer d => BuildDeclAutoInfer(d.Arg0, d.Arg1, d.Arg3),
        C.DeclAutoInferAttributed d => BuildDeclAutoInfer(d.Arg0, d.Arg1, d.Arg4, attributes: d.Arg2),
        C.DeclConstAutoInfer d => BuildDeclAutoInfer(d.Arg1, d.Arg2, d.Arg4, TypeQual.Const),
        C.DeclConstAutoInferAttributed d => BuildDeclAutoInfer(d.Arg1, d.Arg2, d.Arg5, TypeQual.Const, d.Arg3),
        C.DeclAutoStorage d => BuildDeclList(d.Arg1, d.Arg2),
        C.DeclRegisterStorage d => BuildDeclList(d.Arg1, d.Arg2),
        C.DeclFunctionProto d => BuildBlockFunctionPrototype(d.Arg0),
        C.DeclExternFunctionProto d => BuildBlockFunctionPrototype(d.Arg1),
        C.DeclExternObject d => BuildBlockExternObjects(d.Arg1, d.Arg2),
        C.DeclLocalTypedefFunction d => BuildLocalFunctionTypedef(d.Arg1),
        C.DeclLocalTypedefAlias d => BuildLocalTypedefList(d.Arg1, d.Arg2),
        C.DeclLocalTypedefPreAttributedAlias d => BuildLocalTypedefList(d.Arg2, d.Arg3, d.Arg1),
        C.DeclLocalTypedefFnPtr d => BuildLocalTypedef(d.Arg4, FnPtrType(d.Arg1, d.Arg7)),
        C.DeclLocalTypedefFnPtrNoArgs d => BuildLocalTypedef(d.Arg4, FnPtrType(d.Arg1, null)),
        // `char s[] = "hi";` (implicit size) / `char buf[N] = "hi";` (explicit, zero-padded).
        C.DeclCharArrStr d => BuildDeclCharArrStr(d.Arg0, d.Arg1, null, d.Arg5),
        C.DeclCharArrStrSized d => BuildDeclCharArrStr(d.Arg0, d.Arg1, CharArrSize(d.Arg2), d.Arg4),
        C.DeclU16CharArrStr d => BuildDeclCharArrStr(d.Arg0, d.Arg1, null, d.Arg5, wide: true),
        C.DeclU16CharArrStrSized d => BuildDeclCharArrStr(d.Arg0, d.Arg1, CharArrSize(d.Arg2), d.Arg4, wide: true),
        C.DeclWCharArrStr d => BuildDeclCharArrStr(d.Arg0, d.Arg1, null, d.Arg5, wide: true),
        C.DeclWCharArrStrSized d => BuildDeclCharArrStr(d.Arg0, d.Arg1, CharArrSize(d.Arg2), d.Arg4, wide: true),
        C.DeclU32CharArrStr d => BuildDeclCharArrStr(d.Arg0, d.Arg1, null, d.Arg5, wide: true),
        C.DeclU32CharArrStrSized d => BuildDeclCharArrStr(d.Arg0, d.Arg1, CharArrSize(d.Arg2), d.Arg4, wide: true),
        C.DeclU8CharArrStr d => BuildDeclCharArrStr(d.Arg0, d.Arg1, null, d.Arg5, wide: true),
        C.DeclU8CharArrStrSized d => BuildDeclCharArrStr(d.Arg0, d.Arg1, CharArrSize(d.Arg2), d.Arg4, wide: true),
        C.DeclStructInit d => BuildDeclStructInit(d.Arg0, d.Arg1, d.Arg4),
        // `T x = { .field = … };` — C99 designated struct/union initializer.
        C.DeclStructDesignated d => BuildDeclStructInit(d.Arg0, d.Arg1, d.Arg4, designated: true),
        // `T x = {};` — C23 empty initializer (zero value).
        C.DeclEmptyInit d => Gated(_gate?.GnuExtensions == true ? 1990 : 2023, "empty initializer", d.Arg1,
            BuildDeclStructInit(d.Arg0, d.Arg1, null)),
        C.DeclArr d => BuildArrDecl(d.Arg0, d.Arg1, d.Arg2, null, implicitSize: false),
        C.DeclArrEmptyInit d => BuildArrDecl(d.Arg0, d.Arg1, d.Arg2, null, implicitSize: false),
        C.DeclArrInit d => BuildArrDecl(d.Arg0, d.Arg1, d.Arg2, d.Arg5, implicitSize: false),
        C.DeclArrInitImplicit d => BuildArrDecl(d.Arg0, d.Arg1, null, d.Arg6, implicitSize: true),
        C.DeclArrInitOuterImplicit d => BuildArrDecl(d.Arg0, d.Arg1, d.Arg4, d.Arg7, implicitSize: true, inferOuter: true),
        // Pointer-to-array `T (*p)[N]` [= init] — a row pointer (multi-dim machinery).
        C.DeclPtrToArr d => BuildPtrToArr(d.Arg0, d.Arg3, d.Arg5, null),
        C.DeclPtrToArrInit d => BuildPtrToArr(d.Arg0, d.Arg3, d.Arg5, d.Arg7),
        // Local function-pointer variable: `Ret (*name)(params)` [= init].
        C.DeclCallback d => BuildLocalCallback(d.Arg0, null),
        C.DeclCallbackInit d => BuildLocalCallback(d.Arg0, d.Arg2),
        C.DeclCallbackArrayInit d => BuildLocalCallback(d.Arg0, d.Arg3, braces: true),
        _ => throw new IrUnsupportedException(TypeName(it.Content)),
    });

    /// <summary>Per-translation-unit counter giving each function-scope
    /// <c>static</c> local a program-unique backing-field name. The CS0136
    /// per-function rename can't serve here — two functions' same-named statics
    /// become two fields of the SAME generated globals struct.</summary>
    private int _staticLocalSeq;

    /// <summary>A function-scope <c>static</c> local (<c>static int counter = 0;</c>).
    /// Its storage is program-lifetime, so it lowers to a once-initialized static
    /// field of the generated globals struct (a <see cref="GlobalVar"/> with a mangled,
    /// program-unique name); references resolve to that field via an alias symbol
    /// in the function's scope. The statement itself emits nothing.</summary>
    private CStmt BuildStmtStaticDecl(C.StmtStaticDecl n) => BuildStaticLocalDecls(n.Arg1, n.Arg2);

    private CStmt BuildStaticLocalDecls(Item typeItem, Item declarators, Item? attributes = null)
    {
        _sawThreadLocalSpec = false;
        var placement = attributes is null ? (Alignment: 0, Section: (string?)null) : ReadGnuObjectAttributes(attributes, allowSection: true);
        _resolvedSection = MergeSections(_resolvedSection, placement.Section);
        WalkDeclList(typeItem, declarators, (name, initItem, type) =>
        {
            if (type.Unqualified is CType.Array array)
            {
                RequireCompleteObject(type, "static local array '" + name + "'");
                var dimensions = new List<int>();
                var total = 1;
                for (CType current = array; current.Unqualified is CType.Array dimension; current = dimension.Element)
                {
                    var count = dimension.Count ?? throw new IrUnsupportedException("static-local array requires constant bounds");
                    dimensions.Add(count);
                    total = checked(total * count);
                }
                var element = array.FlatElement;
                var initializer = initItem is { } values
                    ? new PinnedArray(element, BuildArrayElems(element, dimensions, ParseInitList(values)), null) { Type = new CType.Pointer(element) }
                    : new PinnedArray(element, null, new LitInt(total.ToString(System.Globalization.CultureInfo.InvariantCulture), total) { Type = CType.Int }) { Type = new CType.Pointer(element) };
                AddGlobalArray(name, type, initializer, $"{_symbols.Escape(name)}__s{_staticLocalSeq++}",
                    Math.Max(placement.Alignment, DeclarationAlignment(typeItem, type)), _sawThreadLocalSpec);
                return;
            }
            var sym = new Symbol
            {
                Name = name, Kind = SymKind.Var, Type = type,
                Alignment = Math.Max(placement.Alignment, DeclarationAlignment(typeItem, type)),
                Storage = Storage.Static, IsGlobal = true, IsThreadLocal = _sawThreadLocalSpec,
                TargetName = $"{_symbols.Escape(name)}__s{_staticLocalSeq++}",
            };
            CExpr? slInit = null;
            if (initItem is { } ii) { slInit = BuildStaticAggregateInitializer(sym.Type, () => BuildDeclaratorInitializer(sym.Type, ii)); EnsureNotEmbed(slInit); CheckQualifierDiscard(slInit, sym.Type, SrcPos.From(ii), "initialization"); }
            RegisterStaticLocal(sym, slInit);
        }, staticLocal: true, allowPlacement: true);
        return new DeclStmt(System.Array.Empty<LocalDecl>());
    }

    /// <summary>File-scope <c>static T x = { … };</c> — a once-initialised
    /// globals-struct field with a positional aggregate initializer.</summary>
    private void BuildGlobalStructInit(Item typeItem, Item nameItem, Item? initListItem,
        int alignment = 0, string? section = null)
    {
        _sawThreadLocalSpec = false;
        if (initListItem is null && _gate?.GnuExtensions != true) Gate(2023, "empty initializer", nameItem);
        var type = ResolveType(typeItem);
        var position = SrcPos.From(nameItem);
        var declaration = RegisterScalarGlobal(new Symbol
        {
            Name = Tok(nameItem), Alignment = Math.Max(alignment, DeclarationAlignment(typeItem, type)),
            Kind = SymKind.Var, Type = type, Storage = Storage.Static, IsGlobal = true,
            IsThreadLocal = _sawThreadLocalSpec,
        }, position, section);
        if (declaration is null) return;
        CExpr initializer;
        if (type.Unqualified is CType.Array array)
        {
            var dimensions = new List<int>();
            bool inferOuter = array.Count is null;
            for (CType current = inferOuter ? array.Element : array; current.Unqualified is CType.Array dimension; current = dimension.Element)
                dimensions.Add(dimension.Count ?? throw new IrUnsupportedException("initialized array typedef requires complete constant bounds"));
            var element = array.FlatElement;
            var items = initListItem is null ? [] : ParseInitList(initListItem);
            IReadOnlyList<int>? shape = inferOuter && dimensions.Count == 0 ? null
                : inferOuter ? InferOuterArrayDimensions(element, dimensions, items) : dimensions;
            var values = BuildArrayElems(element, shape, items);
            if (inferOuter)
                declaration.Symbol.Type = (shape is null ? new CType.Array(element, values.Count)
                    : MakeArrayType(element, shape)).WithQuals(type.Quals);
            initializer = new PinnedArray(element, values, null)
                { Type = new CType.Pointer(element) };
        }
        else initializer = initListItem is null ? new DefaultLit { Type = type }
            : BuildStaticAggregateInitializer(type, () => BuildAggregateInit(type, initListItem));
        ValidateThreadAggregateInitializer(declaration.Symbol, initializer);
        DefineRegisteredGlobal(declaration, initializer, hasInitializer: true, position);
    }

    /// <summary>Block-scope <c>static T x = { … };</c> — like a global aggregate
    /// init, but with a program-unique mangled name and an alias symbol so the
    /// function body's references resolve to the hoisted field.</summary>
    private CStmt BuildStmtStaticStructInit(Item typeItem, Item nameItem, Item initializer, bool designated)
    {
        var type = ResolveStaticLocalType(typeItem);
        var threadLocal = _sawThreadLocalSpec;
        var sym = new Symbol
        {
            Name = Tok(nameItem), Kind = SymKind.Var, Type = type,
            Alignment = DeclarationAlignment(typeItem, type),
            Storage = Storage.Static, IsGlobal = true, IsThreadLocal = threadLocal,
            TargetName = $"{_symbols.Escape(Tok(nameItem))}__s{_staticLocalSeq++}",
        };
        _symbols.DeclareAlias(sym);
        var init = BuildStaticAggregateInitializer(type, () => designated ? BuildStructDesignated(type, initializer) : BuildAggregateInit(type, initializer));
        RegisterStaticLocal(sym, init);
        return new DeclStmt(System.Array.Empty<LocalDecl>());
    }

    private CStmt BuildLocalFunctionTypedef(Item signature)
    {
        var sig = ExtractFnSig(signature);
        _symbols.Declare(new Symbol { Name = sig.Name, Kind = SymKind.Typedef, Type = FunctionTypedefType(sig), Storage = Storage.Typedef });
        return new Seq(System.Array.Empty<CStmt>());
    }

    private CStmt BuildBlockFunctionPrototype(Item signature)
    {
        RegisterProto(signature, blockScope: true);
        return new Seq(System.Array.Empty<CStmt>());
    }

    private CStmt BuildBlockExternObjects(Item typeItem, Item declarators)
    {
        _sawConstexprSpec = false;
        WalkDeclList(typeItem, declarators, (name, initializer, type) =>
        {
            if (initializer is not null)
                throw new IrUnsupportedException("block-scope extern object '" + name + "' cannot have an initializer");
            if (_sawConstexprSpec)
                throw new IrUnsupportedException("block-scope extern object cannot be constexpr");
            if (type.Unqualified is CType.Func { IsFunctionType: true } functionType)
            {
                RegisterTypedefFunction(name, functionType, null, typeItem);
                return;
            }
            var visible = _symbols.Resolve(name);
            if (visible is { Kind: SymKind.Func })
                throw new IrUnsupportedException("block-scope extern object conflicts with function '" + name + "'");
            var candidate = new Symbol { Name = name, Kind = SymKind.Var, Type = type,
                Storage = Storage.Extern, IsGlobal = true, IsThreadLocal = _sawThreadLocalSpec,
                Alignment = DeclarationAlignment(typeItem, type), TargetName = _symbols.Escape(name) };
            var key = ScalarGlobalKey(name, Storage.Extern);
            if (_scalarGlobals.TryGetValue(key, out var declaration))
            {
                if (!CompatibleGlobalTypes(declaration.Symbol.Type, type)
                    || declaration.Symbol.IsThreadLocal != candidate.IsThreadLocal)
                    throw new IrUnsupportedException("conflicting types or storage for block-scope extern object '" + name + "'");
                declaration.Symbol.Alignment = Math.Max(declaration.Symbol.Alignment, candidate.Alignment);
                _symbols.DeclareAlias(declaration.Symbol);
            }
            else if (visible is { Kind: SymKind.Var, IsGlobal: true } && !_internalGlobals.Contains(visible))
            {
                // Array/other global declarations may use a different storage
                // registry. Preserve the visible object's identity and linkage.
                if (!CompatibleGlobalTypes(visible.Type, type))
                    throw new IrUnsupportedException("conflicting types for block-scope extern object '" + name + "'");
                _symbols.DeclareAlias(visible);
            }
            else
            {
                // Register the linkage identity without adding a file-scope name
                // or defining any storage. DeclareAlias deliberately skips local
                // shadow renaming, so separate object fragments refer to the same
                // external name even when an automatic variable hides it here.
                NameRegisteredGlobal(candidate, key);
                _scalarGlobals.Add(key, new ScalarGlobalDeclaration(candidate));
                _symbols.DeclareAlias(candidate);
            }
        }, staticLocal: true); // permits explicit extern _Thread_local storage
        return new Seq(System.Array.Empty<CStmt>());
    }

    private CStmt BuildLocalTypedef(Item nameItem, CType type)
    {
        // The existing symbol table restores an outer alias when a block ends.
        // A typedef itself has no runtime storage or emitted declaration.
        _symbols.Declare(new Symbol { Name = Tok(nameItem), Kind = SymKind.Typedef, Type = type, Storage = Storage.Typedef });
        return new Seq(System.Array.Empty<CStmt>());
    }

    private (Item ReturnType, Item Name, CType Type) CallbackDeclarator(Item declarator, bool staticLocal = false)
    {
        var (returnType, arrayName, parameters) = declarator.Content switch
        {
            C.FnPtrArrayDeclarator d => (d.Arg0, d.Arg3, (Item?)d.Arg6),
            C.FnPtrArrayDeclaratorNoArgs d => (d.Arg0, d.Arg3, (Item?)null),
            _ => throw new IrUnsupportedException(TypeName(declarator.Content)),
        };
        var resolvedReturn = staticLocal ? ResolveStaticLocalType(returnType) : ResolveType(returnType);
        var (name, type) = QualifyPointerDeclarator(arrayName, FnPtrType(resolvedReturn, parameters));
        return (returnType, name, type);
    }

    private static (Item Name, TypeQual Quals) QualifiedCallbackName(Item arrayName)
    {
        var quals = TypeQual.None;
        while (true)
        {
            switch (arrayName.Content)
            {
                case C.FnPtrArrayNameConst q: quals |= TypeQual.Const; arrayName = q.Arg1; continue;
                case C.FnPtrArrayNameVolatile q: quals |= TypeQual.Volatile; arrayName = q.Arg1; continue;
            }
            break;
        }
        return (arrayName, quals);
    }

    private StructField BuildCallbackMember(Item declarator)
    {
        var (returnType, name, callback) = CallbackDeclarator(declarator);
        var (identifier, type) = name.Content switch
        {
            C.FnPtrScalarName scalar => (scalar.Arg0, callback),
            C.FnPtrArrayNameSized array => (array.Arg0,
                MakeArrayType(callback, TryConstDims(array.Arg1)
                    ?? throw new IrUnsupportedException("non-constant callback member array bound"))),
            _ => throw new IrUnsupportedException("callback member requires a name and fixed array bounds"),
        };
        return new StructField(Tok(identifier), type, Alignment: DeclarationAlignment(returnType, type));
    }

    private void BuildAttributedGlobalCallback(Item result, Item attributes, Item name, Item? parameters)
    {
        _sawThreadLocalSpec = false;
        var callback = FnPtrType(result, parameters);
        var placement = ReadGnuObjectAttributes(attributes, allowSection: true);
        DeclareGlobalCallback(name, callback, Math.Max(DeclarationAlignment(result, callback), placement.Alignment),
            null, isExtern: false, placement.Section);
    }

    private void DeclareGlobalCallback(Item name, CType callback, int alignment,
        Item? initItem, bool isExtern, string? section = null)
    {
        var declaration = RegisterScalarGlobal(new Symbol
        {
            Name = Tok(name), Kind = SymKind.Var, Storage = isExtern ? Storage.Extern : Storage.Static,
            IsGlobal = true, IsThreadLocal = _sawThreadLocalSpec, Type = callback, Alignment = alignment,
        }, SrcPos.From(name), section);
        if (declaration is not null && !isExtern)
        {
            var initializer = initItem is { } value ? BuildExpr(value) : null;
            DefineRegisteredGlobal(declaration, initializer, initItem is not null, SrcPos.From(name));
        }
    }

    private void BuildGlobalFnPtrArray(Item declarator, Item? initItem, bool scalarInitializer = false, bool isExtern = false,
        int explicitAlignment = 0, string? section = null)
    {
        _sawThreadLocalSpec = false;
        var (returnType, arrayName, callback) = CallbackDeclarator(declarator);
        if (arrayName.Content is C.FnPtrScalarName scalar)
        {
            if (initItem != null && !scalarInitializer)
                throw new IrUnsupportedException("brace initializer for a scalar function pointer");
            DeclareGlobalCallback(scalar.Arg0, callback, DeclarationAlignment(returnType, callback), initItem, isExtern);
            return;
        }
        if (scalarInitializer)
            throw new IrUnsupportedException("non-braced initializer for a function pointer array");
        var (name, dimensions) = arrayName.Content switch
        {
            C.FnPtrArrayNameImplicit a => (a.Arg0, (Item?)null),
            C.FnPtrArrayNameImplicitOuter a => (a.Arg0, (Item?)a.Arg3),
            C.FnPtrArrayNameSized a => (a.Arg0, (Item?)a.Arg1),
            _ => throw new IrUnsupportedException(TypeName(arrayName.Content)),
        };
        var element = callback;
        var threadLocal = _sawThreadLocalSpec;
        var alignment = Math.Max(explicitAlignment, DeclarationAlignment(returnType, element));
        var inferOuter = arrayName.Content is C.FnPtrArrayNameImplicitOuter;
        if (isExtern && inferOuter) throw new IrUnsupportedException("extern callback array with an incomplete outer dimension");
        if (isExtern) BuildExternArr(element, name, dimensions, threadLocal);
        else if (initItem is null && arrayName.Content is C.FnPtrArrayNameImplicit && section is null)
            DeclareTentativeArray(element, name, threadLocal, alignment);
        else BuildGlobalArr(element, name, dimensions, initItem, null, inferOuter: inferOuter,
            alignment: alignment, threadLocal: threadLocal, section: section);
    }

    private CStmt BuildLocalCallback(Item declarator, Item? initializer, bool braces = false)
    {
        var (returnType, name, callback) = CallbackDeclarator(declarator);
        if (name.Content is C.FnPtrScalarName scalar)
        {
            if (braces) throw new IrUnsupportedException("braced scalar callback initializer");
            return BuildFnPtrLocal(returnType, scalar.Arg0, callback, initializer);
        }
        if (initializer is not null && !braces)
            throw new IrUnsupportedException("callback array initializer requires braces");
        var (identifier, dimensions) = name.Content switch
        {
            C.FnPtrArrayNameImplicit array => (array.Arg0, (Item?)null),
            C.FnPtrArrayNameImplicitOuter array => (array.Arg0, (Item?)array.Arg3),
            C.FnPtrArrayNameSized array => (array.Arg0, (Item?)array.Arg1),
            _ => throw new IrUnsupportedException(TypeName(name.Content)),
        };
        var inferOuter = name.Content is C.FnPtrArrayNameImplicitOuter;
        if ((dimensions is null || inferOuter) && initializer is null)
            throw new IrUnsupportedException("local callback array requires complete bounds or an initializer");
        var element = callback;
        return BuildArrDecl(element, identifier, dimensions, initializer, dimensions is null || inferOuter, inferOuter: inferOuter,
            alignment: DeclarationAlignment(returnType, element));
    }

    private DeclStmt BuildFnPtrLocal(Item retItem, Item nameItem, CType type, Item? initItem)
    {
        var init = initItem is { } ii ? BuildExpr(ii) : null;
        // Propagate a dlsym-sourced native calling-convention marker from the
        // initializer onto the declared fn-ptr type, so the canonical idiom
        //     int (*fn)(int) = (int(*)(int))dlsym(h, "add");  fn(5);
        // calls `fn` through delegate* unmanaged[Cdecl]. Calls render unchanged —
        // C# picks the calli convention from the variable's (now-native) type.
        if (init?.Type is CType.Func { IsNativeCallConv: true } && type is CType.Func { IsNativeCallConv: false } function)
        {
            type = function with { IsNativeCallConv = true };
        }
        var sym = _symbols.Declare(new Symbol { Name = Tok(nameItem), Kind = SymKind.Var, Type = type, Storage = Storage.Auto,
            Alignment = DeclarationAlignment(retItem, type) });
        return new DeclStmt(new[] { new LocalDecl(sym, init) });
    }

    private CStmt BuildDecl(Item declItem)
    {
        if (declItem.Content is not C.Decl decl) { throw new IrUnsupportedException(TypeName(declItem.Content)); }
        return BuildDeclList(decl.Arg0, decl.Arg1);
    }

    /// <summary>Build a <c>Type DeclItemList</c> declaration into a
    /// <see cref="DeclStmt"/>. Shared by the plain form (<c>int x, y;</c>) and the
    /// redundant pre-C23 storage-class form (<c>auto int z;</c>), which differ
    /// only in the dropped <c>auto</c> keyword.</summary>
    private CStmt BuildDeclList(Item typeItem, Item listItem)
    {
        var (declarationCleanup, declarationAlignment) = PeelCleanupAttributes(ref typeItem);
        // Most declarations are all-scalar → one DeclStmt (the historical shape).
        // An ARRAY declarator in the list (`char *str=NULL, numbuf[LEN];`) lowers
        // to its own ArrayDecl (stackalloc) interleaved in source order; the whole
        // statement then becomes a brace-less Seq so the names share the enclosing
        // scope.
        var stmts = new List<CStmt>();
        var scalars = new List<LocalDecl>();
        void Flush()
        {
            if (scalars.Count > 0) { stmts.Add(new DeclStmt(scalars.ToArray())); scalars.Clear(); }
        }
        _sawConstexprSpec = false; // consumed below (C23 allows block-scope constexpr)
        WalkDeclList(typeItem, listItem, (name, initItem, type) =>
        {
            if (type.Unqualified is CType.Func { IsFunctionType: true } functionType)
            {
                RegisterTypedefFunction(name, functionType, initItem, typeItem);
                return;
            }
            RequireCompleteObject(type, "local object '" + name + "'");
            if (type.Unqualified is CType.Array)
            {
                if (_sawConstexprSpec)
                {
                    throw new IrUnsupportedException(
                        $"'{name}': only integer constexpr objects are supported (float/pointer/struct/array constexpr is not built yet)");
                }
                Flush();
                stmts.Add(BuildFixedLocalArray(name, type,
                    Math.Max(declarationAlignment, DeclarationAlignment(typeItem, type)), initItem));
                return;
            }
            var sym = _symbols.Declare(new Symbol
            {
                Name = name, Alignment = Math.Max(declarationAlignment, DeclarationAlignment(typeItem, type)),
                Kind = SymKind.Var, Storage = Storage.Auto,
                // const-qualified for the same write-to-const coverage as the
                // file-scope form.
                Type = _sawConstexprSpec ? type.WithQuals(TypeQual.Const) : type,
                IsConstexpr = _sawConstexprSpec,
            });
            CExpr? sInit = null;
            if (initItem is { } ii) { sInit = BuildDeclaratorInitializer(sym.Type, ii); EnsureNotEmbed(sInit); CheckQualifierDiscard(sInit, sym.Type, SrcPos.From(ii), "initialization"); }
            if (sym.IsConstexpr) { BindConstexpr(sym, sInit, SrcPos.From(typeItem)); }
            else RecordLocalInitializer(sym, sInit);
            scalars.Add(new LocalDecl(sym, sInit));
        }, registerCleanup: (name, cleanup) =>
        {
            if (scalars.Count == 0 || scalars[^1].Sym.Name != name)
            {
                if (stmts.LastOrDefault() is not ArrayDecl array || array.Sym.Name != name)
                    throw new IrUnsupportedException("GNU cleanup requires an automatic object");
                stmts[^1] = AddCleanup(array, cleanup);
                return;
            }
            var local = scalars[^1];
            scalars.RemoveAt(scalars.Count - 1);
            Flush();
            stmts.Add(AddCleanup(new DeclStmt([local]), cleanup));
        });
        Flush();
        CStmt built = stmts.Count == 1 ? stmts[0] : new Seq(stmts);
        return declarationCleanup is null ? built : AddCleanup(built, declarationCleanup);
    }

    /// <summary>Interpret each list initializer against its own declarator type.
    /// A brace list is not an expression: retain its shape until the target type
    /// distinguishes an aggregate from a scalar or pointer initialization.</summary>
    private CExpr BuildDeclaratorInitializer(CType type, Item initializer) => initializer.Content switch
    {
        C.InitListOne or C.InitListCons or C.InitListMember or C.InitListAfterMembers or C.InitListTrail =>
            BuildFieldInitializer(type, new InitGroup(ParseInitList(initializer))),
        C.MemberInitListOne or C.MemberInitListCons or C.MemberInitListTrail =>
            BuildStructDesignated(type, initializer),
        C.DeclItemListEmptyHead or C.DeclItemTailEmptyInit or C.DeclItemGnuAttributesEmpty or C.MemberInitEmpty =>
            Gated(_gate?.GnuExtensions == true ? 1990 : 2023, "empty initializer", initializer,
                BuildFieldInitializer(type, new InitGroup(System.Array.Empty<Init>()))),
        _ when type.Unqualified is CType.Array =>
            BuildFieldInitializer(type, new InitVal(BuildExpr(initializer))),
        _ => BuildExpr(initializer),
    };

    /// <summary>C23 type inference — <c>auto x = E;</c> deduces <c>x</c>'s type
    /// from its initializer. The IR already synthesizes a <see cref="CType"/> on
    /// every expression, so the declared symbol simply takes the initializer's
    /// type and lowers like any scalar local (codegen prints the inferred C#
    /// type). gcc <c>__auto_type</c> / C++ <c>auto</c> / C# <c>var</c> shape.</summary>
    private DeclStmt BuildDeclAutoInfer(Item keyword, Item name, Item initializer,
        TypeQual qualifiers = default, Item? attributes = null)
    {
        var gnu = Tok(keyword) == "__auto_type";
        if (!gnu) Gate(2023, "auto` type inference", name);
        var init = BuildExpr(initializer);
        EnsureNotEmbed(init);
        var type = (gnu ? LvalueConvert(init.Type) : init.Type).WithQuals(qualifiers);
        string? cleanup = null;
        var alignment = attributes is { } list
            ? ReadGnuObjectAttributes(list, allowSection: false, allowCleanup: function => cleanup = function).Alignment : 0;
        var sym = _symbols.Declare(new Symbol
        {
            Name = Tok(name), Kind = SymKind.Var, Type = type, Storage = Storage.Auto, Alignment = alignment,
        });
        if (gnu && _statementExpressionLabels is { Count: 0 } && type.IsInteger &&
            !init.Type.IsVolatile && ConstEval(init) is { } constant)
            _gnuAutoConstants.Add(sym, constant);
        var local = new LocalDecl(sym, init);
        return new DeclStmt([local]) { ScopeCleanup = cleanup is null ? null : CleanupCall(sym, cleanup) };
    }

    /// <summary>Walk a comma-separated init-declarator list, invoking
    /// <paramref name="add"/> with each declarator's (name, initializer?, type).
    /// The FIRST declarator's <c>*</c>s were greedily folded into
    /// <paramref name="baseType"/> by the grammar's <c>Type → Type *</c> rule;
    /// each subsequent declarator rebuilds its type from the pointer-stripped
    /// element plus its own <c>*</c>s (so <c>int *a, b;</c> ⇒ a:int*, b:int).
    /// Shared by local (<see cref="BuildDecl"/>) and file-scope declarations.</summary>
    private void WalkDeclList(Item typeItem, Item listItem, Action<string, Item?, CType> add,
        bool staticLocal = false, bool aggregateMembers = false, bool allowPlacement = false,
        Action<string, string>? registerCleanup = null, Action<string>? registerPacked = null,
        Action<string, string, CType>? registerAlias = null, bool allowWeakData = false)
    {
        var baseType = staticLocal ? ResolveStaticLocalType(typeItem) : ResolveType(typeItem);
        if (_resolvedSection is not null && !allowPlacement)
            throw new IrUnsupportedException("GNU section placement requires static storage");
        var threadLocal = _sawThreadLocalSpec;
        int? incompleteCount = aggregateMembers ? 0 : null;
        var originalAdd = add;
        add = (name, initializer, type) =>
        {
            _sawThreadLocalSpec = threadLocal;
            originalAdd(name, initializer, type);
        };
        // Peel only the LITERAL trailing `*`s (the `Type → Type *` rule greedily
        // folded them into baseType, but they bind to the FIRST declarator alone) —
        // subsequent declarators rebuild from the stripped element plus their own
        // `*`s (`int *a, b` ⇒ a:int*, b:int). Pointer-ness that came from a typedef
        // base (`BoxPtr p, q` ⇒ both Box*) is NOT a literal star and stays in
        // `element`, so every declarator keeps it.
        var litStars = CountLiteralStars(typeItem);
        var element = baseType;
        for (var i = 0; i < litStars; i++)
            element = element.Unqualified switch
            {
                CType.Pointer p => p.Pointee,
                CType.Func f => f with { IsFunctionType = true },
                _ => element,
            };
        void AddGrouped(Item declarator, Item? suffix, Item? initializer, CType type)
        {
            var (name, dimensions) = GroupedObjectName(declarator);
            if (suffix is { } more)
                dimensions.AddRange(TryConstDims(more) ?? throw new IrUnsupportedException("non-constant grouped array bound"));
            add(name, initializer, dimensions.Count == 0 ? type : MakeArrayType(type, dimensions));
        }
        void AddAttributed(Item name, Item attributes, Item? initializer, CType type)
        {
            if (!allowPlacement)
            {
                string? cleanup = null;
                var localAlignment = ReadGnuObjectAttributes(attributes, allowSection: false,
                    allowCleanup: registerCleanup is null ? null : selected => cleanup = selected,
                    registerPacked: registerPacked is null ? null : () => registerPacked(Tok(name))).Alignment;
                if (localAlignment > type.AlignmentOverride) type = type with { AlignmentOverride = localAlignment };
                add(Tok(name), initializer, type);
                if (cleanup is not null) registerCleanup!(Tok(name), cleanup);
                return;
            }
            var previous = _resolvedSection;
            var previousWeak = _resolvedWeakData;
            string? alias = null;
            bool weak = false;
            var (alignment, section) = ReadGnuObjectAttributes(attributes, allowSection: true,
                allowAlias: registerAlias is null ? null : target =>
                {
                    if (alias is not null) throw new IrUnsupportedException("duplicate GNU object alias attribute");
                    alias = target;
                }, allowWeak: allowWeakData ? () => weak = true : null);
            if (alias is not null)
            {
                if (initializer is not null || section is not null || alignment != 0)
                    throw new IrUnsupportedException("GNU object alias cannot define independent storage");
                registerAlias!(Tok(name), alias, type);
                return;
            }
            _resolvedSection = MergeSections(previous, section);
            _resolvedWeakData = weak;
            if (alignment > type.AlignmentOverride) type = type with { AlignmentOverride = alignment };
            try { add(Tok(name), initializer, type); }
            finally { _resolvedSection = previous; _resolvedWeakData = previousWeak; }
        }
        void WalkTail(Item it, CType tailType)
        {
            switch (it.Content)
            {
                // `DeclItemTail → * DeclItemTail` (declItemTailPtr) — its child is
                // itself a DeclItemTail, so it can be a further `*` level OR the
                // terminal `DeclItemTailPlain` wrapping the DeclItem. Both recurse,
                // rebuilding qualified pointer levels (`int *a, *const b;` → b:const int* slot).
                case C.DeclItemTailPtr p: WalkTail(p.Arg1, PointerType(tailType)); break;
                case C.DeclItemTailConstPtr p: WalkTail(p.Arg2, PointerType(tailType).WithQuals(TypeQual.Const)); break;
                case C.DeclItemTailPlain t: WalkTail(t.Arg0, tailType); break;
                case C.DeclItemTailPrefixAttributes t:
                    var placement = ReadGnuObjectAttributes(t.Arg0, allowSection: false);
                    WalkTail(t.Arg1, tailType with { AlignmentOverride = Math.Max(tailType.AlignmentOverride, placement.Alignment) });
                    break;
                case C.DeclItemGrouped d: AddGrouped(d.Arg0, null, null, tailType); break;
                case C.DeclItemGroupedArray d: AddGrouped(d.Arg0, d.Arg1, null, tailType); break;
                case C.DeclItemGroupedInit d: AddGrouped(d.Arg0, null, d.Arg2, tailType); break;
                case C.DeclItemGroupedBraceInit d: AddGrouped(d.Arg0, null, d.Arg3, tailType); break;
                case C.DeclItemGroupedArrayInit d: AddGrouped(d.Arg0, d.Arg1, d.Arg4, tailType); break;
                case C.DeclItem di: add(Tok(di.Arg0), null, tailType); break;
                case C.DeclItemInit di: add(Tok(di.Arg0), di.Arg2, tailType); break;
                case C.DeclItemGnuAttributes di: AddAttributed(di.Arg0, di.Arg1, null, tailType); break;
                case C.DeclItemGnuAttributesInit di: AddAttributed(di.Arg0, di.Arg1, di.Arg3, tailType); break;
                case C.DeclItemGnuAttributesEmpty di: AddAttributed(di.Arg0, di.Arg1, it, tailType); break;
                case C.DeclItemGnuAttributesBrace di: AddAttributed(di.Arg0, di.Arg1, di.Arg4, tailType); break;
                case C.DeclItemTailBraceInit di: add(Tok(di.Arg0), di.Arg3, tailType); break;
                case C.DeclItemTailDesignatedInit di: add(Tok(di.Arg0), di.Arg3, tailType); break;
                case C.DeclItemTailEmptyInit di: add(Tok(di.Arg0), it, tailType); break;
                // `…, name[N]` — an array declarator in tail position. The type is
                // an array OF the star-wrapped element (`int *a, *c[5];` → c is an
                // array of int*); the consumer decides the lowering (local →
                // ArrayDecl/stackalloc, struct member → fixed buffer).
                case C.DeclItemTailFlexArr a:
                    if (aggregateMembers) Gate(1999, "flexible array member", it);
                    add(Tok(a.Arg0), null, new CType.Array(tailType, incompleteCount));
                    break;
                case C.DeclItemTailArr a:
                    add(Tok(a.Arg0), null, MakeArrayType(tailType,
                        TryConstDims(a.Arg1) ?? throw new IrUnsupportedException("non-constant array bound in a multi-declarator tail")));
                    break;
                case C.DeclItemTailArrInit a:
                    add(Tok(a.Arg0), a.Arg4, MakeArrayType(tailType,
                        TryConstDims(a.Arg1) ?? throw new IrUnsupportedException("non-constant array bound in a multi-declarator tail")));
                    break;
                case C.DeclItemTailImplicitArrInit a:
                    add(Tok(a.Arg0), a.Arg5, new CType.Array(tailType,
                        BuildArrayElems(tailType, null, ParseInitList(a.Arg5)).Count));
                    break;
                case C.DeclItemTailStringArray a:
                    AddStringArray(a.Arg0, null, a.Arg4, tailType); break;
                case C.DeclItemTailSizedStringArray a:
                    AddStringArray(a.Arg0, a.Arg1, a.Arg3, tailType); break;
                default: throw new IrUnsupportedException(TypeName(it.Content));
            }
        }
        void Walk(Item it)
        {
            switch (it.Content)
            {
                case C.DeclItemListBraceHead di:
                    add(Tok(di.Arg0), di.Arg3, baseType); WalkTail(di.Arg6, element); break;
                case C.DeclItemListDesignatedHead di:
                    add(Tok(di.Arg0), di.Arg3, baseType); WalkTail(di.Arg6, element); break;
                case C.DeclItemListEmptyHead di:
                    add(Tok(di.Arg0), it, baseType); WalkTail(di.Arg5, element); break;
                case C.DeclItemListArrayHead a:
                    add(Tok(a.Arg0), null, MakeArrayType(baseType,
                        TryConstDims(a.Arg1) ?? throw new IrUnsupportedException("non-constant array bound in a multi-declarator head")));
                    WalkTail(a.Arg3, element);
                    break;
                case C.DeclItemListIncompleteArrayHead a:
                    if (aggregateMembers) Gate(1999, "flexible array member", it);
                    add(Tok(a.Arg0), null, new CType.Array(baseType, incompleteCount));
                    WalkTail(a.Arg4, element);
                    break;
                case C.DeclItemListArrayHeadInit a:
                    add(Tok(a.Arg0), a.Arg4, MakeArrayType(baseType,
                        TryConstDims(a.Arg1) ?? throw new IrUnsupportedException("non-constant array bound in a multi-declarator head")));
                    WalkTail(a.Arg7, element);
                    break;
                case C.DeclItemListImplicitArrayHeadInit a:
                    add(Tok(a.Arg0), a.Arg5, new CType.Array(baseType,
                        BuildArrayElems(baseType, null, ParseInitList(a.Arg5)).Count));
                    WalkTail(a.Arg8, element);
                    break;
                case C.DeclItemListStringArrayHead a:
                    AddStringArray(a.Arg0, null, a.Arg4, baseType); WalkTail(a.Arg6, element); break;
                case C.DeclItemListSizedStringArrayHead a:
                    AddStringArray(a.Arg0, a.Arg1, a.Arg3, baseType); WalkTail(a.Arg5, element); break;
                case C.DeclItem di: add(Tok(di.Arg0), null, baseType); break;
                case C.DeclItemGrouped or C.DeclItemGroupedArray or C.DeclItemGroupedInit
                    or C.DeclItemGroupedBraceInit or C.DeclItemGroupedArrayInit:
                    WalkTail(it, baseType); break;
                case C.DeclItemInit di: add(Tok(di.Arg0), di.Arg2, baseType); break;
                case C.DeclItemGnuAttributes di: AddAttributed(di.Arg0, di.Arg1, null, baseType); break;
                case C.DeclItemGnuAttributesInit di: AddAttributed(di.Arg0, di.Arg1, di.Arg3, baseType); break;
                case C.DeclItemGnuAttributesEmpty di: AddAttributed(di.Arg0, di.Arg1, it, baseType); break;
                case C.DeclItemGnuAttributesBrace di: AddAttributed(di.Arg0, di.Arg1, di.Arg4, baseType); break;
                case C.DeclItemTailPlain t: WalkTail(t.Arg0, element); break;
                case C.DeclItemTailPtr or C.DeclItemTailConstPtr or C.DeclItemTailPrefixAttributes: WalkTail(it, element); break;
                case C.DeclItemTailFlexArr or C.DeclItemTailArr or C.DeclItemTailArrInit or C.DeclItemTailImplicitArrInit: WalkTail(it, element); break;
                case C.DeclItemTailStringArray or C.DeclItemTailSizedStringArray: WalkTail(it, element); break;
                case C.DeclItemTailBraceInit or C.DeclItemTailDesignatedInit or C.DeclItemTailEmptyInit: WalkTail(it, element); break;
                default: throw new IrUnsupportedException(TypeName(it.Content));
            }
        }
        var pending = new Stack<Item>();
        pending.Push(listItem);
        while (pending.TryPop(out var declarator))
        {
            switch (declarator.Content)
            {
                case C.DeclItemListCons cons: pending.Push(cons.Arg2); pending.Push(cons.Arg0); break;
                case C.DeclItemListOne one: pending.Push(one.Arg0); break;
                default: Walk(declarator); break;
            }
        }

        void AddStringArray(Item name, Item? dimensions, Item text, CType character)
        {
            if (character.Unqualified is not CType.Prim { Name: "char" or "signed char" or "unsigned char" })
                throw new IrUnsupportedException("narrow string array initializer requires a character element");
            var shape = dimensions is { } explicitDimensions ? TryConstDims(explicitDimensions)
                : new List<int> { checked(WideArrValues(character, text, false).Count + 1) };
            if (shape is not { Count: 1 })
                throw new IrUnsupportedException("string array declarator requires one constant dimension");
            add(Tok(name), text, MakeArrayType(character, shape));
        }
    }

    private (string Name, List<int> Dimensions) GroupedObjectName(Item declarator)
    {
        switch (declarator.Content)
        {
            case C.GroupedObjectName n: return (Tok(n.Arg1), new List<int>());
            case C.GroupedObjectArray n: return (Tok(n.Arg1), (TryConstDims(n.Arg2)
                ?? throw new IrUnsupportedException("non-constant grouped array bound")).ToList());
            case C.GroupedObjectNested n: return GroupedObjectName(n.Arg1);
            case C.GroupedObjectNestedArray n:
                var result = GroupedObjectName(n.Arg1);
                result.Dimensions.AddRange(TryConstDims(n.Arg2)
                    ?? throw new IrUnsupportedException("non-constant grouped array bound"));
                return result;
            default: throw new IrUnsupportedException(TypeName(declarator.Content));
        }
    }

    private static CType WrapPtr(CType t, int stars)
    {
        for (var i = 0; i < stars; i++) { t = PointerType(t); }
        return t;
    }

    /// <summary>Count the literal trailing <c>*</c>s on a type node (the
    /// <c>Type → Type *</c> pointer-qualifier chain). Distinguishes a pointer
    /// written with <c>*</c> in the source (binds to the first declarator only)
    /// from one a typedef base contributes (binds to every declarator).</summary>
    private static int CountLiteralStars(Item typeItem)
    {
        var n = 0;
        var it = typeItem;
        while (true)
        {
            switch (it.Content)
            {
                case C.TypePtr t: n++; it = t.Arg0; break;
                case C.TypeGnuAttributes t: it = t.Arg0; break;
                case C.TypePtrQualConst t: n++; it = t.Arg0; break;
                case C.TypePtrQualVolatile t: n++; it = t.Arg0; break;
                case C.TypePtrQualRestrict t: n++; it = t.Arg0; break;
                // The general qualifier production can also wrap a pointer
                // node. Its qualifier belongs to that pointer, not the base
                // type shared by subsequent declarators.
                case C.TypeConstPre t: it = t.Arg1; break;
                case C.TypeConstPost t: it = t.Arg0; break;
                case C.TypeVolatile t: it = t.Arg1; break;
                case C.TypeVolatilePost t: it = t.Arg0; break;
                case C.TypeStoragePre t: it = t.Arg1; break;
                case C.TypeStoragePost t: it = t.Arg0; break;
                case C.TypeAlignasExpr t: it = t.Arg4; break;
                case C.TypeAlignasType t: it = t.Arg4; break;
                case C.TypeAlignasExprPost t: it = t.Arg0; break;
                case C.TypeAlignasTypePost t: it = t.Arg0; break;
                default: return n;
            }
        }
    }

    /// <summary>A local array declaration. Lowers to a C# <c>stackalloc</c>. A
    /// constant dimension types the symbol as <see cref="CType.Array"/> (so
    /// <c>sizeof(arr)</c> and the array-length idiom resolve). Multi-dimensional
    /// arrays may have a captured runtime outer extent and constant inner row
    /// bounds. The older single-dimensional runtime form remains pointer-typed.</summary>
    private int _vlaExtentSequence;
    private CStmt BuildArrDecl(Item typeItem, Item nameItem, Item? dimsItem, Item? initItem, bool implicitSize, bool inferOuter = false)
    {
        var elem = ResolveType(typeItem);
        return BuildArrDecl(elem, nameItem, dimsItem, initItem, implicitSize, inferOuter, DeclarationAlignment(typeItem, elem));
    }

    private CStmt BuildArrDecl(CType elem, Item nameItem, Item? dimsItem, Item? initItem, bool implicitSize, bool inferOuter = false, int alignment = 0)
    {
        RequireCompleteObject(elem, "array element");
        var name = Tok(nameItem);
        alignment = Math.Max(alignment, ReadArrayPlacement(ref dimsItem, allowSection: false).Alignment);
        var dims = dimsItem is { } di ? TryConstDims(di) : null;

        CType arrType;
        CExpr? countExpr = null;
        LocalDecl? capturedExtent = null;
        List<CExpr>? inits = null;
        if (initItem is { } ii)
        {
            // Brace-initialized — the array interpreter resolves designators,
            // struct elements, and per-dimension zero-fill into a dense list; a
            // multi-dim array flattens to one stackalloc of product(dims). The
            // symbol keeps the NESTED array type so a[i][j] strides correctly.
            var items = ParseInitList(ii);
            if (inferOuter) dims = InferOuterArrayDimensions(elem, dims, items);
            inits = BuildArrayElems(elem, dims, items);
            arrType = dims is { Count: >= 1 } ? MakeArrayType(elem, dims) : new CType.Array(elem, inits.Count);
        }
        else if (dims is { Count: >= 1 })
        {
            // Fixed-size, no initializer (C# zero-fills a stackalloc). A multi-dim
            // array flattens to one stackalloc of the product; sizeof(arr) and the
            // array-length idiom read the dimensions off the nested array type.
            var total = 1;
            foreach (var d in dims) { total *= d; }
            arrType = MakeArrayType(elem, dims);
            countExpr = new LitInt(total.ToString(System.Globalization.CultureInfo.InvariantCulture), total) { Type = CType.Int };
        }
        else if (dimsItem is { } di2 && BuildArrDims(di2) is { Count: 1 } runtimeDims)
        {
            // Runtime extent (VLA) — C arrays decay to a pointer in value context.
            arrType = new CType.Pointer(elem);
            countExpr = runtimeDims[0];
        }
        else if (dimsItem is { } runtimeDimensions)
        {
            var extents = BuildArrDims(runtimeDimensions);
            var inner = new List<int>();
            foreach (var extent in extents.Skip(1))
            {
                if (ConstEval(extent) is not { } bound || bound <= 0 || bound > int.MaxValue)
                    throw new IrUnsupportedException("runtime array inner dimensions must be positive constant bounds");
                inner.Add((int)bound);
            }
            var extentSymbol = _symbols.Declare(new Symbol {
                Name = "__dotcc_vla_extent_" + _vlaExtentSequence++, Kind = SymKind.Var,
                Type = extents[0].Type, Storage = Storage.Auto,
            });
            capturedExtent = new LocalDecl(extentSymbol, extents[0]);
            var extentValue = new VarRef(extentSymbol) { Type = extentSymbol.Type, IsLValue = true };
            arrType = new CType.Array(MakeArrayType(elem, inner), null) { RuntimeCount = extentValue };
            int rowElements = inner.Aggregate(1, (product, bound) => checked(product * bound));
            var rowCount = new LitInt(rowElements.ToString(System.Globalization.CultureInfo.InvariantCulture), rowElements) { Type = CType.Int };
            countExpr = new Binary(BinOp.Mul, extentValue, rowCount) { Type = extentSymbol.Type };
        }
        else
        {
            arrType = new CType.Pointer(elem);
        }

        var sym = _symbols.Declare(new Symbol { Name = name, Alignment = alignment, Kind = SymKind.Var, Type = arrType, Storage = Storage.Auto });
        var declaration = new ArrayDecl(sym, elem, countExpr, inits);
        return capturedExtent is null ? declaration : new Seq(new CStmt[] { new DeclStmt(new[] { capturedExtent }), declaration });
    }

    /// <summary>Collect the dimension expressions of an <c>ArrDims</c> node,
    /// outer→inner.</summary>
    private List<CExpr> BuildArrDims(Item it)
    {
        var dims = new List<CExpr>();
        void Walk(Item n)
        {
            switch (n.Content)
            {
                case C.ArrDimsCons c: Walk(c.Arg0); dims.Add(BuildExpr(c.Arg2)); break;
                case C.ArrDimsOne o: dims.Add(BuildExpr(o.Arg1)); break;
                case C.ArrDimsGnuAttributes a: ValidateGnuObjectAttribute(a.Arg1); Walk(a.Arg0); break;
                default: throw new IrUnsupportedException(TypeName(n.Content));
            }
        }
        Walk(it);
        return dims;
    }

    /// <summary><c>struct Point p = {3, 4};</c> — a local declaration with a
    /// positional aggregate initializer. Types the symbol as the struct and
    /// builds a <see cref="StructInit"/> from the brace list.</summary>
    private CStmt BuildDeclStructInit(Item specifier, Item name, Item? initializer, bool designated = false)
    {
        var (cleanup, alignment) = PeelCleanupAttributes(ref specifier);
        var type = ResolveType(specifier);
        alignment = Math.Max(alignment, DeclarationAlignment(specifier, type));
        CStmt declaration = type.Unqualified is CType.Array
            ? BuildFixedLocalArray(Tok(name), type, alignment, initializer, zero: initializer is null)
            : BuildLocalInit(name, type, () => initializer is not { } init ? new DefaultLit { Type = type }
                : designated ? BuildStructDesignated(type, init) : BuildAggregateInit(type, init), alignment);
        return cleanup is null ? declaration : AddCleanup(declaration, cleanup);
    }

    /// <summary>Declare a single block local of <paramref name="type"/> with an
    /// initializer, as a one-declarator <see cref="DeclStmt"/>. Its identifier
    /// is visible while building that initializer, including self addresses.</summary>
    private DeclStmt BuildLocalInit(Item nameItem, CType type, System.Func<CExpr> buildInitializer, int alignment = 0)
    {
        var sym = _symbols.Declare(new Symbol { Name = Tok(nameItem), Alignment = alignment, Kind = SymKind.Var, Type = type, Storage = Storage.Auto });
        var init = buildInitializer();
        EnsureNotEmbed(init);
        RecordLocalInitializer(sym, init);
        return new DeclStmt(new[] { new LocalDecl(sym, init) });
    }

    /// <summary>Reject a <c>#embed</c> that reached a scalar / non-brace-array
    /// position. The carrier is only consumed (expanded to bytes) inside an
    /// initializer list (<see cref="ParseInitList"/>); a bare <c>int x = #embed …</c>
    /// or an arbitrary-expression use is a V1 cut, surfaced loudly here rather
    /// than miscompiled.</summary>
    private static void EnsureNotEmbed(CExpr e)
    {
        if (e is EmbedData)
        {
            throw new IrUnsupportedException(
                "#embed is only supported as a brace initializer of an array, "
                + "e.g. `unsigned char d[] = { #embed \"file\" };` "
                + "(scalar, braceless, or arbitrary-expression #embed is not supported)");
        }
    }

    /// <summary>A positional struct/union aggregate initializer from an
    /// <c>InitList</c> — shared by local, file-scope, and static-local struct
    /// inits (see <see cref="BuildStructPositional"/>).</summary>
    private CExpr BuildAggregateInit(CType type, Item initListItem) =>
        BuildFieldInitializer(type, new InitGroup(ParseInitList(initListItem)));

    private CStmt BuildForDecl(C.StmtForDecl s)
    {
        // for ( <decl> ; <cond> ; <post> ) <body> — Arg2 is the ScopeEnter epsilon;
        // Decl=Arg3, ForCond=Arg5, ForPost=Arg7, body=Arg9 (see legacy StmtForDecl).
        EnterCScope();
        Gate(1999, "for-loop initializer declaration", s.Arg3);
        var init = BuildDeclStmt(s.Arg3);
        var cond = BuildForCond(s.Arg5);
        var post = BuildForPost(s.Arg7);
        var body = BuildStmt(s.Arg9);
        ExitCScope();
        return HasScopeCleanup(init)
            ? new Block(RewriteScopeCleanups([init, new For(null, cond, post, body)]))
            : new For(init, cond, post, body);
    }

    private CExpr? BuildForCond(Item it) => it.Content switch
    {
        C.ForCondExpr e => BuildExpr(e.Arg0),
        C.ForCondEmpty => null,
        _ => throw new IrUnsupportedException(TypeName(it.Content)),
    };

    private CExpr? BuildForPost(Item it) => it.Content switch
    {
        C.ForPostEmpty => null,
        C.ForPostExprs e => BuildCommaExpr(e.Arg0),
        _ => throw new IrUnsupportedException(TypeName(it.Content)),
    };

    /// <summary>A comma-separated expression list (for-init / for-update). One
    /// expression passes through; several become a <see cref="CommaSeq"/> that
    /// codegen renders as C#'s native <c>a, b</c> list in those positions.</summary>
    private CExpr BuildCommaExpr(Item it)
    {
        var items = new List<CExpr>();
        void Walk(Item node)
        {
            switch (node.Content)
            {
                case C.CommaExprCons c: Walk(c.Arg0); items.Add(BuildExpr(c.Arg2)); break;
                case C.CommaExprOne o: items.Add(BuildExpr(o.Arg0)); break;
                default: items.Add(BuildExpr(node)); break;
            }
        }
        Walk(it);
        return items.Count == 1 ? items[0] : new CommaSeq(items) { Type = items[^1].Type };
    }

    // ---- expressions -----------------------------------------------------

    private CExpr BuildExpr(Item it)
    {
        var pos = SrcPos.From(it);
        CExpr e = it.Content switch
        {
            C.Num n => BuildNum(n),
            C.Flt f => BuildFloat(f),
            C.Str => BuildStr(it),
            C.U16str => BuildU16Str(it),
            C.Wstr => BuildWStr(it),
            C.U32str => BuildU32Str(it),
            C.U8str => BuildU8Str(it),
            C.Embed em => BuildEmbed(em),
            C.Chr c => BuildChr(c),
            C.U16chr c => BuildU16Chr(c),
            C.Wchr c => BuildWChr(c),
            C.U32chr c => BuildU32Chr(c),
            C.U8chr c => BuildU8Chr(c),
            C.Var v => BuildVar(v),
            C.StatementExpression s => BuildStatementExpression(s.Arg1),
            C.Paren p => BuildExpr(p.Arg1) is var inner ? new Paren(inner) { Type = inner.Type, IsLValue = inner.IsLValue } : throw new InvalidOperationException(),
            C.Add b => Bin(BinOp.Add, b.Arg0, b.Arg2),
            C.Sub b => Bin(BinOp.Sub, b.Arg0, b.Arg2),
            C.Mul b => Bin(BinOp.Mul, b.Arg0, b.Arg2),
            C.Div b => Bin(BinOp.Div, b.Arg0, b.Arg2),
            C.Mod b => Bin(BinOp.Mod, b.Arg0, b.Arg2),
            C.Shl b => Bin(BinOp.Shl, b.Arg0, b.Arg2),
            C.Shr b => Bin(BinOp.Shr, b.Arg0, b.Arg2),
            C.BAnd b => Bin(BinOp.BitAnd, b.Arg0, b.Arg2),
            C.BOr b => Bin(BinOp.BitOr, b.Arg0, b.Arg2),
            C.BXor b => Bin(BinOp.BitXor, b.Arg0, b.Arg2),
            C.Lt b => Rel(BinOp.Lt, b.Arg0, b.Arg2),
            C.Gt b => Rel(BinOp.Gt, b.Arg0, b.Arg2),
            C.Le b => Rel(BinOp.Le, b.Arg0, b.Arg2),
            C.Ge b => Rel(BinOp.Ge, b.Arg0, b.Arg2),
            C.Eq b => Rel(BinOp.Eq, b.Arg0, b.Arg2),
            C.Neq b => Rel(BinOp.Ne, b.Arg0, b.Arg2),
            C.Land b => Rel(BinOp.LogAnd, b.Arg0, b.Arg2),
            C.Lor b => Rel(BinOp.LogOr, b.Arg0, b.Arg2),
            C.Assign a => Asn(null, a.Arg0, a.Arg2),
            C.AddAssign a => Asn(BinOp.Add, a.Arg0, a.Arg2),
            C.SubAssign a => Asn(BinOp.Sub, a.Arg0, a.Arg2),
            C.MulAssign a => Asn(BinOp.Mul, a.Arg0, a.Arg2),
            C.DivAssign a => Asn(BinOp.Div, a.Arg0, a.Arg2),
            C.ModAssign a => Asn(BinOp.Mod, a.Arg0, a.Arg2),
            C.AndAssign a => Asn(BinOp.BitAnd, a.Arg0, a.Arg2),
            C.OrAssign a => Asn(BinOp.BitOr, a.Arg0, a.Arg2),
            C.XorAssign a => Asn(BinOp.BitXor, a.Arg0, a.Arg2),
            C.ShlAssign a => Asn(BinOp.Shl, a.Arg0, a.Arg2),
            C.ShrAssign a => Asn(BinOp.Shr, a.Arg0, a.Arg2),
            C.PreInc u => Un(UnOp.PreInc, u.Arg1),
            C.PreDec u => Un(UnOp.PreDec, u.Arg1),
            C.PostInc u => Un(UnOp.PostInc, u.Arg0),
            C.PostDec u => Un(UnOp.PostDec, u.Arg0),
            C.UPlus u => Un(UnOp.Plus, u.Arg1),
            C.Neg u => Un(UnOp.Neg, u.Arg1),
            C.BNot u => Un(UnOp.BitNot, u.Arg1),
            C.LNot u => Un(UnOp.LogNot, u.Arg1),
            C.Deref u => Un(UnOp.Deref, u.Arg1),
            C.AddrOf u => Un(UnOp.AddrOf, u.Arg1),
            C.LabelAddress u => BuildLabelAddress(u.Arg1),
            C.Ternary t => BuildTernary(t),
            C.TernaryOmittedMiddle t => BuildTernaryOmittedMiddle(t.Arg0, t.Arg3),
            C.Subscript s => BuildIndex(s),
            C.MemberDot m => BuildMember(m.Arg0, m.Arg2, arrow: false),
            C.MemberArrow m => BuildMember(m.Arg0, m.Arg2, arrow: true),
            C.Cast c => BuildCast(c),
            C.CastPointerToArray c => BuildPointerToArrayCast(c.Arg1, c.Arg5, c.Arg7),
            C.LitTrue => new LitInt("1", 1) { Type = CType.Int },
            C.LitFalse => new LitInt("0", 0) { Type = CType.Int },
            C.LitNullptr => new NullPtr { Type = new CType.Pointer(CType.Void) },
            C.SizeofType s => BuildSizeOf(ResolveType(s.Arg2)),
            C.SizeofArrayType s => BuildSizeOf(MakeArrayType(ResolveType(s.Arg2),
                TryConstDims(s.Arg3) ?? throw new IrUnsupportedException("sizeof array type requires constant bounds"))),
            // `sizeof expr` — the operand isn't evaluated, only its type measured.
            C.SizeofExpr s => BuildSizeOf(SourceObjectType(BuildExpr(s.Arg1))),
            // `_Alignof(Type)` (C11 §6.5.3.4) — folds immediately to the layout
            // model's alignment (an integer constant expression, `size_t`-typed
            // like sizeof), so it composes with _Static_assert / array bounds /
            // case labels with no IR node of its own.
            C.AlignofType a => FoldAlignof(a, it),
            C.GnuAlignofExpr a => FoldGnuAlignof(a, it),
            C.BuiltinTypesCompatible b => BuildTypesCompatible(b.Arg2, b.Arg4),
            C.BuiltinChooseExpr b => BuildChooseExpr(b.Arg2, b.Arg4, b.Arg6),
            C.BuiltinConstantP b => BuildConstantP(b.Arg2),
            C.GenericSelect g => BuildGenericSelect(g, it),
            C.OffsetofExpr o => BuildOffsetof(o),
            // `va_arg(ap, T)` — special syntax (its 2nd operand is a type).
            C.VaArgExpr v => new VaArgGet(BuildExpr(v.Arg2), ResolveType(v.Arg4)) { Type = ResolveType(v.Arg4) },
            C.Call c => BuildCall(c.Arg0, c.Arg2),
            C.CallNoArgs c => BuildCall(c.Arg0, null),
            // C99/C23 compound literals — (T){…} struct/scalar, (T[]){…} array,
            // designated, and the C23 empty form.
            C.CompoundLit c => Gated(1999, "compound literals", c.Arg1, BuildCompoundLit(c.Arg1, c.Arg4)),
            C.CompoundLitDesignated c => Gated(1999, "compound literals", c.Arg1, BuildCompoundLitDesignated(c.Arg1, c.Arg4)),
            C.CompoundLitEmpty c => Gated(2023, "empty initializer", c.Arg1, BuildCompoundLitEmpty(c.Arg1)),
            C.CompoundLitArr c => Gated(1999, "compound literals", c.Arg1, BuildArrayCompoundLit(c.Arg1, c.Arg2, c.Arg5)),
            C.CompoundLitArrImplicit c => Gated(1999, "compound literals", c.Arg1, BuildArrayCompoundLit(c.Arg1, null, c.Arg6)),
            C.CommaOp => BuildCommaOp(it),
            _ => throw new IrUnsupportedException(TypeName(it.Content)),
        };
        var result = e with { Pos = pos };
        if (result is ComptimeFold query && it.Content is C.BuiltinConstantP)
            _gnuConstantQueries.Add(query);
        SourceAbiValidation.Expression(result);
        if (result is Assign assign && Unparen(assign.Target) is RuntimeIntrinsic)
            throw new IrUnsupportedException("runtime intrinsic result is not an lvalue");
        // Track every libc setjmp call by the FINAL (post-Pos-clone) object — the reference that
        // actually lands in the IR tree — so a recogniser can claim it by identity through
        // the shallow statement clones. `e with {…}` above would orphan a reference taken in
        // BuildCall, so this must be here, after the clone. An unclaimed survivor is a stray
        // (unsupported shape) rejected by RejectStraySetjmp once the body is built. A `setjmp`
        // SHADOWED by a local (a fn-ptr named `setjmp`) is an ordinary call, not the libc one —
        // excluded here so it neither triggers recognition nor gets rejected.
        if (result is Call sjCall &&
            ((sjCall.Callee == "setjmp" && !SetjmpShadowed()) || IsSignalSetjmpCall(sjCall)))
            _setjmpCalls[sjCall] = pos;
        return result;
    }

    private CExpr BuildTernary(C.Ternary t)
        => BuildTernary(BuildExpr(t.Arg0), BuildExpr(t.Arg2), BuildExpr(t.Arg4));

    private CExpr BuildTernary(CExpr cond, CExpr then, CExpr els)
    {
        static bool IsPtrish(CType candidate) => candidate.Unqualified is CType.Pointer or CType.Array or CType.Func;
        CType type;
        if (IsPtrish(then.Type) || IsPtrish(els.Type))
        {
            type = ConditionalPointerType(then, els, out var thenNull, out var elseNull);
            // Normalize only proven null constants; this cannot discard runtime
            // work. In particular (void*)0 is null even beside a callback pointer.
            if (thenNull) then = new NullPtr { Type = type, Pos = then.Pos };
            if (elseNull) els = new NullPtr { Type = type, Pos = els.Pos };
        }
        else type = then.Type.IsArithmetic && els.Type.IsArithmetic
            ? CType.UsualArithmetic(then.Type, els.Type) : then.Type;
        return new CondExpr(cond, then, els) { Type = type };
    }

    private CExpr BuildIndex(C.Subscript s)
    {
        var base_ = BuildExpr(s.Arg0);
        var idx = BuildExpr(s.Arg2);
        var elem = base_.Type switch
        {
            CType.Pointer p => p.Pointee,
            CType.Array a => a.Element,
            _ => CType.Int,
        };
        RequireCompleteObject(elem, "array subscript");
        return new Index(base_, idx) { Type = elem, IsLValue = true };
    }

    private CExpr BuildMember(Item baseItem, Item fieldItem, bool arrow) =>
        BuildMemberAccess(BuildExpr(baseItem), Tok(fieldItem), arrow);

    /// <summary>Build a member access, routing a promoted (anonymous-aggregate)
    /// field through its hidden container: <c>v.i</c> on an aggregate whose <c>i</c>
    /// came from an anonymous <c>struct/union {…};</c> becomes <c>v.hidden.i</c>.
    /// Recurses so a field promoted through several nesting levels still resolves.</summary>
    private CExpr BuildMemberAccess(CExpr base_, string field, bool arrow)
    {
        if (StructCanonical(MemberOwnerType(base_.Type, arrow)) is { } canonical
            && _promoted.TryGetValue(canonical, out var pm)
            && pm.TryGetValue(field, out var p))
        {
            var hidden = new Member(base_, p.Hidden, arrow) { Type = MemberType(base_, p.Hidden, arrow), IsLValue = arrow || base_.IsLValue };
            return BuildMemberAccess(hidden, field, arrow: false);
        }
        return new Member(base_, field, arrow) { Type = MemberType(base_, field, arrow), IsLValue = arrow || base_.IsLValue };
    }

    // In `record.array_member->field`, the array decays to a pointer before
    // member lookup. Preserve the array lvalue in the expression for storage
    // emission, but resolve its pointee's real field type instead of int.
    private static CType MemberOwnerType(CType type, bool arrow) =>
        arrow && type.Unqualified is CType.Array array ? new CType.Pointer(array.Element) : type;

    /// <summary>The canonical struct/union name an expression's type names (pointer
    /// levels peeled), or null if it isn't an aggregate.</summary>
    private static string? StructCanonical(CType t)
    {
        while (t.Unqualified is CType.Pointer p) { t = p.Pointee; }
        return (t.Unqualified as CType.Named)?.Name;
    }

    private CExpr BuildPointerToArrayCast(Item element, Item dimensions, Item operand)
    {
        var bounds = TryConstDims(dimensions)
            ?? throw new IrUnsupportedException("pointer-to-array cast requires constant bounds");
        var target = new CType.Pointer(MakeArrayType(ResolveType(element), bounds));
        return new Cast(target, BuildExpr(operand)) { Type = target };
    }

    private CExpr BuildCast(C.Cast c)
    {
        var target = ResolveType(c.Arg1);
        var operand = BuildExpr(c.Arg3);
        // `(void)X` — C# has no void cast and the value is discarded; carry the
        // operand through typed void so a statement position emits `X;`.
        if (target is CType.VoidType) { return operand with { Type = CType.Void }; }
        if (target is CType.Func ft)
        {
            // A cast of a dlsym() result DIRECTLY to a function-pointer type is
            // POSIX's own idiom for invoking a loaded symbol. dlsym is the ONLY
            // producer of native code addresses in a dotcc program, so mark the
            // function type native-calling-convention here (→ delegate*
            // unmanaged[Cdecl]). The marker rides the cast's Type, so the inline
            // form `((T(*)(a))dlsym(h,"x"))(a)` already calls through the C
            // convention; it also propagates onto a fn-ptr local's declared type in
            // BuildFnPtrLocal. See include/dlfcn.h for the contract.
            if (IsDlsymCall(c.Arg3))
            {
                var native = ft with { IsNativeCallConv = true };
                return new Cast(native, operand) { Type = native };
            }
            // No-silent-miscompile guard: a cast to a fn-ptr type whose operand is a
            // void*-typed value that is NOT a direct dlsym() call cannot be verified
            // native — if that void* actually came from dlsym, the emitted (managed)
            // call would use the wrong calling convention. Warn, but only once
            // <dlfcn.h> is in scope (its `dlsym` prototype registered), so the
            // legitimate managed void*-context fn-ptr idiom in non-dlfcn code stays
            // silent.
            if (DlfcnInScope && operand.Type.Unqualified is CType.Pointer { Pointee: CType.VoidType })
            {
                Diagnostics.Add(new Diagnostic(
                    Severity.Warning,
                    "cast of void* to a function-pointer type cannot be verified as native code; "
                    + "if this pointer came from dlsym(), cast the dlsym() call directly so the call "
                    + "uses the C calling convention",
                    SrcPos.From(c.Arg3),
                    _file));
            }
        }
        return new Cast(target, operand) { Type = target };
    }

    /// <summary>True when <paramref name="it"/> (peeling redundant parens) is a
    /// direct call to <c>dlsym</c> — the one native-code-address producer dotcc
    /// recognises, so casting it to a function-pointer type marks that type
    /// native (a <c>delegate* unmanaged[Cdecl]</c> call). See include/dlfcn.h.</summary>
    private bool IsDlsymCall(Item it) => it.Content switch
    {
        C.Paren p => IsDlsymCall(p.Arg1),
        C.Call call => TryCalleeName(call.Arg0, out var n) && n == "dlsym",
        C.CallNoArgs call => TryCalleeName(call.Arg0, out var n) && n == "dlsym",
        _ => false,
    };

    /// <summary>True once <c>&lt;dlfcn.h&gt;</c> is in scope — detected by its
    /// <c>dlsym</c> prototype being registered (the synthetic header declares it).
    /// Gates the void*→fn-ptr "cannot verify native" warning so the legitimate
    /// managed void*-context fn-ptr idiom in non-dlfcn code stays silent.</summary>
    private bool DlfcnInScope => _symbols.Resolve("dlsym") is { Kind: SymKind.Func };

    /// <summary>The value-context comma operator (<c>Expr → Expr ',' E</c>,
    /// left-associative). Flatten nested commas into a single ordered operand
    /// list — the leading operands are evaluated for side effects, the last is
    /// the value (and type).</summary>
    private CExpr BuildCommaOp(Item it)
    {
        var items = new List<CExpr>();
        void Walk(Item node)
        {
            if (node.Content is C.CommaOp c) { Walk(c.Arg0); items.Add(BuildExpr(c.Arg2)); }
            else { items.Add(BuildExpr(node)); }
        }
        Walk(it);
        return new CommaOp(items) { Type = items[^1].Type, IsLValue = items[^1].IsLValue };
    }

    private CExpr Bin(BinOp op, Item l, Item r)
    {
        var le = BuildExpr(l);
        var re = BuildExpr(r);
        if (op is BinOp.Add or BinOp.Sub)
        {
            if (PointeeOf(le.Type) is { } leftElement) RequireCompleteObject(leftElement, "pointer arithmetic");
            if (PointeeOf(re.Type) is { } rightElement) RequireCompleteObject(rightElement, "pointer arithmetic");
        }
        return new Binary(op, le, re) { Type = BinaryType(op, le.Type, re.Type) };
    }

    private CExpr Rel(BinOp op, Item l, Item r) =>
        new Binary(op, BuildExpr(l), BuildExpr(r)) { Type = CType.Int };

    /// <summary>The C type of a binary arithmetic/bitwise/shift expression's
    /// result. Pointer arithmetic (<c>p + i</c> / <c>p - i</c>) yields the
    /// (decayed) pointer type and <c>p - q</c> yields <c>ptrdiff_t</c> (a signed
    /// 64-bit, <c>long</c> here); a shift yields its promoted left operand's type
    /// (the right operand doesn't take part); everything else takes the usual
    /// arithmetic conversions (<see cref="CType.UsualArithmetic"/>).</summary>
    private static CType BinaryType(BinOp op, CType l, CType r)
    {
        // C99 _Complex (lowered to System.Numerics.Complex): arithmetic with a
        // complex operand yields complex — its C# operators handle complex×real.
        if (IsComplexType(l) || IsComplexType(r)) { return CType.Complex; }
        static CType Decay(CType t) => t.Unqualified switch
        {
            CType.Array a => new CType.Pointer(a.Element),
            var u => u,
        };
        var lPtr = l.Unqualified is CType.Pointer or CType.Array or CType.Func;
        var rPtr = r.Unqualified is CType.Pointer or CType.Array or CType.Func;
        if (op is BinOp.Add or BinOp.Sub && (lPtr || rPtr))
        {
            return lPtr && rPtr ? CType.Long : Decay(lPtr ? l : r);
        }
        if (op is BinOp.Shl or BinOp.Shr)
        {
            return l.Unqualified is CType.Prim { Integer: true, Bytes: < 4 } ? CType.Int : l.Unqualified;
        }
        return CType.UsualArithmetic(l, r);
    }

    private CExpr Asn(BinOp? op, Item l, Item r)
    {
        var le = BuildExpr(l);
        RejectStatementExpressionStorage(le);
        var re = BuildExpr(r);
        ReportConstWrite(le, SrcPos.From(l), "assignment of", op is null ? re : null);
        // Plain `p = q` losing a pointee const is a qualifier discard (compound
        // assignment doesn't convert the RHS to the LHS pointer type).
        if (op is null) { CheckQualifierDiscard(re, le.Type, SrcPos.From(l), "assignment"); }
        return new Assign(op, le, re) { Type = le.Type, IsLValue = false };
    }

    /// <summary>Diagnose a write through a <c>const</c>-qualified lvalue (assignment
    /// or <c>++</c>/<c>--</c>) as a hard error — writing to a const object is a C
    /// constraint violation (gcc/clang reject it). The lvalue's own type carries
    /// the qualifier, so
    /// this fires for a const variable, a write through a pointer-to-const
    /// (<c>*p</c> where <c>p</c> is <c>const T*</c>), and a const array element.
    /// Skipped when the write's position is in a system header (the user isn't to
    /// blame for the runtime's own decls).</summary>
    private void ReportConstWrite(CExpr target, SrcPos pos, string verb, CExpr? stored = null)
    {
        if (Unparen(target) is VarRef variable)
        {
            if (stored is null || !_gnuAutoConstants.TryGetValue(variable.Sym, out var previous) ||
                FoldIntegerStore(variable.Type, stored) != previous)
                _gnuAutoConstants.Remove(variable.Sym);
            _pointerInitializers.Remove(variable.Sym);
        }
        if (!target.Type.IsConst || pos.IsSystemHeader) { return; }
        var what = Unparen(target) is VarRef v ? $"variable '{v.Sym.Name}'" : "location";
        Diagnostics.Add(new Diagnostic(Severity.Error, $"{verb} read-only {what}", pos, _file));
    }

    /// <summary>Warn (gcc <c>-Wdiscarded-qualifiers</c>) when an IMPLICIT conversion
    /// drops a <c>const</c> from a pointer's pointee — passing a <c>const T*</c>
    /// where a <c>T*</c> is expected, or <c>p = q</c> with <c>p</c> a <c>T*</c> and
    /// <c>q</c> a <c>const T*</c>. An explicit cast is the programmer's deliberate
    /// override and is exempt, as is anything originating in a system header. Adding
    /// const (<c>T*</c> → <c>const T*</c>) is always allowed.</summary>
    private void CheckQualifierDiscard(CExpr value, CType target, SrcPos pos, string context)
    {
        if ((_warnings & WarningFlags.DiscardedQualifiers) == 0 || pos.IsSystemHeader || Unparen(value) is Cast) { return; }
        if (PointeeOf(value.Type) is { } sp && PointeeOf(target) is { } tp && sp.IsConst && !tp.IsConst)
        {
            Diagnostics.Add(new Diagnostic(Severity.Warning,
                $"{context} discards 'const' qualifier from pointer target type", pos, _file));
        }
    }

    /// <summary>Evaluate a <c>_Static_assert(expr[, "msg"]);</c> (C11 §6.7.10) at
    /// compile time via <see cref="ConstEval"/>. The controlling expression must be an
    /// integer constant expression: a non-constant one (e.g. a <c>const</c> variable
    /// read — not an ICE in C, matching gcc/clang) or a constant ZERO is a collected
    /// compile error; non-zero holds and the declaration emits nothing. The optional
    /// message rides as its raw quoted token text, giving gcc's exact wording
    /// (<c>static assertion failed: "msg"</c>).</summary>
    private void CheckStaticAssert(Item exprItem, Item? msgItem, SrcPos pos)
    {
        switch (ConstEval(BuildExpr(exprItem)))
        {
            case null:
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    "expression in static assertion is not constant", pos, _file));
                break;
            case 0:
                var suffix = msgItem is { } m ? ": " + string.Join(" ", CollectStrSegments(m)) : "";
                Diagnostics.Add(new Diagnostic(Severity.Error,
                    "static assertion failed" + suffix, pos, _file));
                break;
        }
    }

    /// <summary>The pointed-to / element type of a pointer or array, or null for a
    /// non-indirect type — the level at which a pointer const-discard is judged.</summary>
    private static CType? PointeeOf(CType t) => t.Unqualified switch
    {
        CType.Pointer p => p.Pointee,
        CType.Array a => a.Element,
        _ => null,
    };

    private CExpr Un(UnOp op, Item operand)
    {
        var oe = BuildExpr(operand);
        if (op is UnOp.AddrOf or UnOp.PreInc or UnOp.PostInc or UnOp.PreDec or UnOp.PostDec)
            RejectStatementExpressionStorage(oe);
        if (Unparen(oe) is RuntimeIntrinsic && op is UnOp.AddrOf or UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec)
            throw new IrUnsupportedException("runtime intrinsic result is not an lvalue");
        // Dereferencing a function pointer designates that function. Taking its
        // address cancels the dereference, even for a null pointer, without ever
        // taking the address of the callback variable's storage. The operand is
        // preserved once, including any call/side effects that produce it.
        if (op == UnOp.AddrOf && Unparen(oe) is Unary
            { Op: UnOp.Deref, Operand.Type.Unqualified: CType.Func } functionDereference)
            return functionDereference.Operand;
        // ++/-- on a const lvalue is a write — same constraint violation as assignment.
        if (op is UnOp.PreInc or UnOp.PostInc or UnOp.PreDec or UnOp.PostDec)
        {
            if (PointeeOf(oe.Type) is { } element) RequireCompleteObject(element, "pointer increment/decrement");
            ReportConstWrite(oe, SrcPos.From(operand),
                op is UnOp.PreInc or UnOp.PostInc ? "increment of" : "decrement of");
        }
        // Record the target-neutral C fact that an object's address is taken (&x), for
        // any var or param. Each backend decides what it implies: the C# backend stores
        // an address-taken pointer GLOBAL as `nint` (a pointer T can't be
        // Unsafe.AsPointer<T> — CS0306; see CSharpBackend.NintStorage), while the wat backend
        // gives any address-taken local/param a linear-memory frame slot. Set here, at
        // the one site every `&` node is built, so the fact is complete and no backend
        // has to re-derive it by walking the tree.
        if (op == UnOp.AddrOf)
        {
            var storage = Unparen(oe);
            while (storage is Member { Arrow: false } field) storage = Unparen(field.Base);
            if (storage is VarRef { Sym: { Kind: SymKind.Var or SymKind.Param } sym })
                sym.AddressTaken = true;
        }
        CType t = op switch
        {
            UnOp.LogNot => CType.Int,
            // Unary + - ~ apply C's integer promotions (§6.3.1.1): `-sbyteField`
            // is an INT — without this the store coercion can't see the C#-side
            // promotion and a narrowing store (chibi's `sign = -sign`) misses
            // its cast. inc/dec below keep the lvalue's own type.
            UnOp.Plus or UnOp.Neg or UnOp.BitNot => CType.IntegerPromote(oe.Type),
            UnOp.AddrOf when Unparen(oe) is VarRef { Sym.Kind: SymKind.Func } => oe.Type,
            UnOp.AddrOf => new CType.Pointer(SourceObjectType(oe)),
            // *p → pointee; *arr (incl. a string literal, typed char[]) → its element
            // (the array decays to a pointer first). *ptr-to-array stays the array,
            // which codegen treats as a no-op decay back to the row pointer.
            UnOp.Deref => oe.Type.Unqualified switch
            {
                CType.Pointer p => p.Pointee,
                CType.Array a => a.Element,
                _ => oe.Type,
            },
            _ => oe.Type,
        };
        if (op == UnOp.AddrOf && NullBasedMemberOffset(oe) is { } offset)
            return new Cast(t, offset) { Type = t };
        return new Unary(op, oe) { Type = t, IsLValue = op == UnOp.Deref };
    }

    /// <summary>Peel redundant <see cref="Paren"/> wrappers to reach the inner expr.</summary>
    private static CExpr Unparen(CExpr e) => e is Paren p ? Unparen(p.Inner) : e;

    private CExpr BuildVar(C.Var v)
    {
        var name = Tok(v.Arg0);
        if (name == RuntimeIntrinsicNames.IsLittleEndian)
            throw new IrUnsupportedException("runtime intrinsic must be invoked with zero arguments; its address cannot be taken");
        var sym = _symbols.Resolve(name);
        if (_macroEvaluation && sym == null)
            throw new IrUnsupportedException("unresolved name in macro constant: " + name);
        if (sym is { Kind: SymKind.EnumConst })
        {
            // An enumerator of a real (named) enum renders as EnumName.Member; one of
            // an anonymous int-constant enum lowers to its literal integer value.
            return sym.Type.Unqualified is CType.Enum
                ? new EnumConstRef(sym) { Type = sym.Type }
                : SpliceInt(new CtInt(EnumConstantValue(sym, sym.Type), sym.Type));
        }
        if (sym is not null)
        {
            // Import-mode: a read/write through an extern DATA symbol is a candidate
            // native data import (resolved against another TU's definition, or — if
            // none — warned as unsupported by the emit pass).
            if (sym is { Kind: SymKind.Var, Storage: Storage.Extern }) { _referencedExternData.Add(sym.Name); }
            return new VarRef(sym) { Type = sym.Type, IsLValue = sym.Kind is SymKind.Var or SymKind.Param };
        }
        // `__func__` (C99 §6.4.2.2) — a predefined identifier implicitly declared
        // at the start of every function body as `static const char __func__[] =
        // "<name>";`. It is not a macro (the preprocessor never sees it), so it
        // surfaces here as an unbound name; resolve it to a string literal of the
        // enclosing function's name. (`__FILE__`/`__LINE__` ARE macros and are
        // already expanded upstream by the preprocessor.)
        // The imaginary unit — <complex.h> expands `I` → `_Complex_I` →
        // `__dotcc_complex_I`, a Libc static of System.Numerics.Complex surfaced by
        // `using static Libc`. Type it complex so `a + b*I` propagates correctly.
        if (name is "__dotcc_complex_I")
        {
            return new NameRef("__dotcc_complex_I") { Type = CType.Complex };
        }
        // stdio's runtime-owned handles are properties rather than emitted C
        // globals. Their pointer type must still participate in C type checking
        // (notably conditional expressions and sizeof), before C# name binding.
        if (name is "stdin" or "stdout" or "stderr")
            return new NameRef(name) { Type = new CType.Pointer(new CType.Named("FILE")) };
        // In C (unlike C++), GNU's two spellings contain just the function name.
        if (name is "__func__" or "__FUNCTION__" or "__PRETTY_FUNCTION__" && _currentFnName.Length != 0)
        {
            var fnSegs = new[] { $"\"{_currentFnName}\"" };
            var fnLen = DotCC.EmitHelpers.StringByteLength(fnSegs);
            return new LitStr(fnSegs) { Type = new CType.Array(CType.Char, fnLen) };
        }
        // Unresolved (a macro-substituted token, a builtin not in a header). Surface
        // the raw name; the backend escapes it and lets its compiler arbitrate. Slice
        // code never hits this; it's a safety net during incremental growth.
        return new NameRef(name) { Type = CType.Int };
    }

    private CExpr BuildCall(Item calleeItem, Item? argList)
    {
        var args = new List<CExpr>();
        if (argList is { } al) { FlattenArgs(al, x => args.Add(BuildExpr(x))); }

        // A simple named callee — a function, a fn-ptr variable, or a libc builtin.
        if (TryCalleeName(calleeItem, out var name))
        {
            if (_macroEvaluation && _symbols.Resolve(name) == null)
                throw new IrUnsupportedException("unresolved function in macro constant: " + name);
            if (TryBuildGnuIntrinsic(name, args) is { } gnuIntrinsic) return gnuIntrinsic;
            if (TryBuildAtomicCall(name, args) is { } atomicCall) return atomicCall;
            if (name == RuntimeIntrinsicNames.IsLittleEndian)
            {
                if (args.Count != 0) throw new IrUnsupportedException("__dotcc_is_little_endian requires zero arguments");
                RuntimeIntrinsicsUsed.Add(RuntimeIntrinsicKind.IsLittleEndian);
                return new RuntimeIntrinsic(RuntimeIntrinsicKind.IsLittleEndian) { Type = CType.Bool };
            }
            if (name.StartsWith("__dotcc_", StringComparison.Ordinal) && _symbols.Resolve(name) is null)
                throw new IrUnsupportedException("unknown dotcc intrinsic: " + name);
            // Import-mode: record every directly-called name (a conservative
            // superset — intersected with the proto-only set at ProtoOnlyReferenced).
            _referencedFuncs.Add(name);
            // The resolved signature's parameter types drive call-argument
            // coercion (C's implicit conversion at a call, e.g. `size_t` sizeof
            // arg → `int` malloc param, or the int-0 null-pointer constant). The
            // resolved symbol rides along so the backend emits its TargetName —
            // matters only when a same-named static was renamed (see BuildFuncDef).
            var sym = _symbols.Resolve(name);
            var fn = sym?.Type as CType.Func;
            // Passing a `const T*` where the parameter is a plain `T*` discards the
            // pointee const (gcc -Wdiscarded-qualifiers). Only the fixed params are
            // checked; a variadic tail has no declared type to compare against.
            if (fn?.Params is { } ps)
            {
                var n = Math.Min(args.Count, ps.Count);
                for (var i = 0; i < n; i++)
                {
                    args[i] = BindTransparentUnionArgument(args[i], ps[i]);
                    CheckQualifierDiscard(args[i], ps[i], args[i].Pos, $"passing argument {i + 1} to '{name}'");
                }
            }
            // A named callback is still an indirect call: retain its complete
            // signature (including the managed variadic span tail) and symbol.
            if (sym is { Kind: not SymKind.Func } && fn is not null)
                return new IndirectCall(new VarRef(sym) { Type = sym.Type, IsLValue = true }, args)
                    { Type = fn.Return };
            var calleeSym = sym is { Kind: SymKind.Func } ? sym : null;
            return new Call(name, args, fn?.Params, calleeSym) { Type = fn?.Return ?? CType.Int };
        }

        // Indirect call through a computed fn-ptr expression: `(*fp)(x)`,
        // `tbl[i](x)`, `s.fn(x)`. Dereferencing a function pointer is a C no-op
        // that decays straight back to the pointer; C# calls fn-ptrs directly
        // and rejects `*fp` (CS0193). Peel redundant parens, then any leading
        // deref whose operand is itself a function pointer — repeatedly, so
        // `(*(e.op))(x)` and the parenthesised `(*f)(x)` forms both reduce. A
        // deref of a pointer-TO-fn-pointer is preserved: C# needs it to reach
        // the callable value.
        var callee = BuildExpr(calleeItem);
        while (true)
        {
            if (callee is Paren pc) { callee = pc.Inner; continue; }
            if (callee is Unary { Op: UnOp.Deref } u && IsFuncPtr(u.Operand.Type)) { callee = u.Operand; continue; }
            break;
        }
        var signature = callee.Type.Unqualified switch
        {
            CType.Func function => function,
            CType.Pointer { Pointee.Unqualified: CType.Func function } => function,
            _ => null,
        };
        if (signature is not null)
            for (var i = 0; i < Math.Min(args.Count, signature.Params.Count); i++)
                args[i] = BindTransparentUnionArgument(args[i], signature.Params[i]);
        return new IndirectCall(callee, args) { Type = signature?.Return ?? CType.Int };
    }

    /// <summary>True when <paramref name="t"/> is a function pointer (or a bare
    /// function type) — the operand of a no-op call-site deref. Typedefs already
    /// resolve to their underlying type at <c>ResolveType</c> time, so a plain
    /// structural check on the unqualified type suffices.</summary>
    private static bool IsFuncPtr(CType t) =>
        t.Unqualified is CType.Func;

    /// <summary>True when <paramref name="t"/> is the C99 <c>_Complex</c> type —
    /// recognised structurally, independent of any target spelling.</summary>
    private static bool IsComplexType(CType t) =>
        t.Unqualified is CType.ComplexType;

    private bool TryCalleeName(Item it, out string name)
    {
        switch (it.Content)
        {
            case C.Var v: name = Tok(v.Arg0); return true;
            case C.Paren p: return TryCalleeName(p.Arg1, out name);
            default: name = ""; return false;
        }
    }

    private void FlattenArgs(Item it, Action<Item> onArg)
    {
        switch (it.Content)
        {
            case C.ArgsCons c: onArg(c.Arg0); FlattenArgs(c.Arg2, onArg); break;
            case C.ArgsOne o: onArg(o.Arg0); break;
            default: onArg(it); break;
        }
    }

    // ---- literals --------------------------------------------------------

    /// <summary>Resolve a member designator against the shared storage layout.
    /// GNU nonconstant indices add their scaled offset at runtime.</summary>
    private CExpr BuildOffsetof(C.OffsetofExpr n) => BuildMemberOffset(ResolveType(n.Arg2), CollectOffsetofPath(n.Arg4));

    // Linux also expresses offsets as &((struct T *)0)->array[index].
    // Taking this address computes a displacement without loading T. CLR
    // field-address instructions would instead null-check the base pointer.
    private CExpr? NullBasedMemberOffset(CExpr value)
    {
        value = Unparen(value);
        if (value is not (Member or Index)) return null;
        var path = new List<(string? Name, CExpr? Index)>();
        while (true)
        {
            switch (value)
            {
                case Index index when SourceObjectType(index.Base).Unqualified is CType.Array:
                    path.Add((null, index.Idx));
                    value = Unparen(index.Base);
                    break;
                case Member member:
                    path.Add((member.Field, null));
                    value = Unparen(member.Base);
                    if (!member.Arrow) break;
                    if (value.Type.Unqualified is not CType.Pointer { Pointee.Unqualified: CType.Named root }
                        || value is not (Cast or NullPtr) || FoldMacroConstant(value) is not { } folded
                        || !IsFoldedNull(folded)) return null;
                    path.Reverse();
                    return BuildMemberOffset(root, path);
                default: return null;
            }
        }
    }

    private CExpr BuildMemberOffset(CType structType, IReadOnlyList<(string? Name, CExpr? Index)> path)
    {
        if (structType.Unqualified is not CType.Named root)
            throw new IrUnsupportedException("offsetof requires an aggregate type");
        var normalized = new List<string>();
        var scaledIndices = new List<CExpr>();
        CType? memberType = structType;
        foreach (var segment in path)
        {
            if (segment.Index is { } index)
            {
                if (memberType?.Unqualified is not CType.Array array)
                    throw new IrUnsupportedException("offsetof index requires an array member");
                memberType = array.Element;
                if (ConstEval(index) is long value and >= 0 and <= int.MaxValue)
                {
                    normalized.Add("[" + value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]");
                    continue;
                }
                if (!index.Type.IsInteger)
                    throw new IrUnsupportedException("offsetof array index requires an integer expression");
                normalized.Add("[0]");
                var stride = new SizeOfExpr(memberType) { Type = CType.SizeT };
                scaledIndices.Add(new Binary(BinOp.Mul, new Cast(CType.SizeT, index) { Type = CType.SizeT }, stride)
                    { Type = CType.SizeT });
                continue;
            }
            var name = segment.Name!;
            while (memberType?.Unqualified is CType.Named container
                && _promoted.TryGetValue(container.Name, out var promoted) && promoted.TryGetValue(name, out var route))
            {
                normalized.Add(route.Hidden);
                memberType = new CType.Named(route.Nested);
            }
            normalized.Add(name);
            if (memberType?.Unqualified is not CType.Named named || !_structFields.TryGetValue(named.Name, out var fields))
                throw new IrUnsupportedException("Invalid offsetof member designator");
            memberType = null;
            foreach (var field in fields)
                if (field.Name == name) { memberType = field.Type; break; }
        }
        OffsetOfConstPath(root.Name, normalized);
        CExpr offset = new OffsetOf(structType, normalized, memberType) { Type = CType.SizeT };
        foreach (var index in scaledIndices)
            offset = new Binary(BinOp.Add, offset, index) { Type = CType.SizeT };
        return offset;
    }

    /// <summary>Flatten an <c>OffsetofPath</c> parse tree (<c>ID ('.' ID)*</c>)
    /// into its segment names, in source order.</summary>
    private List<(string? Name, CExpr? Index)> CollectOffsetofPath(Item it)
    {
        var segs = new List<(string?, CExpr?)>();
        void Walk(Item node)
        {
            switch (node.Content)
            {
                case C.OffsetofPathCons c: Walk(c.Arg0); segs.Add((Tok(c.Arg2), null)); break;
                case C.OffsetofPathOne o: segs.Add((Tok(o.Arg0), null)); break;
                case C.OffsetofPathTypeName o: segs.Add((Tok(o.Arg0), null)); break;
                case C.OffsetofPathIndex index:
                    Walk(index.Arg0);
                    segs.Add((null, BuildExpr(index.Arg2)));
                    break;
                default: throw new IrUnsupportedException(TypeName(node.Content));
            }
        }
        Walk(it);
        return segs;
    }

    /// <summary>Transient carrier for a C23 <c>#embed</c> payload — the named
    /// file's raw bytes, resolved from the preprocessor side-table. It NEVER
    /// reaches the backend: <see cref="ParseInitList"/> expands it to byte
    /// constants in initializer position, and any other position is rejected
    /// loudly (scalar / braceless / arbitrary-expression <c>#embed</c> is a V1
    /// cut). Typed <c>char[N]</c> like a string literal so a sole-embed char
    /// array sizes correctly before expansion.</summary>
    internal sealed record EmbedData(IReadOnlyList<int> Bytes) : CExpr;

    /// <summary>Lower a C23 <c>#embed</c> carrier (one synthetic EMBED token whose
    /// content is the content-hash key) to an <see cref="EmbedData"/> over the
    /// file bytes the preprocessor stashed. Gated C23.</summary>
    private CExpr BuildEmbed(C.Embed em)
    {
        Gate(2023, "#embed", em.Arg0);
        var key = Tok(em.Arg0);
        if (key is null || !_embeds.TryGetValue(key, out var bytes))
        {
            // The carrier and the side-table are produced together in OnEmbed;
            // a miss means an internal plumbing bug, not user error.
            throw new IrUnsupportedException("internal: #embed payload not found for carrier token");
        }
        var ints = new int[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) { ints[i] = bytes[i]; }
        return new EmbedData(ints) { Type = new CType.Array(CType.Char, bytes.Length) };
    }

    private CExpr BuildStr(Item it)
    {
        var segs = CollectStrSegments(((C.Str)it.Content).Arg0);
        // A string literal has type char[N] (N = decoded bytes incl. NUL). It
        // decays to char* in most contexts — but NOT under sizeof, which is why
        // the array type is carried rather than the decayed pointer. The byte
        // length is decoded here for the TYPE; the backend re-decodes the segments
        // to emit the literal text (the IR carries no target text).
        var byteLen = DotCC.EmitHelpers.StringByteLength(segs);
        return new LitStr(segs) { Type = new CType.Array(CType.Char, byteLen) };
    }

    private CExpr BuildU8Str(Item it)
    {
        // u8"…" — a C23 char8_t (UTF-8) string literal. dotcc's plain narrow strings
        // are ALREADY UTF-8, so this reuses the byte LitStr node and the exact same
        // narrow-byte lowering; only the element type differs (char8_t vs char — both
        // render to C# byte), carried for sizeof / _Generic fidelity.
        var segs = CollectWideStrSegments(((C.U8str)it.Content).Arg0);
        var byteLen = DotCC.EmitHelpers.StringByteLength(segs);
        return new LitStr(segs) { Type = new CType.Array(CType.Char8, byteLen) };
    }

    private CExpr BuildU16Str(Item it)
    {
        // u"…" — a char16_t string literal: type char16_t[N] (N = code units incl.
        // NUL), decaying to char16_t* in use (like LitStr/char[N]). Element count is
        // the UTF-16 code-unit count + 1; the backend re-decodes for the literal text.
        var segs = CollectWideStrSegments(((C.U16str)it.Content).Arg0);
        var units = DotCC.EmitHelpers.StringU16Values(segs);
        return new LitU16Str(segs) { Type = new CType.Array(CType.Char16, units.Count + 1) };
    }

    private CExpr BuildWStr(Item it)
    {
        // L"…" — a wchar_t string literal. dotcc's wchar_t is the MSVC-shaped 16-bit
        // UTF-16 type, so this lowers IDENTICALLY to u"…" (UTF-16 code units, pooled
        // `Libc.L16`), reusing the LitU16Str node and the shared U16 decoder; only
        // the element type differs (wchar_t vs char16_t — both render to C# char).
        var segs = CollectWideStrSegments(((C.Wstr)it.Content).Arg0);
        var units = DotCC.EmitHelpers.StringU16Values(segs);
        return new LitU16Str(segs) { Type = new CType.Array(CType.WChar, units.Count + 1) };
    }

    private CExpr BuildU32Str(Item it)
    {
        // U"…" — a char32_t string literal: type char32_t[N] (N = UTF-32 code units
        // incl. NUL), decaying to char32_t* in use. One code unit per Unicode scalar
        // (StringU32Values folds UTF-16 surrogate pairs), so an astral char counts as
        // ONE element — unlike the u"…" path's two. The backend re-encodes via L32.
        var segs = CollectWideStrSegments(((C.U32str)it.Content).Arg0);
        var units = DotCC.EmitHelpers.StringU32Values(segs);
        return new LitU32Str(segs) { Type = new CType.Array(CType.Char32, units.Count + 1) };
    }

    /// <summary>The constant array bound of a char-array string declarator's
    /// <c>ArrDims</c> (single dimension, constant-folded).</summary>
    private int CharArrSize(Item arrDims)
    {
        var dims = BuildArrDims(arrDims);
        if (dims.Count != 1 || ConstEval(dims[0]) is not { } n)
        {
            throw new IrUnsupportedException("char-array string init with a non-constant or multi-dimensional bound");
        }
        return (int)n;
    }

    /// <summary>Collect adjacent string-literal segments (raw quoted lexemes) of a
    /// <c>StringSeq</c>, in source order.</summary>
    private List<string> CollectStrSegments(Item strSeq)
    {
        var segs = new List<string>();
        var pending = new Stack<Item>();
        pending.Push(strSeq);
        while (pending.TryPop(out var node))
        {
            switch (node.Content)
            {
                case C.StrArrayInitParens group: pending.Push(group.Arg1); break;
                case C.StrSeqCons sc: pending.Push(sc.Arg1); pending.Push(sc.Arg0); break;
                case C.StrSeqOne so: pending.Push(so.Arg0); break;
                default: segs.Add(Tok(node)); break;
            }
        }
        return segs;
    }

    /// <summary>Collect adjacent wide string-literal segments of a
    /// <c>U16StringSeq</c> (<c>u"…"</c>), a <c>WStringSeq</c> (<c>L"…"</c>), or a
    /// <c>U32StringSeq</c> (<c>U"…"</c>), in source order, with the encoding prefix
    /// (<c>u</c>/<c>U</c>/<c>L</c>) stripped so each is a plain quoted lexeme the
    /// shared decoders (<c>StringU16Values</c> / <c>StringU32Values</c>) accept
    /// unchanged. char16_t and dotcc's MSVC-shaped 16-bit wchar_t decode identically
    /// (16-bit); char32_t decodes 32-bit — the caller picks by element type.</summary>
    private List<string> CollectWideStrSegments(Item strSeq)
    {
        var segs = new List<string>();
        // Strip the encoding prefix so each segment is a plain quoted lexeme. `u8` is
        // TWO chars (C23 char8_t); u / U / L are one. Everything after is `"…"`.
        static string StripPrefix(string raw) =>
            raw.Length >= 2 && raw[0] == 'u' && raw[1] == '8' ? raw[2..]
            : raw.Length >= 1 && raw[0] is 'u' or 'U' or 'L' ? raw[1..]
            : raw;
        var pending = new Stack<Item>();
        pending.Push(strSeq);
        while (pending.TryPop(out var node))
        {
            switch (node.Content)
            {
                case C.U16strArrayInitParens group: pending.Push(group.Arg1); break;
                case C.WstrArrayInitParens group: pending.Push(group.Arg1); break;
                case C.U32strArrayInitParens group: pending.Push(group.Arg1); break;
                case C.U8strArrayInitParens group: pending.Push(group.Arg1); break;
                case C.U16strSeqCons sc: pending.Push(sc.Arg1); pending.Push(sc.Arg0); break;
                case C.U16strSeqOne so: pending.Push(so.Arg0); break;
                case C.WstrSeqCons sc: pending.Push(sc.Arg1); pending.Push(sc.Arg0); break;
                case C.WstrSeqOne so: pending.Push(so.Arg0); break;
                case C.U32strSeqCons sc: pending.Push(sc.Arg1); pending.Push(sc.Arg0); break;
                case C.U32strSeqOne so: pending.Push(so.Arg0); break;
                case C.U8strSeqCons sc: pending.Push(sc.Arg1); pending.Push(sc.Arg0); break;
                case C.U8strSeqOne so: pending.Push(so.Arg0); break;
                default: segs.Add(StripPrefix(Tok(node))); break;
            }
        }
        return segs;
    }

    /// <summary>Decode a char-array string initializer's literal to its element
    /// values (excluding the NUL the caller appends), picking the width from how the
    /// literal was spelled and the array's element type: a narrow <c>"…"</c> decodes
    /// to UTF-8 bytes; a wide literal decodes to UTF-16 code units, except a
    /// <c>char32_t</c> element decodes the <c>U"…"</c> to UTF-32 code units (one per
    /// Unicode scalar). Shared by the block-scope / file-scope / static-local char
    /// array builders so all three route char32_t identically.</summary>
    private List<int> WideArrValues(CType elem, Item strSeqItem, bool wide)
    {
        if (!wide) { return DotCC.EmitHelpers.StringByteValues(CollectStrSegments(strSeqItem)); }
        // A wide-prefixed literal (u/U/L/u8): strip the prefix, then decode by the
        // element width — char32_t = 32-bit code units, char8_t = UTF-8 bytes (like
        // a narrow string), else 16-bit (char16_t / wchar_t).
        var segs = CollectWideStrSegments(strSeqItem);
        return elem switch
        {
            CType.Prim { Name: "char32_t" } => DotCC.EmitHelpers.StringU32Values(segs),
            CType.Prim { Name: "char8_t" } => DotCC.EmitHelpers.StringByteValues(segs),
            _ => DotCC.EmitHelpers.StringU16Values(segs),
        };
    }

    /// <summary><c>char s[] = "hi";</c> — a mutable char array initialised from a
    /// string. Lowers to a byte stackalloc of the decoded bytes plus the NUL;
    /// an explicit size zero-pads (or, exact-fit, may drop the NUL — C's rule).</summary>
    private CStmt BuildDeclCharArrStr(Item typeItem, Item nameItem, int? explicitSize, Item strSeqItem, bool wide = false)
    {
        var elem = ResolveType(typeItem);
        var bytes = WideArrValues(elem, strSeqItem, wide);
        bytes.Add(0);                                   // NUL
        var count = explicitSize ?? bytes.Count;
        var inits = new List<CExpr>(count);
        for (var i = 0; i < count; i++)
        {
            var v = i < bytes.Count ? bytes[i] : 0;     // zero-pad beyond the string
            inits.Add(new LitInt(v.ToString(System.Globalization.CultureInfo.InvariantCulture), v) { Type = CType.Int });
        }
        var sym = _symbols.Declare(new Symbol
        {
            Name = Tok(nameItem), Alignment = DeclarationAlignment(typeItem, elem), Kind = SymKind.Var, Type = new CType.Array(elem, count), Storage = Storage.Auto,
        });
        return new ArrayDecl(sym, elem, null, inits);
    }

    private CExpr BuildChr(C.Chr c)
    {
        // A C character constant has type int; emit its integer value (the simplest
        // C-faithful lowering — `'A'` → `65`, `'\n'` → `10`). The value carries into
        // byte/int sinks via C#'s constant conversions.
        var raw = Tok(c.Arg0);
        if (raw is null || raw.Length < 3) { return new LitInt("0", 0) { Type = CType.Int }; }
        var value = CCharacterLiteral.Decode(raw[1..^1]);
        return new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
    }

    private CExpr BuildU16Chr(C.U16chr c)
    {
        // u'x' — a C11 char16_t character constant. Unlike a plain char constant
        // (type int), this has type char16_t (→ C# char). Decode the value the same
        // way (the shared decoder keeps full 16-bit \x / octal), tag it char16_t.
        var raw = Tok(c.Arg0);   // u'x'
        var lit0 = new LitInt("0", 0) { Type = CType.Int };
        if (raw is null || raw.Length < 4) { return new Cast(CType.Char16, lit0) { Type = CType.Char16 }; }
        var value = CCharacterLiteral.Decode(raw[2..^1]);   // strip the `u'` prefix and `'`
        // Wrap in an explicit (char16_t)→C# (char) cast: a bare integer literal is a
        // C# int, and C# has no implicit int→char conversion (even for constants), so
        // the value must be cast — and an int inner literal avoids the `u` suffix a
        // char16_t-typed literal would otherwise pick up (→ uint, also not char-convertible).
        var inner = new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
        return new Cast(CType.Char16, inner) { Type = CType.Char16 };
    }

    private CExpr BuildWChr(C.Wchr c)
    {
        // L'x' — a wchar_t character constant (type wchar_t, not int). Same 16-bit
        // decode + explicit-(char)-cast lowering as u'x' (see BuildU16Chr), just
        // tagged wchar_t instead of char16_t (both render to C# char).
        var raw = Tok(c.Arg0);   // L'x'
        var lit0 = new LitInt("0", 0) { Type = CType.Int };
        if (raw is null || raw.Length < 4) { return new Cast(CType.WChar, lit0) { Type = CType.WChar }; }
        var value = CCharacterLiteral.Decode(raw[2..^1]);   // strip the `L'` prefix and `'`
        var inner = new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
        return new Cast(CType.WChar, inner) { Type = CType.WChar };
    }

    private CExpr BuildU32Chr(C.U32chr c)
    {
        // U'x' — a C11 char32_t character constant (type char32_t → C# uint, not int).
        // Same decode + explicit-cast lowering as u'x' (see BuildU16Chr): a bare int
        // inner literal wrapped in a (char32_t)→(uint) cast tags the value's type. C#
        // DOES allow a constant int→uint conversion, so the backend may elide the cast
        // when the value fits — the Cast's Type keeps char32_t fidelity either way.
        var raw = Tok(c.Arg0);   // U'x'
        var lit0 = new LitInt("0", 0) { Type = CType.Int };
        if (raw is null || raw.Length < 4) { return new Cast(CType.Char32, lit0) { Type = CType.Char32 }; }
        var value = CCharacterLiteral.Decode(raw[2..^1]);   // strip the `U'` prefix and `'`
        var inner = new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
        return new Cast(CType.Char32, inner) { Type = CType.Char32 };
    }

    private CExpr BuildU8Chr(C.U8chr c)
    {
        // u8'x' — a C23 char8_t character constant (type char8_t → C# byte, a single
        // UTF-8 code unit). Same (char8_t)-cast-of-an-int-literal lowering as u'x' /
        // U'x' (see BuildU16Chr): the inner literal MUST stay int, because a byte-typed
        // literal would render with a `u` suffix (uint), and C# has NO implicit
        // uint-constant→byte conversion (only int/long constants convert) → CS0266.
        var raw = Tok(c.Arg0);   // u8'x'
        var lit0 = new LitInt("0", 0) { Type = CType.Int };
        if (raw is null || raw.Length < 5) { return new Cast(CType.Char8, lit0) { Type = CType.Char8 }; }
        var value = CCharacterLiteral.Decode(raw[3..^1]);   // strip the `u8'` prefix and `'`
        var inner = new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
        return new Cast(CType.Char8, inner) { Type = CType.Char8 };
    }

    private CExpr BuildNum(C.Num n)
    {
        var raw = Tok(n.Arg0);
        if (raw.Contains('\'')) { Gate(2023, "digit separator", n.Arg0); }
        if (raw.Length >= 2 && raw[0] == '0' && raw[1] is 'b' or 'B') { Gate(2023, "binary integer literal", n.Arg0); }
        // Strip C integer suffix (u/U/l/L).
        var end = raw.Length;
        int ls = 0; var hasU = false;
        while (end > 0 && raw[end - 1] is 'u' or 'U' or 'l' or 'L')
        {
            if (raw[end - 1] is 'l' or 'L') { ls++; } else { hasU = true; }
            end--;
        }
        var digits = raw[..end].Replace("'", "");
        // The literal's numeric CORE (suffix-free); the backend re-adds a target
        // suffix from the CType derived below. Octal normalises to decimal here.
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        // `mag` is the constant's unsigned 64-bit magnitude, used to pick its type per
        // C99 6.4.4.1 (the first candidate type that can represent it). `val` is the
        // signed-long view used by constant folding, left null when it doesn't fit.
        string text; long? val = null; ulong mag = 0; bool magOk = false; var isDecimal = false;
        if (digits.Length >= 2 && digits[0] == '0' && digits[1] is 'x' or 'X')
        {
            text = digits;
            magOk = ulong.TryParse(digits[2..], System.Globalization.NumberStyles.HexNumber, inv, out mag);
            if (long.TryParse(digits[2..], System.Globalization.NumberStyles.HexNumber, inv, out var hv)) { val = hv; }
        }
        else if (digits.Length >= 2 && digits[0] == '0' && digits[1] is 'b' or 'B')
        {
            text = digits;
            try { mag = Convert.ToUInt64(digits[2..], 2); magOk = true; } catch { }
            if (magOk && mag <= long.MaxValue) { val = (long)mag; }
        }
        else if (digits.Length >= 2 && digits[0] == '0')
        {
            // Octal. Validate each digit (C rejects `08`/`09`); Convert.ToUInt64
            // base 8 would otherwise throw a raw FormatException.
            foreach (var c in digits)
            {
                if (c is < '0' or > '7') { throw new DotCC.CompileException($"invalid digit '{c}' in octal constant '{raw}'"); }
            }
            mag = Convert.ToUInt64(digits, 8); magOk = true;
            text = mag.ToString(inv);
            if (mag <= long.MaxValue) { val = (long)mag; }
        }
        else
        {
            text = digits;
            isDecimal = true;
            magOk = ulong.TryParse(digits, System.Globalization.NumberStyles.None, inv, out mag);
            if (long.TryParse(digits, inv, out var dv)) { val = dv; }
        }
        var ct = SelectIntType(isDecimal, hasU, ls > 0, mag, magOk);
        return new LitInt(text, val) { Type = ct };
    }

    /// <summary>The type of an integer constant per C99 6.4.4.1: the first type in
    /// the constant's candidate list that can represent its <paramref name="mag"/>.
    /// dotcc's model has only <c>int</c>/<c>unsigned</c> (32-bit) and
    /// <c>long</c>/<c>unsigned long</c> (64-bit, also covering <c>long long</c>), so
    /// the standard's lists collapse to those four. The key subtlety the
    /// suffix-only choice missed: a value too big for <c>int</c> climbs to a wider
    /// type — and a <em>hex/octal</em> constant may pick an unsigned type even with
    /// no <c>u</c> suffix (a decimal one may not). If the magnitude couldn't be
    /// parsed (overflow past 64 bits), fall back to the suffix-only choice.</summary>
    private static CType SelectIntType(bool decimalBase, bool hasU, bool hasL, ulong mag, bool magOk)
    {
        if (!magOk)
        {
            return hasL ? (hasU ? CType.ULong : CType.Long) : (hasU ? CType.UInt : CType.Int);
        }
        var fitsInt = mag <= int.MaxValue;
        var fitsUInt = mag <= uint.MaxValue;
        var fitsLong = mag <= long.MaxValue;

        if (hasU)
        {
            return !hasL && fitsUInt ? CType.UInt : CType.ULong;
        }
        if (hasL)
        {
            // Candidates: long, [unsigned long for hex/octal]. A signed-long value
            // stays long; anything larger needs the unsigned 64-bit type.
            return fitsLong ? CType.Long : CType.ULong;
        }
        if (decimalBase)
        {
            // Decimal, unsuffixed: int → long → (no further signed type). Past
            // long.MaxValue C has no valid type; be lenient like gcc (unsigned long).
            return fitsInt ? CType.Int : fitsLong ? CType.Long : CType.ULong;
        }
        // Hex/octal/binary, unsuffixed: unsigned types are candidates too.
        return fitsInt ? CType.Int : fitsUInt ? CType.UInt : fitsLong ? CType.Long : CType.ULong;
    }

    /// <summary>Build a floating-point literal, gating the C99 hex-float form
    /// (<c>0x1.8p3</c>) under an older -std=.</summary>
    private CExpr BuildFloat(C.Flt f)
    {
        var raw = Tok(f.Arg0);
        if (raw.Length >= 2 && raw[0] == '0' && raw[1] is 'x' or 'X') { Gate(1999, "hex float literal", f.Arg0); }
        // §6.4.4.2: f/F suffix → float; otherwise double (long double IS double here).
        var type = raw.Length > 0 && raw[^1] is 'f' or 'F' ? CType.Float
            : raw.Length > 0 && raw[^1] is 'l' or 'L' && SourceAbi.LongDouble == CLongDoubleRepresentation.X87Storage16
                ? SourceLongDouble : CType.Double;
        return new LitFloat(LowerFloat(raw)) { Type = type };
    }

    private static string LowerFloat(string raw)
    {
        // C99 hex float literal (`0x1.8p3`, value = mantissa * 2^exp). C# has no
        // hex-float syntax, so parse the value and emit a round-trippable decimal
        // (shared with the Zig front-end via EmitHelpers — single source of truth).
        if (raw.Length > 2 && raw[0] == '0' && raw[1] is 'x' or 'X')
        {
            return DotCC.EmitHelpers.LowerHexFloat(raw);
        }
        var last = raw.Length > 0 ? raw[^1] : '\0';
        if (last is 'f' or 'F') { return raw; }          // C# accepts the f suffix
        if (last is 'l' or 'L') { return raw[..^1]; }    // long double → double, drop L
        return raw;
    }

    // ---- helpers ---------------------------------------------------------

    private static string Tok(Item it) => it.Content as string
        ?? throw new IrUnsupportedException("expected terminal, got " + TypeName(it.Content));

    private static string TypeName(object? content) =>
        content is null ? "<null>" : content.GetType().Name;
}
