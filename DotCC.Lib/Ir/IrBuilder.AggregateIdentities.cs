using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    internal IReadOnlyDictionary<string, string>? AggregateNames { get; set; }
    private readonly HashSet<string> _taggedAggregates = new(StringComparer.Ordinal);
    internal Dictionary<string, string> GeneratedAggregateOrigins { get; } = new(StringComparer.Ordinal);
    // Execution lowering historically decays an incomplete extern array to a
    // pointer (and uses zero for an omitted outer row bound). Keep its actual
    // declaration type separately for cross-TU C compatibility, without changing
    // that lowering or confusing an explicit GNU [0] with an omitted bound.
    private readonly Dictionary<Symbol, CType> _externalArrayLinkageTypes = new();
    private readonly Stack<Dictionary<string, string>> _aggregateScopes = new();
    private int _scopedAggregateSequence;

    private void EnterCScope()
    {
        _symbols.EnterScope();
        _aggregateScopes.Push(new(StringComparer.Ordinal));
    }

    private void ExitCScope()
    {
        _aggregateScopes.Pop();
        _symbols.ExitScope();
    }

    private string DeclareAggregateTag(string tag)
    {
        if (!_aggregateScopes.TryPeek(out var local)) return AggregateName(tag);
        if (local.TryGetValue(tag, out var name)) return name;
        name = $"__dotcc_tag_{_scopedAggregateSequence++}_{tag}";
        local.Add(tag, name);
        return name;
    }

    private string FindAggregateTag(string tag)
    {
        foreach (var local in _aggregateScopes)
            if (local.TryGetValue(tag, out var name)) return name;
        return AggregateName(tag);
    }

    private readonly HashSet<string> _forwardEnumTags = new(StringComparer.Ordinal);

    private CType ResolveEnumTag(string tag, bool declaresTag = false)
    {
        var name = declaresTag ? DeclareAggregateTag(tag) : FindAggregateTag(tag);
        if (_enumTypes.TryGetValue(name, out var type)) return type;
        _forwardEnumTags.Add(name);
        _taggedAggregates.Add(name);
        return new CType.Enum(name, CType.Int);
    }

    private string AggregateName(string name)
    {
        string relocated = AggregateNames?.GetValueOrDefault(name, name) ?? name;
        if (relocated != name) GeneratedAggregateOrigins[relocated] = name;
        return relocated;
    }

    internal Dictionary<string, ObjectAggregateMetadata> IdentityMetadata() => Types
        .Select(t => (t.Name, Shape: ObjectAggregateMetadata.From(t)))
        .Concat(Enums.Select(e => (e.Name, Shape: AggregateIdentities.EnumShape(e))))
        .ToDictionary(p => p.Name, p => p.Shape, StringComparer.Ordinal);

    internal IReadOnlyList<AggregateIdentity> AggregateIdentityGraph(IReadOnlySet<string>? usedFunctionAddresses = null,
        bool compactDeclarations = false)
    {
        var definitions = Types.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var enums = Enums.ToDictionary(e => e.Name, StringComparer.Ordinal);
        bool Defined(string name) => definitions.ContainsKey(name) || enums.ContainsKey(name);
        var exposed = new HashSet<string>(StringComparer.Ordinal);
        void Expose(string name)
        {
            if (!Defined(name) || !exposed.Add(name) || !definitions.TryGetValue(name, out var type)) return;
            foreach (var field in type.Fields)
                foreach (var dependency in AggregateIdentities.References(field.Type)) Expose(dependency);
        }
        // Object emission supplies the backend's actual function-address uses.
        // A prototype used only by typeof does not bind that external symbol;
        // its types still belong to this translation unit. Keep definitions,
        // direct calls (including variadic/runtime calls), and address uses as
        // linkage roots. Earlier discovery passes remain conservative until
        // address-use information is available. All global declarations retain
        // their contracts, including extern arrays and callback-valued objects.
        var functions = FunctionPointerCandidates.Where(s => s.Storage != Storage.Static).ToArray();
        var definedFunctions = Functions.Select(f => f.Sym).ToHashSet();
        var symbols = functions.Where(s => usedFunctionAddresses == null || definedFunctions.Contains(s)
                || _referencedFuncs.Contains(s.Name) || usedFunctionAddresses.Contains(s.TargetName))
            .Concat(Globals.Select(g => g.Sym).Where(s => !_internalGlobals.Contains(s)))
            .Concat(_symbols.FileScopeSymbols.Where(s => s.Kind == SymKind.Var && !_internalGlobals.Contains(s)))
            .DistinctBy(s => s.TargetName).ToArray();
        foreach (var symbol in symbols)
            foreach (var name in AggregateIdentities.References(symbol.Type)) Expose(name);
        // Unused prototypes do not bind their complete external signatures.
        // Keep declaration evidence for each referenced tag instead: matching
        // symbol/tag pairs constrain that tag and its position in the signature,
        // while distinct private/public tags remain independent for typeof.
        var reachableByRoots = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] ReferencedDeclarations(string[] roots)
        {
            var key = string.Join(",", roots);
            if (reachableByRoots.TryGetValue(key, out var reachable)) return reachable;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            void Visit(string name)
            {
                if (!Defined(name) || !visited.Add(name) || !definitions.TryGetValue(name, out var definition)) return;
                foreach (var field in definition.Fields)
                    foreach (var dependency in AggregateIdentities.References(field.Type)) Visit(dependency);
            }
            foreach (var name in roots) Visit(name);
            var result = visited.Order(StringComparer.Ordinal).ToArray();
            reachableByRoots.Add(key, result);
            return result;
        }
        IEnumerable<AggregateLinkageContract> Declarations(Symbol symbol)
        {
            var roots = AggregateIdentities.References(symbol.Type).Where(Defined).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            var reachable = ReferencedDeclarations(roots);
            // Large public headers reach hundreds of tags per prototype. Use
            // the existing grouped representation to avoid repeating the same
            // projected signature once for every transitively reachable tag.
            if (!compactDeclarations && reachable.Length < 64)
            {
                foreach (var name in reachable)
                    yield return AggregateIdentities.DeclarationContract(symbol.TargetName, symbol.Type, name, enums.GetValueOrDefault(name)?.Underlying);
                yield break;
            }
            foreach (var name in roots)
                yield return AggregateIdentities.DeclarationContract(symbol.TargetName, symbol.Type, name, enums.GetValueOrDefault(name)?.Underlying);
            // A tag absent from the signature has the same erased type
            // projection as other reachable tags with this enum backing type.
            foreach (var group in reachable.Except(roots, StringComparer.Ordinal).GroupBy(name => enums.GetValueOrDefault(name)?.Underlying))
            {
                var contract = AggregateIdentities.DeclarationContract(symbol.TargetName, symbol.Type, "", group.Key);
                yield return contract with { References = group.ToArray() };
            }
        }
        var declarations = functions.DistinctBy(s => s.TargetName).SelectMany(Declarations).ToArray();
        foreach (var declaration in declarations)
            foreach (var name in declaration.References) Expose(name);
        var nodes = Types.Select(t => new AggregateIdentity(t.Name, GeneratedAggregateOrigins.GetValueOrDefault(t.Name, t.Name), _taggedAggregates.Contains(t.Name),
            exposed.Contains(t.Name), t.Fields.SelectMany(f => AggregateIdentities.References(f.Type))
                .Where(Defined).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            ObjectAggregateMetadata.From(t)))
            .Concat(Enums.Select(e => new AggregateIdentity(e.Name, GeneratedAggregateOrigins.GetValueOrDefault(e.Name, e.Name),
                _taggedAggregates.Contains(e.Name), exposed.Contains(e.Name), [], AggregateIdentities.EnumShape(e), IsEnum: true))).ToArray();
        var roots = symbols.Select(s =>
        {
            var contract = AggregateIdentities.LinkageContract(s.TargetName, _externalArrayLinkageTypes.GetValueOrDefault(s, s.Type));
            return contract with { Type = (s.Kind == SymKind.Func ? "function|" : "object|") + contract.Type,
                References = contract.References.Where(Defined).ToArray() };
        }).Where(c => c.References.Length != 0).ToArray();
        return new AggregateIdentitySet(nodes, roots) { Declarations = declarations };
    }
}
