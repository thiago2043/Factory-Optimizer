using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Godot.UI;
using FactoryOptimizer.Godot.Viewport;
using Godot;

namespace FactoryOptimizer.Godot;

/// <summary>
/// Composition Root da aplicação Godot 4.
/// Conecta FactorySession, OrbitCameraController (Mouse Capture infinito), FactoryMeshRenderer (3D/Raio-X/Labels/Setas) e HUD.
/// </summary>
public partial class MainApp : Node3D
{
    private FactorySession _session = null!;
    private OrbitCameraController _camera = null!;
    private FactoryMeshRenderer _renderer = null!;
    private FactoryHudController _hud = null!;

    private ViewportRenderSettings _renderSettings = ViewportRenderSettings.Default;
    private GridCoord3D? _selectedRouteCell;

    public override void _Ready()
    {
        _session = new FactorySession();

        var window = GetWindow();
        // O conta-gotas do Godot só amostra fora do app quando os pop-ups são janelas nativas.
        if (DisplayServer.HasFeature(DisplayServer.Feature.ScreenCapture))
            GetTree().Root.GuiEmbedSubwindows = false;
        if (OS.HasFeature("mobile"))
        {
            // Uma base quadrada mantém a escala dos controles quando o aparelho gira.
            window.ContentScaleSize = new Vector2I(400, 400);
            window.ContentScaleAspect = Window.ContentScaleAspectEnum.Expand;
            window.ContentScaleMode = Window.ContentScaleModeEnum.CanvasItems;
        }
        else
        {
            window.MinSize = new Vector2I(360, 420);
        }

        SetupLightingAndSky();

        _renderer = new FactoryMeshRenderer { Name = "FactoryRenderer" };
        AddChild(_renderer);

        _camera = new OrbitCameraController { Name = "MainCamera" };
        AddChild(_camera);
        _camera.ScreenTapped += OnViewportTapped;

        _hud = new FactoryHudController { Name = "HudLayer" };
        AddChild(_hud);
        _hud.ViewMode2DToggled += is2D => _camera.Set2DMode(is2D);
        _hud.RefocusCameraRequested += RefocusCameraToBuildArea;
        _hud.MapCenterOffsetChanged += _camera.SetMapCenterOffset;
        _hud.RenderSettingsChanged += settings =>
        {
            _renderSettings = settings;
            RedrawScene();
        };

        _session.StateChanged += RedrawScene;
        _hud.Initialize(_session);

        RefocusCameraToBuildArea();
        RedrawScene();
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo)
            return;

        var focused = GetViewport().GuiGetFocusOwner();
        if (focused is LineEdit or TextEdit)
            return;

        bool handled = false;

        if (key.CtrlPressed && key.Keycode == Key.Z)
        {
            _session.Undo();
            handled = true;
        }
        else if (key.CtrlPressed && key.Keycode == Key.Y)
        {
            _session.Redo();
            handled = true;
        }
        else if ((!string.IsNullOrEmpty(_session.SelectedEntityId) || _session.SelectedRouteCell.HasValue))
        {
            switch (key.Keycode)
            {
                case Key.R:
                    _session.TryRotateSelected(1);
                    handled = true;
                    break;
                case Key.Left:
                    _session.TryMoveSelected(new GridCoord3D(-1, 0, 0));
                    handled = true;
                    break;
                case Key.Right:
                    _session.TryMoveSelected(new GridCoord3D(1, 0, 0));
                    handled = true;
                    break;
                case Key.Up:
                    _session.TryMoveSelected(new GridCoord3D(0, 0, -1));
                    handled = true;
                    break;
                case Key.Down:
                    _session.TryMoveSelected(new GridCoord3D(0, 0, 1));
                    handled = true;
                    break;
                case Key.Pageup:
                    _session.TryMoveSelected(new GridCoord3D(0, 1, 0));
                    handled = true;
                    break;
                case Key.Pagedown:
                    _session.TryMoveSelected(new GridCoord3D(0, -1, 0));
                    handled = true;
                    break;
                case Key.Delete:
                    _session.TryRemoveSelected();
                    handled = true;
                    break;
            }
        }

        if (handled)
            GetViewport().SetInputAsHandled();
    }

    private void OnViewportTapped(Vector2 screenPos)
    {
        GetViewport().GuiReleaseFocus();
        var pick = FactoryMeshRenderer.PickAtScreenPos(_camera, screenPos, _session.ActiveLayout, _renderSettings, _session.Catalog);

        if (pick.HasEntity)
        {
            _selectedRouteCell = null;
            _session.SelectRouteCell(null);
            _hud.SetPickInspection(pick);
            _session.SelectEntity(pick.EntityId);
        }
        else if (pick.HasRoute)
        {
            _selectedRouteCell = pick.RouteCell;
            _hud.SetPickInspection(pick);
            _session.SelectRouteCell(pick.RouteCell);
        }
        else
        {
            _selectedRouteCell = null;
            _session.SelectRouteCell(null);
            _hud.SetPickInspection(ViewportPickResult.Empty);
            _session.SelectEntity(null);
        }
    }

    private void RedrawScene()
    {
        _selectedRouteCell = _session.SelectedRouteCell;
        _renderer.RenderLayout(
            _session.BuildSpace,
            _session.ActiveLayout,
            _session.SelectedEntityId,
            _session.SelectedRouteCell,
            _renderSettings, _session.Catalog);
    }

    private void RefocusCameraToBuildArea()
    {
        var b = _session.ActiveLayout?.ComputeUsedBoundingBox() ?? _session.BuildArea;
        var center = new Vector3(
            b.Min.X + b.Size.X * 0.5f,
            b.Min.Y + b.Size.Y * 0.3f,
            b.Min.Z + b.Size.Z * 0.5f);
        float radius = Mathf.Max(b.Size.X, Mathf.Max(b.Size.Y, b.Size.Z));
        _camera.FocusOn(center, Mathf.Max(5f, radius));
    }

    private void SetupLightingAndSky()
    {
        var sun = new DirectionalLight3D
        {
            Name = "SunLight",
            LightEnergy = 1.15f,
            ShadowEnabled = false
        };
        sun.RotationDegrees = new Vector3(-52f, 34f, 0f);
        AddChild(sun);

        var env = new global::Godot.Environment
        {
            BackgroundMode = global::Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.06f, 0.08f, 0.13f),
            AmbientLightSource = global::Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.55f, 0.62f, 0.72f),
            AmbientLightEnergy = 0.65f
        };
        AddChild(new WorldEnvironment { Name = "WorldEnv", Environment = env });
    }
}
