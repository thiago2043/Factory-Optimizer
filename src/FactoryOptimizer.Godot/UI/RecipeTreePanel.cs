using FactoryOptimizer.Core.Solvers.Production;
using Godot;

namespace FactoryOptimizer.Godot.UI;

internal partial class RecipeTreePanel : VBoxContainer
{
    private readonly OptionButton _source = new();
    private readonly Tree _tree = new();
    private readonly Label _notice = new();
    private readonly RichTextLabel _detail = new();

    public event Action? SourceChanged;
    public bool ShowFactory
    {
        get => _source.Selected == 1;
        set => _source.Select(value ? 1 : 0);
    }

    public RecipeTreePanel()
    {
        Name = "RecipeTreePage";
        AddThemeConstantOverride("separation", 8);

        _source.Name = "RecipeTreeSource";
        _source.CustomMinimumSize = new Vector2(0, 44);
        _source.TooltipText = "Escolha a origem dos dados exibidos na árvore.";
        _source.AddItem("Meta de produção");
        _source.AddItem("Fábrica e otimização");
        CatalogEditorTabs.DescribeOptions(_source, "Mostra receitas, insumos e máquinas necessários para a meta configurada.",
            "Mostra os fluxos e as dependências da fábrica carregada ou da última otimização.");
        _source.ItemSelected += _ => SourceChanged?.Invoke();
        AddChild(_source);

        _notice.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _notice.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        AddChild(_notice);

        _tree.Name = "RecipeDependencies";
        _tree.HideRoot = true;
        _tree.ScrollHorizontalEnabled = true;
        _tree.SizeFlagsVertical = SizeFlags.ExpandFill;
        _tree.AddThemeConstantOverride("v_separation", 12);
        _tree.ItemSelected += () => ShowDetail(_tree.GetSelected());
        _tree.ItemActivated += () =>
        {
            if (_tree.GetSelected() is { } item && item.GetChildCount() > 0)
                item.Collapsed = !item.Collapsed;
        };
        AddChild(_tree);

        _detail.SelectionEnabled = true;
        _detail.CustomMinimumSize = new Vector2(0, 72);
        AddChild(_detail);
    }

    public void ShowNodes(IReadOnlyList<RecipeTreeNode> nodes, string emptyMessage = "")
    {
        _tree.Clear();
        _tree.Visible = nodes.Count > 0;
        _detail.Visible = _tree.Visible;
        _notice.Visible = !_tree.Visible;
        _notice.Text = emptyMessage;
        var root = _tree.CreateItem();
        foreach (var node in nodes) AddBranch(root, node, 0);
        if (root.GetFirstChild() is { } first)
        {
            first.Select(0);
            ShowDetail(first);
        }
    }

    private bool AddBranch(TreeItem parent, RecipeTreeNode node, int depth)
    {
        var item = _tree.CreateItem(parent);
        item.SetText(0, node.Text);
        item.SetMetadata(0, node.Detail ?? "");
        item.SetTooltipText(0, node.Detail is null ? node.Text : $"{node.Text}\n{node.Detail}");
        if (node.IsWarning) item.SetCustomColor(0, new Color("ffc178"));
        bool hasWarning = node.IsWarning;
        if (node.Children is not null)
            foreach (var child in node.Children)
                hasWarning |= AddBranch(item, child, depth + 1);
        item.Collapsed = depth >= 1 && !hasWarning;
        return hasWarning;
    }

    private void ShowDetail(TreeItem? item)
    {
        if (item is null) return;
        string detail = item.GetMetadata(0).AsString();
        _detail.Text = detail.Length == 0 ? item.GetText(0) : $"{item.GetText(0)}\n{detail}";
    }
}
