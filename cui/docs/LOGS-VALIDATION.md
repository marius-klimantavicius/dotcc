# Logs language extension

Use `Lang = "logs"` with `Ui.CodeEditor` or `Ui.CodeBlock` to keep diagnostic
text visible, including indented continuation lines, and color only a leading
severity word. Selection and copying retain the original UTF-8 bytes, including
spaces, tabs and newlines.

A match starts at byte zero with a valid 24-hour `HH:mm:ss` timestamp, optionally
followed by a decimal point and one to seven ASCII fractional digits. One or more
spaces/tabs separate the timestamp and level. The complete level word matches
case-insensitively and must end at the line boundary or a space/tab:

| Level | Existing theme palette |
| --- | --- |
| Trace, Debug | Muted comment color |
| Info, Information | Blue function color |
| Warn, Warning | Amber number color |
| Error | Red/pink preprocessor color |
| Critical, Fatal | Purple keyword color |

Timestamp and message text stay in the normal foreground color. Invalid times,
unknown levels, level prefixes such as `ErrorCode`, dates/ISO timestamps,
indented lines and later occurrences remain plain. This is a narrow diagnostic
prefix parser, not a general date or message syntax highlighter. Existing syntax
palettes and other language modes are unchanged.

Upstream painters skip text tokens beginning with whitespace, which can hide an
indented line or the message following a colored level. The extension separates
leading indentation in the plain fallback and separator whitespace after a
matched level. A matched line emits at most four tokens: plain timestamp and
its delimiter, colored level, plain separator, then plain visible message.
An unmatched line emits at most two plain tokens. Empty lines emit none;
all-whitespace lines emit one. Capacity truncation preserves the prefix of this
token sequence, leaves unused output slots and block-comment state untouched,
and never changes the input buffer. Reads and offsets respect the provided byte
length, without a per-call managed heap allocation (source inspection; no
throughput claim). Layout, text measurement, clipping, scrolling and selection
remain owned by the translated widgets.

The extension belongs to this translation, not upstream CUI. Typed managed
function overrides select the language and tokenize it for every caller,
including direct editor/code-block calls and `cui__tokenize_lang`. Other modes
use the original upstream language selector and lexer, translated under
alternate names from a guarded additional unit. The acquired and product-staged
`src/cui_code.c` bodies remain unchanged. Generated C# is produced only by the
ordinary campaign.

Ownership is explicit in [`LogLanguage.cs`](../src/Host/LogLanguage.cs),
[`host-overrides.json`](../config/host-overrides.json), the guarded extraction
helper [`log_language.py`](../scripts/log_language.py) and its contract metadata
[`log-language.json`](../config/log-language.json). Logs reserves the otherwise
unused `plain && no_caps_types` descriptor combination. A local selector
fingerprint guards that invariant; header/prototype/token-enum anchors and a
function inventory guard extraction. Unrelated later widget changes and lexer
body updates are not pinned by a whole-file hash. Guard failures require review
before generation proceeds.

The editor retains upstream tab stops. Code blocks retain upstream token-run
tab-width behavior, so mixed indentation/interior tabs do not promise identical
horizontal positioning to an editor. Both retain visible text and original
buffer bytes. This extension does not change the existing `text`/`plain` modes.

Reproduce with a fresh external `CUI_LOGS_WORK`, external `TMPDIR`, the selected
`CUI_SOURCE_ROOT` and the current `DOTCC_COMPILER` DLL. Existing products come
from the [ordinary campaign](../README.md):

```bash
python3 -B cui/tests/logs/run.py \
  --source "$CUI_SOURCE_ROOT" --dotcc "$DOTCC_COMPILER" \
  --work-root "$CUI_LOGS_WORK" --form all --mode all --rid linux-x64
```

The severity follow-up rebuilds the existing generated products through their
authored Host includes. Override signatures, staging recipes and generated C#
are unchanged, so regeneration is unnecessary. The original extension's ordinary
campaign regeneration remains recorded in the historical evidence.

The [logs suite](../tests/logs/README.md) uses an independently authored native
comparator with separate identity, and preserves upstream existing-mode controls.
It checks exact software pixels, scroll movement/clamping, capacity guards and
readonly UTF-8 selection/copy. The recipe tests exercise deterministic extraction
and rejection of source drift; a second-root emission checks reproducibility.

Focused checks and current product identities (including authored Host source)
are recorded in
[`LOGS-VALIDATION.json`](LOGS-VALIDATION.json). Older reports retain their own
historical hashes. Actual Windows execution remains unrun.

Current severity follow-up validation on 2026-11-13 passed:

- Native reference and raw/processed × JIT/NativeAOT: 39,375 assertions,
  118 token cases and 80 exact full-frame RGBA snapshots per variant. The 44
  added severity pictures cover every level/alias in light and dark editor and
  code-block widgets, including space, tab and mixed message separators.
- Explicit byte-span expectations cover all ASCII casing forms, valid clock
  boundaries/fractions, malformed and bounded input, capacity truncation,
  unchanged block state and UTF-8 source bytes. Palette controls require changes
  only in level glyph pixels and verify that complete messages remain visible.
- Nine logs-runner unit tests passed. All 36 original snapshot hashes remain
  unchanged, retaining the scrolling, readonly/clipboard and existing-mode
  controls. All 82 generated files and 521 acquired input files are unchanged
  from the beginning of this follow-up; generated C# was not regenerated.
- Source inspection confirms no managed per-call heap allocation in the parser.
  This is a correctness qualification, not a throughput benchmark.

Grid, relocation, recipe and full-gallery results below remain historical for
their original sources. They were not rerun for this Host-only change.

Historical plain-only extension validation on 2026-11-13 passed (these counts
and hashes predate severity coloring):

- Native reference and raw/processed × JIT/NativeAOT: 4,336 assertions and 36
  exact full-frame RGBA snapshots per variant, including 24 existing language
  names/aliases over five lines.
- Fresh grid regression on the same products: 110 assertions and 14 exact native
  snapshots per variant across the same four managed variants.
- 28 recipe tests and seven logs-runner tests; all 83 second-root object,
  generated-source and symbol comparisons were byte-identical.
- Dependency/path audits in both forms; all 521 acquired input files remained
  unchanged. Both gallery products were byte-identical to their previous output.
