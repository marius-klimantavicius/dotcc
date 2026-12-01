using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC;

public static partial class Compiler
{
    private const string FragWeakFunction = "//!!dotcc-obj weak-function:";
    private const string FragWeakReference = "//!!dotcc-obj weak-reference:";
    private const string FragWeakData = "//!!dotcc-obj weak-data:";
    private const string FragGlobalDefinition = "//!!dotcc-obj global-def:";

    private static HashSet<(int Object, string Name)> ResolveWeakObjectSymbols(IReadOnlyList<string> texts,
        IReadOnlyList<string> paths, string weakPrefix, string definitionPrefix, string kind, string? referencePrefix = null)
    {
        var weak = new HashSet<(int Object, string Name)>();
        var candidates = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < texts.Count; index++)
        {
            foreach (var line in texts[index].AsSpan().EnumerateLines())
            {
                bool reference = referencePrefix is not null && line.StartsWith(referencePrefix, StringComparison.Ordinal);
                if (!reference && !line.StartsWith(weakPrefix, StringComparison.Ordinal)) continue;
                var name = line[(reference ? referencePrefix! : weakPrefix).Length..].ToString();
                if (name.Length == 0 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '@'))
                    || !reference && !weak.Add((index, name)))
                    throw new CompileException($"invalid weak {kind} metadata in '{paths[index]}'");
                if (reference) references.Add(name);
                candidates.TryAdd(name, new());
            }
        }
        if (candidates.Count == 0) return new();
        var unresolved = new HashSet<(int Object, string Name)>(weak);
        for (int index = 0; index < texts.Count; index++)
        {
            foreach (var line in texts[index].AsSpan().EnumerateLines())
            {
                if (!line.StartsWith(definitionPrefix, StringComparison.Ordinal)) continue;
                var name = line[definitionPrefix.Length..].ToString();
                if (!candidates.TryGetValue(name, out var definitions)) continue;
                definitions.Add(index);
                unresolved.Remove((index, name));
            }
        }
        if (unresolved.Count != 0)
            throw new CompileException($"weak {kind} metadata lacks a definition for '{unresolved.First().Name}'");

        var discarded = new HashSet<(int Object, string Name)>();
        foreach (var (name, definitions) in candidates)
        {
            if (definitions.Count == 0 && references.Contains(name))
                throw new CompileException($"undefined weak {kind} reference '{name}' is not supported");
            var strong = definitions.Where(index => !weak.Contains((index, name))).ToArray();
            if (strong.Length > 1 && strong.Length != definitions.Count)
                throw new CompileException($"duplicate strong definition of {kind} '{name}' in linked objects");
            if (strong.Length == definitions.Count) continue;
            int winner = strong.Length == 1 ? strong[0] : definitions[0];
            foreach (int index in definitions)
                if (index != winner) discarded.Add((index, name));
        }
        return discarded;
    }

}
