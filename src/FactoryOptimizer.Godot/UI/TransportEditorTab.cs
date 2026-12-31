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
public sealed partial class TransportEditorTab
{
    private readonly FactorySession _session;
    private readonly Action<string> _reportError;
    private readonly Action<string, Action> _confirmDeletion;

    private CatalogFormLayout _layout = null!;
    private ItemList _piecesList = null!;
    private LineEdit _nameEdit = null!;
    private LineEdit _tagsEdit = null!;
    private PieceColorEditor _pieceColor = null!;
    private FactoryCatalog? _pieceFormCatalog;
    private CatalogEditorTabs.CatalogForm _form = null!;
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
    private readonly HashSet<TransportPort> _beltInputs = [];
    private LineEdit _outputOffset = null!;
    private TextEdit _outputs = null!;
    private FormNumber _outputDropSight = null!;
    private TransportSelection? _selection;
    private int? _commonDropSight;
    private GridCoord3D? _commonOutputOffset;
    private readonly HashSet<TransportPort> _beltEdits = [];
    private SpinBox _maxRateSpin = null!;
    private SpinBox _packedRateSpin = null!;
    private SpinBox _outputRateSpin = null!;
    private SpinBox _mixedRateSpin = null!;
    private SpinBox _stackSizeSpin = null!;
    private SpinBox _bufferCapacitySpin = null!;
    private SpinBox _takeUnitsSpin = null!;
    private SpinBox _filterRetentionSpin = null!;
    private CheckBox _fixedLocalPriorityCheck = null!;
    private LineEdit _roundRobinSequenceEdit = null!;
    private LineEdit _roundRobinStartupEdit = null!;
    private CheckBox _directBlocksExtendedCheck = null!;
    private LineEdit _interferenceRulesEdit = null!;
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
        _layout = new CatalogFormLayout("TabTransportadores", "Filtrar transportadores por nome ou tag…");
        var header = _layout.HeaderBox;
        var box = _layout.EssentialBox;
        var adv = _layout.AdvancedBox;

