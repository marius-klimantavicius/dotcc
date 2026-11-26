# Shared grid regression

`fixture.c` replays pointer presses, captured drags and wheel events through CUI's
input API. It runs unchanged against a native library built from the guarded
staged source and through a translated test program referencing the delivered
core. It does not link a replacement copy of the core into the managed test.

The assertions inspect actual header/cell/handle rectangles, clipped hit results,
scroll state and software pixels. They cover persistent right-edge markers;
hover/press colors; resizing while captured outside the header; the last column's
extra fill; the rightmost marker alongside a vertical scrollbar; persistent
horizontal track/thumb input; thumb grab offset; content displacement; both wheel
axes and shift-wheel; vertical dragging; final-row clearance; viewport resize,
overflow removal and offset clamping; fixed columns; and empty rows. Fourteen
named software RGBA snapshots and the complete observation transcript must match
native output exactly for each selected managed variant.

With `CUI_WORK_ROOT`, `CUI_SOURCE_ROOT` and `TMPDIR` configured as described in
the [campaign README](../../README.md), run:

```bash
python3 Scripts/campaign.py test cui --suite grid --form all --mode all
```

The recipe includes this suite in `verify`. CMake, a C compiler, .NET 10 and the
Linux x64 NativeAOT prerequisites are needed for the complete matrix. No display,
native GLFW, desktop automation or color emoji font is needed. All staging,
native builds, fixture translation, managed intermediates, observations and
pixels use the selected work directory. The ordinary campaign receipt records
the detailed report; [public evidence](../../docs/GRID-VALIDATION.md) binds the
qualified generated products.

This is an offscreen grid regression. It does not establish actual Windows
execution, OS-delivered pointer behavior, GL presentation, the full gallery
matrix, or behavior of every grid option. Immediate-mode viewport changes can
need follow-up frames for width-dependent layout; the grid requests those frames
and the replay settles them before checking final geometry.
