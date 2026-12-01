#nullable enable

using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.IO;
using System.Linq;
using System.Text;

namespace DotCC;

/// <summary>
/// dotcc frontend — clang-shaped CLI over <see cref="Compiler"/>. Owns only
/// argument parsing, file I/O, and process exit codes; all parsing /
/// preprocessing / emitting happens in <c>DotCC.Lib</c>.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var inputArg = new Argument<string[]>("inputs")
        {
            Description = "C source files (.c) to compile. .h files are pulled in via #include only.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var outOpt = new Option<string?>("-o", "--output")
        {
            Description = "Output path. Default: ./a.out-cs/ for csproj/build mode, stdout for --emit=csharp.",
        };
        var emitOpt = new Option<EmitKind>("--emit")
        {
            Description = "csproj: write <class-name>.cs + .csproj. file: emit a single .NET 10 file-based program to stdout. build: like csproj, then `dotnet build`. obj: compile one .c to a .cs object fragment. managedlib: emit a reusable managed library with a public C# API (add -c to build).",
            DefaultValueFactory = _ => EmitKind.Csproj,
        };
        var classNameOpt = new Option<string?>("--class-name")
        {
            Description = "Generated library API class name (managedlib or -shared). Default: DotCcLib.",
        };
        var namespaceOpt = new Option<string?>("--namespace")
        {
            Description = "Namespace for all generated C# types (default: global namespace). Set at link time for objects.",
        };
        var sourceRootOpt = new Option<string?>("--source-root")
        {
            Description = "Common logical root for stable C source/header identities. Set during source/object emission; every disk source/header must be inside it. Omit when linking objects.",
        };
        var nestTypesOpt = new Option<bool>("--nest-types") { Description = "Nest translated types and embedded runtime in the library wrapper; set at link time." };
        var deduplicateInlineOpt = new Option<bool>("--deduplicate-inline") { Description = "Merge provably equivalent static inline functions; set at link time for objects." };
        var pruneUnusedStaticOpt = new Option<bool>("--prune-unused-static") { Description = "Remove unreferenced file-local functions, including non-inline helpers. Preserve function addresses and exports." };
        var pruneUnusedInlineOpt = new Option<bool>("--prune-unused-inline") { Description = "Remove unreferenced static inline helper bodies; preserve exports and function addresses. Set at link time for objects." };
        var deduplicateStaticOpt = new Option<bool>("--deduplicate-static") { Description = "Merge provably equivalent static functions, including inline functions; set at link time for objects." };
        var exportInlineOpt = new Option<string[]>("--export-inline")
        {
            Description = "Expose selected inline functions under their original names. Exact names or * / ? patterns; optionally original=bound-symbol to select a provider from object metadata. Quote globs; set at link time.",
            AllowMultipleArgumentsPerToken = false
        };
        var exportEnumOpt = new Option<string[]>("--export-enum")
        {
            Description = "Export file-scope C enumerators as public integral constants. Repeatable exact names or * / ? patterns (quote globs); set at link time for objects.",
            AllowMultipleArgumentsPerToken = false
        };
        var managedReferenceOpt = new Option<string[]>("--managed-reference")
        {
            Description = "Import canonical types, functions and C runtime from a Dotcc.ManagedSymbols.json manifest. Object link only.",
            AllowMultipleArgumentsPerToken = false
        };
        var exportManagedSymbolsOpt = new Option<bool>("--export-managed-symbols") { Description = "Write Dotcc.ManagedSymbols.json for dependent managed-library object links." };
        var instanceMethodsOpt = new Option<bool>("--instance-methods") { Description = "Emit an instance managed library with explicit-context function pointers; set at object emission and link." };
        var stateContextOpt = new Option<bool>("--state-context") { Description = "Emit explicitly bound, disposable C program state for independent managed-library instances (--runtime=c). Link-time option." };
        var literalPoolOpt = new Option<bool>("--literal-pool") { Description = "Copy translated literals into rooted pinned storage with short names and usage comments (default: Libc.L). Set at link time for objects." };
        var aggregateDataOpt = new Option<bool>("--aggregate-data") { Description = "Copy fully constant aggregates of at least 1024 bytes from immutable byte data (LP64 little-endian). Set during source/object emission; link objects without this option." };
        var sectionLayoutOpt = new Option<string?>("--section-layout")
        { Description = "Place GNU data sections in a caller-provided mapping using a JSON symbol-to-offset map. Managed-library object linking only." };
        var ramDataOpt = new Option<bool>("--ram-data")
        { Description = "Record ordinary C global extents for a RAM section layout. Object emission only." };
        var runtimeGnuGuardsOpt = new Option<bool>("--runtime-gnu-guards")
        { Description = "Keep standalone GNU error guards as runtime traps in a managed section image." };
        var runtimeOpt = new Option<RuntimeProfile>("--runtime") { Description = "Embedded runtime: all (default), c, or auto (source/object languages).", DefaultValueFactory = _ => RuntimeProfile.All };
        var splitOpt = new Option<SourceSplit>("--split")
        {
            Description = "C# project source layout: none (default), function (one per file), size (whole functions grouped by bytes).",
            DefaultValueFactory = _ => SourceSplit.None,
        };
        var splitSizeOpt = new Option<int?>("--split-size")
        {
            Description = "UTF-8 byte target for --split=size (default 262144); close a file after its first complete function crosses the target.",
        };
        var emitDefineOpt = new Option<string[]>("--emit-define")
        {
            Description = "Export additional object-like macros as const/static readonly fields. Repeatable exact names or * / ? patterns (quote globs).",
            AllowMultipleArgumentsPerToken = false
        };
        var typeNameOpt = new Option<string[]>("--type-name")
        {
            Description = "Register an authored C# type name without a C typedef. Repeatable; use externalTypes in --overrides-file for optional layout.",
            AllowMultipleArgumentsPerToken = false,
        };
        var overrideOpt = new Option<string[]>("--override-macro")
        {
            Description = "Replace active C macro definitions: NAME=BODY. Repeatable; use --overrides-file for selectors/templates.",
            AllowMultipleArgumentsPerToken = false,
        };
        var overridesFileOpt = new Option<string?>("--overrides-file") { Description = "Version-1 JSON translation profile (macro/function overrides, external types and field type names)." };
        var zigModulesOpt = new Option<string?>("--zig-modules-file") { Description = "Version-1 Zig module graph JSON, with module-local dependency aliases and a Zig library directory." };
        var overrideReportOpt = new Option<string?>("--override-report") { Description = "Write translation override provenance and matches as JSON Lines." };
        var targetOpt = new Option<string?>("--target")
        {
            Description = "Output target (the M in N×M): cs (C#, default) or wat (WebAssembly text). wat emits a .wat module to -o, else stdout.",
        };
        var preprocessOpt = new Option<bool>("-E")
        {
            Description = "Run the preprocessor only; emit the post-#include/#define token stream to stdout.",
        };
        var includeOpt = new Option<string[]>("-I")
        {
            Description = "Add directory to header search path. Repeatable.",
            AllowMultipleArgumentsPerToken = false,
        };
        var defineOpt = new Option<string[]>("-D")
        {
            Description = "Predefine macro (NAME or NAME=VALUE). Repeatable.",
            AllowMultipleArgumentsPerToken = false,
        };
        var undefineOpt = new Option<string[]>("-U")
        {
            Description = "Undefine a macro, including a predefined macro. -D/-U are applied in command-line order. Repeatable.",
            AllowMultipleArgumentsPerToken = false,
        };
        var compileOpt = new Option<bool>("-c")
        {
            Description = "Compile to a .NET assembly (no native publish). Clang-shaped alias for --emit=build.",
        };
        var sharedOpt = new Option<bool>("-shared", "--shared")
        {
            Description = "Produce a shared library (NativeAOT-publishable, with [UnmanagedCallersOnly] exports for non-static C functions).",
        };
        var stdOpt = new Option<string?>("-std")
        {
            Description = "C dialect: c90/c99/c11/c17/c18/c23. Default: c17.",
        };
        var pedanticOpt = new Option<bool>("-pedantic")
        {
            Description = "Warn on language features newer than the selected -std (e.g. // comments are not gated, but designated initializers under c90 warn).",
        };
        var pedanticErrorsOpt = new Option<bool>("-pedantic-errors")
        {
            Description = "Like -pedantic, but treat the dialect violations as errors (non-zero exit).",
        };
        var wconversionOpt = new Option<bool>("-Wconversion")
        {
            Description = "Warn on implicit integer conversions that narrow (a wider value stored into a narrower type, e.g. int -> unsigned char). Off by default, like gcc/clang -Wconversion.",
        };
        var wnoDiscardedQualifiersOpt = new Option<bool>("-Wno-discarded-qualifiers")
        {
            Description = "Suppress the warning for an implicit conversion that discards a const qualifier from a pointer's pointee (passing/assigning/returning a const T* where a T* is expected). On by default, like gcc -Wdiscarded-qualifiers. Does NOT affect the write-to-const error.",
        };
        var wimplicitFallthroughOpt = new Option<bool>("-Wimplicit-fallthrough")
        {
            Description = "Warn on a non-empty switch case that falls through to the next label without a [[fallthrough]]; marker (C23). Off by default, like gcc/clang (needs -Wextra or an explicit opt-in). A comment such as /* fall through */ does NOT suppress it — dotcc strips comments in the preprocessor, so only the attribute does.",
        };
        var sanitizeOpt = new Option<string?>("-fsanitize")
        {
            Description = "Enable a sanitizer. Only 'address' is modeled: routes the emitted program's malloc/calloc/realloc/free through a checked debug heap (redzone overflow + bad/double-free detection, a heap-only subset of clang's -fsanitize=address). DOTCC_DEBUG_HEAP=1 is the runtime-override equivalent.",
        };
        var mdOpt = new Option<bool>("-MD")
        {
            Description = "Write a Make-format dependency file (.d) listing the TU + every #included header, alongside compilation.",
        };
        var mmdOpt = new Option<bool>("-MMD")
        {
            Description = "Like -MD, but omit system (<...>) headers from the dependency file.",
        };
        var mfOpt = new Option<string?>("-MF")
        {
            Description = "Dependency-file output path (with -MD/-MMD). Defaults to the object/source name with a .d extension.",
        };
        var mtOpt = new Option<string[]>("-MT")
        {
            Description = "Set the target name(s) of the emitted dependency rule. Repeatable. Defaults to the output object.",
            AllowMultipleArgumentsPerToken = false,
        };
        var linkOpt = new Option<string[]>("-l")
        {
            Description = "Link against a native library (import mode): an undefined, called prototype is bound to this library's export at startup. Repeatable; the glued -lfoo form is accepted too.",
            AllowMultipleArgumentsPerToken = false,
        };
        var libDirOpt = new Option<string[]>("-L")
        {
            Description = "Add a directory to the native-library (-l) search path. Repeatable; the glued -L/dir form is accepted too.",
            AllowMultipleArgumentsPerToken = false,
        };
        var root = new RootCommand("dotcc — a C compiler frontend that transpiles to .NET 10 / C# 14.")
        {
            inputArg, outOpt, emitOpt, managedReferenceOpt, exportManagedSymbolsOpt, emitDefineOpt, typeNameOpt, overrideOpt, overridesFileOpt, zigModulesOpt, overrideReportOpt, classNameOpt, namespaceOpt, sourceRootOpt, nestTypesOpt, literalPoolOpt, aggregateDataOpt, sectionLayoutOpt, ramDataOpt, runtimeGnuGuardsOpt, stateContextOpt, instanceMethodsOpt, runtimeOpt, deduplicateInlineOpt, pruneUnusedInlineOpt, pruneUnusedStaticOpt, deduplicateStaticOpt, exportInlineOpt, exportEnumOpt, splitOpt, splitSizeOpt, targetOpt, preprocessOpt, includeOpt, defineOpt, undefineOpt, compileOpt, sharedOpt, stdOpt,
            pedanticOpt, pedanticErrorsOpt, wconversionOpt, wnoDiscardedQualifiersOpt, wimplicitFallthroughOpt, sanitizeOpt, mdOpt, mmdOpt, mfOpt, mtOpt, linkOpt, libDirOpt,
        };
        // Accept-and-ignore unknown flags (-Wall, -O2, -g, -f*, -m*, …) instead
        // of erroring out, so dotcc survives being driven by ./configure / make,
        // which pass a grab-bag of gcc/clang flags dotcc doesn't model. Unknown
        // tokens land in parse.UnmatchedTokens; we warn once and carry on.
        root.TreatUnmatchedTokensAsErrors = false;

        // `dotcc zig <subcommand>` — a zig-CLI-shaped surface over the same pipeline. Today only
        // `zig test` is modeled (compile a .zig file's `test "…" {}` blocks and run them, like
        // `zig test`); `zig build`/`cc`/`build-exe`/`run` are future scope (see docs/cli.md).
        root.Subcommands.Add(BuildZigCommand());

        root.SetAction(parse =>
        {
            var rawInputs = parse.GetValue(inputArg) ?? Array.Empty<string>();
            var linkLibs = (parse.GetValue(linkOpt) ?? Array.Empty<string>()).ToList();
            var libDirs = (parse.GetValue(libDirOpt) ?? Array.Empty<string>()).ToList();
            // A string[] argument greedily swallows unknown `-`-prefixed flags
            // (gcc/clang noise like -Wall/-O2/-g), so partition them out of the
            // input-file list and warn rather than trying to open them as files.
            // (Unmatched value-less options also land here via UnmatchedTokens.)
            // FIRST harvest glued import flags (`-lfoo` / `-L/dir`): the spaced
            // forms are consumed by the options above, but a glued one can land
            // here as an unmatched token, and it must NOT be mistaken for noise.
            foreach (var tok in rawInputs.Where(t => t.StartsWith('-')).Concat(parse.UnmatchedTokens))
            {
                if (tok.Length > 2 && tok.StartsWith("-l", StringComparison.Ordinal)) { linkLibs.Add(tok[2..]); }
                else if (tok.Length > 2 && tok.StartsWith("-L", StringComparison.Ordinal)) { libDirs.Add(tok[2..]); }
                else { Console.Error.WriteLine($"dotcc: warning: ignoring unsupported option '{tok}'"); }
            }
            var allInputs = rawInputs.Where(t => !t.StartsWith('-')).ToArray();
            // Static archives (.a/.lib) are link inputs, not translation units — partition
            // them into the import options (absolute-pathed) rather than the source list.
            static bool IsArchive(string p) =>
                p.EndsWith(".a", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".lib", StringComparison.OrdinalIgnoreCase);
            var staticArchives = allInputs.Where(IsArchive).Select(Path.GetFullPath).ToArray();
            var inputs = allInputs.Where(p => !IsArchive(p)).ToArray();
            var imports = new ImportOptions(linkLibs, libDirs, staticArchives);
            var output = parse.GetValue(outOpt);
            var emit = parse.GetValue(emitOpt);
            var target = parse.GetValue(targetOpt);
            var preprocessOnly = parse.GetValue(preprocessOpt);
            var includes = parse.GetValue(includeOpt) ?? Array.Empty<string>();
            // Parsed tokens preserve cross-option ordering and expand glued
            // short forms. Reading the two option arrays separately would lose
            // -DNAME -UNAME -DNAME=VALUE semantics and response-file ordering.
            var defines = new System.Collections.Generic.List<string>();
            for (int index = 0; index < parse.Tokens.Count; index++)
            {
                var token = parse.Tokens[index];
                if (token.Type == TokenType.Option && token.Value is "-D" or "-U")
                {
                    if (++index >= parse.Tokens.Count) throw new CompileException("missing macro option argument");
                    defines.Add((token.Value == "-U" ? "-U" : "") + parse.Tokens[index].Value);
                }
            }
            var compileFlag = parse.GetValue(compileOpt);
            var sharedFlag = parse.GetValue(sharedOpt);
            var stdValue = parse.GetValue(stdOpt);
            // Fold the individual -W / -pedantic flags into one WarningFlags value
            // threaded through the pipeline (see DotCC.WarningFlags).
            var warnings = WarningFlags.None;
            if (!parse.GetValue(wnoDiscardedQualifiersOpt)) { warnings |= WarningFlags.DiscardedQualifiers; }
            if (parse.GetValue(wconversionOpt)) { warnings |= WarningFlags.Conversion; }
            if (parse.GetValue(wimplicitFallthroughOpt)) { warnings |= WarningFlags.ImplicitFallthrough; }
            if (parse.GetValue(pedanticErrorsOpt)) { warnings |= WarningFlags.PedanticErrors; }
            else if (parse.GetValue(pedanticOpt)) { warnings |= WarningFlags.Pedantic; }
            // -fsanitize=address[,...]: enable the checked debug heap. Other
            // sanitizers aren't modeled — warn and carry on rather than error
            // (./configure probes sanitizers and shouldn't fail the build).
            var sanitizeValue = parse.GetValue(sanitizeOpt);
            var debugHeapFlag = false;
            if (sanitizeValue is not null)
            {
                var kinds = sanitizeValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                debugHeapFlag = kinds.Contains("address");
                foreach (var k in kinds.Where(k => k != "address"))
                {
                    Console.Error.WriteLine($"dotcc: warning: ignoring unsupported -fsanitize={k}");
                }
            }
            var mdFlag = parse.GetValue(mdOpt);
            var mmdFlag = parse.GetValue(mmdOpt);
            var depFile = parse.GetValue(mfOpt);
            var depTargets = parse.GetValue(mtOpt) ?? Array.Empty<string>();

            if (inputs.Length == 0)
            {
                Console.Error.WriteLine("dotcc: error: no input files");
                return 1;
            }

            CDialect dialect;
            try
            {
                dialect = stdValue is null ? CDialect.Default : CDialect.Parse(stdValue);
            }
            catch (FormatException ex)
            {
                Console.Error.WriteLine($"dotcc: error: {ex.Message}");
                return 1;
            }

            // -c is a clang-shaped alias for --emit=build (compile to assembly).
            // It overrides --emit only when the user didn't explicitly pick
            // something else.
            if (compileFlag && emit == EmitKind.Csproj)
            {
                emit = EmitKind.Build;
            }

            // Infer the emit kind from the -o shape when none was chosen
            // (symmetric with the -o inference below): `-o foo.cs` means a single
            // file-based program; a directory-ish path stays csproj. `obj` is
            // never inferred — you ask for it with --emit=obj (or -c).
            if (emit == EmitKind.Csproj && output is not null
                && output.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                emit = EmitKind.File;
            }

            try
            {
                using var report = parse.GetValue(overrideReportOpt) is { } reportPath ? new StreamWriter(reportPath) : null;
                var profile = parse.GetValue(overridesFileOpt);
                var overrides = parse.GetValue(overrideOpt) ?? Array.Empty<string>();
                var emitDefines = parse.GetValue(emitDefineOpt) ?? Array.Empty<string>();
                var typeNames = parse.GetValue(typeNameOpt) ?? Array.Empty<string>();
                var preprocessing = profile != null || overrides.Length != 0 || report != null || emitDefines.Length != 0 || typeNames.Length != 0
                    ? CPreprocessingOptions.Load(profile, overrides, report, emitDefines, typeNames: typeNames) : null;
                var zigOptions = parse.GetValue(zigModulesOpt) is { } moduleFile ? ZigCompilationOptions.Load(moduleFile) : null;
            return Run(inputs, output, emit, target, preprocessOnly, includes, defines.ToArray(), sharedFlag, dialect,
                       mdFlag, mmdFlag, depFile, depTargets, debugHeapFlag, imports, warnings,
                       buildManaged: compileFlag && emit == EmitKind.ManagedLib, className: parse.GetValue(classNameOpt), zigOptions: zigOptions,
                       split: parse.GetValue(splitOpt), splitSize: parse.GetValue(splitSizeOpt), namespaceName: parse.GetValue(namespaceOpt), sourceRoot: parse.GetValue(sourceRootOpt), preprocessing: preprocessing, outputOptions: new CSharpOutputOptions(NestTypes: parse.GetValue(nestTypesOpt), Runtime: parse.GetValue(runtimeOpt), DeduplicateInline: parse.GetValue(deduplicateInlineOpt), PruneUnusedInline: parse.GetValue(pruneUnusedInlineOpt), PruneUnusedStatic: parse.GetValue(pruneUnusedStaticOpt), DeduplicateStatic: parse.GetValue(deduplicateStaticOpt), ExportInline: parse.GetValue(exportInlineOpt), ExportEnum: parse.GetValue(exportEnumOpt), LiteralPool: parse.GetValue(literalPoolOpt), AggregateData: parse.GetValue(aggregateDataOpt), ExportManagedSymbols: parse.GetValue(exportManagedSymbolsOpt), ManagedReferences: parse.GetValue(managedReferenceOpt), StateContext: parse.GetValue(stateContextOpt), InstanceMethods: parse.GetValue(instanceMethodsOpt), SectionLayout: parse.GetValue(sectionLayoutOpt), EmitRamData: parse.GetValue(ramDataOpt), RuntimeGnuGuards: parse.GetValue(runtimeGnuGuardsOpt)));
            }
            catch (Exception ex) when (ex is CompileException or IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("dotcc: " + ex.Message);
                return 2;
            }
        });

        return root.Parse(args).Invoke();
    }

    private enum EmitKind { Csproj, File, Build, Obj, ManagedLib }

    /// <summary>
    /// <c>EmitKind</c> → <see cref="EmitMode"/> flattening, as a C# 14 extension member so the
    /// one call site reads as <c>emit.ToEmitMode(libraryMode)</c>. Declared inside
    /// <see cref="Program"/> (a top-level static class, as extension blocks require) so the
    /// private <see cref="EmitKind"/> receiver stays private.
    /// </summary>
    extension(EmitKind emit)
    {
        /// <summary>
        /// Flatten the CLI's <c>(EmitKind, -shared)</c> pair into the library's single
        /// <see cref="EmitMode"/> output-shape knob. <c>-shared</c> always wins (a shared
        /// library is csproj-shaped, never file-based), so only a non-library
        /// <c>--emit=file</c> stays file-based — exactly the old
        /// <c>fileBased: emit == File &amp;&amp; !libraryMode</c>. <see cref="EmitKind.Obj"/> is
        /// handled earlier (via <see cref="Compiler.EmitObject"/>) and never reaches here;
        /// <see cref="EmitKind.Build"/> emits the same csproj shell as
        /// <see cref="EmitKind.Csproj"/> (the build step is a separate CLI action).
        /// </summary>
        private EmitMode ToEmitMode(bool libraryMode) => emit switch
        {
            _ when libraryMode => EmitMode.SharedLib,
            EmitKind.ManagedLib => EmitMode.ManagedLib,
            EmitKind.File      => EmitMode.File,
            _                  => EmitMode.Csproj,
        };
    }

    private static int Run(
        string[] inputPaths,
        string? outputPath,
        EmitKind emit,
        string? target,
        bool preprocessOnly,
        string[] includeDirs,
        string[] defines,
        bool libraryMode,
        CDialect dialect,
        bool genDeps,
        bool genDepsNoSystem,
        string? depFile,
        string[] depTargets,
        bool debugHeap = false,
        ImportOptions? imports = null,
        WarningFlags warnings = WarningFlags.Default,
        bool buildManaged = false, string? className = null, SourceSplit split = SourceSplit.None, int? splitSize = null, string? namespaceName = null, CPreprocessingOptions? preprocessing = null, CSharpOutputOptions? outputOptions = null, ZigCompilationOptions? zigOptions = null, string? sourceRoot = null)
    {
        if (zigOptions is not null && (preprocessOnly || target is not null && !target.Equals("cs", StringComparison.OrdinalIgnoreCase)
            || !inputPaths.Any(p => p.EndsWith(".zig", StringComparison.OrdinalIgnoreCase))))
            throw new CompileException("--zig-modules-file requires Zig source emission to C#; already emitted objects retain their module choices");
        if ((preprocessOnly || string.Equals(target, "wat", StringComparison.OrdinalIgnoreCase)) && outputOptions is { } layout && (layout.NestTypes || layout.Runtime != RuntimeProfile.All || layout.DeduplicateInline || layout.PruneUnusedInline || layout.PruneUnusedStatic || layout.DeduplicateStatic || layout.ExportInline is { Count: > 0 } || layout.ExportEnum is { Count: > 0 } || layout.LiteralPool || layout.AggregateData || layout.StateContext || layout.InstanceMethods))
            throw new CompileException("--nest-types, --runtime, --deduplicate-inline, --deduplicate-static, --export-inline, --export-enum, --literal-pool and --aggregate-data require C# output");
        if ((splitSize.HasValue && (split != SourceSplit.Size || splitSize <= 0))
            || (split != SourceSplit.None && (preprocessOnly || emit is EmitKind.File or EmitKind.Obj
                || (target != null && !target.Equals("cs", StringComparison.OrdinalIgnoreCase)))))
        {
            Console.Error.WriteLine("dotcc: --split requires C# project output; --split-size must be positive and used with --split=size");
            return 2;
        }
        if (namespaceName != null && (preprocessOnly || emit == EmitKind.Obj
            || (target != null && !target.Equals("cs", StringComparison.OrdinalIgnoreCase))))
        {
            Console.Error.WriteLine("dotcc: --namespace requires C# output; set it at link time for objects");
            return 2;
        }
        imports ??= ImportOptions.Empty;
        if (emit == EmitKind.ManagedLib && (libraryMode || (target is not null && !target.Equals("cs", StringComparison.OrdinalIgnoreCase))))
        {
            Console.Error.WriteLine("dotcc: managedlib requires the C# target and cannot be combined with -shared");
            return 2;
        }
        if (className != null && (preprocessOnly || emit == EmitKind.Obj || (!libraryMode && emit != EmitKind.ManagedLib)
            || (target != null && !target.Equals("cs", StringComparison.OrdinalIgnoreCase))))
        {
            Console.Error.WriteLine("dotcc: --class-name requires C# managedlib or -shared output (set it at link time for objects)");
            return 2;
        }
        if (preprocessOnly)
        {
            Compiler.Preprocess(inputPaths, Console.Out, includeDirs, defines, dialect, preprocessing, sourceRoot);
            return 0;
        }

        if (target is not null
            && !target.Equals("cs", StringComparison.OrdinalIgnoreCase)
            && !target.Equals("wat", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"dotcc: error: unknown --target '{target}' (expected cs or wat)");
            return 1;
        }
        if (string.Equals(target, "wat", StringComparison.OrdinalIgnoreCase))
        {
            if (imports is { HasAny: true })
            {
                Console.Error.WriteLine("dotcc: warning: -l/-L native library imports are ignored for --target=wat");
            }
            return RunWat(inputPaths, outputPath, includeDirs, defines, dialect, warnings, preprocessing, sourceRoot);
        }

        // Separate compilation: `--emit=obj a.c -o a.cs` compiles ONE translation
        // unit to a `.cs` object fragment (no shell/runtime); a later link step
        // merges objects. This is what a CMake/make toolchain calls per file.
        if (emit == EmitKind.Obj)
        {
            if (outputOptions is { } objectLayout && (objectLayout.NestTypes || objectLayout.Runtime != RuntimeProfile.All || objectLayout.DeduplicateInline || objectLayout.PruneUnusedInline || objectLayout.PruneUnusedStatic || objectLayout.DeduplicateStatic || objectLayout.ExportInline is { Count: > 0 } || objectLayout.ExportEnum is { Count: > 0 } || objectLayout.LiteralPool || objectLayout.StateContext))
                throw new CompileException("--nest-types, --runtime, --deduplicate-inline, --deduplicate-static, --export-inline, --export-enum and --literal-pool must be set at link time for objects");
            if (inputPaths.Length != 1)
            {
                Console.Error.WriteLine("dotcc: --emit=obj compiles one .c at a time");
                return 2;
            }
            // Infer -o from the source when omitted: `foo.c` → `foo.cs` in the
            // current dir (clang's `cc -c foo.c` → `foo.o` convention).
            var objOut = outputPath ?? Path.ChangeExtension(Path.GetFileName(inputPaths[0]), ".cs");
            try
            {
                var frag = Compiler.EmitObject(inputPaths[0], includeDirs, defines, dialect, warnings, preprocessing, outputOptions, zigOptions, sourceRoot);
                File.WriteAllText(objOut, frag);
            }
            catch (CompileException ex)
            {
                Console.Error.WriteLine($"dotcc: {ex.Message}");
                return 2;
            }
            // -MD/-MMD: write the header-dependency rule for this TU. The
            // object IS the rule target by default (gcc's `foo.o → foo.d`
            // convention, here `foo.cs → foo.d`); -MT / -MF override both.
            if (genDeps || genDepsNoSystem)
            {
                return WriteDependencyFiles(
                    new[] { inputPaths[0] }, includeSystem: !genDepsNoSystem, depFile, depTargets,
                    defaultTargetFor: _ => objOut,
                    defaultDepPathFor: _ => Path.ChangeExtension(objOut, ".d"),
                    includeDirs, defines, dialect, preprocessing);
            }
            return 0;
        }

        // A `.c` (C) or `.zig` (Zig) input is a source (→ whole-program compile, the
        // default); anything else is a dotcc object fragment (→ link). The object
        // suffix is the build system's choice — CMake's `Generic` platform names them
        // `.obj`, gcc-style `.o`, dotcc-by-hand `.cs` — so we key off "not a source"
        // rather than a fixed object extension. (Compiler.EmitCSharp then dispatches
        // by extension to the C or Zig front-end behind the IFrontend seam.)
        var linking = inputPaths.Length > 0
            && System.Array.TrueForAll(inputPaths, p =>
                !p.EndsWith(".c", System.StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".zig", System.StringComparison.OrdinalIgnoreCase));
        if (linking && sourceRoot is not null)
            throw new CompileException("--source-root requires source emission; it cannot rewrite identities in existing objects. Rebuild objects with one common root, then link without --source-root");
        if (linking && (preprocessing is { HasOverrides: true } or { HasMacroExports: true }))
            throw new CompileException("translation overrides/macro exports require C source; rebuild objects to change their definitions");
        IReadOnlyDictionary<string, string> generatedSources;
        var emitMode = emit.ToEmitMode(libraryMode);
        try
        {
            var sourceGroup = inputPaths.Where(p => p.EndsWith(".c", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".zig", StringComparison.OrdinalIgnoreCase)).ToArray();
            var objectGroup = inputPaths.Except(sourceGroup).ToArray();
            if (objectGroup.Length != 0 && outputOptions?.AggregateData == true)
                throw new CompileException("--aggregate-data requires source emission; rebuild objects with --aggregate-data, then link without it");
            if (sourceGroup.Length != 0 && objectGroup.Length != 0)
            {
                var fragment = Compiler.EmitCSharp(sourceGroup, includeDirs, defines, EmitMode.Object, dialect,
                    warnings: warnings, preprocessing: preprocessing, zigOptions: zigOptions, sourceRoot: sourceRoot);
                var temporary = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(temporary, fragment);
                    generatedSources = Compiler.LinkObjectFiles(objectGroup.Append(temporary).ToArray(), emit: emitMode,
                        debugHeap: debugHeap, imports: imports, className: className, split: split,
                        splitSize: splitSize ?? 262144, namespaceName: namespaceName, overrideReport: preprocessing?.Report, outputOptions: outputOptions);
                }
                finally { File.Delete(temporary); }
            }
            else
            generatedSources = linking
                ? Compiler.LinkObjectFiles(inputPaths, emit: emitMode, debugHeap: debugHeap, imports: imports, className: className, split: split, splitSize: splitSize ?? 262144, namespaceName: namespaceName, overrideReport: preprocessing?.Report, outputOptions: outputOptions)
                : Compiler.EmitCSharpFiles(
                    inputPaths,
                    includeDirs,
                    defines,
                    emit: emitMode,
                    dialect: dialect,
                    debugHeap: debugHeap,
                    imports: imports,
                    warnings: warnings, className: className, split: split, splitSize: splitSize ?? 262144, namespaceName: namespaceName, preprocessing: preprocessing, outputOptions: outputOptions, zigOptions: zigOptions, sourceRoot: sourceRoot);
        }
        catch (CompileException ex)
        {
            Console.Error.WriteLine($"dotcc: {ex.Message}");
            return 2;
        }

        // -MD/-MMD outside obj mode: write one dependency rule per `.c` source
        // (a pure link has no source to scan, so it's skipped). Default target
        // and depfile follow gcc's source-basename `.cs`/`.d` convention; a
        // single -MF names the file when there's one source.
        if (!linking && (genDeps || genDepsNoSystem))
        {
            var sources = inputPaths.Where(p => p.EndsWith(".c", StringComparison.OrdinalIgnoreCase)).ToArray();
            var rc = WriteDependencyFiles(
                sources, includeSystem: !genDepsNoSystem, depFile, depTargets,
                defaultTargetFor: s => Path.ChangeExtension(Path.GetFileName(s), ".cs"),
                defaultDepPathFor: s => Path.ChangeExtension(Path.GetFileName(s), ".d"),
                includeDirs, defines, dialect, preprocessing);
            if (rc != 0) { return rc; }
        }

        var outDir = outputPath ?? "a.out-cs";
        // Assembly name: last component of -o path (clang convention: -o foo → foo.exe)
        var asmName = Path.GetFileName(outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (asmName.Length == 0) asmName = "a.out";
        switch (emit)
        {
            case EmitKind.File:
                // A single file-based program: write to -o when given (the
                // `-o foo.cs` inference), else to stdout (pipe-to-a-.cs).
                if (outputPath is not null)
                {
                    File.WriteAllText(outputPath, generatedSources.Values.Single());
                    Console.Error.WriteLine($"dotcc: wrote {outputPath}");
                }
                else
                {
                    Console.WriteLine(generatedSources.Values.Single());
                }
                return 0;

            case EmitKind.Csproj:
            case EmitKind.Build:
            case EmitKind.ManagedLib:
            {
                Directory.CreateDirectory(outDir);
                var csprojFile = $"{asmName}.csproj";
                Compiler.WriteCSharpFiles(outDir, generatedSources);
                File.WriteAllText(Path.Combine(outDir, csprojFile), Compiler.BuildGeneratedCsproj(libraryMode, asmName, imports.StaticArchives,
                    managedLibrary: emit == EmitKind.ManagedLib, namespaceName: namespaceName));
                Console.Error.WriteLine($"dotcc: wrote {generatedSources.Count} C# source file(s) + {outDir}/{csprojFile}");
                if (imports.StaticArchives.Count > 0)
                {
                    // Static archives link only at NativeAOT publish — even `--emit=build`
                    // (dotnet build) leaves the [DllImport] stubs unresolved at runtime.
                    Console.Error.WriteLine(
                        $"dotcc: note: static native archives ({string.Join(", ", imports.StaticArchives)}) " +
                        $"link at NativeAOT publish — run `dotnet publish -c Release -r <RID>` in {outDir}/");
                }
                if (emit == EmitKind.Build || buildManaged)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "dotnet",
                        WorkingDirectory = outDir,
                    };
                    psi.ArgumentList.Add("build");
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add("Release");
                    using var proc = System.Diagnostics.Process.Start(psi);
                    proc!.WaitForExit();
                    if (proc.ExitCode != 0) { return proc.ExitCode; }
                    var artifactNote = libraryMode
                        ? $"managed .dll at {outDir}/bin/Release/net10.0/{asmName}.dll. Run `dotnet publish -c Release` in {outDir}/ for the native shared library."
                        : emit == EmitKind.ManagedLib ? $"managed library at {outDir}/bin/Release/net10.0/{asmName}.dll; reference it from your C# application."
                        : $"dotnet {outDir}/bin/Release/net10.0/{asmName}.dll [args]";
                    Console.Error.WriteLine($"dotcc: OK. {artifactNote}");
                }
                return 0;
            }

            default:
                return 1;
        }
    }

    /// <summary>
    /// Compile the <c>.c</c> inputs to a WebAssembly-text module and write it to
    /// <c>-o</c> (else stdout). Whole-program, like the default C# path; linking of
    /// pre-compiled wasm objects isn't a thing yet (milestone-2+).
    /// </summary>
    private static int RunWat(
        string[] inputPaths,
        string? outputPath,
        string[] includeDirs,
        string[] defines,
        CDialect dialect,
        WarningFlags warnings, CPreprocessingOptions? preprocessing = null, string? sourceRoot = null)
    {
        var sources = inputPaths.Where(p =>
            p.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ||
            p.EndsWith(".zig", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sources.Length == 0)
        {
            Console.Error.WriteLine("dotcc: error: --target=wat needs .c or .zig source input");
            return 1;
        }
        string wat;
        try
        {
            wat = Compiler.EmitWat(sources, includeDirs, defines, dialect, warnings, preprocessing, sourceRoot);
        }
        catch (CompileException ex)
        {
            Console.Error.WriteLine($"dotcc: {ex.Message}");
            return 2;
        }
        if (outputPath is not null)
        {
            File.WriteAllText(outputPath, wat);
            Console.Error.WriteLine($"dotcc: wrote {outputPath}");
        }
        else
        {
            Console.WriteLine(wat);
        }
        return 0;
    }

    /// <summary>
    /// Build the <c>zig</c> subcommand tree. Today it carries one leaf, <c>zig test</c> — the
    /// zig-CLI-shaped entry that compiles a <c>.zig</c> file's <c>test "…" {}</c> blocks and runs
    /// them (dotcc's own test runner). The rest of zig's CLI (<c>build</c>, <c>cc</c>,
    /// <c>build-exe</c>, <c>run</c>) is deliberate future scope.
    /// </summary>
    private static Command BuildZigCommand()
    {
        var testInputs = new Argument<string[]>("inputs")
        {
            Description = ".zig source files whose `test \"…\" {}` blocks to compile and run.",
            Arity = ArgumentArity.OneOrMore,
        };
        var testCmd = new Command("test", "Compile a .zig file's tests and run them (like `zig test`).")
        {
            testInputs,
        };
        testCmd.SetAction(parse => RunZigTest(parse.GetValue(testInputs) ?? Array.Empty<string>()));
        return new Command("zig", "Zig-specific subcommands (a zig-CLI-shaped surface over dotcc).")
        {
            testCmd,
        };
    }

    /// <summary>
    /// <c>dotcc zig test &lt;files&gt;</c> — emit the inputs' <c>test</c> blocks as a self-contained
    /// file-based test-runner program (<see cref="Compiler.EmitCSharp"/> in test mode), then compile
    /// and run it via <c>dotnet run</c>, forwarding its exit code (0 = all tests passed). Running from
    /// the CLI is deliberate CLI-tool territory (like <c>--emit=build</c>'s <c>dotnet build</c>) — the
    /// library never spawns a process.
    /// </summary>
    private static int RunZigTest(string[] inputPaths)
    {
        var zig = inputPaths
            .Where(p => p.EndsWith(".zig", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (zig.Length == 0)
        {
            Console.Error.WriteLine("dotcc: error: `zig test` needs at least one .zig input file");
            return 1;
        }
        string program;
        try
        {
            program = Compiler.EmitCSharp(zig, emit: EmitMode.File, testMode: true);
        }
        catch (CompileException ex)
        {
            Console.Error.WriteLine($"dotcc: {ex.Message}");
            return 2;
        }
        // The emitted File program is self-contained (`#:property AllowUnsafeBlocks=true` + the
        // spliced runtime), so a loose `.cs` runs directly via .NET 10 file-based-app support.
        var tmp = Path.Combine(Path.GetTempPath(), $"dotcc-zigtest-{Guid.NewGuid():N}.cs");
        File.WriteAllText(tmp, program);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = "dotnet" };
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add(tmp);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                Console.Error.WriteLine("dotcc: error: could not start `dotnet run` for the test runner");
                return 2;
            }
            proc.WaitForExit();
            return proc.ExitCode;
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>
    /// Write a Make-format dependency file (<c>-MD</c>/<c>-MMD</c>) for each
    /// source. The rule target(s) come from <c>-MT</c> (or
    /// <paramref name="defaultTargetFor"/>); the output path from a single
    /// <c>-MF</c> (or <paramref name="defaultDepPathFor"/>). With multiple
    /// sources and no <c>-MF</c>, each gets its own default <c>.d</c> so the
    /// rules don't clobber one another.
    /// </summary>
    private static int WriteDependencyFiles(
        string[] sourcePaths,
        bool includeSystem,
        string? depFile,
        string[] depTargets,
        Func<string, string> defaultTargetFor,
        Func<string, string> defaultDepPathFor,
        string[] includeDirs,
        string[] defines,
        CDialect dialect, CPreprocessingOptions? preprocessing = null)
    {
        foreach (var src in sourcePaths)
        {
            var targets = depTargets.Length > 0 ? depTargets : new[] { defaultTargetFor(src) };
            var path = depFile is not null && sourcePaths.Length == 1
                ? depFile
                : defaultDepPathFor(src);
            try
            {
                var rule = Compiler.EmitDependencyRule(src, targets, includeSystem, includeDirs, defines, dialect, preprocessing?.WithoutReport());
                File.WriteAllText(path, rule);
            }
            catch (CompileException ex)
            {
                Console.Error.WriteLine($"dotcc: {ex.Message}");
                return 2;
            }
        }
        return 0;
    }
}
