using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Godot.Viewport;
using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Aba dedicada à criação de peças de transporte personalizadas com prévia 3D e tooltips explicativos.
/// </summary>
public sealed class TransportEditorTab
{
    private readonly FactorySession _session;
    private readonly Action<string> _reportError;
    private readonly Action<string, Action> _confirmDeletion;

    private ItemList _piecesList = null!;
    private LineEdit _nameEdit = null!;
    private PieceColorEditor _pieceColor = null!;
    private FactoryCatalog? _pieceFormCatalog;
    private CatalogEditorTabs.CatalogForm _form = null!;
    private TransportPieceDef? _draftSource;
    private OptionButton _channelOpt = null!;
    private OptionButton _kindOpt = null!;
    private LineEdit _customChannelEdit = null!;
    private SpinBox _exitX = null!;
    private SpinBox _exitY = null!;
    private SpinBox _exitZ = null!;
    private LineEdit _sweptCellsEdit = null!;
    private LineEdit _headings = null!;
    private OptionButton _distribution = null!;
    private LineEdit _inputFaces = null!;
    private TextEdit _outputs = null!;
    private SpinBox _outputDropSightSpin = null!;
    private SpinBox _maxRateSpin = null!;
    private SpinBox _packedRateSpin = null!;
    private SpinBox _mixedRateSpin = null!;
    private SpinBox _stackSizeSpin = null!;
    private SpinBox _bufferCapacitySpin = null!;
    private SpinBox _takeUnitsSpin = null!;
    private SpinBox _routingCostSpin = null!;
    private SpinBox _objectCountSpin = null!;
    private CheckBox _isTeleporterCheck = null!;
    private CheckBox _allowsTurnsCheck = null!;
    private CheckBox _isSplitterCheck = null!;
    private CheckBox _isMergerCheck = null!;
    private CheckBox _isFilterCheck = null!;
    private LineEdit _buildCostEdit = null!;

    private MultiMeshInstance3D _previewVoxelsMm = null!;
    private Camera3D _previewCam = null!;
    private FoldableContainer _paintTools = null!;
    private MachinePreviewStudio _paintStudio = null!;

