using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Godot.Viewport;
using Godot;

namespace FactoryOptimizer.Godot.UI;

public enum StudioToolMode
{
    AddInput   = 0,
    AddOutput  = 1,
    AddBidi    = 2,
    RemovePort = 3,
    SculptVox  = 4,
    Paint      = 5,
    EditPort   = 6,
    ToggleBelt = 7
}

public enum StudioPurpose { Machine, Transport, SellZone }

/// <summary>
/// Estúdio 3D embutido (SubViewport isolado) para editar máquinas visualmente:
/// - Preserva o zoom e o ângulo da câmera ao adicionar/remover portas ou esculpir voxels;
/// - Reenquadra automaticamente apenas quando o tamanho (X, Y, Z) da máquina muda ou ao clicar em "⌖".
/// </summary>
public partial class MachinePreviewStudio : VBoxContainer
{
    private SubViewportContainer _viewContainer = null!;
    private SubViewport _subViewport = null!;
    private Camera3D _camera = null!;
    private MultiMeshInstance3D _solidVoxelsMm = null!;
    private MultiMeshInstance3D _ghostVoxelsMm = null!;
    private MultiMeshInstance3D _portsMm = null!;
    private MultiMeshInstance3D _paintMm = null!;
    private readonly VoxelPaintPanel _paintPanel = new();
    private MeshInstance3D _floorGridMesh = null!;
    private Node3D _compassRoot = null!;
    private Label _hintLabel = null!;
    private OptionButton? _sliceAxis;
    private SpinBox? _sliceLayer;

    private readonly Dictionary<StudioToolMode, Button> _toolButtons = new();
    private StudioToolMode _activeTool = StudioToolMode.AddInput;

    private GridCoord3D _size = new(2, 1, 2);
    private GridCoord3D _origin;
    private HashSet<GridCoord3D> _solidVoxels = new();
    private IReadOnlyList<PortDef> _ports = Array.Empty<PortDef>();
    private IReadOnlySet<string> _directInputs = new HashSet<string>();
    private Color? _bodyColor;

    private float _yaw = Mathf.DegToRad(38f);
    private float _pitch = Mathf.DegToRad(34f);
    private float _distance = 5.2f;
    private bool _hasFramedCamera;
    private bool _orbiting;
    private bool _leftDown;
    private bool _leftDragging;
    private Vector2 _leftStartPos;

    public event Action<GridCoord3D, Direction3D, StudioToolMode>? FaceClicked;
    public event Action<GridCoord3D>? VoxelToggled;
    public StudioPurpose Purpose { get; init; }
    public IReadOnlyDictionary<PaintTarget, string> Paint => _paintPanel.Paint;
    public IReadOnlySet<PaintTarget> PaintEdits => _paintPanel.Edits;

