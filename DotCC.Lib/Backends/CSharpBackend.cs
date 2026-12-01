#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DotCC.Backends;

using DotCC.Ir;

/// <summary>
/// The six outputs <see cref="DotCC.Compiler.BuildShell"/> /
/// <c>SerializeFragment</c> consume — produced by the IR backend in the exact
/// shape the shell expects, so the shell is reused verbatim.
/// </summary>
internal sealed record CSharpBackendResult(
    string Functions,
    string Structs,
    string Aliases,
    IReadOnlyList<CSharpGlobalSource> Globals,
    int MainArity,
    IReadOnlyList<DotCC.EmitHelpers.Export> Exports,
    bool MainReturnsVoid = false,
    bool MainReturnsErrUnion = false,
    bool MainErrPayloadIsVoid = false,
    IReadOnlyList<(string Name, string FnName)>? Tests = null,
    IReadOnlyDictionary<string, string>? TypeDeclarations = null,
    IReadOnlyList<CSharpFunctionSource>? FunctionSources = null,
    IReadOnlyDictionary<string, ObjectAggregateMetadata>? AggregateMetadata = null,
    IReadOnlyDictionary<string, InlineFunctionMetadata>? InlineMetadata = null,
    IReadOnlySet<string>? UsedFunctionAddresses = null,
    IReadOnlyDictionary<string, CSharpSectionStorage>? ExternalSectionStorage = null);

internal sealed record CSharpSectionStorage(string Type, bool Array);
internal sealed record CSharpGlobalSource(string Name, string Field, string Initializer, string ThreadField, string StaticMembers,
    CSharpSectionStorage? SectionStorage = null, bool InSectionImage = false);

internal sealed record CSharpGlobalOutput(string Fields, string Initializers, string ThreadFields, string StaticMembers,
    string GlobalName, string ThreadName, string ThreadBackingName,
    string? ContextMembers = null, bool InstanceMethods = false, string AddressMembers = "",
    ulong? SectionImageEnd = null, int SectionImageAlignment = 1, string SectionLiteralInit = "",
    string SectionStorageTypes = "", string? SectionStorageBase = null);

