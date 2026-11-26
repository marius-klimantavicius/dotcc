using System.Globalization;
using Cui.Managed;

namespace Cui.ManagedGallery;

public sealed partial class GalleryDemo
{
    private readonly State<bool> showNumbers = new(true);
    private readonly State<bool> boldTool = new(false);
    private readonly State<bool> italicTool = new(false);
    private int canvasMode;
    private static readonly string[] canvasModeIcons = [Icons.Move, Icons.SquarePen, Icons.Type];
    private static readonly string[] canvasModeNames = ["Move", "Draw", "Text"];
    private TextFormat textFormat = new(Tone.Rose, true, false, false, 0, 44);
    private int formatDeletes;
    private readonly State<NodeView> canvasView = new(new NodeView { X = 10, Y = 6, Zoom = 1 });
    private readonly float[] canvasNodeX = [36, 36, 330];
    private readonly float[] canvasNodeY = [64, 206, 124];
    private static readonly string[] canvasNodeTitles = ["Positive", "Negative", "Generate"];
    private static readonly string[] canvasNodeBodies =
        ["A black bear, minimalist style, soft gradients", "No text, no people", "Steps 30 · dpm++ 2M"];
    private readonly State<bool> showCanvasGrid = new(true);
    private readonly State<bool> showLayers = new(false);
    private readonly LiveUser[] canvasPeople = new LiveUser[3];
    private readonly State<bool> savedCanvasResult = new(false);
    private int canvasScale = 1, canvasFileType;
    private static readonly string[] canvasScales = ["1x", "2x", "4x"];
    private static readonly string[] canvasFileTypes = ["PNG", "JPG", "WEBP"];
    private readonly bool[] selectedCanvasFiles = [true, true, true, false, false];
    private static readonly string[] canvasFiles = ["hero-dark.png", "hero-light.png", "social-card.png", "icon-512.png", "thumb@2x.png"];
    private static readonly string[] canvasFileSizes = ["2.4 MB", "2.3 MB", "812 KB", "96 KB", "140 KB"];
    private static readonly SelectionAction[] canvasActions =
        [new(Icons.Move, "Move"), new(Icons.Copy, "Copy"), new(Icons.Trash2, "Delete", Tone.Danger)];

    private void DrawCanvasAndBars(Ui ui)
    {
        Section(ui, "Grouped toolbar", "Raised groups in one pill, an inset set of modes and a primary action. Narrow the window and the end folds into the “more” menu.");
        using (ui.ToolbarBegin("canvas-tools", ToolbarStyle.Grouped))
        {
            using (ui.ToolbarGroupBegin())
            {
                ui.ToolbarButton(Icons.Undo2, new(Tooltip: "Undo", Shortcut: "Ctrl Z"));
                ui.ToolbarButton(Icons.Redo2, new(Tooltip: "Redo", Shortcut: "Ctrl Shift Z"));
            }

            using (ui.ToolbarGroupBegin())
            {
                ui.ToolbarButton(new ToolbarButtonOpts(Label: "123", Tooltip: "Numbers", Toggle: showNumbers));
                ui.ToolbarButton(Icons.Bold, new(Tooltip: "Bold", Toggle: boldTool));
                ui.ToolbarButton(Icons.Italic, new(Tooltip: "Italic", Toggle: italicTool));
                ui.ToolbarRadio("mode", canvasModeIcons, canvasModeNames, ref canvasMode);
            }
            ui.ToolbarPrimary(Icons.Sparkles, "Generate");
        }

        Section(ui, "Format bar", "Color, bold, underline, link, the text style (each previewed at its size), alignment and lists. Delete asks first.");
        var formatAction = ui.FormatBar("format", ref textFormat);
        if ((formatAction & FormatActions.Delete) != 0) formatDeletes++;
        if ((formatAction & FormatActions.Link) != 0) textFormat.Link = !textFormat.Link;
        ui.Muted(formatDeletes == 0 ? "The bar edits one struct; the app applies it to the selection."
            : string.Create(CultureInfo.InvariantCulture, $"Deleted {formatDeletes} time{(formatDeletes == 1 ? "" : "s")}."));

        Section(ui, "Live cursors and canvas controls", "Three people on one canvas: their pointers glide to where they move, one talks, one has a node selected. The rail zooms in steps; click the percentage to reset.");
        DrawCollaborativeCanvas(ui);

        Section(ui, "Result card and selection bar", "A picture with its status and caption, and its actions in a floating toolbar. Tick files and a bar slides up; Esc clears.");
        DrawCanvasResult(ui);
    }

