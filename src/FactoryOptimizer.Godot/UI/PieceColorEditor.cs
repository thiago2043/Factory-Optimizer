using Godot;

namespace FactoryOptimizer.Godot.UI;

internal sealed partial class PieceColorEditor : HBoxContainer
{
    private readonly ColorPickerButton _picker;
    private readonly Button _reset;
    private readonly Color _automaticColor;

    public Color? CustomColor { get; private set; }
    public string? ColorHex => CustomColor is { } color ? "#" + color.ToHtml(false) : null;
    public event Action? Changed;

    public PieceColorEditor(Color automaticColor)
    {
        _automaticColor = automaticColor;
        _picker = new ScreenColorPickerButton
        {
            Color = automaticColor,
            EditAlpha = false,
            CustomMinimumSize = new Vector2(48, 36),
            TooltipText = "Escolha a cor da peça ou use o conta-gotas na paleta."
        };
        _reset = new Button
        {
            Text = "Automática",
            Disabled = true,
            TooltipText = "Volta à cor definida pelo aplicativo."
        };
        _picker.ColorChanged += color =>
        {
            CustomColor = color;
            _reset.Disabled = false;
            Changed?.Invoke();
        };
        _reset.Pressed += () =>
        {
            LoadColor(null);
            Changed?.Invoke();
        };
        AddChild(new Label { Text = "Cor no mapa", SizeFlagsHorizontal = SizeFlags.ExpandFill });
        AddChild(_picker);
        AddChild(_reset);
    }

    public void LoadColor(string? colorHex)
    {
        CustomColor = colorHex is null ? null : Color.FromHtml(colorHex);
        _picker.Color = CustomColor ?? _automaticColor;
        _reset.Disabled = CustomColor is null;
    }
}
