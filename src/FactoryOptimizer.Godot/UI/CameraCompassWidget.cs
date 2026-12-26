using FactoryOptimizer.Core.Geometry;
using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Widget flutuante no canto superior direito com gizmo 3D clicável (N/S/L/O/T/B),
/// botões rápidos Iso/F, indicador de velocidade de voo e pílula inferior de coordenadas/régua.
/// </summary>
public sealed partial class CameraCompassWidget : Control
{
    private readonly record struct AxisBadge(string Label, Vector3 WorldDir, Color Color, float YawDeg, float PitchDeg);

    private static readonly AxisBadge[] Badges =
    [
        new("L", Vector3.Right,   new Color(0.97f, 0.44f, 0.44f), 90f,       0f),
        new("O", Vector3.Left,    new Color(0.55f, 0.20f, 0.22f), -90f,      0f),
        new("T", Vector3.Up,      new Color(0.29f, 0.87f, 0.50f), float.NaN, 88f),
        new("B", Vector3.Down,    new Color(0.14f, 0.42f, 0.24f), float.NaN, -88f),
        new("S", Vector3.Back,    new Color(0.38f, 0.65f, 0.98f), 0f,        0f),
        new("N", Vector3.Forward, new Color(0.18f, 0.30f, 0.58f), 180f,      0f)
    ];

    private GizmoCanvas _gizmo = null!;
    private Button _speedButton = null!;
    private PanelContainer _coordPill = null!;
    private Label _coordLabel = null!;
    private Basis _lastBasis = Basis.Identity;
    private bool _lastIs2D;
    private float _lastSpeed = -1f;

