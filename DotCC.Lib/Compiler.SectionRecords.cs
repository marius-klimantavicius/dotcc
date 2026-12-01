using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotCC.Backends;
using DotCC.Ir;

namespace DotCC;

public static partial class Compiler
{
    private const string DeferredGnuErrorPrefix = "/*__dotcc_gnu_error:";

    // A standalone, argument-free call can turn into a runtime trap without
    // dropping operand effects or manufacturing a return value for the call.
    // Other GNU errors retain their ordinary link-time diagnostic.
    private static readonly Regex StandaloneGnuGuard = new(
        @"(?m)^([ \t]*)/\*__dotcc_gnu_error:([A-Za-z0-9+/=]+)\*/@?[A-Za-z_][A-Za-z_0-9]*\(\);[ \t]*$",
        RegexOptions.CultureInvariant);

    private static string TrapDeferredGnuGuards(string source)
        => !source.Contains(DeferredGnuErrorPrefix, StringComparison.Ordinal) ? source : StandaloneGnuGuard.Replace(source, match =>
        {
            string payload = match.Groups[2].Value;
            try { _ = Convert.FromBase64String(payload); }
            catch (FormatException) { throw new CompileException("Invalid GNU call diagnostic in object"); }
            return match.Groups[1].Value + "throw new global::System.InvalidOperationException("
                + "global::System.Text.Encoding.UTF8.GetString(global::System.Convert.FromBase64String(\"" + payload + "\")));";
        });

    internal static string DeferredGnuError(string diagnostic) => DeferredGnuErrorPrefix
        + Convert.ToBase64String(Encoding.UTF8.GetBytes(diagnostic)) + "*/";

