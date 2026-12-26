using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using Godot;

namespace FactoryOptimizer.Godot.UI;

internal sealed partial class VoxelPaintPanel : VBoxContainer
{
    private readonly Dictionary<PaintTarget, string> _paint = new();
    private readonly HashSet<PaintTarget> _edited = new();
    private readonly OptionButton _scope = new() { ClipText = true, FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 40),
        TooltipText = "Escolha qual parte da peça o pincel ou a borracha altera." };
    private readonly ScreenColorPickerButton _color = new()
    {
        Color = new Color(0.20f, 0.70f, 0.97f), EditAlpha = false, CustomMinimumSize = new Vector2(48, 40),
        TooltipText = "Escolha a cor do pincel ou use o conta-gotas na paleta."
    };
    private readonly CheckButton _erase = new() { Text = "Borracha", TooltipText = "Remove a tinta no nível selecionado." };
    private readonly Label _instruction = new() { AutowrapMode = TextServer.AutowrapMode.WordSmart };
    private readonly GridContainer _grid = new() { Name = "FacePixels", Columns = PaintTarget.PixelsPerFace, Visible = false };
    private readonly List<(int U, int V, StyleBoxFlat Style)> _swatches = new();
    private (PaintTarget Target, Color BaseColor)? _selectedFace;

    public IReadOnlyDictionary<PaintTarget, string> Paint => _paint;
    public IReadOnlySet<PaintTarget> Edits => _edited;
    public event Action? Changed;

    public override void _Ready()
    {
        _scope.AddItem("Cubo inteiro");
        _scope.AddItem("Uma face");
        _scope.AddItem("Pixels da face");
        CatalogEditorTabs.DescribeOptions(_scope, "Aplica tinta à base de todo o cubo escolhido.",
            "Aplica tinta somente à face escolhida na prévia.",
            "Abre a grade da face clicada para colorir ou apagar cada pixel.");
        _scope.ItemSelected += _ => UpdateGrid();
        AddChild(_scope);
        var brush = new HBoxContainer();
        var brushTitle = new Label { Text = "Cor do pincel", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        brush.AddChild(brushTitle);
        brush.AddChild(_color);
        brush.AddChild(_erase);
        AddChild(brush);
        AddChild(_instruction);

        _grid.AddThemeConstantOverride("h_separation", 1);
        _grid.AddThemeConstantOverride("v_separation", 1);
        for (int v = PaintTarget.PixelsPerFace - 1; v >= 0; v--)
        for (int u = 0; u < PaintTarget.PixelsPerFace; u++)
        {
            int column = u;
            int row = v;
            var style = new StyleBoxFlat();
            var swatch = new Button { CustomMinimumSize = new Vector2(0, 36), SizeFlagsHorizontal = SizeFlags.ExpandFill };
            swatch.TooltipText = $"Linha {PaintTarget.PixelsPerFace - v}, coluna {u + 1}";
            swatch.AddThemeStyleboxOverride("normal", style);
            swatch.AddThemeStyleboxOverride("hover", style);
            swatch.AddThemeStyleboxOverride("pressed", style);
            swatch.ButtonDown += () => PaintPixel(column, row);
            swatch.MouseEntered += () =>
            {
                if (Input.IsMouseButtonPressed(MouseButton.Left))
                    PaintPixel(column, row);
            };
            _grid.AddChild(swatch);
            _swatches.Add((column, row, style));
        }
        AddChild(_grid);
        UpdateGrid();
    }

    public void Load(IReadOnlyDictionary<PaintTarget, string>? paint)
    {
        _paint.Clear();
        _edited.Clear();
        if (paint is not null)
            foreach (var (target, color) in paint)
                _paint.Add(target, color);
        _selectedFace = null;
        UpdateGrid();
    }

    public void KeepCells(IReadOnlySet<GridCoord3D> cells, bool removePaint, Func<GridCoord3D, Color> baseColor)
    {
        if (removePaint)
            foreach (var key in _paint.Keys.Where(target => !cells.Contains(target.Cell)).ToArray())
                _paint.Remove(key);
        if (_selectedFace is { } selected)
            _selectedFace = cells.Contains(selected.Target.Cell) ? (selected.Target, baseColor(selected.Target.Cell)) : null;
        UpdateGrid();
    }

    internal void OnFace(GridCoord3D cell, Direction3D face, Color baseColor)
    {
        var target = new PaintTarget(cell, face);
        _selectedFace = (target, baseColor);
        if (_scope.Selected < 2)
            Apply(_scope.Selected == 0 ? new PaintTarget(cell) : target);
        UpdateGrid();
    }

    private void PaintPixel(int u, int v)
    {
        if (_scope.Selected != 2 || _selectedFace is not { } selected) return;
        Apply(selected.Target with { U = u, V = v });
        UpdateGrid();
    }

    private void Apply(PaintTarget target)
    {
        // Uma cor igual à mostrada na prévia ainda pode alterar outra peça sobreposta.
        _edited.Add(target);
        string color = "#" + _color.Color.ToHtml(false);
        if (_erase.ButtonPressed ? _paint.Remove(target) : _paint.GetValueOrDefault(target) != color)
        {
            if (!_erase.ButtonPressed) _paint[target] = color;
            Changed?.Invoke();
        }
    }

    private void UpdateGrid()
    {
        if (!IsNodeReady()) return;
        _grid.Visible = _scope.Selected == 2 && _selectedFace.HasValue;
        _instruction.Text = _scope.Selected switch
        {
            0 => "Toque ou clique no cubo que quer pintar.",
            1 => "Toque ou clique na face que quer pintar.",
            _ => _selectedFace.HasValue ? "Pinte os pixels na grade da face." : "Escolha uma face na prévia para abrir a grade de 8 × 8."
        };
        if (!_grid.Visible || _selectedFace is not { } selected) return;

        string? face = _paint.GetValueOrDefault(selected.Target);
        string? cube = _paint.GetValueOrDefault(new PaintTarget(selected.Target.Cell));
        foreach (var (u, v, swatch) in _swatches)
        {
            string? hex = _paint.GetValueOrDefault(selected.Target with { U = u, V = v }) ?? face ?? cube;
            swatch.BgColor = hex is null ? selected.BaseColor : Color.FromHtml(hex);
        }
    }
}
