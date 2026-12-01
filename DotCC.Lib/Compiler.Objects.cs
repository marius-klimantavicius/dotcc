#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>Separate compilation (--emit=obj + link): object-fragment serialization
/// and the .cs-object linker. One concern of <see cref="Compiler"/> — entry points
/// live in the main file.</summary>
public static partial class Compiler
{
    // ---- separate compilation (`--emit=obj` + link) -------------------------
    // dotcc normally whole-program-compiles all TUs in one pass. To slot into a
    // build system (CMake/make) that compiles each `.c` to an object then links,
    // we split: `EmitObject` emits one TU's C# fragment (the LTO-style
    // intermediate), `LinkObjects` merges fragments — deduping shared types —
    // and wraps them in the shell + runtime exactly as whole-program emit does.

    // Marker lines delimiting a `.cs` object fragment. Comment-prefixed so a
    // fragment is still (almost) valid C#, and so the markers can't collide with
    // real emitted code.
    private const string FragMain   = "//!!dotcc-obj main:";
    private const string FragMainVoid = "//!!dotcc-obj main-void:"; // 1 when main returns void
    private const string FragMainErr = "//!!dotcc-obj main-err:";   // v|i when main returns `!void`|`!<int>`
    private const string FragAggregate = "//!!dotcc-obj aggregate:";
    private const string RequestedAddresses = "//!!dotcc-obj requested-function-addresses:";
    private const string FragType   = "//!!dotcc-obj type:";
    private const string NamespaceNeutral = "//!!dotcc-obj namespace-neutral:1";
    private const string FragFunction = "//!!dotcc-obj function:";
    private const string FragGlobal = "//!!dotcc-obj global:";
    private const string FragSect   = "//!!dotcc-obj section:";
    private const string GlobalLayout = "//!!dotcc-obj globals-layout:2";
    // Import mode in separate compilation: `-l` is known only at LINK time, so each
    // fragment serializes its import CANDIDATES (proto-only, called, non-system,
    // non-variadic — `import:<name> <cs-fn-ptr-type>`) and the names it DEFINES
    // (`def:<name>`, functions + globals). The link step keeps a candidate iff no
    // fragment defines it, then binds the survivors GOT-style (see LinkObjects).
    private const string FragImport = "//!!dotcc-obj import:"; // import:<name> <delegate* unmanaged[Cdecl]<…>>
    private const string FragDef    = "//!!dotcc-obj def:";    // def:<name> (this TU defines it)

    // The uniform "magic" first line every dotcc-generated `.cs` carries, so any
    // file can be classified at a glance:
    //   //!dotcc program <v>   — a complete program (file/csproj/build/-shared)
    //   //!dotcc object  <v>   — a per-TU object fragment (--emit=obj), for linking
    // (A file-based program's `#:property` directives precede it; otherwise it's
    // line 1.) Scan the first few lines for these.
    private const string MagicObject = "//!dotcc object";

