"""Small guarded source adaptations; acquired upstream sources remain untouched."""
import shutil


def _replacer(destination, changes):
    def replace(file, old, new, reason):
        path = destination / file
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise RuntimeError(f"Expected one adaptation anchor in {file}: {reason}")
        path.write_text(text.replace(old, new), encoding="utf-8")
        changes.append({"file": file, "reason": reason})
    return replace


def adapt_widgets(destination):
    """Apply upstream widget repairs to a private managed or native source copy."""
    changes = []
    replace = _replacer(destination, changes)
    # Popover contents have an additional ID scope. Close from the same scope
    # as toggle(), otherwise close() creates a different, already-closed popup.
    replace("examples/gallery_more.c",
            '        cui_popover(ui, "emoji-pop", .placement = CUI_PLACE_BOTTOM_END, .width = 340, .pad = 0) {\n'
            '            const char *e = cui_emoji_picker(ui, "emoji", .recent = recent, .recent_cap = sizeof recent, .tone = &tone, .height = 260);\n'
            '            if (e && strlen(message) + strlen(e) < sizeof message) { strcat(message, e); cui_popover_close(ui, "emoji-pop"); }\n'
            '        }',
            '        const char *e = NULL;\n'
            '        cui_popover(ui, "emoji-pop", .placement = CUI_PLACE_BOTTOM_END, .width = 340, .pad = 0) {\n'
            '            e = cui_emoji_picker(ui, "emoji", .recent = recent, .recent_cap = sizeof recent, .tone = &tone, .height = 260);\n'
            '        }\n'
            '        if (e && strlen(message) + strlen(e) < sizeof message) { strcat(message, e); cui_popover_close(ui, "emoji-pop"); }',
            "Upstream gallery: close the emoji popover in its caller ID scope after selection")
    return changes


def adapt_text_renderer(destination):
    """Connect editable text's missing glyphs to CUI's existing color emoji engine.

    Font fallbacks feed stb's monochrome outline atlas, not the separate color
    emoji atlas. Editing deliberately bypasses shaping; use its shared iterator
    so measurement, hit testing, selection and painting agree on emoji advances.
    Keep upstream's code-point editing and original UTF-8 buffer untouched.
    """
    changes = []
    replace = _replacer(destination, changes)
    replace("src/cui_text.c", '#include "cui_internal.h"\n',
            '#include "cui_internal.h"\n'
            'void cui__draw_inline_emoji(cui_ctx *ui, const char *text, int len, cui_rect r, float alpha);\n',
            "Declare the existing emoji renderer bridge for editable text, including text opacity")
    replace("src/cui_text.c",
            '    float adv;       /* advance (points) */\n',
            '    float adv;       /* advance (points) */\n'
            '    bool emoji;      /* missing outline drawn by the color emoji engine */\n',
            "Track color emoji in the shared text measurement/hit/paint iterator")
    replace("src/cui_text.c",
            '    float adv = cui__advance_em(fd, gi, cp) * gs;\n',
            '    it->emoji = ui->text_unshaped && !gi && cp >= 128 &&\n'
            '        cui_emoji_supported(ui, it->s + it->start, n);\n'
            '    float adv = it->emoji ? gs : cui__advance_em(fd, gi, cp) * gs;\n',
            "Use one em for supported missing emoji in editable text; retain ordinary glyph advances")
    replace("src/cui_text.c",
            '    if (!fd->is_icon) { adv += it->track; it->center_off += it->track * 0.5f; }\n',
            '    if (!fd->is_icon && !it->emoji) { adv += it->track; it->center_off += it->track * 0.5f; }\n',
            "Keep emoji cells square without changing ordinary optical text tracking")
    replace("src/cui_text.c",
            "        if (it.cp == ' ' || it.cp == '\\n' || it.cp == '\\t' || !it.gi) continue;\n",
            "        if (it.cp == ' ' || it.cp == '\\n' || it.cp == '\\t' || (!it.gi && !it.emoji)) continue;\n",
            "Paint supported color emoji even though the text outline font has no glyph")
    replace("src/cui_text.c",
            '        cui_glyph *g = cui__glyph_get(ui, it.gfont, it.gi, gs_px, subpx);\n',
            '        if (it.emoji) {\n'
            '            /* Center the color cell on the text cap height, on the same baseline.\n'
            '             * The ordinary edit clip/transform and text effects still apply. */\n'
            '            cui_rect r = { fl / s, gy / s - base->cap_height * size * 0.5f - it.gsize * 0.5f, it.gsize, it.gsize };\n'
            '            cui__draw_inline_emoji(ui, text + it.start, it.end - it.start, r, gc.a / 255.0f);\n'
            '            continue;\n'
            '        }\n'
            '        cui_glyph *g = cui__glyph_get(ui, it.gfont, it.gi, gs_px, subpx);\n',
            "Render emoji inside the original edit paint using CUI's existing color atlas, clipping and effects")
    replace("src/cui_emoji.c",
            '    enum { TAPS = 8 };\n'
            '    if ((sw + dw - 1) / dw + 1 > TAPS || (sh + dh - 1) / dh + 1 > TAPS) return;   /* more than 7 to 1: not worth a path */\n',
            '    /* Text-sized emoji can shrink a bitmap strike by more than 7:1.\n'
            '     * Retain the area filter, sizing its allocated weights for that ratio. */\n'
            '    const int TAPS = CUI_MAX(8, CUI_MAX((sw + dw - 1) / dw + 1, (sh + dh - 1) / dh + 1));\n',
            "Render small inline bitmap emoji instead of silently returning a transparent successful raster")
    replace("src/cui_emoji.c",
            'bool cui_emoji_supported(cui_ctx *ui, const char *utf8, int len) {\n',
            '/* Internal text bridge: preserve foreground opacity without tinting color emoji. */\n'
            'void cui__draw_inline_emoji(cui_ctx *ui, const char *text, int len, cui_rect r, float alpha) {\n'
            '    cui__em_draw(ui, text, len, r, alpha, NULL);\n'
            '}\n\n'
            'bool cui_emoji_supported(cui_ctx *ui, const char *utf8, int len) {\n',
            "Reuse upstream emoji font discovery, color formats, cache and renderer; preserve text opacity")
    return changes


