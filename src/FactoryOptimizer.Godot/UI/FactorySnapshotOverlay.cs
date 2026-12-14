using FactoryOptimizer.Core.Application;
using Godot;

namespace FactoryOptimizer.Godot.UI;

internal sealed partial class FactorySnapshotOverlay : CanvasLayer
{
    private FactorySession? _session;
    private Action<string>? _showStatus;
    private Button? _copyButton;

    public FactorySnapshotOverlay() { }

    public FactorySnapshotOverlay(FactorySession session, Action<string> showStatus)
    {
        _session = session;
        _showStatus = showStatus;
        Name = "FactorySnapshotOverlay";
        Layer = 50;
    }

    public static void Attach(Control host, FactorySession session, Action<string> showStatus)
    {
        host.Ready += () =>
        {
            var root = host.GetTree()?.Root;
            if (root is null || root.HasNode("FactorySnapshotOverlay")) return;
            var overlay = new FactorySnapshotOverlay(session, showStatus);
            root.CallDeferred("add_child", overlay);
        };
    }

    public override void _Ready()
    {
        var btn = new Button
        {
            Text = "Copiar fábrica (Ctrl+Shift+C)",
            TooltipText = "Copia o mapa 2D por andar, regras, maquinas e diagnosticos para colar no chat",
            AnchorLeft = 1.0f,
            AnchorRight = 1.0f,
            AnchorTop = 1.0f,
            AnchorBottom = 1.0f,
            OffsetLeft = -255,
            OffsetRight = -14,
            OffsetTop = -48,
            OffsetBottom = -12
        };
        btn.Pressed += CopyNow;
        AddChild(btn);
        _copyButton = btn;
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is InputEventKey key && key.Pressed && !key.Echo &&
            key.CtrlPressed && key.ShiftPressed && key.Keycode == Key.C)
        {
            CopyNow();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void CopyNow()
    {
        if (_session is null) return;
        string snapshot = _session.ExportFactorySnapshot();
        DisplayServer.ClipboardSet(snapshot);

        try
        {
            string outFile = System.IO.Path.Combine(System.Environment.CurrentDirectory, "ultima_fabrica_copia.txt");
            System.IO.File.WriteAllText(outFile, snapshot, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // Ignora erro de disco se a pasta atual for somente leitura; o clipboard ja foi preenchido.
        }

        _showStatus?.Invoke($"Fábrica copiada ({snapshot.Length} caracteres)! Cole com Ctrl+V.");

        if (_copyButton is not null && GodotObject.IsInstanceValid(_copyButton))
        {
            _copyButton.Text = "Copiado! (Ctrl+V)";
            var timer = GetTree().CreateTimer(2.0);
            timer.Timeout += () =>
            {
                if (_copyButton is not null && GodotObject.IsInstanceValid(_copyButton))
                    _copyButton.Text = "Copiar fábrica (Ctrl+Shift+C)";
            };
        }
    }
}