using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>Mantém a amostragem da tela ativa quando o Windows troca a janela em foco.</summary>
internal sealed partial class ScreenColorPickerButton : ColorPickerButton
{
    private static readonly Vector2I PreviewSize = new(40, 40);
    private Window? _sampler;
    private StyleBoxFlat? _sampleStyle;

    public ScreenColorPickerButton()
    {
        if (OS.HasFeature("windows") && DisplayServer.HasFeature(DisplayServer.Feature.ScreenExcludeFromCapture))
            PickerCreated += AddScreenSampler;
        VisibilityChanged += () =>
        {
            if (!IsVisibleInTree()) StopSampling();
        };
    }

    public override void _Ready() => SetProcess(false);

    private void AddScreenSampler()
    {
        var palette = GetPicker();
        palette.SamplerVisible = false;
        var button = new Button
        {
            Name = "ScreenEyedropperButton",
            Text = "Conta-gotas",
            CustomMinimumSize = new Vector2(0, 40),
            TooltipText = "Use Alt+Tab para trocar de janela. Clique para pegar a cor ou use o botão direito para cancelar."
        };
        button.Pressed += StartSampling;
        palette.AddChild(button);
        palette.MoveChild(button, 0);
    }

    private void StartSampling()
    {
        GetPopup().Hide();
        if (_sampler is null)
        {
            // Pop-ups fecham ao trocar de aplicativo. Uma janela sem foco continua recebendo cliques.
            _sampler = new Window
            {
                Name = "ScreenEyedropperPreview",
                Title = "Conta-gotas",
                Visible = false,
                Borderless = true,
                Unresizable = true,
                Unfocusable = true,
                AlwaysOnTop = true,
                ForceNative = true,
                ExcludeFromCapture = true,
                Size = PreviewSize
            };
            var panel = new Panel { MouseDefaultCursorShape = CursorShape.Cross };
            panel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _sampleStyle = new StyleBoxFlat { BorderWidthTop = 2, BorderWidthBottom = 2, BorderWidthLeft = 2, BorderWidthRight = 2 };
            panel.AddThemeStyleboxOverride("panel", _sampleStyle);
            _sampler.AddChild(panel);
            _sampler.WindowInput += ConfirmOrCancel;
            _sampler.CloseRequested += StopSampling;
            AddChild(_sampler);
        }

        _Process(0);
        _sampler.Show();
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        if (_sampler is not { } sampler || _sampleStyle is not { } style) return;
        var mouse = DisplayServer.MouseGetPosition();
        int screen = (int)DisplayServer.ScreenWithMouseFocus;
        var origin = DisplayServer.ScreenGetPosition(screen);
        var size = DisplayServer.ScreenGetSize(screen);
        sampler.Position = (mouse - PreviewSize / 2).Clamp(origin, origin + size - PreviewSize);
        var pixel = DisplayServer.ScreenGetPixel(mouse);
        style.BgColor = pixel;
        style.BorderColor = pixel.Luminance < 0.5f ? Colors.White : Colors.Black;
    }

    private void ConfirmOrCancel(InputEvent input)
    {
        if (input is not InputEventMouseButton { Pressed: false } click) return;
        if (click.ButtonIndex == MouseButton.Right)
        {
            StopSampling();
        }
        else if (click.ButtonIndex == MouseButton.Left)
        {
            var picked = DisplayServer.ScreenGetPixel(DisplayServer.MouseGetPosition());
            StopSampling();
            Color = picked;
            GetPicker().AddRecentPreset(picked);
            EmitSignal(SignalName.ColorChanged, picked);
        }
    }

    private void StopSampling()
    {
        _sampler?.Hide();
        SetProcess(false);
    }
}