def adapt_grid(destination):
    """Repair grid handles and supply an in-flow horizontal scrollbar.

    The shared scroller still owns offsets, wheel input, vertical bars and
    virtual row geometry. Only grids opt out of its decorative horizontal bar.
    """
    changes = []
    replace = _replacer(destination, changes)
    replace("src/cui_internal.h",
            '    CUI_NF_OVERLAY     = 1 << 19   /* absolute: painted and hit tested after the flow children, over them */',
            '    CUI_NF_OVERLAY     = 1 << 19,  /* absolute: painted and hit tested after the flow children, over them */\n'
            '    CUI_NF_EXTERNAL_SCROLL_X = 1 << 20 /* horizontal bar is supplied outside the viewport */',
            "Internal opt-in for a grid-owned horizontal scrollbar; no public ABI change")
    replace("src/cui_internal.h",
            'enum { CUI_HIT_WHEEL_UP = 1 << 20, CUI_HIT_WHEEL_DOWN = 1 << 21 };\n'
            'typedef char cui__hit_flags_above_node_flags[(unsigned)CUI_HIT_WHEEL_UP > (unsigned)CUI_NF_OVERLAY ? 1 : -1];',
            'enum { CUI_HIT_WHEEL_UP = 1 << 21, CUI_HIT_WHEEL_DOWN = 1 << 22 };\n'
            'typedef char cui__hit_flags_above_node_flags[(unsigned)CUI_HIT_WHEEL_UP > (unsigned)CUI_NF_EXTERNAL_SCROLL_X ? 1 : -1];',
            "Keep wheel hit flags above the grid's new node flag")
    replace("src/cui_widgets.c",
            '    if ((n->flags & CUI_NF_SCROLL_X) && max_x > 0.5f && st->bar_t > 0.01f) {',
            '    if ((n->flags & CUI_NF_SCROLL_X) && !(n->flags & CUI_NF_EXTERNAL_SCROLL_X) && max_x > 0.5f && st->bar_t > 0.01f) {',
            "Suppress only the grid's duplicate decorative horizontal thumb, retaining shared wheel and vertical bars")
    replace("src/cui_widgets.c",
            '        cui_rect zone = { r.x + r.w - CUI__BAR_ZONE, r.y, CUI__BAR_ZONE, r.h };\n',
            '        cui_rect zone = { r.x + r.w - CUI__BAR_ZONE, r.y, CUI__BAR_ZONE, r.h };\n'
            '        /* The grid header owns its rightmost resize marker. */\n'
            '        if (n->flags & CUI_NF_EXTERNAL_SCROLL_X) { float head = CUI_MIN(40, zone.h); zone.y += head; zone.h -= head; }\n',
            "Keep the vertical scrollbar hit zone below the grid's sticky header so its edge handle remains clickable")
    replace("src/cui_grid.c", '    float press_x, start_w;\n',
            '    float press_x, start_w;\n'
            '    bool drag_x;\n'
            '    float drag_grab;\n',
            "Keep horizontal thumb capture private to the grid")
    replace("src/cui_grid.c", '    float row_h, total_w, extra;\n',
            '    float row_h, total_w, extra;\n'
            '    float view_w;\n'
            '    bool overflow;\n',
            "Remember the previous viewport for immediate-mode layout convergence")
    replace("src/cui_grid.c", 'typedef struct { float hover; } cui__grid_head_paint;\n',
            '''typedef struct { float hover; } cui__grid_head_paint;

/* Identical thumb geometry for painting, track clicks and thumb dragging.
 * A dedicated row reserves space below the viewport, including its last row. */
static cui_rect cui__grid_thumb(cui_rect r, cui_scroll_state *ss) {
    float track = CUI_MAX(0, r.w - 6);
    float w = ss->content_w > 0 ? track * ss->view_w / ss->content_w : track;
    w = cui__clampf(w, CUI_MIN(28, track), track);
    float max_x = CUI_MAX(0, ss->content_w - ss->view_w);
    float t = max_x > 0 ? cui__clampf(ss->x / max_x, 0, 1) : 0;
    return (cui_rect){ r.x + 3 + t * (track - w), r.y + 4, w, 6 };
}

static void cui__paint_grid_scroll(cui_ctx *ui, cui_node *n, void *data) {
    struct cui_grid_build *b = data;
    cui_scroll_state *ss = cui_state(ui, b->sid, sizeof *ss);
    bool overflow = ss->content_w > ss->view_w + 0.5f;
    /* Layout has the current viewport now. Ask for a follow-up frame when its
     * width changed, the bar row must change, or an old offset needs clamping. */
    if (fabsf(b->view_w - ss->view_w) > 0.5f || overflow != b->overflow ||
        ss->x > CUI_MAX(0, ss->content_w - ss->view_w) ||
        ss->y > CUI_MAX(0, ss->content_h - ss->view_h)) ui->animating = true;
    (void)n;
}

static void cui__paint_grid_bar(cui_ctx *ui, cui_node *n, void *data) {
    struct cui_grid_build *b = data;
    cui_scroll_state *ss = cui_state(ui, b->sid, sizeof *ss);
    if (ss->content_w <= ss->view_w + 0.5f || n->rect.h <= 0) return;
    cui_draw_rect(ui, (cui_rect){ n->rect.x + 3, n->rect.y + 4, CUI_MAX(0, n->rect.w - 6), 6 },
                  CUI_CORNERS(3), CUI_C(ui, BORDER_SUBTLE));
    cui_rect thumb = cui__grid_thumb(n->rect, ss);
    bool over = ui->hot == n->id || b->st->drag_x;
    cui_draw_rect(ui, thumb, CUI_CORNERS(3),
                  cui_alpha(CUI_C(ui, FOREGROUND), over ? 0.50f : 0.32f));
}
''',
            "Grid-local persistent track and thumb with shared paint/input geometry and layout invalidation")
    replace("src/cui_grid.c", '    float total = b->checks ? CUI__GRID_CHECK : 0;\n',
            '''    /* Apply a captured resize before computing content and handle geometry. */
    if (st->resizing >= 0) {
        if (ui->mdown[0]) st->widths[st->resizing] = cui__clampf(st->start_w + ui->mx - st->press_x, 60, 900);
        else st->resizing = -1;
    }
    float total = b->checks ? CUI__GRID_CHECK : 0;
''',
            "Resize content before laying out this frame's header, cells and scrollbar")
    replace("src/cui_grid.c", '    b->total_w = total;\n',
            '''    b->total_w = total;
    b->view_w = ss->view_w;
    b->overflow = ss->view_w > 0 && total > ss->view_w + 0.5f;
    /* Feed current column widths to the existing wheel/scroller and clamp the
     * actual position as well as its target after resize or overflow removal. */
    ss->content_w = total;
    float max_x = CUI_MAX(0, total - ss->view_w);
    ss->x = cui__clampf(ss->x, 0, max_x);
    ss->tx = cui__clampf(ss->tx, 0, max_x);
    cui_id bar_id = b->sid ^ 0x485342u;
    cui_interact br = cui__interact(ui, bar_id, CUI_IF_DRAG | CUI_IF_KEEP_FOCUS);
    cui_rect bar = cui__prev_rect(ui, bar_id);
    if (!b->overflow || !ui->mdown[0]) st->drag_x = false;
    if (b->overflow && bar.w > 0) {
        cui_rect thumb = cui__grid_thumb(bar, ss);
        if (br.pressed && ui->mpressed[0]) {
            st->drag_x = true;
            st->drag_grab = ui->mx >= thumb.x && ui->mx <= thumb.x + thumb.w ? ui->mx - thumb.x : thumb.w * 0.5f;
        }
        if (st->drag_x && ui->mdown[0]) {
            float travel = bar.w - 6 - thumb.w;
            float x = travel > 0 ? (ui->mx - bar.x - 3 - st->drag_grab) / travel * max_x : 0;
            ss->tx = ss->x = cui__clampf(x, 0, max_x);
            ss->last_activity = ui->time;
        }
    }
''',
            "Capture horizontal thumb/track input, move real content, and clamp when overflow changes")
    replace("src/cui_grid.c", '    cui__scroll_begin_ex(ui, b->sid, &sb, true);\n',
            '''    int scroll = cui__scroll_begin_ex(ui, b->sid, &sb, true);
    ui->nodes[scroll].flags |= CUI_NF_EXTERNAL_SCROLL_X;
    ui->nodes[scroll].paint = cui__paint_grid_scroll;
    ui->nodes[scroll].paint_data = b;
''',
            "Keep the shared scroll viewport but replace its decorative horizontal bar only for grids")
    replace("src/cui_grid.c",
            '''        /* resize handle on the right edge */
        if (!c->fixed) {
            cui_id rid = cui__hash(&k, sizeof k, b->id ^ 0x7E5u);
            cui_interact rr = cui__interact(ui, rid, CUI_IF_DRAG);
            if (rr.hovered && ui->mpressed[0]) { st->resizing = k; st->press_x = ui->mx; st->start_w = st->widths[k]; }
            bool active = st->resizing == k;
            if (active) {
                if (ui->mdown[0]) {
                    st->widths[k] = cui__clampf(st->start_w + ui->mx - st->press_x, 60, 900);
                    ui->active = rid;
                } else st->resizing = -1;
            }
            int h = cui__absolute(ui, rid, st->widths[k] - 6, 0, 12, CUI__GRID_HEAD);
            cui__mark_interactive(ui, h, CUI_IF_DRAG);
            if (rr.hovered || active) {
                cui__set_cursor(ui, CUI_CURSOR_RESIZE_EW);
                int bar = cui__absolute(ui, 0, 5, 9, 2, CUI__GRID_HEAD - 18);
                ui->nodes[bar].bg = active ? cui__emphasis(ui) : CUI_C(ui, BORDER_STRONG);
                ui->nodes[bar].radius = CUI_CORNERS(1);
                (void)bar;
            }
            (void)h;
        }
        cui__close(ui);
''',
            '''        cui__close(ui);
        /* Anchor the grip to its cell but clip it to the viewport, so the
         * column boundary overlaps the next header's sort hit area. */
        if (!c->fixed) {
            cui_id rid = cui__hash(&k, sizeof k, b->id ^ 0x7E5u);
            cui_interact rr = cui__interact(ui, rid, CUI_IF_DRAG);
            float width = st->widths[k] + (k == b->last_col ? b->extra : 0);
            if (rr.hovered && ui->mpressed[0]) { st->resizing = k; st->press_x = ui->mx; st->start_w = width; }
            bool active = st->resizing == k;
            int h = cui__absolute(ui, rid, width - 8, 0, 12, CUI__GRID_HEAD);
            ui->nodes[h].abs_anchor = cell;
            ui->nodes[h].flags |= CUI_NF_OVERLAY;
            cui__mark_interactive(ui, h, CUI_IF_DRAG);
            cui__open(ui, h);
            int bar = cui__absolute(ui, 0, 5, 9, 2, CUI__GRID_HEAD - 18);
            ui->nodes[bar].bg = active ? cui__emphasis(ui) : rr.hovered ? CUI_C(ui, FOREGROUND) : CUI_C(ui, BORDER_STRONG);
            ui->nodes[bar].radius = CUI_CORNERS(1);
            cui__close(ui);
            if (rr.hovered || active) cui__set_cursor(ui, CUI_CURSOR_RESIZE_EW);
        }
''',
            "Overlay each cell-anchored resize handle across its column boundary while retaining the viewport clip")
    replace("src/cui_grid.c", '    cui__scroll_end_ex(ui);\n    cui__close(ui);          /* frame */\n',
            '''    cui__scroll_end_ex(ui);
    int bar = cui__node_new(ui, b->sid ^ 0x485342u);
    ui->nodes[bar].w = CUI_FILL;
    ui->nodes[bar].h = CUI_PX(b->overflow ? 14 : 0);
    ui->nodes[bar].bg = CUI_C(ui, SURFACE_MUTED);
    ui->nodes[bar].paint = cui__paint_grid_bar;
    ui->nodes[bar].paint_data = b;
    if (b->overflow) cui__mark_interactive(ui, bar, CUI_IF_DRAG | CUI_IF_KEEP_FOCUS);
    cui__close(ui);          /* frame */
''',
            "Reserve a persistent scrollbar row outside the clipped data viewport so the final row remains reachable")
    return changes


