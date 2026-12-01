#nullable enable

using System;
using System.Collections.Generic;
using LALR.CC;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>
/// Dialect-aware keyword promotion as a <see cref="RewritingTokenStream"/>.
/// Sits between <see cref="MacroExpander"/> and <see cref="TypeNameRewriter"/>
/// and promotes selected <c>ID</c> tokens to a keyword terminal — but only
/// when the active <see cref="CDialect"/> is new enough that the spelling is
/// a reserved keyword rather than an ordinary identifier.
/// </summary>
/// <remarks>
/// This is the "rule 2" layer of the dialect-gating model (see the C23
/// handover): new keywords spelled like identifiers (<c>bool</c>,
/// <c>true</c>, <c>false</c>, <c>nullptr</c>, …) cannot be gated in the
/// visitor, because the parser runs first and <c>int true = 5;</c> is valid
/// pre-C23 code. If the grammar always treated them as keywords, valid older
/// code would hit a parse error before semantic analysis ever ran. So the
/// <c>ID → keyword</c> promotion itself carries a minimum dialect version.
/// <para>
/// Placement <em>after</em> <see cref="MacroExpander"/> is deliberate: when
/// the user <c>#include</c>s a header that <c>#define</c>s the spelling (e.g.
/// pre-C23 <c>&lt;stdbool.h&gt;</c>'s <c>#define bool _Bool</c>), the macro has
/// already expanded by the time tokens reach here, so the keyword form arrives
/// directly and the promotion table simply doesn't fire. The table only kicks
/// in for the bare, un-<c>#include</c>d keyword under a dialect that makes it
/// first-class — exactly the C23 case.
/// </para>
/// <para>
/// The <c>-E</c> preprocess-only path deliberately does NOT run this rewriter:
/// keyword status is not a preprocessor concept, so <c>clang -E</c> leaves
/// <c>bool</c> as <c>bool</c>, and so do we.
/// </para>
/// </remarks>
internal sealed class DialectKeywordRewriter : RewritingTokenStream
{
    private readonly int _idSymbol;
    private readonly int _version;
    private readonly int _threadLocalSymbol;
    private readonly int _staticSymbol;
    private readonly int _externSymbol;
    private readonly int _logicalAndSymbol;
    private readonly int _labelAddressSymbol;
    private readonly HashSet<int> _expressionPrefixSymbols;
    private int _previousSymbol = -1;

    /// <summary>
    /// Promotion table, keyed by identifier spelling. <c>MinVersion</c> is the
    /// ISO year (<see cref="CDialect.Version"/>: 1990 / 1999 / 2011 / 2017 /
    /// 2023) of the first C standard in which the spelling is a keyword;
    /// <c>TargetSymbol</c> / <c>TargetText</c> are the terminal the parser
    /// should see. <c>Version</c> is keyed by year, so the gate is a plain
    /// monotonic <c>Version &gt;= MinVersion</c>. Data, not code — append a row
    /// per new keyword. The target terminal must already exist in the grammar.
    /// </summary>
    private readonly Dictionary<string, (int MinVersion, int TargetSymbol, string TargetText)> _promotions;