        header.AddChild(MakeTitle("TRANSPORTADORES PERSONALIZADOS"));
        _layout.SearchEdit.TextChanged += _ => RefreshList();
        header.AddChild(_layout.SearchEdit);
        _piecesList = new ItemList
        {
            CustomMinimumSize = new Vector2(0, 88),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Peças disponíveis para o roteador A* neste projeto.\nClique em uma peça para editar."
        };
        header.AddChild(_piecesList);
        _form = new CatalogEditorTabs.CatalogForm(header, "peça", "Nova peça", () => { ClearForm(); _nameEdit.GrabFocus(); },
            () => _form.Duplicate(_nameEdit, _piecesList, _session.Catalog.TransportPieces), SaveFromForm, DeleteSelected);
        _form.BindSelection(_piecesList, OnPieceSelected, ClearForm);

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
            var action = new Button { Text = label, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                TooltipText = value.Length == 0 ? "Remove as entradas do rascunho da peça." : "Cria entradas nas faces externas sem saída." };
            action.Pressed += () => ChangeInputSelection(value);
            inputActions.AddChild(action);
        }
        faceToolsContent.AddChild(inputActions);
        var beltActions = new HBoxContainer();
        foreach (var (label, mark) in new[] { ("Marcar esteiras", true), ("Desmarcar esteiras", false) })
        {
            var button = new Button { Text = label, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                TooltipText = "Altera todas as entradas existentes. Use a ferramenta Esteira para selecionar uma face por vez." };
            button.Pressed += () =>
            {
                try
                {
                    var (cells, exit) = ReadFaceGeometry();
                    EnableExplicitConnections(cells, exit);
                    var entries = ReadConnections().ResolveInputs(cells.ToHashSet());
                    _beltInputs.Clear();
                    if (mark) _beltInputs.UnionWith(entries);
                    UpdatePreviewMesh();
                }
                catch (FormatException ex) { _reportError(ex.Message); }
            };
            beltActions.AddChild(button);
        }
        faceToolsContent.AddChild(beltActions);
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
        _tagsEdit = MakeLineEdit("Tags da peça (ex.: @rampa, @transporte)", "Separe as tags por vírgula. Use as mesmas tags como remetente ou receptor nas regras.");
        box.AddChild(_tagsEdit);
        _pieceColor = new PieceColorEditor(new Color(0.92f, 0.68f, 0.20f));
        _pieceColor.Changed += UpdatePreviewMesh;
        box.AddChild(_pieceColor);

        var metaGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        metaGrid.AddThemeConstantOverride("h_separation", 4);
        _channelOpt = MakeEnumOption<FlowChannel>("Canal padrão transportado por esta peça (Solid, Fluid, Gas, Energy, Signal).");
        CatalogEditorTabs.DescribeOptions(_channelOpt, CatalogEditorTabs.FlowChannelDescriptions);
        _kindOpt = MakeEnumOption<TransportSegmentKind>("Categoria visual e funcional da peça (BeltOrPipe, RampOrLiftUp, FreefallDrop, TeleportJump...).");
        CatalogEditorTabs.DescribeOptions(_kindOpt, "Peça comum, como esteira ou tubulação.",
            "Representa uma peça que muda a direção do fluxo.",
            "Representa uma rampa ou elevador de subida.",
            "Representa uma rampa ou elevador de descida.",
            "Representa um trecho de queda livre.",
            "Representa uma junção para dividir ou combinar linhas.",
            "Representa um trajeto em arco antes de atingir o destino.",
            "Representa uma transferência por teleporte.",
            "Representa o trecho em que o item atravessa uma máquina.");
        metaGrid.AddChild(_channelOpt);
        metaGrid.AddChild(_kindOpt);
        box.AddChild(metaGrid);

        _customChannelEdit = MakeLineEdit(
            "Canal custom. opcional (ex: torque, heat)",
            "Se esta peça transporta um canal customizado criado na aba Plot, informe o ID dele aqui.\nExemplo: torque");
        adv.AddChild(_customChannelEdit);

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

        adv.AddChild(MakeTitle("Giros permitidos no mapa"));
        _headings = MakeLineEdit("Ex.: Norte; Leste", "Indique para onde o Leste local da peça pode apontar no mapa. Separe por ponto e vírgula.");
        adv.AddChild(_headings);
        adv.AddChild(new Label
        {
            Text = "A peça gira junto com as portas. Deixe vazio para permitir os quatro giros.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });

        box.AddChild(MakeTitle("Conexões da peça"));
        _distribution = new OptionButton { ClipText = true, FitToLongestItem = false,
            TooltipText = "Define como a peça escolhe a saída para cada item ou pilha." };
        _distribution.AddItem("Saída única por deslocamento");
        _distribution.AddItem("Primeira saída compatível");
        _distribution.AddItem("Alternar entre saídas compatíveis");
        _distribution.AddItem("Alternar por face (prioridade em cada face)");
        CatalogEditorTabs.DescribeOptions(_distribution,
            "Usa as coordenadas do deslocamento da peça para determinar uma saída única.",
            "Usa a primeira saída compatível na ordem configurada, incluindo as regras de orientação.",
            "Alterna entre as saídas compatíveis conectadas, como em um divisor.",
            "Aplica prioridade fixa dentro de cada face local e alterna igualmente entre as faces conectadas.");
        box.AddChild(_distribution);
        var connectionFields = new VBoxContainer();
        connectionFields.AddChild(MakeTitle("Entradas por célula e face"));
        _inputFaces = MakeLineEdit("Ex.: 1,0,0 Oeste; 2,0,0 Norte", "Coordenadas locais no formato X,Y,Z. Leste é +X e Sul é +Z.");
        _inputFaces.Text = "Todas";
        _inputFaces.TextChanged += _ => UpdatePreviewMesh();
        connectionFields.AddChild(_inputFaces);
        connectionFields.AddChild(new Label
        {
            Text = "Use Todas para as faces externas sem saída, Oeste para um lado inteiro ou 1,0,0 Oeste para uma face, inclusive interna. Use o corte da prévia para alcançá-la.",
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
        connectionFields.AddChild(new Label
        {
            Text = "Deslocamento local da saída (X,Y,Z). Para sair um bloco acima da peça, use 0,1,0. Em uma só linha, acrescente | deslocar 0,1,0.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
        var offsetRow = new HBoxContainer();
        _outputOffset = MakeLineEdit("0,1,0", "A posição de emissão gira com a peça. Use 0,0,0 para voltar à face física.");
        _outputOffset.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        offsetRow.AddChild(_outputOffset);
        var applyOffset = new Button { Text = "Aplicar a todas",
            TooltipText = "Desloca o ponto de emissão de todas as saídas cadastradas. A hitbox e as entradas são preservadas." };
        applyOffset.Pressed += () =>
        {
            if (!TransportShape.TryCoordinate(_outputOffset.Text, out var offset))
            {
                _reportError("Informe o deslocamento em X,Y,Z.");
                return;
            }
            if (ApplyToOutputs(p => p with { ExitOffset = offset == GridCoord3D.Zero ? null : offset }))
                _commonOutputOffset = offset;
        };
        offsetRow.AddChild(applyOffset);
        connectionFields.AddChild(offsetRow);
        var dropBatchRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        dropBatchRow.AddThemeConstantOverride("separation", 4);
        var outputDropSightSpin = MakeSpinBox(-1, int.MaxValue, 1, -1, "Visão queda: ",
            "Alterar este campo aplica a visão a todas as saídas ao salvar. Use -1 para sem limite ou 0 para mesma altura. Misto indica saídas com valores diferentes. Edite '| visão N' para alterar uma saída específica.");
        outputDropSightSpin.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _outputDropSight = new FormNumber(outputDropSightSpin);
        var applyAllSightBtn = new Button
        {
            Text = "Aplicar a todas saídas",
            TooltipText = "Define o limite de visão de queda em todas as saídas listadas acima de uma só vez."
        };
        applyAllSightBtn.Pressed += () =>
        {
            int entered = (int)_outputDropSight.Read();
            if (ApplyToOutputs(p => p with { MaxDropSightHeight = entered >= 0 ? entered : null }))
            {
                _commonDropSight = entered;
                _outputDropSight.LoadIntegerSelection([entered]);
            }
        };
        dropBatchRow.AddChild(outputDropSightSpin);
        dropBatchRow.AddChild(applyAllSightBtn);
        connectionFields.AddChild(dropBatchRow);

        _fixedLocalPriorityCheck = new CheckBox
        {
            Text = "Prioridade local fixa (ignora rotação no mapa)",
            TooltipText = "Mantém a ordem exata das saídas declaradas mesmo quando a peça gira no mapa."
        };
        connectionFields.AddChild(_fixedLocalPriorityCheck);

        _roundRobinSequenceEdit = MakeLineEdit(
            "Ciclo RoundRobin (ex.: 0,1,0,1,2,3)",
            "Índices das saídas em ordem cíclica (ex.: 0,1,0,1,2,3 para proporção 2:2:1:1). Deixe vazio para ciclo igualitário.");
        _roundRobinStartupEdit = MakeLineEdit(
            "Início RoundRobin (ex.: 0,1,2,3,0,1)",
            "Sequência opcional executada uma única vez antes de entrar no ciclo repetitivo.");
        _directBlocksExtendedCheck = new CheckBox
        {
            Text = "Contato direto bloqueia alcance 2",
            TooltipText = "Quando ativo, se qualquer entrada adjacente estiver recebendo item, ignora coletas a 1 bloco de distância."
        };
        _interferenceRulesEdit = MakeLineEdit(
            "Bloqueio de entrada (ex.: 0 Baixo 3)",
            "Regras separadas por ';': índice_entrada Face mín_fontes_individuais. Ex.: 0 Baixo 3 bloqueia a entrada #0 se 3+ fontes tocarem só 1 entrada na face Baixo.");
        connectionFields.AddChild(_roundRobinSequenceEdit);
        connectionFields.AddChild(_roundRobinStartupEdit);
        connectionFields.AddChild(_directBlocksExtendedCheck);
        connectionFields.AddChild(_interferenceRulesEdit);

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

        _maxRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Vol/s ", "Vazão total em volumes por segundo. Cada pilha ocupa um volume. Use 0 para deixar sem limite.");
        box.AddChild(_maxRateSpin);

        _buildCostEdit = MakeLineEdit(
            "Custo construção (ex.: 150, 3M, 1e6 ou 500, plate:2)",
            "Custo de construção por peça (opcional, usado no BOM e orçamento).\nSe colocar apenas um número (ex.: 150, 3M, 1e6), ele será o preço em dinheiro.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nTambém aceita outros recursos no formato recurso:qtd separados por vírgula.\nExemplos: 100 | 3M | iron plate:2 | 1.5K, gear:4");
        box.AddChild(_buildCostEdit);

        // Custos de roteamento, empilhamento, buffers e flags especiais ficam na seção avançada.
        var advMetaGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        advMetaGrid.AddThemeConstantOverride("h_separation", 4);
        _routingCostSpin = MakeSpinBox(0.01, 1000, 0.01, 1.0, "CustoA*:", "Peso de usar esta peça no traçado da rota.");
        _objectCountSpin = MakeSpinBox(0, 100, 1, 1, "Obj:", "Quantos objetos esta peça consome do Object Cap da plot.\nExemplo: 1 para Esteira 1x4, 2 para par de Teleporters, 0 para queda livre.");
        advMetaGrid.AddChild(_routingCostSpin);
        advMetaGrid.AddChild(_objectCountSpin);
        adv.AddChild(advMetaGrid);
        adv.AddChild(MakeTitle("Limites adicionais de transporte (volumes/s)"));
        _packedRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Pilhas ", "Máximo de pilhas por segundo. Use 0 para aplicar só o limite total.");
        _mixedRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Mistura ", "Vazão total quando há pilhas e itens soltos juntos. Use 0 quando ainda não houver medida específica.");
        adv.AddChild(_packedRateSpin);
        adv.AddChild(_mixedRateSpin);
        _outputRateSpin = MakeSpinBox(0, 100000, 0.01, 0, "Saída ", "Limite de volumes por segundo na saída. Zero usa a vazão padrão.");
        adv.AddChild(_outputRateSpin);
        adv.AddChild(MakeTitle("Unidades por pilha na saída"));
        _stackSizeSpin = MakeSpinBox(1, int.MaxValue, 1, 1, "",
            "Deixe 1 para manter os volumes recebidos. Valores maiores agrupam unidades do mesmo item e exigem ao menos uma saída por célula e face (suporta prioridade ou alternância entre saídas).");
        adv.AddChild(_stackSizeSpin);
        adv.AddChild(MakeTitle("Buffer interno / Limit Container (opcional)"));
        var bufferGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        bufferGrid.AddThemeConstantOverride("h_separation", 4);
        _bufferCapacitySpin = MakeSpinBox(0, 10000, 1, 0, "Buffer: ",
            "Capacidade do buffer interno em unidades (0 = sem buffer).\nPara Limit Container, use 1.");
        _takeUnitsSpin = MakeSpinBox(0, 1000, 1, 0, "Retirar: ",
            "Unidades retiradas de cada item/pilha para o buffer (o restante passa direto pela esteira).\nPara Limit Container, use 1 com Buffer = 1 e Alternar entre saídas (RoundRobin).");
        bufferGrid.AddChild(_bufferCapacitySpin);
        bufferGrid.AddChild(_takeUnitsSpin);
        adv.AddChild(bufferGrid);
        _filterRetentionSpin = MakeSpinBox(0, 100, 1, 0, "Retenção filtro: ",
            "Unidades retidas internamente por um container de filtro (0 = automático: 1 se Filtro + Buffer > 0).");
        adv.AddChild(_filterRetentionSpin);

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
        adv.AddChild(flagsGrid);
        _allowsTurnsCheck = new CheckBox
        {
            Text = "Aceita mudança de direção",
            TooltipText = "Em uma peça de uma célula, permite mudar de direção. Em um divisor ou combinador, habilita também conexões verticais."
        };
        adv.AddChild(_allowsTurnsCheck);

        _layout.FooterBox.AddChild(_form.Actions);
        CatalogEditorTabs.WireDirtyTracking(_form, _nameEdit, _tagsEdit, _channelOpt, _kindOpt, _customChannelEdit,
            _exitX, _exitY, _exitZ, _sweptCellsEdit, _headings, _distribution, _inputFaces, _outputs, _outputOffset,
            _fixedLocalPriorityCheck, _roundRobinSequenceEdit, _roundRobinStartupEdit, _directBlocksExtendedCheck, _interferenceRulesEdit,
            _maxRateSpin, _packedRateSpin, _mixedRateSpin, _outputRateSpin, _stackSizeSpin, _bufferCapacitySpin,
            _takeUnitsSpin, _filterRetentionSpin, _routingCostSpin, _objectCountSpin, _isTeleporterCheck, _isSplitterCheck,
            _isMergerCheck, _isFilterCheck, _allowsTurnsCheck, _buildCostEdit);

        UpdatePreviewMesh();
        return _layout.Root;
    }

    public bool TrySaveTransport() => _form?.TriggerSave() ?? false;

    public void RefreshList()
    {
        if (_piecesList is null) return;
        if (_pieceFormCatalog != _session.Catalog)
        {
            _pieceFormCatalog = _session.Catalog;
            ClearForm();
        }
        _piecesList.Clear();
        string query = _layout?.SearchEdit.Text?.Trim() ?? string.Empty;

        foreach (var p in _session.Catalog.TransportPieces.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (query.Length > 0 &&
                !p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !p.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !p.Tags.Values.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)))
                continue;
            string cap = double.IsFinite(p.MaxRatePerSecond) ? $"{p.MaxRatePerSecond:0.#}/s" : "∞";
            var (pMoney, pOthers) = CompactNumberParser.SplitMoneyFromCosts(0.0, p.BuildCost);
            string pCost = CompactNumberParser.FormatCostSummary(pMoney, pOthers, showZeroMoney: false);
            string costMark = pCost.Length > 0 ? $" · {pCost}" : "";
            int idx = _piecesList.AddItem($"{p.DisplayName} · {p.ChannelId} · {p.ExitLocalOffset} · {cap}{costMark}");
            _piecesList.SetItemMetadata(idx, p.Id);
            if (_form.SelectedIds.Contains(p.Id))
            {
                _piecesList.Select(idx, single: false);
                if (p.Id == _form.Id && _form.SelectionChanged(_session.Catalog.TransportPieces)) OnPieceSelected(idx);
            }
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

        // A linha de texto do SpinBox pode ainda exibir o valor anterior durante o carregamento.
        var exit = new GridCoord3D((int)_exitX.Value, (int)_exitY.Value, (int)_exitZ.Value);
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
                foreach (var port in ports.Where(port => direction == PortDirection.Input || _selection is not null
                    ? occupied.Contains(port.Cell) : port.IsExternalTo(occupied)))
                    marks.Add(new PortDef($"preview-{marks.Count}", port.ExitCell, port.Face, direction,
                        isBeltInput: direction == PortDirection.Input && _beltInputs.Contains(port)));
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
                    if (_selection is not null || port.IsExternalTo(occupied))
                        AddMarker(port, _beltInputs.Any(b => b.Cell == port.Cell && b.Face == port.Face) ? new Color(0.12f, 0.57f, 1f) : inputColor,
                            0.38f, outputKeys.Contains((port.Cell, port.Face)) ? -0.14f : 0);
                foreach (var port in connections.Outputs)
                    if (_selection is not null || port.IsExternalTo(occupied))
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
            var position = new Vector3(port.ExitCell.X, port.ExitCell.Y, port.ExitCell.Z) + axis * (bodySize + new Vector3(0.04f, 0.04f, 0.04f)) * 0.5f;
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

        _form.SuppressDirty = true;
        try
        {
            _form.SetEditing(p.Id, p.DisplayName, p);
            var selected = _form.RememberSelection(_session.Catalog.TransportPieces);
            _selection = selected.Length > 1 ? new TransportSelection(selected) : null;
            _nameEdit.Text = p.DisplayName;
            _tagsEdit.Text = string.Join(", ", p.Tags.Values);
            _paintStudio.LoadPaint(_selection?.Paint ?? p.Paint);
            _pieceColor.LoadColor(p.ColorHex);
            _channelOpt.Selected = (int)p.Channel;
            _customChannelEdit.Text = p.CustomChannelId ?? "";
            _kindOpt.Selected = (int)p.SegmentKind;
            _form.LoadNumber(_exitX, p.ExitLocalOffset.X);
            _form.LoadNumber(_exitY, p.ExitLocalOffset.Y);
            _form.LoadNumber(_exitZ, p.ExitLocalOffset.Z);
            _sweptCellsEdit.Text = TransportShape.Format(_selection?.Cells ?? p.SweptLocalCells);
            LoadConnectionFields(p);
            _form.LoadNumber(_maxRateSpin, double.IsFinite(p.MaxRatePerSecond) ? p.MaxRatePerSecond : 0);
            _form.LoadNumber(_packedRateSpin, p.MaxPackedRatePerSecond ?? 0);
            _form.LoadNumber(_mixedRateSpin, p.MaxMixedRatePerSecond ?? 0);
            _form.LoadNumber(_outputRateSpin, p.OutputRateCap ?? 0);
            _form.LoadNumber(_stackSizeSpin, p.StackSize);
            _form.LoadNumber(_bufferCapacitySpin, p.BufferCapacity);
            _form.LoadNumber(_takeUnitsSpin, p.TakeUnitsPerVolume);
            _form.LoadNumber(_filterRetentionSpin, p.FilterRetentionUnits);
            _form.LoadNumber(_routingCostSpin, p.RoutingCost);
            _form.LoadNumber(_objectCountSpin, p.ObjectCount);
            _isTeleporterCheck.ButtonPressed = p.IsTeleporter;
            _allowsTurnsCheck.ButtonPressed = p.AllowsTurns;
            _isSplitterCheck.ButtonPressed = p.IsSplitter;
            _isMergerCheck.ButtonPressed = p.IsMerger;
            _isFilterCheck.ButtonPressed = p.IsFilter;
            var (tpMoneyLoad, tpOthersLoad) = CompactNumberParser.SplitMoneyFromCosts(0.0, p.BuildCost);
            _buildCostEdit.Text = CompactNumberParser.FormatCostExpression(tpMoneyLoad, tpOthersLoad, emptyWhenZero: true);
            UpdateAdvancedCount();
            UpdatePreviewMesh();
        }
        finally { _form.SuppressDirty = false; }
    }

    private bool SaveFromForm()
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
            if (connections is not null)
            {
                var entries = connections.ResolveInputs(swept.ToHashSet());
                var beltKeys = _beltInputs.Select(b => (b.Cell, b.Face)).ToHashSet();
                var marked = entries.Where(e => beltKeys.Contains((e.Cell, e.Face))).ToArray();
                connections = connections with { BeltInputs = marked.Length == 0 ? null : marked };
                if (_outputDropSight.TryReadEditedInteger(out int entered))
                {
                    _commonDropSight = entered;
                    int? limit = entered >= 0 ? entered : null;
                    connections = connections with
                    {
                        Outputs = connections.Outputs.Select(port => port with { MaxDropSightHeight = limit }).ToArray()
                    };
                }
            }

            double maxRate = _form.ReadNumber(_maxRateSpin);
            double packedRate = _form.ReadNumber(_packedRateSpin);
            double mixedRate = _form.ReadNumber(_mixedRateSpin);
            double outputRate = _form.ReadNumber(_outputRateSpin);
            var (tpMoneySave, buildCost) = CompactNumberParser.ParseCostExpression(_buildCostEdit.Text);
            if (tpMoneySave > 0.0) buildCost["money"] = tpMoneySave;

            string? previousId = _form.Id;
            string newId = _form.IdForSave(name);
            if (!string.Equals(previousId, newId, StringComparison.OrdinalIgnoreCase) && _session.Catalog.TransportPieces.ContainsKey(newId))
                throw new ArgumentException("Já existe um transportador cadastrado com esse nome.");

            var headings = ParseDirections(_headings.Text);
            var tags = CatalogEditorTabs.ParseCsvTokens(_tagsEdit.Text);
            if (_selection is { } selection)
            {
                _session.ReplaceCatalogBatch(selection.Pieces.Select(BuildPiece).ToArray());
                _form.ClearDirty();
                UpdateAdvancedCount();
                return true;
            }

            var piece = BuildPiece(null);
            _form.LoadedDefinition = piece;
            _session.UpsertTransportPiece(piece, previousId);
            _paintStudio.LoadPaint(piece.Paint);
            _form.SetEditing(piece.Id, piece.DisplayName, piece);
            LoadConnectionFields(piece);
            UpdateAdvancedCount();
            return true;

            TransportPieceDef BuildPiece(TransportPieceDef? original)
            {
                var lead = _selection?.Lead;
                var cells = original is null ? swept : _selection!.EditCells(original, swept);
                var localExit = original is null ? exit : new GridCoord3D(
                    CatalogEdits.Value(lead!.ExitLocalOffset.X, exit.X, original.ExitLocalOffset.X),
                    CatalogEdits.Value(lead.ExitLocalOffset.Y, exit.Y, original.ExitLocalOffset.Y),
                    CatalogEdits.Value(lead.ExitLocalOffset.Z, exit.Z, original.ExitLocalOffset.Z));
                var occupied = cells.ToHashSet();
                var localConnections = original is null ? connections : _selection!.Apply(original, connections, occupied,
                    _commonDropSight, _commonOutputOffset, _beltEdits);
                if (localConnections is null) occupied.Add(localExit);
                var paint = original is null
                    ? _paintStudio.Paint.Where(entry => occupied.Contains(entry.Key.Cell)).Select(entry => new VoxelPaint(entry.Key, entry.Value))
                    : CatalogEdits.PaintDelta(_selection!.Paint, _paintStudio.Paint, original.Paint, occupied, _paintStudio.PaintEdits);
                return new TransportPieceDef(
                    id: original?.Id ?? newId,
                    displayName: Field(name, p => p.DisplayName),
                    channel: Field((FlowChannel)_channelOpt.Selected, p => p.Channel),
                    segmentKind: Field((TransportSegmentKind)_kindOpt.Selected, p => p.SegmentKind),
                    exitLocalOffset: localExit,
                    sweptLocalCells: cells,
                    maxRatePerSecond: Field(maxRate > 0 ? maxRate : double.PositiveInfinity, p => p.MaxRatePerSecond),
                    routingCost: Field(_form.ReadNumber(_routingCostSpin), p => p.RoutingCost),
                    buildCost: original is null ? buildCost : CatalogEdits.Patch(lead!.BuildCost, buildCost, original.BuildCost, StringComparer.OrdinalIgnoreCase),
                    customChannelId: Field(string.IsNullOrWhiteSpace(_customChannelEdit.Text) ? null : TagSet.NormalizeId(_customChannelEdit.Text), p => p.CustomChannelId),
                    objectCount: Field((int)_form.ReadNumber(_objectCountSpin), p => p.ObjectCount),
                    isSplitter: Field(_isSplitterCheck.ButtonPressed, p => p.IsSplitter),
                    isMerger: Field(_isMergerCheck.ButtonPressed, p => p.IsMerger),
                    isFilter: Field(_isFilterCheck.ButtonPressed, p => p.IsFilter),
                    isTeleporter: Field(_isTeleporterCheck.ButtonPressed, p => p.IsTeleporter),
                    allowsTurns: Field(_allowsTurnsCheck.ButtonPressed, p => p.AllowsTurns),
                    connections: localConnections,
                    allowedHeadings: original is null ? headings : CatalogEdits.Set(lead!.AllowedHeadings, headings, original.AllowedHeadings),
                    maxPackedRatePerSecond: Field(packedRate > 0 ? packedRate : null, p => p.MaxPackedRatePerSecond),
                    maxMixedRatePerSecond: Field(mixedRate > 0 ? mixedRate : null, p => p.MaxMixedRatePerSecond),
                    outputRateCap: Field(outputRate > 0 ? outputRate : null, p => p.OutputRateCap),
                    colorHex: Field(_pieceColor.ColorHex, p => p.ColorHex),
                    stackSize: Field((int)_form.ReadNumber(_stackSizeSpin), p => p.StackSize),
                    bufferCapacity: Field((int)_form.ReadNumber(_bufferCapacitySpin), p => p.BufferCapacity),
                    takeUnitsPerVolume: Field((int)_form.ReadNumber(_takeUnitsSpin), p => p.TakeUnitsPerVolume),
                    paint: paint, tags: original is null ? tags : CatalogEdits.Set(lead!.Tags.Values, tags, original.Tags.Values),
                    filterRetentionUnits: Field((int)_form.ReadNumber(_filterRetentionSpin), p => p.FilterRetentionUnits));

                T Field<T>(T edited, Func<TransportPieceDef, T> stored) =>
                    original is null ? edited : CatalogEdits.Value(stored(lead!), edited, stored(original));
            }
        }
        catch (Exception ex)
        {
            _reportError($"Transportador inválido: {ex.Message}");
            return false;
        }
    }

    private void ClearForm()
    {
        _form.SuppressDirty = true;
        try
        {
            _selection = null;
            _form.SetEditing(null);
            _piecesList.DeselectAll();
            _nameEdit.Text = "";
            _tagsEdit.Text = "";
            _paintStudio.LoadPaint(null);
            _pieceColor.LoadColor(null);
            _channelOpt.Select((int)FlowChannel.Solid);
            _kindOpt.Select((int)TransportSegmentKind.BeltOrPipe);
            _customChannelEdit.Text = "";
            _form.LoadNumber(_exitX, 1);
            _form.LoadNumber(_exitY, 0);
            _form.LoadNumber(_exitZ, 0);
            _sweptCellsEdit.Text = "1,0,0";
            LoadConnectionFields();
            _form.LoadNumber(_maxRateSpin, 0);
            _form.LoadNumber(_packedRateSpin, 0);
            _form.LoadNumber(_outputRateSpin, 0);
            _form.LoadNumber(_mixedRateSpin, 0);
            _form.LoadNumber(_stackSizeSpin, 1);
            _form.LoadNumber(_bufferCapacitySpin, 0);
            _form.LoadNumber(_takeUnitsSpin, 0);
            _form.LoadNumber(_filterRetentionSpin, 0);
            _fixedLocalPriorityCheck.ButtonPressed = false;
            _roundRobinSequenceEdit.Text = "";
            _roundRobinStartupEdit.Text = "";
            _directBlocksExtendedCheck.ButtonPressed = false;
            _interferenceRulesEdit.Text = "";
            _form.LoadNumber(_routingCostSpin, 1);
            _form.LoadNumber(_objectCountSpin, 1);
            _isTeleporterCheck.ButtonPressed = false;
            _allowsTurnsCheck.ButtonPressed = false;
            _isSplitterCheck.ButtonPressed = false;
            _isMergerCheck.ButtonPressed = false;
            _isFilterCheck.ButtonPressed = false;
            _buildCostEdit.Text = "";
            UpdateAdvancedCount();
            UpdatePreviewMesh();
        }
        finally { _form.SuppressDirty = false; }
    }

    private void UpdateAdvancedCount()
    {
        int count = 0;
        if (!string.IsNullOrWhiteSpace(_customChannelEdit.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_headings.Text)) count++;
        if (!Mathf.IsEqualApprox((float)_routingCostSpin.Value, 1f)) count++;
        if ((int)_objectCountSpin.Value != 1) count++;
        if (_packedRateSpin.Value > 0) count++;
        if (_mixedRateSpin.Value > 0) count++;
        if (_outputRateSpin.Value > 0) count++;
        if ((int)_stackSizeSpin.Value > 1) count++;
        if ((int)_bufferCapacitySpin.Value > 0) count++;
        if ((int)_takeUnitsSpin.Value > 0) count++;
        if ((int)_filterRetentionSpin.Value > 0) count++;
        if (_isTeleporterCheck.ButtonPressed) count++;
        if (_isSplitterCheck.ButtonPressed) count++;
        if (_isMergerCheck.ButtonPressed) count++;
        if (_isFilterCheck.ButtonPressed) count++;
        if (_allowsTurnsCheck.ButtonPressed) count++;
        _layout?.SetAdvancedCount(count);
    }

    private void DeleteSelected()
    {
        if (_form.Id is { } id && _session.Catalog.TransportPieces.TryGetValue(id, out var piece))
            _confirmDeletion(piece.DisplayName, () => { if (_session.DeleteTransportPiece(id)) ClearForm(); });
    }

    private void LoadConnectionFields(TransportPieceDef? piece = null)
    {
        _commonDropSight = null;
        _commonOutputOffset = null;
        _beltEdits.Clear();
        _headings.Text = piece is null ? "" : string.Join("; ", piece.AllowedHeadings.Select(FaceName));
        var connections = _selection?.Connections ?? piece?.Connections;
        _beltInputs.Clear();
        _beltInputs.UnionWith(connections?.BeltInputs ?? []);
        _outputOffset.Text = "";
        _distribution.Select(connections is null ? 0 : connections.Distribution switch
        {
            OutputDistribution.FirstCompatible => 1,
            OutputDistribution.RoundRobin => 2,
            OutputDistribution.RoundRobinByFace => 3,
            _ => 1
        });
        _fixedLocalPriorityCheck.ButtonPressed = connections?.UseFixedLocalOutputPriority == true;
        _roundRobinSequenceEdit.Text = connections?.RoundRobinSequence is { Count: > 0 } rrSeq ? string.Join(",", rrSeq) : "";
        _roundRobinStartupEdit.Text = connections?.RoundRobinStartupSequence is { Count: > 0 } rrStart ? string.Join(",", rrStart) : "";
        _directBlocksExtendedCheck.ButtonPressed = connections?.DirectInputBlocksExtendedSight == true;
        _interferenceRulesEdit.Text = connections?.InputInterferenceRules is { Count: > 0 } ir
            ? string.Join("; ", ir.Select(r => $"{r.BlockedInputIndex} {FaceName(r.InputFace)} {r.MinDistinctSingleEntrySources}"))
            : "";
        _inputFaces.Text = connections is null ? "Todas" : string.Join("; ",
            (connections.AllExternalInputs ? new[] { "Todas" } : connections.InputFaces.Select(FaceName))
            .Concat((connections.InputPorts ?? []).Select(FormatPort)));
        _outputs.Text = connections is null ? "" : string.Join("\n", connections.Outputs.Select(FormatPort));
        _outputDropSight.LoadIntegerSelection(_selection?.DropHeights() ??
            connections?.Outputs.Select(port => port.MaxDropSightHeight ?? -1) ?? []);
        _distribution.EmitSignal(OptionButton.SignalName.ItemSelected, _distribution.Selected);
    }

    private void EditConnectionFace(GridCoord3D cell, Direction3D face, StudioToolMode mode)
    {
        try
        {
            var (cells, exit) = ReadFaceGeometry();
            var occupied = cells.ToHashSet();
            var port = new TransportPort(cell, face);
            if (!occupied.Contains(cell) || (mode == StudioToolMode.AddOutput && _selection is null && !port.IsExternalTo(occupied))) return;
            EnableExplicitConnections(cells, exit);
            var connections = ReadConnections();
            if (mode == StudioToolMode.ToggleBelt)
            {
                var inputKeys = connections.ResolveInputs(occupied).Select(e => (e.Cell, e.Face)).ToHashSet();
                if (!inputKeys.Contains((port.Cell, port.Face)))
                    throw new FormatException("Primeiro crie uma entrada nessa face.");
                if (_beltInputs.RemoveWhere(b => b.Cell == port.Cell && b.Face == port.Face) == 0)
                    _beltInputs.Add(port);
                _beltEdits.Add(port);
            }
            else if (mode == StudioToolMode.AddInput)
            {
                var entries = connections.ResolveInputs(occupied).ToHashSet();
                var match = entries.FirstOrDefault(e => e.Cell == port.Cell && e.Face == port.Face);
                if (match == default && !entries.Contains(port))
                {
                    entries.Add(port);
                }
                else
                {
                    entries.RemoveWhere(e => e.Cell == port.Cell && e.Face == port.Face);
                    _beltInputs.RemoveWhere(b => b.Cell == port.Cell && b.Face == port.Face);
                }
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
                    int entered = (int)_outputDropSight.Read();
                    outputs.Add(port with { MaxDropSightHeight = entered >= 0 ? entered : null });
                    _outputDropSight.Load(entered);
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
            if (text.Length == 0) _beltInputs.Clear();
            UpdatePreviewMesh();
        }
        catch (FormatException ex) { _reportError(ex.Message); }
    }

    private (List<GridCoord3D> Cells, GridCoord3D Exit) ReadFaceGeometry()
    {
        if (_isTeleporterCheck.ButtonPressed && _selection?.Connections is null)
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
                entries.Add(ParsePort(line, "Entrada") with { MaxDropSightHeight = null, ExitOffset = null });
            else
                faces.Add(ParseDirection(line));
        }
        var outputs = SplitPorts(_outputs.Text).Select(line => ParsePort(line, "Saída")).ToArray();
        var dist = _distribution.Selected switch
        {
            1 => OutputDistribution.FirstCompatible,
            2 => OutputDistribution.RoundRobin,
            3 => OutputDistribution.RoundRobinByFace,
            _ => OutputDistribution.FirstCompatible
        };
        var rrSeq = ParseIndexSequence(_roundRobinSequenceEdit?.Text, "Ciclo RoundRobin");
        var rrStart = ParseIndexSequence(_roundRobinStartupEdit?.Text, "Início RoundRobin");
        var interference = ParseInterferenceRules(_interferenceRulesEdit?.Text);
        return new TransportConnections(all ? [] : faces, outputs,
            dist,
            entries.Count == 0 ? null : entries, AllExternalInputs: all,
            UseFixedLocalOutputPriority: _fixedLocalPriorityCheck?.ButtonPressed == true,
            RoundRobinSequence: rrSeq,
            RoundRobinStartupSequence: rrStart,
            InputInterferenceRules: interference,
            DirectInputBlocksExtendedSight: _directBlocksExtendedCheck?.ButtonPressed == true);
    }

    private static string[] SplitPorts(string text) =>
        text.Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private bool ApplyToOutputs(Func<TransportPort, TransportPort> update)
    {
        try
        {
            var outputs = SplitPorts(_outputs.Text).Select(line => ParsePort(line, "Saída")).ToArray();
            if (outputs.Length == 0)
            {
                _reportError("Cadastre ao menos uma saída.");
                return false;
            }
            _outputs.Text = string.Join("\n", outputs.Select(update).Select(FormatPort));
            UpdatePreviewMesh();
            _reportError($"Configuração aplicada a {outputs.Length} saída(s).");
            return true;
        }
        catch (FormatException ex) { _reportError(ex.Message); return false; }
    }

    private static TransportPort ParsePort(string line, string kind)
    {
        int? maxDropSight = null;
        int? maxHorizSight = null;
        int? maxVertSight = null;
        bool bypassBelt = false;
        int dropReceiveBonus = 0;
        GridCoord3D? offset = null;
        var parts = line.Split('|', StringSplitOptions.TrimEntries);
        string mainPart = parts[0];
        foreach (var extra in parts.Skip(1))
        {
            if (extra.StartsWith("deslocar ", StringComparison.OrdinalIgnoreCase))
            {
                if (kind != "Saída" || !TransportShape.TryCoordinate(extra[9..], out var shift))
                    throw new FormatException("Use | deslocar X,Y,Z somente nas saídas.");
                offset = shift == GridCoord3D.Zero ? null : shift;
                continue;
            }
            if (extra.StartsWith("alcance", StringComparison.OrdinalIgnoreCase))
            {
                string reachText = extra[7..].Replace("=", "").Trim();
                if (!int.TryParse(reachText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int reach) || reach < 1)
                    throw new FormatException($"{kind} inválida em '{line}'. Use '| alcance N' com N >= 1.");
                maxHorizSight = reach == 1 ? null : reach;
                continue;
            }
            if (extra.StartsWith("vertical", StringComparison.OrdinalIgnoreCase))
            {
                string vertText = extra[8..].Replace("=", "").Trim();
                if (!int.TryParse(vertText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int vert) || vert < 1)
                    throw new FormatException($"{kind} inválida em '{line}'. Use '| vertical N' com N >= 1.");
                maxVertSight = vert == 1 ? null : vert;
                continue;
            }
            if (string.Equals(extra, "sem-esteira", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extra, "sem esteira", StringComparison.OrdinalIgnoreCase))
            {
                bypassBelt = true;
                continue;
            }
            if (extra.StartsWith("bônus", StringComparison.OrdinalIgnoreCase) || extra.StartsWith("bonus", StringComparison.OrdinalIgnoreCase))
            {
                string bonusText = extra[5..].Replace("=", "").Trim();
                if (!int.TryParse(bonusText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int bonus) || bonus < 0)
                    throw new FormatException($"{kind} inválida em '{line}'. Use '| bônus N' com N >= 0.");
                dropReceiveBonus = bonus;
                continue;
            }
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
        return new TransportPort(cell, ParseDirection(mainPart[(separator + 1)..]), maxDropSight, offset, maxHorizSight, dropReceiveBonus, maxVertSight, bypassBelt);
    }

    private static string FormatPort(TransportPort port) =>
        $"{port.Cell.X},{port.Cell.Y},{port.Cell.Z} {FaceName(port.Face)}" +
        (port.MaxDropSightHeight is { } sight ? $" | visão {sight}" : "") +
        (port.ExitOffset is { } shift ? $" | deslocar {shift.X},{shift.Y},{shift.Z}" : "") +
        (port.MaxHorizontalSight is { } reach && reach > 1 ? $" | alcance {reach}" : "") +
        (port.MaxVerticalSight is { } vert && vert > 1 ? $" | vertical {vert}" : "") +
        (port.DropReceiveBonus > 0 ? $" | bônus {port.DropReceiveBonus}" : "") +
        (port.BypassBeltInputRequirement ? " | sem-esteira" : "");

    private static int[]? ParseIndexSequence(string? text, string label)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var tokens = text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = new int[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!int.TryParse(tokens[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx) || idx < 0)
                throw new FormatException($"{label} inválido em '{tokens[i]}'. Use índices inteiros separados por vírgula (ex.: 0,1,0,1,2,3).");
            values[i] = idx;
        }
        return values.Length == 0 ? null : values;
    }

    private static InputInterferenceRule[]? ParseInterferenceRules(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var entries = text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rules = new List<InputInterferenceRule>(entries.Length);
        foreach (var entry in entries)
        {
            var parts = entry.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 3 ||
                !int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int blockedIdx) ||
                blockedIdx < 0 ||
                !int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int minSources) ||
                minSources < 1)
                throw new FormatException($"Regra de bloqueio inválida em '{entry}'. Use 'índice Face mín_fontes' (ex.: 0 Baixo 3).");
            rules.Add(new InputInterferenceRule(blockedIdx, ParseDirection(parts[1]), minSources));
        }
        return rules.Count == 0 ? null : rules.ToArray();
    }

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