def adapt_file_browser(destination):
    changes = []
    replace = _replacer(destination, changes)
    replace("src/cui_files.c", '#include "cui_internal.h"',
            '#include "cui_internal.h"\nint cui_host_is_windows(void);\n'
            'void cui_host_visit_volumes(void *, void *, void (*)(void *, void *, const char *, const char *, const char *, bool));',
            "Declare managed filesystem platform queries")
    replace("src/cui_files.c", "#if defined(_WIN32)\n#define CUI__SEP '\\\\'\n#else\n#define CUI__SEP '/'\n#endif",
            "#define CUI__SEP (cui_host_is_windows() ? '\\\\' : '/')",
            "Choose default path separator at runtime")
    replace("src/cui_files.c", '#if defined(_WIN32)\n    if (!home) home = getenv("USERPROFILE");\n#endif',
            '    if (cui_host_is_windows() && (!home || !*home)) home = getenv("USERPROFILE");',
            "Use the Windows home fallback at runtime")
    replace("src/cui_files.c", '''#if defined(_WIN32)
        if (cui__is_sep(path[i]) && cui__is_sep(root[i])) continue;
        if (cui__ascii_lower(path[i]) != cui__ascii_lower(root[i])) return false;
#else
        if (path[i] != root[i]) return false;
#endif''',
            '''        if (cui_host_is_windows()) {
            if (cui__is_sep(path[i]) && cui__is_sep(root[i])) continue;
            if (cui__ascii_lower(path[i]) != cui__ascii_lower(root[i])) return false;
        } else if (path[i] != root[i]) return false;''',
            "Match Windows drive paths case-insensitively with either separator")
    replace("src/cui_files.c", '#if defined(__linux__)\n#include <mntent.h>\n#elif defined(__APPLE__)\n#include <sys/mount.h>\n#endif\n',
            '', "Acquire volumes through the managed host")
    replace("src/cui_files.c", '''#if defined(__linux__) && !defined(CUI_NO_FILESYSTEM)
/** Leave kernel, runtime and container mounts out of the user-facing list. */
static bool cui__fb_user_mount(const struct mntent *m) {
    const char *p = m->mnt_dir, *type = m->mnt_type;''',
            '''/** Leave kernel, runtime and container mounts out of the user-facing list. */
static bool cui__fb_user_mount(const char *p, const char *type, const char *device) {''',
            "Keep upstream Linux mount filtering over entries supplied by the host")
    replace("src/cui_files.c", '    return !strncmp(m->mnt_fsname, "/dev/", 5)', '    return !strncmp(device, "/dev/", 5)',
            "Read mount device from the host entry")
    replace("src/cui_files.c", '''}
#endif

/** Snapshot native drives/mounts on first use or refresh, without extra libraries. */''',
            '''}

static void cui__fb_visit_volume(void *ui, void *state, const char *path,
                                 const char *name, const char *type, bool network) {
    if (type) {
        if (!cui__fb_user_mount(path, type, name)) return;
        const char *base = strrchr(path, '/');
        name = base && base[1] ? base + 1 : path;
    }
    cui__fb_add_place(ui, state, path, name, network ? CUI_ICON_LINK : CUI_ICON_MONITOR, true);
}

/** Snapshot native drives/mounts on first use or refresh, without extra libraries. */''',
            "Copy accepted volume paths into the upstream browser's owned place list")
    text = (destination / "src/cui_files.c").read_text(encoding="utf-8")
    start = '#if defined(_WIN32) && !defined(CUI_NO_FILESYSTEM)\n    DWORD drives = GetLogicalDrives();'
    end = '\n}\n\n/* one frame of the browser: what its phases share */'
    if text.count(start) != 1 or text.count(end) != 1:
        raise RuntimeError("Expected one native volume enumeration in src/cui_files.c")
    _replacer(destination, changes)("src/cui_files.c", text[text.index(start):text.index(end, text.index(start))],
            '''    if (!cui_host_is_windows())
        cui__fb_add_place(ui, s, "/", "File system", CUI_ICON_MONITOR, true);
    cui_host_visit_volumes(ui, s, cui__fb_visit_volume);''',
            "Query the native volume list on the running platform")
    replace("src/cui_files.c", '''#if defined(_WIN32)
            cui__fb_places_heading(ui, "Drives");
#elif defined(__APPLE__)
            cui__fb_places_heading(ui, "Volumes");
#else
            cui__fb_places_heading(ui, "Devices");
#endif''',
            '            cui__fb_places_heading(ui, cui_host_is_windows() ? "Drives" : "Devices");',
            "Select the volume heading at runtime")
    return changes


