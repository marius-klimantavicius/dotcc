using LALR.CC.LexicalGrammar;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    internal bool AllowSectionAttributes { get; init; }

    private readonly HashSet<Symbol> _sectionSymbols = new(ReferenceEqualityComparer.Instance);
    internal IReadOnlyCollection<Symbol> SectionSymbols => _sectionSymbols;

    private string? _pendingSection;
    private string? _resolvedSection;
    private int _sectionApplications;

    private string ReadSectionName(Item argument)
    {
        if (!AllowSectionAttributes)
            throw new IrUnsupportedException("GNU section attributes require relocatable object output");
        var section = TryStringLiteral(argument);
        if (string.IsNullOrEmpty(section) || section.Contains('\0'))
            throw new IrUnsupportedException("GNU section requires a nonempty string literal");
        return section;
    }

    private static string? MergeSections(string? first, string? second)
    {
        if (first != null && second != null && first != second)
            throw new IrUnsupportedException($"conflicting GNU sections '{first}' and '{second}'");
        return first ?? second;
    }

    private void BindSection(Symbol symbol, string? explicitSection = null)
    {
        var section = MergeSections(MergeSections(_pendingSection, _resolvedSection), explicitSection);
        if (section is null) return;
        if (symbol.IsThreadLocal)
            throw new IrUnsupportedException("GNU section placement for thread-local storage");
        symbol.LinkSection = MergeSections(symbol.LinkSection, section);
        _sectionSymbols.Add(symbol);
        _sectionApplications++;
    }
}