    public event Action<float, float>? SnapRequested;
    public event Action? FrameRequested;
    public event Action? ResetSpeedRequested;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var gizmoPanel = new PanelContainer
        {
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = -124f,
            OffsetRight = -10f,
            OffsetTop = 64f,
            OffsetBottom = 204f,
            MouseFilter = MouseFilterEnum.Stop
        };
        gizmoPanel.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(new Color(0.06f, 0.09f, 0.14f, 0.82f), paddingX: 6, paddingY: 6));
        AddChild(gizmoPanel);

        var box = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        box.AddThemeConstantOverride("separation", 4);
        gizmoPanel.AddChild(box);

        _gizmo = new GizmoCanvas
        {
            CustomMinimumSize = new Vector2(96, 90),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Stop,
            TooltipText = "Clique em N, S, L, O, T ou B para alinhar a câmera à face correspondente."
        };
        _gizmo.BadgeClicked += (yaw, pitch) => SnapRequested?.Invoke(yaw, pitch);
        box.AddChild(_gizmo);

        var btnRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        btnRow.AddThemeConstantOverride("separation", 4);
        box.AddChild(btnRow);

        var isoBtn = new Button
        {
            Text = "Iso",
            CustomMinimumSize = new Vector2(44, 24),
            TooltipText = "Volta para a vista isométrica padrão."
        };
        isoBtn.AddThemeFontSizeOverride("font_size", 11);
        isoBtn.Pressed += () => SnapRequested?.Invoke(35f, 48f);
        btnRow.AddChild(isoBtn);

        var frameBtn = new Button
        {
            Text = "F",
            CustomMinimumSize = new Vector2(30, 24),
            TooltipText = "Enquadra a seleção, o bloco atual do guia ou toda a fábrica (atalho: F)."
        };
        frameBtn.AddThemeFontSizeOverride("font_size", 11);
        frameBtn.Pressed += () => FrameRequested?.Invoke();
        btnRow.AddChild(frameBtn);

        _speedButton = new Button
        {
            Text = "Voo: 1,0×",
            Flat = true,
            CustomMinimumSize = new Vector2(0, 20),
            TooltipText = "Clique para voltar a 1,0×. Segure botão direito + roda do mouse para ajustar a velocidade de voo."
        };
        _speedButton.AddThemeFontSizeOverride("font_size", 11);
        _speedButton.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        _speedButton.Pressed += () => ResetSpeedRequested?.Invoke();
        box.AddChild(_speedButton);

        _coordPill = new PanelContainer
        {
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = -380f,
            OffsetRight = -10f,
            OffsetTop = -92f,
            OffsetBottom = -62f,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false
        };
        _coordPill.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(new Color(0.06f, 0.09f, 0.14f, 0.85f), paddingX: 10, paddingY: 4));
        AddChild(_coordPill);

        _coordLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _coordLabel.AddThemeFontSizeOverride("font_size", 12);
        _coordLabel.AddThemeColorOverride("font_color", new Color(0.86f, 0.93f, 1.0f));
        _coordPill.AddChild(_coordLabel);
    }

    public void SyncCamera(Basis cameraBasis, bool is2D, float flySpeed)
    {
        if (!Mathf.IsEqualApprox(_lastSpeed, flySpeed) || _lastIs2D != is2D)
        {
            _lastSpeed = flySpeed;
            _lastIs2D = is2D;
            _speedButton.Text = is2D ? "Modo 2D" : $"Voo: {flySpeed:0.0}×";
            _speedButton.Disabled = is2D;
        }

        if (!_lastBasis.IsEqualApprox(cameraBasis))
        {
            _lastBasis = cameraBasis;
            _gizmo.SetCameraBasis(cameraBasis);
        }
    }

    public void UpdateHoverCoordinate(GridCoord3D? hoveredCell, GridCoord3D? referenceCell)
    {
        if (hoveredCell is not { } cur)
        {
            _coordPill.Visible = false;
            return;
        }

        if (referenceCell is { } refCell && refCell != cur)
        {
            int dx = cur.X - refCell.X;
            int dy = cur.Y - refCell.Y;
            int dz = cur.Z - refCell.Z;
            int dist = System.Math.Abs(dx) + System.Math.Abs(dy) + System.Math.Abs(dz);
            _coordLabel.Text = $"Cursor: ({cur.X}, {cur.Y}, {cur.Z}) · Δ({dx:+0;-0;0}, {dy:+0;-0;0}, {dz:+0;-0;0}) · dist {dist}";
        }
        else
        {
            _coordLabel.Text = $"Cursor: ({cur.X}, {cur.Y}, {cur.Z})";
        }
        _coordPill.Visible = true;
    }

    private sealed partial class GizmoCanvas : Control
    {
        private Basis _cameraBasis = Basis.Identity;
        private readonly List<(AxisBadge Badge, Vector2 Pos, float Depth, float Radius)> _projected = [];

        public event Action<float, float>? BadgeClicked;

        public void SetCameraBasis(Basis basis)
        {
            _cameraBasis = basis;
            QueueRedraw();
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (@event is not InputEventMouseButton mb || !mb.Pressed || mb.ButtonIndex != MouseButton.Left)
                return;

            for (int i = _projected.Count - 1; i >= 0; i--)
            {
                var item = _projected[i];
                if (mb.Position.DistanceTo(item.Pos) <= item.Radius + 3f)
                {
                    BadgeClicked?.Invoke(item.Badge.YawDeg, item.Badge.PitchDeg);
                    AcceptEvent();
                    return;
                }
            }
        }

        public override void _Draw()
        {
            var center = Size * 0.5f;
            float arm = Mathf.Min(Size.X, Size.Y) * 0.34f;
            var inv = _cameraBasis.Inverse();

            _projected.Clear();
            foreach (var badge in Badges)
            {
                var local = inv * badge.WorldDir;
                var pos = center + new Vector2(local.X, -local.Y) * arm;
                float radius = local.Z >= 0f ? 10.5f : 8.5f;
                _projected.Add((badge, pos, local.Z, radius));
            }

            _projected.Sort((a, b) => a.Depth.CompareTo(b.Depth));

            DrawCircle(center, arm + 13f, new Color(0.11f, 0.16f, 0.24f, 0.65f));
            var font = ThemeDB.FallbackFont;
            foreach (var (badge, pos, depth, radius) in _projected)
            {
                var lineColor = new Color(badge.Color.R, badge.Color.G, badge.Color.B, depth >= 0f ? 0.9f : 0.4f);
                DrawLine(center, pos, lineColor, depth >= 0f ? 2.2f : 1.3f, antialiased: true);
                DrawCircle(pos, radius, badge.Color);
                DrawArc(pos, radius, 0f, Mathf.Tau, 18, new Color(0.95f, 0.98f, 1f, depth >= 0f ? 0.75f : 0.25f), 1f, true);
                DrawString(font, pos + new Vector2(-radius, 4f), badge.Label,
                    HorizontalAlignment.Center, radius * 2f, 11, Colors.White);
            }
        }
    }
}