    public DialectKeywordRewriter(ISyncIterator<Item> inner, CDialect dialect) : base(inner)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sym in C.Definition.SymbolNames)
        {
            map[sym.Name] = sym.ID;
        }
        _idSymbol = map["ID"];
        _version = dialect.Version;
        _threadLocalSymbol = map["_Thread_local"];
        _staticSymbol = map["static"];
        _externSymbol = map["extern"];
        _logicalAndSymbol = map["&&"];
        _labelAddressSymbol = map["GNU_LABEL_ADDRESS"];
        _expressionPrefixSymbols = new HashSet<int>(new[]
        {
            "=", "(", "[", "{", ",", ";", ":", "?", "return", "case",
            "+", "-", "*", "/", "%", "~", "!", "&", "|", "^", "&&", "||",
            "==", "!=", "<", ">", "<=", ">=", "<<", ">>",
        }.Select(spelling => map[spelling]));

        _promotions = new Dictionary<string, (int, int, string)>(StringComparer.Ordinal)
        {
            // C23 makes `bool` a first-class keyword — no <stdbool.h> needed.
            // The grammar already has `_Bool` (TypeSpec -> _Bool, action
            // tsBool), so we promote the C23 spelling onto that existing
            // terminal. Pre-C23, `bool` stays an ordinary ID: the MinVersion
            // gate keeps valid old code that uses `bool` as an identifier
            // parsing, AND lets <stdbool.h>'s `#define bool _Bool` macro do
            // the job when the header is included. One gate, both directions.
            ["bool"] = (2023, map["_Bool"], "_Bool"),

            // C23 predefined constants — first-class keywords with no header.
            // Pre-C23 they are <stdbool.h>/<stddef.h> macros (or plain
            // identifiers), so the MinVersion gate keeps old code parsing and
            // lets the macro path win when a header is included. Each promotes
            // onto a dedicated grammar terminal (TRUE/FALSE/NULLPTR) that has
            // no lexer rule, so this rewriter is the only way they appear.
            ["true"]    = (2023, map["TRUE"],    "true"),
            ["false"]   = (2023, map["FALSE"],   "false"),
            ["nullptr"] = (2023, map["NULLPTR"], "nullptr"),

            // C99 makes `inline` a function specifier. Pre-C99 it's an ordinary
            // identifier (`int inline;` is valid C89), so promote onto the
            // `inline` grammar terminal (no lexer rule) only from the C99 era on
            // — covering c99/c11/c17/c23, the default c17 included. The FnSig
            // path turns the flagged type into a [MethodImpl(AggressiveInlining)].
            ["inline"] = (1999, map["inline"], "inline"),
            // GNU's reserved alternate spellings also work in C90 headers.
            // Promotion follows macro expansion, so explicit definitions win.
            ["__inline"] = (1990, map["inline"], "inline"),
            ["__inline__"] = (1990, map["inline"], "inline"),
            ["__signed"] = (1990, map["signed"], "signed"),
            ["__signed__"] = (1990, map["signed"], "signed"),
            ["__const"] = (1990, map["const"], "const"),
            ["__const__"] = (1990, map["const"], "const"),
            ["__volatile"] = (1990, map["volatile"], "volatile"),
            ["__volatile__"] = (1990, map["volatile"], "volatile"),
            ["__asm"] = (1990, map["asm"], "asm"),
            ["__asm__"] = (1990, map["asm"], "asm"),
            ["__auto_type"] = (1990, map["auto"], "__auto_type"),
            ["__builtin_va_list"] = (1990, map["TYPE_NAME"], "VaList"),
            ["__dotcc_unmanaged_va_list"] = (1990, map["TYPE_NAME"], "__dotcc_unmanaged_va_list"),
            ["__builtin_va_arg"] = (1990, map["va_arg"], "va_arg"),
            ["__builtin_va_start"] = (1990, _idSymbol, "va_start"),
            ["__builtin_va_end"] = (1990, _idSymbol, "va_end"),
            ["__builtin_va_copy"] = (1990, _idSymbol, "va_copy"),

            // C23 makes `static_assert` a first-class keyword (the C11 form is
            // `_Static_assert`, with the lowercase macro living in <assert.h>).
            // Promote onto the existing `_Static_assert` grammar terminal under
            // c23; pre-C23 it stays an ID and the <assert.h> macro path (if any)
            // applies. The `_Static_assert` spelling itself is always a keyword
            // (lexer rule), needing no promotion.
            ["static_assert"] = (2023, map["_Static_assert"], "_Static_assert"),

            // C23 makes `noreturn` a first-class keyword (the C11 form is
            // `_Noreturn`; the lowercase macro lived in <stdnoreturn.h>). Promote
            // onto the existing `_Noreturn` terminal under c23; pre-C23 it stays
            // an ID. The `_Noreturn` spelling itself is always a keyword.
            ["noreturn"] = (2023, map["_Noreturn"], "_Noreturn"),

            // Preserve the unqual spelling for the binder. GNU reserves the
            // underscored spellings even in ISO dialects.
            ["__typeof"] = (1990, map["typeof"], "typeof"),
            ["__typeof__"] = (1990, map["typeof"], "typeof"),
            ["__typeof_unqual"] = (1990, map["typeof"], "typeof_unqual"),
            ["__typeof_unqual__"] = (1990, map["typeof"], "typeof_unqual"),
            ["typeof"]        = (dialect.GnuExtensions ? 1990 : 2023, map["typeof"], "typeof"),
            ["typeof_unqual"] = (2023, map["typeof"], "typeof_unqual"),

            // C23 makes `alignof` / `alignas` first-class keywords (the C11 forms
            // are `_Alignof` / `_Alignas`, with the lowercase macros living in
            // <stdalign.h>). Promote onto the existing terminals under c23;
            // pre-C23 they stay IDs and the <stdalign.h> macro path applies.
            ["alignof"] = (2023, map["_Alignof"], "_Alignof"),
            ["__alignof"] = (1990, map["_Alignof"], "__alignof__"),
            ["__alignof__"] = (1990, map["_Alignof"], "__alignof__"),
            ["alignas"] = (2023, map["_Alignas"], "_Alignas"),

            // C23 makes `thread_local` a first-class keyword (the C11 form is
            // `_Thread_local`, with the lowercase macro living in <threads.h>).
            // Promote onto the existing terminal under c23; pre-C23 it stays an
            // ID and the <threads.h> macro path applies.
            ["thread_local"] = (2023, map["_Thread_local"], "_Thread_local"),

            // C23 `constexpr` — compile-time constant object declaration. A brand-new
            // lowercase keyword with no `_Capital_` alias, so the terminal exists ONLY
            // via this promotion (no lexer rule): pre-C23 `constexpr` remains a valid
            // ordinary identifier.
            ["constexpr"] = (2023, map["constexpr"], "constexpr"),
        };
        if (dialect.GnuExtensions) _promotions["asm"] = (1990, map["asm"], "asm");
    }

    protected override void ProcessToken(Item token)
    {
        // GNU __extension__ suppresses extension diagnostics for the following
        // construct; it does not change its C evaluation or type. This runs
        // after macro expansion so an explicitly defined macro still wins.
        if (token.ID == _idSymbol && token.Content is "__extension__") return;
        if (token.ID == _idSymbol
            && token.Content is string name
            && _promotions.TryGetValue(name, out var p)
            && _version >= p.MinVersion)
        {
            // Emit the keyword terminal with its canonical spelling so the
            // token is indistinguishable from a lexer-produced keyword (the
            // visitor for these actions ignores content, but keeping the
            // spelling honest avoids surprises in any future content-aware
            // handling).
            token = SourceFileOrigin.Rewrite(token, p.TargetSymbol, p.TargetText);
        }
        // Storage duration and linkage specifiers commute in C. The grammar
        // represents static/extern as declaration prefixes and TLS in Type;
        // canonicalize the adjacent reverse spelling without changing origins.
        if (token.ID == _threadLocalSymbol && TryReadNext(out var next))
        {
            if (next.ID == _staticSymbol || next.ID == _externSymbol)
            {
                EmitToken(next);
                EmitToken(token);
            }
            else
            {
                EmitToken(token);
                ProcessToken(next);
            }
            return;
        }
        EmitToken(token);
    }

    private void EmitToken(Item token)
    {
        // A distinct prefix terminal lets the parser reduce a completed
        // operand before a binary &&, including sizeof(type) && alignof(type).
        if (token.ID == _logicalAndSymbol && _expressionPrefixSymbols.Contains(_previousSymbol))
            token = SourceFileOrigin.Rewrite(token, _labelAddressSymbol, "&&");
        _previousSymbol = token.ID;
        Emit(token);
    }
}
