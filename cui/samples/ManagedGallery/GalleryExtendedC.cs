using System.Globalization;
using Cui.Managed;

namespace Cui.ManagedGallery;

public sealed partial class GalleryDemo
{
    private void DrawExtendedC(Ui ui, int index)
    {
        switch (index)
        {
            case 27: DrawCreativeControls(ui); break;
            case 28: DrawCanvasAndBars(ui); break;
            case 29: DrawVoice(ui); break;
        }
    }

    private static readonly string[] tagNames = ["Pending", "In progress", "Submitted", "In review", "Success", "Failed", "Expired"];
    private readonly bool[] removedTags = new bool[tagNames.Length];
    private float coffee = .37f, train = .8f, hue = 190, kelvin = 5600, opacity = .72f;
    private bool pickingColor;
    private int variations = 3, generatedVariations;
    private readonly Color[] creativePalette =
        [Color.Rgb(0xeef0f5), Color.Rgb(0x5c6370), Color.Rgb(0x37c6d0), Color.Rgb(0x1f3a5f), Color.Rgb(0xf2bd68)];
    private readonly bool[] paletteLocks = new bool[5];
    private uint paletteSeed = 7, imageSeed = 1234567890;
    private int aspect = 1, background, imageFormat, savedFormat = -1;
    private bool imageSeedLocked;
    private static readonly string[] backgrounds = ["hidden", "visible"];
    private static readonly string[] imageFormats = ["png", "jpg", "webp"];
    private static readonly string[] imageSizes = ["2.4 MB", "640 KB", "410 KB"];

    private void DrawCreativeControls(Ui ui)
    {
        Section(ui, "Status tag", "An icon, a label and a tinted fill for each state. Click a small tag to remove it.");
        using (ui.RowBegin(new Box { Gap = 8, Wrap = true }))
            for (var i = 0; i < tagNames.Length; i++) ui.StatusTag(tagNames[i], (TagStatus)i);

        using (ui.RowBegin(new Box { Gap = 6, Wrap = true, Align = Align.Center }))
        {
            var any = false;
            for (var i = 0; i < tagNames.Length; i++)
            {
                if (removedTags[i]) continue;
                any = true;
                if (ui.StatusTag(tagNames[i], (TagStatus)i, ControlSize.Sm, removable: true)) removedTags[i] = true;
            }
            if (!any && ui.Button("Bring them back", new ButtonOpts { Size = ControlSize.Sm, Variant = ButtonVariant.Ghost }))
                Array.Clear(removedTags);
        }

        Section(ui, "Ratio slider", "Two named parts with a bar between them. Drag it or use the arrow keys (Shift for steps of ten).");
        using (ui.ColumnBegin(new Box { Gap = 12, Width = Size.Fill }))
        {
            ui.RatioSlider("COFFEE", "MILK", ref coffee, Tone.Warning);
            ui.RatioSlider("TRAIN", "TEST", ref train, Tone.Info);
        }

        Section(ui, "Gradient and step sliders", "The track is the value: a hue, a white balance, an opacity. Step sliders snap to a few stops.");
        var grid = new Box { Dir = Dir.Grid, Columns = 2, MinColumnWidth = 260, Gap = 12, Width = Size.Fill };
        using (ui.BoxBegin(grid))
        {
            ui.GradientSlider("Hue", ref hue, 0, 360, swatch: true);
            var whiteBalance = ui.GradientSlider("White balance", ref kelvin, 2500, 10000, GradientTrack.Temperature,
                step: 100, tool: new(Icons.Target, "Pick from image", pickingColor));
            if ((whiteBalance & WellActions.Action) != 0) pickingColor = !pickingColor;
            ui.GradientSlider("Opacity", ref opacity, 0, 1, GradientTrack.Opacity, Color.Rgb(0x2bb8a6));
            var made = generatedVariations == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"{variations} · generated {generatedVariations} times");
            if ((ui.StepSlider("Variations", ref variations, 1, 4, new(new(Icons.RefreshCw, "Generate"), made)) & WellActions.Action) != 0)
                generatedVariations++;
        }

        Section(ui, "Palette strip", "Click a swatch to lock it, then shuffle the rest.");
        ui.PaletteStrip("Color palette", creativePalette, paletteLocks, ref paletteSeed, "Click a swatch to lock it");

