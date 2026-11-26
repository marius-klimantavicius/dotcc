using static global::Managed.Forms.Cui;

namespace Cui.Managed;

public enum SpinnerStyle
{
    Arc, Comet, DotMatrix, FillDrain, Radar, Ripple, Upload, Download, Transfer,
    Orbit, Bounce, Scan, Pulse, Spiral, Plasma
}

public enum GaugeStyle { Auto, Arc, Segments, Ring }
public enum TagStatus { Pending, InProgress, Submitted, InReview, Success, Failed, Expired, Custom }
public enum GradientTrack { Hue, Temperature, Opacity }

[Flags]
public enum WellActions { None = 0, Changed = 1, Action = 2 }

public readonly record struct MeterPart(string Name, float Value, Color Color = default, float Density = 0);
public readonly record struct PatternMeterOpts(float Total, string? Label = null, string? Unit = null, bool Grayscale = false);
public readonly record struct VeilOpts(string? Label = null, string? Hint = null, bool Toggle = false, float Radius = 0, Color Color = default);
public readonly record struct WellTool(string? Icon = null, string? Tooltip = null, bool On = false);
public readonly record struct StepSliderOpts(WellTool Tool, string? Display = null);

public sealed unsafe partial class Ui
{
    private T* CopyFrameValues<T>(ReadOnlySpan<T> values) where T : unmanaged
    {
        if (values.IsEmpty) return null;
        var output = (T*)_arena.Allocate(checked(values.Length * sizeof(T)));
        values.CopyTo(new Span<T>(output, values.Length));
        return output;
    }

    public void Spinner(float size, SpinnerStyle style, Color color = default)
    {
        CheckFrame();
        var opts = new cui_spinner_opts { style = (cui_spinner_style)CheckEnum(style), color = ToNative(color) };
        cui_spinner_ex(_ctx, size, &opts);
    }

    public void StatusSpinner(string id, Status status, float size)
    {
        CheckFrame();
        var opts = new cui_status_spinner_opts { size = size };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            cui_status_spinner_ex(_ctx, name, (cui_status)CheckEnum(status), &opts);
    }

    public UiScope SkeletonGroupBegin(bool dither = false, float gap = 0)
    {
        CheckFrame();
        CheckBegin();
        var opts = new cui_skeleton_group_opts { dither = dither, gap = gap };
        cui_skeleton_group_begin_ex(_ctx, &opts);
        return TrackScope(ScopeKind.SkeletonGroup, true, 0);
    }