def stage(source, destination):
    shutil.copytree(source, destination, ignore=shutil.ignore_patterns(".git", "build", "__pycache__"))
    changes = []
    replace = _replacer(destination, changes)

    replace("src/platform/cui_app.c",
            "cui_app *cui_app_create(const cui_app_desc *desc) {\n",
            "cui_app *cui_app_create(const cui_app_desc *desc) {\n"
            '    if ((desc && desc->renderer == CUI_RENDERER_SOFTWARE) || cui__env_is("CUI_RENDERER", "software")) return NULL;\n',
            "GLFW cannot display software pixels; reject an unsupported window request")
    replace("src/platform/cui_app.c",
            '        if (d->renderer == CUI_RENDERER_OPENGL) fprintf(stderr, "cui: OpenGL unavailable, using the software renderer\\n");\n'
            "        cui__app_make_software(app);\n    }\n    cui_platform_iface pi;",
            '        fprintf(stderr, "cui: OpenGL unavailable for a GLFW window\\n");\n'
            "        cui_app_destroy(app);\n        return NULL;\n    }\n    cui_platform_iface pi;",
            "Clean up and fail if OpenGL is unavailable, instead of returning an invisible window")
    replace("src/platform/cui_app_glfw.c", "    cui__glfw *g = calloc(1, sizeof *g);\n    if (!g) return false;",
            "    cui__glfw *g = calloc(1, sizeof *g);\n    if (!g) { glfwTerminate(); return false; }",
            "Pair GLFW initialization on allocation failure")

    changes.extend(adapt_file_browser(destination))
    replace("src/cui_emoji.c", '#include "cui_internal.h"',
            '#include "cui_internal.h"\nint cui_host_is_windows(void);',
            "Declare runtime platform query for emoji font discovery")
    replace("src/cui_emoji.c", '#if defined(_WIN32)\n    char p[300];',
            '    if (cui_host_is_windows()) {\n    char p[300];',
            "Preserve Windows emoji font discovery in the unified translation")
    replace("src/cui_emoji.c", '#elif defined(__APPLE__)\n    return cui_emoji_font_load_file(ui, "/System/Library/Fonts/Apple Color Emoji.ttc");\n#elif defined(__wasm__) || defined(__EMSCRIPTEN__) || defined(CUI_NO_FILESYSTEM)\n    return false;\n#else\n    static const char *const paths[] = {',
            '    }\n    static const char *const paths[] = {',
            "Keep Linux emoji search after the runtime Windows branch")
    replace("src/cui_emoji.c", '    return false;\n#endif\n}\n\n/* ------------------------------------------------------------------------ */\n/* Code points to a glyph',
            '    return false;\n}\n\n/* ------------------------------------------------------------------------ */\n/* Code points to a glyph',
            "Close runtime emoji dispatch")
    replace("src/cui_emoji.c",
            '    snprintf(p, sizeof p, "%s\\\\Fonts\\\\seguiemj.ttf", win ? win : "C:\\\\Windows");',
            '    int n = snprintf(p, sizeof p, "%s\\\\Fonts\\\\seguiemj.ttf", win && *win ? win : "C:\\\\Windows");\n'
            '    if (n < 0 || (size_t)n >= sizeof p) return false;',
            "Reject a truncated Windows emoji font path instead of opening a different file")
    changes.extend(adapt_widgets(destination))
    changes.extend(adapt_text_renderer(destination))
    changes.extend(adapt_grid(destination))
    return changes
