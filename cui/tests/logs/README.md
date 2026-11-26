# Logs regression

`fixture.c` calls the public generated `Cui.cui__lang_for`, `Cui.cui__tokenize`
and `Cui.cui__tokenize_lang` through a translated C fixture linked to the delivered
core, using the same pattern as the grid suite. It does not define a managed
replacement for those symbols or inspect a private logs marker. The by-value
language descriptor is copied before use, exercising its existing ABI.

The logs contract preserves original UTF-8 bytes and visible indentation, and
colors only a complete severity word following a valid leading
`HH:mm:ss[.fraction]` timestamp. Hour/minute/second ranges are checked; a fraction
has one to seven ASCII digits. Timestamp/level delimiters are spaces or tabs;
level matching is case-insensitive and requires space/tab or end-of-line.
Trace/debug use muted color, info/information blue, warn/warning amber, error
red/pink, and critical/fatal purple, using the existing theme palette. Timestamp
and message text remain plain. Indented continuations, malformed times/fractions,
dates, unknown words, prefixes such as `ErrorCode` and matches later in the line
remain plain.

A matched line emits at most four tokens: plain timestamp plus delimiter,
colored level, plain separator whitespace, then visible message. Separating the
message is essential because widget painters skip whitespace-leading text tokens.
Unmatched lines retain the original at-most-two-token indentation split. Empty
lines emit nothing; all-whitespace lines emit one token. Output stops at capacity,
preserves unused slots and leaves block-comment state unchanged. Tests exercise
both entry points, JSON flag independence, zero/negative/truncated/larger
capacities, null output at zero capacity, bounded byte lengths, non-NUL-terminated
input, UTF-8 and long lines. Explicit expected spans and kinds establish the
parse contract independently of the native comparator.

The native reference appends `native-reference.c` to a private staged copy of
pristine upstream `cui_code.c`, after guarded renaming of its three tokenizer
definitions. This independently authored logs comparator uses its own local
descriptor identity; every existing mode delegates to the original upstream
tokenizer. It is compiled only into the native oracle, never translated into the
managed fixture. Other guarded campaign staging, including text/grid repairs,
is retained. The acquired source tree is untouched. Observed input hashes and
the configured pin are recorded separately; a configured pin is not a claim
that an arbitrary local input tree matches it.

The fixture also renders actual code editors and codeblocks with caller-owned
buffers through the software renderer. Named 480 × 240 RGBA buffers
and the complete native observation transcript must match exactly in every
selected raw/processed × JIT/NativeAOT variant. Light/dark severity pictures
check colored levels against foreground controls, including visible message
regions after whitespace. Current counts are in
[the validation report](../../docs/LOGS-VALIDATION.md). Checks also include:

- Text remains visible after spaces, tabs and mixed indentation; empty and
  all-whitespace inputs add no glyph pixels. An interior image region is checked
  against an empty-widget baseline, excluding borders and scrollbars.
- Existing C tokenization independently produces the same picture for selected
  plain words/UTF-8 and editor tab stops. Existing `text`/`plain` rendering is
  retained as separate native/product controls. The suite never treats their
  broken leading-whitespace behavior as the logs rendering oracle.
- Eighty real lines, each over 600 columns, exercise both wheel axes, actual
  content displacement, lower/right edge clamping, repeated clamped input,
  return to the origin and preservation of the entire input buffer. Codeblock
  offsets come from its actual scroll state. The editor owns separate private
  offsets, so exact pixel displacement, repeated edge pixels and origin/reset
  content equality establish its scrolling without mirroring a private structure.
  The origin/reset assertion excludes scrollbar zones whose activity alpha can
  differ; native/product snapshot comparisons still cover all framebuffer bytes.
- A focused readonly editor selects exact UTF-8 byte ranges and copies through
  CUI's real platform clipboard callback. Typing, backspace, delete, enter, tab,
  paste and cut preserve text and capacity guards; select-all copies the entire
  buffer including tabs/newlines. An editable logs editor also checks insertion
  and whole-insertion capacity refusal.
- Twenty-five language names/aliases (including null, unknown, JSON, SQL,
  `text`, `plain`, and case-sensitive near-misses) retain exact upstream tokens
  over five lines, including block-comment carry. Existing direct versus
  by-language capacity behavior is checked at the 256-token boundary.

The codeblock retains upstream tab-width caveats: a token *starting* with a tab
advances by four spaces for **every byte in that token**, while a leading token
starting with a space and interior tabs use the text engine's width instead.
Consequently mixed indentation and interior tabs are visible but do not promise
editor-style tab stops. The codeblock interior-tab picture is compared exactly
to the independent logs reference, with no assertion that it matches C's more
fragmented token runs. The editor expands tab stops consistently. This suite
does not repair or conceal the codeblock's existing width behavior.

Use a **fresh or empty external** `$CUI_LOGS_WORK` directory and the coordinator's
current compiler DLL. All staged source, generated fixture projects, managed
build intermediates, native builds, logs and RGBA buffers go below that work
root. The runner rejects work roots overlapping the checkout/source, follows
symlinks when checking this boundary and refuses stale outputs.

```bash
python3 -B cui/tests/logs/run.py \
  --source "$CUI_SOURCE_ROOT" --dotcc "$DOTCC_DLL" \
  --work-root "$CUI_LOGS_WORK" --form all --mode all --rid linux-x64
```

Linux x64, a C compiler, CMake, .NET 10 and the normal NativeAOT prerequisites
are required. Native GLFW, a display and a special font fixture are unnecessary.
The runner rebuilds the external test projects and their normal product project
references; it does not regenerate the product. Coordinate execution with the
owner of shared generation/builds.

`evidence.json` includes assertion and case inventories, transcript/pixel hashes,
compiler hash, native binary/library hashes, fixture and source hashes, current
generated **and authored dependency** source identities, and fixture binary
hashes (plus the JIT core assembly hash). Product source changes during execution
fail qualification. Evidence is written on execution failures as well as success.

Preparation/runner validation can be done without executing any compiler or
runtime. `--prepare-only` records `status: prepared`, an empty variant list and
`runtime_qualification: unrun`; it cannot satisfy the feature matrix. Set
`TMPDIR` to an external directory for unit-test temporary files too.

```bash
python3 -B cui/tests/logs/run.py --source "$CUI_SOURCE_ROOT" \
  --work-root "$CUI_LOGS_PREP_WORK" --prepare-only
python3 -B -m unittest discover -s cui/tests/logs -p 'test_*.py' -v
```

This is an offscreen correctness regression, not a throughput/allocation
benchmark or an expanded historical qualification matrix. Actual OS/GLFW
clipboard behavior and the sample's real window workflow belong to the
coordinator's separate tests. Windows, GL presentation, scrollbar pointer drags,
all codeblock options and arbitrary font configurations remain outside this
suite. Current runtime results and exact product bindings are recorded in
[the extension evidence](../../docs/LOGS-VALIDATION.json). Preparation-only
receipts remain distinct from runtime qualification.
