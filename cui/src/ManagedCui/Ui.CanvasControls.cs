using static global::Managed.Forms.Cui;

namespace Cui.Managed;

public enum ToolbarStyle { Plain, Grouped, Floating }
public enum FormatAlignment { Left, Center, Right, Justify }
public enum FormatList { None, Bullets, Numbers, Checks }

[Flags]
public enum FormatActions { None = 0, Changed = 1, Link = 2, Delete = 4, More = 8 }

public readonly record struct ToolbarButtonOpts(string? Label = null, string? Tooltip = null, string? Shortcut = null,
    State<bool>? Toggle = null, Tone Tone = default);

public record struct TextFormat(Tone Color, bool Bold, bool Underline, bool Link,
    int Style, float Size, FormatAlignment Alignment = default, FormatList List = default);

public readonly record struct LiveUser(string Name, Tone Tone, float X = 0, float Y = 0, string? Says = null, bool Speaking = false);
public readonly record struct CanvasToggle(string Icon, string Label, State<bool> On);
public readonly record struct SelectionAction(string Icon, string Label, Tone Tone = default);
public readonly record struct ResultCardOpts(string? Caption, string? Badge, int ImageWidth, int ImageHeight, Size Width);

public sealed unsafe partial class Ui
{
    public UiScope ToolbarBegin(string id, ToolbarStyle style)
    {
        CheckFrame();
        CheckBegin();
        var opts = new cui_toolbar_opts { style = (cui_toolbar_style)CheckEnum(style) };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            cui_toolbar_begin(_ctx, name, &opts);
        return TrackScope(ScopeKind.Toolbar, true, 0);
    }

