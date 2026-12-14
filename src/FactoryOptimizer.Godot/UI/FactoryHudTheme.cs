using Godot;

namespace FactoryOptimizer.Godot.UI;

internal static class FactoryHudTheme
{
    public static readonly Color Canvas = new("101924");
    public static readonly Color Surface = new("182432");
    public static readonly Color Text = new("e7f0f5");
    public static readonly Color Muted = new("b0c1ce");
    public static readonly Color Accent = new("8ad9dd");
    private static readonly Color Border = new("35495c");

    public static Theme Create()
    {
        var theme = new Theme { DefaultFontSize = 16 };
        theme.SetColor("font_color", "Label", Text);
        theme.SetColor("default_color", "RichTextLabel", Text);
        theme.SetStylebox("panel", "TabContainer", new StyleBoxEmpty());
        theme.SetStylebox("panel", "PopupMenu", Box(Canvas, paddingX: 5, paddingY: 5));
        theme.SetStylebox("hover", "PopupMenu", Box(new Color("30485b")));
        theme.SetConstant("v_separation", "PopupMenu", 14);

        var focus = Box(Colors.Transparent, Accent);
        focus.SetBorderWidthAll(2);
        foreach (string type in new[] { "Button", "OptionButton", "MenuButton" })
        {
            theme.SetStylebox("normal", type, Box(new Color("223344"), Border, 10, 10));
            theme.SetStylebox("hover", type, Box(new Color("30485b"), Border, 10, 10));
            theme.SetStylebox("pressed", type, Box(new Color("294755"), Accent, 10, 10));
            theme.SetStylebox("disabled", type, Box(Surface, Border, 10, 10));
            theme.SetStylebox("focus", type, focus);
        }

        theme.SetTypeVariation("OptimizeButton", "Button");
        theme.SetStylebox("normal", "OptimizeButton", Box(new Color("176364"), Accent, 12, 12));
        theme.SetStylebox("hover", "OptimizeButton", Box(new Color("217174"), Accent, 12, 12));
        theme.SetStylebox("pressed", "OptimizeButton", Box(new Color("134f53"), Accent, 12, 12));
        return theme;
    }

    public static StyleBoxFlat Box(Color background, Color? border = null, int paddingX = 0, int paddingY = 0)
    {
        var box = new StyleBoxFlat
        {
            BgColor = background,
            BorderColor = border ?? Border,
            ContentMarginLeft = paddingX,
            ContentMarginRight = paddingX,
            ContentMarginTop = paddingY,
            ContentMarginBottom = paddingY
        };
        box.SetBorderWidthAll(1);
        box.SetCornerRadiusAll(6);
        return box;
    }
}
