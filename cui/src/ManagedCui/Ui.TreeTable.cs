using static global::Managed.Forms.Cui;

namespace Cui.Managed;

public readonly record struct TreeTableItem(string Name, int Parent, bool Folder = false, bool Open = false);

public sealed unsafe class TreeTableModel
{
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly TreeTableItem[] _items;
    internal readonly cui_tree_node[] Nodes;
    internal readonly State<int> Cursor = new(-1);
    internal int Root;

    public TreeTableModel(ReadOnlySpan<TreeTableItem> items)
    {
        if (items.IsEmpty) throw new ArgumentException("A tree table needs at least one item.", nameof(items));
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            ArgumentException.ThrowIfNullOrEmpty(item.Name);
            if (item.Parent < -1 || item.Parent >= i || (item.Parent >= 0 && !items[item.Parent].Folder))
                throw new ArgumentException("Each item must be a root or point to a preceding folder.", nameof(items));
        }

        _items = items.ToArray();
        Nodes = new cui_tree_node[items.Length];
        Reset();
    }

    internal void CheckThread()
    {
        if (_owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException("Use the tree table on its creating thread.");
    }

    public string Name(int index) { CheckThread(); return _items[index].Name; }
    public bool IsFolder(int index) { CheckThread(); return _items[index].Folder; }
    public int Parent(int index) { CheckThread(); return Nodes[index].parent; }
    public bool IsOpen(int index) { CheckThread(); return (Nodes[index].flags & CUI_TREE_OPEN) != 0; }

    public void SetOpen(int index, bool open)
    {
        CheckThread();
        if (!_items[index].Folder) return;
        if (open) Nodes[index].flags |= CUI_TREE_OPEN;
        else Nodes[index].flags &= ~unchecked((uint)CUI_TREE_OPEN);
    }

    public int CountChildren(int index)
    {
        CheckThread();
        var count = 0;
        for (var child = Nodes[index].first_child; child >= 0; child = Nodes[child].next_sibling) count++;
        return count;
    }

    public void Reset()
    {
        CheckThread();
        var last = new int[Nodes.Length + 1];
        Array.Fill(last, -1);
        Root = 0;
        Cursor.Value = -1;
        for (var i = 0; i < _items.Length; i++)
        {
            var item = _items[i];
            uint flags = item.Folder ? CUI_TREE_HAS_CHILDREN : 0u;
            if (item.Folder && item.Open) flags |= CUI_TREE_OPEN;
            Nodes[i] = new cui_tree_node { parent = item.Parent, first_child = -1, next_sibling = -1, flags = flags };
            ref var predecessor = ref last[item.Parent < 0 ? _items.Length : item.Parent];
            if (predecessor >= 0) Nodes[predecessor].next_sibling = i;
            else if (item.Parent >= 0) Nodes[item.Parent].first_child = i;
            predecessor = i;
        }
    }

    public void MoveToTopLevel(int index)
    {
        if (Parent(index) < 0) return;
        int last = Root;
        while (Nodes[last].next_sibling >= 0) last = Nodes[last].next_sibling;
        fixed (cui_tree_node* nodes = Nodes)
            Root = cui_tree_move(nodes, Nodes.Length, Root, &index, 1, last, CUI_TREE_DROP_AFTER);
    }
}

public readonly record struct TreeTableDrop(ReadOnlyMemory<int> Nodes, int Parent);

public sealed unsafe partial class Ui
{
    // The tree calls its label callback synchronously with a frame-owned table.
    private static byte* TreeTableLabel(void* names, int node) => ((byte**)names)[node];

    public TreeTableDrop? TreeTable(string id, ReadOnlySpan<GridColumn> columns, TreeTableModel model,
        ReadOnlySpan<ReadOnlyMemory<string>> details, Size height, bool draggable = false)
    {
        CheckFrame();
        CheckBegin();
        ArgumentNullException.ThrowIfNull(model);
        model.CheckThread();
        if (columns.Length is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(columns));
        if (details.Length != model.Nodes.Length) throw new ArgumentException("Provide details for every tree item.", nameof(details));
        foreach (var row in details)
            if (row.Length != columns.Length - 1) throw new ArgumentException("Provide one detail per non-name column.", nameof(details));
        Validate(height);
        var names = (byte**)_arena.Allocate(checked(model.Nodes.Length * sizeof(byte*)));
        for (var i = 0; i < model.Nodes.Length; i++) names[i] = Utf8Required(model.Name(i));
        var nodes = CopyFrameValues<cui_tree_node>(model.Nodes);
        var opts = new cui_tree_table_opts
        {
            height = ToNative(height), root = model.Root, cursor = BindInt(model.Cursor), guides = true,
            label = &TreeTableLabel, user = names, draggable = draggable
        };

        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            cui_tree_table_begin_ex(_ctx, name, CopyGridColumn(columns), columns.Length, nodes, model.Nodes.Length, &opts);
        cui_tree_table_events events;
        try
        {
            int row;
            while ((row = cui_tree_table_row(_ctx)) >= 0)
            {
                var flags = nodes[row].flags;
                var icon = (flags & CUI_TREE_HAS_CHILDREN) == 0 ? Icons.File :
                    (flags & CUI_TREE_OPEN) != 0 ? Icons.FolderOpen : Icons.Folder;
                cui_tree_table_name(_ctx, names[row], Utf8Required(icon));
                foreach (var detail in details[row].Span) DataGridCellText(detail);
            }
        }
        finally
        {
            events = cui_tree_table_end(_ctx);
            for (var i = 0; i < events.load_count; i++)
                nodes[events.load[i]].flags &= ~unchecked((uint)CUI_TREE_LOADING);
            new ReadOnlySpan<cui_tree_node>(nodes, model.Nodes.Length).CopyTo(model.Nodes);
            SyncState();
        }

        if (events.drop_count == 0) return null;
        var dropped = new ReadOnlySpan<int>(events.dropped, events.drop_count).ToArray();
        fixed (cui_tree_node* modelNodes = model.Nodes)
            model.Root = cui_tree_move(modelNodes, model.Nodes.Length, model.Root, events.dropped,
                events.drop_count, events.drop_target, events.drop_where);

        var parent = events.drop_where == CUI_TREE_DROP_INSIDE ? events.drop_target : model.Parent(events.drop_target);
        if (parent >= 0) model.SetOpen(parent, true);
        return new TreeTableDrop(dropped, parent);
    }

    public UiScope TreeTableMenuBegin(string id, out int node)
    {
        CheckFrame();
        CheckBegin();
        var selected = -1;
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        bool open;
        fixed (byte* name = utf8.Bytes)
            open = cui_tree_table_menu_begin(_ctx, name, &selected) != 0;
        node = selected;
        return TrackScope(ScopeKind.TreeTableMenu, open, 0);
    }

    public void SetClipboardText(string text)
    {
        CheckFrame();
        ArgumentNullException.ThrowIfNull(text);
        using var utf8 = new ScopedUtf8(text, stackalloc byte[256]);
        fixed (byte* pointer = utf8.Bytes)
            cui_set_clipboard_text(_ctx, pointer);
    }
}