    public TransportEditorTab(FactorySession session, Action<string> reportError, Action<string, Action> confirmDeletion)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        _confirmDeletion = confirmDeletion;
    }

    public Control BuildTab()
    {
        var (scroll, box) = CatalogEditorTabs.CreateScrollTab("TabTransportadores");

        box.AddChild(MakeTitle("TRANSPORTADORES PERSONALIZADOS"));
        _piecesList = new ItemList
        {
            CustomMinimumSize = new Vector2(0, 105),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Peças disponíveis para o roteador A* neste projeto.\nClique em uma peça para editar."
        };
        _piecesList.ItemSelected += OnPieceSelected;
        box.AddChild(_piecesList);
        _form = new CatalogEditorTabs.CatalogForm(box, "peça", "Nova peça", () => { ClearForm(); _nameEdit.GrabFocus(); },
            () => _form.Duplicate(_nameEdit, _piecesList, _session.Catalog.TransportPieces), SaveFromForm, DeleteSelected);

        var compactPreview = BuildPreview3D();
        box.AddChild(compactPreview);
        _paintTools = new FoldableContainer { Name = "TransportFaceTools", Title = "Editar faces e pintar", Folded = true };
        var faceToolsContent = new VBoxContainer();
        _paintTools.AddChild(faceToolsContent);
        _paintStudio = new MachinePreviewStudio { Name = "TransportPaintStudio", Purpose = StudioPurpose.Transport };
        _paintStudio.FaceClicked += EditConnectionFace;
        faceToolsContent.AddChild(_paintStudio);
        var inputActions = new HBoxContainer();
        foreach (var (label, value) in new[] { ("Limpar entradas", ""), ("Todas as entradas", "Todas") })
        {
            var action = new Button { Text = label, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            action.Pressed += () => ChangeInputSelection(value);
            inputActions.AddChild(action);
        }
        faceToolsContent.AddChild(inputActions);
        _paintTools.FoldingChanged += folded =>
        {
            compactPreview.Visible = folded;
            UpdatePreviewMesh();
        };
        box.AddChild(_paintTools);

        _nameEdit = MakeLineEdit(
            "Nome da peça (ex: Esteira Mk2, Ponte Aérea)",
            "Nome único da peça de transporte.\nExemplo: Long Conveyor 1x4, Fluid Pipe Mk2.");
        box.AddChild(_nameEdit);
        _pieceColor = new PieceColorEditor(new Color(0.92f, 0.68f, 0.20f));
        _pieceColor.Changed += UpdatePreviewMesh;
        box.AddChild(_pieceColor);

        var metaGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        metaGrid.AddThemeConstantOverride("h_separation", 4);
        _channelOpt = MakeEnumOption<FlowChannel>("Canal padrão transportado por esta peça (Solid, Fluid, Gas, Energy, Signal).");
        _kindOpt = MakeEnumOption<TransportSegmentKind>("Categoria visual e funcional da peça (BeltOrPipe, RampOrLiftUp, FreefallDrop, TeleportJump...).");
        metaGrid.AddChild(_channelOpt);
        metaGrid.AddChild(_kindOpt);
        box.AddChild(metaGrid);

        _customChannelEdit = MakeLineEdit(
            "Canal custom. opcional (ex: torque, heat)",
            "Se esta peça transporta um canal customizado criado na aba Plot, informe o ID dele aqui.\nExemplo: torque");
        box.AddChild(_customChannelEdit);

        var exitGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        exitGrid.AddThemeConstantOverride("h_separation", 4);
        _exitX = MakeSpinBox(-1000, 1000, 1, 1, "dX:", "Deslocamento para frente em células.");
        _exitY = MakeSpinBox(-256, 256, 1, 0, "dY:", "Deslocamento vertical em células. Valores negativos descem.");
        _exitZ = MakeSpinBox(-1000, 1000, 1, 0, "dZ:", "Deslocamento para o lado em células.");
        _exitX.ValueChanged += _ => UpdatePreviewMesh();
        _exitY.ValueChanged += _ => UpdatePreviewMesh();
        _exitZ.ValueChanged += _ => UpdatePreviewMesh();
        exitGrid.AddChild(_exitX);
        exitGrid.AddChild(_exitY);
        exitGrid.AddChild(_exitZ);
        box.AddChild(exitGrid);

        box.AddChild(MakeTitle("Geometria em células"));
        _sweptCellsEdit = MakeLineEdit("Ex.: 3x1x2 ou 1,0,0; 2,0,0",
            "XxYxZ preenche um bloco começando em (1,0,0). Liste as coordenadas para recortes, rampas ou túneis.");
        _sweptCellsEdit.Text = "1,0,0";
        _sweptCellsEdit.TextChanged += text =>
        {
            if (_distribution.Selected == 0 && TransportShape.TryBoxDimensions(text, out var size) && size.X > 0)
            {
                _exitX.SetValueNoSignal(size.X);
                _exitY.SetValueNoSignal(0);
                _exitZ.SetValueNoSignal(0);
            }
            UpdatePreviewMesh();
        };
        box.AddChild(_sweptCellsEdit);

        box.AddChild(MakeTitle("Giros permitidos no mapa"));
        _headings = MakeLineEdit("Ex.: Norte; Leste", "Indique para onde o Leste local da peça pode apontar no mapa. Separe por ponto e vírgula.");
        box.AddChild(_headings);
        box.AddChild(new Label
        {
            Text = "A peça gira junto com as portas. Deixe vazio para permitir os quatro giros.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });

        box.AddChild(MakeTitle("Conexões da peça"));
        _distribution = new OptionButton { ClipText = true, FitToLongestItem = false };
        _distribution.AddItem("Saída única por deslocamento");
        _distribution.AddItem("Primeira saída compatível");
        _distribution.AddItem("Alternar entre saídas compatíveis");
        box.AddChild(_distribution);
        var connectionFields = new VBoxContainer();
        connectionFields.AddChild(MakeTitle("Entradas por célula e face"));
        _inputFaces = MakeLineEdit("Ex.: 1,0,0 Oeste; 2,0,0 Norte", "Coordenadas locais no formato X,Y,Z. Leste é +X e Sul é +Z.");
        _inputFaces.Text = "Todas";
        _inputFaces.TextChanged += _ => UpdatePreviewMesh();
        connectionFields.AddChild(_inputFaces);
        connectionFields.AddChild(new Label
        {
            Text = "Use Todas para as faces externas sem saída. Use Oeste para um lado inteiro ou 1,0,0 Oeste para uma única face. Separe com ponto e vírgula.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
        connectionFields.AddChild(MakeTitle("Saídas por célula e face"));
        _outputs = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 84),
            PlaceholderText = "3,0,0 Leste\n3,0,1 Leste",
            TooltipText = "Uma linha por saída, da maior para a menor prioridade. Informe a célula e a face por onde o item sai."
        };
        _outputs.TextChanged += UpdatePreviewMesh;
        connectionFields.AddChild(_outputs);
        var dropBatchRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        dropBatchRow.AddThemeConstantOverride("separation", 4);
        _outputDropSightSpin = MakeSpinBox(-1, 64, 1, -1, "Visão queda: ",
            "Altura máxima de queda que as saídas enxergam (-1 = sem limite, 0 = mesma altura). Pode editar individualmente usando '| visão N' na linha da saída.");
        _outputDropSightSpin.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var applyAllSightBtn = new Button
        {
            Text = "Aplicar a todas saídas",
            TooltipText = "Define o limite de visão de queda em todas as saídas listadas acima de uma só vez."
        };
        applyAllSightBtn.Pressed += ApplyBatchOutputDropSight;
        dropBatchRow.AddChild(_outputDropSightSpin);
        dropBatchRow.AddChild(applyAllSightBtn);
        connectionFields.AddChild(dropBatchRow);
        box.AddChild(connectionFields);
        void ApplyConnectionVisibility()
        {
            exitGrid.Visible = _distribution.Selected == 0;
            connectionFields.Visible = _distribution.Selected != 0;
            UpdatePreviewMesh();
        }
        _distribution.ItemSelected += _ => ApplyConnectionVisibility();
        _distribution.TreeEntered += ApplyConnectionVisibility;
        connectionFields.Visible = false;

        var rateGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rateGrid.AddThemeConstantOverride("h_separation", 4);
        _maxRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Vol/s ", "Vazão total em volumes por segundo. Cada pilha ocupa um volume. Use 0 para deixar sem limite.");
        _routingCostSpin = MakeSpinBox(0.01, 1000, 0.01, 1.0, "CustoA*:", "Peso de usar esta peça no traçado da rota.");
        _objectCountSpin = MakeSpinBox(0, 100, 1, 1, "Obj:", "Quantos objetos esta peça consome do Object Cap da plot.\nExemplo: 1 para Esteira 1x4, 2 para par de Teleporters, 0 para queda livre.");
        rateGrid.AddChild(_maxRateSpin);
        rateGrid.AddChild(_routingCostSpin);
        rateGrid.AddChild(_objectCountSpin);
        box.AddChild(rateGrid);
        box.AddChild(MakeTitle("Limites adicionais de transporte (volumes/s)"));
        _packedRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Pilhas ", "Máximo de pilhas por segundo. Use 0 para aplicar só o limite total.");
        _mixedRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Mistura ", "Vazão total quando há pilhas e itens soltos juntos. Use 0 quando ainda não houver medida específica.");
        box.AddChild(_packedRateSpin);
        box.AddChild(_mixedRateSpin);
        box.AddChild(MakeTitle("Unidades por pilha na saída"));
        _stackSizeSpin = MakeSpinBox(1, int.MaxValue, 1, 1, "",
            "Deixe 1 para manter os volumes recebidos. Valores maiores agrupam unidades do mesmo item e exigem ao menos uma saída por célula e face (suporta prioridade ou alternância entre saídas).");
box.AddChild(_stackSizeSpin);
        box.AddChild(MakeTitle("Buffer interno / Limit Container (opcional)"));
        var bufferGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        bufferGrid.AddThemeConstantOverride("h_separation", 4);
        _bufferCapacitySpin = MakeSpinBox(0, 10000, 1, 0, "Buffer: ",
            "Capacidade do buffer interno em unidades (0 = sem buffer).\nPara Limit Container, use 1.");
        _takeUnitsSpin = MakeSpinBox(0, 1000, 1, 0, "Retirar: ",
            "Unidades retiradas de cada item/pilha para o buffer (o restante passa direto pela esteira).\nPara Limit Container, use 1 com Buffer = 1 e Alternar entre saídas (RoundRobin).");
        bufferGrid.AddChild(_bufferCapacitySpin);
        bufferGrid.AddChild(_takeUnitsSpin);
        box.AddChild(bufferGrid);

        var flagsGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        flagsGrid.AddThemeConstantOverride("h_separation", 2);
        _isTeleporterCheck = new CheckBox { Text = "Teleporte", TooltipText = "Usa um par de peças com salto direto entre origem e destino." };
        _isSplitterCheck = new CheckBox { Text = "Divisor", TooltipText = "Divide o fluxo. As junções roteáveis usam uma célula e saída (1, 0, 0)." };
        _isMergerCheck = new CheckBox { Text = "Combinador", TooltipText = "Reúne fluxos. As junções roteáveis usam uma célula e saída (1, 0, 0)." };
        _isFilterCheck = new CheckBox { Text = "Filtro", TooltipText = "Separa itens em junções de esteiras mistas." };
        flagsGrid.AddChild(_isTeleporterCheck);
        flagsGrid.AddChild(_isSplitterCheck);
        flagsGrid.AddChild(_isMergerCheck);
        flagsGrid.AddChild(_isFilterCheck);
        box.AddChild(flagsGrid);
        _allowsTurnsCheck = new CheckBox
        {
            Text = "Aceita mudança de direção",
            TooltipText = "Em uma peça de uma célula, permite mudar de direção. Em um divisor ou combinador, habilita também conexões verticais."
        };
        box.AddChild(_allowsTurnsCheck);

        _buildCostEdit = MakeLineEdit(
            "Custo construção (ex.: 150, 3M, 1e6 ou 500, plate:2)",
            "Custo de construção por peça (opcional, usado no BOM e orçamento).\nSe colocar apenas um número (ex.: 150, 3M, 1e6), ele será o preço em dinheiro.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nTambém aceita outros recursos no formato recurso:qtd separados por vírgula.\nExemplos: 100 | 3M | iron plate:2 | 1.5K, gear:4");
        box.AddChild(_buildCostEdit);

        box.AddChild(_form.Actions);

        UpdatePreviewMesh();
        return scroll;
    }

    public void RefreshList()
    {
        if (_piecesList is null) return;
        if (_pieceFormCatalog != _session.Catalog)
        {
            _pieceFormCatalog = _session.Catalog;
            ClearForm();
        }
        _piecesList.Clear();

        foreach (var p in _session.Catalog.TransportPieces.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            string cap = double.IsFinite(p.MaxRatePerSecond) ? $"{p.MaxRatePerSecond:0.#}/s" : "∞";
            var (pMoney, pOthers) = CompactNumberParser.SplitMoneyFromCosts(0.0, p.BuildCost);
            string pCost = CompactNumberParser.FormatCostSummary(pMoney, pOthers, showZeroMoney: false);
            string costMark = pCost.Length > 0 ? $" · {pCost}" : "";
            int idx = _piecesList.AddItem($"{p.DisplayName} · {p.ChannelId} · {p.ExitLocalOffset} · {cap}{costMark}");
            _piecesList.SetItemMetadata(idx, p.Id);
            if (p.Id == _form.Id) _piecesList.Select(idx);
        }
    }

    private Control BuildPreview3D()
    {
        var frame = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 125),
            TooltipText = "O cubo azul separado indica a origem (0,0,0). As células da peça são douradas."
        };
        frame.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.07f, 0.11f, 1f),
            BorderColor = new Color(0.26f, 0.38f, 0.54f, 0.85f),
            BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6
        });

        var container = new SubViewportContainer
        {
            Stretch = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        frame.AddChild(container);

        var vp = new SubViewport
        {
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.WhenVisible,
            Size = new Vector2I(340, 125)
        };
        container.AddChild(vp);

        vp.AddChild(new WorldEnvironment
        {
            Environment = new global::Godot.Environment
            {
                BackgroundMode = global::Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(0.07f, 0.10f, 0.15f),
                AmbientLightSource = global::Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.68f, 0.75f, 0.85f),
                AmbientLightEnergy = 0.9f
            }
        });

        var sun = new DirectionalLight3D { LightEnergy = 1.0f };
        sun.RotationDegrees = new Vector3(-45f, 35f, 0f);
        vp.AddChild(sun);

        _previewCam = new Camera3D { Current = true, Near = 0.05f, Far = 80f };
        vp.AddChild(_previewCam);

        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = new BoxMesh { Size = Vector3.One },
            InstanceCount = 0
        };
        _previewVoxelsMm = new MultiMeshInstance3D
        {
            Multimesh = mm,
            MaterialOverride = new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.55f }
        };
        vp.AddChild(_previewVoxelsMm);

        return frame;
    }

    private void UpdatePreviewMesh()
    {
        if (_previewVoxelsMm is null || _previewCam is null) return;

        var exit = new GridCoord3D((int)_form.ReadNumber(_exitX), (int)_form.ReadNumber(_exitY), (int)_form.ReadNumber(_exitZ));
        List<GridCoord3D> cells;
        try
        {
            cells = TransportShape.Parse(_sweptCellsEdit.Text);
        }
        catch (FormatException)
        {
            return; // Durante a digitação a geometria pode estar incompleta. Salvar informa a linha inválida.
        }
        if (cells.Count == 0) cells.Add(exit);
        bool explicitPorts = _distribution?.Selected > 0;

        if (!_paintTools.Folded)
        {
            if (!explicitPorts && !cells.Contains(exit)) cells.Add(exit);
            var min = new GridCoord3D(cells.Min(v => v.X), cells.Min(v => v.Y), cells.Min(v => v.Z));
            var max = new GridCoord3D(cells.Max(v => v.X), cells.Max(v => v.Y), cells.Max(v => v.Z));
            var size = max - min + GridCoord3D.One;
            var occupied = cells.ToHashSet();
            var marks = new List<PortDef>();
            try
            {
                var connections = explicitPorts ? ReadConnections() : ReadOffsetConnections(cells, exit);
                AddMarks(connections.ResolveInputs(occupied), PortDirection.Input);
                AddMarks(connections.Outputs, PortDirection.Output);
            }
            catch (FormatException) { }

            _paintStudio.UpdatePreview(size, cells, marks, _pieceColor.CustomColor ?? new Color(0.92f, 0.68f, 0.20f),
                origin: min, prunePaint: false);
            return;

            void AddMarks(IEnumerable<TransportPort> ports, PortDirection direction)
            {
                foreach (var port in ports.Where(port => port.IsExternalTo(occupied)))
                    marks.Add(new PortDef($"preview-{marks.Count}", port.Cell, port.Face, direction));
            }
        }

        var items = new List<(Vector3 Position, Color Color, Vector3 Scale)>
        {
            (Vector3.Zero, new Color(0.25f, 0.55f, 0.95f), new Vector3(0.45f, 0.25f, 0.45f))
        };
        var bodySize = new Vector3(0.70f, 0.42f, 0.70f);
        var patchInstances = new List<(Transform3D Transform, Color Color)>();
        var patches = _paintStudio.Paint.Where(entry => entry.Key.Face.HasValue).ToLookup(entry => entry.Key.Cell);
        var customColor = _pieceColor.CustomColor;
        var bodyColor = customColor ?? new Color(0.92f, 0.68f, 0.20f);
        var inputColor = new Color(0.22f, 0.88f, 0.46f);
        var outputColor = new Color(1.0f, 0.66f, 0.26f);

        foreach (var c in cells)
        {
            var cellCenter = new Vector3(c.X, c.Y, c.Z);
            var fallback = !explicitPorts && c == exit && customColor is null ? outputColor : bodyColor;
            items.Add((cellCenter, VoxelPaintMesh.CubeColor(_paintStudio.Paint, c, fallback), bodySize));
            VoxelPaintMesh.AddPatches(patchInstances, patches[c], cellCenter, bodySize, Basis.Identity);
        }
        if (!explicitPorts && customColor is not null && cells.Contains(exit))
            items.Add((new Vector3(exit.X, exit.Y + bodySize.Y / 2, exit.Z), outputColor, new Vector3(0.22f, 0.10f, 0.22f)));

        // Enquadra o corpo da peça mesmo enquanto as portas ainda estão sendo digitadas.
        var sum = Vector3.Zero;
        foreach (var item in items) sum += item.Position;
        var center = sum / items.Count;
        float span = Mathf.Max(2.5f, items.Max(item => item.Position.DistanceTo(center)) * 2.2f);

        if (explicitPorts)
        {
            try
            {
                var connections = ReadConnections();
                var occupied = cells.ToHashSet();
                var outputKeys = connections.Outputs.Select(p => (p.Cell, p.Face)).ToHashSet();
                var inputs = connections.ResolveInputs(occupied);
                var inputKeys = inputs.Select(p => (p.Cell, p.Face)).ToHashSet();
                foreach (var port in inputs)
                    if (port.IsExternalTo(occupied)) AddMarker(port, inputColor, 0.38f, outputKeys.Contains((port.Cell, port.Face)) ? -0.14f : 0);
                foreach (var port in connections.Outputs)
                    if (port.IsExternalTo(occupied))
                        AddMarker(port, outputColor, inputKeys.Contains((port.Cell, port.Face)) ? 0.38f : 0.72f, inputKeys.Contains((port.Cell, port.Face)) ? 0.14f : 0);
            }
            catch (FormatException)
            {
                // Mantém a prévia da geometria enquanto a coordenada está incompleta.
            }
        }

        _previewVoxelsMm.Multimesh.InstanceCount = items.Count + patchInstances.Count;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            _previewVoxelsMm.Multimesh.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(item.Scale), item.Position));
            _previewVoxelsMm.Multimesh.SetInstanceColor(i, item.Color);
        }
        VoxelPaintMesh.Write(_previewVoxelsMm.Multimesh, patchInstances, items.Count);

        var camPos = center + new Vector3(span * 0.9f, span * 0.75f, span * 1.15f);
        _previewCam.Transform = new Transform3D(Basis.LookingAt((center - camPos).Normalized(), Vector3.Up), camPos);

        void AddMarker(TransportPort port, Color color, float width, float lateralOffset)
        {
            var (x, y, z) = port.Face.ToUnitVector();
            var axis = new Vector3(x, y, z);
            var normal = axis.Abs();
            var position = new Vector3(port.Cell.X, port.Cell.Y, port.Cell.Z) + axis * (bodySize + new Vector3(0.04f, 0.04f, 0.04f)) * 0.5f;
            // Se a face tiver as duas funções, as marcas aparecem lado a lado.
            position += (x == 0 ? Vector3.Right : Vector3.Forward) * lateralOffset;
            var scale = (Vector3.One - normal) * bodySize * width + normal * 0.08f;
            items.Add((position, color, scale));
        }
    }

    private void OnPieceSelected(long index)
    {
        string id = _piecesList.GetItemMetadata((int)index).AsString();
        if (!_session.Catalog.TransportPieces.TryGetValue(id, out var p)) return;

        _draftSource = p;
        _form.SetEditing(p.Id, p.DisplayName);
        _nameEdit.Text = p.DisplayName;
        _paintStudio.LoadPaint(p.Paint);
        _pieceColor.LoadColor(p.ColorHex);
        _channelOpt.Selected = (int)p.Channel;
        _customChannelEdit.Text = p.CustomChannelId ?? "";
        _kindOpt.Selected = (int)p.SegmentKind;
        _form.LoadNumber(_exitX, p.ExitLocalOffset.X);
        _form.LoadNumber(_exitY, p.ExitLocalOffset.Y);
        _form.LoadNumber(_exitZ, p.ExitLocalOffset.Z);
        _sweptCellsEdit.Text = TransportShape.Format(p.SweptLocalCells);
        LoadConnectionFields(p);
        _form.LoadNumber(_maxRateSpin, double.IsFinite(p.MaxRatePerSecond) ? p.MaxRatePerSecond : 0);
        _form.LoadNumber(_packedRateSpin, p.MaxPackedRatePerSecond ?? 0);
        _form.LoadNumber(_mixedRateSpin, p.MaxMixedRatePerSecond ?? 0);
        _stackSizeSpin.Value = p.StackSize;
        _bufferCapacitySpin.Value = p.BufferCapacity;
        _takeUnitsSpin.Value = p.TakeUnitsPerVolume;
        _form.LoadNumber(_routingCostSpin, p.RoutingCost);
        _form.LoadNumber(_objectCountSpin, p.ObjectCount);
        _isTeleporterCheck.ButtonPressed = p.IsTeleporter;
        _allowsTurnsCheck.ButtonPressed = p.AllowsTurns;
        _isSplitterCheck.ButtonPressed = p.IsSplitter;
        _isMergerCheck.ButtonPressed = p.IsMerger;
        _isFilterCheck.ButtonPressed = p.IsFilter;
        var (tpMoneyLoad, tpOthersLoad) = CompactNumberParser.SplitMoneyFromCosts(0.0, p.BuildCost);
        _buildCostEdit.Text = CompactNumberParser.FormatCostExpression(tpMoneyLoad, tpOthersLoad, emptyWhenZero: true);
        UpdatePreviewMesh();
    }

    private void SaveFromForm()
    {
        try
        {
            string name = _nameEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Informe o nome do transportador.");

            var exit = new GridCoord3D((int)_form.ReadNumber(_exitX), (int)_form.ReadNumber(_exitY), (int)_form.ReadNumber(_exitZ));
            if (_distribution.Selected == 0 && exit == GridCoord3D.Zero)
                throw new ArgumentException("O deslocamento de saída (dX, dY, dZ) não pode ser (0,0,0).");

            var swept = TransportShape.Parse(_sweptCellsEdit.Text);
            if (swept.Count == 0) swept.Add(exit);
            var connections = _distribution.Selected == 0 ? null : ReadConnections();
            var paintableCells = swept.ToHashSet();
            if (connections is null) paintableCells.Add(exit);

            double maxRate = _form.ReadNumber(_maxRateSpin);
            double packedRate = _form.ReadNumber(_packedRateSpin);
            double mixedRate = _form.ReadNumber(_mixedRateSpin);
            var (tpMoneySave, buildCost) = CompactNumberParser.ParseCostExpression(_buildCostEdit.Text);
            if (tpMoneySave > 0.0) buildCost["money"] = tpMoneySave;

            string? previousId = _draftSource?.Id;
            string newId = TagSet.NormalizeId(name);
            if (!string.Equals(previousId, newId, StringComparison.OrdinalIgnoreCase) && _session.Catalog.TransportPieces.ContainsKey(newId))
                throw new ArgumentException("Já existe um transportador cadastrado com esse nome.");

            var piece = new TransportPieceDef(
                id: newId,
                displayName: name,
                channel: (FlowChannel)_channelOpt.Selected,
                segmentKind: (TransportSegmentKind)_kindOpt.Selected,
                exitLocalOffset: exit,
                sweptLocalCells: swept,
                maxRatePerSecond: maxRate > 0 ? maxRate : double.PositiveInfinity,
                routingCost: _form.ReadNumber(_routingCostSpin),
                buildCost: buildCost,
                customChannelId: _customChannelEdit.Text,
                objectCount: (int)_form.ReadNumber(_objectCountSpin),
                isSplitter: _isSplitterCheck.ButtonPressed,
                isMerger: _isMergerCheck.ButtonPressed,
                isFilter: _isFilterCheck.ButtonPressed,
                isTeleporter: _isTeleporterCheck.ButtonPressed,
                allowsTurns: _allowsTurnsCheck.ButtonPressed,
                connections: connections,
                allowedHeadings: ParseDirections(_headings.Text),
                maxPackedRatePerSecond: packedRate > 0 ? packedRate : null,
                maxMixedRatePerSecond: mixedRate > 0 ? mixedRate : null,
                outputRateCap: _draftSource?.OutputRateCap,
                colorHex: _pieceColor.ColorHex,
                stackSize: (int)_stackSizeSpin.Value,
                bufferCapacity: (int)_bufferCapacitySpin.Value,
                takeUnitsPerVolume: (int)_takeUnitsSpin.Value,
                paint: _paintStudio.Paint.Where(entry => paintableCells.Contains(entry.Key.Cell))
                    .Select(entry => new VoxelPaint(entry.Key, entry.Value)));

            _session.UpsertTransportPiece(piece, previousId);
            _draftSource = piece;
            _paintStudio.LoadPaint(piece.Paint);
            _form.SetEditing(piece.Id, piece.DisplayName);
        }
        catch (Exception ex)
        {
            _reportError($"Transportador inválido: {ex.Message}");
        }
    }

    private void ClearForm()
    {
        _draftSource = null;
        _form.SetEditing(null);
        _form.ResetNumbers();
        _piecesList.DeselectAll();
        _nameEdit.Text = "";
        _paintStudio.LoadPaint(null);
        _pieceColor.LoadColor(null);
        _channelOpt.Select((int)FlowChannel.Solid);
        _kindOpt.Select((int)TransportSegmentKind.BeltOrPipe);
        _customChannelEdit.Text = "";
        _exitX.Value = 1; _exitY.Value = 0; _exitZ.Value = 0;
        _sweptCellsEdit.Text = "1,0,0";
        LoadConnectionFields();
        _maxRateSpin.Value = 0;
        _packedRateSpin.Value = 0;
        _mixedRateSpin.Value = 0;
        _stackSizeSpin.Value = 1;
        _bufferCapacitySpin.Value = 0;
        _takeUnitsSpin.Value = 0;
        _routingCostSpin.Value = 1.0;
        _objectCountSpin.Value = 1;
        _isTeleporterCheck.ButtonPressed = false;
        _allowsTurnsCheck.ButtonPressed = false;
        _isSplitterCheck.ButtonPressed = false;
        _isMergerCheck.ButtonPressed = false;
        _isFilterCheck.ButtonPressed = false;
        _buildCostEdit.Text = "";
        UpdatePreviewMesh();
    }

    private void DeleteSelected()
    {
        if (_form.Id is { } id && _session.Catalog.TransportPieces.TryGetValue(id, out var piece))
            _confirmDeletion(piece.DisplayName, () => { if (_session.DeleteTransportPiece(id)) ClearForm(); });
    }

    private void LoadConnectionFields(TransportPieceDef? piece = null)
    {
        _headings.Text = piece is null ? "" : string.Join("; ", piece.AllowedHeadings.Select(FaceName));
        var connections = piece?.Connections;
        _distribution.Select(connections is null ? 0 : connections.Distribution == OutputDistribution.FirstCompatible ? 1 : 2);
        _inputFaces.Text = connections is null ? "Todas" : string.Join("; ",
            (connections.AllExternalInputs ? new[] { "Todas" } : connections.InputFaces.Select(FaceName))
            .Concat((connections.InputPorts ?? []).Select(FormatPort)));
        _outputs.Text = connections is null ? "" : string.Join("\n", connections.Outputs.Select(FormatPort));
        _distribution.EmitSignal(OptionButton.SignalName.ItemSelected, _distribution.Selected);
    }

    private void EditConnectionFace(GridCoord3D cell, Direction3D face, StudioToolMode mode)
    {
        try
        {
            var (cells, exit) = ReadFaceGeometry();
            var occupied = cells.ToHashSet();
            var port = new TransportPort(cell, face);
            if (!port.IsExternalTo(occupied)) return;
            EnableExplicitConnections(cells, exit);
            var connections = ReadConnections();
            if (mode == StudioToolMode.AddInput)
            {
                var entries = connections.ResolveInputs(occupied).ToHashSet();
                if (!entries.Add(port)) entries.Remove(port);
                _inputFaces.Text = string.Join("; ", entries.OrderBy(entry => entry.Cell.X)
                    .ThenBy(entry => entry.Cell.Y).ThenBy(entry => entry.Cell.Z).ThenBy(entry => entry.Face).Select(FormatPort));
            }
            else if (mode == StudioToolMode.AddOutput)
            {
                var outputs = connections.Outputs.ToList();
                int existingOut = outputs.FindIndex(p => p.Cell == port.Cell && p.Face == port.Face);
                if (existingOut >= 0) outputs.RemoveAt(existingOut);
                else
                {
                    int? limit = _outputDropSightSpin is not null && (int)_outputDropSightSpin.Value >= 0 ? (int)_outputDropSightSpin.Value : null;
                    outputs.Add(port with { MaxDropSightHeight = limit });
                }
                _outputs.Text = string.Join("\n", outputs.Select(FormatPort));
            }
            UpdatePreviewMesh();
        }
        catch (FormatException ex) { _reportError(ex.Message); }
    }

    private void ChangeInputSelection(string text)
    {
        try
        {
            var (cells, exit) = ReadFaceGeometry();
            EnableExplicitConnections(cells, exit);
            _inputFaces.Text = text;
            UpdatePreviewMesh();
        }
        catch (FormatException ex) { _reportError(ex.Message); }
    }

    private (List<GridCoord3D> Cells, GridCoord3D Exit) ReadFaceGeometry()
    {
        if (_isTeleporterCheck.ButtonPressed)
            throw new FormatException("O teleporte usa as conexões próprias do par.");
        var exit = new GridCoord3D((int)_exitX.Value, (int)_exitY.Value, (int)_exitZ.Value);
        var cells = TransportShape.Parse(_sweptCellsEdit.Text);
        if ((_distribution.Selected == 0 || cells.Count == 0) && !cells.Contains(exit)) cells.Add(exit);
        return (cells, exit);
    }

    private void EnableExplicitConnections(IReadOnlyList<GridCoord3D> cells, GridCoord3D exit)
    {
        if (_distribution.Selected != 0) return;
        var startingPorts = ReadOffsetConnections(cells, exit);
        _distribution.Select(1);
        _sweptCellsEdit.Text = TransportShape.Format(cells);
        _inputFaces.Text = string.Join("; ", (startingPorts.InputPorts ?? []).Select(FormatPort));
        _outputs.Text = string.Join("\n", startingPorts.Outputs.Select(FormatPort));
        _distribution.EmitSignal(OptionButton.SignalName.ItemSelected, 1);
    }

    private static TransportConnections ReadOffsetConnections(IReadOnlyList<GridCoord3D> cells, GridCoord3D exit)
    {
        var outputFace = exit.X == 0 && exit.Z == 0 && exit.Y != 0
            ? (exit.Y > 0 ? Direction3D.Up : Direction3D.Down) : Direction3D.East;
        var entryFace = outputFace.Opposite();
        var occupied = cells.ToHashSet();
        var inputs = cells.Where(cell => cell.Step(entryFace) == GridCoord3D.Zero)
            .Select(cell => new TransportPort(cell, entryFace)).Where(port => port.IsExternalTo(occupied)).Take(1).ToArray();
        var output = new TransportPort(exit, outputFace);
        return new TransportConnections([], output.IsExternalTo(occupied) ? [output] : [], InputPorts: inputs);
    }

    private static Direction3D[] ParseDirections(string text) => text
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParseDirection).ToArray();

    private TransportConnections ReadConnections()
    {
        var faces = new List<Direction3D>();
        var entries = new List<TransportPort>();
        bool all = false;
        foreach (string line in SplitPorts(_inputFaces.Text))
        {
            if (string.Equals(line, "todas", StringComparison.OrdinalIgnoreCase))
                all = true;
            else if (line.Contains(','))
                entries.Add(ParsePort(line, "Entrada") with { MaxDropSightHeight = null });
            else
                faces.Add(ParseDirection(line));
        }
        var outputs = SplitPorts(_outputs.Text).Select(line => ParsePort(line, "Saída")).ToArray();
        return new TransportConnections(all ? [] : faces, outputs,
            _distribution.Selected == 1 ? OutputDistribution.FirstCompatible : OutputDistribution.RoundRobin,
            entries.Count == 0 ? null : entries, AllExternalInputs: all);
    }

    private static string[] SplitPorts(string text) =>
        text.Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void ApplyBatchOutputDropSight()
    {
        try
        {
            var outputs = SplitPorts(_outputs.Text).Select(line => ParsePort(line, "Saída")).ToArray();
            if (outputs.Length == 0)
            {
                _reportError("Cadastre ao menos uma saída antes de aplicar a visão de queda.");
                return;
            }
            int? limit = (int)_outputDropSightSpin.Value >= 0 ? (int)_outputDropSightSpin.Value : null;
            _outputs.Text = string.Join("\n", outputs.Select(p => FormatPort(p with { MaxDropSightHeight = limit })));
            UpdatePreviewMesh();
            _reportError($"Visão de queda ({(limit.HasValue ? $"<= {limit}" : "sem limite")}) aplicada a {outputs.Length} saída(s).");
        }
        catch (FormatException ex) { _reportError(ex.Message); }
    }

    private static TransportPort ParsePort(string line, string kind)
    {
        int? maxDropSight = null;
        string mainPart = line;
        int pipe = line.IndexOf('|');
        if (pipe >= 0)
        {
            mainPart = line[..pipe].Trim();
            string extra = line[(pipe + 1)..].Trim();
            string digits = extra.Replace("visão", "", StringComparison.OrdinalIgnoreCase)
                .Replace("visao", "", StringComparison.OrdinalIgnoreCase)
                .Replace("queda", "", StringComparison.OrdinalIgnoreCase)
                .Replace("=", "").Trim();
            if (!int.TryParse(digits, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                throw new FormatException($"{kind} inválida em '{line}'. Use '| visão N' com N >= 0.");
            maxDropSight = parsed;
        }
        int separator = mainPart.LastIndexOf(' ');
        if (separator < 0 || !TransportShape.TryCoordinate(mainPart[..separator], out var cell))
            throw new FormatException($"{kind} inválida em '{line}'. Use um valor como 3,0,0 Leste ou 3,0,0 Leste | visão 2.");
        return new TransportPort(cell, ParseDirection(mainPart[(separator + 1)..]), maxDropSight);
    }

    private static string FormatPort(TransportPort port) =>
        port.MaxDropSightHeight.HasValue
            ? $"{port.Cell.X},{port.Cell.Y},{port.Cell.Z} {FaceName(port.Face)} | visão {port.MaxDropSightHeight.Value}"
            : $"{port.Cell.X},{port.Cell.Y},{port.Cell.Z} {FaceName(port.Face)}";

    private static Direction3D ParseDirection(string text) => text.Trim().ToLowerInvariant() switch
    {
        "norte" => Direction3D.North,
        "leste" => Direction3D.East,
        "sul" => Direction3D.South,
        "oeste" => Direction3D.West,
        "cima" => Direction3D.Up,
        "baixo" => Direction3D.Down,
        _ => throw new FormatException($"Direção desconhecida '{text}'. Use Norte, Leste, Sul, Oeste, Cima ou Baixo.")
    };

    internal static string FaceName(Direction3D face) => face switch
    {
        Direction3D.North => "Norte",
        Direction3D.East => "Leste",
        Direction3D.South => "Sul",
        Direction3D.West => "Oeste",
        Direction3D.Up => "Cima",
        _ => "Baixo"
    };

    private static Label MakeTitle(string text)
    {
        var lbl = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        lbl.AddThemeColorOverride("font_color", new Color(0.45f, 0.78f, 1.0f));
        return lbl;
    }

    private static LineEdit MakeLineEdit(string placeholder, string tooltip) => new()
    {
        PlaceholderText = placeholder,
        TooltipText = tooltip,
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    };

    private static OptionButton MakeEnumOption<TEnum>(string tooltip) where TEnum : struct, Enum
    {
        var opt = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = tooltip
        };
        foreach (var n in Enum.GetNames<TEnum>()) opt.AddItem(n);
        return opt;
    }

    private static SpinBox MakeSpinBox(double min, double max, double step, double value, string prefix, string tooltip) => new()
    {
        MinValue = min, MaxValue = max, Step = step, Value = value, Prefix = prefix,
        TooltipText = tooltip,
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    };

}