    private static void CollectDeferredGnuErrors(string source, HashSet<string> diagnostics)
    {
        int position = 0;
        while ((position = source.IndexOf(DeferredGnuErrorPrefix, position, StringComparison.Ordinal)) >= 0)
        {
            int start = position + DeferredGnuErrorPrefix.Length;
            var end = source.IndexOf("*/", start, StringComparison.Ordinal);
            if (end < 0) throw new CompileException("Invalid GNU call diagnostic in object");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(source[start..end]); }
            catch (FormatException) { throw new CompileException("Invalid GNU call diagnostic in object"); }
            diagnostics.Add(Encoding.UTF8.GetString(bytes));
            position = end + 2;
        }
    }
    private const string SectionPlacementPrefix = "//!!dotcc-obj c-section:";
    private const string RamDataPrefix = "//!!dotcc-obj c-data:";
    private const string RamDataVersion = "//!!dotcc-obj ram-data:1";

    private static bool IsSectionPlacementRecord(string line) => line == RamDataVersion
        || line.StartsWith(SectionPlacementPrefix, StringComparison.Ordinal)
        || line.StartsWith(RamDataPrefix, StringComparison.Ordinal);
    private const string SectionBaseMember = "__dotccSectionBase";
    private const string SectionInitMethod = "__dotccInitializeSections";

    private sealed record PlacedData(ulong Offset, ulong Size, int Alignment);

    private sealed record SectionImage(ulong End, int Alignment, IReadOnlyDictionary<string, PlacedData> Data,
        IReadOnlyDictionary<string, ulong> Offsets, IReadOnlySet<string> Discarded)
    {
        internal bool HasSymbol(string name) => Offsets.ContainsKey(name.TrimStart('@'));
        internal bool Discards(string name) => Discarded.Contains(name.TrimStart('@'));

        internal IReadOnlyList<CSharpGlobalSource> PlaceGlobals(IReadOnlyList<CSharpGlobalSource> globals,
            IReadOnlyDictionary<string, CSharpSectionStorage> externs, string owner)
        {
            var pending = new HashSet<string>(Data.Keys, StringComparer.Ordinal);
            var placed = new List<CSharpGlobalSource>(globals.Count + externs.Count);
            foreach (var global in globals)
            {
                if (!Data.TryGetValue(global.Name, out var location)) { placed.Add(global); continue; }
                pending.Remove(global.Name);
                var storage = global.SectionStorage
                    ?? throw new CompileException($"Section storage for '{global.Name}' is unsupported or missing");
                var member = StorageMember(global.Name, storage, location.Offset, owner);
                var initializer = global.Initializer;
                if (storage.Array)
                    initializer = string.Join("\n", initializer.Split('\n')
                        .Where(line => !line.StartsWith(StaticStorageInitializers.AllocationMarker, StringComparison.Ordinal)));
                placed.Add(global with { Field = "", StaticMembers = member, Initializer = initializer, InSectionImage = true });
            }
            if (pending.Count != 0)
                throw new CompileException($"Section placement has no data definitions for {string.Join(", ", pending)}");
            var definitions = new HashSet<string>(globals.Select(global => global.Name), StringComparer.Ordinal);
            foreach (var (name, storage) in externs)
            {
                if (definitions.Contains(name)) continue;
                var offset = Offsets[name.TrimStart('@')];
                if (offset > End) throw new CompileException($"Linker symbol '{name}' is beyond _end");
                placed.Add(new(name, "", "", "", StorageMember(name, storage, offset, owner), InSectionImage: true));
            }
            return placed;
        }

        private static string StorageMember(string name, CSharpSectionStorage storage, ulong offset, string owner)
        {
            var pointer = $"(global::{owner}.{SectionBaseMember} + {offset.ToString(CultureInfo.InvariantCulture)}UL)";
            // GNU C allows extern void linker labels used only by address.
            // A byte lvalue gives those labels the same address in C#.
            var type = storage.Type == "void" ? "byte" : storage.Type;
            return storage.Array
                ? $"    public static unsafe {type} {name} => ({type}){pointer};\n"
                : $"    public static unsafe ref {type} {name} => ref *({type}*){pointer};\n";
        }
    }

    private static SectionImage? ReadSectionImage(IReadOnlyList<string> texts, IReadOnlyList<string> paths, string? layoutPath,
        HashSet<(int Object, string Name)> discardedWeakData)
    {
        if (layoutPath is null)
        {
            RequireDefaultLinkerSections(texts, paths);
            return null;
        }
        var offsets = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var discarded = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(layoutPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new CompileException("Section layout must be a JSON object");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                bool parsed = property.Value.ValueKind == JsonValueKind.Null
                    ? !offsets.ContainsKey(property.Name) && discarded.Add(property.Name)
                    : !discarded.Contains(property.Name) && property.Value.TryGetUInt64(out var offset)
                        && offsets.TryAdd(property.Name, offset);
                if (!parsed)
                    throw new CompileException($"Invalid offset for '{property.Name}' in section layout");
            }
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            throw new CompileException($"Could not read section layout '{layoutPath}': {error.Message}", error);
        }
        if (!offsets.TryGetValue("_end", out var end) || end == 0)
            throw new CompileException("Section layout must supply a nonzero _end address");

        var data = new Dictionary<string, PlacedData>(StringComparer.Ordinal);
        for (var index = 0; index < texts.Count; index++)
        {
            foreach (var line in texts[index].Split('\n'))
            {
                var prefix = line.StartsWith(SectionPlacementPrefix, StringComparison.Ordinal) ? SectionPlacementPrefix
                    : line.StartsWith(RamDataPrefix, StringComparison.Ordinal) ? RamDataPrefix : null;
                if (prefix is null) continue;
                var fields = line[prefix.Length..].Split(' ');
                if (fields.Length < 4 || fields[0] is not ("function" or "data") || fields[1] is not ("declaration" or "definition"))
                    throw new CompileException($"Invalid GNU section placement in object '{paths[index]}'");
                // Managed procedures have their usual CLR addresses; only data
                // sections occupy the supplied RAM image.
                if (fields[0] != "data" || fields[1] != "definition") continue;
                var name = fields[2];
                if (discarded.Contains(name.TrimStart('@')) || discardedWeakData.Contains((index, name))) continue;
                if (fields.Length != 6 || !ulong.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                    || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var alignment)
                    || alignment <= 0 || (alignment & (alignment - 1)) != 0
                    || !offsets.TryGetValue(name.TrimStart('@'), out var address) || address > end
                    || size > end - address || (address & (uint)(alignment - 1)) != 0
                    || !data.TryAdd(name, new(address, size, alignment)))
                    throw new CompileException($"Missing or invalid RAM section placement for '{name}' in '{paths[index]}'");
            }
        }
        ulong previousEnd = 0;
        foreach (var (name, location) in data.OrderBy(pair => pair.Value.Offset).Where(pair => pair.Value.Size != 0))
        {
            if (location.Offset < previousEnd) throw new CompileException($"Section placement overlaps at '{name}'");
            previousEnd = location.Offset + location.Size;
        }
        return new(end, data.Values.Select(item => item.Alignment).DefaultIfEmpty(1).Max(), data, offsets, discarded);
    }

    private static void RequireDefaultLinkerSections(IReadOnlyList<string> texts, IReadOnlyList<string> paths)
    {
        if (!texts.Any(text => text.Contains(SectionPlacementPrefix, StringComparison.Ordinal))) return;
        var declarations = new List<(string Symbol, bool Function, string Path)>();
        var functions = new HashSet<string>(StringComparer.Ordinal);
        var globals = new HashSet<string>(StringComparer.Ordinal);
        const string globalPrefix = "//!!dotcc-obj global-def:";
        for (var index = 0; index < texts.Count; index++)
        {
            foreach (var line in texts[index].Split('\n'))
            {
                if (line.StartsWith(FragFunction, StringComparison.Ordinal)) functions.Add(line[FragFunction.Length..]);
                else if (line.StartsWith(globalPrefix, StringComparison.Ordinal)) globals.Add(line[globalPrefix.Length..]);
                else if (line.StartsWith(SectionPlacementPrefix, StringComparison.Ordinal))
                {
                    var fields = line[SectionPlacementPrefix.Length..].Split(' ', 4);
                    if (fields.Length != 4 || fields[0] is not ("data" or "function")
                        || fields[1] is not ("declaration" or "definition"))
                        throw new CompileException($"Invalid GNU section placement in object '{paths[index]}'");
                    if (fields[1] == "definition")
                        throw new CompileException($"Object '{paths[index]}' requires a linker that handles GNU section placement");
                    declarations.Add((fields[2], fields[0] == "function", paths[index]));
                }
            }
        }
        foreach (var declaration in declarations)
            if ((declaration.Function ? functions : globals).Contains(declaration.Symbol))
                throw new CompileException($"Object '{declaration.Path}' requires a linker that handles GNU section placement");
    }

    private static string SerializeSectionPlacements(IrBuilder unit, bool ramData)
    {
        if (unit.SectionSymbols.Count == 0 && !ramData) return "";
        var definitions = unit.Globals.Select(g => g.Sym).Concat(unit.Functions.Select(f => f.Sym))
            .Where(symbol => symbol.LinkSection is not null).ToList();
        var defined = new HashSet<Symbol>(definitions, ReferenceEqualityComparer.Instance);
        var flexibleSizes = unit.Globals.Where(global => global.Init is FlexibleAggregateInit)
            .ToDictionary(global => global.Sym, global => unit.FlexibleObjectSize(global));
        var result = new StringBuilder();
        if (ramData) result.Append(RamDataVersion).Append('\n');
        foreach (var symbol in definitions.Concat(unit.SectionSymbols.Where(symbol => !defined.Contains(symbol))))
        {
            Append(SectionPlacementPrefix, symbol, symbol.LinkSection!, defined.Contains(symbol));
        }
        if (ramData)
            foreach (var global in unit.Globals.Where(global => global.Sym.LinkSection is null))
            {
                var type = global.Sym.Type;
                var readOnly = type.IsConst || type.Unqualified is CType.Array { FlatElement.IsConst: true };
                var section = readOnly ? ".rodata"
                    : global.Init is null or PinnedArray { Elems: null } ? ".bss" : ".data";
                Append(RamDataPrefix, global.Sym, section, true);
            }
        return result.ToString();

        void Append(string prefix, Symbol symbol, string section, bool hasDefinition)
        {
            result.Append(prefix)
                .Append(symbol.Kind == SymKind.Func ? "function" : "data").Append(' ')
                .Append(hasDefinition ? "definition" : "declaration").Append(' ')
                .Append(symbol.TargetName).Append(' ')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(section)));
            if (hasDefinition && symbol.Kind != SymKind.Func)
            {
                long? size = flexibleSizes.TryGetValue(symbol, out long extent) ? extent : unit.SizeOfConst(symbol.Type);
                result.Append(' ').Append(size?.ToString(CultureInfo.InvariantCulture) ?? "-")
                    .Append(' ').Append(Math.Max(symbol.Alignment, unit.AlignOfConst(symbol.Type)).ToString(CultureInfo.InvariantCulture));
            }
            result.Append('\n');
        }
    }
}
