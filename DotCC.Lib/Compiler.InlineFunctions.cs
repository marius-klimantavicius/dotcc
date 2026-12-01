using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DotCC;

public static partial class Compiler
{
    private static bool UsesInlineOptions(CSharpOutputOptions? options) =>
        options?.DeduplicateStatic == true || options?.DeduplicateInline == true || options?.PruneUnusedInline == true || options?.PruneUnusedStatic == true || options?.ExportInline is { Count: > 0 };

    private sealed record InlineOutput(string Functions, IReadOnlyList<CSharpFunctionSource> Parts,
        IReadOnlyDictionary<string, string> Types, IReadOnlyList<Backends.CSharpGlobalSource> Globals);

    // For large RAM images, discard unreachable static inlines before joining
    // their bodies and metadata across all objects. No other translation unit
    // can call these names. Address uses and file-scope initialization remain
    // roots. Inline exports and cross-object deduplication use the full graph.
    private static string PruneFileLocalFunctions(string source, bool includeNonInline)
    {
        const string functionSection = "\n" + FragSect + "functions\n";
        const string addressPrefix = "//!!dotcc-obj function-address:";
        const string pointerPrefix = FragType + FunctionPointerNames.TypeKeyPrefix;
        int headerEnd = source.IndexOf(functionSection, StringComparison.Ordinal);
        if (headerEnd < 0) return source;
        int start = headerEnd + functionSection.Length;
        if (!source.AsSpan(start).StartsWith(FragFunction, StringComparison.Ordinal)) return source;

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var header = source[..start];
        foreach (var line in header.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(InlineFunctionMetadata.Prefix, StringComparison.Ordinal))
            {
                var (name, info) = InlineFunctionMetadata.Parse(line.ToString());
                if (info.IsStatic && (includeNonInline || info.IsInline) && !info.AddressUsed) candidates.Add(name);
            }
            else if (line.StartsWith(addressPrefix, StringComparison.Ordinal))
                pending.Push(line[addressPrefix.Length..].ToString());
        }
        if (candidates.Count == 0) return source;
        foreach (var name in InlineFunctionReferences.ReferencedSymbols(header)) pending.Push(name);

