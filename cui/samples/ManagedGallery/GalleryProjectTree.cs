using System.Globalization;
using Cui.Managed;

namespace Cui.ManagedGallery;

public sealed partial class GalleryDemo
{
    private static readonly TreeTableItem[] projectFiles =
    [
        new("src", -1, Folder: true, Open: true), new("core.c", 0), new("layout.c", 0), new("widgets.c", 0),
        new("render", 0, Folder: true), new("software.c", 4), new("opengl.c", 4),
        new("docs", -1, Folder: true, Open: true), new("guide.md", 7), new("components.md", 7),
        new("assets", -1, Folder: true), new("logo.png", 10), new("README.md", -1), new("LICENSE", -1)
    ];

    private static readonly string[][] projectDetails =
    [
        ["", "Folder"], ["24 KB", "C source"], ["31 KB", "C source"], ["54 KB", "C source"],
        ["", "Folder"], ["34 KB", "C source"], ["21 KB", "C source"],
        ["", "Folder"], ["18 KB", "Markdown"], ["77 KB", "Markdown"],
        ["", "Folder"], ["12 KB", "PNG image"], ["6 KB", "Markdown"], ["1 KB", "Text"]
    ];

    private static readonly ReadOnlyMemory<string>[] projectCells = Array.ConvertAll(projectDetails, cells => (ReadOnlyMemory<string>)cells);
    private static readonly GridColumn[] projectColumns =
    [
        new() { Title = "Name", Width = 240, Align = TextAlign.Left },
        new() { Title = "Size", Width = 90, Align = TextAlign.Right, Priority = 1 },
        new() { Title = "Kind", Width = 120, Align = TextAlign.Left, Priority = 2 }
    ];

    private readonly TreeTableModel projectTree = new(projectFiles);
    private string projectStatus = "Drag files and folders to move them. Hold over a closed folder to open it.";

    private void DrawProjectTree(Ui ui)
    {
        Section(ui, "Tree table", "Drag rows to move them: before, after or into a folder. Esc cancels; Shift and Ctrl select several. Right-click a row, or press Shift+F10, for its menu.");
        var moved = ui.TreeTable("project", projectColumns, projectTree, projectCells, Size.Px(400), draggable: true);
        if (moved is { } drop)
        {
            var what = drop.Nodes.Length == 1 ? projectTree.Name(drop.Nodes.Span[0])
                : string.Create(CultureInfo.InvariantCulture, $"{drop.Nodes.Length} items");
            projectStatus = drop.Parent < 0 ? $"Moved {what} to the top level." : $"Moved {what} into {projectTree.Name(drop.Parent)}.";
        }

        using (var menu = ui.TreeTableMenuBegin("project", out var node))
            if (menu.IsOpen) DrawProjectMenu(ui, node);

        using var row = ui.RowBegin(new Box { Gap = 8, Align = Align.Center, Wrap = true });
        if (ui.Button("Reset", new ButtonOpts { Icon = Icons.RotateCcw, Variant = ButtonVariant.Outline }))
        {
            projectTree.Reset();
            projectStatus = "Back to the start.";
        }
        ui.Muted(projectStatus);
    }

    private void DrawProjectMenu(Ui ui, int node)
    {
        var name = projectTree.Name(node);
        var folder = projectTree.IsFolder(node);
        if (folder)
        {
            var open = projectTree.IsOpen(node);
            if (ui.MenuItem(open ? "Collapse" : "Expand", new MenuItemOpts { Icon = open ? Icons.Folder : Icons.FolderOpen }))
                projectTree.SetOpen(node, !open);
        }
        else if (ui.MenuItem("Open", new MenuItemOpts { Icon = Icons.ExternalLink }))
            projectStatus = $"Opened {name}.";

        if (ui.MenuItem("Copy name", new MenuItemOpts { Icon = Icons.Copy }))
        {
            ui.SetClipboardText(name);
            projectStatus = $"Copied “{name}”.";
        }

        if (ui.MenuItem("Info", new MenuItemOpts { Icon = Icons.Info }))
        {
            var children = projectTree.CountChildren(node);
            projectStatus = folder ? string.Create(CultureInfo.InvariantCulture, $"{name}: folder, {children} item{(children == 1 ? "" : "s")}.")
                : $"{name}: {projectDetails[node][1]}, {projectDetails[node][0]}.";
        }

        ui.MenuSeparator();
        if (ui.MenuItem("Move to top level", new MenuItemOpts { Icon = Icons.ArrowUp, Disabled = projectTree.Parent(node) < 0 }))
        {
            projectTree.MoveToTopLevel(node);
            projectStatus = $"Moved {name} to the top level.";
        }
    }
}