/// <summary>
/// Lowers the typed IR to low-level unsafe C# text. Deliberately DUMB: every
/// semantic decision (types, coercions, name resolution, control flow) was made
/// upstream by <see cref="IrBuilder"/> and the IR passes, so this just prints.
/// Phase 0 covers the vertical slice; it grows alongside the builder until the
/// IR path reaches parity with the legacy emitter.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The backend's lexical projection of the neutral IR — currently the
    /// type-spelling map (<see cref="ITarget"/>, the seam a second target slots
    /// into). The statement / expression emitter in this class is still the
    /// C#-specific one.</summary>
    private CSharpTarget _target = new CSharpTarget();
    private bool _instanceMethods;
    private bool _aggregateData;
    private readonly DotCC.LiteralPool _literals = new();
    private global::System.Func<CExpr, CExpr?> _foldConstant = null!;
    private global::System.Func<CExpr, CType, ulong?> _foldFloatingPayloadBits = null!;
    private bool _publicTypes;
    private bool _relocatable;
    private bool _inlineMetadata;
    private bool _renderingStaticStorage;
    private string FunctionName(Symbol symbol) => InlineFunctionReferences.Emit(symbol, _inlineMetadata);
    private string _pointerClass = "DotCcProgramFunctionPointers";
    private readonly HashSet<string> _enumAliases = new(StringComparer.Ordinal);
    private DotCC.Layout.OffsetDocument _offsetDocument = null!;
    private DotCC.Layout.OffsetLayoutModel _offsetModel = null!;
    private readonly HashSet<string> _offsetRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _aggregateFactories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StructTypeDef> _aggregateDefinitions = new(StringComparer.Ordinal);
    private bool _deferCallErrors;
    private bool _ramData;

    /// <summary>Project a neutral <see cref="CType"/> onto the target's type
    /// spelling — replaces the type model's old baked-in <c>CsType</c> property.</summary>
    private string Cs(CType t)
    {
        try { return _target.RenderType(t); }
        catch (IrUnsupportedException error)
        {
            throw new IrUnsupportedException(error.Message + $" (rendering {t.Describe()}, function '{_currentFnName}')");
        }
    }

    public static CSharpBackendResult Run(IrBuilder unit, DotCC.ConversionGate? convGate = null, bool publicTypes = false, bool relocatable = false, string pointerClass = "DotCcProgramFunctionPointers", bool inlineMetadata = false, bool instanceMethods = false, IReadOnlyList<string>? stableFunctionPointers = null, bool aggregateTokens = false, bool aggregateData = false, bool ramData = false)
    {
        VaListLifetimeValidator.Validate(unit);
        var cg = new CSharpBackend { _convGate = convGate, _publicTypes = publicTypes, _relocatable = relocatable, _pointerClass = pointerClass, _inlineMetadata = inlineMetadata, _instanceMethods = instanceMethods, _aggregateData = aggregateData, _target = new CSharpTarget(instanceMethods,
            aggregateTokens ? unit.Types.Select(t => t.Name).Concat(unit.Enums.Select(e => e.Name))
                .ToDictionary(name => name, AggregateIdentities.Token, StringComparer.Ordinal) : null) };
        cg._deferCallErrors = ramData && relocatable;
        cg._ramData = ramData;
        foreach (var enumeration in unit.Enums)
            foreach (var member in enumeration.Members)
                if (member.TargetName is { } target) cg._enumMemberTargets.Add((enumeration.Name, member.Name), target);
        unit.PrepareCSharpConstantEvaluation();
        cg._foldConstant = unit.FoldMacroConstant;
        cg._foldFloatingPayloadBits = unit.FoldFloatingPayloadBits;
        cg._definedFunctionNames.UnionWith(unit.Functions.Select(function => function.Sym.TargetName));
        foreach (var type in unit.Types) cg._aggregateDefinitions.Add(type.Name, type);
        cg._hasZigStorage = unit.Types.Any(t => t.ZigStorage is not null || t.ZigZeroOwner is not null);
        cg._initializerNames.UnionWith(unit.Globals.Select(global => global.Sym.TargetName.TrimStart('@')));
        cg._initializerNames.UnionWith(unit.Functions.Select(function => function.Sym.TargetName.TrimStart('@')));
        cg._initializerNames.UnionWith(unit.Types.Select(type => type.Name.TrimStart('@')));
        cg._initializerNames.UnionWith(new[] { "error", "p", "storage", "destination", "__dotcc_staticBase" });
        cg._offsetDocument = unit.CreateOffsetDocument();
        cg._offsetRequests.UnionWith(cg._offsetDocument.Requests.Select(request => request.Name));
        cg._offsetModel = new DotCC.Layout.OffsetLayoutModel(name => cg._offsetDocument.Aggregates.TryGetValue(name, out var aggregate)
            ? aggregate : throw new DotCC.Layout.OffsetLayoutException("Unknown offsetof aggregate: " + name));
        cg._target.OptionalPayloadLayout = type => cg._offsetModel.Type(IrBuilder.LayoutType(type));
        cg.RegisterStableFunctionPointers(unit, stableFunctionPointers);
        cg.ValidateZigStorage(unit);
        // C tag namespace vs ordinary namespace: collect globals whose name an
        // emitted struct/enum type will shadow, so reads qualify (GlobalName).
        var typeNames = new HashSet<string>(unit.Types.Select(t => t.Name), StringComparer.Ordinal);
        typeNames.UnionWith(unit.Enums.Select(e => e.Name));
        cg._typeShadowedGlobals = new HashSet<string>(
            unit.Globals.Select(g => g.Sym.TargetName).Where(typeNames.Contains), StringComparer.Ordinal);
        cg._typeShadowedFunctions = new HashSet<string>(
            unit.Functions.Select(f => f.Sym.TargetName.TrimStart('@')).Where(typeNames.Contains), StringComparer.Ordinal);
        var fns = new StringBuilder();
        var functionSources = new List<CSharpFunctionSource>();
        var exports = new List<DotCC.EmitHelpers.Export>();
        var mainArity = -1;
        var mainReturnsVoid = false;
        var mainReturnsErrUnion = false;
        var mainErrPayloadIsVoid = false;

        foreach (var fn in unit.Functions)
        {
            if (fns.Length > 0) { fns.Append("\n\n"); }
            cg._currentFnName = fn.Sym.Name;
            var functionText = cg.Func(fn);
            fns.Append(functionText);
            functionSources.Add(new(fn.Sym.TargetName, functionText));

            if (fn.Sym.Name == "main")
            {
                mainArity = fn.Params.Count;
                // A `void`-returning main (Zig's `pub fn main() void`, or a non-standard
                // `void main()` in C) can't be `return`ed from the int-typed entry — the
                // shell calls it for effect and returns 0 instead. An error-union main
                // (`pub fn main() !void` / `!u8`, Milestone N part 4) returns an `ErrUnion<…>`:
                // the shell maps an error to a non-zero exit (1) and success to 0 (a void
                // payload) or the payload value (an integer payload). Detect both here so the
                // entry-wiring can choose the right form.
                var mret = fn.Sym.Type is CType.Func mf ? mf.Return.Unqualified : null;
                mainReturnsVoid = mret is CType.VoidType or CType.NoReturnType;
                if (mret is CType.ErrorUnion meu)
                {
                    mainReturnsErrUnion = true;
                    mainErrPayloadIsVoid = meu.Payload.Unqualified is CType.VoidType;
                }
            }
            // A variadic function's `params ReadOnlySpan<VaArg>` tail isn't a valid
            // [UnmanagedCallersOnly] signature, so it can't be exported.
            else if (fn.Sym.Storage != Storage.Static && !fn.Variadic
                     && !(fn.Sym.Type is CType.Func signature && VaListLifetimeValidator.HasByRefLikeSignature(signature)))
            {
                var ret = fn.Sym.Type is CType.Func f ? cg.Cs(f.Return) : "int";
                var ps = string.Join(", ", fn.Params.Where(p => p.Type.Unqualified is not CType.VoidType).Select(p => $"{cg.Cs(p.Type)} {p.TargetName}"));
                exports.Add(new DotCC.EmitHelpers.Export(fn.Sym.Name, ret, ps));
            }
        }

        // Zig `@errorName` (Milestone X, part 1): emit the flat code→name table as a helper in
        // DotCcProgram — one arm per registered `error.Foo`, returning its name as a
        // `ConstSlice<byte>` over the translated UTF-8 literal storage (the
        // spliced runtime block defines `ConstSlice`). Error names are Zig identifiers (ASCII, no
        // escaping). Emitted only when the program names ≥1 error (so a `@errorName` call resolves).
        if (unit.ZigErrorCodes is { Count: > 0 } errNames)
        {
            int helperStart = fns.Length;
            if (fns.Length > 0) { fns.Append("\n\n"); }
            // NB: emit `static unsafe` (no access modifier) — the shell rewrites `static unsafe ` →
            // `internal static unsafe ` (exe) / `public static unsafe ` (lib), so a literal
            // `internal` here would be doubled (CS1004). Matches `Func` above.
            fns.Append("    /// <summary>Zig `@errorName`: a flat error code → its name as `[]const u8`.</summary>\n");
            fns.Append("    static unsafe ConstSlice<byte> __zigErrorName(ushort code) => code switch\n    {\n");
            foreach (var kv in errNames.OrderBy(kv => kv.Value))
            {
                var len = global::System.Text.Encoding.UTF8.GetByteCount(kv.Key);
                var literal = cg._literals.Add(global::System.Text.Encoding.UTF8.GetBytes(kv.Key).Append((byte)0));
                fns.Append($"        {kv.Value} => new ConstSlice<byte>({literal}, {len}),\n");
            }
            var unknown = cg._literals.Add("(unknown)\0"u8.ToArray());
            fns.Append($"        _ => new ConstSlice<byte>({unknown}, 9),\n    }};");
            functionSources.Add(new("__zigErrorName", fns.ToString(helperStart, fns.Length - helperStart)));
        }

        // Ordinary globals become fields of one fixed-address globals struct.
        // Thread-local and explicitly over-aligned objects retain dedicated static
        // owner members because their storage requirements differ.
        var globals = new List<CSharpGlobalSource>();
        cg._stableAddressLocals.Clear();
        cg._globalAddressBases.Clear();
        cg._stableAddressDeclarations = "";
        cg._renderingStaticStorage = true;
        foreach (var g in unit.Globals)
        {
            cg._initializerSourceName = g.Sym.TargetName;
            var field = new StringBuilder();
            var initializer = new StringBuilder();
            var threadField = new StringBuilder();
            var staticMembers = new StringBuilder();
            CSharpGlobalSource Source(bool mapped = true)
            {
                var section = mapped && (ramData || g.Sym.LinkSection is not null)
                    ? new CSharpSectionStorage(NintStorage(g.Sym) ? "nint" : cg.Cs(g.Sym.Type),
                        g.Sym.Type.Unqualified is CType.Array)
                    : null;
                return new(g.Sym.TargetName, field.ToString(), initializer.ToString(),
                    threadField.ToString(), staticMembers.ToString(), section);
            }

            if (g.Sym.IsThreadLocal && g.Init is PinnedArray threadArray)
            {
                threadField.Append($"    public {cg.Cs(g.Sym.Type)} {g.Sym.TargetName};\n");
                cg.EmitThreadLocalArray(staticMembers, g, threadArray);
                globals.Add(Source(mapped: false));
                continue;
            }
            if (g.Sym.IsThreadLocal && g.Init is StructInit threadAggregate)
            {
                threadField.Append($"    public {cg.Cs(g.Sym.Type)}* {g.Sym.TargetName};\n");
                cg.EmitThreadLocalAggregate(staticMembers, g, threadAggregate);
                globals.Add(Source(mapped: false));
                continue;
            }
            if (cg.EmitFlexibleGlobal(staticMembers, initializer, g))
            {
                globals.Add(Source());
                continue;
            }
            if (cg.EmitAlignedGlobal(staticMembers, initializer, g))
            {
                globals.Add(Source());
                continue;
            }
            // A constructor on the lazily allocated thread storage applies the
            // initial value separately for every thread (and program owner).
            if (g.Sym.IsThreadLocal)
            {
                var type = NintStorage(g.Sym) ? "nint" : cg.Cs(g.Sym.Type);
                var value = g.Init is { } tlsInit ? cg.Coerced(tlsInit, g.Sym.Type) : null;
                if (value is not null && NintStorage(g.Sym)) value = $"(nint)({value})";
                threadField.Append($"    public {type} {g.Sym.TargetName}");
                if (value is not null) threadField.Append($" = {value}");
                threadField.Append(";\n");
                globals.Add(Source(mapped: false));
                continue;
            }
            // A pointer/fn-ptr global whose address is taken is stored as `nint` so
            // Unsafe.AsPointer / Volatile.* accept it (CS0306) — the init pointer
            // value is cast to nint, reads cast back. (Backend decision from the
            // abstract AddressTaken fact.)
            if (NintStorage(g.Sym))
            {
                field.Append($"    public nint {g.Sym.TargetName};\n");
                if (g.Init is { } i0)
                    initializer.Append($"        {GlobalStorageReferences.Emit(g.Sym.TargetName)} = (nint)({cg.Coerced(i0, g.Sym.Type)});\n");
                globals.Add(Source());
                continue;
            }
            field.Append($"    public {cg.Cs(g.Sym.Type)} {g.Sym.TargetName};\n");
            if (g.Init is PinnedArray arrayInit)
            {
                cg.EmitGlobalArrayInitializer(initializer, g, arrayInit);
                globals.Add(Source());
                continue;
            }
            if (cg.EmitLargeStaticAggregateInitializer(initializer, g))
            {
                globals.Add(Source());
                continue;
            }
            var init = g.Init is { } i ? cg.Coerced(i, g.Sym.Type) : null;
            if (init != null) initializer.Append($"        {GlobalStorageReferences.Emit(g.Sym.TargetName)} = {init};\n");
            globals.Add(Source());
        }

        cg._renderingStaticStorage = false;

        // struct/union/enum type declarations → the top-level type-decls section.
        var structs = new StringBuilder();
        var typeDeclarations = new Dictionary<string, string>(StringComparer.Ordinal);
        var structTexts = new string?[unit.Types.Count];
        bool reachedMore;
        do
        {
            reachedMore = false;
            for (var i = 0; i < unit.Types.Count; i++)
            {
                var type = unit.Types[i];
                if (structTexts[i] is not null
                    || unit.PrunableTypes.Contains(type.Name) && !cg._target.RenderedNamedTypes.Contains(type.Name)) continue;
                structTexts[i] = cg.StructText(type);
                reachedMore = true;
            }
        } while (reachedMore);
        for (var i = 0; i < structTexts.Length; i++)
            if (structTexts[i] is { } text) typeDeclarations.Add(unit.Types[i].Name, text);
        var optionalArrays = cg._target.OptionalArrayTypesText(publicTypes);
        if (optionalArrays.Length > 0) typeDeclarations.Add("__zigOptionalArrays", optionalArrays);
        foreach (var optional in cg._target.AlignedOptionalTypesText(publicTypes)) typeDeclarations.Add(optional.Key, optional.Value);
        foreach (var array in cg._target.ArrayValueTypesText(publicTypes)) typeDeclarations.Add(array.Key, array.Value);
        foreach (var en in unit.Enums) { typeDeclarations.Add(en.Name, cg.EnumText(en)); }
        foreach (var factory in cg._aggregateFactories) { typeDeclarations.Add(factory.Key, factory.Value); }
        // One independently keyed partial declaration per function lets object
        // linking coalesce the same canonical address across translation units.
        foreach (var pointer in cg._functionPointers.OrderBy(pointer => pointer.Key, StringComparer.Ordinal))
            typeDeclarations.Add(FunctionPointerNames.TypeKeyPrefix + pointer.Key, pointer.Value);
        foreach (var request in cg._offsetDocument.Requests.OrderBy(request => request.Name, StringComparer.Ordinal))
        {
            var document = cg._offsetDocument.ForRequest(request);
            typeDeclarations.Add(request.Name, document.Serialize() + document.Materialize());
        }
        if (unit.Types.Any(t => (t.ZigStorage is not null || t.ZigZeroOwner is not null) && typeDeclarations.ContainsKey(t.Name)))
        {
            const string guardName = "__DotccZigStorageProfileGuardR49";
            var guard = "internal static class " + guardName + "\n{\n"
                + "    [global::System.Runtime.CompilerServices.ModuleInitializer]\n"
                + "    internal static void Check()\n    {\n"
                + "        if (!global::System.OperatingSystem.IsLinux() || global::System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != global::System.Runtime.InteropServices.Architecture.X64 || !global::System.BitConverter.IsLittleEndian || global::System.IntPtr.Size != 8 || global::System.Environment.Version.Major != 10)\n"
                + "            throw new global::System.PlatformNotSupportedException(\"" + ZigStorageLayout.AcceptedProfile + "\");\n    }\n}\n";
            typeDeclarations.Add(guardName, guard);
        }
        foreach (var declaration in typeDeclarations.Values) structs.Append(declaration);
        cg.AddMacroConstants(unit, typeDeclarations);
        cg.AddEnumConstants(unit, typeDeclarations);
        cg._literals.AddDeclarations(typeDeclarations);

        // Zig test-mode manifest (empty for a normal build): each test's display name paired with the
        // emitted method name (TargetName — the same spelling `Func` above prints at line ~411), so the
        // shell's test runner can call each `__zigtest_N()` by bare name.
        var tests = unit.Tests.Count > 0
            ? unit.Tests.Select(t => (t.Name, t.Sym.TargetName)).ToList()
            : null;

        return new CSharpBackendResult(fns.ToString(), structs.ToString(), Aliases: string.Concat(cg._enumAliases.Order(StringComparer.Ordinal).Select(name => Compiler.EnumAliasMarker + name + "\n")), globals, mainArity, exports, mainReturnsVoid, mainReturnsErrUnion, mainErrPayloadIsVoid, tests, typeDeclarations, functionSources, unit.IdentityMetadata(),
            inlineMetadata ? unit.Functions.Where(f => f.Sym.IsInline || f.Sym.Storage == Storage.Static).ToDictionary(f => f.Sym.TargetName,
                f => InlineFunctionMetadata.From(f, unit, cg._usedFunctionAddresses.Contains(f.Sym.TargetName))) : null,
            cg._usedFunctionAddresses, cg._externalSectionStorage);
    }

    // ---- type declarations -----------------------------------------------

    /// <summary>Render a struct/union type. A union uses
    /// <c>[StructLayout(LayoutKind.Explicit)]</c> with every field at
    /// <c>[FieldOffset(0)]</c> (C overlays all members at the same address).</summary>
    private string StructText(StructTypeDef t)
    {
        ValidateZigAggregate(t);
        if (t.ZigStorage is { } zig) return ZigStorageStructText(t, zig);
        var wrappers = new StringBuilder();   // [InlineArray] wrapper types for non-primitive array members
        var sb = new StringBuilder();
        if (t.ZigZeroOwner is { } ownerProof)
            sb.Append(ZigStorageObjectMetadata.BodyPrefix).Append(AggregateIdentities.Hash(ZigStorageObjectMetadata.ZeroOwnerContract(ownerProof))).Append('\n');
        var flexibleField = t.Fields.FirstOrDefault(field => field.Type.Unqualified is CType.Array { Count: 0 });
        var hasZeroSizedMember = t.Fields.Any(field => IsZeroSizedAggregate(field.Type));
        DotCC.Layout.LayoutInfo? headerLayout = null;
        // Explicit field offsets/extent preserve requested C alignment and the
        // padding it introduces in containing aggregates. Storage alignment is
        // enforced separately by the aligned object/array allocation path.
        var alignedLayout = HasRequestedTypeAlignment(t.Name) ? _offsetModel.Aggregate(t.Name) : null;
        var bitFieldLayout = t.Fields.Any(field => field.IsBitField) && t.Layout != AggregateLayout.Packed
            ? _offsetModel.Aggregate(t.Name) : null;
        if (flexibleField.Type is not null)
        {
            headerLayout = _offsetModel.Aggregate(t.Name);
            if (headerLayout.Alignment > 128 || (headerLayout.Size != 0 && headerLayout.Size < headerLayout.Alignment))
                throw new IrUnsupportedException("flexible-array header storage alignment/size for " + t.Name);
            // Register through the same path as explicit C offsetof expressions.
            // Both StructLayout constants and the pointer getter use emitted constants.
            Expr(new OffsetOf(new CType.Named(t.Name), new[] { flexibleField.Name }, flexibleField.Type) { Type = CType.SizeT });
            var layoutClass = DotCC.Layout.OffsetDocument.RequestName(t.Name, new[] { flexibleField.Name });
            sb.Append("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Explicit, Size = ")
                .Append(layoutClass).Append(".Size, Pack = ").Append(layoutClass).Append(".Alignment)]\n");
        }
        else if (bitFieldLayout is not null || alignedLayout is not null || hasZeroSizedMember)
        {
            headerLayout = bitFieldLayout ?? alignedLayout ?? _offsetModel.Aggregate(t.Name);
            // CLR Pack is bounded. Explicit offsets and the aligned storage
            // paths still use the full C layout and alignment.
            sb.Append("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Explicit, Size = ")
                .Append(headerLayout.Size).Append(", Pack = ").Append(Math.Min(headerLayout.Alignment, 128)).Append(")]\n");
        }
        else if (t.IsUnion)
        {
            sb.Append("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Explicit)]\n");
        }
        else if (t.Layout == AggregateLayout.Sequential)
        {
            // Zig `extern struct` — pin guaranteed C-ABI sequential layout.
            sb.Append("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential)]\n");
        }
        else if (t.Layout == AggregateLayout.Packed)
        {
            // Zig `packed struct` — byte-pack with no inter-field padding (V1: Pack=1, not bit-packed).
            sb.Append("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]\n");
        }
        sb.Append(_publicTypes ? "public unsafe partial struct " : "unsafe partial struct ").Append(Cs(new CType.Named(t.Name))).Append("\n{\n");
        if (headerLayout is { Size: > 0 })
        {
            // Preserve the model's alignment even if only unnamed bitfields or
            // a flexible tail impose storage/alignment requirements. The anchor
            // overlays real header bytes and never reserves a tail element.
            var anchor = headerLayout.Alignment switch { 1 => "byte", 2 => "ushort", 4 => "uint", _ => "ulong" };
            sb.Append("    [global::System.Runtime.InteropServices.FieldOffset(0)]\n    private ").Append(anchor).Append(" __dotcc_flex_alignment;\n");
        }
        var bitUnitCounter = 0;
        for (var fi = 0; fi < t.Fields.Count; )
        {
            var f = t.Fields[fi];
            // Unpacked C fields use the shared GNU LP64 position map. Packed
            // aggregates retain their existing complete, same-sized units.
            // Named accessors truncate stores and sign-extend signed reads.
            if (f.IsBitField)
            {
                if (bitFieldLayout is not null)
                {
                    var end = fi;
                    while (end < t.Fields.Count && t.Fields[end].IsBitField) end++;
                    sb.Append(PackMappedBitFields(t.Fields, fi, end, bitFieldLayout, ref bitUnitCounter));
                    fi = end;
                    continue;
                }
                var run = new List<StructField>();
                var fj = fi;
                while (fj < t.Fields.Count && t.Fields[fj].IsBitField) { run.Add(t.Fields[fj]); fj++; }
                var storageOffsets = headerLayout?.StorageOffsets.Where(pair => pair.Key >= fi && pair.Key < fj)
                    .OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
                sb.Append(PackBitFieldRun(run, t.IsUnion, ref bitUnitCounter, storageOffsets));
                fi = fj;
                continue;
            }
            if (f.Type.Unqualified is CType.VoidType) { fi++; continue; }
            if (f.Type.Unqualified is CType.Array { Count: 0 })
            {
                var offset = Expr(new OffsetOf(new CType.Named(t.Name), new[] { f.Name }, f.Type) { Type = CType.SizeT });
                sb.Append("    public ").Append(Cs(f.Type)).Append(' ').Append(FieldTarget(f)).Append("\n    {\n        get\n        {\n            fixed (")
                    .Append(Cs(new CType.Named(t.Name))).Append("* __self = &this)\n            {\n                return (").Append(Cs(f.Type)).Append(")((byte*)__self + ")
                    .Append(offset).Append(");\n            }\n        }\n    }\n");
                fi++;
                continue;
            }
            if (ZigZero(f.Type))
            {
                sb.Append("    public ").Append(Cs(f.Type)).Append(' ').Append(FieldTarget(f))
                    .Append(" { get => default; set { } }\n");
                fi++;
                continue;
            }
            if (IsZeroSizedAggregate(f.Type))
            {
                // The CLR's minimum value-type extent is one byte. Reading or
                // writing this field must leave its C neighbor intact. Address
                // expressions use the actual member offset in ZeroSizedMemberAddress.
                sb.Append("    public ").Append(Cs(f.Type)).Append(' ').Append(FieldTarget(f))
                    .Append(" { get => default; set { } }\n");
                fi++;
                continue;
            }
            if (headerLayout is not null)
                sb.Append("    [global::System.Runtime.InteropServices.FieldOffset(").Append(headerLayout.Offsets[f.Name]).Append(")]\n");
            else if (t.IsUnion) { sb.Append("    [global::System.Runtime.InteropServices.FieldOffset(0)]\n"); }
            // An array member is C-inline storage, not a pointer field. A primitive
            // element lowers to a C# `fixed` buffer (inline, indexable, decays to a
            // pointer with no bounds check — both for free, matching C). A
            // non-primitive element (struct / pointer) can't be a `fixed` buffer, so
            // it gets a generated [InlineArray] wrapper; access routes through the
            // element pointer (see the Member case) to restore over-indexing + decay.
            if (f.Type.Unqualified is CType.Array arr)
            {
                var flat = arr.FlatElement;
                var count = FlatCount(arr);
                var fid = FieldTarget(f);
                if (IsFixedBufferType(Cs(flat)))
                {
                    sb.Append("    public fixed ").Append(Cs(flat)).Append(' ').Append(fid).Append('[').Append(count).Append("];\n");
                }
                else
                {
                    // Escape the complete synthesized identifier, not an embedded
                    // keyword field (e.g. C `null` must not become `_@null`).
                    var wrap = DotCC.EmitHelpers.Id($"__IA_{Cs(new CType.Named(t.Name)).TrimStart('@')}_{(f.TargetName ?? f.Name).TrimStart('@')}");
                    var element = Cs(flat);
                    if (flat.IsPointerLowered)
                    {
                        // InlineArray's element must be a valid generic argument.
                        // A one-field unmanaged struct keeps pointer size/alignment
                        // and lets managed consumers index or form spans of cells.
                        // Translated C still accesses the same storage through T*.
                        var cell = wrap + "_Element";
                        wrappers.Append(_publicTypes ? "public unsafe partial struct " : "unsafe partial struct ")
                            .Append(cell).Append("\n{\n    public ").Append(element).Append(" Value;\n}\n\n");
                        element = cell;
                    }
                    wrappers.Append("[global::System.Runtime.CompilerServices.InlineArray(").Append(count).Append(")]\n")
                        .Append(_publicTypes ? "public unsafe partial struct " : "unsafe partial struct ")
                        .Append(wrap).Append("\n{\n    public ").Append(element).Append(" _e;\n}\n\n");
                    sb.Append("    public ").Append(wrap).Append(' ').Append(fid).Append(";\n");
                }
                fi++;
                continue;
            }
            sb.Append("    public ").Append(Cs(f.Type)).Append(' ').Append(FieldTarget(f)).Append(";\n");
            fi++;
        }
        if (_publicTypes) AppendPromotedProperties(sb, t);
        sb.Append("}\n\n");
        return wrappers.Append(sb).ToString();
    }

    /// <summary>Render a C enum as a real C# <c>enum Name : underlying { … }</c>.
    /// The explicit <c>: underlying</c> matches C's int default (or a C23 fixed
    /// base); each enumerator carries its (auto-incremented or explicit) value.</summary>
    private string EnumText(EnumTypeDef e)
    {
        var sb = new StringBuilder();
        sb.Append(_publicTypes ? "public enum " : "enum ").Append(Cs(new CType.Enum(e.Name, e.Underlying))).Append(" : ").Append(Cs(e.Underlying)).Append("\n{\n");
        foreach (var m in e.Members)
        {
            sb.Append("    ").Append(EnumMemberTarget(new CType.Enum(e.Name, e.Underlying), m.Name)).Append(" = ")
              .Append(e.Underlying.Unqualified is CType.Prim { Integer: true, Signed: false, Bytes: 8 }
                  ? unchecked((ulong)m.Value).ToString(global::System.Globalization.CultureInfo.InvariantCulture)
                  : m.Value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)).Append(",\n");
        }
        sb.Append("}\n\n");
        return sb.ToString();
    }

    /// <summary>In C an enum IS an integer type — it participates in arithmetic,
    /// bitwise, shift, relational, condition and switch contexts as its underlying
    /// integer. C# allows only a few enum operators, so decay an enum-typed operand
    /// to <see cref="CType.Enum.Underlying"/> before it reaches such a context (a
    /// <c>(int)EnumName.Member</c> cast). Recasting at enum-typed SINKS is the
    /// inverse, handled by <see cref="TryCoerceCast"/>. A non-enum operand passes
    /// through unchanged.</summary>
    private static CExpr DecayEnum(CExpr e) =>
        e.Type.Unqualified is CType.Enum en
            ? new Cast(en.Underlying, e) { Type = en.Underlying, Pos = e.Pos }
            : e;

    /// <summary>Pack a maximal run of consecutive bit-fields into same-size storage
    /// units and emit them. A unit is a single private backing field of the declared
    /// integer type's size (so <c>sizeof</c> + member offsets match C's layout);
    /// consecutive bit-fields of the SAME size share a unit, LSB-first, until it
    /// fills (then a new unit starts), and a differing size or a zero-width member
    /// (<c>int : 0;</c>) forces a fresh unit. Each NAMED member gets a masked /
    /// sign-extended accessor property over its unit's backing field — value
    /// semantics (modular store, signed sign-extension on read). Anonymous members
    /// reserve bits but get no accessor. This legacy packed path reserves full
    /// units; unpacked C storage is emitted by <see cref="PackMappedBitFields"/>.
    /// A union puts every unit at
    /// <c>[FieldOffset(0)]</c> (all members overlay).</summary>
    private string PackBitFieldRun(IReadOnlyList<StructField> run, bool isUnion, ref int unitCounter,
        IReadOnlyList<int>? explicitOffsets = null)
    {
        var units = new List<(int Bytes, List<(StructField F, int Off)> Members)>();
        int curBytes = -1; List<(StructField, int)>? curMembers = null; var used = 0;
        void Close()
        {
            if (curMembers is not null) { units.Add((curBytes, curMembers)); }
            curMembers = null; curBytes = -1; used = 0;
        }
        foreach (var f in run)
        {
            var bytes = BitUnitBytes(f.Type);
            var w = f.BitWidth!.Value;
            if (w == 0) { Close(); continue; }       // zero-width → storage-unit boundary
            if (curMembers is null || curBytes != bytes || used + w > bytes * 8)
            {
                Close();
                curMembers = new List<(StructField, int)>();
                curBytes = bytes;
            }
            curMembers.Add((f, used));
            used += w;
        }
        Close();

        var sb = new StringBuilder();
        var storageIndex = 0;
        foreach (var (bytes, members) in units)
        {
            var id = "__bf" + unitCounter++;
            var (ut, _) = BitStorage(bytes);
            if (explicitOffsets is not null)
                sb.Append("    [global::System.Runtime.InteropServices.FieldOffset(").Append(explicitOffsets[storageIndex++]).Append(")]\n");
            else if (isUnion) { sb.Append("    [global::System.Runtime.InteropServices.FieldOffset(0)]\n"); }
            sb.Append("    private ").Append(ut).Append(' ').Append(id).Append(";\n");
            foreach (var (f, off) in members)
            {
                if (f.Name.Length == 0) { continue; }   // anonymous padding — no accessor
                sb.Append(BitFieldAccessor(f, id, bytes, off));
            }
        }
        return sb.ToString();
    }

    private string PackMappedBitFields(IReadOnlyList<StructField> fields, int start, int end,
        DotCC.Layout.LayoutInfo layout, ref int unitCounter)
    {
        var sb = new StringBuilder();
        var units = new Dictionary<(int Offset, int Bytes), string>();
        var nextUnit = unitCounter;
        string Storage(int offset, int bytes)
        {
            var key = (offset, bytes);
            if (!units.TryGetValue(key, out var unit))
            {
                unit = "__bf" + nextUnit++;
                units.Add(key, unit);
                sb.Append("    [global::System.Runtime.InteropServices.FieldOffset(").Append(offset)
                    .Append(")]\n    private ").Append(BitStorage(bytes).Cs).Append(' ').Append(unit).Append(";\n");
            }
            return unit;
        }
        for (var groupStart = start; groupStart < end;)
        {
            if (fields[groupStart].BitWidth == 0) { groupStart++; continue; }
            var groupEnd = groupStart + 1;
            while (groupEnd < end && fields[groupEnd].BitWidth != 0) groupEnd++;
            List<(int Offset, int Bytes)>? chunks = null;
            for (var index = groupStart; index < groupEnd; index++)
            {
                var field = fields[index];
                if (field.Name.Length == 0) continue;
                var location = layout.BitFields[index];
                if (layout.BitFieldScalars.TryGetValue((location.Offset, location.Bytes), out var scalar))
                {
                    var unit = Storage(scalar.Offset, scalar.Bytes);
                    sb.Append(BitFieldAccessor(field, unit, scalar.Bytes, location.Bit - (scalar.Offset - location.Offset) * 8));
                    continue;
                }
                // Ordinary members and zero-width fields bound independent C
                // memory locations. Tile only this group's occupied bytes with
                // aligned integers, sharing those fields across its accessors.
                if (chunks is null)
                {
                    var first = int.MaxValue;
                    var last = 0;
                    for (var member = groupStart; member < groupEnd; member++)
                    {
                        var place = layout.BitFields[member];
                        first = Math.Min(first, place.Offset + place.Bit / 8);
                        last = Math.Max(last, place.Offset + (place.Bit + fields[member].BitWidth!.Value + 7) / 8);
                    }
                    chunks = new();
                    for (var offset = first; offset < last;)
                    {
                        var bytes = 1;
                        while (bytes < 8 && bytes * 2 <= layout.Alignment && offset % (bytes * 2) == 0 && bytes * 2 <= last - offset)
                            bytes *= 2;
                        chunks.Add((offset, bytes));
                        offset += bytes;
                    }
                }
                var bitStart = (long)location.Offset * 8 + location.Bit;
                var bitEnd = bitStart + field.BitWidth!.Value;
                var parts = new List<(string Unit, int Bytes, int Bit, int ValueBit, int Width)>();
                foreach (var chunk in chunks)
                {
                    var chunkStart = (long)chunk.Offset * 8;
                    var firstBit = Math.Max(bitStart, chunkStart);
                    var lastBit = Math.Min(bitEnd, chunkStart + chunk.Bytes * 8);
                    if (firstBit >= lastBit) continue;
                    parts.Add((Storage(chunk.Offset, chunk.Bytes), chunk.Bytes, (int)(firstBit - chunkStart),
                        (int)(firstBit - bitStart), (int)(lastBit - firstBit)));
                }
                sb.Append(parts.Count == 1
                    ? BitFieldAccessor(field, parts[0].Unit, parts[0].Bytes, parts[0].Bit)
                    : SplitBitFieldAccessor(field, parts));
            }
            groupStart = groupEnd;
        }
        unitCounter = nextUnit;
        return sb.ToString();
    }

    private string SplitBitFieldAccessor(StructField field,
        IReadOnlyList<(string Unit, int Bytes, int Bit, int ValueBit, int Width)> parts)
    {
        var width = field.BitWidth!.Value;
        var mathBits = width > 32 || parts.Any(part => part.Bytes == 8) ? 64 : 32;
        var mathUnsigned = mathBits == 64 ? "ulong" : "uint";
        var mathSigned = mathBits == 64 ? "long" : "int";
        var pieces = new List<string>();
        var setters = new StringBuilder();
        foreach (var part in parts)
        {
            var mask = part.Width == 64 ? ulong.MaxValue : (1UL << part.Width) - 1;
            var maskLiteral = LitForUnit(mask, mathBits / 8);
            var all = part.Bytes == 8 ? ulong.MaxValue : (1UL << (part.Bytes * 8)) - 1;
            var clearLiteral = LitForUnit(all & ~(mask << part.Bit), part.Bytes);
            var storageType = BitStorage(part.Bytes).Cs;
            pieces.Add($"((({mathUnsigned})({part.Unit} >> {part.Bit}) & {maskLiteral}) << {part.ValueBit})");
            setters.Append($"            {part.Unit} = ({storageType})(({part.Unit} & {clearLiteral}) | " +
                $"({storageType})(((({mathUnsigned})value >> {part.ValueBit}) & {maskLiteral}) << {part.Bit}));\n");
        }
        var value = string.Join(" | ", pieces);
        var type = Cs(field.Type);
        var getter = IsSignedBitField(field.Type)
            ? $"({type})((({mathSigned})({value}) << {mathBits - width}) >> {mathBits - width})"
            : $"({type})({value})";
        return $"    public {type} {FieldTarget(field)}\n    {{\n        get => {getter};\n        set\n        {{\n{setters}        }}\n    }}\n";
    }

    /// <summary>The storage-unit size (bytes) for a bit-field — its declared integer
    /// type's size for the legacy packed path; an enum bit-field uses
    /// its underlying size. Falls back to 4 for an unexpected size.</summary>
    private static int BitUnitBytes(CType t)
    {
        var b = t.SizeOf;
        return b is 1 or 2 or 4 or 8 ? b : 4;
    }

    /// <summary>The unsigned C# storage type (and its bit width) for a bit-field unit
    /// of the given byte size. Unsigned storage keeps the write-masking sign-clean;
    /// each member's accessor re-applies its own signedness on read.</summary>
    private static (string Cs, int Bits) BitStorage(int bytes) => bytes switch
    {
        1 => ("byte", 8),
        2 => ("ushort", 16),
        8 => ("ulong", 64),
        _ => ("uint", 32),
    };

    /// <summary>Whether a bit-field's declared type is signed (drives sign-extension
    /// on read). Non-fixed C enums carry their inferred bit-field signedness;
    /// explicitly fixed enum types follow their underlying type.</summary>
    private static bool IsSignedBitField(CType t) => t.Unqualified switch
    {
        CType.Prim p => p.Signed,
        CType.Enum e => e.BitFieldSigned ?? IsSignedBitField(e.Underlying),
        _ => false,
    };

    /// <summary>Emit a masked / sign-extended accessor property for one named
    /// bit-field member living at bit <paramref name="off"/> of unit
    /// <paramref name="unit"/> (an unsigned backing field of <paramref name="unitBytes"/>
    /// bytes). The getter extracts the field's bits and (signed) sign-extends through
    /// a same-width-or-wider math type; the setter clears the field's bit window and
    /// ORs in the value truncated to the field width — exactly C's value semantics.</summary>
    private string BitFieldAccessor(StructField f, string unit, int unitBytes, int off)
    {
        var inv = global::System.Globalization.CultureInfo.InvariantCulture;
        var bt = Cs(f.Type);                          // declared type spelling ("int" / "uint" / …)
        var fid = FieldTarget(f);
        var (ut, ub) = BitStorage(unitBytes);         // unsigned backing type + its bit width
        var w = f.BitWidth!.Value;
        var signed = IsSignedBitField(f.Type);
        var mw = ub <= 32 ? 32 : 64;                  // shift math is done in int/long (C# promotes < int)
        var mtU = mw == 32 ? "uint" : "ulong";
        var mtS = mw == 32 ? "int" : "long";
        var unitAll = ub >= 64 ? ulong.MaxValue : (1UL << ub) - 1;
        var mask = w >= 64 ? ulong.MaxValue : (1UL << w) - 1;
        var clear = unitAll & ~((mask << off) & unitAll);
        var maskLit = mask.ToString(inv) + (mw == 32 ? "u" : "UL");
        var clearLit = LitForUnit(clear, unitBytes);
        var extract = $"(({mtU})({unit} >> {off}) & {maskLit})";
        var get = signed
            ? $"({bt})((({mtS}){extract} << {mw - w}) >> {mw - w})"   // arithmetic shift sign-extends
            : $"({bt})({extract})";
        var set = $"{unit} = ({ut})(({unit} & {clearLit}) | (({ut})((({mtU})value & {maskLit}) << {off})));";
        return $"    public {bt} {fid} {{ get => {get}; set => {set} }}\n";
    }

    /// <summary>Format an unsigned bit-mask literal in the right C# form for a unit's
    /// storage type — 1/2-byte units take a bare (in-range, positive) <c>int</c>
    /// literal, 4-byte a <c>u</c> suffix, 8-byte a <c>UL</c> suffix.</summary>
    private static string LitForUnit(ulong v, int bytes)
    {
        var inv = global::System.Globalization.CultureInfo.InvariantCulture;
        return bytes switch
        {
            1 or 2 => v.ToString(inv),
            4 => v.ToString(inv) + "u",
            _ => v.ToString(inv) + "UL",
        };
    }

    /// <summary>C# permits a <c>fixed</c> buffer only of these primitive element
    /// types — every other array member must go through an <c>[InlineArray]</c>
    /// wrapper instead.</summary>
    internal static bool IsFixedBufferType(string cs) => cs is
        "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint"
        or "long" or "ulong" or "char" or "float" or "double";

    // ---- functions -------------------------------------------------------

    private HashSet<Symbol> _scopedVaListLocals = new(ReferenceEqualityComparer.Instance);
    private string? _nativeVaListPointer;

    private string LocalType(Symbol symbol)
        => (VaListLifetimeValidator.IsCursorReference(symbol.Type) || _scopedVaListLocals.Contains(symbol)
            ? "scoped " : "") + (symbol.Type.Unqualified is CType.VoidType ? "Unit" : Cs(symbol.Type));

    private string Func(FuncDef fn)
    {
        _globalAddressBases.Clear();
        _addressReuseAllowed = true;
        _addressLocalNames = new(fn.Params.Select(parameter => parameter.TargetName), StringComparer.Ordinal);
        var startsNativeVaList = false;
        WalkAddressStatements(fn.Body, statement =>
        {
            if (statement is DeclStmt declaration)
                foreach (var local in declaration.Decls) _addressLocalNames.Add(local.Sym.TargetName);
        }, expression =>
        {
            if (expression is VarRef variable) _addressLocalNames.Add(variable.Sym.TargetName);
            if (expression is Call { Callee: "va_start", Args.Count: > 0 } call)
                startsNativeVaList |= IsNativeVaList(call.Args[0].Type);
        });
        _nativeVaListPointer = null;
        if (startsNativeVaList)
        {
            if (!fn.Variadic) throw new CompileException("va_start requires a variadic function");
            var index = 0;
            do { _nativeVaListPointer = "__dotcc_va_" + index++; }
            while (!_addressLocalNames.Add(_nativeVaListPointer));
        }
        _zigPlaceHelpers.Clear();
        _zigFunctionActive = true;
        _alignedArraySymbols.Clear();
        _scopedVaListLocals = VaListLifetimeValidator.ScopedLocals(fn);
        var retTy = fn.Sym.Type is CType.Func f ? f.Return : CType.Int;
        _currentRet = retTy;
        _hasInlineArgumentDomains = fn.Params.Any(parameter => parameter.GnuInlineArgumentValues is { Length: > 1 });
        var ps = string.Join(", ", fn.Params.Where(p => p.Type.Unqualified is not CType.VoidType).Select(p => $"{LocalType(p)} {p.TargetName}"));
        // A variadic C function gets a trailing `params ReadOnlySpan<VaArg> _va`; C# converts
        // each variadic actual to a VaArg at the call site (carries pointers too).
        if (fn.Variadic) { ps = ps.Length == 0 ? "params ReadOnlySpan<VaArg> _va" : ps + ", params ReadOnlySpan<VaArg> _va"; }
        var sb = new StringBuilder();
        // C23 `[[deprecated]]` / `[[deprecated("msg")]]` → [Obsolete]: the .NET
        // build of the emitted program warns at managed call sites, mirroring the
        // C compiler's deprecation warning (C's is a warning, so no error:true).
        if (fn.Sym.Deprecated is { } dep)
        {
            sb.Append(dep.Length == 0 ? "[global::System.Obsolete]\n" : $"[global::System.Obsolete({CsQuote(dep)})]\n");
        }
        // `_Noreturn` (C11) / `noreturn` / `[[noreturn]]` (C23) → [DoesNotReturn] —
        // a real flow-analysis hint (C#'s nullable analysis honors it), the faithful
        // lowering of "control never comes back". Fully qualified: the emitted
        // program has no `using System.Diagnostics.CodeAnalysis`.
        if (fn.Sym.IsNoReturn) { sb.Append("[global::System.Diagnostics.CodeAnalysis.DoesNotReturn]\n"); }
        // `inline` (C99) → [MethodImpl(AggressiveInlining)] — a real JIT hint, the
        // faithful lowering of C's "please inline this". Short spelling: the shell's
        // usings include System.Runtime.CompilerServices.
        if (fn.Sym.IsInline) { sb.Append("[MethodImpl(MethodImplOptions.AggressiveInlining)]\n"); }
        sb.Append($"{(_instanceMethods ? "/*__dotcc_instance_method__*/" : "static")} unsafe {Cs(retTy)} {FunctionName(fn.Sym)}({ps})\n");
        // C lets a goto jump INTO a nested block; C# scopes labels to their
        // block. Hoist labeled tails until every goto is legal (no-op for the
        // overwhelming majority of functions — see GotoScopeNormalizer).
        var body = GotoScopeNormalizer.Normalize(ExternalSwitchEntryNormalizer.Normalize(fn.Body));
        body = GotoDeclarationNormalizer.Normalize(body);
        body = PrepareFunctionSwitchEntries(body);
        _functionBody = body;
        _functionJumps = null;
        _hasExpressionJump = false;
        PrepareRepeatedArrayStorage(body);
        PrepareStableAddressScope(visit => WalkStableAddressStatements(body, visit));
        _stableAddressDeclarations = RepeatedArrayDeclarations();
        // A Zig `!T` function (error-union return) wraps its body so a propagated
        // `try` (ZigErrorReturn) converts back to an `Err` return — the exception-based
        // early-return-out-of-an-expression, modeled on the setjmp lowering. A `!void`
        // body that falls off the end is a Zig success, so it returns Ok(default).
        if (retTy is CType.ErrorUnion eu)
        {
            var unionType = Cs(eu);
            sb.Append("{\n");
            foreach (var parameter in fn.Params.Where(RequiresAlignedObject))
                EmitAlignedLocal(sb, Pad(1), parameter, parameter.TargetName);
            sb.Append(Pad(1)).Append("try\n");
            Stmt(sb, body, 1);
            sb.Append(Pad(1)).Append($"catch (ZigErrorReturn __e) {{ return {unionType}.Err(__e.Code); }}\n");
            if (eu.Payload is CType.VoidType && !Terminates(body))
            {
                sb.Append(Pad(1)).Append($"return {unionType}.Ok(default);\n");
            }
            sb.Append("}\n");
            return FinishZigStorageFunction(sb.ToString());
        }
        if (fn.Params.Any(RequiresAlignedObject) || _nativeVaListPointer is not null)
        {
            sb.Append("{\n");
            foreach (var parameter in fn.Params.Where(RequiresAlignedObject))
                EmitAlignedLocal(sb, Pad(1), parameter, parameter.TargetName);
            if (_nativeVaListPointer is { } pointer)
                sb.Append(Pad(1)).Append("fixed (VaArg* ").Append(pointer).Append(" = _va)\n");
            Stmt(sb, body, 1);
            sb.Append("}\n");
        }
        else Stmt(sb, body, 0);
        return FinishZigStorageFunction(sb.ToString());
    }

    /// <summary>Render decoded text as a C# string literal — for an attribute
    /// argument like <c>[Obsolete("…")]</c>. Escapes the characters a decoded C
    /// string message can carry that C# literals treat specially (the message was
    /// already unescaped from its C spelling, so this is a plain re-quote).</summary>
    private static string CsQuote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ': sb.Append("\\u").Append(((int)ch).ToString("x4")); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.Append('"').ToString();
    }

    // ---- comma-operator statement hoisting -------------------------------
    // A value-context comma `(e1, …, eN)` evaluates e1..e(N-1) for side effects and
    // yields eN. Rather than an IIFE delegate (which can't take the address of a
    // captured local — CS1686 — and can't carry a void operand), at a once-evaluated
    // statement position the leading operands are HOISTED as statements emitted
    // before the statement, and only eN stays in place. Loop conditions/posts
    // (re-evaluated each iteration) keep the closure form, where hoisting is wrong.

    /// <summary>Leading comma operands awaiting emission before the current statement
    /// (populated while <see cref="_canHoist"/> is set).</summary>
    private readonly List<string> _pending = new();
    /// <summary>True while rendering a once-evaluated statement-level expression, so a
    /// value comma hoists its leading operands instead of forming a closure.</summary>
    private bool _canHoist;

    /// <summary>Bumped each time hoisted statements are actually emitted — lets
    /// <see cref="Nested"/> tell whether a braceless body hoisted (and so must be
    /// braced to keep the hoisted statements inside the controller).</summary>
    private int _hoistedCount;

    /// <summary>Monotonic counter naming the block-local temps an array compound
    /// literal hoists to (<c>__cl0</c>, <c>__cl1</c>, …) when it appears outside
    /// initializer position. Unique within any function scope; never reset.</summary>
    private int _clCounter;

    private void FlushPending(StringBuilder sb, string pad)
    {
        if (_pending.Count == 0) { return; }
        foreach (var p in _pending) { sb.Append(pad).Append(p).Append(";\n"); }
        _pending.Clear();
        _hoistedCount++;
    }

    /// <summary>Render a statement-level expression with comma-hoisting enabled, emit
    /// any hoisted leading statements, and return the (value) text for the statement.</summary>
    private string Hoist(StringBuilder sb, string pad, global::System.Func<string> render)
    {
        var prev = _canHoist;
        _canHoist = true;
        var text = render();
        _canHoist = prev;
        FlushPending(sb, pad);
        return text;
    }

    /// <summary>Render a sub-expression that is NOT always evaluated (the right
    /// operand of <c>&amp;&amp;</c>/<c>||</c>, a ternary arm) with hoisting disabled —
    /// a comma there must keep its side effect conditional (the inline closure form),
    /// not lift it out where it would run unconditionally.</summary>
    private string NoHoist(global::System.Func<string> render)
    {
        var prev = _canHoist;
        _canHoist = false;
        var text = render();
        _canHoist = prev;
        return text;
    }

    private void Stmt(StringBuilder sb, CStmt s, int ind)
    {
        if (s.ScopeCleanup is not null)
            throw new IrUnsupportedException("GNU cleanup outside a supported lexical declaration scope");
        SourceAbiValidation.Statement(s);
        if (s is ArrayDecl zigArray) ValidateZigType(new CType.Array(zigArray.Element, 1));
        if (s is DeclStmt zigDecl) foreach (var declaration in zigDecl.Decls) ValidateZigType(declaration.Sym.Type);
        var pad = Pad(ind);
        switch (s)
        {
            case Block b:
                EmitAddressReuseBlock(sb, b, ind);
                break;
            // Brace-less sequence — children share the ENCLOSING scope (a
            // multi-declarator decl that split into DeclStmt + ArrayDecl).
            case Seq q:
                foreach (var st in q.Stmts) { Stmt(sb, st, ind); }
                break;
            case DeclStmt d:
            {
                // Render the declaration with hoisting enabled (a value-comma
                // initializer hoists its side effects), then flush before the decl.
                var tmp = new StringBuilder();
                var prev = _canHoist;
                _canHoist = true;
                EmitDeclStmt(tmp, d, pad);
                _canHoist = prev;
                FlushPending(sb, pad);
                // C23 `[[maybe_unused]]` → bracket the local(s) with a scoped
                // warning suppression: CS0168 (declared, never used) + CS0219
                // (assigned, never used). The faithful lowering of "don't warn if
                // this stays unused" — the hoisted side effects above are NOT
                // wrapped (they aren't the unused local).
                if (d.MaybeUnused) { sb.Append(pad).Append("#pragma warning disable CS0168, CS0219 // C23 maybe_unused\n"); }
                sb.Append(tmp);
                // CS0219 stays disabled by the generated file's warning policy.
                if (d.MaybeUnused) { sb.Append(pad).Append("#pragma warning restore CS0168\n"); }
                break;
            }
            case ArrayDecl a:
                {
                    if (EmitRepeatedArray(sb, pad, a)) break;
                    if (EmitAlignedArray(sb, pad, a)) break;
                    var row = a.Inits is null ? a.Element.Unqualified as CType.Array : null;
                    var elemCs = Cs(row?.FlatElement ?? a.Element);
                    if (a.Inits is { } inits)
                    {
                        if (TryAggregateBytes(a.Element, inits, out var aggregateBytes))
                        {
                            sb.Append(pad).Append(elemCs).Append("* ").Append(a.Sym.TargetName)
                                .Append(" = stackalloc ").Append(elemCs).Append('[').Append(inits.Count).Append("];\n");
                            AppendAggregateDataCopies(sb, a.Sym.TargetName, a.Element, aggregateBytes);
                            break;
                        }
                        // Coerce each element to the array's element type — a no-op
                        // for byte/int arrays (constant fits), but a char16_t array's
                        // `char` elements need the explicit (char) cast C# requires.
                        sb.Append(pad).Append($"{elemCs}* {a.Sym.TargetName} = stackalloc {elemCs}[]{{ {string.Join(", ", inits.Select(e => Coerced(e, a.Element)))} }};\n");
                    }
                    else
                    {
                        // No initializer → zeroed stackalloc of the given extent.
                        var count = a.CountExpr is { } ce ? Expr(ce) : "0";
                        if (row is not null) count = $"({count}) * {FlatCount(row)}";
                        if (row is not null || a.CountExpr is { } extent && Cs(extent.Type.Unqualified) is "long" or "ulong" or "nint" or "nuint")
                            count = $"checked((int)({count}))";
                        sb.Append(pad).Append($"{elemCs}* {a.Sym.TargetName} = stackalloc {elemCs}[{count}];\n");
                    }
                }
                break;
            case ExprStmt es:
            {
                // A statement-level comma discards every operand's value — emit one
                // statement per operand, BRACED so a braceless nested body (`if (c)
                // (a, b); else …`, `while (…) (a, b);`) stays a single statement. Peel
                // parens / a void cast (`(void)(a, b)`, `api_check`) to find the comma.
                var inner = CFlowFacts.StatementValue(es.Expr);
                // `unreachable()` (C23) → a real C# `throw`, NOT a plain call to
                // the [DoesNotReturn] helper: C#'s CS0161 "not all code paths
                // return" analysis only treats a literal `throw` as a control-flow
                // terminator (it does not consult [DoesNotReturn] on a callee).
                // Emitting the throw here lets the "can't happen" arm of a
                // value-returning function type-check with no bogus return —
                // exactly how __builtin_unreachable lowers to an unreachable
                // terminator. (The runtime helper stays the resolution target for
                // any non-statement-position use.)
                if (IsUnreachableCall(inner))
                {
                    sb.Append(pad).Append("throw new global::System.Diagnostics.UnreachableException(\"unreachable() reached\");\n");
                    break;
                }
                if (CFlowFacts.IsNoReturnCall(inner))
                {
                    // Keep the real call (including its effects), then supply
                    // the explicit terminator C# requires. Braces preserve a
                    // single statement in braceless if/else and loop bodies.
                    sb.Append(pad).Append("{\n");
                    var call = Hoist(sb, Pad(ind + 1), () => RenderStmtExpr(inner));
                    sb.Append(Pad(ind + 1)).Append(call).Append(";\n");
                    sb.Append(Pad(ind + 1)).Append("throw new global::System.Diagnostics.UnreachableException(\"A noreturn function returned.\");\n");
                    sb.Append(pad).Append("}\n");
                    break;
                }
                if (inner is CondExpr { Type.Unqualified: CType.VoidType } ct)
                {
                    // A void-typed ternary in statement position is a real if/else
                    // (CS0173 forbids a void `?:` value) — synthesize an If and recurse
                    // so it nests/braces correctly and takes no trailing `;`.
                    Stmt(sb, new If(ct.Cond, new ExprStmt(ct.Then), new ExprStmt(ct.Else)) { Pos = es.Pos }, ind);
                }
                else if ((inner switch { CommaOp co => co.Items, CommaSeq cs => cs.Items, _ => null }) is { } items)
                {
                    // The comma's value is discarded, so each operand is a statement;
                    // pure operands are dropped (no effect). All pure → an empty stmt.
                    var effects = items.Where(it => !IsPure(it)).ToList();
                    if (effects.Count == 0) { sb.Append(pad).Append(";\n"); }
                    else
                    {
                        sb.Append(pad).Append("{\n");
                        foreach (var item in effects) { Stmt(sb, new ExprStmt(item) { Pos = es.Pos }, ind + 1); }
                        sb.Append(pad).Append("}\n");
                    }
                }
                else if (IsPure(inner))
                {
                    // A pure expression statement is a no-op in C — e.g.
                    // `(void)luaP_isOT;` suppressing an unused-function warning. Emit an
                    // empty statement: there's nothing to evaluate, and a discard of
                    // `&fn` can't even infer a type (CS8183).
                    sb.Append(pad).Append(";\n");
                }
                else
                {
                    var t = Hoist(sb, pad, () => RenderStmtExpr(es.Expr));
                    sb.Append(pad).Append(t).Append(";\n");
                }
                break;
            }
            case Return r:
                if (r.Value is null) { sb.Append(pad).Append("return;\n"); }
                else if (_currentRet.Unqualified is CType.VoidType && r.Value.Type.Unqualified is CType.VoidType or CType.NoReturnType)
                {
                    sb.Append(pad).Append("{\n");
                    Stmt(sb, new ExprStmt(r.Value) { Pos = r.Pos }, ind + 1);
                    if (!CFlowFacts.IsNoReturnCall(r.Value)) sb.Append(Pad(ind + 1)).Append("return;\n");
                    sb.Append(pad).Append("}\n");
                }
                else
                {
                    var rv = Hoist(sb, pad, () => Coerced(r.Value, _currentRet));
                    sb.Append(pad).Append($"return {rv};\n");
                }
                break;
            case Break:
                // Inside a switch tail HOISTED out of its switch (see RenderSwitch), a
                // `break` that meant "leave the switch" must instead skip to the point
                // just past the switch — otherwise it would escape the enclosing loop.
                sb.Append(pad).Append(_breakAsGoto is { } bt ? $"goto {bt};\n" : "break;\n");
                break;
            case Continue: sb.Append(pad).Append(_continueAsGoto is { } continueDestination ? $"goto {continueDestination};\n" : "continue;\n"); break;
            case If f:
                if (TryEmitConstantIf(sb, f, ind)) break;
                // The condition is evaluated once, so a value comma in it can hoist.
                var ifc = Hoist(sb, pad, () => LoopCondition(f.Cond));
                sb.Append(pad).Append($"if ({ifc})\n");
                Nested(sb, f.Then, ind);
                if (f.Else is { } els)
                {
                    sb.Append(pad).Append("else\n");
                    Nested(sb, els, ind);
                }
                break;
            case While w:
                RenderWhile(sb, w, ind);
                break;
            case DoWhile dw:
                RenderDoWhile(sb, dw, ind);
                break;
            case Goto g:
                // A cross-section goto to a label that starts another case section
                // can't be a plain label-goto (C# can't jump into a sibling case —
                // CS0159); it renders as `goto case <V>` via the active switch's map.
                sb.Append(pad).Append(
                    _gotoCaseMap is { } gm && gm.TryGetValue(g.Label, out var jc) ? jc : $"goto {DotCC.EmitHelpers.Id(g.Label)};")
                  .Append('\n');
                break;
            case Labeled lb:
                sb.Append(pad).Append(DotCC.EmitHelpers.Id(lb.Name)).Append(":\n");
                Stmt(sb, lb.Body, ind);
                break;
            case CaseLabelStmt cls:
                // A case/default label nested in a switch-body statement (Duff's
                // device) — printed verbatim (structurally faithful; C# rejects it).
                sb.Append(pad).Append(cls.CaseExpr is { } cse ? $"case {Expr(DecayEnum(cse))}:\n" : "default:\n");
                Stmt(sb, cls.Body, ind);
                break;
            case Switch sw:
                RenderSwitch(sb, sw, ind, pad);
                break;
            case SetjmpGuard sj:
            {
                if (TryEmitSignalJumpGuard(sb, sj, ind, pad)) break;
                // Arm this site with a FRESH token identity so the `when` filter
                // disambiguates nested setjmps: a longjmp reads the SAME env (matches
                // here), while one aimed at a different env carries a different token
                // and propagates past this catch.
                var env = Hoist(sb, pad, () => Coerced(sj.Env, new CType.Pointer(CType.ULongLong)));
                var identity = $"__jmpIdentity{_clCounter++}";
                sb.Append(pad).Append($"ulong {identity} = Libc.ArmJumpBuffer({env});\n");
                sb.Append(pad).Append("try\n");
                GuardBody(sb, sj.TryBody, ind);
                sb.Append(pad).Append($"catch (Libc.JumpBufferException __jmp) when (__jmp.Identity == {identity})\n");
                GuardBody(sb, sj.CatchBody, ind);
                break;
            }
            case SetjmpCapture sc:
            {
                if (TryEmitSignalJumpCapture(sb, sc, ind, pad)) break;
                // Value-capturing setjmp — real C's "returns twice" via goto-restart. Arm a
                // fresh token, label the try, and on a matching longjmp write the jump value
                // into the capture target and re-run the body from the label. The target is
                // reset to 0 after env evaluation, or by its preceding declaration, so the
                // body's switch/if on it takes the normal path first, the recovery path after.
                var envc = Hoist(sb, pad, () => Coerced(sc.Env, new CType.Pointer(CType.ULongLong)));
                var captureIdentity = $"__jmpIdentity{_clCounter++}";
                var label = $"__setjmp_{sc.Id}";
                sb.Append(pad).Append($"ulong {captureIdentity} = Libc.ArmJumpBuffer({envc});\n");
                if (sc.ResetTargetAfterArm)
                    sb.Append(pad).Append($"{Expr(sc.Target)} = 0;\n");
                sb.Append(pad).Append(label).Append(":\n");
                sb.Append(pad).Append("try\n");
                GuardBody(sb, sc.Body, ind);
                sb.Append(pad).Append($"catch (Libc.JumpBufferException __jmp) when (__jmp.Identity == {captureIdentity})\n");
                sb.Append(pad).Append("{\n");
                sb.Append(Pad(ind + 1)).Append($"{Expr(sc.Target)} = ({Cs(sc.Target.Type)})__jmp.Value;\n");
                sb.Append(Pad(ind + 1)).Append($"goto {label};\n");
                sb.Append(pad).Append("}\n");
                break;
            }
            case DeferGuard dg:
            {
                // `defer` → try/finally (cleanup on every exit); `errdefer` → try/catch that
                // runs the cleanup only on a propagating error, then re-throws. Mirrors the
                // SetjmpGuard try precedent; GuardBody braces a braceless body.
                sb.Append(pad).Append("try\n");
                GuardBody(sb, dg.Body, ind);
                if (dg.OnErrorOnly)
                {
                    sb.Append(pad).Append("catch (ZigErrorReturn)\n").Append(pad).Append("{\n");
                    Stmt(sb, dg.Cleanup, ind + 1);
                    sb.Append(Pad(ind + 1)).Append("throw;\n");
                    sb.Append(pad).Append("}\n");
                }
                else
                {
                    sb.Append(pad).Append("finally\n");
                    GuardBody(sb, dg.Cleanup, ind);
                }
                break;
            }
            case ZigErrorThrow zt:
                sb.Append(pad).Append($"throw new ZigErrorReturn((ushort){Expr(zt.Code)});\n");
                break;
            case For fr:
                if (fr.Init is { } storedInit && (ForInitializerNeedsStorage(storedInit)
                    || storedInit is DeclStmt alignedInit && alignedInit.Decls.Any(declaration => RequiresAlignedObject(declaration.Sym))))
                {
                    sb.Append(pad).Append("{\n");
                    Stmt(sb, storedInit, ind + 1);
                    Stmt(sb, fr with { Init = null }, ind + 1);
                    sb.Append(pad).Append("}\n");
                    break;
                }
                var init = fr.Init switch
                {
                    DeclStmt d => DeclInline(d),
                    ExprStmt e => ForPost(e.Expr),
                    _ => "",
                };
                var (cond, preparation) = fr.Cond is null
                    ? ("", Array.Empty<string>()) : PrepareLoopCondition(fr.Cond);
                CStmt? postStatement = PostExitsLoop(fr) ? new Break()
                    : fr.Post is { } step && HasLazyEffects(step) ? new ExprStmt(step) : null;
                var post = fr.Post is null || postStatement is not null ? "" : ForPost(fr.Post);
                var test = preparation.Length == 0 ? cond : "";
                sb.Append(pad).Append($"for ({init}; {test}; {post})\n");
                if (preparation.Length == 0 && postStatement is null)
                {
                    WithNormalBreak(() => Nested(sb, fr.Body, ind));
                    break;
                }
                sb.Append(pad).Append("{\n");
                var loopPad = Pad(ind + 1);
                foreach (var statement in preparation) sb.Append(loopPad).Append(statement).Append(";\n");
                if (preparation.Length != 0)
                    sb.Append(loopPad).Append("if (!(").Append(cond).Append(")) break;\n");
                var postLabel = postStatement is null ? null : "__dotcc_for_post" + _clCounter++;
                WithNormalBreak(() => Nested(sb, fr.Body, ind + 1), postLabel);
                if (postStatement is not null)
                {
                    sb.Append(loopPad).Append(postLabel).Append(":\n");
                    Stmt(sb, postStatement, ind + 1);
                }
                sb.Append(pad).Append("}\n");
                break;
            case FallthroughMarker:
                // C23 `[[fallthrough]];` — no codegen. RenderSwitch synthesizes the
                // fall-through `goto case` regardless (the marker does NOT terminate);
                // it exists only to suppress the -Wimplicit-fallthrough warning.
                break;
            default:
                throw new IrUnsupportedException("codegen stmt " + s.GetType().Name);
        }
    }

    // ---- switch + cross-case label control flow --------------------------

    /// <summary>The active switch's section-start labels, mapped to the
    /// <c>goto case &lt;V&gt;;</c> a cross-section goto to that label renders as
    /// (C# can't jump into a sibling case — CS0159). Replaced (not merged) around a
    /// nested switch so an inner goto to an OUTER label stays a plain label-goto,
    /// which is valid because the outer label is in an enclosing block.</summary>
    private Dictionary<string, string>? _gotoCaseMap;

    /// <summary>When set, a <c>break</c> renders as <c>goto &lt;this&gt;</c> — used
    /// while rendering a switch tail hoisted OUT of its switch, where a `break` that
    /// meant "leave the switch" must skip to just past the switch rather than escape
    /// the enclosing loop. Cleared inside a nested loop/switch (break resumes its
    /// normal target there).</summary>
    private string? _breakAsGoto;
    private string? _continueAsGoto;

    /// <summary>Unique-suffix counter for the synthetic skip-over labels emitted
    /// after a switch with hoisted shared-handler tails.</summary>
    private int _switchPastSeq;

    /// <summary>Render with <c>break</c> bound to its normal target (loop/switch
    /// exit) — used around a loop or switch body nested inside a hoisted switch tail,
    /// where the surrounding <see cref="_breakAsGoto"/> redirection must not leak in.</summary>
    private void WithNormalBreak(global::System.Action render, string? continueTarget = null)
    {
        var saved = _breakAsGoto;
        var savedContinue = _continueAsGoto;
        _breakAsGoto = null;
        _continueAsGoto = continueTarget;
        render();
        _breakAsGoto = saved;
        _continueAsGoto = savedContinue;
    }

    /// <summary>Render a C <c>switch</c> to C#, reconciling two label-scope
    /// mismatches the Lua VM dispatch loop relies on:
    /// <list type="bullet">
    /// <item>A label at a section START (<c>l_tforcall:</c>/<c>l_tforloop:</c>):
    /// a cross-section <c>goto</c> to it becomes <c>goto case &lt;V&gt;</c>.</item>
    /// <item>A label NOT at a section start that a sibling case jumps to (a shared
    /// handler like <c>ret:</c>): C# can't jump into the middle of another case, so
    /// the labeled tail is HOISTED out of the switch into the enclosing block — a
    /// plain <c>goto L</c> then reaches it from anywhere — guarded by a skip-goto so
    /// normal switch exit doesn't fall into it.</item>
    /// </list></summary>
    private void RenderSwitch(StringBuilder sb, Switch sw, int ind, string pad)
    {
        if (sw.Sections.Any(section => section.Labels.Count == 0 || section.Labels.Any(label => label.HiExpr is not null)
            || section.Body.Any(ContainsSwitchEntryLabel)))
        {
            RenderSwitchWithNestedLabels(sb, sw, ind);
            return;
        }
        sw = FoldConstantSwitch(sw);
        // C's switch is int-semantic. An enum subject / enumerator case label decays
        // to its underlying int so the governing type is uniform — a plain int switch
        // may carry enumerator labels and vice versa (C# rejects the mixed forms).
        var subjectValue = DecayEnum(sw.Subject);
        var promotedType = CType.IntegerPromote(subjectValue.Type);
        var subj = Hoist(sb, pad, () => SwitchSubject(subjectValue, promotedType));

        // A C case section `case X: { … }` parses as one wrapping Block; the labels
        // we reconcile (ret/l_tforcall/…) live INSIDE it. Work on each section's
        // EFFECTIVE statement list (the block's contents when it's a lone block, else
        // the body itself) — see-through unwrap for analysis + hoisting, while the
        // braces are restored in rendering to keep the case's block scope.
        IReadOnlyList<CStmt> Eff(SwitchSection s) =>
            s.Body is [Block b] ? b.Stmts : s.Body;

        // Per-section TOP-LEVEL labels (the granularity we can hoist / `goto case`),
        // plus the case-value a section-start label maps to.
        var labelSection = new Dictionary<string, int>(StringComparer.Ordinal);
        var startLabel = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var eff = Eff(sw.Sections[si]);
            for (var p = 0; p < eff.Count; p++)
            {
                if (eff[p] is Labeled l) { labelSection[l.Name] = si; }
            }
            if (eff.Count > 0 && eff[0] is Labeled lb0)
            {
                var first = sw.Sections[si].Labels[0];
                startLabel[lb0.Name] = first.CaseExpr is { } ce ? $"goto case {CaseValue(ce, sw.Subject.Type)};" : "goto default;";
            }
        }

        // A non-start label targeted from a DIFFERENT section must be hoisted.
        var hoist = new HashSet<string>(StringComparer.Ordinal);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            foreach (var tgt in GotoTargets(sw.Sections[si].Body))
            {
                if (labelSection.TryGetValue(tgt, out var ds) && ds != si && !startLabel.ContainsKey(tgt))
                {
                    hoist.Add(tgt);
                }
            }
        }

        var saved = _gotoCaseMap;
        _gotoCaseMap = startLabel.Count > 0 ? startLabel : null;
        // Inside the sections, a `break` leaves THIS switch normally (clear any
        // outer hoisted-tail break redirection — break is re-bound per construct).
        var savedBreak = _breakAsGoto;
        _breakAsGoto = null;

        // First index of a hoisted shared-handler label in a section's body (or -1).
        int FirstHoistCut(IReadOnlyList<CStmt> e)
        {
            for (var p = 0; p < e.Count; p++)
            {
                if (e[p] is Labeled lp && hoist.Contains(lp.Name)) { return p; }
            }
            return -1;
        }

        // A hoisted tail that doesn't END control flow falls THROUGH (in C) into the
        // next case. C# forbids falling from the out-of-switch hoisted region back
        // into a case, so the successor section(s) — up to and including the first
        // that ends control flow — are relocated WHOLESALE into the post-switch region
        // right after the tail, their in-switch case redirected to a `goto`. (Lua's
        // shared handlers all terminate, so this is inert there; chibi's
        // `call_error_handler:` falls through into `case SEXP_OP_RAISE` — without this
        // the raise/error-handler logic is skipped and the VM runs on corrupt.)
        var relocWhole = new HashSet<int>();
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var cut0 = FirstHoistCut(Eff(sw.Sections[si]));
            if (cut0 < 0) { continue; }
            var tail0 = Eff(sw.Sections[si]).Skip(cut0).ToList();
            if (tail0.Count > 0 && Terminates(tail0[^1])) { continue; }
            for (var t = si + 1; t < sw.Sections.Count; t++)
            {
                if (!relocWhole.Add(t)) { break; }
                var te = Eff(sw.Sections[t]);
                if (te.Count > 0 && Terminates(te[^1])) { break; }
            }
        }

        // The post-switch region is non-empty exactly when some label is hoisted (a
        // hoisted label lives in some section, so that section gets a cut). Allocate
        // the skip-target id only then, so non-hoisting switches keep stable output.
        var pastId = hoist.Count > 0 ? _switchPastSeq++ : -1;
        var past = $"__sw_past_{pastId}";
        string RelocLabel(int s) => $"__sw_reloc_{pastId}_{s}";

        // Ordered post-switch segments: hoisted tails and relocated sections. Each
        // carries an optional entry label (relocated sections, reached by the in-switch
        // `case …: goto <label>`) and whether it FALLS THROUGH into the next segment (a
        // tail flowing into its relocated successor) rather than skipping past.
        var postSegments = new List<(string? Label, IReadOnlyList<CStmt> Body, bool Continue)>();
        sb.Append(pad).Append($"switch ({subj})\n").Append(pad).Append("{\n");
        var inner = ind + 1;
        var ipad = Pad(inner);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var sec = sw.Sections[si];
            foreach (var lab in sec.Labels)
            {
                // A range label (`lo...hi`) → a relational pattern `case >= lo and <= hi:`; a
                // single value → `case v:`; a null `CaseExpr` → `default:`.
                sb.Append(ipad).Append(
                    lab.CaseExpr is not { } ce ? "default:\n"
                    : lab.HiExpr is { } hi ? $"case >= {CaseValue(ce, sw.Subject.Type)} and <= {CaseValue(hi, sw.Subject.Type)}:\n"
                    : $"case {CaseValue(ce, sw.Subject.Type)}:\n");
            }
            var eff = Eff(sec);
            // Relocated wholesale (a fall-through chain flows in): the in-switch case
            // just jumps to its out-of-switch body; the body emits in the post-region.
            if (relocWhole.Contains(si))
            {
                var contNext = !(eff.Count > 0 && Terminates(eff[^1])) && relocWhole.Contains(si + 1);
                postSegments.Add((RelocLabel(si), eff, contNext));
                sb.Append(ipad).Append($"goto {DotCC.EmitHelpers.Id(RelocLabel(si))};\n");
                continue;
            }
            var wrapped = sec.Body is [Block];
            // Split the section at the first hoisted shared-handler label: the head
            // renders in place + a `goto L` to reach the handler; the tail (label +
            // the rest of the section) moves out after the switch.
            var cut = FirstHoistCut(eff);
            var head = cut < 0 ? eff : eff.Take(cut).ToList();
            // Body indent: one deeper inside the restored braces.
            var bodyInd = wrapped ? inner + 2 : inner + 1;
            if (wrapped) { sb.Append(Pad(inner + 1)).Append("{\n"); }
            bool stopped = false;
            for (int index = 0; index < head.Count; index++)
            {
                var statement = head[index];
                Stmt(sb, statement, bodyInd);
                // Preserve labels and storage that a later case can enter.
                // A trailing call/return after a proven exit is never bound.
                if (cut < 0 && TerminatesAfterFolding(statement) && CanDiscardBranch(statement)
                    && head.Skip(index + 1).All(item => item is ExprStmt or Return or Break or Continue))
                {
                    stopped = true;
                    break;
                }
            }
            if (cut >= 0)
            {
                var tail = eff.Skip(cut).ToList();
                // A tail that doesn't end control flow falls through to si+1, which we
                // relocated just above — flow into that segment instead of `goto past`.
                var contNext = !(tail.Count > 0 && Terminates(tail[^1])) && relocWhole.Contains(si + 1);
                postSegments.Add((null, tail, contNext));
                sb.Append(Pad(bodyInd)).Append($"goto {DotCC.EmitHelpers.Id(((Labeled)eff[cut]).Name)};\n");
            }
            if (wrapped) { sb.Append(Pad(inner + 1)).Append("}\n"); }
            // Synthesize C's fall-through jump when the section doesn't end control
            // flow (goto case / goto default / a trailing break C falls out of).
            // A wrapped block whose contents terminate also terminates.
            var terminates = stopped || cut >= 0 || (head.Count > 0 && Terminates(head[^1]));
            if (!terminates)
            {
                string jump;
                if (si + 1 < sw.Sections.Count)
                {
                    var next = sw.Sections[si + 1].Labels[0];
                    jump = next.CaseExpr is { } nce ? $"goto case {CaseValue(nce, sw.Subject.Type)};\n" : "goto default;\n";
                }
                else { jump = "break;\n"; }
                sb.Append(Pad(inner + 1)).Append(jump);
            }
        }
        sb.Append(pad).Append("}\n");
        _gotoCaseMap = saved;

        // Hoisted shared handlers + relocated sections: placed after the switch (so a
        // plain `goto L` reaches them from any case), skipped on normal switch exit. A
        // `break` here meant "leave the switch" — now it must skip past the switch (the
        // handler runs OUTSIDE it), so it renders as `goto __sw_past`. A segment marked
        // Continue falls straight into the next (a tail into its relocated successor).
        if (postSegments.Count > 0)
        {
            sb.Append(pad).Append($"goto {past};\n");
            _breakAsGoto = past;
            foreach (var (label, body, cont) in postSegments)
            {
                if (label != null) { sb.Append(pad).Append($"{DotCC.EmitHelpers.Id(label)}:\n"); }
                foreach (var st in body) { Stmt(sb, st, ind); }
                if (!cont && (body.Count == 0 || !Terminates(body[^1]))) { sb.Append(pad).Append($"goto {past};\n"); }
            }
            sb.Append(pad).Append($"{past}: ;\n");
        }
        _breakAsGoto = savedBreak;
    }

    /// <summary>All <c>goto</c> targets reachable within a section body, descending
    /// through ordinary nested statements but NOT into a nested <c>switch</c> (whose
    /// labels belong to its own scope).</summary>
    private static IEnumerable<string> GotoTargets(IReadOnlyList<CStmt> body)
    {
        var acc = new List<string>();
        foreach (var s in body) { CollectGotos(s, acc); }
        return acc;
    }

    private static void CollectGotos(CStmt s, List<string> acc)
    {
        switch (s)
        {
            case Goto g: acc.Add(g.Label); break;
            case Labeled l: CollectGotos(l.Body, acc); break;
            case Block b: foreach (var x in b.Stmts) { CollectGotos(x, acc); } break;
            case If f: CollectGotos(f.Then, acc); if (f.Else is { } e) { CollectGotos(e, acc); } break;
            case While w: CollectGotos(w.Body, acc); break;
            case DoWhile d: CollectGotos(d.Body, acc); break;
            case For fr: CollectGotos(fr.Body, acc); break;
            default: break;   // Switch: a goto inside it targets its own labels
        }
    }

    // Render a sub-statement of if/while/for: a block keeps the parent indent; a
    // single statement indents one level. If that statement HOISTED comma side
    // effects, is a sequence, or declares storage, wrap it in a block so the
    // controller owns the whole body and C# accepts its declarations. Ordinary
    // single statements (including labels that a goto must reach) keep their form.
    private void Nested(StringBuilder sb, CStmt s, int ind)
    {
        if (s is Block) { Stmt(sb, s, ind); return; }
        var before = _hoistedCount;
        var tmp = new StringBuilder();
        Stmt(tmp, s, ind + 1);
        if (_hoistedCount != before || s is Seq or DeclStmt or ArrayDecl)
        {
            sb.Append(Pad(ind)).Append("{\n").Append(tmp).Append(Pad(ind)).Append("}\n");
        }
        else
        {
            sb.Append(tmp);
        }
    }

    /// <summary>True when a statement provably ends control flow at its end, so a
    /// switch section ending in it needs no synthetic fall-through jump.</summary>
    private static bool Terminates(CStmt s) => s switch
    {
        Break or Continue or Return or Goto or ZigErrorThrow => true,
        // `unreachable()` (C23) lowers to a `throw` (see the ExprStmt emit), so a
        // section ending in it terminates — kept in sync so the switch machinery
        // doesn't append a dead `break;` after it (CS0162).
        ExprStmt es => CFlowFacts.TerminatesExpression(es.Expr),
        Block b => b.Stmts.Count > 0 && Terminates(b.Stmts[^1]),
        If f => f.Else is { } e && Terminates(f.Then) && Terminates(e),
        Labeled l => Terminates(l.Body),
        // A defer/errdefer guard adds no fall-through path of its own: the try/finally
        // (and the errdefer catch, which re-throws) terminate exactly when the body does.
        DeferGuard g => Terminates(g.Body),
        _ => false,
    };

    /// <summary>True when an expression is (a paren-chain around) the C23
    /// <c>unreachable()</c> call — which the <see cref="ExprStmt"/> emitter lowers
    /// to a <c>throw</c>. Single source of truth for that recognition so the emit
    /// and <see cref="Terminates"/> never disagree (a disagreement would leave a
    /// dead <c>break;</c> or a missing return path).</summary>
    private static bool IsUnreachableCall(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        return e is Call { Callee: "__dotcc_unreachable" };
    }

    // Render a try/catch body for a SetjmpGuard. C# requires a braced block here
    // (`try stmt;` is invalid), so a single (braceless) C statement is wrapped, and
    // a null body (the no-recovery swallow shape) becomes an empty `{ }`.
    private void GuardBody(StringBuilder sb, CStmt? body, int ind)
    {
        var pad = Pad(ind);
        if (body is null) { sb.Append(pad).Append("{ }\n"); return; }
        if (body is Block) { Stmt(sb, body, ind); return; }
        sb.Append(pad).Append("{\n");
        Stmt(sb, body, ind + 1);
        sb.Append(pad).Append("}\n");
    }

    // ---- store coercions (decl init / assignment / return / global) -------
    // C performs an implicit integer/pointer conversion at a store even when it
    // narrows or changes signedness; C# requires the cast explicitly (CS0266).
    // Mirrors the legacy CoerceStore (validated against the MSVC/gcc oracles):
    // insert `(target)(value)` exactly when C# would NOT convert implicitly.

    /// <summary>The lowered C# return type of the function currently being
    /// rendered — the sink type for <c>return</c> coercion. Set per function in
    /// <see cref="Func"/> (the backend renders functions one at a time).</summary>
    private CType _currentRet = CType.Int;
    // -Wconversion sink (off unless -Wconversion). The narrowing decision is made
    // here in TryCoerceCast, so this is the natural place to record the warning.
    private DotCC.ConversionGate? _convGate;
    private string? _currentFnName;

    // ---- volatile / atomic access ----------------------------------------

    /// <summary>Render a READ of an lvalue, fencing it when the lvalue's type is
    /// qualified: atomic → seq-cst <c>Atomic.Load</c>, volatile →
    /// <c>Volatile.Read</c>, neither → the bare text at its natural precedence.</summary>
    private (string, int) QualifiedRead(CExpr lv, string bare, int barePrec) =>
        // Array-to-pointer conversion computes an address; it does not read
        // the array's storage. In particular a volatile array typedef qualifies
        // the elements, not the synthesized pointer field holding its address.
        lv.Type.Unqualified is CType.Array ? (bare, barePrec)
        : lv.Type.IsAtomic ? ($"Atomic.Load(ref {bare})", PPrimary)
        // A pointer/fn-ptr volatile lvalue can't be a Volatile.Read<T> type arg
        // (CS0306): reinterpret its slot as `nint` through its address, cast back.
        : lv.Type.IsVolatile && lv.Type.IsPointerLowered
            ? ($"({Cs(lv.Type.Unqualified)}){VolatileRead(QualifiedPointerSlot(lv, bare))}", PUnary)
        : lv.Type.IsVolatile ? (TypedVolatileRead(lv.Type, bare), PPrimary)
        : (bare, barePrec);

    /// <summary>The <c>Atomic.*Fetch</c> helper for a compound assignment / step
    /// that returns the NEW value (C's <c>x op= n</c> result). Throws for an
    /// operator with no lock-free primitive.</summary>
    private static string AtomicFetchHelper(BinOp op, string csType) => op switch
    {
        BinOp.Add => "AddFetch",
        BinOp.Sub => "SubFetch",
        BinOp.BitAnd => "AndFetch",
        BinOp.BitOr => "OrFetch",
        BinOp.BitXor => "XorFetch",
        _ => throw new IrUnsupportedException(
            $"atomic compound assignment `{BinSym(op)}=` on `{csType}` (no lock-free primitive)"),
    };

    /// <summary>The fenced read of a volatile lvalue text — C's volatile read.</summary>
    private static string VolatileRead(string lv) => $"global::System.Threading.Volatile.Read(ref {lv})";

    /// <summary>True when an lvalue's storage roots at a file-scope global / static
    /// local. Its storage is a field of the fixed-address globals singleton, but C#
    /// still requires <c>Unsafe.AsPointer</c> rather than a bare <c>&amp;</c> (CS0212). A
    /// member through a pointer (<c>p-&gt;f</c>) or a pointer deref roots at the
    /// pointee, not at the field, so those stay a plain <c>&amp;</c>.</summary>
    private static bool RootsAtGlobal(CExpr e) => e switch
    {
        VarRef v => v.Sym.IsGlobal,
        Paren p => RootsAtGlobal(p.Inner),
        Member { Arrow: false } m => RootsAtGlobal(m.Base),
        _ => false,
    };

    // Project member addresses from the aggregate root. A pointer or callback
    // field cannot itself be Unsafe.AsPointer<T>'s generic type argument, but
    // its containing unmanaged aggregate can. Nested member paths remain
    // ordinary pointer projections with the original field's storage identity.
    private string GlobalStorageAddress(CExpr value)
    {
        var fields = new List<string>();
        while (true)
        {
            if (value is Paren parenthesized) { value = parenthesized.Inner; continue; }
            if (value is Member { Arrow: false } member)
            {
                fields.Add(FieldTarget(member.Base.Type, member.Field)); value = member.Base; continue;
            }
            break;
        }
        if (value is not VarRef variable) throw new IrUnsupportedException("global storage address without a global root");
        var storageType = AddressStorageType(variable.Sym);
        var direct = $"(({storageType}*)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref {GlobalName(variable.Sym)}))";
        var address = _globalAddressBases.GetValueOrDefault(variable.Sym, direct);
        // C026's explicit pin is already the required scoped stable address.
        if (address != "__dotcc_staticBase" && _renderingStaticStorage && AddressRoot(variable) is not null)
        {
            address = GlobalStorageReferences.InitializerAddress(variable.Sym.TargetName, storageType, address);
        }
        else if (address != "__dotcc_staticBase" && _addressReuseAllowed && _stableAddressLocals.TryGetValue(variable.Sym, out var local))
            address = GlobalStorageReferences.AddressUse(variable.Sym.TargetName, storageType, local, address);
        if (NintStorage(variable.Sym)) address = "((" + Cs(variable.Type) + "*)" + address + ")";
        if (fields.Count == 0) return address;
        fields.Reverse();
        // These are only direct aggregate members, with no intervening pointer
        // load/cast. One projection preserves the exact typed lvalue and address.
        return "&(" + address + ")->" + string.Join('.', fields);
    }

    /// <summary>The C# backend's decision to store a pointer/fn-ptr-typed
    /// <em>global</em> as an <c>nint</c> field: pointer objects use a stable
    /// integer-slot ABI because another translation unit can take their address.
    /// A pointer T can't be the type arg of
    /// Unsafe.AsPointer / Volatile.* (CS0306) nor have a bare <c>&amp;</c> of a moveable
    /// globals-struct field (CS0212), so the slot is an <c>nint</c>. The <see cref="Symbol.IsGlobal"/>
    /// guard scopes this to file-scope/function-static storage: locals are emitted as real
    /// pointers (no moveable-field/Unsafe constraints apply), so an address-taken local —
    /// which now also carries the neutral fact — must NOT be reinterpreted as <c>nint</c>.</summary>
    private static bool NintStorage(Symbol s) => s.IsGlobal && s.Kind == SymKind.Var && s.Type.IsPointerLowered;

    /// <summary>True when an lvalue is a pointer global whose backing field codegen
    /// declared as <c>nint</c>; such a slot is reinterpreted directly, not through
    /// its address.</summary>
    private static bool StoredAsNint(CExpr e) => e switch
    {
        VarRef v => NintStorage(v.Sym),
        Paren p => StoredAsNint(p.Inner),
        _ => false,
    };

    /// <summary>The bare (un-fenced) C# text of an lvalue — for an assignment
    /// target, an <c>&amp;</c> operand, or the <c>ref</c> argument of
    /// Volatile.Read/Write, where the volatile-read wrap must NOT be applied.</summary>
    private string BareLValue(CExpr e) => e switch
    {
        Paren p => BareLValue(p.Inner),
        VarRef v => GlobalName(v.Sym),
        Member m when ZigZero(m.Type) => throw new IrUnsupportedException("zig zero value has no CLR payload lvalue"),
        Member m when IsZeroSizedAggregate(m.Type) => $"(*{ZeroSizedMemberAddress(m)})",
        Member m => $"{MemberBase(m)}{(m.Arrow ? "->" : ".")}{FieldTarget(m.Base.Type, m.Field)}",
        Index ix => $"{Sub(ix.Base, PPostfix)}[{Expr(DecayEnum(ix.Idx))}]",
        Unary { Op: UnOp.Deref } u when VaListLifetimeValidator.IsVaList(u.Type) => Expr(u.Operand),
        Unary { Op: UnOp.Deref } u => DereferenceStorage(u.Operand),
        _ => Expr(e),
    };

    private string DereferenceStorage(CExpr pointer)
    {
        var (text, precedence) = Render(pointer);
        // Cancel only an actual emitted address-of. Keep global storage
        // projections (including eager pointers), evaluate the operand once,
        // and leave intervening casts/reinterpretations intact. The caller
        // still applies any volatile/atomic access to the resulting lvalue.
        return precedence == PUnary && text.StartsWith('&')
            ? text[1..]
            : "*" + (precedence < PUnary ? $"({text})" : text);
    }

    // Selecting a member designates its storage, without loading an intermediate
    // volatile aggregate. The selected scalar inherits the qualifiers.
    private string MemberBase(Member member) => TypedMemberBase(member);

    // Global field names shadowed by an emitted TYPE name — C keeps tags and
    // ordinary identifiers in separate namespaces (`enum sexp_number_types` +
    // `static int sexp_number_types[]` coexist; chibi bignum.c), but in C# the
    // unqualified name resolves to the type (CS0119). Qualifying the field
    // restores the ordinary-namespace reading.
    private HashSet<string> _typeShadowedGlobals = new(StringComparer.Ordinal);
    private HashSet<string> _typeShadowedFunctions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CSharpSectionStorage> _externalSectionStorage = new(StringComparer.Ordinal);

    /// <summary>Global references carry bound-symbol relocations until the final
    /// definitions and output owner are known. Locals keep their target spelling.</summary>
    private string GlobalName(Symbol s)
    {
        if (_relocatable && s is { IsGlobal: true, Kind: SymKind.Var, Storage: Storage.Extern,
            FromSystemHeader: false, IsThreadLocal: false } && !_externalSectionStorage.ContainsKey(s.TargetName))
        {
            var type = s.DeclaredArrayType ?? s.Type;
            bool array = type.Unqualified is CType.Array;
            _externalSectionStorage.Add(s.TargetName, new(!array && NintStorage(s) ? "nint" : Cs(type), array));
        }
        return !s.IsGlobal && s.Kind is SymKind.Var or SymKind.Param && !_alignedArraySymbols.Contains(s) && RequiresAlignedObject(s)
            ? "(*" + AlignedName(s) + ")"
            : s.IsGlobal && s.FromSystemHeader
            ? GlobalStorageReferences.Runtime(s.TargetName)
            : s.IsGlobal
            ? GlobalStorageReferences.Emit(s.TargetName)
            : s.TargetName;
    }

    /// <summary>Render <paramref name="value"/> for storage into a
    /// <paramref name="target"/>-typed sink, inserting any cast C# needs.</summary>
    private string Coerced(CExpr value, CType target) =>
        TryCoerceCast(value, target, out var t) ? t : Expr(value);

    // Unlike assignment, switch supplies no target-typed conversion context.
    // C's integer promotion must therefore appear in the governing expression,
    // including char/short cases whose constants lie outside the original type.
    private string SwitchSubject(CExpr value, CType promoted) =>
        value.Type.Unqualified == promoted.Unqualified ? Expr(value)
            : Expr(new Cast(promoted, value) { Type = promoted });

    // A va_list address is a scoped managed reference, never an unmanaged
    // pointer to the ref-struct cursor or to its borrowed argument span.
    private string CursorReference(CExpr expression) => expression switch
    {
        Paren p => CursorReference(p.Inner),
        NullPtr or LitInt { Value: 0 } => "global::System.Runtime.CompilerServices.Unsafe.NullRef<VaList>()",
        Cast c when IsNullCursorReference(c.Operand) => CursorReference(c.Operand),
        Unary { Op: UnOp.AddrOf } u when VaListLifetimeValidator.IsVaList(u.Operand.Type) => BareLValue(u.Operand),
        VarRef v when VaListLifetimeValidator.IsCursorReference(v.Type) => Expr(v),
        _ => throw new CompileException("C# va_list lifetime: unsupported cursor reference expression"),
    };

    private static bool IsNullCursorReference(CExpr expression) => expression switch
    {
        NullPtr or LitInt { Value: 0 } => true,
        Paren p => IsNullCursorReference(p.Inner),
        Cast c => IsNullCursorReference(c.Operand),
        _ => false,
    };

    /// <summary>Coerce a call argument at assignment precedence, including scoped
    /// cursor references and C's ordinary argument conversions.</summary>
    private string CoercedArg(CExpr value, CType target, bool bindRuntimeOverload = false)
    {
        if (VaListLifetimeValidator.IsCursorReference(target)) return "ref " + CursorReference(value);
        if (TryCoerceCast(value, target, out var text)) return text;
        // A direct runtime boundary can have compatibility overloads. Bind its
        // fixed scalar formal type even when C# normally converts implicitly:
        // an int literal or float could otherwise select the wrong overload.
        // Generated C functions/wrappers and typed indirect calls already have
        // their C signature; retain their existing conversion rendering.
        if (bindRuntimeOverload && value.Type.Unqualified is CType.Prim && target.Unqualified is CType.Prim
            && Cs(value.Type.Unqualified) != Cs(target.Unqualified))
            return CoercionCast(value, Cs(target.Unqualified));
        return Sub(value, PAssign);
    }

    /// <summary>True (with the coerced text) when storing <paramref name="value"/>
    /// into <paramref name="target"/> needs an explicit C# cast C performs
    /// implicitly; false when the value stores as-is.</summary>
    private bool TryCoerceCast(CExpr value, CType target, out string text)
    {
        SourceAbiValidation.Conversion(value.Type, target);
        if (target.IsZigZeroInteger) { text = ZeroIntegerConversion(value); return true; }
        if (TryCoerceVoidOptional(value, target, out text)) return true;
        text = "";
        var tgt = target.Unqualified;
        var src = RenderedScalarType(value);
        if (tgt is CType.Optional { Inner.Unqualified: CType.Pointer }
            && src is CType.Pointer && value is not (NullPtr or DefaultLit))
        {
            text = $"((nuint?)(nuint)({Expr(value)}))";
            return true;
        }

        // Authored external scalar wrappers can deliberately expose only an
        // explicit conversion back to C's integer ABI. C still converts at
        // assignment, return and parameter sinks; make that boundary visible
        // in C# instead of requiring an implicit user-defined conversion.
        if (src is CType.Named { IsExternal: true } && tgt is CType.Prim { Integer: true })
        {
            text = $"({Cs(tgt)})({Expr(value)})";
            return true;
        }

        // C _Bool stores already contain 0 or 1. C# cannot implicitly chain
        // CBool's int conversion into unsigned/narrow integer conversions (or
        // another user-defined conversion, such as Int128). Normalize through
        // int explicitly at numeric sinks, then apply the target conversion.
        if (src == CType.Bool && tgt is CType.Prim && tgt != CType.Bool && Cs(tgt) != "int")
        {
            text = $"({Cs(tgt)})(int)({Expr(value)})";
            return true;
        }

        // C's null pointer constant — integer zero, optionally cast to void* — becomes C# `null`
        // where a POINTER is expected (C# won't convert int 0 to a pointer).
        // A function pointer (bare CType.Func — lowered delegate*) is a pointer
        // for this purpose too: chibi's opcode tables store NULL handlers.
        var nullOperand = value;
        while (nullOperand is Paren nullParen) nullOperand = nullParen.Inner;
        if (nullOperand is Cast { Target.Unqualified: CType.Pointer { Pointee.Unqualified: CType.VoidType } } nullCast
            && nullCast.Operand.Type.Unqualified.IsInteger)
            nullOperand = nullCast.Operand;
        if (tgt is CType.Pointer or CType.Func && TryConstInt(nullOperand, out var z) && z == 0)
        {
            text = "null";
            return true;
        }
        // Enum sink: C lets an integer (or a different enum) store into an enum
        // freely; C# needs the cast explicit — `(EnumName)(value)`. A value already
        // of the same enum stores as-is.
        if (tgt is CType.Enum te && Cs(src) != Cs(te) && (src.IsArithmetic || src is CType.Enum))
        {
            text = IsBooleanRendered(value)
                ? $"({Cs(te)})(int)({Expr(value)})"
                : $"({Cs(te)})({Sub(value, PUnary)})";
            if (IsConstExpr(value) && !(TryConstInt(value, out var ev) && ConstFitsTarget(ev, Cs(te.Underlying))))
            {
                text = $"unchecked({text})";
            }
            return true;
        }
        // Enum source into an integer sink: C# requires the explicit `(int)` decay.
        if (tgt is CType.Prim { Integer: true } && src is CType.Enum)
        {
            text = $"({Cs(tgt)})({Sub(value, PUnary)})";
            if (IsConstExpr(value) && !(TryConstInt(value, out var ev) && ConstFitsTarget(ev, Cs(tgt))))
                text = $"unchecked({text})";
            return true;
        }
        // void* → T* (e.g. malloc's result): C# makes T*→void* implicit but requires
        // the reverse cast explicitly. Skip void*→void* (same type).
        if (tgt is CType.Pointer or CType.Func && src is CType.Pointer { Pointee: CType.VoidType }
            && Cs(tgt) != Cs(src))
        {
            text = $"({Cs(tgt)})({Expr(value)})";
            return true;
        }
        // GNU C permits the sign-only pointer conversions used at C call and
        // assignment boundaries. C# needs the matching explicit conversion.
        var element = src switch { CType.Pointer p => p.Pointee, CType.Array a => a.Element, _ => null };
        if (tgt is CType.Pointer { Pointee.Unqualified: CType.Prim { Integer: true } to }
            && element?.Unqualified is CType.Prim { Integer: true } from
            && to.Bytes == from.Bytes && to.Signed != from.Signed && Cs(to) != Cs(from))
        {
            text = $"({Cs(tgt)})({Expr(value)})";
            return true;
        }
        // Float-involved narrowing C# won't do implicitly but C converts at any
        // store: double→float, floating→integer. Widenings (anything→double,
        // integer→float) stay implicit in C# and pass through.
        if (src is CType.Prim sp && tgt is CType.Prim tp && (!sp.Integer || !tp.Integer))
        {
            var s = Cs(src);
            var t2 = Cs(tgt);
            if (s == t2) { return false; }
            var implicitOk = (t2 == "double" && (s == "float" || IsIntegerCs(s)))
                          || (t2 == "float" && IsIntegerCs(s));
            if (implicitOk) { return false; }
            text = $"({t2})({Expr(value)})";
            return true;
        }
        // Integer narrowing / sign change C# won't do implicitly.
        if (src is CType.Prim { Integer: true } && tgt is CType.Prim { Integer: true })
        {
            var s = Cs(src);
            var t2 = Cs(tgt);
            if (s == t2 || !IsIntegerCs(s) || !IsIntegerCs(t2)) { return false; }
            // A bare int constant that fits the target needs no cast (C#'s implicit
            // constant-expression conversion applies, but only from a literal int).
            if (value is LitInt { Value: { } cv } && s == "int" && ConstFitsTarget(cv, t2))
            {
                return false;
            }
            if (CsImplicitInt(s, t2)) { return false; }   // C# widens for free
            // -Wconversion: a genuine width narrowing (wider→narrower) may lose data.
            // A same-width sign change is -Wsign-conversion (out of scope), not flagged.
            if (_convGate != null && IntWidth(t2) is int tw && IntWidth(s) is int sw && tw < sw)
            {
                _convGate.Narrowing(s, t2, _currentFnName, value.Pos.Line);
            }
            var cast = $"({t2})({Expr(value)})";
            // An out-of-range CONSTANT cast is CS0221 unless wrapped in unchecked.
            if (IsConstExpr(value) && (src is CType.Prim { Signed: false } && tgt is CType.Prim { Signed: true }
                || !(TryConstInt(value, out var k) && ConstFitsTarget(k, t2))))
            {
                cast = $"unchecked({cast})";
            }
            text = cast;
            return true;
        }
        return false;
    }

    private static bool IsIntegerCs(string t) => IntWidth(t) is not null;

    // Byte width of a lowered C# integer type (LP64 — long/pointer = 8). C# `char`
    // (the lowering of C11 char16_t) is a 16-bit numeric type — without it here the
    // coercion machinery treats a char-typed sink as non-integer and SILENTLY DROPS
    // the narrowing cast (CS0266 at C# compile time).
    private static int? IntWidth(string t) => t switch
    {
        "byte" or "sbyte" => 1,
        "short" or "ushort" or "char" => 2,
        "int" or "uint" => 4,
        "long" or "ulong" or "nint" or "nuint" => 8,
        // 128-bit (C __int128 / Zig i128|u128). Without these the coercion machinery treats a
        // 128-bit sink as non-integer and silently drops the narrowing cast (CS0266), same as char.
        "global::System.Int128" or "global::System.UInt128" => 16,
        _ => null,
    };

    // Whether an integer CONSTANT fits the target type's range (C#'s implicit
    // constant-expression conversion accepts these with no cast).
    private static bool ConstFitsTarget(long v, string tgt) => tgt switch
    {
        "byte" => v >= 0 && v <= 255,
        "sbyte" => v >= -128 && v <= 127,
        "short" => v >= -32768 && v <= 32767,
        "ushort" => v >= 0 && v <= 65535,
        // NOTE: C# `char` is intentionally ABSENT — unlike byte/short/ushort, C#
        // has NO implicit int-constant→char conversion (§10.2.11 omits char), so a
        // constant stored into a char16_t sink still needs an explicit (char) cast.
        "int" or "nint" => v >= int.MinValue && v <= int.MaxValue,
        "long" => true,
        "uint" => v >= 0 && v <= uint.MaxValue,
        "ulong" or "nuint" => v >= 0,
        _ => false,
    };

    // True when C# IMPLICITLY converts integer `src` to `tgt`: an unsigned source
    // fits any strictly-wider type; a signed source fits only a strictly-wider
    // SIGNED type. Equal types are handled by the caller. Conservative — never
    // claims a conversion that doesn't exist (a false "no" is a harmless cast).
    private static bool CsImplicitInt(string src, string tgt)
    {
        if (IntWidth(src) is not int sw || IntWidth(tgt) is not int tw) { return false; }
        // C# never implicitly converts a (non-constant) integer TO `char`, so a store
        // into a char16_t sink always needs an explicit cast. (Treating `char` as a
        // plain unsigned source below may emit a harmless redundant `(ushort)` for the
        // genuinely-implicit `char → ushort` — accepted, see the plan's honest limits.)
        if (tgt is "char") { return false; }
        var srcUnsigned = src is "byte" or "ushort" or "uint" or "ulong" or "nuint" or "char" or "global::System.UInt128";
        var tgtUnsigned = tgt is "byte" or "ushort" or "uint" or "ulong" or "nuint" or "global::System.UInt128";
        return srcUnsigned ? tw > sw : (!tgtUnsigned && tw > sw);
    }

    // Fold a simple integer-constant expression (literal, parens, unary +/-/~) so a
    // store coercion can range-check it for the unchecked / null-pointer rules.
    private static bool TryConstInt(CExpr e, out long v)
    {
        switch (e)
        {
            // LitInt retains the low 64 bits in a signed long. A high-bit
            // unsigned literal is not a negative mathematical constant and
            // cannot prove that a conversion to signed long is in range.
            case LitInt { Value: < 0, Type: CType.Prim { Integer: true, Signed: false, Bytes: 8 } }:
                v = 0; return false;
            case LitInt { Value: { } lv }: v = lv; return true;
            case EnumConstRef ec: v = ec.Sym.ConstValue; return true;
            case Paren p: return TryConstInt(p.Inner, out v);
            case ComptimeFold { Resolved: { } r }: return TryConstInt(r, out v);
            case Unary u when TryConstInt(u.Operand, out var ov):
                switch (u.Op)
                {
                    case UnOp.Neg: v = -ov; return true;
                    case UnOp.Plus: v = ov; return true;
                    case UnOp.BitNot: v = ~ov; return true;
                }
                break;
        }
        v = 0;
        return false;
    }

    /// <summary>Render one <c>case</c> value. C requires an integer constant
    /// expression, but chibi spells immediates through pointer-cast macros
    /// (<c>case (sexp_uint_t)SEXP_VOID:</c> with <c>SEXP_VOID =
    /// ((sexp)((2&lt;&lt;8)+62))</c>) — rendered literally, the pointer cast is
    /// non-constant C# (CS9135). When the expression contains a pointer cast,
    /// fold it to its value (a pointer cast is value-preserving; an integer
    /// cast truncates to its width) and emit the literal instead.</summary>
    private string CaseValue(CExpr ce, CType subject)
    {
        var target = CType.IntegerPromote(subject.Unqualified is CType.Enum enumeration ? enumeration.Underlying : subject);
        if (ce is not (LitInt or EnumConstRef) && _foldConstant(new Cast(target, ce) { Type = target }) is LitInt literal)
            return Expr(literal);
        if (ContainsPointerCast(ce) && FoldConst(ce, out var v))
        {
            var st = subject.Unqualified is CType.Prim { Integer: true } sp ? Cs(sp) : "long";
            return $"unchecked(({st})({v.ToString(global::System.Globalization.CultureInfo.InvariantCulture)}))";
        }
        var value = DecayEnum(ce);
        // CBool conversions are user-defined operators, which C# constant
        // patterns cannot call. Spell a folded boolean label in the governing
        // integral type instead of emitting a CBool conversion or uint suffix.
        if (subject.Unqualified == CType.Bool && FoldConst(value, out var booleanValue))
            return booleanValue.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        // C converts every integer case constant to the promoted governing type.
        // A generated size_t offset is a ulong constant; C# needs that narrowing
        // conversion explicitly even when the value is representable as int.
        return TryCoerceCast(value, target, out var converted) ? $"unchecked({converted})" : Expr(value);
    }

    private static bool ContainsPointerCast(CExpr e) => e switch
    {
        Cast c => c.Target.Unqualified is CType.Pointer || ContainsPointerCast(c.Operand),
        Paren p => ContainsPointerCast(p.Inner),
        Unary u => ContainsPointerCast(u.Operand),
        Binary b => ContainsPointerCast(b.Left) || ContainsPointerCast(b.Right),
        _ => false,
    };

    /// <summary>Full constant fold over the case-label grammar (literals, enum
    /// constants, unary <c>+ - ~</c>, the binary integer operators, casts) —
    /// wider than <see cref="TryConstInt"/>, which deliberately stays cast-opaque
    /// for the range-check rules.</summary>
    private static bool FoldConst(CExpr e, out long v)
    {
        switch (e)
        {
            case LitBool literal: v = literal.Value ? 1 : 0; return true;
            case LitInt { Value: { } lv }: v = lv; return true;
            case EnumConstRef ec: v = ec.Sym.ConstValue; return true;
            case Paren p: return FoldConst(p.Inner, out v);
            case ComptimeFold { Resolved: { } r }: return FoldConst(r, out v);
            case Cast c when FoldConst(c.Operand, out v):
                if (c.Target.Unqualified is CType.Prim { Integer: true } tp) { v = TruncateTo(v, tp); }
                return true; // pointer (and other reinterpret) casts preserve the value
            case Unary u when FoldConst(u.Operand, out v):
                switch (u.Op)
                {
                    case UnOp.Neg: v = -v; return true;
                    case UnOp.Plus: return true;
                    case UnOp.BitNot: v = ~v; return true;
                }
                break;
            case Binary b when FoldConst(b.Left, out var l) && FoldConst(b.Right, out var r):
                switch (b.Op)
                {
                    case BinOp.Add: v = l + r; return true;
                    case BinOp.Sub: v = l - r; return true;
                    case BinOp.Mul: v = l * r; return true;
                    case BinOp.Div when r != 0: v = l / r; return true;
                    case BinOp.Mod when r != 0: v = l % r; return true;
                    case BinOp.Shl: v = l << (int)r; return true;
                    case BinOp.Shr: v = l >> (int)r; return true;
                    case BinOp.BitAnd: v = l & r; return true;
                    case BinOp.BitOr: v = l | r; return true;
                    case BinOp.BitXor: v = l ^ r; return true;
                }
                break;
        }
        v = 0;
        return false;
    }

    private static long TruncateTo(long v, CType.Prim p) => p.Bytes switch
    {
        1 => p.Signed ? (sbyte)v : (byte)v,
        2 => p.Signed ? (short)v : (ushort)v,
        4 => p.Signed ? (int)v : (uint)v,
        _ => v,
    };

    /// <summary>Render a declaration in statement position. When every declarator
    /// shares a C# type it's one C# declaration (<c>int a = 0, b = 1;</c>); when
    /// the per-declarator types differ (C's <c>int *a, b;</c> — a is a pointer, b
    /// is not — which C# can't express in one statement since <c>int* a, b</c>
    /// makes both pointers) it splits into one statement per declarator.</summary>
    private void EmitDeclStmt(StringBuilder sb, DeclStmt d, string pad)
    {
        if (d.Decls.Count == 0) { return; }
        if (_canHoist && d.Decls.Any(ReferencesOwnStorage))
        {
            // A C object's address is available from its own initializer.
            // Establish storage before evaluating that initializer or its hoists.
            foreach (var declaration in d.Decls)
            {
                EmitDeclStmt(sb, new DeclStmt([declaration with { Init = null }]), pad);
                if (declaration.Init is not { } initializer) continue;
                var value = Hoist(sb, pad, () => Coerced(initializer, declaration.Sym.Type));
                sb.Append(pad).Append(GlobalName(declaration.Sym)).Append(" = ").Append(value).Append(";\n");
            }
            return;
        }
        if (_canHoist && d.Decls.Count > 1)
        {
            // A later initializer may refer to earlier declarators. Hoists must
            // follow those declarations, rather than precede the entire group.
            var declarations = new List<(LocalDecl Decl, string Init, string Pending)>();
            foreach (var declaration in d.Decls)
            {
                var init = declaration.Init is { } value ? Coerced(value, declaration.Sym.Type) : "default";
                var pending = new StringBuilder();
                FlushPending(pending, pad);
                declarations.Add((declaration, init, pending.ToString()));
            }
            var sharedType = LocalType(d.Decls[0].Sym);
            if (declarations.All(e => e.Pending.Length == 0 && !RequiresAlignedObject(e.Decl.Sym)
                && LocalType(e.Decl.Sym) == sharedType))
                sb.Append(pad).Append(sharedType).Append(' ').Append(string.Join(", ",
                    declarations.Select(e => $"{e.Decl.Sym.TargetName} = {e.Init}"))).Append(";\n");
            else foreach (var declaration in declarations)
            {
                sb.Append(declaration.Pending);
                if (RequiresAlignedObject(declaration.Decl.Sym))
                    EmitAlignedLocal(sb, pad, declaration.Decl.Sym, declaration.Init);
                else sb.Append(pad).Append(LocalType(declaration.Decl.Sym)).Append(' ')
                    .Append(declaration.Decl.Sym.TargetName).Append(" = ").Append(declaration.Init).Append(";\n");
            }
            return;
        }
        if (d.Decls.Any(declaration => RequiresAlignedObject(declaration.Sym)))
        {
            foreach (var declaration in d.Decls)
            {
                var init = declaration.Init is { } value ? Coerced(value, declaration.Sym.Type) : "default";
                if (RequiresAlignedObject(declaration.Sym)) EmitAlignedLocal(sb, pad, declaration.Sym, init);
                else sb.Append(pad).Append(LocalType(declaration.Sym)).Append(' ').Append(declaration.Sym.TargetName)
                    .Append(" = ").Append(init).Append(";\n");
            }
            return;
        }
        var firstCs = LocalType(d.Decls[0].Sym);
        if (d.Decls.All(e => LocalType(e.Sym) == firstCs))
        {
            sb.Append(pad).Append(DeclInline(d)).Append(";\n");
            return;
        }
        foreach (var e in d.Decls)
        {
            var init = e.Init is { } i ? Coerced(i, e.Sym.Type) : "default";
            sb.Append(pad).Append($"{LocalType(e.Sym)} {e.Sym.TargetName} = {init};\n");
        }
    }

    // A single C# declaration (shared element type), used in statement position
    // when all declarators agree and in `for`-initializer position.
    private string DeclInline(DeclStmt d)
    {
        if (d.Decls.Any(declaration => RequiresAlignedObject(declaration.Sym)))
            throw new IrUnsupportedException("over-aligned object in a for initializer requires block storage lowering");
        var type = d.Decls.Count > 0 ? LocalType(d.Decls[0].Sym) : "int";
        var parts = d.Decls.Select(e => e.Init is { } init
            ? $"{e.Sym.TargetName} = {Coerced(init, e.Sym.Type)}"
            : $"{e.Sym.TargetName} = default");
        return $"{type} {string.Join(", ", parts)}";
    }

    // ---- expressions -----------------------------------------------------
    //
    // Precedence-driven printing (NOT paren-wrap-then-strip — that was string
    // surgery on emitted text, the very coupling the IR exists to remove). Each
    // node reports the precedence of its result via Render(); a child is
    // parenthesized only when the surrounding context binds tighter than the
    // child's own operator. So a statement-position expression renders with no
    // spurious outer parens (`i++`, not `(i++)`) and nothing ever needs stripping.

    // C operator precedences, higher = binds tighter. Match C's table so the
    // emitted C# groups exactly as the C source did.
    private const int PComma = 1, PAssign = 2, PCond = 3, PLogOr = 4, PLogAnd = 5,
        PBitOr = 6, PBitXor = 7, PBitAnd = 8, PEq = 9, PRel = 10, PShift = 11,
        PAdd = 12, PMul = 13, PUnary = 14, PPostfix = 15, PPrimary = 16;

    /// <summary>Render <paramref name="e"/> for top-level (statement) position —
    /// no outer parens.</summary>
    private string Expr(CExpr e) => Render(e).Text;

    /// <summary>Render <paramref name="e"/> as a sub-expression that must bind at
    /// least as tightly as <paramref name="minPrec"/>; wrap it in parens only when
    /// it doesn't.</summary>
    private string Sub(CExpr e, int minPrec)
    {
        var (text, prec) = Render(e);
        return prec < minPrec ? $"({text})" : text;
    }

    /// <summary>Render an expression to (text, precedence-of-result). The text
    /// carries NO redundant outer parens; callers add them via <see cref="Sub"/>
    /// when their context needs them.</summary>
    private (string Text, int Prec) Render(CExpr e)
    {
        SourceAbiValidation.Expression(e, materializing: true);
        ValidateZigExpression(e);
        if (TryRenderZeroInteger(e, out var zeroInteger)) return zeroInteger;
        if (TryRenderZigStorage(e, out var zig)) return zig;
        if (TryRenderVoidOptional(e, out var voidOptional)) return voidOptional;
        if (TryRenderZeroOptional(e, out var zeroOptional)) return zeroOptional;
        if (TryRenderAlignedOptional(e, out var alignedOptional)) return alignedOptional;
        switch (e)
        {
            // Integer constants can retain a nominal enum type after folding
            // or comptime substitution. Render that type too: C# otherwise
            // sees an int even where the IR already matches an enum sink.
            case LitInt { Type.Unqualified: CType.Enum enumeration } i:
                return Render(new Cast(i.Type, i with { Type = enumeration.Underlying }) { Type = i.Type });
            case LitInt i: return (_target.RenderIntLit(i), PPrimary);
            case LitBool b: return (b.Value ? "true" : "false", PPrimary);
            case RuntimeIntrinsic { Kind: RuntimeIntrinsicKind.IsLittleEndian }:
                return ("((CBool)global::System.BitConverter.IsLittleEndian)", PPrimary);
            case LitFloat f: return (_target.RenderFloatLit(f), PPrimary);
            case LitStr s: return (_literals.Add(DotCC.EmitHelpers.StringByteValues(s.Segments).Select(b => (byte)b).Append((byte)0)), PPrimary);
            case LitU16Str s: return (DotCC.EmitHelpers.EncodeU16StringLiteral(s.Segments), PPrimary);
            case LitU32Str s: return (DotCC.EmitHelpers.EncodeU32StringLiteral(s.Segments), PPrimary);
            case NullPtr: return ("null", PPrimary);
            // A `comptime EXPR` (Milestone T) is resolved to a literal before emit — render that.
            case ComptimeFold cf: return Render(cf.Resolved
                ?? throw new IrUnsupportedException("an unresolved comptime fold reached the backend"));
            // Zig `a orelse b` over a value optional (`T?`) → C#'s `??` (single-eval left,
            // lazy right). The right is coerced to the payload type so `maybe_u8 orelse 0`
            // is `a ?? (byte)0`, not a `byte?`/`int` mismatch. Parenthesized → safe anywhere.
            case NullCoalesce nc:
                if (nc.Left.Type.Unqualified is CType.Optional { Inner.Unqualified: CType.Pointer })
                    return ($"(({Cs(nc.Type)})({Sub(nc.Left, PUnary)} ?? (nuint)({Cs(nc.Type)})({Expr(nc.Right)})))", PPrimary);
                return ($"({Sub(nc.Left, PUnary)} ?? {Coerced(nc.Right, nc.Type)})", PPrimary);
            // Zig error unions (Milestone B2). `return e;` in a `!T` fn → ErrUnion<P>.Ok(e);
            // a `!void` success carries no payload (`return;` / fall-off) → Ok(default). The
            // payload type rides on the node's CType.ErrorUnion, so the backend reads it back.
            case ErrUnionOk ok:
            {
                var eu = (CType.ErrorUnion)ok.Type;
                var unionType = Cs(eu);
                var arg = ok.Payload is null ? "default"
                        : eu.Payload is CType.VoidType ? Expr(ok.Payload)  // a Unit-valued `try`-of-!void
                        : eu.Payload.Unqualified is CType.Pointer ? $"(nuint)({Expr(ok.Payload)})"
                        : Coerced(ok.Payload, eu.Payload);
                return ($"{unionType}.Ok({arg})", PPrimary);
            }
            // `return error.Foo;` → ErrUnion<P>.Err(code) (code from the flat global set).
            case ErrUnionErr err:
            {
                var eu = (CType.ErrorUnion)err.Type;
                return ($"{Cs(eu)}.Err({Expr(err.Code)})", PPrimary);
            }
            // `try e` → ErrUnion.Try(e): the payload on success, else throw ZigErrorReturn
            // (caught at the enclosing `!T` function's emitted try/catch boundary — see Func).
            case ZigTry t:
                if (t.Type.Unqualified is CType.Array)
                    return ($"ErrUnion.Try({Expr(t.Inner)}).ToOwnedArray()", PPostfix);
                return ($"ErrUnion.Try({Expr(t.Inner)})", PPrimary);
            // `u catch fallback` → ErrUnion.Catch<P>(u, fallback): the payload on success,
            // else the (side-effect-free) fallback. The type argument is explicit so a fitting
            // constant fallback (`f() catch 0`) converts to the payload implicitly — otherwise
            // C# infers T from both args and a bare `0` (int) clashes with the union's payload.
            case ZigCatch c:
            {
                if (c.Type.Unqualified is CType.Pointer)
                    return ($"({Cs(c.Type)})ErrUnion.Catch<nuint>({Expr(c.Union)}, (nuint)({Expr(c.Fallback)}))", PPrimary);
                var cts = c.Type is CType.VoidType ? "Unit" : Cs(c.Type);
                return ($"ErrUnion.Catch<{cts}>({Expr(c.Union)}, {Coerced(c.Fallback, c.Type)})", PPrimary);
            }
            // A Zig slice fat pointer `{ ptr, len }` (Milestone E): array→slice coercion or
            // `a[lo..hi]` → new Slice<T>(ptr, len) (ConstSlice<T> for a `[]const T`). Len is
            // coerced to the ctor's `ulong`.
            case SliceNew sn:
            {
                return ($"new {_target.SliceType(sn.Element.Unqualified, sn.Const)}({Expr(sn.Ptr)}, {Coerced(sn.Len, CType.ULong)})", PPrimary);
            }
            // A Zig allocator `a.alloc(T, n)` (Milestone F). Receiver null → the DEVIRTUALIZED
            // C-heap default: a direct `ZigAlloc.AllocCHeap<T>(n, oom)` (→ Libc.malloc, no vtable).
            // Non-null → the indirect vtable dispatch via the runtime Allocator's `Alloc<T>`. The
            // count coerces to the helper's `ulong`.
            case AllocCall ac:
            {
                var elem = Cs(ac.Element.Unqualified);
                var n = Coerced(ac.Count, CType.ULong);
                if (ac.FbaCtx is not null)   // FBA-site devirt → direct FBA bump over &fba (Milestone U)
                    return ($"ZigAlloc.AllocFba<{elem}>({Expr(ac.FbaCtx)}, {n}, {ac.OomCode})", PPostfix);
                return ac.Receiver is null
                    ? ($"ZigAlloc.AllocCHeap<{elem}>({n}, {ac.OomCode})", PPostfix)
                    : ($"{Sub(ac.Receiver, PPostfix)}.Alloc<{elem}>({n}, {ac.OomCode})", PPostfix);
            }
            // A Zig allocator `a.free(slice)` (Milestone F). Receiver null → devirtualized direct
            // `ZigAlloc.FreeCHeap<T>(slice)` (→ Libc.free); non-null → indirect `recv.Free<T>(slice)`.
            case FreeCall fc:
            {
                var elem = Cs(fc.Element.Unqualified);
                if (fc.FbaCtx is not null)   // FBA-site devirt (Milestone U)
                    return ($"ZigAlloc.FreeFba<{elem}>({Expr(fc.FbaCtx)}, {Expr(fc.SliceExpr)})", PPostfix);
                return fc.Receiver is null
                    ? ($"ZigAlloc.FreeCHeap<{elem}>({Expr(fc.SliceExpr)})", PPostfix)
                    : ($"{Sub(fc.Receiver, PPostfix)}.Free<{elem}>({Expr(fc.SliceExpr)})", PPostfix);
            }
            // A Zig allocator `a.create(T)` (Milestone U). Receiver null → the DEVIRTUALIZED
            // `ZigAlloc.CreateCHeap<T>(oom)` (→ Libc.malloc, no vtable); non-null → the indirect
            // `recv.Create<T>(oom)`. Returns `ErrUnion<nuint>`; the enclosing `try` casts the
            // unwrapped address back to `T*`.
            case CreateCall cc:
            {
                var elem = Cs(cc.Element.Unqualified);
                if (cc.FbaCtx is not null)   // FBA-site devirt (Milestone U)
                    return ($"ZigAlloc.CreateFba<{elem}>({Expr(cc.FbaCtx)}, {cc.OomCode})", PPostfix);
                return cc.Receiver is null
                    ? ($"ZigAlloc.CreateCHeap<{elem}>({cc.OomCode})", PPostfix)
                    : ($"{Sub(cc.Receiver, PPostfix)}.Create<{elem}>({cc.OomCode})", PPostfix);
            }
            // A Zig allocator `a.destroy(p)` (Milestone U). Receiver null → devirtualized direct
            // `ZigAlloc.DestroyCHeap<T>(p)` (→ Libc.free); non-null → indirect `recv.Destroy<T>(p)`.
            case DestroyCall dc:
            {
                var elem = Cs(dc.Element.Unqualified);
                if (dc.FbaCtx is not null)   // FBA-site devirt (Milestone U)
                    return ($"ZigAlloc.DestroyFba<{elem}>({Expr(dc.FbaCtx)}, {Expr(dc.Ptr)})", PPostfix);
                return dc.Receiver is null
                    ? ($"ZigAlloc.DestroyCHeap<{elem}>({Expr(dc.Ptr)})", PPostfix)
                    : ($"{Sub(dc.Receiver, PPostfix)}.Destroy<{elem}>({Expr(dc.Ptr)})", PPostfix);
            }
            // A Zig allocator `a.realloc(slice, n)` (Milestone U). FbaCtx → devirt FBA realloc;
            // Receiver null → devirt C-heap (direct Libc.realloc); non-null → indirect (emulated).
            case ReallocCall rc:
            {
                var elem = Cs(rc.Element.Unqualified);
                var n = Coerced(rc.NewCount, CType.ULong);
                if (rc.FbaCtx is not null)
                    return ($"ZigAlloc.ReallocFba<{elem}>({Expr(rc.FbaCtx)}, {Expr(rc.OldSlice)}, {n}, {rc.OomCode})", PPostfix);
                return rc.Receiver is null
                    ? ($"ZigAlloc.ReallocCHeap<{elem}>({Expr(rc.OldSlice)}, {n}, {rc.OomCode})", PPostfix)
                    : ($"{Sub(rc.Receiver, PPostfix)}.Realloc<{elem}>({Expr(rc.OldSlice)}, {n}, {rc.OomCode})", PPostfix);
            }
            // A Zig allocator `a.resize(slice, n)` — an in-place resize (bool). FbaCtx → devirt FBA
            // resize; else the opaque vtable dispatch `recv.Resize<T>(slice, n)`. The lowering defers the
            // both-null C-heap-devirt case, so Receiver is non-null in the else fork (bound via pattern
            // to prove it to flow analysis rather than a null-forgiving `!`).
            case ResizeCall zc:
            {
                var elem = Cs(zc.Element.Unqualified);
                var n = Coerced(zc.NewCount, CType.ULong);
                if (zc.FbaCtx is { } fctx)
                    return ($"ZigAlloc.ResizeFba<{elem}>({Expr(fctx)}, {Expr(zc.OldSlice)}, {n})", PPostfix);
                if (zc.Receiver is not { } recv)
                    throw new IrUnsupportedException("zig allocator `.resize` reached the backend with no FBA context and no receiver");
                return ($"{Sub(recv, PPostfix)}.Resize<{elem}>({Expr(zc.OldSlice)}, {n})", PPostfix);
            }
            // A Zig allocator `a.remap(slice, n)` — resize-possibly-moving (?[]T). FbaCtx → devirt FBA
            // remap; else opaque vtable dispatch `recv.Remap<T>(slice, n)` → `Slice<T>?` (null = no remap).
            case RemapCall mc:
            {
                var elem = Cs(mc.Element.Unqualified);
                var n = Coerced(mc.NewCount, CType.ULong);
                if (mc.FbaCtx is { } fctx)
                    return ($"ZigAlloc.RemapFba<{elem}>({Expr(fctx)}, {Expr(mc.OldSlice)}, {n})", PPostfix);
                if (mc.Receiver is not { } recv)
                    throw new IrUnsupportedException("zig allocator `.remap` reached the backend with no FBA context and no receiver");
                return ($"{Sub(recv, PPostfix)}.Remap<{elem}>({Expr(mc.OldSlice)}, {n})", PPostfix);
            }
            // An array-by-value return (the Milestone K cut, made sound). Copy the N elements of the
            // source array (a `T*`) into a heap-owned buffer so the returned pointer outlives the
            // callee frame — Zig arrays are value types. The source renders as a `T*` (an array var
            // is a stackalloc pointer; an array literal hoists to a `__cl` pointer).
            case ArrayByValReturn abr:
            {
                var element = abr.Element.Unqualified is CType.Array rows ? rows.FlatElement.Unqualified : abr.Element.Unqualified;
                var count = checked(abr.Count * FlatCount(abr.Element));
                var elem = Cs(element);
                if (element is CType.Optional or CType.Pointer or CType.Func)
                    return ($"(({elem}*)ZigAlloc.CopyArrayResultBytes({Expr(abr.Source)}, (nuint){count} * (nuint)sizeof({elem})))", PPrimary);
                return ($"ZigAlloc.CopyArrayResult<{elem}>({Expr(abr.Source)}, {count})", PPostfix);
            }
            // A curated `std.mem` helper / `@memcpy` / `@memset` → `ZigMem.{Method}<{elem}>(args)`.
            // The frontend fixes the method + element type + args; the backend supplies the C# element
            // name and renders the args (slice fat pointers, a value, or a sentinel pointer).
            case ZigMemCall zm:
            {
                if (zm.Element.Unqualified is CType.Array rows && zm.Method == "CopyForwards")
                {
                    // Slice lengths count rows, while their managed data pointer
                    // addresses flat elements. The helper scales the count and
                    // evaluates each original view exactly once.
                    var rowElement = rows.FlatElement.Unqualified;
                    if (rowElement is CType.Pointer or CType.Func or CType.Optional or CType.Array)
                        throw new IrUnsupportedException("copyForwards of array rows requires a supported unmanaged value element");
                    var rowArgs = string.Join(", ", zm.Args.Select(Expr));
                    return ($"ZigMem.CopyForwardsRows<{Cs(rowElement)}>({rowArgs}, {FlatCount(rows)}UL)", PPostfix);
                }
                var elem = Cs(_target.NullableSliceTarget(zm.Element.Unqualified)
                    ?? CSharpTarget.PtrPtrSliceTarget(zm.Element.Unqualified)
                    ?? CSharpTarget.PtrSliceTarget(zm.Element.Unqualified) ?? zm.Element.Unqualified);
                var callArgs = string.Join(", ", zm.Args.Select((x, index) =>
                    zm.Method == "Set" && index == 1 ? Coerced(x, zm.Element) : Expr(x)));
                return ($"ZigMem.{zm.Method}<{elem}>({callArgs})", PPostfix);
            }
            // A curated `std.ArrayList(T)` member call → `{recv}.{Method}(args)` — an instance
            // method on the runtime ZigList<T> struct (mutates the lvalue receiver in place).
            // The element type rides the receiver's C# type, so no explicit <T> is needed.
            case ZigListCall zl:
            {
                var callArgs = string.Join(", ", zl.Args.Select(x => Expr(x)));
                return ($"{Sub(zl.Recv, PPostfix)}.{zl.Method}({callArgs})", PPostfix);
            }
            // A Zig tuple literal `.{ a, b }` (Milestone G) → `new System.ValueTuple<T1, …>(e1, …)`,
            // each element coerced to its declared element type. Arity-uniform (incl. 1) — the
            // `(a, b)` shorthand has no 1-tuple form, so the explicit `ValueTuple` ctor is used.
            case TupleNew tn:
            {
                var tt = (CType.Tuple)tn.TupleType.Unqualified;
                var vals = tn.Elements.Select((e, i) => (e, i)).Where(x => tt.ComptimeIntAt(x.i) is null)
                    .Select(x => TupleElementValue(x.e, tt.Elements[x.i])).ToList();
                return (BuildValueTupleCtor(tt.RuntimeElements, vals), PPrimary);
            }
            // A Zig tuple index `t[N]` (Milestone G) → `<tuple>.Item{N+1}` (ValueTuple's 1-based
            // fields). Also the per-binder read a destructure desugars into. For an index ≥ 7 the
            // element lives in the nested `TRest` ValueTuple: chain `.Rest` (one per 7) then `.Item`.
            case TupleIndex ti:
            {
                var sbTi = new StringBuilder(Sub(ti.Tuple, PPostfix));
                var sourceTuple = (CType.Tuple)ti.Tuple.Type.Unqualified;
                if (sourceTuple.ComptimeIntAt(ti.Index) is { } constant)
                    return Render(new LitInt(constant.ToString(global::System.Globalization.CultureInfo.InvariantCulture), constant >= long.MinValue && constant <= long.MaxValue ? (long)constant : null) { Type = CType.ComptimeInt });
                var tiIdx = Enumerable.Range(0, ti.Index).Count(i => sourceTuple.ComptimeIntAt(i) is null);
                while (tiIdx >= 7) { sbTi.Append(".Rest"); tiIdx -= 7; }
                sbTi.Append(".Item").Append(tiIdx + 1);
                return CSharpTarget.TuplePointerSlot(ti.Element)
                    ? ($"({Cs(ti.Element)}){sbTi}", PUnary)
                    : (sbTi.ToString(), PPostfix);
            }
            // A bare unresolved identifier: the backend escapes the raw name.
            case NameRef nr: return (DotCC.EmitHelpers.Id(nr.RawName), PPrimary);
            // An enumerator of a real enum: EnumName.Member (member access). If a
            // global variable shadows the enum TYPE name (C keeps `enum E` in the
            // tag namespace and a variable `E` in the ordinary namespace), force
            // the top-level type with `global::` so the enumerator resolves against
            // the enum, not the field.
            case EnumConstRef ec:
            {
                var enumTy = Cs(ec.Sym.Type.Unqualified);
                // Relocatable objects can acquire a same-named function or
                // global only at link time. Always retain a type-only alias.
                if (_relocatable)
                {
                    _enumAliases.Add(enumTy);
                    enumTy = Compiler.EnumAliasName(enumTy);
                }
                else if (_typeShadowedGlobals.Contains(enumTy.TrimStart('@')) || _typeShadowedFunctions.Contains(enumTy.TrimStart('@')))
                    enumTy = "global::" + enumTy;
                return ($"{enumTy}.{EnumMemberTarget(ec.Sym.Type, ec.Sym.Name)}", PPostfix);
            }
            // Every function designator reads its canonical cached address.
            // Repeated ldftn expressions need not have identical pointer bits.
            // A pointer global stored as `nint` (its address was taken): a value read
            // fences through Volatile/Atomic on the nint field, then casts back to the
            // pointer type. Assignment targets / `&` / ref-args use BareLValue (raw
            // field), so they never hit this read-cast.
            case VarRef v when NintStorage(v.Sym):
                return v.Type.IsAtomic ? ($"({Cs(v.Type)})Atomic.Load(ref {GlobalName(v.Sym)})", PUnary)
                     : v.Type.IsVolatile ? ($"({Cs(v.Type)}){VolatileRead(GlobalName(v.Sym))}", PUnary)
                     : ($"({Cs(v.Type)}){GlobalName(v.Sym)}", PUnary);
            case VarRef { Type.Unqualified: CType.VoidType }: return ("default(Unit)", PPrimary);
            case VarRef v: return v.Sym.Kind == SymKind.Func
                ? (FunctionPointer(v.Sym), PPrimary)
                : QualifiedRead(v, GlobalName(v.Sym), PPrimary);
            case IndirectCall ic: return (RenderIndirectCall(ic), PPostfix);
            case Paren p: return Render(p.Inner); // explicit C parens are redundant; precedence re-adds as needed
            case Cast c: return RenderCast(c);
            case BitCast bc:
                return RenderZigBitCast(bc);
            case SizeOfExpr so:
                // C's `sizeof` yields `size_t` — unsigned, `ulong` in dotcc's
                // model — but C#'s `sizeof` operator is `int`. Emit the `(ulong)`
                // cast so the usual-arithmetic reconcile treats a sizeof-bearing
                // expression as unsigned (a bare int would be CS0034 against a
                // `ulong`). An array lowered to a pointer, so C# `sizeof` would
                // measure the pointer — emit the true C size (recursing through the
                // dimensions of a multi-dim array).
                return ($"((ulong)({SizeofText(so.Of)}))", PPrimary);
            case OffsetOf o:
            {
                if (o.StructType.Unqualified is not CType.Named named)
                    throw new IrUnsupportedException("offsetof requires an aggregate type");
                var id = DotCC.Layout.OffsetDocument.RequestName(named.Name, o.Path);
                try
                {
                    if (_offsetRequests.Add(id))
                        _offsetDocument.Requests.Add(new DotCC.Layout.OffsetRequest
                        {
                            Name = id, Aggregate = named.Name, Path = o.Path.ToArray(),
                            Expected = _offsetModel.Offset(named.Name, o.Path),
                        });
                }
                catch (DotCC.Layout.OffsetLayoutException error) { throw new IrUnsupportedException(error.Message); }
                return (id + ".Value", PPrimary);
            }
            case Index ix:
            {
                // A PARTIAL subscript of a multi-dimensional array — the result is
                // still an array — decays to a flat row pointer: `base + idx*stride`,
                // where stride is the number of flat scalar elements per row. A FULL
                // subscript (scalar/struct result) indexes the flat pointer directly.
                if (ix.Type.Unqualified is CType.Array)
                {
                    return ($"{Sub(ix.Base, PAdd)} + {Sub(DecayEnum(ix.Idx), PMul)} * {FlatCount(ix.Type)}", PAdd);
                }
                var t = $"{Sub(ix.Base, PPostfix)}[{Expr(DecayEnum(ix.Idx))}]";
                return QualifiedRead(ix, t, PPostfix);
            }
            case Member { Type.Unqualified: CType.VoidType } m:
                return (DiscardedUnitValue(m.Base), PPrimary);
            case Member m:
            {
                var unionBase = m.Base.Type.Unqualified is CType.Pointer basePointer && m.Arrow
                    ? basePointer.Pointee.Unqualified : m.Base.Type.Unqualified;
                if (m.Field == "Value" && unionBase is CType.ErrorUnion { Payload.Unqualified: CType.Pointer } pointerUnion)
                    return ($"({Cs(pointerUnion.Payload)})({MemberBase(m)}{(m.Arrow ? "->" : ".")}Value)", PUnary);
                if (m.Field == "Value" && unionBase is CType.ErrorUnion { Payload.Unqualified: CType.Array })
                    return ($"{MemberBase(m)}{(m.Arrow ? "->" : ".")}Value.ToOwnedArray()", PPostfix);
                if (m.Field == "Value" && unionBase is CType.Optional { Inner.Unqualified: CType.Pointer } pointerOptional)
                    return ($"({Cs(pointerOptional.Inner)})({MemberBase(m)}{(m.Arrow ? "->" : ".")}Value)", PUnary);
                if (_ramData && m.Type.Unqualified is CType.Array && TryPointerMemberAddress(m, Cs(m.Type), out var arrayAddress))
                    return (arrayAddress, PPrimary);
                if (IsZeroSizedAggregate(m.Type)) return ($"Libc.GnuEmptyRead<{Cs(m.Type)}>({ZeroSizedMemberAddress(m)})", PPrimary);
                string dot;
                if (!m.Arrow && m.Type.Unqualified is CType.Array && !m.Base.IsLValue)
                {
                    if (!_canHoist) throw new IrUnsupportedException("array member of a temporary aggregate requires a hoistable storage context");
                    // C keeps an aggregate return temporary alive through the full
                    // expression. Its array member needs real addressable storage;
                    // C# rejects a fixed buffer projected directly from a return.
                    var name = $"__aggregate{_clCounter++}";
                    var type = Cs(m.Base.Type);
                    var initializer = Expr(m.Base);
                    var alignment = TypeAlignment(m.Base.Type);
                    if (alignment > 8)
                    {
                        _pending.Add($"byte* {name}_bytes = stackalloc byte[sizeof({type}) + {alignment - 1}]");
                        _pending.Add($"{type}* {name} = ({type}*)(((nuint){name}_bytes + {alignment - 1}) & ~(nuint){alignment - 1})");
                        _pending.Add($"*{name} = {initializer}");
                        dot = $"{name}->{FieldTarget(m.Base.Type, m.Field)}";
                    }
                    else
                    {
                        _pending.Add($"{type} {name} = {initializer}");
                        dot = $"{name}.{FieldTarget(m.Base.Type, m.Field)}";
                    }
                }
                else dot = $"{MemberBase(m)}{(m.Arrow ? "->" : ".")}{FieldTarget(m.Base.Type, m.Field)}";
                if (!m.Arrow && m.Type.Unqualified is CType.Array && RootsAtGlobal(m.Base))
                {
                    // Array decay/address-taking needs an unmanaged storage
                    // expression. Static aggregate fields live in stable static
                    // storage; use the same address projection as explicit &g.
                    dot = $"({GlobalStorageAddress(m.Base)})->{FieldTarget(m.Base.Type, m.Field)}";
                }
                // A non-primitive array member is stored as an [InlineArray]; its
                // access decays to the element pointer `(T*)&field` (C#'s InlineArray
                // indexer bounds-checks, but a C array over-indexes into the tail),
                // restoring both over-indexing and array→pointer decay.
                if (m.Type.Unqualified is CType.Array arr && arr.Count != 0 && !IsFixedBufferType(Cs(arr.FlatElement)))
                {
                    return ($"({Cs(m.Type)})&{dot}", PUnary);
                }
                return m.Type.Unqualified is CType.Array ? (dot, PPostfix) : QualifiedRead(m, dot, PPostfix);
            }
            case StructInit si: return (StructInitText(si), PPrimary);
            case StackArray sa:
            {
                // A compound literal inside a static initializer has static
                // lifetime too, including literals nested in aggregate fields.
                if (_renderingStaticStorage)
                    return (PinnedArrayText(new PinnedArray(sa.Element, sa.Elems, null) { Type = sa.Type }), PPrimary);
                if (TypeAlignment(sa.Element) is var alignment && alignment > 8)
                {
                    if (!_canHoist) throw new IrUnsupportedException("over-aligned array compound literal requires a hoistable storage context");
                    var arrayName = $"__cl{_clCounter++}";
                    var elementType = Cs(sa.Element);
                    var initializers = sa.Elems.Select(element => Coerced(element, sa.Element)).ToArray();
                    _pending.Add($"byte* {arrayName}_bytes = stackalloc byte[sizeof({elementType}) * {initializers.Length} + {alignment - 1}]");
                    _pending.Add($"{elementType}* {arrayName} = ({elementType}*)(((nuint){arrayName}_bytes + {alignment - 1}) & ~(nuint){alignment - 1})");
                    for (var index = 0; index < initializers.Length; index++)
                        _pending.Add($"{arrayName}[{index}] = {initializers[index]}");
                    return (arrayName, PPrimary);
                }
                // An array compound literal `(T[]){…}` is a `stackalloc` — directly
                // assignable to a `T*` only in initializer position. To make it work
                // in ANY expression position (call argument, return, …), hoist it to
                // a block-local pointer temp — C's block-scoped automatic storage —
                // and reference that temp. (Nested literals hoist first: their Expr
                // runs while building this element list, so their temps precede this
                // one in `_pending`.) Outside a hoistable context (e.g. a loop
                // condition, re-evaluated each iteration) fall back to the inline
                // stackalloc, which still binds in a pointer-initializer.
                var lit = $"stackalloc {Cs(sa.Element)}[]{{ {string.Join(", ", sa.Elems.Select(element => Coerced(element, sa.Element)))} }}";
                if (!_canHoist) { return (lit, PPrimary); }
                var name = $"__cl{_clCounter++}";
                _pending.Add($"{Cs(sa.Element)}* {name} = {lit}");
                return (name, PPrimary);
            }
            case DefaultLit { Type.Unqualified: CType.VoidType } or ZigUndefinedValue { Type.Unqualified: CType.VoidType }: return ("default(Unit)", PPrimary);
            case DefaultLit or ZigUndefinedValue: return ($"default({Cs(e.Type)})", PPrimary);
            // A promoted malloc → a zero-initialized stack struct value.
            case StackNew sn: return ($"new {Cs(sn.StructType)}()", PPrimary);
            case PinnedArray pa: return (PinnedArrayText(pa), PPrimary);
            case VaArgGet va:
                // va_arg(ap, T): a scalar reads via (T)ap.Next(); a pointer via
                // (T)ap.NextPtr() (NextPtr returns void*, then a standard cast to T*).
                if (va.Target.Unqualified is CType.Named { IsExternal: false })
                    return ($"{Sub(va.Ap, PPostfix)}.Next().AsAggregate<{Cs(va.Target)}>()", PPostfix);
                return va.Target.Unqualified is CType.Pointer or CType.Func or CType.Array
                    ? ($"({Cs(va.Target)})({Sub(va.Ap, PPostfix)}.NextPtr())", PUnary)
                    : ($"({Cs(va.Target)})({Sub(va.Ap, PPostfix)}.Next())", PUnary);
            case Call c: return (CallText(c), PPostfix);
            case CondExpr t when t.Type.Unqualified is not CType.VoidType && KnownCondition(t.Cond) is { } takeThen:
                // Keep the conditional's common type even when the selected
                // operand is narrower or has a different pointer type.
                var chosen = takeThen ? t.Then : t.Else;
                return t.Type.IsArithmetic || IsPointerType(t.Type)
                    ? ($"(({Cs(t.Type)})({Coerced(chosen, t.Type)}))", PPrimary)
                    : Render(chosen);
            case CondExpr t when _canHoist && (HasLazyEffects(t.Then) || HasLazyEffects(t.Else)):
                return (RenderLazyConditional(t), PPrimary);
            case CondExpr t:
                // C-truthy condition, arms isolated by `?`/`:`. The arms are
                // conditional, so they render without hoisting (the condition always
                // evaluates and may hoist). C reconciles arithmetic arms to a common
                // type (the usual conversions — CondExpr.Type); C# requires both arms
                // to already share a type, so an arm that differs is cast to it (e.g.
                // `cond ? sizeT : intExpr` → the int arm casts to the ulong result).
                {
                    // A comparison / logical arm is C-typed `int` but RENDERS as the
                    // CBool value type (CBool→int carries it elsewhere). A plain-int
                    // sibling then gives the two arms different C# types though their
                    // CType agrees, so the arithmetic-mismatch coercion below (keyed on
                    // CType) doesn't fire — and a target-typed `Cond.B(cond ? … : …)`
                    // finds both Cond.B(int) and Cond.B(CBool) viable (CS0121). When the
                    // arms differ in CBool-rendering, decay the CBool one to the int
                    // result type so both arms share a C# type. (chibi srfi/69 hash.c:
                    // `sexp_pointerp(o) ? (tag == SYMBOL) : !sexp_fixnump(o)`.)
                    static bool CBoolRendered(CExpr e)
                    {
                        while (e is Paren p) { e = p.Inner; } // parens don't change the rendered type
                        return e is Binary { Op: BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt
                            or BinOp.Le or BinOp.Ge or BinOp.LogAnd or BinOp.LogOr };
                    }
                    var cboolMismatch = t.Type.IsArithmetic && CBoolRendered(t.Then) != CBoolRendered(t.Else);
                    string Arm(CExpr a) => NoHoist(() =>
                        IsUnreachableCall(CFlowFacts.StatementValue(a))
                            ? "throw new global::System.Diagnostics.UnreachableException(\"unreachable() reached\")"
                            : cboolMismatch && CBoolRendered(a)
                            ? CoercionCast(a, Cs(t.Type))
                            : t.Type.IsArithmetic && a.Type.IsArithmetic && Cs(a.Type.Unqualified) != Cs(t.Type)
                            ? CoercionCast(a, Cs(t.Type))
                            // A function-designator arm is an untyped method group
                            // (`cond ? &strcasecmp : &strcmp` — chibi's fold-case
                            // reader); C# needs both arms pinned to the common
                            // fn-ptr type before the ternary (or a call) can bind.
                            : IsFnPtrType(t.Type) && UnparenIsFunc(a)
                            ? $"({Cs(t.Type)})({Expr(a)})"
                            : t.Type.Unqualified is CType.Pointer or CType.Func
                            ? Coerced(a, t.Type)
                            : Expr(a));
                    var conditional = $"(Cond.B({Expr(DecayEnum(t.Cond))}) ? {Arm(t.Then)} : {Arm(t.Else)})";
                    // Establish C's common pointer type before an enclosing C#
                    // cast/call supplies a target type. Otherwise (byte*)(c ?
                    // malloc(n) : null) tries to convert malloc's void* arm to
                    // byte* implicitly while binding the conditional itself.
                    // Comparisons lower to CBool even though their C type is int.
                    // Both arms (or a nested conditional) can therefore share that
                    // rendered type. Pin arithmetic results to C's common type too,
                    // before an overloaded caller sees the conditional expression.
                    return (t.Type.IsArithmetic || t.Type.Unqualified is CType.Pointer or CType.Func
                        ? $"(({Cs(t.Type)}){conditional})" : conditional, PPrimary);
                }
            case SwitchExpr sw:
                {
                    ValidateSwitchExpressionCases(sw);
                    // C#'s native switch expression. Each arm's labels are constant patterns
                    // (joined with `or` for a multi-value Zig prong); a null-label arm is the `_`
                    // default (Zig's `else`). Each arm value is coerced to the result type so the
                    // arms share a C# type (C# requires it). Subject and labels use the same
                    // promoted integral representation as statement switches. Self-parenthesized and
                    // returned as a primary (like the ternary), so it never needs outer parens.
                    // One label → a constant pattern, or `>= lo and <= hi` for an inclusive range
                    // (Zig `lo...hi`); a multi-value prong joins them with `or`.
                    string LabelPat(SwitchLabel l) =>
                        l.HiExpr is { } hi
                            ? $">= {CaseValue(l.CaseExpr!, sw.Subject.Type)} and <= {CaseValue(hi, sw.Subject.Type)}"
                            : CaseValue(l.CaseExpr!, sw.Subject.Type);
                    string ArmText(SwitchExprArm a) => NoHoist(() =>
                    {
                        var val = Coerced(a.Value, sw.Type);
                        return a.Labels is null
                            ? $"_ => {val}"
                            : $"{string.Join(" or ", a.Labels.Select(LabelPat))} => {val}";
                    });
                    var subject = DecayEnum(sw.Subject);
                    var subjectText = SwitchSubject(subject, CType.IntegerPromote(subject.Type));
                    // Zig's else prong can occur anywhere. C#'s discard pattern
                    // must follow every specific pattern. Other prongs retain
                    // their order and remain lazy native switch-expression arms.
                    var ordered = sw.Arms.Where(a => a.Labels is not null).Concat(sw.Arms.Where(a => a.Labels is null));
                    return ($"(({subjectText}) switch {{ {string.Join(", ", ordered.Select(ArmText))} }})", PPrimary);
                }
            case StatementExpression statement:
                return (RenderStatementExpression(statement), PPrimary);
            case CommaSeq cs:
                return (string.Join(", ", cs.Items.Select(it => Sub(it, PAssign))), PComma);
            case CommaOp co:
                // At a hoistable statement position, push the leading (side-effect)
                // operands as statements and become just the value operand (closure-
                // free — no CS1686 on a captured local's address). Otherwise fall back
                // to the inline tuple / IIFE value form.
                if (_canHoist)
                {
                    for (var i = 0; i < co.Items.Count - 1; i++) { _pending.Add(RenderStmtExpr(co.Items[i])); }
                    return Render(co.Items[^1]);
                }
                return (CommaValue(co), PPrimary);
            case Assign { CompoundOp: null } assignment when IsZeroSizedAggregate(assignment.Target.Type):
                {
                    // Evaluating a zero-byte C store still evaluates both
                    // operands, including a pointer-producing function call.
                    var target = assignment.Target;
                    var address = IsDirectObjectPlace(target) ? "null" : Expr(new Unary(UnOp.AddrOf, target)
                        { Type = new CType.Pointer(target.Type) });
                    return ($"Libc.GnuEmptyAssignment<{Cs(target.Type)}>({address}, {Expr(assignment.Value)})", PPrimary);
                }
            case Assign { CompoundOp: BinOp.Add or BinOp.Sub } a
                when PointerArrayStride(a.Target.Type) != 1 || IsVoidPointer(a.Target.Type):
                return ($"{PointerArrayLValue(a.Target)} {BinSym(a.CompoundOp.Value)}= {Sub(DecayEnum(a.Value), PMul)} * {PointerArrayStride(a.Target.Type)}", PAssign);
            case Assign { ZigWrappingBits: not null } a:
                return ZigWrappingAssignment(a);
            case Assign a when a.Target.Type.IsAtomic:
                {
                    // An atomic lvalue stores seq-cst (Atomic.Store, returns the stored
                    // value); a compound op maps to the *Fetch helper that returns the
                    // NEW value (C's `x op= n` result). The rhs is cast to the lvalue
                    // type so the generic Atomic.* call infers one element type.
                    var lv = BareLValue(a.Target);
                    var cs = Cs(a.Target.Type.Unqualified);
                    var text = a.CompoundOp is { } cop
                        ? $"Atomic.{AtomicFetchHelper(cop, cs)}(ref {lv}, ({cs})({Sub(a.Value, PAssign)}))"
                        : $"Atomic.Store(ref {lv}, ({cs})({Sub(a.Value, PAssign)}))";
                    return (text, PPrimary);
                }
            case Assign a when a.Target.Type.IsVolatile:
                return VolatileAssignment(a);
            case Assign a when StoredAsNint(a.Target):
                return PointerSlotAssignment(a);
            case Assign { CompoundOp: { } cop } a:
                {
                    // C# defines enum addition/subtraction with the underlying
                    // integer, and bitwise operations with another enum value.
                    // Compound assignment keeps side-effecting targets single-use.
                    if (a.Target.Type.Unqualified is CType.Enum enumeration &&
                        cop is BinOp.Add or BinOp.Sub or BinOp.BitAnd or BinOp.BitOr or BinOp.BitXor)
                    {
                        var operandType = cop is BinOp.Add or BinOp.Sub ? enumeration.Underlying : enumeration;
                        return ($"{Sub(a.Target, PUnary)} {BinSym(cop)}= {Coerced(a.Value, operandType)}", PAssign);
                    }
                    if (a.Target.Type.Unqualified is CType.Pointer && a.Value.Type.Unqualified is CType.Enum)
                        return ($"{Sub(a.Target, PUnary)} {BinSym(cop)}= {Sub(DecayEnum(a.Value), PAssign)}", PAssign);
                    // C's `x op= y` evaluates `x op y` under the usual arithmetic
                    // conversions, then stores back into x. C# applies the store-back
                    // narrowing implicitly, but rejects the *operation* when the operand
                    // types don't share one (e.g. `ulong op= int` — CS0034, since dotcc
                    // types strlen et al. as int). Cast the RHS to the common type — but
                    // only when that common type isn't already the RHS's (so `short +=
                    // int` keeps the int and lets C# narrow), and never for a shift
                    // (whose count is independent) or pointer/non-arithmetic arithmetic.
                    // Like an ordinary C shift, the count is promoted
                    // independently of the left operand. C# requires int;
                    // retaining compound assignment evaluates the target once.
                    var rhs = cop is BinOp.Shl or BinOp.Shr
                        && a.Value.Type.Unqualified is not CType.Prim { Name: "int" }
                        ? $"(int)({Expr(a.Value)})" : Sub(a.Value, PAssign);
                    if (cop is not (BinOp.Shl or BinOp.Shr)
                        && a.Target.Type.IsArithmetic && a.Value.Type.IsArithmetic)
                    {
                        // C#'s compound assignment only narrows the RESULT back when the
                        // RHS is implicitly convertible to the target (12.21.4) — so
                        // `int += long`, `long |= ulong`, `byte |= intExpr` are all
                        // CS0266/CS0019 where C converts freely. Cast the RHS to the
                        // target type: for the modular ops that land here (the shifts are
                        // excluded above) truncate-first equals truncate-after, so C's
                        // result is preserved. (Known hole: a compound `/=` or `%=` whose
                        // RHS is wider than the target divides in the narrower type where
                        // C divides wide-then-truncates — not yet observed in practice.)
                        var tt = Cs(a.Target.Type.Unqualified);
                        var vt = Cs(a.Value.Type.Unqualified);
                        var fits = CsImplicitInt(vt, tt)
                            || (tt == "double" && (vt == "float" || IsIntegerCs(vt)))
                            || (tt == "float" && IsIntegerCs(vt));
                        if (tt != vt && !fits)
                        {
                            rhs = CoercionCast(a.Value, tt);
                        }
                    }
                    return ($"{Sub(a.Target, PUnary)} {BinSym(cop)}= {rhs}", PAssign);
                }
            case Assign a:
                {
                    // Plain `=` coerces the value to the target type (C narrowing /
                    // sign / pointer conversions C# requires explicitly).
                    var rhs = TryCoerceCast(a.Value, a.Target.Type, out var ct) ? ct : Sub(a.Value, PAssign);
                    return ($"{Sub(a.Target, PUnary)} = {rhs}", PAssign);
                }
            case Unary u: return RenderUnary(u);
            case Binary b: return RenderBinary(b);
            default: throw new IrUnsupportedException("codegen expr " + e.GetType().Name);
        }
    }

    private (string, int) RenderUnary(Unary u)
    {
        if (u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec
            && NeedsPointerUpdateLowering(u.Operand))
            return PointerArrayUpdate(u);
        // ++/-- of an atomic lvalue is a seq-cst step: prefix yields the NEW value
        // (AddFetch/SubFetch), postfix the OLD (FetchAdd/FetchSub) — matching C.
        if (u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec && u.Operand.Type.IsAtomic)
        {
            var lv = BareLValue(u.Operand);
            var cs = Cs(u.Operand.Type.Unqualified);
            var helper = u.Op switch
            {
                UnOp.PreInc => "AddFetch", UnOp.PreDec => "SubFetch",
                UnOp.PostInc => "FetchAdd", _ => "FetchSub",
            };
            return ($"Atomic.{helper}(ref {lv}, ({cs})1)", PPrimary);
        }
        // Preserve prefix/postfix result and evaluate the volatile address once.
        if (u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec && u.Operand.Type.IsVolatile)
            return VolatileUpdate(u.Operand,
                u.Op is UnOp.PreInc or UnOp.PostInc ? BinOp.Add : BinOp.Sub,
                new LitInt("1", 1) { Type = CType.Int },
                u.Op is UnOp.PostInc or UnOp.PostDec);
        switch (u.Op)
        {
            // C's unary arithmetic treats an enum as its underlying int — decay it
            // (`-EnumName.Member` is invalid C#).
            case UnOp.Plus: return (SignedUnaryText('+', u.Operand), PUnary);
            // Unary minus on an UNSIGNED operand is modular in C (2^N − x); C#
            // rejects -ulong (CS0023) and silently widens -uint to long. Spell
            // the modular subtraction out.
            case UnOp.Neg when Cs(u.Operand.Type.Unqualified) is "ulong" or "nuint":
                return ($"unchecked(0UL - {Sub(DecayEnum(u.Operand), PUnary)})", PPrimary);
            case UnOp.Neg when Cs(u.Operand.Type.Unqualified) is "uint":
                return ($"unchecked(0u - {Sub(DecayEnum(u.Operand), PUnary)})", PPrimary);
            // Keep separate C tokens separate: -(-5) must not become --5,
            // and +(+x) must not become the mutating ++x operator.
            case UnOp.Neg: return (SignedUnaryText('-', u.Operand), PUnary);
            case UnOp.BitNot: return ($"~{Sub(DecayEnum(u.Operand), PUnary)}", PUnary);
            // &fn where fn is a function already reads the canonical address in VarRef
            // case — don't emit a second `&`.
            case UnOp.AddrOf when UnparenIsFunc(u.Operand): return Render(u.Operand);
            // C &array has the same base address as array decay. Every array
            // representation already exposes that storage pointer (fixed buffer,
            // InlineArray, stack/pinned array, or flexible-tail property). Taking
            // another C# address can address a pointer temporary instead, and a
            // global pointer must not become Unsafe.AsPointer<T*>'s argument.
            // Keep the IR pointer-to-array type for element-stride semantics.
            case UnOp.AddrOf when IsArrayObject(u.Operand): return Render(u.Operand);
            case UnOp.AddrOf when _ramData && u.Operand is Member field && TryPointerMemberAddress(field, Cs(u.Type), out var fieldAddress):
                return (fieldAddress, PPrimary);
            case UnOp.AddrOf when u.Operand is Member zero && IsZeroSizedAggregate(zero.Type):
                return (ZeroSizedMemberAddress(zero), PPrimary);
            // &global — a file-scope global / static local lowers to a field of the
            // fixed-address globals singleton (`&field` is still CS0212). Take its
            // address via Unsafe.AsPointer: the containing unmanaged value is in
            // non-moving static storage, so the pointer is stable. (Lua
            // leans on this: &absentkey, &dummynode_.)
            case UnOp.AddrOf when RootsAtGlobal(u.Operand):
                return (GlobalStorageAddress(u.Operand), PUnary);
            // C explicitly cancels &* even for a null pointer. Evaluate the
            // pointer expression once, retaining its volatile/side effects.
            case UnOp.AddrOf when u.Operand is Unary { Op: UnOp.Deref } dereference:
                return Render(dereference.Operand);
            // &<rvalue> — the address of a materialized temporary: a C compound literal
            // `&(T){…}` or a Zig typed struct literal `&T{…}` (both lower to a StructInit
            // rvalue). C# forbids `&new T{…}` (CS0211), so bind the literal to a block-local
            // temp — C's automatic storage for the compound literal's unnamed object — and
            // take ITS address (a stack local is non-moveable, so `&local` needs no `fixed`).
            // Hoistable contexts only; elsewhere fall through (a non-hoistable `&literal` is
            // rare and unsupported, same leniency as the StackArray case).
            case UnOp.AddrOf when _renderingStaticStorage && u.Operand is StructInit aggregate:
                return (PinnedArrayText(new PinnedArray(aggregate.Type, new[] { aggregate }, null)
                    { Type = u.Type }), PPrimary);
            case UnOp.AddrOf when !u.Operand.IsLValue && _canHoist:
            {
                var name = $"__cl{_clCounter++}";
                if (TypeAlignment(u.Operand.Type) is var alignment && alignment > 8)
                {
                    var type = Cs(u.Operand.Type);
                    var initializer = Expr(u.Operand);
                    _pending.Add($"byte* {name}_bytes = stackalloc byte[sizeof({type}) + {alignment - 1}]");
                    _pending.Add($"{type}* {name} = ({type}*)(((nuint){name}_bytes + {alignment - 1}) & ~(nuint){alignment - 1})");
                    _pending.Add($"*{name} = {initializer}");
                    return (name, PPrimary);
                }
                _pending.Add($"{Cs(u.Operand.Type)} {name} = {Expr(u.Operand)}");
                return ($"&{name}", PUnary);
            }
            // BareLValue so `&` of a volatile lvalue takes the address, not the
            // address of a Volatile.Read(...) call.
            case UnOp.AddrOf: return ($"&{BareLValue(u.Operand)}", PUnary);
            // *p where p is a pointer-TO-array: the pointed-to array decays right
            // back to the (same) flat row pointer, so the deref is a no-op here.
            case UnOp.Deref when VaListLifetimeValidator.IsVaList(u.Type): return Render(u.Operand);
            case UnOp.Deref when u.Type.Unqualified is CType.Array: return (Sub(u.Operand, PUnary), PUnary);
            // C function-pointer dereference yields the same callable designator.
            case UnOp.Deref when u.Operand.Type.Unqualified is CType.Func: return Render(u.Operand);
            case UnOp.Deref when IsZeroSizedAggregate(u.Type):
                return ($"Libc.GnuEmptyRead<{Cs(u.Type)}>({Expr(u.Operand)})", PPrimary);
            case UnOp.Deref: return QualifiedRead(u, DereferenceStorage(u.Operand), PUnary);
            case UnOp.PreInc: return ($"++{Sub(u.Operand, PUnary)}", PUnary);
            case UnOp.PreDec: return ($"--{Sub(u.Operand, PUnary)}", PUnary);
            case UnOp.PostInc: return ($"{Sub(u.Operand, PPostfix)}++", PPostfix);
            case UnOp.PostDec: return ($"{Sub(u.Operand, PPostfix)}--", PPostfix);
            // C's `!x` yields int 0/1 (never bool); Cond.B picks the truthy overload
            // (no enum overload — decay an enum operand first). Wrapped → atomic.
            case UnOp.LogNot: return ($"(Cond.B({Expr(DecayEnum(u.Operand))}) ? 0 : 1)", PPrimary);
            default: throw new IrUnsupportedException("unary " + u.Op);
        }
    }

    private string SignedUnaryText(char sign, CExpr operand)
    {
        var text = Sub(DecayEnum(operand), PUnary);
        return text.Length > 0 && text[0] == sign ? $"{sign}({text})" : sign + text;
    }

    // C relational / equality yields int 0/1, NOT bool — `int x = a < b;` is legal
    // C. Lower the result to CBool (the integer-typed _Bool): CBool→int carries it
    // into arithmetic positions, and Cond.B(CBool) into conditional ones. `&&`/`||`
    // likewise yield int 0/1, with each operand taken through Cond.B for C-truthy.
    // All three forms render fully wrapped, so they're atomic to a parent.
    private (string, int) RenderBinary(Binary b)
    {
        if (b.Op is BinOp.LogAnd or BinOp.LogOr && KnownCondition(b.Left) is { } leftTruth
            && leftTruth == (b.Op == BinOp.LogOr))
            return (leftTruth ? "((CBool)1)" : "((CBool)0)", PPrimary);
        if (_canHoist && b.Op is BinOp.LogAnd or BinOp.LogOr && HasLazyEffects(b.Right))
            return RenderLazyLogical(b);
        if (b.Op is BinOp.Eq or BinOp.Ne &&
            (VaListLifetimeValidator.IsCursorReference(b.Left.Type) || VaListLifetimeValidator.IsCursorReference(b.Right.Type)))
        {
            var same = $"global::System.Runtime.CompilerServices.Unsafe.AreSame(ref {CursorReference(b.Left)}, ref {CursorReference(b.Right)})";
            return ($"((CBool)({(b.Op == BinOp.Ne ? "!" : "")}{same}))", PPrimary);
        }

        // C treats an enum operand as its underlying integer in every binary
        // context; C# allows few enum operators, so decay each operand first.
        b = b with { Left = DecayEnum(b.Left), Right = DecayEnum(b.Right) };
        if (b.Op is BinOp.Add or BinOp.Sub
            && (PointerArrayStride(b.Left.Type) != 1 || PointerArrayStride(b.Right.Type) != 1
                || IsVoidPointer(b.Left.Type) || IsVoidPointer(b.Right.Type)
                || IsFnPtrType(b.Left.Type) || IsFnPtrType(b.Right.Type)))
            return PointerArrayBinary(b);
        switch (b.Op)
        {
            case BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge:
                {
                    var p = Prec(b.Op);
                    // Function-pointer comparison (`fp == fn`): a bare function
                    // designator renders as the untyped method-group address
                    // `&fn`, which C# can't compare without a target type
                    // (CS0019). CmpOperand casts such an operand to its fn-ptr
                    // type; integer operands keep usual-arithmetic reconcile.
                    if (IsPointerType(b.Left.Type) || IsPointerType(b.Right.Type))
                    {
                        return ($"((CBool)({CmpOperand(b.Left, b.Right.Type, p)} {BinSym(b.Op)} {CmpOperand(b.Right, b.Left.Type, p + 1)}))", PPrimary);
                    }
                    var (l, r) = ReconcileOperands(b.Left, b.Right, p, p + 1);
                    return ($"((CBool)({l} {BinSym(b.Op)} {r}))", PPrimary);
                }
            case BinOp.LogAnd:
                // The right operand is short-circuited — render it WITHOUT hoisting so
                // a comma there stays conditional (the left always evaluates). (Operands
                // already enum-decayed at the top, so Cond.B picks an int overload.)
                return ($"((CBool)(Cond.B({Expr(b.Left)}) && Cond.B({NoHoist(() => Expr(b.Right))})))", PPrimary);
            case BinOp.LogOr:
                return ($"((CBool)(Cond.B({Expr(b.Left)}) || Cond.B({NoHoist(() => Expr(b.Right))})))", PPrimary);
            case BinOp.Shl or BinOp.Shr:
                {
                    // A shift's operands are promoted INDEPENDENTLY (the right operand
                    // doesn't join the left's type), so no reconcile. C# requires the
                    // shift count to be `int`, so cast a non-int count (C allows any
                    // integer; the count is always small).
                    var p = Prec(b.Op);
                    var right = b.Right.Type.Unqualified is CType.Prim { Name: "int" }
                        ? Sub(b.Right, p + 1)
                        : $"(int)({Expr(b.Right)})";
                    return ($"{Sub(b.Left, p)} {BinSym(b.Op)} {right}", p);
                }
            default:
                {
                    // Left-associative: right operand at p+1 so same-precedence
                    // right children (`a - (b - c)`) keep their grouping.
                    var p = Prec(b.Op);
                    var (l, r) = ReconcileOperands(b.Left, b.Right, p, p + 1);
                    // C unsigned arithmetic wraps at the promoted operand width.
                    // C# checks constant arithmetic even in an unchecked-default
                    // project; an unchecked child does not cover its parent.
                    if (b.Op is BinOp.Add or BinOp.Sub or BinOp.Mul
                        && b.Type.Unqualified is CType.Prim { Integer: true, Signed: false }
                        && IsConstExpr(b))
                        return ($"unchecked({l} {BinSym(b.Op)} {r})", PPrimary);
                    return ($"{l} {BinSym(b.Op)} {r}", p);
                }
        }
    }

    /// <summary>Render the two operands of an arithmetic / bitwise / relational
    /// binary operator, inserting C's usual-arithmetic conversion cast only where
    /// C# diverges from C. C# performs most of §6.3.1.8 implicitly; it diverges
    /// when the common type is unsigned (C# has no implicit signed→unsigned
    /// conversion — <c>ulong * int</c> is CS0034, <c>uint op int</c> would widen
    /// to <c>long</c> instead of C's <c>uint</c>). The common type comes from the
    /// type system (<see cref="CType.UsualArithmetic"/>); a per-operand cast is
    /// emitted exactly when <see cref="CsImplicitInt"/> says C# wouldn't convert
    /// it for free — so signed-only and float pairs stay untouched.</summary>
    private (string Left, string Right) ReconcileOperands(CExpr left, CExpr right, int lp, int rp)
    {
        left = CoerceComptimeIntegerPeer(left, right.Type);
        right = CoerceComptimeIntegerPeer(right, left.Type);
        if (left.Type.Unqualified is CType.Prim { Integer: true } lt
            && right.Type.Unqualified is CType.Prim { Integer: true } rt
            && CType.UsualArithmetic(lt, rt) is CType.Prim common)
        {
            return (ReconcileOne(left, Cs(lt), Cs(common), lp),
                    ReconcileOne(right, Cs(rt), Cs(common), rp));
        }
        return (Sub(left, lp), Sub(right, rp));
    }

    /// <summary>True when <paramref name="t"/> is a function pointer — in dotcc's
    /// IR a fn-ptr is a bare <see cref="CType.Func"/> (the C# backend renders it as a
    /// <c>delegate*&lt;…&gt;</c>). Pointer(Func) addresses callback storage.</summary>
    private static bool IsFnPtrType(CType t) =>
        t.Unqualified is CType.Func;

    /// <summary>True when the expression (under parens / <c>&amp;</c>) is a bare
    /// function designator, whose value comes from the canonical address cache.</summary>
    private static bool UnparenIsFunc(CExpr e)
    {
        while (true)
        {
            switch (e)
            {
                case Paren p: e = p.Inner; continue;
                case Unary { Op: UnOp.AddrOf, Operand: { } o }: e = o; continue;
                case VarRef { Sym.Kind: SymKind.Func }: return true;
                default: return false;
            }
        }
    }

    /// <summary>Render a comparison operand. A bare function designator
    /// (<see cref="VarRef"/> of a function, possibly parenthesised) reads its typed
    /// cached pointer. Preserve an explicit signature at the comparison boundary;
    /// integer-zero operands receive the opposite pointer's null context.</summary>
    private string CmpOperand(CExpr e, CType otherType, int p)
    {
        // The other operand supplies the pointer context for C's integer-zero
        // null pointer constant, in either operand order.
        if (IsPointerType(otherType) && TryConstInt(e, out var value) && value == 0) return "null";
        var inner = e;
        while (inner is Paren pp) { inner = pp.Inner; }
        return inner is VarRef { Sym.Kind: SymKind.Func }
            ? $"({Cs(inner.Type)})({Sub(e, PUnary)})"
            : Sub(e, p);
    }

    private string ReconcileOne(CExpr e, string from, string to, int p) =>
        from == to || CsImplicitInt(from, to) ? Sub(e, p) : CoercionCast(e, to);

    /// <summary>An emitter-INSERTED conversion cast <c>(to)(e)</c> — usual-arithmetic
    /// operand reconciliation, ternary-arm reconciliation. Applies the same CS0221
    /// rule as <see cref="RenderCast"/>: a constant out of an integer target's range
    /// (<c>x &amp; (ulong)(~1)</c>, <c>cond ? (ulong)(-1) : …</c> — chibi's tag masks)
    /// must be wrapped in <c>unchecked</c>. Cast binds at PUnary — no outer parens.</summary>
    private string CoercionCast(CExpr e, string to)
    {
        var text = $"({to})({TypedNumericCastOperand(e, to)})";
        return IsIntegerCs(to) && IsConstExpr(e)
            && !(TryConstInt(e, out var v) && ConstFitsTarget(v, to))
            ? $"unchecked({text})"
            : text;
    }

    /// <summary>Render a cast. A constant-expression cast to a narrower / unsigned
    /// integer type whose value C# can't prove in range is CS0221 unless wrapped
    /// in <c>unchecked</c> (C# rejects only CONSTANT out-of-range casts; a runtime
    /// cast truncates silently — Lua's <c>cast_byte(~mask)</c>, <c>(size_t)-1</c>,
    /// <c>cast_int(MAX_SIZET / sizeof(t))</c>). A fitting folded constant stays
    /// bare so common output keeps clean; an unfoldable constant expression (a
    /// uint-modular shift, a ulong-wide divide) is wrapped on the
    /// <see cref="IsConstExpr"/> flag alone.</summary>
    private (string, int) RenderCast(Cast c)
    {
        if (c.Target.Unqualified is CType.Optional { Inner.Unqualified: CType.Pointer }
            && c.Operand.Type.Unqualified is CType.Pointer)
            return c.Operand is NullPtr ? ("null", PPrimary)
                : ($"((nuint?)(nuint)({Expr(c.Operand)}))", PPrimary);
        // A C cast of a function designator — `(sexp_proc3)fn`, `(sexp)&fn` —
        // starts at its canonical typed pointer before converting signatures or
        // erasing to an object pointer. It must never recapture the method address.
        var des = c.Operand;
        while (des is Paren dp) { des = dp.Inner; }
        if (des is Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.Kind: SymKind.Func } } da) { des = da.Operand; }
        if (des is VarRef { Sym.Kind: SymKind.Func } fv && Cs(c.Target) != Cs(fv.Type))
        {
            return ($"({Cs(c.Target)})({Cs(fv.Type)}){FunctionPointer(fv.Sym)}", PUnary);
        }
        if (RenderFloat128Conversion(c) is { } quad) return quad;
        // C# parses (EnumName)-value as subtraction unless the signed operand
        // is parenthesized. This also applies to folded enum flag constants
        // whose high bit makes the underlying signed value negative.
        var operand = TypedCastOperand(c.Operand, c.Target);
        var text = $"({Cs(c.Target)}){operand}";
        var integerTarget = c.Target.Unqualified is CType.Enum enumeration
            ? enumeration.Underlying : c.Target.Unqualified;
        if (integerTarget is CType.Prim { Integer: true } pt
            && IsConstExpr(c.Operand)
            && !(TryConstInt(c.Operand, out var cv) && ConstFitsTarget(cv, Cs(pt))))
        {
            return ($"unchecked({text})", PPrimary);
        }
        return (text, PUnary);
    }

    // C comparisons have type int but render as CBool. C# enum conversions
    // cannot chain CBool's user-defined integer conversion implicitly. Preserve
    // the C value through an explicit int boundary for both casts and stores.
    private static bool IsBooleanRendered(CExpr value) => value.Type.Unqualified == CType.Bool || value switch
    {
        Paren parenthesized => IsBooleanRendered(parenthesized.Inner),
        Binary { Op: BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt
            or BinOp.Le or BinOp.Ge or BinOp.LogAnd or BinOp.LogOr } => true,
        RuntimeIntrinsic { Kind: RuntimeIntrinsicKind.IsLittleEndian } => true,
        CommaOp comma when comma.Items.Count > 0 => IsBooleanRendered(comma.Items[^1]),
        CommaSeq comma when comma.Items.Count > 0 => IsBooleanRendered(comma.Items[^1]),
        ComptimeFold { Resolved: { } resolved } => IsBooleanRendered(resolved),
        _ => false,
    };

    /// <summary>True when <paramref name="e"/> is a C constant expression — only
    /// literals, enum constants, <c>sizeof</c>, and operators over constant
    /// operands; no variable reads or calls. Gates the <c>unchecked</c> wrapper
    /// above for constants the folder can't reduce to a value.</summary>
    private bool IsConstExpr(CExpr e) => e switch
    {
        LitInt or LitFloat or SizeOfExpr or EnumConstRef => true,
        Paren p => IsConstExpr(p.Inner),
        ComptimeFold cf => cf.Resolved is { } r && IsConstExpr(r),
        Cast c => IsConstExpr(c.Operand),
        Unary u => u.Op is UnOp.Plus or UnOp.Neg or UnOp.BitNot or UnOp.LogNot && IsConstExpr(u.Operand),
        Binary { Op: not (BinOp.LogAnd or BinOp.LogOr) } b => IsConstExpr(b.Left) && IsConstExpr(b.Right),
        // The conditional renderer omits unselected arms. Their calls cannot
        // prevent a surviving integer expression from being a C# constant.
        CondExpr t when KnownCondition(t.Cond) is { } chooseThen => IsConstExpr(chooseThen ? t.Then : t.Else),
        CondExpr t => IsConstExpr(t.Cond) && IsConstExpr(t.Then) && IsConstExpr(t.Else),
        _ => false,
    };

    /// <summary>Render owned C storage, independently of its initializer payload.
    /// Pointer/function-pointer destinations use nint backing because pointers
    /// cannot be generic arguments. Nonprimitive payloads initialize that final
    /// zeroed destination through bounded owner helpers, without a temporary
    /// managed array or a by-value containing-record construction.</summary>
    private string PinnedArrayText(PinnedArray pa, int requestedAlignment = 0)
    {
        var elemCs = Cs(pa.Element);
        var alignment = Math.Max(requestedAlignment, TypeAlignment(pa.Element));
        if (TryPrimitiveArrayText(pa, requestedAlignment, out var payload)) return payload;
        if (pa.Elems is not null) return OwnedArrayText(pa, requestedAlignment);
        string storageType = pa.Element.IsPointerLowered ? "nint" : elemCs;
        string cast = pa.Element.IsPointerLowered ? $"({elemCs}*)" : "";
        if (requestedAlignment > 0 || alignment > 8)
        {
            return $"{cast}Libc.GlobalAlignedZeroed<{storageType}>({(pa.Count is { } count ? Expr(count) : "0")}, {alignment})";
        }
        return $"{cast}Libc.GlobalArrayZeroed<{storageType}>({(pa.Count is { } c ? Expr(c) : "0")})";
    }

    /// <summary>Render a positional aggregate initializer as a C# object
    /// initializer — <c>new Point { x = 3, y = 4 }</c>. Each value is coerced to
    /// its field type (C's implicit store conversion); unsupplied trailing fields
    /// are omitted, so C# zero-fills them (C's partial-init rule).</summary>
    private string StructInitText(StructInit si)
    {
        // A void field has no storage. Its unique, effect-free value needs no
        // initializer; effectful values retain their ordered slot in the factory.
        if (si.Members.Any(member => member.FieldType.Unqualified is CType.VoidType && IsPure(member.Value)))
            si = si with { Members = si.Members.Where(member => member.FieldType.Unqualified is not CType.VoidType
                || !IsPure(member.Value)).ToArray() };
        if (si.Members.Any(member => member.Value is InlineArrayInit || member.FieldType.Unqualified is CType.VoidType))
            return StructArrayInitText(si);
        var sb = new StringBuilder("new ").Append(Cs(si.Type)).Append(" { ");
        for (var i = 0; i < si.Members.Count; i++)
        {
            if (i > 0) { sb.Append(", "); }
            var m = si.Members[i];
            sb.Append(FieldTarget(si.Type, m.Name)).Append(" = ").Append(Coerced(m.Value, m.FieldType));
        }
        return sb.Append(" }").ToString();
    }

    /// <summary>Build owned inline storage through a bounded factory. Constant
    /// arrays borrow proven RVA data; other values use a typed argument pack.</summary>
    private string StructArrayInitText(StructInit initializer) => BoundedStructArrayInitText(initializer);

    // ---- comma operator --------------------------------------------------

    /// <summary>True when a pointer-shaped type can't be a ValueTuple element or a
    /// <c>Func&lt;&gt;</c> type argument (CS0306) — it must round-trip through
    /// <c>nint</c> in those forms. Covers raw pointers, function pointers, and a
    /// decayed array.</summary>
    private static bool IsPointerType(CType t) => t.Unqualified is CType.Pointer or CType.Func or CType.Array;

    /// <summary>Render a comma operand standing in statement position — for the
    /// hoisted statement-comma and the leading operands of the delegate form. A
    /// call / assignment / <c>++</c>/<c>--</c> is already a valid C#
    /// statement-expression; any other (a discarded value, incl. a <c>(void)x</c>
    /// the binder re-typed to void) is consumed by a discard so C# accepts it.</summary>
    private string RenderStmtExpr(CExpr e)
    {
        if (IsUnreachableCall(CFlowFacts.StatementValue(e)))
            return "throw new global::System.Diagnostics.UnreachableException(\"unreachable() reached\")";
        // Outer parens never matter for a statement-expression (a macro body like
        // `((c) ? a() : b())` arrives parenthesized) — strip them to see the shape.
        while (e is Paren p) { e = p.Inner; }
        if (DiscardedPointerAssignment(CFlowFacts.StatementValue(e)) is { } pointerAssignment)
            return pointerAssignment;
        if (e is Call call && SelectedIntrinsic(call) is { IsStatementExpression: false } intrinsic)
            return IntrinsicCall(call, intrinsic, discard: true);
        if (e is Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } arrayUpdate
            && NeedsPointerUpdateLowering(arrayUpdate.Operand))
            return PointerArrayUpdate(arrayUpdate, discard: true).Item1;
        // A comma in statement position discards every operand's value (the whole
        // comma's value is unused here), so emit each operand as its own statement
        // rather than a value tuple/delegate. This is also the ONLY correct lowering
        // when the comma's value is void (`api_check` = `((void)l, lua_assert(...))`,
        // `lua_lock` = `((void)0)`), where a Func<void>/tuple element is illegal C#.
        if (e is CommaOp co) { return string.Join("; ", co.Items.Select(RenderStmtExpr)); }
        if (e is CommaSeq cs) { return string.Join("; ", cs.Items.Select(RenderStmtExpr)); }
        // A void-typed conditional (`c ? voidA() : voidB()`) has no C# value form
        // (CS0173) — in statement/discard position it IS an if/else. Arms recurse
        // (a nested void `?:`); each arm renders in statement position too.
        if (e is CondExpr ct && ct.Type.Unqualified is CType.VoidType)
        {
            return $"if (Cond.B({Expr(ct.Cond)})) {{ {RenderStmtExpr(ct.Then)}; }} else {{ {RenderStmtExpr(ct.Else)}; }}";
        }
        return IsStmtExpr(e) ? Expr(e) : $"_ = {Sub(e, PAssign)}";
    }

    private static bool IsStmtExpr(CExpr e) => e switch
    {
        Call c when SelectedIntrinsic(c) is { IsStatementExpression: false } => false,
        // Boolean intrinsics (compare/exchange and flag tests) may render as
        // CBool casts around calls. Such casts require a discard in C# even
        // though the source IR is a call. A discard also preserves ordinary
        // bool-returning calls without evaluating them twice. The C11 generic
        // spellings retain the call resolver's int type, so identify those too.
        Call { CalleeSym.FromSystemHeader: true, Type.Unqualified: CType.Pointer { Pointee.Unqualified: CType.Named } } => false,
        Call c when c.Type.Unqualified == CType.Bool || c.Callee is
            "atomic_compare_exchange_strong" or "atomic_compare_exchange_strong_explicit" or
            "atomic_compare_exchange_weak" or "atomic_compare_exchange_weak_explicit" or
            "atomic_flag_test_and_set" or "atomic_flag_test_and_set_explicit" => false,
        // A Zig allocator alloc/free/create/destroy (Milestones F/U) renders as a method call — a
        // valid statement expression. FreeCall/DestroyCall are void, so they MUST be recognized here
        // (a `_ = <void>` discard is a C# error); a discarded AllocCall/CreateCall is a normal
        // `_ = recv.Alloc(...)`, also fine as a stmt.
        // A curated std.mem / mem-builtin call renders as a method call. The void forms
        // (CopyForwards / Set) MUST be recognized (a `_ = <void>` discard is a C# error);
        // an invocation-expression is a legal C# statement whatever its return type.
        // ZigListCall likewise — deinit/clearRetainingCapacity are void statements.
        StatementExpression { Type.Unqualified: CType.VoidType } => true,
        NullCoalesce coalesce when IsVoidOptional(coalesce.Left.Type) => true,
        Assign assignment when IsVoidPayloadPlace(assignment.Target) => false,
        Assign a when a.Target.Type.IsVolatile && a.Target.Type.IsPointerLowered => false,
        Assign a when StoredAsNint(a.Target) => false,
        Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } u
            when u.Operand.Type.IsVolatile && u.Operand.Type.IsPointerLowered => false,
        Assign or Call or IndirectCall or AllocCall or FreeCall or CreateCall or DestroyCall or ReallocCall or ResizeCall or RemapCall or ZigMemCall or ZigListCall => true,
        Unary u => u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec,
        Paren p => IsStmtExpr(p.Inner),
        _ => false,
    };

    /// <summary>Render a value-context comma. With no <c>void</c> leading operand
    /// (and ≤7 operands) a ValueTuple is enough — C# evaluates its elements
    /// left-to-right and <c>.ItemN</c> picks the last (the comma's value). A
    /// <c>void</c> leading operand (or an over-long chain) needs the
    /// immediately-invoked delegate, the only form that both swallows a void
    /// side effect and stays lazy inside a short-circuit.</summary>
    private string CommaValue(CommaOp co)
    {
        // Shed leading operands with no side effects (e.g. the `(void)0` an
        // asserts-off `lua_assert`/`check_exp` leaves behind): they don't change the
        // comma's value, and dropping them often collapses the chain to its value
        // operand alone — sidestepping the tuple/IIFE entirely (and the CS1686 the
        // IIFE hits when the value operand takes a local's address).
        var items = co.Items;
        if (items.Count > 1)
        {
            var kept = new List<CExpr>();
            for (var i = 0; i < items.Count - 1; i++) { if (!IsPure(items[i])) { kept.Add(items[i]); } }
            kept.Add(items[^1]);
            items = kept;
        }
        if (items.Count == 1) { return $"({Expr(items[0])})"; }
        var leadingVoid = false;
        for (var i = 0; i < items.Count - 1; i++)
        {
            if (items[i].Type.Unqualified is CType.VoidType) { leadingVoid = true; break; }
        }
        return !leadingVoid && items.Count <= 7 ? CommaTuple(items) : CommaDelegate(items);
    }

    /// <summary>True when an expression has no side effects — so a non-final comma
    /// operand can be dropped without changing observable behavior. Conservative:
    /// reads (literals, variables, member/index/deref), pure operators, sizeof and
    /// address-of are pure; calls, assignments, and ++/-- are not.</summary>
    internal static bool IsPure(CExpr e) => e switch
    {
        // A volatile/atomic read is itself an observable access — never drop it.
        _ when e.Type.IsVolatile || e.Type.IsAtomic => false,
        Cast cast when cast.Target.IsZigZeroInteger => false,
        LitInt or LitBool or LitFloat or LitStr or EnumConstRef or NullPtr or NameRef or DefaultLit or VarRef or SizeOfExpr or OffsetOf or RuntimeIntrinsic => true,
        Paren p => IsPure(p.Inner),
        Cast c => IsPure(c.Operand),
        BitCast bc => IsPure(bc.Operand),
        Member { Field: "Value" } m when IsVoidOptional(m.Base.Type) => false,
        Member m => IsPure(m.Base),
        Index ix => IsPure(ix.Base) && IsPure(ix.Idx),
        Unary u => u.Op is not (UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec)
                   && IsPure(u.Operand),
        Binary b => IsPure(b.Left) && IsPure(b.Right),
        CondExpr t => IsPure(t.Cond) && IsPure(t.Then) && IsPure(t.Else),
        SwitchExpr sw => IsPure(sw.Subject) && sw.Arms.All(a => IsPure(a.Value)),
        CommaOp co => co.Items.All(IsPure),
        CommaSeq cs => cs.Items.All(IsPure),
        _ => false,   // Call / IndirectCall / Assign / StructInit / VaArgGet / …
    };

    private string CommaTuple(IReadOnlyList<CExpr> items)
    {
        VaListLifetimeValidator.ValidateTuple(items);
        // A pointer operand can't be a tuple type argument — cast it to nint for the
        // tuple; if the VALUE (last) is a pointer, cast .ItemN back to its type.
        var elems = items.Select(e =>
            IsPointerType(e.Type) ? $"(nint)({Sub(e, PUnary)})" : Sub(e, PAssign));
        var pick = $"({string.Join(", ", elems)}).Item{items.Count}";
        return IsPointerType(items[^1].Type) ? $"(({Cs(items[^1].Type)})({pick}))" : $"({pick})";
    }

    private string CommaDelegate(IReadOnlyList<CExpr> items)
    {
        var previous = _globalAddressBases;
        var reuse = _addressReuseAllowed;
        _globalAddressBases = new(ReferenceEqualityComparer.Instance);
        _addressReuseAllowed = false;
        try
        {
        VaListLifetimeValidator.ValidateCapture(items);
        var body = new StringBuilder();
        for (var i = 0; i < items.Count - 1; i++) { body.Append(RenderStmtExpr(items[i])).Append("; "); }
        var last = items[^1];
        // A pointer value can't be a Func<> type argument either — round-trip nint.
        return IsPointerType(last.Type)
            ? $"(({Cs(last.Type)})((global::System.Func<nint>)(() => {{ {body}return (nint)({Expr(last)}); }}))())"
            : $"((global::System.Func<{Cs(last.Type)}>)(() => {{ {body}return {Expr(last)}; }}))()";
        }
        finally { _globalAddressBases = previous; _addressReuseAllowed = reuse; }
    }

    // ---- <stdatomic.h> generic functions ---------------------------------
    // C11's atomic_* "generic functions" are type-generic in a real header; dotcc
    // intercepts them by NAME and lowers onto the seq-cst Atomic.* helpers
    // (DotCC.Libc/AtomicLib.cs). arg0 is always a pointer to the atomic object —
    // `*(arg0)` is the location, and its pointee type casts the value args (C's
    // int→uint/float conversions aren't implicit in C#). Ordered variants retain
    // their memory_order expressions through guarded runtime calls; supported
    // orders still map conservatively to a full barrier.

    /// <summary>C# numeric types Atomic.* covers with same-width Interlocked access.</summary>
    private static readonly HashSet<string> _atomicEligible = new(StringComparer.Ordinal)
    {
        "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint", "float", "double",
    };

    /// <summary>Lower a recognised <c>atomic_*</c> generic function to its
    /// <c>Atomic.*</c> form, or null when <paramref name="c"/> isn't one (so the
    /// normal call path runs).</summary>
    private string? LowerAtomicCall(Call c)
    {
        if (!c.Callee.StartsWith("atomic_", StringComparison.Ordinal)
            || c.CalleeSym is { FromSystemHeader: false }) return null;
        var args = c.Args;
        var name = c.Callee.EndsWith("_explicit", StringComparison.Ordinal)
            ? c.Callee[..^"_explicit".Length] : c.Callee;

        if (args.Count > 0 && args[0].Type.Unqualified is CType.Pointer pointer
            && pointer.Pointee.Unqualified.IsPointerLowered)
            return LowerPointerAtomicCall(c, name, pointer.Pointee.Unqualified);

        if (LowerC11AtomicOrders(c, name) is { } ordered) return ordered;

        // Pointee C# type of arg0 (a `T*`), or null if undeterminable.
        string? Pointee() => args.Count > 0 && args[0].Type.Unqualified is CType.Pointer p
            ? Cs(p.Pointee.Unqualified) : null;
        // The atomic object as a ref-able location: `*(arg0)`.
        string Obj() => $"*({Expr(args[0])})";
        bool Eligible() => Pointee() is string p && (_atomicEligible.Contains(p)
            || args[0].Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Enum });
        // Cast a value arg to the element type so the generic Atomic.* call infers T.
        string Cast(int i) => Pointee() is string p ? $"({p})({Expr(args[i])})" : Expr(args[i]);

        switch (name)
        {
            case "atomic_load":
                return Eligible() ? $"Atomic.Load(ref {Obj()})" : $"({Obj()})";
            case "atomic_store":
            case "atomic_init":   // init is a (non-atomic) plain store in C anyway
                // The plain-store form is a bare assignment (void in C, so only ever
                // in statement position) — no outer parens (CS0201 wraps `(x = y);`).
                return name == "atomic_init" || !Eligible()
                    ? $"{Obj()} = {Cast(1)}"
                    : $"Atomic.Store(ref {Obj()}, {Cast(1)})";
            case "atomic_exchange":
                return $"Atomic.Exchange(ref {Obj()}, {Cast(1)})";
            case "atomic_compare_exchange_strong":
            case "atomic_compare_exchange_weak":
                return $"((CBool)Atomic.CompareExchange(ref {Obj()}, ref *({Expr(args[1])}), {Cast(2)}))";
            case "atomic_fetch_add": return $"Atomic.FetchAdd(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_sub": return $"Atomic.FetchSub(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_or":  return $"Atomic.FetchOr(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_and": return $"Atomic.FetchAnd(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_xor": return $"Atomic.FetchXor(ref {Obj()}, {Cast(1)})";
            // atomic_flag — dotcc models the opaque flag as an int (see <stdatomic.h>).
            case "atomic_flag_test_and_set": return $"((CBool)(Atomic.Exchange(ref {Obj()}, 1) != 0))";
            case "atomic_flag_clear": return $"Atomic.Store(ref {Obj()}, 0)";
            case "atomic_thread_fence": return "Atomic.ThreadFence()";
            case "atomic_signal_fence": return "Atomic.SignalFence()";
            // Our eligible atomics are always lock-free; report 1, else 0.
            case "atomic_is_lock_free": return Eligible() ? "1" : "0";
            default: return null;
        }
    }

    /// <summary>Lower the <c>&lt;stdarg.h&gt;</c> control macros onto the
    /// <c>VaList</c> runtime: <c>va_start(ap, last)</c> → <c>ap = new VaList(_va)</c>
    /// (the synthesized params span; <c>last</c> is ignored), <c>va_end(ap)</c> →
    /// <c>ap.End()</c>, <c>va_copy(d, s)</c> → <c>d = s</c>. <c>va_arg</c> is a
    /// dedicated node (its 2nd operand is a type). Null when not a va_* call.</summary>
    private static bool IsNativeVaList(CType type) =>
        type.Unqualified is CType.Named { Name: "NativeVaList", IsExternal: true };

    private string? LowerVaCall(Call c) => c.Callee switch
    {
        "va_start" when IsNativeVaList(c.Args[0].Type) =>
            $"{Expr(c.Args[0])} = new NativeVaList({_nativeVaListPointer}, _va.Length)",
        "va_start" => $"{Expr(c.Args[0])} = new VaList(_va)",
        "va_end" => $"{Sub(c.Args[0], PPostfix)}.End()",
        "va_copy" => $"{Expr(c.Args[0])} = {Sub(c.Args[1], PAssign)}",
        _ => null,
    };

    /// <summary>Build a <c>System.ValueTuple</c> constructor of arbitrary arity from the element
    /// types + already-rendered element values: empty → <c>default(System.ValueTuple)</c>; 1..7 → a
    /// flat <c>new ValueTuple&lt;…&gt;(…)</c>; &gt; 7 → the first 7 plus an 8th <c>TRest</c> argument
    /// that is itself a nested ValueTuple ctor of the remaining elements (C#'s ValueTuple nesting).</summary>
    private string BuildValueTupleCtor(IReadOnlyList<CType> types, IReadOnlyList<string> vals)
    {
        if (types.Count == 0) { return "default(global::System.ValueTuple)"; }
        if (types.Count <= 7)
        {
            var ta = string.Join(", ", types.Select(_target.TupleElementType));
            return $"new global::System.ValueTuple<{ta}>({string.Join(", ", vals)})";
        }
        var headTypes = string.Join(", ", types.Take(7).Select(_target.TupleElementType));
        var restTypes = types.Skip(7).ToList();
        var restTypeStr = Cs(new CType.Tuple(restTypes));   // the nested TRest ValueTuple type
        var headVals = string.Join(", ", vals.Take(7));
        var restCtor = BuildValueTupleCtor(restTypes, vals.Skip(7).ToList());
        return $"new global::System.ValueTuple<{headTypes}, {restTypeStr}>({headVals}, {restCtor})";
    }

    private string DefaultPromotedArgument(CExpr argument)
    {
        var value = DecayEnum(argument);
        var source = value.Type.Unqualified;
        var promoted = source == CType.Float ? CType.Double : CType.IntegerPromote(source);
        // Force the C promotion even when C# could widen implicitly: overload
        // resolution for VaArg otherwise finds ushort -> int and -> uint equally
        // good. Render once so argument side effects stay at their original site.
        return Cs(source) != Cs(promoted)
            ? CoercionCast(value, Cs(promoted)) : Sub(value, PAssign);
    }

    private static FunctionOverrideIntrinsic? SelectedIntrinsic(Call call) =>
        (call.SemanticTarget ?? call.CalleeSym?.IntrinsicOverride) is { Kind: "intrinsic" } target
            ? FunctionOverrideIntrinsic.Find(target.Value) : null;

    private static bool RequiresIntrinsicDiscard(CExpr expression) => expression switch
    {
        Call call => SelectedIntrinsic(call) is { IsStatementExpression: false },
        Paren paren => RequiresIntrinsicDiscard(paren.Inner),
        CommaOp comma => comma.Items.Any(RequiresIntrinsicDiscard),
        CommaSeq comma => comma.Items.Any(RequiresIntrinsicDiscard),
        _ => false,
    };

    private string IntrinsicCall(Call call, FunctionOverrideIntrinsic operation, bool discard = false)
    {
        if (call.ParamTypes is not { } parameters || parameters.Count != call.Args.Count)
            throw new CompileException("intrinsic call requires its original fixed C parameter signature: " + call.Callee);
        // The replaced C wrapper used to perform these conversions. Preserve
        // them at the direct BCL boundary, including implicit widening: otherwise
        // overload resolution could silently choose (for example) uint clz for
        // a C function whose actual formal parameter is unsigned 64-bit.
        var arguments = call.Args.Select((argument, index) =>
            CoercedArg(argument, parameters[index], bindRuntimeOverload: true)).ToArray();
        return discard ? operation.RenderDiscard(arguments) : operation.RenderCall(arguments);
    }

    private string CallText(Call c)
    {
        var diagnostic = c.CalleeSym?.CallDiagnostic;
        if (diagnostic is { Error: true } && _deferCallErrors)
            return Compiler.DeferredGnuError(diagnostic.Format(c)) + CallTextCore(c);
        diagnostic?.Report(c);
        return CallTextCore(c);
    }

    private string CallTextCore(Call c)
    {
        if ((c.SemanticTarget ?? c.CalleeSym?.IntrinsicOverride) is { } replacement)
        {
            if (replacement.Kind == "zigHostExtern") return ZigHostExternCall(c, replacement.Value);
            if (replacement.Kind == "managedMethod")
            {
                if (replacement.PassInstance && !_instanceMethods)
                    throw new CompileException("passInstance requires --instance-methods");
                if (_instanceMethods && !replacement.PassInstance && HasInstanceCallbackBoundary(c))
                    throw new CompileException("managed callback boundary requires explicit passInstance: " + replacement.Value);
                return replacement.Value + "(" + (replacement.PassInstance ? "this" + (c.Args.Count == 0 ? "" : ", ") : "")
                    + string.Join(", ", c.Args.Select(Expr)) + ")";
            }
            if (replacement.Kind == "intrinsic" && FunctionOverrideIntrinsic.Find(replacement.Value) is { } operation)
                return IntrinsicCall(c, operation);
            throw new CompileException("unsupported semantic function target: " + replacement);
        }
        if (LowerGnuIntrinsicCall(c) is { } intrinsic) { return intrinsic; }
        if (LowerAtomicCall(c) is { } atomic) { return atomic; }
        if (LowerVaCall(c) is { } va) { return va; }
        // Coerce each argument to its parameter type (C's implicit conversion at
        // a call C# requires explicit) when the callee's signature is known; the
        // known variadic tail (index ≥ fixed-param count) receives C's default
        // argument promotions. Signature-free backend helpers preserve their
        // operand widths, which can select arithmetic overload semantics.
        var a = new List<string>(c.Args.Count);
        for (var i = 0; i < c.Args.Count; i++)
        {
            // Zig void carries no runtime argument. LowerCoercedArgs rejects effects in this slot.
            if (c.ParamTypes is { } voidParams && i < voidParams.Count
                && voidParams[i].Unqualified is CType.VoidType) continue;
            // A known parameter coerces the arg to its type; a variadic-tail or
            // unknown-signature arg takes C's default argument promotions — notably
            // an enum decays to its underlying int (C# has no enum→int for `.Arg`).
            a.Add(AllocationSizeArgument(c, i) ?? (c.ParamTypes is { } pts && i < pts.Count
                ? CoercedArg(c.Args[i], pts[i], bindRuntimeOverload: c.CalleeSym is { FromSystemHeader: true })
                // VaArg stores pointer bits via its void* conversion. A bare
                // function address first needs its delegate* signature; an
                // existing callback pointer uses the same representation.
                : c.ParamTypes is not null && c.Args[i].Type.Unqualified is CType.Func
                    ? $"(void*)(({Cs(c.Args[i].Type)})({Expr(c.Args[i])}))"
                : c.ParamTypes is not null && c.Args[i].Type.Unqualified is CType.Named { IsExternal: false }
                    ? $"VaArg.FromAggregate({Expr(c.Args[i])})"
                : c.ParamTypes is not null ? DefaultPromotedArgument(c.Args[i])
                : Sub(DecayEnum(c.Args[i]), PAssign)));
        }
        bool runtimeFormatCall = c.CalleeSym is null or { FromSystemHeader: true }
            || !_ramData && !_definedFunctionNames.Contains(c.CalleeSym.TargetName);
        if (runtimeFormatCall && (IsPrintfFamily(c.Callee) || IsScanfFamily(c.Callee)))
        {
            // Format-family fluent lowering — matches the runtime contract:
            // printf(fmt).Arg(x).Arg(y).Done()  /  fprintf(stream, fmt)…  /
            // sscanf(src, fmt).Read(p).Read(q).Done()  etc.
            var (fixedCount, head) = c.Callee switch
            {
                "printf" => (1, $"printf({Arg(a, 0)})"),
                "fprintf" => (2, $"fprintf({Arg(a, 0)}, {Arg(a, 1)})"),
                "sprintf" => (2, $"sprintf({Arg(a, 0)}, {Arg(a, 1)})"),
                "snprintf" => (3, $"snprintf({Arg(a, 0)}, {Arg(a, 1)}, {Arg(a, 2)})"),
                "scanf" => (1, $"scanf({Arg(a, 0)})"),
                "fscanf" => (2, $"fscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                "sscanf" => (2, $"sscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                // Wide formatted I/O — the same fluent lowering; the runtime
                // transcodes the wide format to UTF-8 and reuses the byte
                // PrintfBuilder/ScanfReader (a wide %s/%c arg is a char*).
                "wprintf" => (1, $"wprintf({Arg(a, 0)})"),
                "fwprintf" => (2, $"fwprintf({Arg(a, 0)}, {Arg(a, 1)})"),
                "swprintf" => (3, $"swprintf({Arg(a, 0)}, {Arg(a, 1)}, {Arg(a, 2)})"),
                "wscanf" => (1, $"wscanf({Arg(a, 0)})"),
                "fwscanf" => (2, $"fwscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                "swscanf" => (2, $"swscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                _ => (a.Count, $"{c.Callee}({string.Join(", ", a)})"),
            };
            var chain = IsScanfFamily(c.Callee) ? ".Read(" : ".Arg(";
            var sb = new StringBuilder(head);
            for (var i = fixedCount; i < a.Count; i++) { sb.Append(chain).Append(a[i]).Append(')'); }
            sb.Append(".Done()");
            return sb.ToString();
        }
        // Emit the resolved symbol's TargetName when known — identical to
        // Id(Callee) for every normal function (the C# legalizer's Escape IS
        // EmitHelpers.Id), differing only for a static renamed out of the way of a
        // same-named external (BuildFuncDef). Falls back to the escaped raw name
        // for libc builtins / fn-ptr-variable / unresolved callees.
        var target = c.CalleeSym != null ? FunctionName(c.CalleeSym) : DotCC.EmitHelpers.Id(c.Callee);
        var context = _instanceMethods && HasInstanceCallbackBoundary(c)
            ? InstanceReferences.CallbackContext + (c.CalleeSym?.TargetName ?? DotCC.EmitHelpers.Id(c.Callee)) + " " : "";
        var invocation = $"{target}({context}{string.Join(", ", a)})";
        if (c.Callee == "ZigMem.OptionalPayload" && c.Args.Count == 1
            && c.Args[0].Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Optional { Inner.Unqualified: CType.Array } })
            return $"({a[0]})->Value";
        if (c.Callee == "ZigMem.OptionalPayload" && c.Args.Count == 1
            && c.Args[0].Type.Unqualified is CType.Pointer { Pointee: var niche }
            && (IsVoidOptional(niche) || niche.Unqualified is CType.Optional { Inner.Unqualified: CType.ErrorSetType }))
            return $"(({Cs(c.Type)})({Cs(niche)}.PayloadAddress({a[0]})))";
        if (c.Callee == "ZigMem.OptionalPayload" && c.Args.Count == 1
            && c.Args[0].Type.Unqualified is CType.Pointer { Pointee: var optional } && IsAlignedOptional(optional))
            return $"{Cs(optional)}.PayloadAddress({a[0]})";
        if (c.Callee == "ZigMem.OptionalPayload"
            && c.Args[0].Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Optional { Inner.Unqualified: CType.Pointer } })
            return $"(({Cs(c.Type)})({invocation}))";
        // Runtime services use void* for C-owned aggregate records whose emitted
        // struct type is defined by the header (e.g. protoent and dirent).
        // Preserve the C declaration's result type at the managed call boundary.
        // An extra cast is also valid for services returning the exact same T*.
        if (c.CalleeSym is { FromSystemHeader: true }
            && c.Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Named })
            return $"(({Cs(c.Type)})({invocation}))";
        return invocation;
    }

    /// <summary>The libc names the C# backend lowers to the fluent
    /// <c>printf(fmt).Arg(x).Done()</c> form (variadic format functions) — narrow
    /// plus the wide <c>w*printf</c> family (same lowering; the wide format is
    /// transcoded to UTF-8 at runtime).</summary>
    private static bool IsPrintfFamily(string callee) =>
        callee is "printf" or "fprintf" or "sprintf" or "snprintf"
               or "wprintf" or "fwprintf" or "swprintf";

    /// <summary>The scanf side of the same lowering — fluent
    /// <c>.Read(ptr)</c> chain into <c>ScanfReader</c> — narrow plus the wide
    /// <c>w*scanf</c> family.</summary>
    private static bool IsScanfFamily(string callee) =>
        callee is "scanf" or "fscanf" or "sscanf"
               or "wscanf" or "fwscanf" or "swscanf";

    private static string Arg(List<string> a, int i) => i < a.Count ? a[i] : "";

    /// <summary>The C precedence of a binary operator (see the P* constants).</summary>
    private static int Prec(BinOp op) => op switch
    {
        BinOp.Mul or BinOp.Div or BinOp.Mod => PMul,
        BinOp.Add or BinOp.Sub => PAdd,
        BinOp.Shl or BinOp.Shr => PShift,
        BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge => PRel,
        BinOp.Eq or BinOp.Ne => PEq,
        BinOp.BitAnd => PBitAnd,
        BinOp.BitXor => PBitXor,
        BinOp.BitOr => PBitOr,
        BinOp.LogAnd => PLogAnd,
        BinOp.LogOr => PLogOr,
        _ => PPrimary,
    };

    private static string BinSym(BinOp op) => op switch
    {
        BinOp.Add => "+", BinOp.Sub => "-", BinOp.Mul => "*", BinOp.Div => "/", BinOp.Mod => "%",
        BinOp.Shl => "<<", BinOp.Shr => ">>", BinOp.BitAnd => "&", BinOp.BitOr => "|", BinOp.BitXor => "^",
        BinOp.Lt => "<", BinOp.Gt => ">", BinOp.Le => "<=", BinOp.Ge => ">=", BinOp.Eq => "==", BinOp.Ne => "!=",
        BinOp.LogAnd => "&&", BinOp.LogOr => "||",
        _ => throw new IrUnsupportedException("binop " + op),
    };

    /// <summary>The C# <c>sizeof</c> text for a type, recursing through array
    /// dimensions (<c>int[2][3]</c> → <c>(2 * (3 * sizeof(int)))</c>). A struct
    /// element bottoms out at C#'s <c>sizeof(T)</c> so the real aligned layout is
    /// used; a scalar/pointer likewise.</summary>
    private string SizeofText(CType t)
    {
        if (t.IsZigZeroInteger) return "0";
        if (t.Unqualified is CType.Array { Count: not null } a) return $"({a.StorageCount} * {SizeofText(a.Element)})";
        if (t.Unqualified is CType.Optional)
        {
            // Runtime sizeof and folded allocation bounds must admit the same
            // payloads. In particular, CLR empty structs cannot stand for a
            // zero-sized Zig optional payload, and Nullable<T?> is invalid.
            try { _ = _offsetModel.Type(IrBuilder.LayoutType(t)); }
            catch (DotCC.Layout.OffsetLayoutException error)
            { throw new IrUnsupportedException("layout of '" + t.Describe() + "': " + error.Message); }
        }
        return IsZeroSizedAggregate(t) ? "0" : $"sizeof({Cs(t)})";
    }

    // Naming a local, global or one of its direct fields has no address
    // computation to evaluate. Pointer-based places may read volatile pointers.
    private static bool IsDirectObjectPlace(CExpr place) => place switch
    {
        VarRef => true,
        Member { Arrow: false } member => IsDirectObjectPlace(member.Base),
        Paren parenthesized => IsDirectObjectPlace(parenthesized.Inner),
        _ => false,
    };

    private bool IsZeroSizedAggregate(CType type) => type.Unqualified is CType.Named named
        && _offsetDocument.Aggregates.ContainsKey(named.Name) && _offsetModel.Aggregate(named.Name).Size == 0;

    // A source-RAM pointer may be a guest virtual address. Computing a C
    // subobject address must not issue the CLR's implicit ldflda null probe.
    private bool TryPointerMemberAddress(Member member, string resultType, out string address)
    {
        address = "";
        long offset = 0;
        while (true)
        {
            var aggregate = member.Arrow && member.Base.Type.Unqualified is CType.Pointer pointer
                ? pointer.Pointee.Unqualified : member.Base.Type.Unqualified;
            if (aggregate is not CType.Named named || !_offsetDocument.Aggregates.ContainsKey(named.Name)
                || !_offsetModel.Aggregate(named.Name).Offsets.TryGetValue(member.Field, out int fieldOffset))
                return false;
            offset += fieldOffset;
            if (member.Arrow)
            {
                address = $"(({resultType})((byte*)({Expr(member.Base)}) + {offset}))";
                return true;
            }
            CExpr root = member.Base;
            while (root is Paren paren) root = paren.Inner;
            if (root is not Member parent) return false;
            member = parent;
        }
    }

    private string ZeroSizedMemberAddress(Member member)
    {
        var aggregate = member.Arrow ? ((CType.Pointer)member.Base.Type.Unqualified).Pointee : member.Base.Type;
        var offset = Expr(new OffsetOf(aggregate, new[] { member.Field }, member.Type) { Type = CType.SizeT });
        var address = member.Arrow ? Expr(member.Base)
            : Expr(new Unary(UnOp.AddrOf, member.Base) { Type = new CType.Pointer(member.Base.Type) });
        return $"(({Cs(member.Type)}*)((byte*)({address}) + {offset}))";
    }

    /// <summary>The number of flat (innermost-scalar) elements an array type holds —
    /// the stride, in elements, of one row when a multi-dim array is flattened.</summary>
    private static int FlatCount(CType t) => t.Unqualified is CType.Array a
        ? a.RuntimeCount is not null ? throw new IrUnsupportedException("pointer arithmetic over a runtime-sized array object")
            : a.StorageCount * FlatCount(a.Element) : 1;

    private static string Pad(int ind) => new string(' ', ind * 4);
}