    public override void _Ready()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 4);

        BuildToolbar();
        if (Purpose != StudioPurpose.SellZone) BuildLayerControls();
        BuildSubViewport();
        _paintPanel.Name = "VoxelPaintPanel";
        _paintPanel.Changed += RebuildColoredVoxels;
        AddChild(_paintPanel);

        _hintLabel = new Label
        {
            Text = "Clique Esq. na face: aplica ferramenta | Botão Dir.: girar | Scroll: zoom.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _hintLabel.AddThemeFontSizeOverride("font_size", 11);
        _hintLabel.AddThemeColorOverride("font_color", new Color(0.68f, 0.78f, 0.90f));
        AddChild(_hintLabel);

        SelectTool(Purpose == StudioPurpose.Transport ? StudioToolMode.Paint : StudioToolMode.AddInput);
        UpdateCamera();
    }

    public void UpdatePreview(GridCoord3D size, IEnumerable<GridCoord3D> solidVoxels, IReadOnlyList<PortDef> ports,
        Color? bodyColor, IReadOnlySet<string>? directInputs = null, GridCoord3D origin = default, bool prunePaint = true)
    {
        bool sizeChanged = !_hasFramedCamera || size != _size || origin != _origin;
        _size = size;
        _origin = origin;
        _bodyColor = bodyColor;
        _directInputs = directInputs ?? new HashSet<string>();
        _solidVoxels = new HashSet<GridCoord3D>(solidVoxels);
        _ports = ports;
        UpdateLayerRange();
        _paintPanel.KeepCells(_solidVoxels, prunePaint, BaseColor);

        float maxDim = Mathf.Max(size.X, Mathf.Max(size.Y, size.Z));
        if (sizeChanged)
        {
            _distance = Mathf.Max(2.6f, maxDim * 2.2f);
            _hasFramedCamera = true;
        }
        else
        {
            _distance = Mathf.Clamp(_distance, 0.85f, Mathf.Max(45f, maxDim * 8.0f));
        }

        RebuildMeshes();
        UpdateCamera();
    }

    public void LoadPaint(IReadOnlyDictionary<PaintTarget, string>? paint)
    {
        _paintPanel.Load(paint);
        RebuildColoredVoxels();
    }

    public void ResetCameraView()
    {
        float maxDim = Mathf.Max(_size.X, Mathf.Max(_size.Y, _size.Z));
        _yaw = Mathf.DegToRad(38f);
        _pitch = Mathf.DegToRad(34f);
        _distance = Mathf.Max(2.6f, maxDim * 2.2f);
        _hasFramedCamera = true;
        UpdateCamera();
    }

    private void BuildLayerControls()
    {
        var row = new HBoxContainer();
        _sliceAxis = new OptionButton { Name = "PreviewSliceAxis", SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Mostra uma camada para clicar nas entradas internas da peça." };
        foreach (string option in new[] { "Peça inteira", "Corte em X", "Corte em Y", "Corte em Z" })
            _sliceAxis.AddItem(option);
        CatalogEditorTabs.DescribeOptions(_sliceAxis, "Mostra toda a geometria cadastrada na prévia.",
            "Isola uma camada X para acessar faces internas ao longo do eixo oeste–leste.",
            "Isola um andar Y para acessar faces internas acima ou abaixo dos voxels.",
            "Isola uma camada Z para acessar faces internas ao longo do eixo norte–sul.");
        _sliceLayer = new SpinBox { Name = "PreviewSliceLayer", Step = 1, Visible = false,
            TooltipText = "Coordenada local da camada que aparece na prévia." };
        row.AddChild(_sliceAxis);
        row.AddChild(_sliceLayer);
        _sliceAxis.ItemSelected += _ =>
        {
            UpdateLayerRange();
            RebuildMeshes();
        };
        _sliceLayer.ValueChanged += _ => RebuildMeshes();
        AddChild(row);
    }

    private int SliceCoordinate(GridCoord3D cell) => _sliceAxis?.Selected switch
    {
        1 => cell.X,
        2 => cell.Y,
        _ => cell.Z
    };

    private void UpdateLayerRange()
    {
        if (_sliceLayer is null || _sliceAxis is null) return;
        _sliceLayer.Visible = _sliceAxis.Selected > 0;
        if (!_sliceLayer.Visible) return;
        int min = SliceCoordinate(_origin);
        int max = SliceCoordinate(_origin + _size - GridCoord3D.One);
        double previous = _sliceLayer.Value;
        // Ajuste os dois extremos sem invalidar o intervalo ao trocar de eixo.
        _sliceLayer.MinValue = System.Math.Min(min, _sliceLayer.MaxValue);
        _sliceLayer.MaxValue = max;
        _sliceLayer.MinValue = min;
        _sliceLayer.SetValueNoSignal(System.Math.Clamp(previous, min, max));
    }

    private bool InPreviewSlice(GridCoord3D cell) => _sliceAxis?.Selected is not (> 0) ||
        SliceCoordinate(cell) == (int)_sliceLayer!.Value;

    private void BuildToolbar()
    {
        var grid = new GridContainer { Columns = 3, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 3);
        AddChild(grid);

        AddToolBtn(grid, StudioToolMode.AddInput, "Entrada",
            Purpose == StudioPurpose.Machine ? "Adiciona uma entrada na face selecionada."
                : "Marca ou desmarca a face como entrada.");
        if (Purpose != StudioPurpose.SellZone)
            AddToolBtn(grid, StudioToolMode.AddOutput, "Saída",
                Purpose == StudioPurpose.Machine ? "Adiciona uma saída na face selecionada."
                    : "Marca ou desmarca a face como saída.");
        if (Purpose == StudioPurpose.Machine)
        {
            AddToolBtn(grid, StudioToolMode.AddBidi, "Dupla",
                "Adiciona uma porta bidirecional na face selecionada.");
            AddToolBtn(grid, StudioToolMode.EditPort, "Editar porta",
                "Seleciona a porta da face para editar os itens permitidos e a vazão.");
            AddToolBtn(grid, StudioToolMode.RemovePort, "Remover porta",
                "Remove as portas da face selecionada.");
            AddToolBtn(grid, StudioToolMode.SculptVox, "Voxel",
                "Toque num cubo sólido para abrir um espaço ou num cubo fantasma para preencher.");
        }

        if (Purpose != StudioPurpose.SellZone)
            AddToolBtn(grid, StudioToolMode.ToggleBelt, "Esteira",
                "Marque ou desmarque uma entrada existente como esteira. A marca azul indica uma entrada de esteira.");

        var btnReset = new Button
        {
            Text = "Focar",
            TooltipText = "Recentralizar câmera e zoom padrão da prévia 3D.",
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        btnReset.Pressed += ResetCameraView;
        grid.AddChild(btnReset);
        if (Purpose != StudioPurpose.SellZone)
            AddToolBtn(this, StudioToolMode.Paint, "Pintar detalhes", "Abre o pincel para pintar cubos, faces ou pixels.");
    }

    private void AddToolBtn(Container parent, StudioToolMode mode, string label, string tooltip)
    {
        var btn = new Button
        {
            Text = label,
            TooltipText = tooltip,
            ToggleMode = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true
        };
        btn.Pressed += () => SelectTool(mode);
        _toolButtons[mode] = btn;
        parent.AddChild(btn);
    }

    private void SelectTool(StudioToolMode mode)
    {
        _activeTool = mode;
        _paintPanel.Visible = mode == StudioToolMode.Paint;
        foreach (var (m, btn) in _toolButtons)
            btn.SetPressedNoSignal(m == mode);

        if (_hintLabel is not null)
        {
            _hintLabel.Text = mode switch
            {
                StudioToolMode.AddInput  => Purpose == StudioPurpose.Machine
                    ? "Clique em qualquer face do cubo para adicionar ENTRADA (verde)."
                    : "Toque na face para marcar ou desmarcar a entrada. Arraste para girar.",
                StudioToolMode.AddOutput => Purpose == StudioPurpose.Machine
                    ? "Clique em qualquer face do cubo para adicionar SAÍDA (laranja)."
                    : "Toque na face para marcar ou desmarcar a saída. Arraste para girar.",
                StudioToolMode.AddBidi    => "Clique na face para adicionar porta BIDIRECIONAL (entrada e saída no mesmo lado).",
                StudioToolMode.EditPort   => "Toque em uma face com porta para configurar quais itens passam por ela.",
                StudioToolMode.ToggleBelt => "Toque em uma entrada para marcar ou desmarcar como esteira. As marcadas ficam azuis.",
                StudioToolMode.RemovePort => "Clique na face de um cubo para remover portas daquela face.",
                StudioToolMode.SculptVox  => "Clique em um cubo sólido para vazar ou em um cubo fantasma para preencher.",
                StudioToolMode.Paint      => "Arraste a prévia para girar e alcançar outras faces.",
                _                         => ""
            };
        }

        RebuildMeshes();
    }

    private void BuildSubViewport()
    {
        var frame = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 210)
        };
        frame.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.07f, 0.11f, 1f),
            BorderColor = new Color(0.28f, 0.42f, 0.62f, 0.9f),
            BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6
        });
        AddChild(frame);

        _viewContainer = new SubViewportContainer
        {
            Stretch = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop,
            TooltipText = "Clique ou toque para usar a ferramenta. Arraste para girar. Use a roda do mouse para aproximar."
        };
        _viewContainer.GuiInput += OnViewportGuiInput;
        frame.AddChild(_viewContainer);

        _subViewport = new SubViewport
        {
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.WhenVisible,
            Size = new Vector2I(340, 210)
        };
        _viewContainer.AddChild(_subViewport);

        var env = new global::Godot.Environment
        {
            BackgroundMode = global::Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.07f, 0.10f, 0.15f),
            AmbientLightSource = global::Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.65f, 0.72f, 0.82f),
            AmbientLightEnergy = 0.85f
        };
        _subViewport.AddChild(new WorldEnvironment { Environment = env });

        var sun = new DirectionalLight3D { LightEnergy = 1.1f };
        sun.RotationDegrees = new Vector3(-48f, 36f, 0f);
        _subViewport.AddChild(sun);

        _camera = new Camera3D { Current = true, Near = 0.05f, Far = 160f };
        _subViewport.AddChild(_camera);

        _floorGridMesh = new MeshInstance3D();
        _subViewport.AddChild(_floorGridMesh);

        var solidMat = new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.5f, Metallic = 0.15f };
        var ghostMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
            Roughness = 0.9f
        };

        _solidVoxelsMm = CreateBatch(solidMat);
        _ghostVoxelsMm = CreateBatch(ghostMat);
        _portsMm       = CreateBatch(solidMat);
        _paintMm       = CreateBatch(solidMat);
        _paintMm.Name = "DetailPaintBatch";
        _compassRoot   = new Node3D();
        _subViewport.AddChild(_compassRoot);
    }

    private MultiMeshInstance3D CreateBatch(Material mat)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = new BoxMesh { Size = Vector3.One },
            InstanceCount = 0
        };
        var node = new MultiMeshInstance3D { Multimesh = mm, MaterialOverride = mat };
        _subViewport.AddChild(node);
        return node;
    }

    private void RebuildMeshes()
    {
        if (_solidVoxelsMm is null) return;
        RebuildColoredVoxels();

        var ghosts = new List<GridCoord3D>();
        if (_activeTool == StudioToolMode.SculptVox)
        {
            for (int y = 0; y < _size.Y; y++)
                for (int z = 0; z < _size.Z; z++)
                    for (int x = 0; x < _size.X; x++)
                    {
                        var c = new GridCoord3D(x, y, z);
                        if (InPreviewSlice(c) && !_solidVoxels.Contains(c)) ghosts.Add(c);
                    }
        }
        _ghostVoxelsMm.Multimesh.InstanceCount = ghosts.Count;
        for (int i = 0; i < ghosts.Count; i++)
        {
            var v = ghosts[i];
            var center = new Vector3(v.X + 0.5f, v.Y + 0.5f, v.Z + 0.5f);
            _ghostVoxelsMm.Multimesh.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(new Vector3(0.84f, 0.84f, 0.84f)), center));
            _ghostVoxelsMm.Multimesh.SetInstanceColor(i, new Color(0.65f, 0.85f, 1.0f, 0.22f));
        }

        var visiblePorts = _ports.Where(p => InPreviewSlice(p.LocalOffset)).ToArray();
        _portsMm.Multimesh.InstanceCount = visiblePorts.Length;
        int cursor = 0;
        foreach (var group in visiblePorts.GroupBy(p => (p.LocalOffset, p.Face)))
        {
            var list = group.ToList();
            int count = list.Count;
            var dirVec = group.Key.Face.ToUnitVector();
            float scale = count == 1 ? 0.26f : 0.16f;

            var (t1, t2) = group.Key.Face switch
            {
                Direction3D.East or Direction3D.West   => (Vector3.Back, Vector3.Up),
                Direction3D.North or Direction3D.South => (Vector3.Right, Vector3.Up),
                _                                      => (Vector3.Right, Vector3.Back)
            };

            int cols = Mathf.CeilToInt(Mathf.Sqrt(count));
            int rows = Mathf.CeilToInt((float)count / cols);

            for (int k = 0; k < count; k++)
            {
                var p = list[k];
                int col = k % cols;
                int row = k / cols;
                float u = cols <= 1 ? 0f : ((float)col / (cols - 1) - 0.5f) * 0.46f;
                float v = rows <= 1 ? 0f : ((float)row / (rows - 1) - 0.5f) * 0.42f;

                var pos = new Vector3(
                    p.LocalOffset.X + 0.5f + dirVec.X * 0.50f,
                    p.LocalOffset.Y + 0.5f + dirVec.Y * 0.50f,
                    p.LocalOffset.Z + 0.5f + dirVec.Z * 0.50f) + t1 * u + t2 * v;

                _portsMm.Multimesh.SetInstanceTransform(cursor, new Transform3D(Basis.Identity.Scaled(new Vector3(scale, scale, scale)), pos));
                var color = _directInputs.Contains(p.Id) ? new Color(0.75f, 0.46f, 1.0f) : ColorForPort(p);
                if (p.IsBeltInput && (_activeTool == StudioToolMode.ToggleBelt || !_directInputs.Contains(p.Id)))
                    color = new Color(0.12f, 0.57f, 1.0f);
                _portsMm.Multimesh.SetInstanceColor(cursor, color);
                cursor++;
            }
        }

        var floorOrigin = new Vector3(_origin.X, _origin.Y, _origin.Z);
        if (Purpose != StudioPurpose.Transport)
        {
            var lines = new ImmediateMesh();
            var lineMat = new StandardMaterial3D { AlbedoColor = new Color(0.28f, 0.38f, 0.52f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
            lines.SurfaceBegin(Mesh.PrimitiveType.Lines, lineMat);
            for (int x = 0; x <= _size.X; x++)
            {
                lines.SurfaceAddVertex(floorOrigin + new Vector3(x, -0.01f, 0));
                lines.SurfaceAddVertex(floorOrigin + new Vector3(x, -0.01f, _size.Z));
            }
            for (int z = 0; z <= _size.Z; z++)
            {
                lines.SurfaceAddVertex(floorOrigin + new Vector3(0, -0.01f, z));
                lines.SurfaceAddVertex(floorOrigin + new Vector3(_size.X, -0.01f, z));
            }
            lines.SurfaceEnd();
            _floorGridMesh.Mesh = lines;
        }

        foreach (Node child in _compassRoot.GetChildren()) child.QueueFree();
        _compassRoot.Position = floorOrigin;
        float cx = _size.X * 0.5f, cz = _size.Z * 0.5f;
        AddCompassLabel("N", new Vector3(cx, 0.15f, -0.55f), new Color(0.55f, 0.85f, 1f));
        AddCompassLabel("S", new Vector3(cx, 0.15f, _size.Z + 0.55f), new Color(0.55f, 0.85f, 1f));
        AddCompassLabel("L", new Vector3(_size.X + 0.55f, 0.15f, cz), new Color(1f, 0.72f, 0.35f));
        AddCompassLabel("O", new Vector3(-0.55f, 0.15f, cz), new Color(0.40f, 0.95f, 0.55f));
    }

    private Color BaseColor(GridCoord3D cell)
    {
        bool checker = ((cell.X + cell.Y + cell.Z) & 1) == 0;
        return checker
            ? _bodyColor ?? new Color(0.28f, 0.44f, 0.68f)
            : _bodyColor?.Darkened(0.16f) ?? new Color(0.23f, 0.37f, 0.58f);
    }

    private void RebuildColoredVoxels()
    {
        if (_solidVoxelsMm is null) return;
        var patchInstances = new List<(Transform3D Transform, Color Color)>();
        var patches = Paint.Where(entry => entry.Key.Face.HasValue).ToLookup(entry => entry.Key.Cell);
        var size = Vector3.One * 0.94f;
        var visibleVoxels = _solidVoxels.Where(InPreviewSlice).ToArray();
        _solidVoxelsMm.Multimesh.InstanceCount = visibleVoxels.Length;
        int index = 0;
        foreach (var voxel in visibleVoxels)
        {
            var center = new Vector3(voxel.X + 0.5f, voxel.Y + 0.5f, voxel.Z + 0.5f);
            _solidVoxelsMm.Multimesh.SetInstanceTransform(index, new Transform3D(Basis.Identity.Scaled(size), center));
            _solidVoxelsMm.Multimesh.SetInstanceColor(index, VoxelPaintMesh.CubeColor(Paint, voxel, BaseColor(voxel)));
            VoxelPaintMesh.AddPatches(patchInstances, patches[voxel], center, size, Basis.Identity);
            index++;
        }
        _paintMm.Multimesh.InstanceCount = patchInstances.Count;
        VoxelPaintMesh.Write(_paintMm.Multimesh, patchInstances);
    }

    private void AddCompassLabel(string text, Vector3 pos, Color col)
    {
        _compassRoot.AddChild(new Label3D
        {
            Text = text,
            Position = pos,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FontSize = 36,
            OutlineSize = 8,
            PixelSize = 0.0085f,
            Modulate = col,
            NoDepthTest = true
        });
    }

    private void UpdateCamera()
    {
        if (_camera is null) return;
        var center = new Vector3(_origin.X + _size.X * 0.5f, _origin.Y + _size.Y * 0.5f, _origin.Z + _size.Z * 0.5f);
        float cosP = Mathf.Cos(_pitch);
        var offset = new Vector3(
            _distance * cosP * Mathf.Sin(_yaw),
            _distance * Mathf.Sin(_pitch),
            _distance * cosP * Mathf.Cos(_yaw));
        var camPos = center + offset;
        _camera.Far = Mathf.Max(160, _distance * 3f);
        _camera.Transform = new Transform3D(Basis.LookingAt((center - camPos).Normalized(), Vector3.Up), camPos);
    }

    private void OnViewportGuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton mb)
        {
            float maxDim = Mathf.Max(_size.X, Mathf.Max(_size.Y, _size.Z));
            float maxZoomOut = Mathf.Max(45f, maxDim * 8.0f);

            if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
            {
                _distance = Mathf.Max(0.85f, _distance * 0.88f);
                UpdateCamera();
                _viewContainer.AcceptEvent();
            }
            else if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
            {
                _distance = Mathf.Min(maxZoomOut, _distance * 1.14f);
                UpdateCamera();
                _viewContainer.AcceptEvent();
            }
            else if (mb.ButtonIndex == MouseButton.Right)
            {
                _orbiting = mb.Pressed;
                _viewContainer.AcceptEvent();
            }
            else if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    _leftDown = true;
                    _leftDragging = false;
                    _leftStartPos = mb.Position;
                }
                else if (_leftDown)
                {
                    _leftDown = false;
                    if (!_leftDragging && mb.Position.DistanceTo(_leftStartPos) < 8f)
                        HandlePreviewClick(mb.Position);
                }
                _viewContainer.AcceptEvent();
            }
        }
        else if (@event is InputEventMouseMotion mm && (_orbiting || (_leftDown && (_leftDragging || mm.Position.DistanceTo(_leftStartPos) >= 8f))))
        {
            _leftDragging |= _leftDown;
            _yaw -= mm.Relative.X * 0.012f;
            _pitch = Mathf.Clamp(_pitch + mm.Relative.Y * 0.012f, Mathf.DegToRad(-75f), Mathf.DegToRad(85f));
            UpdateCamera();
            _viewContainer.AcceptEvent();
        }
    }

    private void HandlePreviewClick(Vector2 localPos)
    {
        var origin = _camera.ProjectRayOrigin(localPos);
        var dir = _camera.ProjectRayNormal(localPos);

        IEnumerable<GridCoord3D> candidates = _activeTool == StudioToolMode.SculptVox
            ? EnumerateAllBoxVoxels()
            : _solidVoxels;

        GridCoord3D? hitVoxel = null;
        Direction3D hitFace = Direction3D.East;
        float bestDist = float.MaxValue;

        foreach (var v in candidates.Where(InPreviewSlice))
        {
            var min = new Vector3(v.X, v.Y, v.Z);
            var max = new Vector3(v.X + 1f, v.Y + 1f, v.Z + 1f);
            if (RayIntersectsBoxWithFace(origin, dir, min, max, out float dist, out var face) && dist < bestDist)
            {
                bestDist = dist;
                hitVoxel = v;
                hitFace = face;
            }
        }

        if (!hitVoxel.HasValue) return;

        if (_activeTool == StudioToolMode.SculptVox)
            VoxelToggled?.Invoke(hitVoxel.Value);
        else if (_activeTool == StudioToolMode.Paint)
            _paintPanel.OnFace(hitVoxel.Value, hitFace, BaseColor(hitVoxel.Value));
        else
            FaceClicked?.Invoke(hitVoxel.Value, hitFace, _activeTool);
    }

    private IEnumerable<GridCoord3D> EnumerateAllBoxVoxels()
    {
        for (int y = 0; y < _size.Y; y++)
            for (int z = 0; z < _size.Z; z++)
                for (int x = 0; x < _size.X; x++)
                    yield return new GridCoord3D(x, y, z);
    }

    private static bool RayIntersectsBoxWithFace(Vector3 origin, Vector3 dir, Vector3 min, Vector3 max, out float hitDist, out Direction3D hitFace)
    {
        hitDist = 0f;
        hitFace = Direction3D.East;
        float tMin = 0.0001f;
        float tMax = 1000f;
        int hitAxis = -1;
        int hitSign = 1;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = origin[axis];
            float d = dir[axis];
            if (Mathf.Abs(d) < 1e-6f)
            {
                if (o < min[axis] || o > max[axis]) return false;
            }
            else
            {
                float invD = 1f / d;
                float t1 = (min[axis] - o) * invD;
                float t2 = (max[axis] - o) * invD;
                int enterSign = -1;
                if (t1 > t2) { (t1, t2) = (t2, t1); enterSign = 1; }

                if (t1 > tMin)
                {
                    tMin = t1;
                    hitAxis = axis;
                    hitSign = enterSign;
                }
                tMax = Mathf.Min(tMax, t2);
                if (tMin > tMax) return false;
            }
        }

        if (hitAxis < 0) return false;
        hitDist = tMin;
        hitFace = hitAxis switch
        {
            0 => hitSign < 0 ? Direction3D.West : Direction3D.East,
            1 => hitSign < 0 ? Direction3D.Down : Direction3D.Up,
            _ => hitSign < 0 ? Direction3D.North : Direction3D.South
        };
        return true;
    }

    private static Color ColorForPort(PortDef port) => port.Channel switch
    {
        FlowChannel.Fluid  => new Color(0.15f, 0.65f, 1.0f),
        FlowChannel.Gas    => new Color(0.60f, 0.92f, 1.0f),
        FlowChannel.Energy => new Color(1.0f, 0.88f, 0.15f),
        FlowChannel.Signal => new Color(0.95f, 0.35f, 0.85f),
        _ => port.Direction switch
        {
            PortDirection.Input         => new Color(0.18f, 0.90f, 0.45f),
            PortDirection.Output        => new Color(1.0f, 0.52f, 0.14f),
            PortDirection.Bidirectional => new Color(0.55f, 0.65f, 1.0f),
            _                           => Colors.White
        }
    };
}