    public int PatternMeter(string id, ReadOnlySpan<MeterPart> parts, PatternMeterOpts options)
    {
        CheckFrame();
        var native = (cui_meter_part*)_arena.Allocate(checked(parts.Length * sizeof(cui_meter_part)));
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            native[i] = new cui_meter_part { name = Utf8Required(part.Name), value = part.Value, color = ToNative(part.Color), density = part.Density };
        }
        var opts = new cui_pattern_meter_opts
        {
            total = options.Total, label = Utf8(options.Label), unit = Utf8(options.Unit), grayscale = options.Grayscale
        };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            return cui_pattern_meter_ex(_ctx, name, native, parts.Length, &opts);
    }

    public UiScope VeilBegin(string id, ref bool revealed, VeilOpts options = default)
    {
        CheckFrame();
        CheckBegin();
        CBool value = revealed;
        var opts = new cui_veil_opts
        {
            label = Utf8(options.Label), hint = Utf8(options.Hint), toggle = options.Toggle,
            radius = options.Radius, color = ToNative(options.Color)
        };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        bool changed;
        fixed (byte* name = utf8.Bytes)
            changed = cui_veil_begin_ex(_ctx, name, &value, &opts) != 0;
        revealed = value != 0;
        return TrackScope(ScopeKind.Veil, true, changed ? 1 : 0);
    }

    public bool StatusTag(string label, TagStatus status, ControlSize size = default, bool removable = false)
    {
        CheckFrame();
        var opts = new cui_status_tag_opts { size = (cui_control_size)CheckEnum(size), removable = removable };
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes)
            return cui_status_tag_ex(_ctx, text, (cui_tag_status)CheckEnum(status), &opts) != 0;
    }

    public bool RatioSlider(string first, string second, ref float ratio, Tone tone = default)
    {
        CheckFrame();
        var opts = new cui_ratio_slider_opts { tone = (cui_tone)CheckEnum(tone) };
        fixed (float* value = &ratio)
            return cui_ratio_slider_ex(_ctx, Utf8Required(first), Utf8Required(second), value, &opts) != 0;
    }

    public WellActions GradientSlider(string label, ref float value, float min, float max, GradientTrack track = default,
        Color color = default, float step = 0, bool swatch = false, WellTool tool = default)
    {
        CheckFrame();
        var opts = new cui_gradient_slider_opts
        {
            track = (cui_gradient_track)CheckEnum(track), color = ToNative(color), step = step, swatch = swatch,
            tool = Utf8(tool.Icon), tool_tooltip = Utf8(tool.Tooltip), tool_on = tool.On
        };
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes)
        fixed (float* pointer = &value)
            return (WellActions)cui_gradient_slider_ex(_ctx, text, pointer, min, max, &opts);
    }

    public WellActions StepSlider(string label, ref int value, int min, int max, StepSliderOpts options = default)
    {
        CheckFrame();
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes)
        fixed (int* pointer = &value)
        {
            var opts = new cui_step_slider_opts
            {
                tool = Utf8(options.Tool.Icon), tool_tooltip = Utf8(options.Tool.Tooltip),
                tool_on = options.Tool.On, value = Utf8(options.Display)
            };
            return (WellActions)cui_step_slider_ex(_ctx, text, pointer, min, max, &opts);
        }
    }

    public WellActions PaletteStrip(string label, Span<Color> colors, Span<bool> locked, ref uint seed, string display)
    {
        CheckFrame();
        CheckLength(colors.Length, locked.Length, nameof(locked));
        var values = (cui_color*)_arena.Allocate(checked(colors.Length * sizeof(cui_color)));
        for (var i = 0; i < colors.Length; i++) values[i] = ToNative(colors[i]);
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        using var valueText = new ScopedUtf8(display, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes, displayText = valueText.Bytes)
        fixed (uint* seedPointer = &seed)
        fixed (bool* lockedPointer = locked)
        {
            var opts = new cui_palette_strip_opts { seed = seedPointer, value = displayText };
            var actions = (WellActions)cui_palette_strip_ex(_ctx, text, values, (CBool*)lockedPointer, colors.Length, &opts);
            if (actions != WellActions.None)
                for (var i = 0; i < colors.Length; i++) colors[i] = FromNative(values[i], colors[i]);
            return actions;
        }
    }

    public bool AspectPicker(string label, ref int index, bool custom = false)
    {
        CheckFrame();
        var opts = new cui_aspect_picker_opts { custom = custom };
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes)
        fixed (int* pointer = &index)
            return cui_aspect_picker_ex(_ctx, text, pointer, &opts) != 0;
    }

    public WellActions OptionAction(string label, ReadOnlySpan<string> items, ref int index, WellTool tool, string display)
    {
        CheckFrame();
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        using var valueText = new ScopedUtf8(display, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes, displayText = valueText.Bytes)
        fixed (int* pointer = &index)
        {
            var opts = new cui_option_action_opts { tooltip = Utf8(tool.Tooltip), value = displayText, action_on = tool.On };
            return (WellActions)cui_option_action_ex(_ctx, text, Strings(items), items.Length, pointer, Utf8(tool.Icon), &opts);
        }
    }

    public WellActions SeedField(string label, ref uint seed, ref bool locked, string display)
    {
        CheckFrame();
        CBool nativeLocked = locked;
        using var utf8 = new ScopedUtf8(label, stackalloc byte[256]);
        using var valueText = new ScopedUtf8(display, stackalloc byte[256]);
        fixed (byte* text = utf8.Bytes, displayText = valueText.Bytes)
        fixed (uint* pointer = &seed)
        {
            var opts = new cui_seed_field_opts { value = displayText };
            var actions = (WellActions)cui_seed_field_ex(_ctx, text, pointer, &nativeLocked, &opts);
            locked = nativeLocked != 0;
            return actions;
        }
    }
}
