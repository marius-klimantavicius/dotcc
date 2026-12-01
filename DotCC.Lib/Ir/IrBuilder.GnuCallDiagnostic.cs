using LALR.CC.LexicalGrammar;

namespace DotCC.Ir;

internal sealed record GnuCallDiagnostic(string Message, bool Error)
{
    internal string Format(Call call) =>
        $"call to '{call.Callee}' declared with GNU {(Error ? "error" : "warning")} attribute: {Message}";

    internal void Report(Call call)
    {
        var diagnostic = Format(call);
        if (Error) throw new CompileException(diagnostic);
        Console.Error.WriteLine($"dotcc: warning: {diagnostic}");
    }
}

internal sealed partial class IrBuilder
{
    private GnuCallDiagnostic? _pendingCallDiagnostic;
    private GnuCallDiagnostic? _signatureCallDiagnostic;
    private int _callDiagnosticApplications;
    private bool _hasGnuCallError;

    private GnuCallDiagnostic ReadCallDiagnostic(Item argument, bool error)
        => new(TryStringLiteral(argument) ?? throw new IrUnsupportedException("GNU call diagnostic requires a string literal"), error);

    private void BindCallDiagnostic(Symbol symbol)
    {
        if ((_signatureCallDiagnostic ?? _pendingCallDiagnostic) is not { } diagnostic) return;
        if (symbol.CallDiagnostic is { } previous && previous != diagnostic)
            throw new IrUnsupportedException("conflicting GNU call diagnostic attributes on function '" + symbol.Name + "'");
        symbol.CallDiagnostic = diagnostic;
        _hasGnuCallError |= diagnostic.Error;
        _callDiagnosticApplications++;
    }
}