    private static string ReadObjectText(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private static string ReadObjectBody(string path)
    {
        var body = new StringBuilder();
        foreach (var line in File.ReadLines(path))
        {
            // These records were consumed by the cross-object identity plan.
            // They can be substantially larger than the C# they describe.
            if (line.StartsWith("//!!dotcc-obj aggregate-", StringComparison.Ordinal)
                || line.StartsWith("//!!dotcc-obj managed-boundary-", StringComparison.Ordinal)) continue;
            body.Append(line).Append('\n');
        }
        return body.ToString();
    }

    private static string RetainLinkMetadata(string fragment)
    {
        var metadata = new StringBuilder();
        foreach (var line in fragment.AsSpan().EnumerateLines())
        {
            if (line.SequenceEqual("//!!dotcc-obj source-language:zig")
                || line.StartsWith(FragDef, StringComparison.Ordinal)
                || line.StartsWith(FragImport, StringComparison.Ordinal)
                || line.StartsWith(FragWeakData, StringComparison.Ordinal)
                || line.StartsWith(FragWeakFunction, StringComparison.Ordinal)
                || line.StartsWith(FragWeakReference, StringComparison.Ordinal)
                || line.StartsWith(FragFunction, StringComparison.Ordinal)
                || line.StartsWith(FragGlobalDefinition, StringComparison.Ordinal)
                || line.StartsWith("//!!dotcc-obj function-address:", StringComparison.Ordinal)
                || line.StartsWith(ManagedBoundaryContracts.SourceProfilePrefix, StringComparison.Ordinal)
                || line.StartsWith(SourceIdentityPrefix, StringComparison.Ordinal)
                || line.StartsWith(LogicalUnitPrefix, StringComparison.Ordinal)
                || line.StartsWith(SourceAbiForeignMetadata.ModelPrefix, StringComparison.Ordinal)
                || line.StartsWith(SourceAbiForeignMetadata.VersionPrefix, StringComparison.Ordinal)
                || line.StartsWith(SourceAbiForeignMetadata.RestrictionPrefix, StringComparison.Ordinal)
                || line.StartsWith(AnonymousTypedefNames.MetadataPrefix, StringComparison.Ordinal)
                || line.StartsWith(SectionPlacementPrefix, StringComparison.Ordinal)
                || line.StartsWith(RamDataPrefix, StringComparison.Ordinal))
                metadata.Append(line).Append('\n');
        }
        return metadata.ToString();
    }

    /// <summary>Emit a single translation unit as a `.cs` object fragment.
    /// AggregateData is applied here while typed initializers and layouts are available;
    /// link the resulting objects with AggregateData left false.</summary>
    public static string EmitObject(
        string inputPath,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? defines = null,
        CDialect? dialect = null,
        WarningFlags warnings = WarningFlags.Default, CPreprocessingOptions? preprocessing = null, CSharpOutputOptions? outputOptions = null, ZigCompilationOptions? zigOptions = null, string? sourceRoot = null)
        => EmitCSharp(new[] { inputPath }, includeDirs, defines,
                      emit: EmitMode.Object, dialect: dialect, warnings: warnings, preprocessing: preprocessing, outputOptions: outputOptions, zigOptions: zigOptions, sourceRoot: sourceRoot);

    private static string SerializeFragment(
        string functions, IReadOnlyDictionary<string, string> typeDecls, string aliases, IReadOnlyList<Backends.CSharpGlobalSource> globals, int mainArity,
        IReadOnlyList<(string Name, string FieldType)> importSpecs, IEnumerable<string> defNames, bool mainReturnsVoid = false,
        bool mainReturnsErrUnion = false, bool mainErrPayloadIsVoid = false, IReadOnlyList<CSharpFunctionSource>? functionSources = null, string overrideProfile = "none", bool usesZig = false, IReadOnlyDictionary<string, ObjectAggregateMetadata>? aggregateMetadata = null, IReadOnlyList<AggregateIdentity>? aggregateIdentities = null, IReadOnlyDictionary<string, string>? anonymousTypedefs = null, IReadOnlyDictionary<string, InlineFunctionMetadata>? inlineMetadata = null, IEnumerable<string>? globalNames = null, IEnumerable<string>? usedFunctionAddresses = null, IEnumerable<FunctionOverrideMetadata>? functionOverrides = null, IReadOnlyList<ExternalTypeOverride>? externalTypes = null, bool instanceMethods = false, IEnumerable<string>? weakFunctions = null, IEnumerable<string>? weakReferences = null, string? sourceAbiForeignProof = null, bool managedBoundarySourceTypes = false, IReadOnlyList<string>? logicalUnits = null,
        IReadOnlyDictionary<string, Backends.CSharpSectionStorage>? externalSectionStorage = null,
        IEnumerable<string>? weakData = null, IEnumerable<string>? requestedFunctionAddresses = null)
    {
        var sb = new StringBuilder();
        sb.Append(MagicObject).Append(" 2 — link with `dotcc <objs> -o <out>`.\n");
        if (logicalUnits != null) sb.Append(SerializeSourceIdentity(logicalUnits));
        if (anonymousTypedefs != null) sb.Append(AnonymousTypedefNames.Serialize(anonymousTypedefs));
        if (aggregateIdentities != null) sb.Append(AggregateIdentities.Serialize(aggregateIdentities));
        sb.Append("//!!dotcc-obj calling-convention:").Append(instanceMethods ? "instance-v1" : "static-v1").Append('\n');
        sb.Append("//!!dotcc-obj source-language:").Append(usesZig ? "zig" : "c").Append('\n');
        if (usesZig) sb.Append(ManagedBoundaryContracts.SourceProfilePrefix).Append(managedBoundarySourceTypes ? "source" : "curated").Append('\n');
        sb.Append("//!!dotcc-obj override-profile:").Append(overrideProfile).Append('\n');
        sb.Append(sourceAbiForeignProof);
        sb.Append(SerializeFunctionOverrides(functionOverrides));
        sb.Append(SerializeExternalTypes(externalTypes));
        sb.Append(EnumConstantsVersion).Append('\n');
        sb.Append(InlineFunctionMetadata.Version).Append('\n');
        if (weakReferences != null)
            foreach (var name in weakReferences) sb.Append(FragWeakReference).Append(name).Append('\n');
        if (weakFunctions != null)
            foreach (var name in weakFunctions) sb.Append(FragWeakFunction).Append(name).Append('\n');
        if (inlineMetadata != null)
            foreach (var (name, metadata) in inlineMetadata) sb.Append(metadata.Serialize(name)).Append('\n');
        sb.Append(RequestedAddresses).AppendJoin(',', requestedFunctionAddresses ?? []).Append('\n');
        if (usedFunctionAddresses != null)
            foreach (var name in usedFunctionAddresses) sb.Append("//!!dotcc-obj function-address:").Append(name).Append('\n');
        if (globalNames != null)
            foreach (var name in globalNames) sb.Append(FragGlobalDefinition).Append(name).Append('\n');
        if (weakData != null)
            foreach (var name in weakData) sb.Append(FragWeakData).Append(name).Append('\n');
        sb.Append(NamespaceNeutral).Append('\n');
        sb.Append("//!!dotcc-obj literal-pool:2\n");
        sb.Append(GlobalLayout).Append('\n');
        sb.Append(FragMain).Append(mainArity).Append('\n');
        if (mainReturnsVoid) { sb.Append(FragMainVoid).Append("1").Append('\n'); }
        if (mainReturnsErrUnion) { sb.Append(FragMainErr).Append(mainErrPayloadIsVoid ? "v" : "i").Append('\n'); }
        // Import candidates + defined names, for the link step's resolution. Names
        // have no spaces (C identifiers), so the type — which does (`delegate*
        // unmanaged[Cdecl]<int, int>`) — is everything after the first space.
        foreach (var (name, ft) in importSpecs) { sb.Append(FragImport).Append(name).Append(' ').Append(ft).Append('\n'); }
        foreach (var d in defNames) { sb.Append(FragDef).Append(d).Append('\n'); }
        sb.Append(ZigStorageObjectMetadata.Serialize(aggregateMetadata));
        if (aggregateMetadata != null)
            foreach (var (name, metadata) in aggregateMetadata)
                sb.Append(FragAggregate).Append(name).Append(' ')
                    .Append(metadata.IsIncomplete ? '1' : '0').Append(' ')
                    .Append(metadata.IsUnion ? '1' : '0').Append(' ').Append(metadata.Signature).Append('\n');
        // Types are tagged by name so the link step can union them across TUs.
        foreach (var (name, text) in typeDecls)
        {
            sb.Append(FragType).Append(name).Append('\n').Append(text);
        }
        if (externalSectionStorage is { Count: > 0 })
        {
            sb.Append(FragSect).Append("extern-section-storage\n");
            foreach (var (name, placement) in externalSectionStorage)
                sb.Append(name).Append(placement.Array ? " array " : " scalar ").Append(placement.Type).Append('\n');
        }
        sb.Append(FragSect).Append("aliases\n").Append(aliases);
        foreach (var global in globals)
        {
            sb.Append(FragGlobal).Append(global.Name).Append('\n');
            sb.Append(FragSect).Append("global-field\n").Append(global.Field);
            sb.Append(FragSect).Append("global-initializer\n").Append(global.Initializer);
            sb.Append(FragSect).Append("global-thread-field\n").Append(global.ThreadField);
            sb.Append(FragSect).Append("global-static\n").Append(global.StaticMembers);
            if (global.SectionStorage is { } storage)
                sb.Append(FragSect).Append("global-section-storage\n")
                    .Append(storage.Array ? "array " : "scalar ").Append(storage.Type).Append('\n');
        }
        sb.Append(FragSect).Append("functions\n");
        if (functionSources == null) sb.Append(functions);
        else foreach (var part in functionSources)
            sb.Append(FragFunction).Append(part.Name).Append('\n').Append(part.Text).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Link `.cs` object fragments (from <see cref="EmitObject"/>) into one
    /// program: concatenate functions, union types/aliases/globals (deduping a
    /// shared header's declarations), then wrap in the shell + runtime.
    /// AggregateData must be selected when emitting source/objects, not at link time.
    /// </summary>
    public static string LinkObjects(
        IReadOnlyList<string> objectPaths, EmitMode emit = EmitMode.File, bool debugHeap = false,
        ImportOptions? imports = null, string? className = null, string? namespaceName = null, TextWriter? overrideReport = null, CSharpOutputOptions? outputOptions = null)
        => LinkObjectFiles(objectPaths, emit, debugHeap, imports, className, namespaceName: namespaceName, overrideReport: overrideReport, outputOptions: outputOptions).Values.Single();

    /// <summary>Link objects into named C# project files. Older objects must be regenerated to split functions.</summary>
    public static IReadOnlyDictionary<string, string> LinkObjectFiles(
        IReadOnlyList<string> objectPaths, EmitMode emit = EmitMode.File, bool debugHeap = false,
        ImportOptions? imports = null, string? className = null, SourceSplit split = SourceSplit.None, int splitSize = 262144, string? namespaceName = null, TextWriter? overrideReport = null, CSharpOutputOptions? outputOptions = null)
    {
        if (outputOptions?.AggregateData == true)
            throw new CompileException("--aggregate-data requires source emission; set AggregateData at EmitObject and rebuild objects, then link without --aggregate-data");
        ValidateOutputOptions(outputOptions, emit);
        var managedSymbols = ReadManagedSymbols(outputOptions);
        bool nested = outputOptions?.NestTypes == true;
        bool? usesZig = false;
        namespaceName = ResolveNamespace(namespaceName, emit);
        ValidateSourceSplit(split, splitSize, emit);
        var libraryClass = ResolveLibraryClassName(className, emit);
        var libraryMode = emit is EmitMode.SharedLib or EmitMode.ManagedLib;
        if (emit == EmitMode.ManagedLib && imports is { HasAny: true })
            throw new CompileException("managed-library output does not support native import or archive bindings");
        var anonymousTypedefs = new Dictionary<string, string>(StringComparer.Ordinal);
        var typeByName = new Dictionary<string, string>(StringComparer.Ordinal);
        var typeOrder = new List<string>();
        var aggregateByName = new Dictionary<string, ObjectAggregateMetadata>(StringComparer.Ordinal);
        var typeOrigins = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliasLines = new List<string>();
        var aliasSeen = new HashSet<string>(StringComparer.Ordinal);
        var globals = new List<Backends.CSharpGlobalSource>();
        var globalByName = new Dictionary<string, Backends.CSharpGlobalSource>(StringComparer.Ordinal);
        var externalSectionStorage = new Dictionary<string, Backends.CSharpSectionStorage>(StringComparer.Ordinal);
        var functions = new StringBuilder();
        var functionSources = new List<CSharpFunctionSource>();
        var functionOrigins = new Dictionary<string, string>(StringComparer.Ordinal);
        var functionContracts = new Dictionary<string, (FunctionOverrideMetadata Contract, string Path)>(StringComparer.Ordinal);
        var externalTypeContracts = new Dictionary<string, ExternalTypeLayout?>(StringComparer.Ordinal);
        var inlineMetadata = new Dictionary<string, InlineFunctionMetadata>(StringComparer.Ordinal);
        var usedFunctionAddresses = new HashSet<string>(StringComparer.Ordinal);
        var requestedAddresses = new HashSet<string>(StringComparer.Ordinal);
        var globalNames = new HashSet<string>(StringComparer.Ordinal);
        bool missingBoundaries = false;
        bool missingEnumMetadata = false;
        var mainArity = -1;
        var mainReturnsVoid = false;
        var mainReturnsErrUnion = false;
        var mainErrPayloadIsVoid = false;
        // Import resolution across fragments: a candidate name → its fn-ptr type, and
        // every name some fragment DEFINES. A candidate survives iff no fragment defines it.
        var importSpecs = new Dictionary<string, string>(StringComparer.Ordinal);
        var definedNames = new HashSet<string>(StringComparer.Ordinal);
        bool needsFunctionBoundaries = UsesInlineOptions(outputOptions);

        bool streamBodies = outputOptions?.SectionLayout is not null;
        if (outputOptions?.RuntimeGnuGuards == true && (!streamBodies || emit != EmitMode.ManagedLib))
            throw new CompileException("--runtime-gnu-guards requires a managed section-layout link");
        bool pruneLocalBodies = streamBodies && outputOptions is { DeduplicateInline: false, DeduplicateStatic: false }
            && (outputOptions.PruneUnusedInline || outputOptions.PruneUnusedStatic)
            && outputOptions.ExportInline is not { Count: > 0 };
        var aggregatePool = streamBodies ? new AggregateIdentities.ReadPool() : null;
        var objectTexts = new string[objectPaths.Count];
        var identityGraphs = new IReadOnlyList<AggregateIdentity>?[objectPaths.Count];
        void ReadMetadata(int index)
        {
            // The RAM layout can contain hundreds of substantial C units.
            // Keep the cross-object metadata and load each body again only
            // when it is being relocated.
            string text = ReadObjectText(objectPaths[index]);
            var lines = text.Split('\n');
            InlineFunctionMetadata.ValidateVersion(lines);
            var graph = AggregateIdentities.Read(text, lines, aggregatePool);
            graph = ZigStorageObjectMetadata.Attach(text, lines, graph);
            identityGraphs[index] = ManagedBoundaryContracts.Attach(lines, graph, aggregatePool);
            objectTexts[index] = streamBodies ? RetainLinkMetadata(text) : text;
        }
        if (streamBodies && Environment.ProcessorCount > 1)
        {
            try
            {
                var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 6) };
                System.Threading.Tasks.Parallel.For(0, objectPaths.Count, options, ReadMetadata);
            }
            catch (AggregateException error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
            }
        }
        else
        {
            for (int index = 0; index < objectPaths.Count; index++) ReadMetadata(index);
        }
        var discardedWeakData = ResolveWeakObjectSymbols(objectTexts, objectPaths, FragWeakData, FragGlobalDefinition, "data");
        var image = ReadSectionImage(objectTexts, objectPaths, outputOptions?.SectionLayout, discardedWeakData);
        var logicalObjectOrigins = ValidateObjectSourceIdentities(objectTexts, objectPaths);
        var foreignAbiProofs = objectTexts.Select((text, index) => SourceAbiForeignMetadata.Read(text, objectPaths[index])).ToArray();
        var managedBridges = ManagedBoundaryContracts.Prepare(objectTexts, objectPaths, identityGraphs,
            emit, outputOptions?.InstanceMethods == true);
        string objectCount = objectPaths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CPreprocessingOptions.WriteEvent(overrideReport, "object-contracts", ("count", objectCount));
        var variantNames = AggregateIdentities.Plan(objectPaths.Select((path, index) =>
            (logicalObjectOrigins[index] ?? path, identityGraphs[index])).ToArray());
        CPreprocessingOptions.WriteEvent(overrideReport, "object-relocation", ("count", objectCount));
        if (streamBodies)
        {
            // The relocation stage uses the validated identities and names.
            // Linkage and declaration contracts are no longer needed after Plan.
            for (int index = 0; index < identityGraphs.Length; index++)
                if (identityGraphs[index] is AggregateIdentitySet set) identityGraphs[index] = set.Nodes;
            aggregatePool = null;
        }
        var discardedWeakFunctions = ResolveWeakObjectSymbols(objectTexts, objectPaths,
            FragWeakFunction, FragFunction, "function", FragWeakReference);
        if (streamBodies && imports is not { HasAny: true })
        {
            // Native import validation is the last consumer of the symbol
            // metadata. For managed-only links, retain just the original
            // typedef aliases used by the final collision checks.
            for (int index = 0; index < objectTexts.Length; index++)
            {
                var aliases = new StringBuilder();
                foreach (var line in objectTexts[index].AsSpan().EnumerateLines())
                    if (line.StartsWith(AnonymousTypedefNames.MetadataPrefix, StringComparison.Ordinal))
                        aliases.Append(line).Append('\n');
                objectTexts[index] = aliases.ToString();
            }
        }
        string RelocateObject(int index)
        {
            var fragment = streamBodies ? ReadObjectBody(objectPaths[index]) : objectTexts[index];
            if (pruneLocalBodies) fragment = PruneFileLocalFunctions(fragment, outputOptions!.PruneUnusedStatic);
            var text = identityGraphs[index] is { } graph
                ? AggregateIdentities.Relocate(fragment, graph, variantNames[index])
                : fragment;
            return managedBridges.Renames[index].Count == 0 ? text : AnonymousTypedefNames.Rewrite(text, managedBridges.Renames[index]);
        }
        // Relocation is independent per source, while symbol selection and
        // initialization must retain the archive order. Keep only a few bodies
        // in flight for an image larger than available memory.
        int prefetch = streamBodies ? Math.Min(Math.Min(Environment.ProcessorCount, 4), objectPaths.Count) : 0;
        if (prefetch == 1) prefetch = 0;
        var pendingBodies = new System.Threading.Tasks.Task<string>[prefetch];
        System.Threading.Tasks.Task<string> Load(int index) => System.Threading.Tasks.Task.Run(() => RelocateObject(index));
        for (int index = 0; index < pendingBodies.Length; index++) pendingBodies[index] = Load(index);
        for (int objectIndex = 0; objectIndex < objectPaths.Count; objectIndex++)
        {
            var path = objectPaths[objectIndex];
            string text;
            if (prefetch == 0) text = RelocateObject(objectIndex);
            else
            {
                int slot = objectIndex % prefetch;
                text = pendingBodies[slot].GetAwaiter().GetResult();
                int next = objectIndex + prefetch;
                pendingBodies[slot] = next < objectPaths.Count ? Load(next) : null!;
            }
            var lines = text.Split('\n');
            ValidateInstanceObject(text, path, outputOptions?.InstanceMethods == true);
            AnonymousTypedefNames.Read(text, anonymousTypedefs);
            if (lines.Contains("//!!dotcc-obj source-language:zig", StringComparer.Ordinal)) usesZig = true;
            else if (usesZig != true && !lines.Contains("//!!dotcc-obj source-language:c", StringComparer.Ordinal)) usesZig = null;
            if (!text.Contains(MagicObject, StringComparison.Ordinal))
            {
                throw new CompileException(
                    $"'{Path.GetFileName(path)}' is not a dotcc object — no '{MagicObject}' marker. " +
                    "Link expects `--emit=obj` fragments, not a program or hand-written .cs.");
            }
            if ((namespaceName != null || nested) && !lines.Contains(NamespaceNeutral, StringComparer.Ordinal))
                throw new CompileException("Object is not namespace-neutral; regenerate objects before using --namespace");
            if (!lines.Contains("//!!dotcc-obj literal-pool:2", StringComparer.Ordinal))
                throw new CompileException("Object lacks relocatable literal storage; regenerate objects before linking");
            if (!lines.Contains(GlobalLayout, StringComparer.Ordinal))
                throw new CompileException("Object lacks fixed-address globals metadata; regenerate objects before linking");
            var profileLine = lines.FirstOrDefault(l => l.StartsWith("//!!dotcc-obj override-profile:", StringComparison.Ordinal));
            var replacedFunctions = MergeFunctionOverrides(text, path, functionContracts);
            MergeExternalTypes(text, path, externalTypeContracts);
            CPreprocessingOptions.WriteEvent(overrideReport, "object-profile", ("path", path),
                ("profile", profileLine?["//!!dotcc-obj override-profile:".Length..] ?? "unknown (older object)"));
            var objectAggregates = new Dictionary<string, ObjectAggregateMetadata>(StringComparer.Ordinal);
            foreach (var metadataLine in lines.Where(l => l.StartsWith(FragAggregate, StringComparison.Ordinal)))
            {
                var fields = metadataLine[FragAggregate.Length..].Split(' ');
                if (fields.Length != 4 || fields[1] is not ("0" or "1") || fields[2] is not ("0" or "1")
                    || fields[3].Length != 64 || !fields[3].All(Uri.IsHexDigit))
                    throw new CompileException("invalid aggregate metadata in object '" + path + "'");
                if (!objectAggregates.TryAdd(fields[0], new(fields[1] == "1", fields[2] == "1", fields[3])))
                    throw new CompileException("duplicate aggregate metadata for '" + fields[0] + "' in object '" + path + "'");
            }
            if (text.Contains(FragWeakFunction, StringComparison.Ordinal) && !text.Contains(FragFunction, StringComparison.Ordinal))
                throw new CompileException("Weak function objects require function boundaries; regenerate objects");
            missingEnumMetadata |= !lines.Contains(EnumConstantsVersion, StringComparer.Ordinal);
            bool currentInlineVersion = lines.Contains(InlineFunctionMetadata.Version, StringComparer.Ordinal);
            if (outputOptions?.DeduplicateStatic == true && !currentInlineVersion)
                throw new CompileException("Object lacks static metadata; regenerate objects before using --deduplicate-static");
            if (needsFunctionBoundaries && !currentInlineVersion
                && !lines.Contains(InlineFunctionMetadata.LegacyVersion, StringComparer.Ordinal))
                throw new CompileException("Object lacks inline metadata; regenerate objects before using --deduplicate-inline or --export-inline");
            var requested = lines.FirstOrDefault(line => line.StartsWith(RequestedAddresses, StringComparison.Ordinal));
            if (requested is not null)
                requestedAddresses.UnionWith(requested[RequestedAddresses.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries));
            foreach (var line in lines)
            {
                if (line.StartsWith(InlineFunctionMetadata.Prefix, StringComparison.Ordinal))
                {
                    var (name, metadata) = InlineFunctionMetadata.Parse(line);
                    // Version 3 did not include semantic replacement targets in
                    // its typed proof. Preserve those implementations and their
                    // callers when legacy objects contain selected overrides.
                    if (!currentInlineVersion
                        && replacedFunctions.Count > 0) metadata = metadata with { Shape = "-" };
                    if (discardedWeakFunctions.Contains((objectIndex, name))) continue;
                    if (!inlineMetadata.TryAdd(name, metadata) && !replacedFunctions.Contains(name))
                        throw new CompileException("duplicate inline definition '" + name + "' in linked objects");
                }
                if (line.StartsWith("//!!dotcc-obj function-address:", StringComparison.Ordinal))
                {
                    var address = line["//!!dotcc-obj function-address:".Length..];
                    usedFunctionAddresses.Add(address);
                    // Older objects combine source and explicit host address uses.
                    if (requested is null) requestedAddresses.Add(address);
                }
                if (line.StartsWith("//!!dotcc-obj global-def:", StringComparison.Ordinal))
                {
                    var name = line["//!!dotcc-obj global-def:".Length..];
                    if (image?.Discards(name) != true) globalNames.Add(name);
                }
            }
            // Walk the fragment line by line, routing into the current bucket.
            string section = "";
            var buf = new StringBuilder();
            string? functionName = null;
            var functionBody = new StringBuilder();
            string? globalName = null;
            var globalField = new StringBuilder();
            var globalInitializer = new StringBuilder();
            var globalThreadField = new StringBuilder();
            var globalStatic = new StringBuilder();
            Backends.CSharpSectionStorage? globalSectionStorage = null;
            void FlushFunction()
            {
                if (functionName != null && !discardedWeakFunctions.Contains((objectIndex, functionName))
                    && !(replacedFunctions.Contains(functionName) && functionSources.Any(f => f.Name == functionName)))
                {
                    if (!functionOrigins.TryAdd(functionName, path))
                        throw new CompileException("duplicate definition of function '" + functionName
                            + "' in linked objects '" + functionOrigins[functionName] + "' and '" + path + "'");
                    functionSources.Add(new(functionName, functionBody.ToString()));
                }
                functionBody.Clear();
            }
            void FlushType()
            {
                if (section.StartsWith("type:", StringComparison.Ordinal))
                {
                    var name = section["type:".Length..];
                    objectAggregates.TryGetValue(name, out var incoming);
                    if (!typeByName.ContainsKey(name))
                    {
                        typeByName[name] = buf.ToString(); typeOrder.Add(name); typeOrigins[name] = path;
                        if (incoming != null) aggregateByName[name] = incoming;
                    }
                    else if (incoming != null || aggregateByName.ContainsKey(name))
                    {
                        if (incoming == null || !aggregateByName.TryGetValue(name, out var previous))
                            throw new CompileException("aggregate metadata missing for '" + name + "'; regenerate older objects before linking");
                        if (incoming.IsUnion != previous.IsUnion
                            || (!incoming.IsIncomplete && !previous.IsIncomplete && incoming.Signature != previous.Signature))
                            throw new CompileException("conflicting aggregate declarations for '" + name + "' in '"
                                + typeOrigins[name] + "' and '" + path + "'");
                        if (previous.IsIncomplete && !incoming.IsIncomplete)
                        {
                            typeByName[name] = buf.ToString(); aggregateByName[name] = incoming; typeOrigins[name] = path;
                        }
                    }
                    else if ((name.StartsWith(MacroConstantPrefix, StringComparison.Ordinal)
                        || name.StartsWith(EnumConstantPrefix, StringComparison.Ordinal)) && typeByName[name] != buf.ToString())
                        typeByName[name] = ""; // Conflicting TU-local constants have no single public value.
                    else if (name.StartsWith(FunctionPointerNames.TypeKeyPrefix, StringComparison.Ordinal)
                        && typeByName[name] != buf.ToString())
                    {
                        if (outputOptions?.InstanceMethods == true && InstanceReferences.TryMergePointerDeclaration(
                            name[FunctionPointerNames.TypeKeyPrefix.Length..], typeByName[name], buf.ToString(), out var merged))
                            typeByName[name] = merged;
                        else throw new CompileException("conflicting canonical function pointer declarations for '" + name + "'");
                    }
                    else if (name.StartsWith(LiteralPool.TypeKeyPrefix, StringComparison.Ordinal)
                        && typeByName[name] != buf.ToString())
                        throw new CompileException("conflicting literal records for '" + name + "'; regenerate objects");
                }
                buf.Clear();
            }
            void FlushGlobal()
            {
                if (globalName == null) return;
                var name = globalName;
                var incoming = new Backends.CSharpGlobalSource(name, globalField.ToString(),
                    globalInitializer.ToString(), globalThreadField.ToString(), globalStatic.ToString(), globalSectionStorage);
                globalName = null;
                globalField.Clear();
                globalInitializer.Clear();
                globalThreadField.Clear();
                globalStatic.Clear();
                globalSectionStorage = null;
                if (image?.Discards(name) == true || discardedWeakData.Contains((objectIndex, name))) return;
                if (image?.Data.ContainsKey(name) == true && incoming.SectionStorage is null)
                    throw new CompileException($"Section storage for '{name}' is unsupported or missing in '{path}'");
                if (globalByName.TryGetValue(name, out var previous))
                {
                    if (previous != incoming && previous.Field == incoming.Field
                        && previous.ThreadField == incoming.ThreadField
                        && previous.StaticMembers == incoming.StaticMembers
                        && previous.SectionStorage == incoming.SectionStorage
                        && (previous.Initializer.Length == 0 || incoming.Initializer.Length == 0))
                    {
                        if (previous.Initializer.Length == 0)
                        {
                            globalByName[name] = incoming;
                            globals[globals.IndexOf(previous)] = incoming;
                        }
                    }
                    else if (previous != incoming)
                        throw new CompileException("conflicting global definition '" + name + "' in linked objects");
                }
                else
                {
                    globalByName.Add(name, incoming);
                    globals.Add(incoming);
                }
            }
            foreach (var line in lines)
            {
                if (line.StartsWith(FragAggregate, StringComparison.Ordinal) || IsSectionPlacementRecord(line)) continue;
                if (discardedWeakFunctions.Contains((objectIndex, "main")) &&
                    (line.StartsWith(FragMain, StringComparison.Ordinal) || line.StartsWith(FragMainVoid, StringComparison.Ordinal) || line.StartsWith(FragMainErr, StringComparison.Ordinal))) continue;
                if (line.StartsWith(FragFunction, StringComparison.Ordinal))
                {
                    FlushFunction();
                    functionName = line[FragFunction.Length..];
                }
                else if (line.StartsWith(FragMainErr, StringComparison.Ordinal))
                {
                    // `main-err:` (v|i) — an error-union main (`!void`/`!<int>`). Disjoint from
                    // the `main-void:` / `main:` markers (the char after "main" differs).
                    mainReturnsErrUnion = true;
                    mainErrPayloadIsVoid = line[FragMainErr.Length..].Trim() == "v";
                }
                else if (line.StartsWith(FragMainVoid, StringComparison.Ordinal))
                {
                    // `main-void:` and `main:` are disjoint markers (the char after
                    // "main" differs: '-' vs ':'), so this branch and the next don't race.
                    if (line[FragMainVoid.Length..].Trim() == "1") { mainReturnsVoid = true; }
                }
                else if (line.StartsWith(FragMain, StringComparison.Ordinal))
                {
                    if (int.TryParse(line[FragMain.Length..], out var m) && m >= 0) { mainArity = m; }
                }
                else if (line.StartsWith(FragImport, StringComparison.Ordinal))
                {
                    // import:<name> <type> — name is space-free, type is the rest.
                    var rest = line[FragImport.Length..];
                    var sp = rest.IndexOf(' ');
                    if (sp > 0) { importSpecs[rest[..sp]] = rest[(sp + 1)..]; }
                }
                else if (line.StartsWith(FragDef, StringComparison.Ordinal))
                {
                    definedNames.Add(line[FragDef.Length..]);
                }
                else if (line.StartsWith(FragType, StringComparison.Ordinal))
                {
                    FlushGlobal();
                    FlushType();
                    section = "type:" + line[FragType.Length..];
                }
                else if (line.StartsWith(FragGlobal, StringComparison.Ordinal))
                {
                    FlushType();
                    FlushGlobal();
                    globalName = line[FragGlobal.Length..];
                    section = "";
                }
                else if (line.StartsWith(FragSect, StringComparison.Ordinal))
                {
                    FlushType();
                    section = line[FragSect.Length..];
                }
                else if (section.StartsWith("type:", StringComparison.Ordinal))
                {
                    buf.Append(line).Append('\n');
                }
                else if (section == "aliases")
                {
                    if (line.Length > 0 && aliasSeen.Add(line)) { aliasLines.Add(line); }
                }
                else if (section == "global-field") globalField.Append(line).Append('\n');
                else if (section == "global-initializer") globalInitializer.Append(line).Append('\n');
                else if (section == "global-thread-field") globalThreadField.Append(line).Append('\n');
                else if (section == "global-static") globalStatic.Append(line).Append('\n');
                else if (section == "global-section-storage" && image is not null && line.Length != 0)
                {
                    if (globalSectionStorage is not null
                        || !(line.StartsWith("array ", StringComparison.Ordinal) || line.StartsWith("scalar ", StringComparison.Ordinal)))
                        throw new CompileException($"Invalid section storage type in object '{path}'");
                    var array = line.StartsWith("array ", StringComparison.Ordinal);
                    globalSectionStorage = new(line[(array ? 6 : 7)..], array);
                }
                else if (section == "extern-section-storage" && image is not null && line.Length != 0)
                {
                    var fields = line.Split(' ', 3);
                    if (fields.Length != 3 || fields[1] is not ("array" or "scalar"))
                        throw new CompileException($"Invalid external section storage type in object '{path}'");
                    if (!image.HasSymbol(fields[0])) continue;
                    var placement = new Backends.CSharpSectionStorage(fields[2], fields[1] == "array");
                    if (!externalSectionStorage.TryAdd(fields[0], placement) && externalSectionStorage[fields[0]] != placement)
                        throw new CompileException($"Conflicting layout declarations for '{fields[0]}'");
                }
                else if (section == "functions")
                {
                    if (!needsFunctionBoundaries) functions.Append(line).Append('\n');
                    if (functionName != null) functionBody.Append(line).Append('\n');
                    else if (!string.IsNullOrWhiteSpace(line)) missingBoundaries = true;
                }
            }
            FlushType();
            FlushGlobal();
            FlushFunction();
        }

        foreach (var bridge in managedBridges.Bridges)
        {
            if (!functionOrigins.TryAdd(bridge.Name, objectPaths[bridge.Caller]))
                throw new CompileException("managed boundary adapter name conflicts with an existing definition: " + bridge.Name);
            var part = ManagedBoundaryContracts.Emit(bridge, variantNames);
            functionSources.Add(part);
            functions.Append(part.Text);
            definedNames.Add(part.Name);
        }

        if (!libraryMode && mainArity < 0)
        {
            throw new CompileException("no `main` function defined in any linked object.");
        }

        ValidateExternalTypeDefinitions(externalTypeContracts, typeByName.Keys);
        if (needsFunctionBoundaries && missingBoundaries)
            throw new CompileException("Object lacks function boundaries; regenerate objects before using static or inline options");
        foreach (var name in usedFunctionAddresses)
            if (inlineMetadata.TryGetValue(name, out var entry)) inlineMetadata[name] = entry with { AddressUsed = true };
        var inline = ProcessInlineFunctions(functionSources, inlineMetadata, typeByName,
            globals, outputOptions, globalNames);
        if (streamBodies && outputOptions?.PruneUnusedStatic == true)
            inline = RemoveUnreferencedExternalAddresses(inline, definedNames, requestedAddresses);
        if (outputOptions?.RuntimeGnuGuards == true)
        {
            var partsWithGuards = inline.Parts.Select(part => part with { Text = TrapDeferredGnuGuards(part.Text) }).ToArray();
            inline = inline with { Parts = partsWithGuards, Functions = string.Join("\n\n", partsWithGuards.Select(part => part.Text)) };
        }
        // A RAM object can carry a GNU error reference from a header inline
        // that never becomes part of the image. Diagnose retained code only.
        var gnuErrors = new HashSet<string>(StringComparer.Ordinal);
        CollectDeferredGnuErrors(inline.Functions, gnuErrors);
        foreach (var global in inline.Globals)
            CollectDeferredGnuErrors(global.Initializer, gnuErrors);
        if (gnuErrors.Count != 0) throw new CompileException(string.Join("\n", gnuErrors));
        if ((outputOptions?.ExportEnum is { Count: > 0 } || inline.Types.Keys.Any(key => key.StartsWith(EnumExportPrefix, StringComparison.Ordinal)))
            && missingEnumMetadata)
            throw new CompileException("Object lacks enum metadata; regenerate objects before using enum exports");
        typeByName = SelectEnumExports(inline.Types, outputOptions, libraryMode ? libraryClass : "DotCcProgram",
            definedNames.Concat(functionSources.Select(f => f.Name)).Concat(inline.Parts.Select(f => f.Name)));
        typeOrder.RemoveAll(name => !typeByName.ContainsKey(name));
        if (!missingBoundaries)
        {
            functions.Clear();
            if (split == SourceSplit.None) functions.Append(inline.Functions);
            functionSources = inline.Parts.ToList();
        }
        definedNames.UnionWith(functionSources.Select(f => f.Name));
        var importedTypes = ImportManagedTypes(managedSymbols, typeByName, aggregateByName, identityGraphs, variantNames);
        typeOrder.RemoveAll(name => !typeByName.ContainsKey(name));
        var structDecls = new StringBuilder();
        foreach (var name in typeOrder.Where(name => !name.StartsWith(MacroConstantPrefix, StringComparison.Ordinal))) { structDecls.Append(typeByName[name]); }
        var aliasText = aliasLines.Count > 0 ? string.Join("\n", aliasLines) + "\n" : "";
        // Import mode at link: bind the candidates no fragment defines (a name defined
        // in any object — function or global — is resolved internally, not imported).
        // Without `-l`, survivors stay unresolved → the same CS0103 as a normal link.
        var importsClass = "";
        if (imports is { HasAny: true })
            ValidateSourceAbiObjectImports(importSpecs.Keys.Where(name => !definedNames.Contains(name)), objectTexts, objectPaths, foreignAbiProofs);
        if (imports is { LinkLibraries.Count: > 0 })
        {
            var survivors = importSpecs
                .Where(kv => !definedNames.Contains(kv.Key))
                .Select(kv => (kv.Key, kv.Value))
                .OrderBy(p => p.Item1, StringComparer.Ordinal)
                .ToList();
            if (survivors.Count > 0) { importsClass = RenderImportsClass(survivors, imports, libraryMode); }
        }
        if (className != null) CheckLibraryClassCollision(libraryClass, typeByName.Keys, definedNames);
        var tagLayout = PlanNestedTags(typeByName.Keys, functionSources.Select(f => f.Name), libraryClass, namespaceName, nested);
        // A CLR type has a bounded method table. Direct Linux images have
        // tens of thousands of file-local helpers, whose C names are already
        // bound to their defining unit. Keep the external ABI on its owner.
        var localOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        if (image is not null && split != SourceSplit.None && !nested
            && outputOptions?.InstanceMethods != true && outputOptions?.ExportInline is not { Count: > 0 })
        {
            foreach (var part in functionSources)
                if (inlineMetadata.TryGetValue(part.Name, out var entry) && entry.IsStatic
                    && part.Name.Contains("__unit_", StringComparison.Ordinal))
                {
                    string container = "__DotCcLocalFunctions" + (localOwners.Count / 8192);
                    if (definedNames.Contains(container))
                        throw new CompileException("C symbol conflicts with generated section image type " + container);
                    localOwners.Add(part.Name, container);
                }
        }
        aliasText = ResolveGeneratedAliases(aliasText, nested ? NamespacePrefix(namespaceName) + libraryClass : namespaceName, tagLayout.TypeNames.Concat(importedTypes).ToDictionary(pair => pair.Key, pair => pair.Value))
            + tagLayout.Aliases + string.Concat(importedTypes.Select(pair => $"using {pair.Key} = global::{pair.Value};\n"))
            + (managedSymbols == null ? "" : $"using static global::{managedSymbols.Owner};\n")
            + GeneratedOwnerAliases(typeByName.Keys, definedNames, libraryMode, libraryClass, namespaceName, nested, outputOptions?.LiteralPool == true, managedSymbols, localOwners);
        bool includeZig = IncludeZigRuntime(outputOptions, usesZig);
        var owner = libraryMode ? libraryClass : "DotCcProgram";
        var linkedGlobals = image is not null
            ? image.PlaceGlobals(inline.Globals, externalSectionStorage, NamespacePrefix(namespaceName) + owner)
            : inline.Globals;
        LiteralPool.RamPlacement? literalRam = null;
        if (image is not null && image.Offsets.TryGetValue("__dotcc_literal_pool_start", out var literalStart))
        {
            if (!image.Offsets.TryGetValue("__dotcc_literal_pool_end", out var literalEnd)
                || literalStart > literalEnd || literalEnd > image.End
                || image.Data.Values.Any(data => data.Size != 0 && data.Offset < literalEnd && literalStart < data.Offset + data.Size))
                throw new CompileException("Invalid RAM literal pool extent");
            literalRam = new(literalStart, literalEnd - literalStart, NamespacePrefix(namespaceName) + owner);
        }
        var literals = LiteralPool.CreateOutput(typeByName, HelperClass(owner, "Literals"), outputOptions?.LiteralPool == true, literalRam);
        var pointerResolvers = ResolveExternalPointerOwners(typeByName, definedNames, typeByName.Keys, outputOptions?.InstanceMethods == true);
        var storage = new GlobalStorageReferences(linkedGlobals,
            functionSources.Select(f => f.Name).Concat(typeByName.Keys),
            owner, TypeScope(namespaceName, owner, nested), NamespacePrefix(namespaceName), outputOptions?.InstanceMethods == true,
            stateContext: outputOptions?.StateContext == true, discarded: image?.Discarded);
        var types = storage.Rewrite(RenderTypeDeclarations(pointerResolvers.Types, owner, emit == EmitMode.ManagedLib, literals, tagLayout));
        if (outputOptions is { StateContext: true } or { InstanceMethods: true })
        {
            var generatedContextTypes = anonymousTypedefs.Where(pair =>
            {
                var origins = identityGraphs.SelectMany(graph => graph ?? Array.Empty<AggregateIdentity>())
                    .Where(node => node.Name == pair.Key).ToArray();
                return origins.Length != 0 && origins.All(node => !node.Tagged && node.OriginalName == pair.Key);
            }).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            for (int index = 0; index < variantNames.Length; index++)
            {
                // These exact names were generated by this link's validated graph
                // plan. Keep their original C tag/alias subject to the reserved-name
                // guard; an authored lookalike acquires no exemption by its prefix.
                var originalAliases = new Dictionary<string, string>(StringComparer.Ordinal);
                AnonymousTypedefNames.Read(objectTexts[index], originalAliases);
                foreach (var (original, generated) in variantNames[index])
                    generatedContextTypes[generated] = originalAliases.GetValueOrDefault(original,
                        identityGraphs[index]!.Single(node => node.Name == original).OriginalName);
            }
            ValidateContextNames(outputOptions, functionSources.Select(f => f.Name).Append(owner),
                typeByName.Keys, generatedContextTypes);
        }
        bool partitionStorage = image is not null && split != SourceSplit.None && !nested;
        var globalText = RenderGlobals(linkedGlobals, literals, storage, partitionStorage);
        if (partitionStorage)
        {
            // These independent ref/pointer properties already address fixed RAM
            // offsets. Static inheritance preserves GlobalsSpecial.name lookups,
            // with each declaring type below the CLR method-table limit.
            var ramMembers = linkedGlobals.Where(global => global.InSectionImage).ToArray();
            if (ramMembers.Length != 0)
            {
                string? previous = null;
                var typesText = new StringBuilder();
                var usings = new StringBuilder();
                int index = 0;
                foreach (var chunk in ramMembers.Chunk(8192))
                {
                    var container = HelperClass(owner, "RamGlobals") + index++;
                    if (typeByName.ContainsKey(container) || definedNames.Contains(container))
                        throw new CompileException("C symbol conflicts with generated RAM storage type " + container);
                    typesText.Append("public abstract unsafe class ").Append(container);
                    if (previous != null) typesText.Append(" : ").Append(previous);
                    typesText.Append("\n{\n");
                    foreach (var global in chunk) typesText.Append(global.StaticMembers);
                    typesText.Append("}\n");
                    usings.Append("using static global::").Append(NamespacePrefix(namespaceName)).Append(container).Append(";\n");
                    previous = container;
                }
                aliasText += usings;
                globalText = globalText with
                {
                    SectionStorageTypes = typesText.ToString(), SectionStorageBase = previous
                };
            }
        }
        if (image is not null)
        {
            if (definedNames.Contains(SectionBaseMember) || definedNames.Contains(SectionInitMethod))
                throw new CompileException("C symbols conflict with generated section image members");
            globalText = globalText with { SectionImageEnd = image.End, SectionImageAlignment = image.Alignment,
                SectionLiteralInit = literalRam == null ? "" :
                    $"        {HelperClass(owner, "Literals")}.InitializeStrings((byte*)ram + {literalRam.Offset}UL);\n" };
        }
        if (outputOptions?.StateContext == true || outputOptions?.InstanceMethods == true)
            globalText = RenderStateContext(globalText, inline.Globals, literals, storage, owner, outputOptions?.InstanceMethods == true);
        string ResolveInstanceCalls(string text) => outputOptions?.InstanceMethods == true
            ? InstanceReferences.Resolve(text, definedNames, "this") : text;
        var ownerInitializers = RenderOwnerInitializers(typeByName, literals, storage, definedNames,
            outputOptions?.InstanceMethods == true);
        var parts = missingBoundaries ? null : functionSources.Select(part => part with { Text = storage.Rewrite(literals.Rewrite(ResolveInstanceCalls(part.Text))) }).ToArray();
        var rewrittenFunctions = storage.Rewrite(literals.Rewrite(ResolveInstanceCalls(functions.ToString())));
        globalText = storage.Complete(globalText);
        var files = BuildSourceFiles(rewrittenFunctions, parts, aliasText,
            emit, libraryClass, importsClass, false, split, splitSize, namespaceName, nested,
            (functionText, fileAliases, partial) => BuildShell(mainArity, pointerResolvers.Methods + ownerInitializers + RenderMacroFields(typeByName, owner, definedNames) + functionText, types, fileAliases, globalText,
                emit, System.Array.Empty<EmitHelpers.Export>(), debugHeap, importsClass,
                importsAreStatic: false, mainReturnsVoid: mainReturnsVoid,
                mainReturnsErrUnion: mainReturnsErrUnion, mainErrPayloadIsVoid: mainErrPayloadIsVoid, libraryClass: libraryClass, partial: partial, namespaceName: namespaceName, nested: nested, includeZig: includeZig, runtimeOwner: managedSymbols?.Owner), instanceMethods: outputOptions?.InstanceMethods == true, runtimeOwner: managedSymbols?.Owner, localOwners: localOwners);
        var resolvedFiles = AnonymousTypedefNames.Resolve(files, anonymousTypedefs, typeByName.Keys, definedNames);
        return ExportManagedSymbols(resolvedFiles, outputOptions, NamespacePrefix(namespaceName) + libraryClass,
            typeByName, aggregateByName, identityGraphs, variantNames, anonymousTypedefs, tagLayout, definedNames);
    }

