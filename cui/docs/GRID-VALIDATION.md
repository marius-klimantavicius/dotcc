# Shared data-grid repair

The CUI 1.4.0 grid repair is implemented in guarded staging adaptations in
[`stage.py`](../scripts/stage.py). Acquired source remains unmodified. Generated
C# is produced by the ordinary campaign; it is never repaired by hand. Source
selection remains the revision recorded in [`source.json`](../config/source.json).

Upstream `cui_grid.c` builds a sticky header inside the shared scroll container.
Its resize hit box used the stored column width, while a separate, conditional
marker painted at the cell's left. The final column's extra fill was absent from
both resize coordinates and the initial drag width. The shared scroller supported
horizontal wheel offsets, but its horizontal thumb was decorative, faded away,
and occupied the data viewport.

The marker now persists inside its right-edge hit handle, using the rendered
column width, including extra fill. Parent clipping and scroll/header transforms
apply equally to paint and hit testing. Hover and captured resize use distinct
colors. Captured resizing updates widths before current-frame content geometry.
The shared vertical scrollbar hit zone starts below the grid header so it cannot
intercept the rightmost marker.

A grid-owned 14-point row below the viewport supplies a persistent horizontal
track and thumb whenever content overflows. Painting, track clicks and thumb
dragging share the same geometry; thumb presses retain their grab offset. Input
updates the original shared scroll state, and header and row content move
together. The shared wheel, shift-wheel and vertical-drag paths remain in use.
Actual and target horizontal offsets clamp after width changes and overflow
removal. Layout requests follow-up frames when the viewport width or overflow
state changes. Reserving the track row keeps the final data row reachable above
the track.

The implementation adds only private grid state and an internal node flag. It
does not change the public C API or public struct layouts. Other scroll areas
retain their existing scrollbar policy. Priority-based column hiding, row
virtualization and editing remain upstream mechanisms.

The focused Linux qualification and product bindings are recorded in
[`GRID-VALIDATION.json`](GRID-VALIDATION.json). Reproduction and assertion scope
are described in the [shared regression](../tests/grid/README.md). The final
translation regenerates all 58 core units and both gallery units, validates raw
and processed builds and publishes the core and matching gallery companions.

Validation on 2026-11-12 passed:

| Control | Result |
| --- | --- |
| Native C replay | 110 assertions, 14 RGBA snapshots |
| Raw JIT and NativeAOT | 110 assertions each; exact native transcript and all 14 snapshots |
| Processed JIT and NativeAOT | 110 assertions each; exact native transcript and all 14 snapshots |
| Adaptation guards | 64 missing/duplicate-anchor cases rejected |
| Platform probe | 130 managed behavior/ABI assertions passed |
| Recipe tests | 16 tests passed |
| Dependency/path audit | Both forms passed; campaign-local references and no native CUI/GLFW imports |

The public JSON retains the native observation transcript, snapshot hashes,
tool and authored-source hashes, all four generated product closures, and
campaign receipt names. Test intermediates and detailed logs remain disposable.

Actual Windows execution remains unrun. The regression is an offscreen input/API
and software-rendering comparison; it does not claim real desktop input, GL
presentation, or a new full historical gallery sweep. Existing broader reports
retain their own historical hashes and scope.