        var functions = new Dictionary<string, (int Start, int End)>(StringComparer.Ordinal);
        int position = start;
        while (position < source.Length)
        {
            int nameEnd = source.IndexOf('\n', position);
            if (nameEnd < 0) return source;
            var name = source[(position + FragFunction.Length)..nameEnd];
            int next = source.IndexOf("\n" + FragFunction, nameEnd, StringComparison.Ordinal);
            int end = next < 0 ? source.Length : next + 1;
            if (!functions.TryAdd(name, (position, end))) return source;
            if (!candidates.Contains(name)) pending.Push(name);
            position = end;
        }
        // Retain metadata for entries with no body so the ordinary linker
        // can diagnose malformed input even when a function was never called.
        candidates.IntersectWith(functions.Keys);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var name))
        {
            if (!visited.Add(name) || !functions.TryGetValue(name, out var body)) continue;
            candidates.Remove(name);
            foreach (var reference in InlineFunctionReferences.ReferencedSymbols(source[body.Start..body.End]))
                pending.Push(reference);
        }
        if (candidates.Count == 0) return source;

        var result = new StringBuilder();
        bool skipPointer = false;
        foreach (var line in header.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(InlineFunctionMetadata.Prefix, StringComparison.Ordinal))
            {
                var metadata = line[InlineFunctionMetadata.Prefix.Length..];
                if (candidates.Contains(metadata[..metadata.IndexOf(' ')].ToString())) continue;
            }
            if (line.StartsWith(FragDef, StringComparison.Ordinal) && candidates.Contains(line[FragDef.Length..].ToString())) continue;
            if (line.StartsWith(FragType, StringComparison.Ordinal) || line.StartsWith(FragSect, StringComparison.Ordinal))
                skipPointer = line.StartsWith(pointerPrefix, StringComparison.Ordinal)
                    && candidates.Contains(line[pointerPrefix.Length..].ToString());
            if (!skipPointer) result.Append(line).Append('\n');
        }
        foreach (var (name, (first, end)) in functions.OrderBy(pair => pair.Value.Start))
            if (!candidates.Contains(name)) result.Append(source, first, end - first);
        return result.ToString();
    }

    // The source backend creates a typed pointer accessor for every address
    // use before dead helper pruning. An address mentioned only by discarded
    // code imposes no external link requirement. Preserve explicit host roots.
    private static InlineOutput RemoveUnreferencedExternalAddresses(InlineOutput image,
        HashSet<string> definitions, HashSet<string> requested)
    {
        const string prefix = FunctionPointerNames.TypeKeyPrefix;
        var unused = image.Types.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key[prefix.Length..]).Where(name => !definitions.Contains(name) && !requested.Contains(name))
            .ToHashSet(StringComparer.Ordinal);
        if (unused.Count == 0) return image;
        // Relocatable C# spells every canonical address through this alias.
        // An authored lookalike can only retain an additional declaration.
        void KeepUses(string text)
        {
            const string owner = "DotCcPointers.";
            int at = 0;
            while ((at = text.IndexOf(owner, at, StringComparison.Ordinal)) >= 0)
            {
                int start = at += owner.Length;
                while (at < text.Length && (char.IsAsciiLetterOrDigit(text[at]) || text[at] is '_' or '@')) ++at;
                unused.Remove(text[start..at]);
            }
        }
        foreach (var part in image.Parts) KeepUses(part.Text);
        foreach (var declaration in image.Types.Values) KeepUses(declaration);
        foreach (var global in image.Globals)
        {
            KeepUses(global.Initializer);
            KeepUses(global.Field);
            KeepUses(global.ThreadField);
            KeepUses(global.StaticMembers);
        }
        var types = image.Types.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var name in unused) types.Remove(prefix + name);
        return image with { Types = types };
    }

    private static InlineOutput ProcessInlineFunctions(IReadOnlyList<CSharpFunctionSource> sources,
        IReadOnlyDictionary<string, InlineFunctionMetadata> metadata, IReadOnlyDictionary<string, string> types,
        IReadOnlyList<Backends.CSharpGlobalSource> globals, CSharpOutputOptions? options, IEnumerable<string> globalNames)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        bool enabled = UsesInlineOptions(options);
        bool CanDeduplicate(InlineFunctionMetadata function) => function.IsStatic
            && (options?.DeduplicateStatic == true || function.IsInline && options?.DeduplicateInline == true);
        bool IsCandidate(InlineFunctionMetadata function) => CanDeduplicate(function)
            || function.IsInline && options?.ExportInline is { Count: > 0 };
        if (options?.DeduplicateStatic == true || options?.DeduplicateInline == true || options?.ExportInline is { Count: > 0 })
        {
            var entries = metadata.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
            // Start with typed body equivalence, then refine by the identities of
            // bound callees. Refinement only splits, so recursive groups converge.
            // Unproven/address-used/external definitions remain unique identities.
            var bases = entries.ToDictionary(p => p.Key, p =>
                IsCandidate(p.Value) && p.Value.IsStatic && p.Value.Shape != "-" && !p.Value.AddressUsed
                    ? "shape:" + p.Value.Shape : "identity:" + p.Key, StringComparer.Ordinal);
            static Dictionary<string, int> Partition(IEnumerable<KeyValuePair<string, string>> keys)
            {
                var groups = new Dictionary<string, int>(StringComparer.Ordinal);
                var result = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (name, key) in keys)
                {
                    if (!groups.TryGetValue(key, out int group)) groups.Add(key, group = groups.Count);
                    result.Add(name, group);
                }
                return result;
            }
            var partition = Partition(bases);
            while (true)
            {
                var next = Partition(entries.Select(p => new KeyValuePair<string, string>(p.Key,
                    partition[p.Key] + ":" + string.Join(";", p.Value.Dependencies.Select(d =>
                        partition.TryGetValue(d, out var group) ? "group:" + group : "symbol:" + d)))));
                if (entries.All(p => next[p.Key] == partition[p.Key])) break;
                partition = next;
            }
            var groups = entries.GroupBy(p => partition[p.Key]).ToArray();
            var representatives = groups.ToDictionary(g => g.Key, g => g
                .OrderBy(p => p.Key == EmitHelpers.Id(p.Value.OriginalName) ? 0 : 1)
                .ThenBy(p => p.Key, StringComparer.Ordinal).First().Key);
            var selectors = (options?.ExportInline ?? Array.Empty<string>()).Select(pattern =>
                (Pattern: pattern, Selector: new InlineExportSelector(pattern))).ToArray();
            foreach (var (pattern, selector) in selectors)
                if (!entries.Any(p => p.Value.IsInline && selector.Matches(p.Value.OriginalName, p.Key)))
                    throw new CompileException("--export-inline pattern '" + pattern + "' matched no inline definitions");
            var occupied = new HashSet<string>(globalNames.Concat(types.Keys), StringComparer.Ordinal);
            // A single proven implementation no longer belongs to one TU.
            // Give it the original spelling when that spelling is unambiguous.
            // Explicit exports below still diagnose rather than silently skip a
            // requested name, and can name a single unmerged implementation.
            if (options?.DeduplicateInline == true || options?.DeduplicateStatic == true)
                foreach (var original in entries.Where(p => CanDeduplicate(p.Value)).GroupBy(p => p.Value.OriginalName))
                {
                    var candidates = original.Select(p => partition[p.Key]).Distinct().ToArray();
                    if (candidates.Length != 1 || original.Any(p => !p.Value.IsStatic
                        || p.Value.Shape == "-" || p.Value.AddressUsed)) continue;
                    var representative = representatives[candidates[0]];
                    var cleanName = EmitHelpers.Id(original.Key);
                    if (!occupied.Contains(cleanName) && !sources.Any(s => s.Name == cleanName && s.Name != representative))
                        names[representative] = cleanName;
                }
            foreach (var original in entries.Where(p => p.Value.IsInline && selectors.Any(s => s.Selector.Matches(p.Value.OriginalName, p.Key)))
                         .GroupBy(p => p.Value.OriginalName))
            {
                var candidates = original.Select(p => partition[p.Key]).Distinct().ToArray();
                if (candidates.Length != 1)
                    throw new CompileException("ambiguous --export-inline '" + original.Key
                        + "': definitions differ or depend on distinct state/function addresses; select a provider with original=bound-symbol");
                var representative = representatives[candidates[0]];
                var exportName = EmitHelpers.Id(original.Key);
                if (occupied.Contains(exportName) || sources.Any(s => s.Name == exportName && s.Name != representative))
                    throw new CompileException("--export-inline name '" + original.Key + "' conflicts with an existing declaration");
                names[representative] = exportName;
            }
            if (options?.DeduplicateInline == true || options?.DeduplicateStatic == true)
                foreach (var group in groups)
                {
                    var representative = representatives[group.Key];
                    var target = names.GetValueOrDefault(representative, representative);
                    foreach (var entry in group.Where(p => p.Key != representative && CanDeduplicate(p.Value)))
                    { names[entry.Key] = target; removed.Add(entry.Key); }
                }
        }
        var retained = sources.Where(s => !removed.Contains(s.Name)).ToArray();
        if (options is { PruneUnusedInline: true } or { PruneUnusedStatic: true })
        {
            // Header-only static inlines are not library exports. Retaining an
            // uncalled helper would impose its external imports on consumers.
            // Follow explicit bound-symbol relocations, including bodies whose
            // typed equivalence proof is unavailable; never infer references
            // from arbitrary C# identifiers or string contents.
            var graph = retained.ToDictionary(s => names.GetValueOrDefault(s.Name, s.Name),
                s => InlineFunctionReferences.ReferencedSymbols(s.Text)
                    .Select(name => names.GetValueOrDefault(name, name)).ToArray(), StringComparer.Ordinal);
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            var exports = (options.ExportInline ?? Array.Empty<string>()).Select(pattern => new InlineExportSelector(pattern)).ToArray();
            foreach (var source in sources)
                if (!metadata.TryGetValue(source.Name, out var entry) || !entry.IsStatic || !entry.IsInline && !options.PruneUnusedStatic
                    || entry.AddressUsed || exports.Any(selector => selector.Matches(entry.OriginalName, source.Name)))
                    pending.Push(names.GetValueOrDefault(source.Name, source.Name));
            while (pending.TryPop(out var current))
                if (reachable.Add(current) && graph.TryGetValue(current, out var dependencies))
                    foreach (var dependency in dependencies) pending.Push(dependency);
            foreach (var source in retained)
                if (!reachable.Contains(names.GetValueOrDefault(source.Name, source.Name))) removed.Add(source.Name);
        }
        var parts = sources.Where(s => !removed.Contains(s.Name)).Select(s =>
            new CSharpFunctionSource(names.GetValueOrDefault(s.Name, s.Name), InlineFunctionReferences.Rewrite(s.Text, names))).ToArray();
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in types)
        {
            if (key.StartsWith(FunctionPointerNames.TypeKeyPrefix, StringComparison.Ordinal)
                && removed.Contains(key[FunctionPointerNames.TypeKeyPrefix.Length..])) continue;
            // Older objects may contain automatic public pointer properties.
            // Retain translated and explicitly requested host address uses.
            if (enabled && key.StartsWith(FunctionPointerNames.TypeKeyPrefix, StringComparison.Ordinal)
                && metadata.TryGetValue(key[FunctionPointerNames.TypeKeyPrefix.Length..], out var function)
                && IsCandidate(function) && !function.AddressUsed) continue;
            declarations.Add(key, InlineFunctionReferences.Rewrite(text, names));
        }
        return new(string.Join("\n\n", parts.Select(p => p.Text)), parts, declarations,
            globals.Select(global => global with {
                Field = InlineFunctionReferences.Rewrite(global.Field, names),
                Initializer = InlineFunctionReferences.Rewrite(global.Initializer, names),
                ThreadField = InlineFunctionReferences.Rewrite(global.ThreadField, names),
                StaticMembers = InlineFunctionReferences.Rewrite(global.StaticMembers, names),
            }).ToArray());
    }
}