    private static string GeneratedOwnerAliases(IEnumerable<string> typeKeys, IEnumerable<string> definitions, bool libraryMode, string libraryClass, string? namespaceName = null, bool nested = false, bool literalPool = false, ManagedSymbols? managedSymbols = null,
        IReadOnlyDictionary<string, string>? localOwners = null)
    {
        var scope = TypeScope(namespaceName, libraryClass, nested);
        var ownerClass = libraryMode ? libraryClass : "DotCcProgram";
        var defined = new HashSet<string>(definitions, StringComparer.Ordinal);
        var aliases = new StringBuilder();
        if (localOwners is not null)
            foreach (var container in localOwners.Values.Distinct(StringComparer.Ordinal))
                aliases.Append("using static global::").Append(NamespacePrefix(namespaceName)).Append(ownerClass)
                    .Append('.').Append(container).Append(";\n");
        if (typeKeys.Any(key => key.StartsWith(LiteralPool.TypeKeyPrefix, StringComparison.Ordinal)
            && (literalPool || key.StartsWith(LiteralPool.TypeKeyPrefix + "B", StringComparison.Ordinal)
                || key.StartsWith(LiteralPool.TypeKeyPrefix + "P", StringComparison.Ordinal))))
            aliases.Append("using DotCcLiterals = global::").Append(scope).Append(HelperClass(ownerClass, "Literals")).Append(";\n");
        var keys = typeKeys.Where(key => key.StartsWith(FunctionPointerNames.TypeKeyPrefix, StringComparison.Ordinal))
            .OrderBy(key => key, StringComparer.Ordinal).ToArray();
        if (keys.Length != 0) aliases.Append("using DotCcPointers = global::").Append(scope).Append(HelperClass(ownerClass, "FunctionPointers")).Append(";\n");
        foreach (var key in keys)
        {
            var name = key[FunctionPointerNames.TypeKeyPrefix.Length..];
            var owner = defined.Contains(name) ? NamespacePrefix(namespaceName) + ownerClass
                : managedSymbols?.Functions.Contains(name, StringComparer.Ordinal) == true ? managedSymbols.Owner
                : managedSymbols != null ? managedSymbols.Owner + ".Libc" : scope + "Libc";
            if (localOwners != null && localOwners.TryGetValue(name, out var container)) owner += "." + container;
            aliases.Append("using ").Append(FunctionPointerNames.OwnerAlias(name))
                .Append(" = global::").Append(owner).Append(";\n");
        }
        return aliases.ToString();
    }

    private static void QualifyObjectInternalFunctions(Ir.IrBuilder unit, IReadOnlyList<string> inputPaths, bool logicalPaths = false)
    {
        // Separate compilation cannot know which other units use the same static
        // name. Qualify the shared Symbol before emission, so direct calls,
        // callback values, and cached addresses all retain the same binding.
        var identity = string.Join("\0", logicalPaths ? inputPaths : inputPaths.Select(Path.GetFullPath));
        var suffix = "__unit_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        foreach (var function in unit.Functions.Where(function => function.Sym.Storage == Ir.Storage.Static))
            function.Sym.TargetName += suffix;
        // File-scope C static objects have distinct storage in each object,
        // including identical header tables. Storage.Static alone is not the
        // linkage discriminator: historical IR also uses it for external data.
        foreach (var global in unit.InternalGlobals)
            global.TargetName += suffix;
        // Hoisted block statics restart their sequence in every separately
        // compiled object. Keep their aliases/storage distinct even when the
        // emitted initializer lines happen to be identical and could dedupe.
        foreach (var local in unit.StaticLocals)
            local.TargetName += suffix;
    }
}