        Section(ui, "Aspect ratio, options and seed", "Each ratio drawn as its own shape, a choice with the action it feeds, and a seed that rolls.");
        using (ui.ColumnBegin(new Box { Gap = 12, Width = Size.Fill }))
        {
            ui.AspectPicker("Aspect ratio", ref aspect, custom: true);
            using (ui.BoxBegin(grid))
            {
                ui.OptionAction("Background", backgrounds, ref background, new(Icons.Scissors, "Cut out"), "erase");
                var size = imageSizes[imageFormat];
                if ((ui.OptionAction("Save as", imageFormats, ref imageFormat, new(Icons.Download, "Download"),
                    savedFormat == imageFormat ? $"saved, {size}" : size) & WellActions.Action) != 0)
                    savedFormat = imageFormat;
            }
            ui.SeedField("Seed", ref imageSeed, ref imageSeedLocked, imageSeedLocked ? "Same image every run" : "Random each run");
        }
    }

    private bool pictureRevealed, keyRevealed, spoilerRevealed;
    private Texture? canvasPicture;

    private void DrawVeils(Ui ui)
    {
        Section(ui, "Veil", "Covers a picture, a secret or a spoiler with moving dots, and dissolves when clicked.");
        using var column = ui.ColumnBegin(new Box { Gap = 12, Pad = 12, Bg = Color.Surface, Border = 1, Radius = 16, Width = Size.Fill, MaxWidth = 420 });
        using (ui.VeilBegin("photo", ref pictureRevealed, new("Sensitive image", "Click to show", Toggle: true, Radius: 10)))
            ui.Image(CanvasPicture(ui), new ImageOpts { Width = Size.Px(234), Height = Size.Px(150), Radius = 10 });

        using (ui.RowBegin(new Box { Gap = 8, Align = Align.Center, Pad = 8, PadX = 10, Bg = Color.SurfaceMuted, Radius = 10, Width = Size.Fill }))
        {
            ui.Text("sk-live-", new TextOpts { Font = Font.Mono, Size = 12.5f, Color = Color.TextSecondary });
            using (ui.BoxBegin(new Box { Width = Size.Fill }))
            using (ui.VeilBegin("key", ref keyRevealed, new(Color: Color.Surface)))
                ui.Text("4f9a82c1e07d55b3a9", new TextOpts { Font = Font.Mono, Size = 12.5f });
            if (ui.Button(keyRevealed ? "Hide" : "Reveal", new ButtonOpts { Size = ControlSize.Sm })) keyRevealed = !keyRevealed;
        }

        using (ui.RowBegin(new Box { Gap = 4, Wrap = true, Align = Align.Center }))
        {
            ui.Text("Finished it last night. The ending:");
            using (ui.VeilBegin("spoiler", ref spoilerRevealed, new(Toggle: true, Radius: 4)))
                ui.Text("the keeper was the narrator");
        }
    }

    private static readonly (float X, float Y, float W, float H, int R, int G, int B)[] hills =
        [(.18f, 1.04f, .54f, .26f, 238, 143, 120), (.92f, 1.08f, .53f, .26f, 184, 96, 106), (.5f, 1.18f, .64f, .28f, 122, 63, 82)];

    private Texture CanvasPicture(Ui ui)
    {
        if (canvasPicture != null) return canvasPicture;
        const int width = 288, height = 360;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            float red = 0, green = 0, blue = 0;
            for (var sample = 0; sample < 4; sample++)
            {
                var fx = x + .25f + .5f * (sample & 1);
                var fy = y + .25f + .5f * (sample >> 1);
                var v = fy / height;
                var sky = v < .48f;
                var k = sky ? v / .48f : (v - .48f) / .52f;
                var r = sky ? 118 + 67 * k : 185 + 57 * k;
                var g = sky ? 169 + 43 * k : 212 + 5 * k;
                var b = sky ? 236 + 10 * k : 246 - 43 * k;
                var dx = fx - width * .66f;
                var dy = fy - height * .32f;
                var distance = MathF.Sqrt(dx * dx + dy * dy) / width;
                var sun = distance < .08f ? 1 : distance < .24f ? .55f * (1 - (distance - .09f) / .15f) : 0;
                r += (255 - r) * sun;
                g += (247 - g) * sun;
                b += (236 - b) * sun;
                foreach (var hill in hills)
                {
                    var hx = (fx / width - hill.X) / hill.W;
                    var hy = (v - hill.Y) / hill.H;
                    if (hx * hx + hy * hy < 1) (r, g, b) = (hill.R, hill.G, hill.B);
                }
                red += r * .25f;
                green += g * .25f;
                blue += b * .25f;
            }
            var offset = (y * width + x) * 4;
            pixels[offset] = (byte)red;
            pixels[offset + 1] = (byte)green;
            pixels[offset + 2] = (byte)blue;
            pixels[offset + 3] = 255;
        }

        return canvasPicture = Own(ui.ImageCreate(width, height, pixels));
    }
}