    private void DrawCollaborativeCanvas(Ui ui)
    {
        canvasPeople[0] = new LiveUser("Paul", Tone.Warning, Speaking: true);
        canvasPeople[1] = new LiveUser("Kate", Tone.Info);
        canvasPeople[2] = new LiveUser("Mario", Tone.Rose);
        double now = ui.Time();
        for (var i = 0; i < canvasPeople.Length; i++)
        {
            var step = (uint)(now / (1.6 + .4 * i));
            var hash = unchecked(step * 2654435761u + (uint)i * 40503u);
            canvasPeople[i] = canvasPeople[i] with
            {
                X = 60 + (float)(hash % 420),
                Y = 60 + (float)((hash >> 12) % 220),
                Says = i == 1 && step % 3 != 0 ? "Bumping steps to 40?" : null
            };
        }
        ui.RequestWakeup(.4f);

        using var stack = ui.BoxBegin(new Box { Dir = Dir.Stack, Width = Size.Fill, Height = Size.Px(360), Radius = 14, Clip = true });
        using (var editor = ui.NodeEditorBegin("canvas-graph", canvasView, new NodeEditorOpts { Height = Size.Px(360), NoGrid = !showCanvasGrid.Value }))
        {
            if (editor.IsOpen)
            {
                for (var i = 0; i < canvasNodeTitles.Length; i++)
                {
                    using (ui.NodeBegin(i, ref canvasNodeX[i], ref canvasNodeY[i], canvasNodeTitles[i], new NodeOpts { Width = 184 }))
                    {
                        if (i < 2)
                            ui.NodePin(i + 1, i == 0 ? "Prompt" : "Avoid", 1, output: true);
                        else
                        {
                            ui.NodePin(3, "Prompt", 1);
                            ui.NodePin(4, "Avoid", 1);
                        }

                        using var content = ui.NodeContentBegin();
                        ui.Text(canvasNodeBodies[i], new TextOpts { Size = 12, Color = Color.TextSecondary });
                    }
                    if (i == 2) ui.SelectionRing(ui.ColorOf(Color.Warning), "Paul");
                }
                ui.NodeLink(1, 1, 3);
                ui.NodeLink(2, 2, 4);
            }
        }

        var bounds = new Rect(canvasNodeX[0], canvasNodeY[0], canvasNodeX[2] + 184 - canvasNodeX[0], 290);
        ui.CanvasControls("canvas-zoom", canvasView, bounds, [new(Icons.Eye, "Show grid", showCanvasGrid), new(Icons.Layers, "Layers", showLayers)]);
        ui.LiveCursors("canvas-people", canvasPeople, canvasView);
        using (ui.BoxBegin(new Box { Pad = 12 }))
            ui.PresencePill("canvas-here", canvasPeople);
    }

    private void DrawCanvasResult(Ui ui)
    {
        using var row = ui.RowBegin(new Box { Gap = 28, Wrap = true, Align = Align.Start, Width = Size.Fill, PadBottom = 60 });
        using (ui.ColumnBegin(new Box { Gap = 10, Align = Align.Center, MinWidth = 360 }))
        {
            ui.ResultCard("canvas-result", CanvasPicture(ui), "Final result",
                new("Minimal illustration, soft gradients and smooth shapes against a clear sky", "Done in 4.2 s", 288, 360, Size.Px(344)));
            using var toolbar = ui.ToolbarBegin("canvas-result-actions", ToolbarStyle.Floating);
            ui.ToolbarButton(Icons.Maximize2, new(Tooltip: "Expand"));
            ui.ToolbarButton(Icons.Bookmark, new(Tooltip: "Save", Toggle: savedCanvasResult, Tone: Tone.Warning));
            ui.ToolbarButton(Icons.Copy, new(Tooltip: "Copy"));
            ui.ToolbarButton(Icons.PanelLeft, new(Tooltip: "Compare"));
            ui.ToolbarSeparator();
            ui.ToolbarCycle("scale", canvasScales, ref canvasScale, "Scale");
            ui.ToolbarCycle("type", canvasFileTypes, ref canvasFileType, "Format");
            ui.ToolbarSeparator();
            ui.ToolbarButton(Icons.Download, new(Tooltip: "Download"));
        }

        using (ui.ColumnBegin(new Box
        {
            Id = "canvas-files", Width = Size.Fill, MinWidth = 280, MaxWidth = 520,
            Pad = 4, Gap = 2, Bg = Color.Surface, Border = 1, Radius = 14
        }))
        {
            for (var i = 0; i < canvasFiles.Length; i++)
            {
                using var id = ui.PushIdInt(i);
                using var file = ui.RowBegin(new Box
                {
                    Width = Size.Fill, Height = Size.Px(44), PadX = 10, Gap = 12, Align = Align.Center, Radius = 10,
                    Bg = selectedCanvasFiles[i] ? Color.AccentSubtle : Color.Transparent
                });
                ui.Checkbox("##pick", ref selectedCanvasFiles[i]);
                ui.Icon(Icons.Image, 15, ui.ColorOf(Color.TextMuted));
                using (ui.BoxBegin(new Box { Width = Size.Fill })) ui.Label(canvasFiles[i]);
                ui.Text(canvasFileSizes[i], new TextOpts { Size = 12, Color = Color.TextMuted, Tabular = true });
            }
        }
        ui.SelectionBar("canvas-bulk", canvasActions, selectedCanvasFiles, ui.MakeId("canvas-files"));
    }
}
