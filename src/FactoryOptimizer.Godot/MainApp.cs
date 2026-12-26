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
    private SubViewportContainer _mapViewportContainer = null!;
    private SubViewport _mapViewport = null!;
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

        // SubViewport real na área visível do mapa: elimina cisalhamento de frustum (HOffset)
        // para que o eixo óptico da câmera coincida sempre com o centro da área visível.
        var viewportLayer = new CanvasLayer { Name = "ViewportLayer", Layer = 0 };
        AddChild(viewportLayer);

        var backdrop = new ColorRect
        {
            Name = "ViewportBackdrop",
            Color = new Color(0.06f, 0.08f, 0.13f, 1f),
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        viewportLayer.AddChild(backdrop);
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        _mapViewportContainer = new SubViewportContainer
        {
            Name = "MapViewportContainer",
            Stretch = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = new Vector2(0f, 56f),
            Size = new Vector2(Mathf.Max(64f, window.Size.X), Mathf.Max(64f, window.Size.Y - 110f))
        };
        viewportLayer.AddChild(_mapViewportContainer);

        _mapViewport = new SubViewport
        {
            Name = "MapSubViewport",
            OwnWorld3D = true,
            GuiDisableInput = true,
            HandleInputLocally = false,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        _mapViewportContainer.AddChild(_mapViewport);

        SetupLightingAndSky(_mapViewport);

        _renderer = new FactoryMeshRenderer { Name = "FactoryRenderer" };
        _mapViewport.AddChild(_renderer);

        _camera = new OrbitCameraController { Name = "MainCamera" };
        _mapViewport.AddChild(_camera);
        _camera.ScreenTapped += OnViewportTapped;
        _camera.PointerMoved += OnCameraPointerMoved;

        _hud = new FactoryHudController { Name = "HudLayer", Layer = 1 };
        AddChild(_hud);
        _hud.ViewMode2DToggled += is2D => _camera.Set2DMode(is2D);
        _hud.RefocusCameraRequested += RefocusCameraToBuildArea;
        _hud.FocusBoundsCameraRequested += (center, radius) => _camera.FocusOn(center, radius, smooth: true);
        _hud.SnapCameraOrientationRequested += (yaw, pitch) => _camera.SnapOrientation(yaw, pitch, smooth: true);
        _hud.FrameSelectionRequested += FrameSelectionOrFactory;
        _hud.MapViewportRectChanged += OnMapViewportRectChanged;
        _hud.ResetFlySpeedRequested += () => _camera.ResetFlySpeed();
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

    private void OnMapViewportRectChanged(Rect2 rect)
    {
        if (_mapViewportContainer is null) return;
        _mapViewportContainer.Position = rect.Position;
        _mapViewportContainer.Size = rect.Size;
        _camera?.UpdateCameraTransform();
    }

    public override void _Input(InputEvent @event)
    {
        if (_camera is null) return;
        if (_camera.HandleRootInput(@event))
            GetViewport().SetInputAsHandled();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_camera is null || _mapViewportContainer is null) return;

        var mapRect = _mapViewportContainer.GetGlobalRect();
        switch (@event)
        {
            case InputEventMouseButton mb:
            {
                bool inside = mapRect.HasPoint(mb.Position);
                if (mb.Pressed && !inside) return;
                _camera.HandleRootUnhandledInput(mb, mb.Position - mapRect.Position);
                break;
            }
            case InputEventMouseMotion mm:
            {
                bool inside = mapRect.HasPoint(mm.Position);
                if (!inside && !_camera.IsDragging)
                {
                    _hud.UpdateHoverCoordinate(null, null);
                    return;
                }
                _camera.HandleRootUnhandledInput(mm, mm.Position - mapRect.Position);
                break;
            }
            case InputEventScreenTouch st:
            {
                bool inside = mapRect.HasPoint(st.Position);
                if (st.Pressed && !inside && _camera.ActiveTouchCount == 0) return;
                _camera.HandleRootUnhandledInput(st, st.Position - mapRect.Position);
                break;
            }
            case InputEventScreenDrag sd:
                _camera.HandleRootUnhandledInput(sd, sd.Position - mapRect.Position);
                break;
            case InputEventMagnifyGesture mg:
                if (mapRect.HasPoint(mg.Position))
                    _camera.HandleRootUnhandledInput(mg, mg.Position - mapRect.Position);
                break;
        }
    }

    public override void _Process(double delta)
    {
        _hud?.SyncCameraCompass(_camera.GlobalTransform.Basis, _camera.Is2DMode, _camera.FlySpeedMultiplier);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo)
            return;

        // Ctrl+S salva imediatamente o cadastro ativo mesmo se um campo de texto estiver focado.
        if (key.CtrlPressed && key.Keycode == Key.S)
        {
            if (_hud.TrySaveActiveCatalogForm())
                GetViewport().SetInputAsHandled();
            return;
        }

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
        else if (key.Keycode == Key.F)
        {
            FrameSelectionOrFactory();
            handled = true;
        }
        else if (key.Keycode == Key.Bracketleft)
        {
            handled = _hud.TryStepBuildGuide(-1);
        }
        else if (key.Keycode == Key.Bracketright)
        {
            handled = _hud.TryStepBuildGuide(1);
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

    private void OnViewportTapped(Vector2 screenPos, bool extendSelection)
    {
        GetViewport().GuiReleaseFocus();
        var pick = FactoryMeshRenderer.PickAtScreenPos(_camera, screenPos, _session.ActiveLayout, _renderSettings, _session.Catalog);

        _hud.SetPickInspection(pick.HasEntity || pick.HasRoute ? pick : ViewportPickResult.Empty);
        _session.SelectMapElement(pick.HasEntity ? pick.EntityId : null, pick.HasRoute ? pick.RouteCell : null, toggle: extendSelection);
    }

    private void OnCameraPointerMoved(Vector2 screenPos)
    {
        var pick = FactoryMeshRenderer.PickAtScreenPos(_camera, screenPos, _session.ActiveLayout, _renderSettings, _session.Catalog);
        GridCoord3D? hovered = null;
        if (pick.HasRoute && pick.RouteCell.HasValue)
        {
            hovered = pick.RouteCell.Value;
        }
        else if (pick.HasEntity && _session.ActiveLayout is { } layout)
        {
            if (layout.Placeables.TryGetValue(pick.EntityId!, out var pl))
                hovered = pl.Origin;
            else
                hovered = layout.Space.FixedAnchors.FirstOrDefault(a =>
                    string.Equals(a.InstanceId, pick.EntityId, StringComparison.OrdinalIgnoreCase))?.Origin;
        }
        else
        {
            int floorY = _renderSettings.LayerMode is LayerViewMode.OnlyLayer or LayerViewMode.XRay
                ? _renderSettings.TargetLayerY
                : _session.BuildSpace.OverallBounds.Min.Y;
            hovered = FactoryMeshRenderer.PickGroundCellAtScreenPos(_camera, screenPos, _session.BuildSpace, floorY);
        }

        _hud.UpdateHoverCoordinate(hovered, GetSelectionReferenceCell());
    }

    private GridCoord3D? GetSelectionReferenceCell()
    {
        if (_session.SelectedRouteCell.HasValue)
            return _session.SelectedRouteCell.Value;
        if (!string.IsNullOrEmpty(_session.SelectedEntityId) && _session.ActiveLayout is { } layout)
        {
            if (layout.Placeables.TryGetValue(_session.SelectedEntityId, out var pl))
                return pl.Origin;
            return layout.Space.FixedAnchors.FirstOrDefault(a =>
                string.Equals(a.InstanceId, _session.SelectedEntityId, StringComparison.OrdinalIgnoreCase))?.Origin;
        }
        return null;
    }

    private void FrameSelectionOrFactory()
    {
        BoundingBox3D? target = null;
        if (_session.ActiveLayout is { } layout)
        {
            if (!string.IsNullOrEmpty(_session.SelectedEntityId))
            {
                if (layout.Placeables.TryGetValue(_session.SelectedEntityId, out var pl))
                    target = pl.Bounds;
                else
                    target = layout.Space.FixedAnchors.FirstOrDefault(a =>
                        string.Equals(a.InstanceId, _session.SelectedEntityId, StringComparison.OrdinalIgnoreCase))?.Bounds;
            }
            else if (_session.SelectedRouteCell is { } cell)
            {
                target = new BoundingBox3D(cell, new GridCoord3D(1, 1, 1));
            }
        }

        target ??= _hud.ActiveBuildGuideStepBounds ?? _session.ActiveLayout?.ComputeUsedBoundingBox() ?? _session.BuildArea;
        var b = target.Value;
        var center = new Vector3(
            b.Min.X + b.Size.X * 0.5f,
            b.Min.Y + b.Size.Y * 0.5f,
            b.Min.Z + b.Size.Z * 0.5f);
        float radius = Mathf.Max(5.5f, Mathf.Max(b.Size.X, Mathf.Max(b.Size.Y, b.Size.Z)) * 0.95f);
        _camera.FocusOn(center, radius, smooth: true);
    }

    private void RedrawScene()
    {
        _selectedRouteCell = _session.SelectedRouteCell;
        _renderer.RenderLayout(
            _session.BuildSpace,
            _session.ActiveLayout,
            _session.SelectedMapEntities,
            _session.SelectedRouteCell,
            _renderSettings, _session.Catalog, _session.LatestValidation);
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

    private void SetupLightingAndSky(Node parent)
    {
        var sun = new DirectionalLight3D
        {
            Name = "SunLight",
            LightEnergy = 1.15f,
            ShadowEnabled = false
        };
        sun.RotationDegrees = new Vector3(-52f, 34f, 0f);
        parent.AddChild(sun);

        var env = new global::Godot.Environment
        {
            BackgroundMode = global::Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.06f, 0.08f, 0.13f),
            AmbientLightSource = global::Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.55f, 0.62f, 0.72f),
            AmbientLightEnergy = 0.65f
        };
        parent.AddChild(new WorldEnvironment { Name = "WorldEnv", Environment = env });
    }
}