    public UiScope ToolbarGroupBegin()
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        CheckBegin();
        cui_toolbar_group_begin(_ctx);
        return TrackScope(ScopeKind.ToolbarGroup, true, 0);
    }

    public bool ToolbarButton(string icon, ToolbarButtonOpts options = default)
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        return ToolbarButtonCore(Utf8Required(icon), options);
    }

    public bool ToolbarButton(ToolbarButtonOpts options)
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        return ToolbarButtonCore(null, options);
    }

    private bool ToolbarButtonCore(byte* icon, ToolbarButtonOpts options)
    {
        var native = new cui_tool_opts
        {
            label = Utf8(options.Label), tooltip = Utf8(options.Tooltip), shortcut = Utf8(options.Shortcut),
            tone = (cui_tone)CheckEnum(options.Tone), toggle = BindBool(options.Toggle)
        };
        bool pressed = cui_toolbar_button_ex(_ctx, icon, &native) != 0;
        SyncState();
        return pressed;
    }

    public bool ToolbarPrimary(string icon, string tooltip)
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        using var utf8 = new ScopedUtf8(tooltip, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes)
        {
            var opts = new cui_tool_opts { tooltip = text };
            return cui_toolbar_primary_ex(_ctx, Utf8Required(icon), &opts) != 0;
        }
    }

    public bool ToolbarRadio(string id, ReadOnlySpan<string> icons, ReadOnlySpan<string> labels, ref int index)
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        CheckLength(icons.Length, labels.Length, nameof(labels));
        var opts = new cui_toolbar_radio_opts { labels = Strings(labels) };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
        fixed (int* choice = &index)
            return cui_toolbar_radio_ex(_ctx, name, Strings(icons), icons.Length, choice, &opts) != 0;
    }

    public bool ToolbarCycle(string id, ReadOnlySpan<string> items, ref int index, string tooltip)
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        using var tooltipUtf8 = new ScopedUtf8(tooltip, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes, tip = tooltipUtf8.Bytes)
        fixed (int* choice = &index)
        {
            var opts = new cui_tool_opts { tooltip = tip };
            return cui_toolbar_cycle_ex(_ctx, name, Strings(items), items.Length, choice, &opts) != 0;
        }
    }

    public void ToolbarSeparator()
    {
        CheckFrame();
        RequireScope(ScopeKind.Toolbar);
        cui_toolbar_separator(_ctx);
    }

    public FormatActions FormatBar(string id, ref TextFormat format)
    {
        CheckFrame();
        var native = new cui_text_format
        {
            color = (cui_tone)CheckEnum(format.Color), bold = format.Bold, underline = format.Underline,
            link = format.Link, style = format.Style, size = format.Size,
            align = (cui_format_align)CheckEnum(format.Alignment), list = (cui_format_list)CheckEnum(format.List)
        };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        int action;
        fixed (byte* name = utf8.Bytes)
            action = cui_format_bar_ex(_ctx, name, &native, null);
        format = new TextFormat((Tone)native.color, native.bold != 0, native.underline != 0, native.link != 0,
            native.style, native.size, (FormatAlignment)native.align, (FormatList)native.list);
        return (FormatActions)action;
    }

    public bool NodePin(int pin, string label, int type, bool output = false)
    {
        CheckFrame();
        RequireScope(ScopeKind.Node);
        var opts = new cui_pin_opts { type = type };
        var text = Utf8Required(label);
        return (output ? cui_node_output_ex(_ctx, pin, text, &opts) : cui_node_input_ex(_ctx, pin, text, &opts)) != 0;
    }

    public UiScope NodeContentBegin()
    {
        CheckFrame();
        RequireScope(ScopeKind.Node);
        CheckBegin();
        cui_node_content_begin(_ctx);
        return TrackScope(ScopeKind.NodeContent, true, 0);
    }

    public bool NodeLink(int link, int fromPin, int toPin)
    {
        CheckFrame();
        RequireScope(ScopeKind.NodeEditor);
        return cui_node_link(_ctx, link, fromPin, toPin) != 0;
    }

    private cui_live_user* CopyLiveUsers(ReadOnlySpan<LiveUser> users)
    {
        var native = (cui_live_user*)_arena.Allocate(checked(users.Length * sizeof(cui_live_user)));
        for (var i = 0; i < users.Length; i++)
        {
            var user = users[i];
            native[i] = new cui_live_user
            {
                name = Utf8Required(user.Name), tone = (cui_tone)CheckEnum(user.Tone), x = user.X, y = user.Y,
                says = Utf8(user.Says), speaking = user.Speaking
            };
        }
        return native;
    }

    public void LiveCursors(string id, ReadOnlySpan<LiveUser> users, State<NodeView> view)
    {
        CheckFrame();
        var opts = new cui_live_cursors_opts { view = BindNodeView(view) };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            cui_live_cursors_ex(_ctx, name, CopyLiveUsers(users), users.Length, &opts);
    }

    public void PresencePill(string id, ReadOnlySpan<LiveUser> users)
    {
        CheckFrame();
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            cui_presence_pill_ex(_ctx, name, CopyLiveUsers(users), users.Length, null);
    }

    public void SelectionRing(Color color, string name)
    {
        CheckFrame();
        using var utf8 = new ScopedUtf8(name, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes)
        {
            var opts = new cui_selection_ring_opts { name = text };
            cui_selection_ring_ex(_ctx, ToNative(color), &opts);
        }
    }

    public int CanvasControls(string id, State<NodeView> view, Rect content, ReadOnlySpan<CanvasToggle> toggles)
    {
        CheckFrame();
        ArgumentNullException.ThrowIfNull(view);
        var native = (cui_canvas_toggle*)_arena.Allocate(checked(toggles.Length * sizeof(cui_canvas_toggle)));
        for (var i = 0; i < toggles.Length; i++)
            native[i] = new cui_canvas_toggle { icon = Utf8Required(toggles[i].Icon), label = Utf8Required(toggles[i].Label), on = BindBool(toggles[i].On) };

        var opts = new cui_canvas_controls_opts { content = ToNative(content), toggles = native, toggle_count = toggles.Length };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        int result;
        fixed (byte* name = utf8.Bytes)
            result = cui_canvas_controls_ex(_ctx, name, BindNodeView(view), &opts);
        SyncState();
        return result;
    }

    public bool ResultCard(string id, Texture image, string title, ResultCardOpts options)
    {
        CheckFrame();
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        using var titleUtf8 = new ScopedUtf8(title, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes, heading = titleUtf8.Bytes)
        {
            var opts = new cui_result_card_opts
            {
                caption = Utf8(options.Caption), badge = Utf8(options.Badge),
                image_w = options.ImageWidth, image_h = options.ImageHeight, width = ToNative(options.Width)
            };
            return cui_result_card_ex(_ctx, name, Unwrap(image), heading, &opts) != 0;
        }
    }

    public int SelectionBar(string id, ReadOnlySpan<SelectionAction> actions, Span<bool> selected, Id anchor)
    {
        CheckFrame();
        var native = (cui_selection_action*)_arena.Allocate(checked(actions.Length * sizeof(cui_selection_action)));
        for (var i = 0; i < actions.Length; i++)
            native[i] = new cui_selection_action { icon = Utf8Required(actions[i].Icon), label = Utf8Required(actions[i].Label), tone = (cui_tone)CheckEnum(actions[i].Tone) };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
        fixed (bool* selection = selected)
        {
            var opts = new cui_selection_bar_opts { selected = (CBool*)selection, item_count = selected.Length, anchor = Unwrap(anchor) };
            return cui_selection_bar_ex(_ctx, name, 0, native, actions.Length, &opts);
        }
    }
}
