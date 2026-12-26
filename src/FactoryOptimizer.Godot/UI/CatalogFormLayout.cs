using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Estrutura fixa em 3 zonas para editores de catálogo rápidos:
/// cabeçalho fixo (busca, lista e ações de entrada), meio rolável (Essencial aberto + Avançado recolhido)
/// e rodapé fixo sempre visível (Salvar, Salvar e Novo, Excluir).
/// </summary>
public sealed class CatalogFormLayout
{
    public VBoxContainer Root { get; }
    public VBoxContainer HeaderBox { get; }
    public LineEdit SearchEdit { get; }
    public ScrollContainer Scroll { get; }
    public VBoxContainer EssentialBox { get; }
    public FoldableContainer AdvancedSection { get; }
    public VBoxContainer AdvancedBox { get; }
    public VBoxContainer FooterBox { get; }

    public CatalogFormLayout(string nodeName, string searchPlaceholder = "Filtrar por nome ou tag…")
    {
        Root = new VBoxContainer
        {
            Name = nodeName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        Root.AddThemeConstantOverride("separation", 6);

        var headerMargin = new MarginContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        headerMargin.AddThemeConstantOverride("margin_left", 8);
        headerMargin.AddThemeConstantOverride("margin_right", 10);
        headerMargin.AddThemeConstantOverride("margin_top", 6);
        Root.AddChild(headerMargin);

        HeaderBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        HeaderBox.AddThemeConstantOverride("separation", 5);
        headerMargin.AddChild(HeaderBox);

        SearchEdit = new LineEdit
        {
            PlaceholderText = searchPlaceholder,
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Filtra rapidamente os itens da lista por nome, ID ou tag."
        };

        Scroll = new ScrollContainer
        {
            Name = $"{nodeName}Scroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        Root.AddChild(Scroll);

        var scrollMargin = new MarginContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scrollMargin.AddThemeConstantOverride("margin_left", 8);
        scrollMargin.AddThemeConstantOverride("margin_right", 16);
        scrollMargin.AddThemeConstantOverride("margin_top", 4);
        scrollMargin.AddThemeConstantOverride("margin_bottom", 8);
        Scroll.AddChild(scrollMargin);

        var middleStack = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        middleStack.AddThemeConstantOverride("separation", 6);
        scrollMargin.AddChild(middleStack);

        EssentialBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        EssentialBox.AddThemeConstantOverride("separation", 6);
        middleStack.AddChild(EssentialBox);

        middleStack.AddChild(new HSeparator());

        AdvancedSection = new FoldableContainer
        {
            Title = "Opções avançadas",
            Folded = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        middleStack.AddChild(AdvancedSection);

        AdvancedBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        AdvancedBox.AddThemeConstantOverride("separation", 6);
        AdvancedSection.AddChild(AdvancedBox);

        var footerPanel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        footerPanel.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(FactoryHudTheme.Canvas, paddingX: 8, paddingY: 6));
        Root.AddChild(footerPanel);

        FooterBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        FooterBox.AddThemeConstantOverride("separation", 4);
        footerPanel.AddChild(FooterBox);
    }

    public void SetAdvancedCount(int configuredCount)
    {
        AdvancedSection.Title = configuredCount > 0
            ? $"Opções avançadas ({configuredCount} configurada{(configuredCount == 1 ? "" : "s")})"
            : "Opções avançadas";
    }
}
