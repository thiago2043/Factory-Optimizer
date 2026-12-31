using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Aba dedicada a Física, Limites, Canais Customizados, Regiões da Plot (até 1000x256x1000),
/// Múltiplas SellZones/Âncoras (Fixa, Auto-Posição com Tamanho Fixo ou Auto-Posição com Tamanho Variável) e Plataformas 3D.
/// </summary>
public sealed partial class PlotAndPhysicsTab
{
    private readonly FactorySession _session;
    private readonly Action<string> _reportError;
    private readonly Func<IReadOnlyList<SavedTerrain>>? _getSavedTerrains;
    private readonly Action<string, bool>? _onSaveTerrain;
    private readonly Action<string>? _onApplyTerrain;
    private readonly Action<string>? _onDeleteTerrain;

    private SpinBox _gravitySpin = null!;
    private SpinBox _launchSpeedSpin = null!;
    private SpinBox _launchAngleSpin = null!;
    private SpinBox _maxBallisticDropSpin = null!;
    private CheckBox _ballisticEnabledCheck = null!;
    private CheckBox _freefallCheck = null!;
    private CheckBox _directCouplingCheck = null!;
    private CheckBox _requireSupportCheck = null!;
    private SpinBox _objectCapSpin = null!;
    private SpinBox _itemCapSpin = null!;
    private SpinBox _beltSpeedSpin = null!;
    private CheckBox _sushiBeltsCheck = null!;
    private CheckBox _backboardCheck = null!;

    private ItemList _channelsList = null!;
    private LineEdit _chIdEdit = null!;
    private LineEdit _chNameEdit = null!;
    private LineEdit _chColorEdit = null!;
    private CheckBox _chGravityCheck = null!;
    private CheckBox _chWirelessCheck = null!;

    private ItemList _regionsList = null!;
    private SpinBox _regMinX = null!;
    private SpinBox _regMinY = null!;
    private SpinBox _regMinZ = null!;
    private SpinBox _regSizeX = null!;
    private SpinBox _regSizeY = null!;
    private SpinBox _regSizeZ = null!;
    private ItemList _blockedList = null!;
    private ItemList _savedTerrainsList = null!;
    private LineEdit _terrainNameEdit = null!;
    private CheckBox _terrainIncludeAnchorsCheck = null!;
    private int _selectedRegionIndex = -1;
    private int _selectedBlockedIndex = -1;

    private ItemList _anchorsList = null!;
    private LineEdit _ancNameEdit = null!;
    private LineEdit _ancTagsEdit = null!;
    private OptionButton _ancKindOpt = null!;
    private OptionButton _ancPlacementModeOpt = null!;
    private SpinBox _ancX = null!;
    private SpinBox _ancY = null!;
    private SpinBox _ancZ = null!;
    private SpinBox _ancSX = null!;
    private SpinBox _ancSY = null!;
    private SpinBox _ancSZ = null!;
    private VBoxContainer _ancVarSizeBox = null!;
    private SpinBox _ancMinSX = null!;
    private SpinBox _ancMinSY = null!;
    private SpinBox _ancMinSZ = null!;
    private SpinBox _ancMaxSX = null!;
    private SpinBox _ancMaxSY = null!;
    private SpinBox _ancMaxSZ = null!;
    private OptionButton _ancPortFaceOpt = null!;
    private OptionButton _ancChannelOpt = null!;
    private CheckBox _ancAirCatchCheck = null!;
    private CheckBox _ancEdgePortsCheck = null!;
    private CheckBox _ancManualPorts = null!;
    private FoldableContainer _anchorFaceTools = null!;
    private MachinePreviewStudio _anchorStudio = null!;
    private Label _anchorFaceCount = null!;
    private readonly List<PortDef> _anchorDraftPorts = [];
    private readonly Dictionary<SpinBox, FormNumber> _numbers = new();
    private IReadOnlyList<GridCoord3D> _anchorPreviewCells = [];
    private GridCoord3D _anchorPreviewSize;
    private FixedAnchor? _loadedAnchor;
    private string? _selectedAnchorId;
    private LineEdit _anchorPriceEdit = null!;

    private ItemList _platformsList = null!;
    private SpinBox _platY = null!;
    private SpinBox _platX = null!;
    private SpinBox _platZ = null!;
    private SpinBox _platSX = null!;
    private SpinBox _platSZ = null!;

    public PlotAndPhysicsTab(
        FactorySession session,
        Action<string> reportError,
        Func<IReadOnlyList<SavedTerrain>>? getSavedTerrains = null,
        Action<string, bool>? onSaveTerrain = null,
        Action<string>? onApplyTerrain = null,
        Action<string>? onDeleteTerrain = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        _getSavedTerrains = getSavedTerrains;
        _onSaveTerrain = onSaveTerrain;
        _onApplyTerrain = onApplyTerrain;
        _onDeleteTerrain = onDeleteTerrain;
    }

    public Control BuildTab()
    {
        var (scroll, box) = CatalogEditorTabs.CreateScrollTab("TabPlotFisica");

        // 1. Física Calibrável e Limites
        box.AddChild(MakeTitle("1. FÍSICA & LIMITES DO JOGO"));
        var physGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        physGrid.AddThemeConstantOverride("h_separation", 4);
        _gravitySpin = MakeSpinBox(0.01, 100, 0.01, 9.81, "g:", "Gravidade em células por segundo ao quadrado.");
        _launchSpeedSpin = MakeSpinBox(0.01, 50, 0.01, 4.4, "v0:", "Velocidade de lançamento ao sair da esteira elevada (células/s).");
        _launchAngleSpin = MakeSpinBox(-45, 75, 0.01, 0, "ang:", "Ângulo de saída em graus (0° = esteira plana).");
        physGrid.AddChild(_gravitySpin);
        physGrid.AddChild(_launchSpeedSpin);
        physGrid.AddChild(_launchAngleSpin);
        box.AddChild(physGrid);
        _maxBallisticDropSpin = MakeSpinBox(1, 256, 1, 10, "", "Diferença máxima de altura que a busca considera para um arco.");
        box.AddChild(new Label { Text = "Alcance vertical dos arcos em células", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        box.AddChild(_maxBallisticDropSpin);

        var physFlags = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _freefallCheck = new CheckBox { Text = "Permitir queda de itens", TooltipText = "Disponível na grade 3D para canais que aceitam gravidade." };
        _directCouplingCheck = new CheckBox { Text = "Conectar portas encostadas", TooltipText = "Permite transferência direta entre duas portas alinhadas." };
        _ballisticEnabledCheck = new CheckBox
        {
            Text = "Arcos Balísticos",
            TooltipText = "Permite que o roteador lance itens em parábola por cima de obstáculos quando há queda livre.",
            ButtonPressed = true,
            FocusMode = Control.FocusModeEnum.None
        };
        _requireSupportCheck = new CheckBox
        {
            Text = "Exigir Suporte 3D",
            TooltipText = "Impede máquinas flutuantes acima de Y=0: exige outra máquina ou uma Plataforma 3D embaixo.",
            ButtonPressed = false,
            FocusMode = Control.FocusModeEnum.None
        };
        physFlags.AddChild(_freefallCheck);
        physFlags.AddChild(_ballisticEnabledCheck);
        physFlags.AddChild(_directCouplingCheck);
        physFlags.AddChild(_requireSupportCheck);
        box.AddChild(physFlags);

        var capsGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        capsGrid.AddThemeConstantOverride("h_separation", 4);
        _objectCapSpin = MakeSpinBox(0, 100000, 1, 0, "ObjCap:", "Limite máximo de objetos na plot (0 = sem limite).");
        _itemCapSpin = MakeSpinBox(0, 100000, 1, 0, "ItmCap:", "Limite máximo de itens físicos simultâneos nas esteiras (0 = sem limite).");
        _beltSpeedSpin = MakeSpinBox(0.5, 100, 0.5, 4.0, "vEst:", "Velocidade da esteira em células/s usada para estimar itens em trânsito.");
        capsGrid.AddChild(_objectCapSpin);
        capsGrid.AddChild(_itemCapSpin);
        capsGrid.AddChild(_beltSpeedSpin);
        box.AddChild(capsGrid);

        var flowFlags = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _sushiBeltsCheck = new CheckBox
        {
            Text = "Esteiras mistas",
            TooltipText = "Permite misturar itens diferentes na mesma esteira até o limite de vazão.",
            FocusMode = Control.FocusModeEnum.None
        };
        _backboardCheck = new CheckBox
        {
            Text = "Queda vertical",
            TooltipText = "Permite usar uma peça cadastrada de queda vertical, como um anteparo ou uma passagem por gravidade.",
            ButtonPressed = true,
            FocusMode = Control.FocusModeEnum.None
        };
        flowFlags.AddChild(_sushiBeltsCheck);
        flowFlags.AddChild(_backboardCheck);
        box.AddChild(flowFlags);

        box.AddChild(MakeBtn("Aplicar Física & Limites", ApplyPhysicsFromForm, "Aplica os parâmetros de física, caps e regras ao projeto ativo."));

        // 2. Canais Customizados
        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("2. CANAIS DE FLUXO (PADRÃO + CUSTOM)"));
        _channelsList = MakeItemList(76, "Canais disponíveis no projeto. Clique para editar.");
        _channelsList.ItemSelected += OnChannelSelected;
        box.AddChild(_channelsList);

        var chRow1 = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        chRow1.AddThemeConstantOverride("h_separation", 4);
        _chIdEdit = MakeLineEdit("ID (ex: torque, heat)", "Identificador curto do canal customizado (sem espaços).");
        _chNameEdit = MakeLineEdit("Nome (ex: Torque)", "Nome amigável exibido na interface.");
        chRow1.AddChild(_chIdEdit);
        chRow1.AddChild(_chNameEdit);
        box.AddChild(chRow1);

        _chColorEdit = MakeLineEdit("Cor Hex (ex: #FF5522)", "Cor hexadecimal usada nas portas e rotas deste canal no 3D.");
        _chColorEdit.Text = "#FF6B35";
        box.AddChild(_chColorEdit);

        var chFlags = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _chGravityCheck = new CheckBox { Text = "Aceita Gravidade", TooltipText = "Permite queda livre/balística neste canal.", FocusMode = Control.FocusModeEnum.None };
        _chWirelessCheck = new CheckBox { Text = "Marcar como sem fio", TooltipText = "Etiqueta salva no catálogo. O roteador ainda usa peças para este canal." };
        chFlags.AddChild(_chGravityCheck);
        chFlags.AddChild(_chWirelessCheck);
        box.AddChild(chFlags);

        var chBtns = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        chBtns.AddThemeConstantOverride("h_separation", 4);
        chBtns.AddChild(MakeBtn("Salvar Canal", SaveChannelFromForm, "Registra ou atualiza este canal no projeto."));
        chBtns.AddChild(MakeBtn("Excluir Canal", DeleteSelectedChannel, "Remove o canal customizado selecionado."));
        box.AddChild(chBtns);

        // 3. Regiões da Plot Composta
        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("3. TAMANHO & REGIÕES DA PLOT (ATÉ 1000×256×1000)"));
        _regionsList = MakeItemList(68, "Clique em uma região (ex.: Permitida #1) para editar posição e tamanho abaixo.");
        BindTerrainSelection(_regionsList, index =>
        {
            _blockedList.DeselectAll();
            _selectedBlockedIndex = -1;
            _selectedRegionIndex = index;
            OnRegionSelected(index);
        });
        box.AddChild(_regionsList);

        var minGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        minGrid.AddThemeConstantOverride("h_separation", 4);
        _regMinX = MakeSpinBox(0, 1000, 1, 0, "X:", "Coordenada inicial X da região/bloqueio.");
        _regMinY = MakeSpinBox(0, 255, 1, 0, "Y:", "Altura inicial Y da região/bloqueio.");
        _regMinZ = MakeSpinBox(0, 1000, 1, 0, "Z:", "Coordenada inicial Z da região/bloqueio.");
        minGrid.AddChild(_regMinX); minGrid.AddChild(_regMinY); minGrid.AddChild(_regMinZ);
        box.AddChild(minGrid);

        var szGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        szGrid.AddThemeConstantOverride("h_separation", 4);
        _regSizeX = MakeSpinBox(1, 1000, 1, 16, "sX:", "Largura X da região/bloqueio (até 1000 células).");
        _regSizeY = MakeSpinBox(1, 256, 1, 8, "sY:", "Altura máxima Y da região/bloqueio (até 256 andares).");
        _regSizeZ = MakeSpinBox(1, 1000, 1, 12, "sZ:", "Profundidade Z da região/bloqueio (até 1000 células).");
        szGrid.AddChild(_regSizeX); szGrid.AddChild(_regSizeY); szGrid.AddChild(_regSizeZ);
        box.AddChild(szGrid);

        var regBtns1 = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        regBtns1.AddThemeConstantOverride("h_separation", 4);
        regBtns1.AddChild(MakeBtn("Atualizar regiões", UpdateSelectedRegionFromForm, "Aplica o deslocamento e as dimensões editadas às regiões ou aos bloqueios selecionados."));
        regBtns1.AddChild(MakeBtn("+ Nova Reg.", () => _session.AddAllowedRegion(ReadRegionBox()), "Soma um novo retângulo à plot (plots em L ou expansões)."));
        regBtns1.AddChild(MakeBtn("- Rem. Reg.", RemoveSelectedAllowedRegion, "Remove a região permitida selecionada."));
        box.AddChild(regBtns1);

        var regBtns2 = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        regBtns2.AddThemeConstantOverride("h_separation", 4);
        regBtns2.AddChild(MakeBtn("+ Bloquear", () => _session.AddBlockedRegion(ReadRegionBox()), "Cria uma zona proibida/obstáculo em vermelho translúcido no 3D."));
        regBtns2.AddChild(MakeBtn("- Rem. Bloq.", RemoveSelectedBlockedRegion, "Remove a zona bloqueada selecionada."));
        regBtns2.AddChild(MakeBtn("Limpar Bloq.", () => { _session.ClearBlockedRegions(); _selectedBlockedIndex = -1; }, "Remove todas as zonas bloqueadas da plot."));
        box.AddChild(regBtns2);

        _blockedList = MakeItemList(56, "Clique em uma zona bloqueada para selecionar e remover.");
        BindTerrainSelection(_blockedList, index =>
        {
            _regionsList.DeselectAll();
            _selectedRegionIndex = -1;
            OnBlockedRegionSelected(index);
        });
        box.AddChild(_blockedList);

        // 3B. Terrenos Salvos (Reutilizáveis)
        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("3B. TERRENOS SALVOS (REUTILIZÁVEIS)"));
        _savedTerrainsList = MakeItemList(72, "Terrenos salvos neste projeto e na biblioteca local. Selecione para aplicar ou excluir.");
        _savedTerrainsList.ItemSelected += OnSavedTerrainSelected;
        box.AddChild(_savedTerrainsList);

        _terrainNameEdit = MakeLineEdit("Nome do terreno (ex.: Plot L 3 blocos)", "Nome usado para salvar e reutilizar esta configuração de terreno.");
        box.AddChild(_terrainNameEdit);

        _terrainIncludeAnchorsCheck = new CheckBox
        {
            Text = "Incluir âncoras/SellZones no terreno",
            TooltipText = "Quando marcado, salva e restaura âncoras manuais e modelos automáticos junto com o terreno.",
            FocusMode = Control.FocusModeEnum.None
        };
        box.AddChild(_terrainIncludeAnchorsCheck);

        var terrainBtns = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        terrainBtns.AddThemeConstantOverride("h_separation", 4);
        terrainBtns.AddChild(MakeBtn("Salvar atual", SaveCurrentTerrainFromForm, "Salva as regiões, bloqueios e plataformas atuais para reutilizar em outros layouts."));
        terrainBtns.AddChild(MakeBtn("Aplicar", ApplySelectedTerrainFromForm, "Aplica o terreno selecionado à plot atual."));
        terrainBtns.AddChild(MakeBtn("Excluir", DeleteSelectedTerrainFromForm, "Remove o terreno selecionado da biblioteca e do projeto."));
        box.AddChild(terrainBtns);

        // 4. Múltiplas SellZones / Âncoras (Fixa, Auto-Posição Fixo ou Auto-Posição Variável)
        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("4. SELL ZONES & ÂNCORAS (FIXA OU AUTO-OTIMIZADA)"));
        _anchorsList = MakeItemList(78, "Clique em qualquer SellZone/Âncora para editar abaixo ou no 3D.\nBadges: [Fixa], [Auto-Pos] ou [Auto-Var].");
        BindTerrainSelection(_anchorsList, index =>
        {
            if (index >= 0) OnAnchorSelected(index);
            else { _selectedAnchorId = null; _session.SelectEntity(null); }
        });
        box.AddChild(_anchorsList);

        var ancTop = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ancTop.AddThemeConstantOverride("h_separation", 4);
        _ancNameEdit = MakeLineEdit("Nome (ex: Sell Zone 2)", "Nome exibido sobre a SellZone/Âncora no 3D.");
        _ancKindOpt = MakeEnumOption<FixedAnchorKind>("SellZone = recebe produtos finais | InputSource = fornece matéria-prima | Obstacle = pilar sólido.");
        CatalogEditorTabs.DescribeOptions(_ancKindOpt, "Recebe produtos pelas portas cadastradas para venda.",
            "Fornece insumos ao layout pelas portas de saída.", "Ocupa espaço no terreno como uma barreira física.");
        ancTop.AddChild(_ancNameEdit);
        ancTop.AddChild(_ancKindOpt);
        box.AddChild(ancTop);
        _ancTagsEdit = MakeLineEdit("Tags da âncora (ex.: @venda)", "Use vírgulas para separar as tags usadas nas regras da fábrica.");
        box.AddChild(_ancTagsEdit);

        _ancPlacementModeOpt = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            FitToLongestItem = false,
            TooltipText = "Define como o otimizador trata esta SellZone/Âncora:\n• Fixa: fica parada onde você colocar.\n• Auto-Pos (Tam. Fixo): o otimizador acha o melhor local e rotação mantendo sX×sY×sZ.\n• Auto-Pos + Tam. Variável: o otimizador escolhe o melhor tamanho entre Mín e Máx + melhor local."
        };
        _ancPlacementModeOpt.AddItem("Posição Fixa (Manual)");
        _ancPlacementModeOpt.AddItem("Otimizador Posiciona (Tam. Fixo)");
        _ancPlacementModeOpt.AddItem("Otimizador Posiciona + Tam. Variável");
        CatalogEditorTabs.DescribeOptions(_ancPlacementModeOpt,
            "Usa a posição, o tamanho e a orientação definidos no cadastro.",
            "Permite ao otimizador buscar posição e orientação dentro da área, com o tamanho cadastrado.",
            "Permite ao otimizador buscar posição, orientação e dimensões dentro dos limites definidos.");
        _ancPlacementModeOpt.ItemSelected += idx => UpdateVariableSizeVisibility((int)idx);
        box.AddChild(_ancPlacementModeOpt);

        var ancPos = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ancPos.AddThemeConstantOverride("h_separation", 4);
        _ancX = MakeSpinBox(0, 1000, 1, 1, "X:", "Posição X atual (ou inicial no modo automático).");
        _ancY = MakeSpinBox(0, 255, 1, 0, "Y:", "Andar Y atual (ou inicial no modo automático).");
        _ancZ = MakeSpinBox(0, 1000, 1, 10, "Z:", "Posição Z atual (ou inicial no modo automático).");
        ancPos.AddChild(_ancX); ancPos.AddChild(_ancY); ancPos.AddChild(_ancZ);
        box.AddChild(ancPos);

        var ancSz = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ancSz.AddThemeConstantOverride("h_separation", 4);
        _ancSX = MakeSpinBox(1, 200, 1, 4, "sX:", "Largura X atual da SellZone/Âncora (no modo variável, mostra o último tamanho escolhido).");
        _ancSY = MakeSpinBox(1, 64, 1, 1, "sY:", "Altura Y atual da SellZone/Âncora.");
        _ancSZ = MakeSpinBox(1, 200, 1, 2, "sZ:", "Profundidade Z atual da SellZone/Âncora.");
        ancSz.AddChild(_ancSX); ancSz.AddChild(_ancSY); ancSz.AddChild(_ancSZ);
        box.AddChild(ancSz);

        // Campos de tamanho Mínimo e Máximo (visíveis no modo Tamanho Variável)
        _ancVarSizeBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Visible = false };
        _ancVarSizeBox.AddThemeConstantOverride("separation", 4);
        box.AddChild(_ancVarSizeBox);

        var varMinGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        varMinGrid.AddThemeConstantOverride("h_separation", 4);
        _ancMinSX = MakeSpinBox(1, 200, 1, 1, "minX:", "Largura MÍNIMA permitida para o otimizador redimensionar a SellZone.");
        _ancMinSY = MakeSpinBox(1, 64, 1, 1, "minY:", "Altura MÍNIMA permitida.");
        _ancMinSZ = MakeSpinBox(1, 200, 1, 1, "minZ:", "Profundidade MÍNIMA permitida.");
        varMinGrid.AddChild(_ancMinSX); varMinGrid.AddChild(_ancMinSY); varMinGrid.AddChild(_ancMinSZ);
        _ancVarSizeBox.AddChild(varMinGrid);

        var varMaxGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        varMaxGrid.AddThemeConstantOverride("h_separation", 4);
        _ancMaxSX = MakeSpinBox(1, 200, 1, 6, "maxX:", "Largura MÁXIMA permitida para o otimizador expandir a SellZone (ex.: 6 = até 6 entradas).");
        _ancMaxSY = MakeSpinBox(1, 64, 1, 1, "maxY:", "Altura MÁXIMA permitida.");
        _ancMaxSZ = MakeSpinBox(1, 200, 1, 2, "maxZ:", "Profundidade MÁXIMA permitida.");
        varMaxGrid.AddChild(_ancMaxSX); varMaxGrid.AddChild(_ancMaxSY); varMaxGrid.AddChild(_ancMaxSZ);
        _ancVarSizeBox.AddChild(varMaxGrid);

        var ancPortRow = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ancPortRow.AddThemeConstantOverride("h_separation", 4);
        _ancPortFaceOpt = MakeEnumOption<Direction3D>("Face base onde as portas da SellZone ficam voltadas (o otimizador gira em 4 direções no modo Auto).");
        CatalogEditorTabs.DescribeOptions(_ancPortFaceOpt, "Posiciona as portas geradas na face norte.",
            "Posiciona as portas geradas na face leste.", "Posiciona as portas geradas na face sul.",
            "Posiciona as portas geradas na face oeste.", "Posiciona as portas geradas na face superior.",
            "Posiciona as portas geradas na face inferior.");
        _ancAirCatchCheck = new CheckBox { Text = "Captura no ar", TooltipText = "Permite que esta zona de venda capture itens em queda." };
        _ancEdgePortsCheck = new CheckBox { Text = "Portas borda", TooltipText = "Gera portas automaticamente em TODA a largura da face escolhida (recomendado para Tam. Variável).", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        box.AddChild(_ancPortFaceOpt);
        _ancChannelOpt = new OptionButton { TooltipText = "Canal das portas da âncora." };
        box.AddChild(_ancChannelOpt);
        ancPortRow.AddChild(_ancAirCatchCheck);
        ancPortRow.AddChild(_ancEdgePortsCheck);
        box.AddChild(ancPortRow);
        _ancManualPorts = new CheckBox { Text = "Escolher faces de entrada", Name = "ChooseSellZoneFaces",
            TooltipText = "Permite marcar na prévia as faces da Sell Zone que recebem itens. Desmarque para usar as portas geradas automaticamente." };
        box.AddChild(_ancManualPorts);
        _anchorFaceTools = new FoldableContainer { Name = "SellZoneFaceTools", Title = "Entradas em 3D", Folded = true };
        var anchorFaceContent = new VBoxContainer();
        _anchorFaceTools.AddChild(anchorFaceContent);
        _anchorStudio = new MachinePreviewStudio { Name = "SellZoneFaceStudio", Purpose = StudioPurpose.SellZone };
        _anchorStudio.FaceClicked += (cell, face, _) => ToggleAnchorPort(new TransportPort(cell, face));
        _anchorFaceCount = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        anchorFaceContent.AddChild(_anchorStudio);
        anchorFaceContent.AddChild(_anchorFaceCount);
        anchorFaceContent.AddChild(MakeBtn("Limpar entradas", () =>
        {
            _anchorDraftPorts.Clear();
            RefreshAnchorPreview();
        }, "Desmarca as faces na prévia. Use Atualizar para gravar."));
        box.AddChild(_anchorFaceTools);
        _ancManualPorts.Toggled += on =>
        {
            if (on) _anchorFaceTools.Folded = false;
            UpdateAnchorPortControls();
        };
        _anchorFaceTools.FoldingChanged += _ => RefreshAnchorPreview();
        _ancKindOpt.ItemSelected += _ => UpdateAnchorPortControls();
        _ancPlacementModeOpt.ItemSelected += _ => RefreshAnchorPreview();
        foreach (var spin in new[] { _ancSX, _ancSY, _ancSZ, _ancMinSX, _ancMinSY, _ancMinSZ, _ancMaxSX, _ancMaxSY, _ancMaxSZ })
            spin.ValueChanged += _ => RefreshAnchorPreview();
        UpdateAnchorPortControls();

        var ancBtns = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ancBtns.AddThemeConstantOverride("h_separation", 4);
        _anchorPriceEdit = MakeLineEdit(
            "Preço da âncora (ex.: 0, 1.5K, 3M, 2e6)",
            "Custo de compra desta zona ou fonte (0 ou vazio = estrutura existente/grátis).\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nExemplos: 0 | 500 | 1.5K | 3M | 2.5e9 | 4Qa");
        box.AddChild(_anchorPriceEdit);
        ancBtns.AddChild(MakeBtn("+ Nova", CreateNewAnchorFromForm, "Cria uma NOVA SellZone/Âncora sem substituir as existentes (permite múltiplas SellZones)."));
        ancBtns.AddChild(MakeBtn("Atualizar", UpdateSelectedAnchorFromForm, "Aplica modo (Fixa/Auto), limites Mín/Máx, tamanho e posição na âncora selecionada."));
        ancBtns.AddChild(MakeBtn("- Remover", DeleteSelectedAnchor, "Remove a SellZone/Âncora selecionada."));
        box.AddChild(ancBtns);

        var ancMoveGrid = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ancMoveGrid.AddThemeConstantOverride("h_separation", 4);
        ancMoveGrid.AddThemeConstantOverride("v_separation", 3);
        ancMoveGrid.AddChild(MakeBtn("← X-", () => MoveSelectedAnchor(new GridCoord3D(-1, 0, 0)), "Move a SellZone/Âncora selecionada 1 célula para Oeste."));
        ancMoveGrid.AddChild(MakeBtn("→ X+", () => MoveSelectedAnchor(new GridCoord3D(1, 0, 0)), "Move a SellZone/Âncora selecionada 1 célula para Leste."));
        ancMoveGrid.AddChild(MakeBtn("↑ Z-", () => MoveSelectedAnchor(new GridCoord3D(0, 0, -1)), "Move a SellZone/Âncora selecionada 1 célula para Norte."));
        ancMoveGrid.AddChild(MakeBtn("↓ Z+", () => MoveSelectedAnchor(new GridCoord3D(0, 0, 1)), "Move a SellZone/Âncora selecionada 1 célula para Sul."));
        ancMoveGrid.AddChild(MakeBtn("▲ Y+", () => MoveSelectedAnchor(new GridCoord3D(0, 1, 0)), "Sobe a SellZone/Âncora selecionada 1 andar."));
        ancMoveGrid.AddChild(MakeBtn("▼ Y-", () => MoveSelectedAnchor(new GridCoord3D(0, -1, 0)), "Desce a SellZone/Âncora selecionada 1 andar."));
        ancMoveGrid.AddChild(MakeBtn("↻ Girar", RotateSelectedAnchor, "Gira a SellZone/Âncora selecionada em 90°."));
        ancMoveGrid.AddChild(MakeBtn("🔄 Rotas", () => _session.ReRouteActiveLayout(), "Recalcula as esteiras conectando às posições atuais das SellZones."));
        box.AddChild(ancMoveGrid);

        // 5. Plataformas Estruturais 3D
        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("5. PLATAFORMAS 3D (SUPORTE MULTI-ANDAR)"));
        _platformsList = MakeItemList(64, "Pisos elevados que sustentam máquinas em andares superiores deixando o andar de baixo livre.");
        BindTerrainSelection(_platformsList, LoadPlatformSelection);
        box.AddChild(_platformsList);

        var platRow1 = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        platRow1.AddThemeConstantOverride("h_separation", 4);
        _platY = MakeSpinBox(1, 255, 1, 2, "AndarY:", "Andar Y onde o piso elevado fica.");
        _platX = MakeSpinBox(0, 1000, 1, 2, "X:", "Posição inicial X da plataforma.");
        _platZ = MakeSpinBox(0, 1000, 1, 1, "Z:", "Posição inicial Z da plataforma.");
        platRow1.AddChild(_platY); platRow1.AddChild(_platX); platRow1.AddChild(_platZ);
        box.AddChild(platRow1);

        var platRow2 = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        platRow2.AddThemeConstantOverride("h_separation", 4);
        _platSX = MakeSpinBox(1, 1000, 1, 8, "sX:", "Largura X da plataforma elevada.");
        _platSZ = MakeSpinBox(1, 1000, 1, 6, "sZ:", "Profundidade Z da plataforma elevada.");
        platRow2.AddChild(_platSX); platRow2.AddChild(_platSZ);
        box.AddChild(platRow2);

        var platBtns = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        platBtns.AddThemeConstantOverride("h_separation", 4);
        _platformSave = MakeBtn("+ Add Plataforma", AddPlatformFromForm, "Cria um piso ou aplica os campos alterados aos pisos selecionados.");
        platBtns.AddChild(_platformSave);
        platBtns.AddChild(MakeBtn("- Rem. Plataforma", DeleteSelectedPlatform, "Remove a plataforma selecionada."));
        box.AddChild(platBtns);

        return scroll;
    }

    private void UpdateVariableSizeVisibility(int modeIndex)
    {
        if (_ancVarSizeBox is not null)
            _ancVarSizeBox.Visible = modeIndex == (int)AnchorPlacementMode.AutoPlaceVariableSize;
    }

    public void RefreshFromSession()
    {
        if (_channelsList is null) return;

        _numbers[_gravitySpin].Load(_session.Ruleset.Gravity > 0 ? _session.Ruleset.Gravity : 9.81);
        _numbers[_maxBallisticDropSpin].Load(_session.Physics.MaxBallisticDropCells);
        _numbers[_launchSpeedSpin].Load(_session.Physics.BallisticLaunchSpeed);
        _numbers[_launchAngleSpin].Load(_session.Physics.BallisticLaunchAngleDegrees);
        _ballisticEnabledCheck.SetPressedNoSignal(_session.Physics.EnableBallisticArcs);
        _requireSupportCheck.SetPressedNoSignal(_session.Ruleset is Voxel3DRuleset { RequireGroundOrSupport: true });
        _freefallCheck.SetPressedNoSignal(_session.Ruleset.SupportsFreefall);
        _freefallCheck.Disabled = !_session.Ruleset.Is3D;
        _directCouplingCheck.SetPressedNoSignal(_session.Physics.AllowDirectCoupling);
        _numbers[_objectCapSpin].Load(_session.Physics.MaxTotalObjects ?? 0);
        _numbers[_itemCapSpin].Load(_session.Physics.MaxDroppedItems ?? 0);
        _numbers[_beltSpeedSpin].Load(_session.Physics.BeltSpeedCellsPerSecond);
        _sushiBeltsCheck.SetPressedNoSignal(_session.Physics.AllowMixedItemsOnLine);
        _backboardCheck.SetPressedNoSignal(_session.Physics.AllowBackboardFreefall);

        string anchorChannel = _ancChannelOpt.Selected >= 0 ? _ancChannelOpt.GetItemMetadata(_ancChannelOpt.Selected).AsString() : "solid";
        _ancChannelOpt.Clear();
        _channelsList.Clear();
        foreach (var ch in _session.Catalog.Channels.Values.OrderBy(c => c.IsBuiltIn ? 0 : 1).ThenBy(c => c.Id))
        {
            string flags = (ch.SupportsGravity ? " [Grav]" : "") + (ch.IsWireless ? " [Wire]" : "");
            int idx = _channelsList.AddItem($"{ch.DisplayName} ({ch.Id}) · {ch.ColorHex}{flags}");
            _channelsList.SetItemMetadata(idx, ch.Id);
            int option = _ancChannelOpt.ItemCount;
            _ancChannelOpt.AddItem(ch.DisplayName);
            _ancChannelOpt.GetPopup().SetItemTooltip(option, ch.SupportsGravity
                ? $"Usa o canal {ch.Id}, que pode receber itens por gravidade."
                : $"Usa o canal {ch.Id}, que não usa gravidade.");
            _ancChannelOpt.SetItemMetadata(option, ch.Id);
        }

        SelectAnchorChannel(anchorChannel);

        bool sameCatalog = ReferenceEquals(_terrainCatalog, _session.Catalog);
        bool spaceChanged = !ReferenceEquals(_terrainSpace, _session.BuildSpace);
        var regions = sameCatalog ? _regionsList.GetSelectedItems() : [];
        var blocks = sameCatalog ? _blockedList.GetSelectedItems() : [];
        var anchors = sameCatalog ? SelectedIds(_anchorsList) : [];
        var platforms = sameCatalog ? SelectedIds(_platformsList) : [];
        if (!sameCatalog) _selectedAnchorId = null;
        _terrainCatalog = _session.Catalog;
        _terrainSpace = _session.BuildSpace;
        _regionsList.Clear();
        for (int i = 0; i < _session.BuildSpace.AllowedRegions.Count; i++)
        {
            var b = _session.BuildSpace.AllowedRegions[i];
            _regionsList.AddItem($"Permitida #{i + 1}: {b.Min} -> tam {b.Size.X}x{b.Size.Y}x{b.Size.Z}");
        }
        foreach (int index in regions.Where(index => index < _regionsList.ItemCount)) _regionsList.Select(index, false);
        _selectedRegionIndex = _regionsList.GetSelectedItems().FirstOrDefault(-1);
        if (spaceChanged) OnRegionSelected(_selectedRegionIndex);

        _blockedList.Clear();
        if (_session.BuildSpace.BlockedRegions.Count == 0)
        {
            _selectedBlockedIndex = -1;
            int empty = _blockedList.AddItem("(Nenhuma zona bloqueada)");
            _blockedList.SetItemSelectable(empty, false);
        }
        else
        {
            for (int i = 0; i < _session.BuildSpace.BlockedRegions.Count; i++)
            {
                var b = _session.BuildSpace.BlockedRegions[i];
                _blockedList.AddItem($"Bloqueio #{i + 1}: {b.Min} -> tam {b.Size.X}x{b.Size.Y}x{b.Size.Z}");
            }
            foreach (int index in blocks.Where(index => index < _blockedList.ItemCount)) _blockedList.Select(index, false);
            _selectedBlockedIndex = _blockedList.GetSelectedItems().FirstOrDefault(-1);
            if (spaceChanged && _selectedBlockedIndex >= 0) OnBlockedRegionSelected(_selectedBlockedIndex);
        }

        if (!string.IsNullOrEmpty(_session.SelectedEntityId) &&
            _session.BuildSpace.FixedAnchors.Any(a => string.Equals(a.InstanceId, _session.SelectedEntityId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedAnchorId = _session.SelectedEntityId;
        }

        _anchorsList.Clear();
        int selAnchorIdx = -1;
        for (int i = 0; i < _session.BuildSpace.FixedAnchors.Count; i++)
        {
            var a = _session.BuildSpace.FixedAnchors[i];
            var sz = a.Bounds.Size;
            string modeTag = a.PlacementMode switch
            {
                AnchorPlacementMode.AutoPlaceFixedSize    => "[Auto-Pos]",
                AnchorPlacementMode.AutoPlaceVariableSize => $"[Auto-Var {a.MinSize.X}x{a.MinSize.Z}..{a.MaxSize.X}x{a.MaxSize.Z}]",
                _                                         => "[Fixa]"
            };
            string priceMark = a.PurchasePrice > 0 ? $" · ${CompactNumberParser.FormatCompact(a.PurchasePrice)}" : "";
            int idx = _anchorsList.AddItem($"{modeTag} {a.DisplayName} @ {a.Origin} · {sz.X}x{sz.Y}x{sz.Z} ({a.Ports.Count}p){priceMark}");
            _anchorsList.SetItemMetadata(idx, a.InstanceId);
            if (anchors.Contains(a.InstanceId)) _anchorsList.Select(idx, false);
            if (!string.IsNullOrEmpty(_selectedAnchorId) &&
                string.Equals(a.InstanceId, _selectedAnchorId, StringComparison.OrdinalIgnoreCase))
            {
                selAnchorIdx = idx;
            }
        }
        if (selAnchorIdx >= 0)
        {
            if (!anchors.Contains(_selectedAnchorId!)) _anchorsList.DeselectAll();
            _anchorsList.Select(selAnchorIdx, false);
            var anchor = _session.BuildSpace.FixedAnchors[selAnchorIdx];
            if (spaceChanged || !ReferenceEquals(anchor, _loadedAnchor)) LoadAnchorIntoForm(anchor);
        }
        else if (_loadedAnchor is not null)
        {
            _loadedAnchor = null;
            _anchorSelection = [];
            _initialAnchorFaces.Clear();
            _anchorDraftPorts.Clear();
            _ancManualPorts.SetPressedNoSignal(false);
            UpdateAnchorPortControls();
        }

        _platformsList.Clear();
        foreach (var p in _session.BuildSpace.Platforms)
        {
            int idx = _platformsList.AddItem($"Plat {p.Id}: Y={p.FloorY} @ ({p.MinX},{p.MinZ}) {p.SizeX}x{p.SizeZ}");
            _platformsList.SetItemMetadata(idx, p.Id);
            if (platforms.Contains(p.Id)) _platformsList.Select(idx, false);
        }
        if (spaceChanged) LoadPlatformSelection(_platformsList.GetSelectedItems().FirstOrDefault(-1));

        RefreshSavedTerrainsList();
    }

    public void RefreshSavedTerrainsList()
    {
        if (_savedTerrainsList is null) return;

        string? prevName = null;
        var prevSel = _savedTerrainsList.GetSelectedItems();
        if (prevSel.Length > 0 && prevSel[0] < _savedTerrainsList.ItemCount)
            prevName = _savedTerrainsList.GetItemMetadata(prevSel[0]).AsString();

        var terrains = _getSavedTerrains?.Invoke() ?? _session.SavedTerrains;
        _savedTerrainsList.Clear();

        if (terrains.Count == 0)
        {
            int empty = _savedTerrainsList.AddItem("(Nenhum terreno salvo)");
            _savedTerrainsList.SetItemMetadata(empty, "");
            _savedTerrainsList.SetItemSelectable(empty, false);
            return;
        }

        bool hasExplicitActive = !string.IsNullOrWhiteSpace(_session.ActiveTerrainName) &&
            terrains.Any(t => string.Equals(t.Name, _session.ActiveTerrainName, StringComparison.OrdinalIgnoreCase));
        bool matchedGeometry = false;
        int reselect = -1;

        for (int i = 0; i < terrains.Count; i++)
        {
            var t = terrains[i];
            bool isActive = hasExplicitActive
                ? string.Equals(t.Name, _session.ActiveTerrainName, StringComparison.OrdinalIgnoreCase)
                : (!matchedGeometry && t.MatchesGeometry(_session.BuildSpace));
            if (isActive) matchedGeometry = true;

            string marker = isActive ? "● " : "";
            int idx = _savedTerrainsList.AddItem($"{marker}{t.Name} · {t.DescribeSummary()}");
            _savedTerrainsList.SetItemMetadata(idx, t.Name);
            if (!string.IsNullOrEmpty(prevName) && string.Equals(t.Name, prevName, StringComparison.OrdinalIgnoreCase))
                reselect = idx;
        }

        if (reselect >= 0)
            _savedTerrainsList.Select(reselect);
    }

    private void OnSavedTerrainSelected(long index)
    {
        int idx = (int)index;
        if (idx < 0 || idx >= _savedTerrainsList.ItemCount) return;
        string name = _savedTerrainsList.GetItemMetadata(idx).AsString();
        if (string.IsNullOrWhiteSpace(name)) return;

        var terrain = (_getSavedTerrains?.Invoke() ?? _session.SavedTerrains)
            .FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (terrain is null) return;

        _terrainNameEdit.Text = terrain.Name;
        _terrainIncludeAnchorsCheck.SetPressedNoSignal(terrain.IncludeAnchors);
    }

    private string? ResolveSelectedTerrainName()
    {
        var sel = _savedTerrainsList.GetSelectedItems();
        if (sel.Length > 0)
        {
            string meta = _savedTerrainsList.GetItemMetadata(sel[0]).AsString();
            if (!string.IsNullOrWhiteSpace(meta)) return meta;
        }
        string typed = _terrainNameEdit.Text.Trim();
        return string.IsNullOrWhiteSpace(typed) ? null : typed;
    }

    private void SaveCurrentTerrainFromForm()
    {
        string name = _terrainNameEdit.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _reportError("Informe um nome para salvar o terreno atual.");
            return;
        }

        bool includeAnchors = _terrainIncludeAnchorsCheck.ButtonPressed;
        if (_onSaveTerrain is not null)
            _onSaveTerrain(name, includeAnchors);
        else
            _session.SaveCurrentTerrain(name, includeAnchors);

        RefreshSavedTerrainsList();
    }

    private void ApplySelectedTerrainFromForm()
    {
        string? name = ResolveSelectedTerrainName();
        if (string.IsNullOrWhiteSpace(name))
        {
            _reportError("Selecione um terreno salvo na lista para aplicar.");
            return;
        }

        if (_onApplyTerrain is not null)
            _onApplyTerrain(name);
        else if (!_session.ApplySavedTerrainByName(name))
            _reportError($"Terreno '{name}' não encontrado.");
    }

    private void DeleteSelectedTerrainFromForm()
    {
        string? name = ResolveSelectedTerrainName();
        if (string.IsNullOrWhiteSpace(name))
        {
            _reportError("Selecione um terreno salvo na lista para excluir.");
            return;
        }

        if (_onDeleteTerrain is not null)
            _onDeleteTerrain(name);
        else
            _session.DeleteSavedTerrain(name);

        RefreshSavedTerrainsList();
    }

    private void OnRegionSelected(long index)
    {
        int idx = (int)index;
        if (idx < 0 || idx >= _session.BuildSpace.AllowedRegions.Count) return;
        _selectedRegionIndex = idx;
        var b = _session.BuildSpace.AllowedRegions[idx];
        _numbers[_regMinX].Load(b.Min.X);
        _numbers[_regMinY].Load(b.Min.Y);
        _numbers[_regMinZ].Load(b.Min.Z);
        _numbers[_regSizeX].Load(b.Size.X);
        _numbers[_regSizeY].Load(b.Size.Y);
        _numbers[_regSizeZ].Load(b.Size.Z);
    }

    private void UpdateSelectedRegionFromForm()
    {
        var blocks = _blockedList.GetSelectedItems();
        var regions = _regionsList.GetSelectedItems();
        if (blocks.Length > 0 || regions.Length > 1)
        {
            if (blocks.Length > 0) EditBoxes(_session.BuildSpace.BlockedRegions, blocks, blocked: true);
            else EditBoxes(_session.BuildSpace.AllowedRegions, regions, blocked: false);
            return;
        }
        int targetIdx = _selectedRegionIndex >= 0 && _selectedRegionIndex < _session.BuildSpace.AllowedRegions.Count
            ? _selectedRegionIndex
            : 0;
        _session.UpdateAllowedRegionAt(targetIdx, ReadRegionBox());
    }

    private void OnAnchorSelected(long index)
    {
        int idx = (int)index;
        if (idx < 0 || idx >= _anchorsList.ItemCount) return;
        string id = _anchorsList.GetItemMetadata(idx).AsString();
        var anchor = _session.BuildSpace.FixedAnchors.FirstOrDefault(a => string.Equals(a.InstanceId, id, StringComparison.OrdinalIgnoreCase));
        if (anchor is null) return;

        _selectedAnchorId = anchor.InstanceId;
        LoadAnchorIntoForm(anchor);
        _session.SelectEntity(anchor.InstanceId);
    }

    private void LoadAnchorIntoForm(FixedAnchor anchor)
    {
        _loadedAnchor = anchor;
        var selected = SelectedIds(_anchorsList);
        _anchorSelection = _session.BuildSpace.FixedAnchors.Where(entry => selected.Contains(entry.InstanceId)).ToArray();
        _anchorPreviewSize = default;
        _ancNameEdit.Text = anchor.DisplayName;
        _ancTagsEdit.Text = string.Join(", ", anchor.Tags.Values);
        _anchorPriceEdit.Text = CompactNumberParser.FormatEditable(anchor.PurchasePrice);
        _ancKindOpt.Selected = (int)anchor.Kind;
        _ancPlacementModeOpt.Selected = (int)anchor.PlacementMode;
        UpdateVariableSizeVisibility((int)anchor.PlacementMode);

        _numbers[_ancX].Load(anchor.Origin.X);
        _numbers[_ancY].Load(anchor.Origin.Y);
        _numbers[_ancZ].Load(anchor.Origin.Z);
        _numbers[_ancSX].Load(anchor.UnrotatedSize.X);
        _numbers[_ancSY].Load(anchor.UnrotatedSize.Y);
        _numbers[_ancSZ].Load(anchor.UnrotatedSize.Z);

        _numbers[_ancMinSX].Load(anchor.MinSize.X);
        _numbers[_ancMinSY].Load(anchor.MinSize.Y);
        _numbers[_ancMinSZ].Load(anchor.MinSize.Z);
        _numbers[_ancMaxSX].Load(anchor.MaxSize.X);
        _numbers[_ancMaxSY].Load(anchor.MaxSize.Y);
        _numbers[_ancMaxSZ].Load(anchor.MaxSize.Z);

        _ancPortFaceOpt.Selected = (int)anchor.AutoPortFace;
        SelectAnchorChannel(anchor.AutoPortCustomChannelId ?? anchor.AutoPortChannel.ToString().ToLowerInvariant());
        _ancAirCatchCheck.SetPressedNoSignal(anchor.AutoPortCapturesAirborne);
        _ancEdgePortsCheck.SetPressedNoSignal(anchor.AutoGenerateEdgePorts);
        _anchorDraftPorts.Clear();
        _anchorDraftPorts.AddRange(_anchorSelection.Length > 1
            ? _anchorSelection.SelectMany(entry => entry.Ports).Where(port => port.Direction != PortDirection.Output).DistinctBy(AnchorFace)
            : anchor.Ports.Where(port => port.Direction != PortDirection.Output));
        _initialAnchorFaces = _anchorDraftPorts.Select(AnchorFace).ToHashSet();
        _ancManualPorts.SetPressedNoSignal(anchor.UseManualPorts);
        UpdateAnchorPortControls();
    }

    private void SelectAnchorChannel(string id)
    {
        for (int i = 0; i < _ancChannelOpt.ItemCount; i++)
        {
            if (!string.Equals(id, _ancChannelOpt.GetItemMetadata(i).AsString(), StringComparison.OrdinalIgnoreCase)) continue;
            _ancChannelOpt.Select(i);
            return;
        }

        int option = _ancChannelOpt.ItemCount;
        _ancChannelOpt.AddItem(id);
        _ancChannelOpt.GetPopup().SetItemTooltip(option, $"Mantém o canal {id} gravado neste projeto.");
        _ancChannelOpt.SetItemMetadata(option, id);
        _ancChannelOpt.Select(option);
    }

    private (FlowChannel Channel, string? CustomId, double RateCap) ReadAnchorChannel()
    {
        string id = _ancChannelOpt.Selected < 0 ? "solid" : _ancChannelOpt.GetItemMetadata(_ancChannelOpt.Selected).AsString();
        if (Enum.TryParse<FlowChannel>(id, ignoreCase: true, out var channel) && Enum.IsDefined(channel))
            return (channel, null, channel == FlowChannel.Solid ? _session.MaxBeltRatePerSecond : double.PositiveInfinity);
        return (FlowChannel.Solid, id, double.PositiveInfinity);
    }

    private void UpdateAnchorPortControls()
    {
        bool sellZone = _ancKindOpt.Selected == (int)FixedAnchorKind.SellZone;
        bool selectable = sellZone && _ancManualPorts.ButtonPressed;
        _ancManualPorts.Visible = sellZone;
        _anchorFaceTools.Visible = selectable;
        _ancPortFaceOpt.Visible = !selectable;
        _ancEdgePortsCheck.Visible = !selectable;
        RefreshAnchorPreview();
    }

    private void ToggleAnchorPort(TransportPort face)
    {
        var (size, _, _) = ReadAnchorSizes();
        if (!AnchorSizes(size).Any(body => HasAnchorFace(face, body))) return;
        int removed = _anchorDraftPorts.RemoveAll(port => port.Face == face.Face && (_anchorSelection.Length > 1
            ? port.LocalOffset == face.Cell : AnchorFace(port).CellOnBoxFace(size) == face.Cell));
        if (removed == 0)
        {
            var ids = _anchorDraftPorts.Select(port => port.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int number = 1;
            while (ids.Contains($"sell-{number}")) number++;
            bool air = _ancAirCatchCheck.ButtonPressed;
            var (channel, customChannel, rateCap) = ReadAnchorChannel();
            _anchorDraftPorts.Add(new PortDef($"sell-{number}", face.Cell, face.Face, PortDirection.Input, channel,
                maxRatePerSecond: rateCap, capturesAirborne: air, captureHeight: air ? 2 : 0,
                customChannelId: customChannel, acceptsMultipleItems: true));
        }
        RefreshAnchorPreview();
    }

    private void RefreshAnchorPreview()
    {
        if (!_anchorFaceTools.Visible || _anchorFaceTools.Folded) return;
        var (formSize, _, _) = ReadAnchorSizes();
        var sizes = AnchorSizes(formSize).Distinct().ToArray();
        var size = new GridCoord3D(sizes.Max(body => body.X), sizes.Max(body => body.Y), sizes.Max(body => body.Z));
        if (size != _anchorPreviewSize || sizes.Length > 1)
        {
            _anchorPreviewSize = size;
            // A casca basta para editar as faces. A mesma coordenada entra uma única vez, mesmo em corpos diferentes.
            var cells = new HashSet<GridCoord3D>();
            foreach (var body in sizes)
            for (int y = 0; y < body.Y; y++)
            for (int z = 0; z < body.Z; z++)
            {
                if (y == 0 || y == body.Y - 1 || z == 0 || z == body.Z - 1)
                    for (int x = 0; x < body.X; x++) cells.Add(new GridCoord3D(x, y, z));
                else
                {
                    cells.Add(new GridCoord3D(0, y, z));
                    if (body.X > 1) cells.Add(new GridCoord3D(body.X - 1, y, z));
                }
            }
            _anchorPreviewCells = cells.ToArray();
        }
        var bounds = new BoundingBox3D(GridCoord3D.Zero, size);
        var ports = _anchorDraftPorts.Select(port => _anchorSelection.Length > 1 ? port : port.WithLocalOffset(AnchorFace(port).CellOnBoxFace(size)))
            .Where(port => bounds.Contains(port.LocalOffset)).ToArray();
        _anchorStudio.UpdatePreview(size, _anchorPreviewCells, ports, new Color(0.17f, 0.39f, 0.62f));
        _anchorFaceCount.Text = ports.Length == _anchorDraftPorts.Count ? $"{ports.Length} entradas marcadas"
            : $"{ports.Length} entradas na prévia. O tamanho escolhido deixa outras entradas fora da zona.";
    }

    private (GridCoord3D Size, GridCoord3D Min, GridCoord3D Max) ReadAnchorSizes(bool commit = false)
    {
        int Read(SpinBox field) => commit ? ReadInt(field) : (int)field.Value;
        var mode = (AnchorPlacementMode)_ancPlacementModeOpt.Selected;
        var size = new GridCoord3D(Read(_ancSX), Read(_ancSY), Read(_ancSZ));

        var minSize = mode == AnchorPlacementMode.AutoPlaceVariableSize
            ? new GridCoord3D(Read(_ancMinSX), Read(_ancMinSY), Read(_ancMinSZ))
            : size;
        var maxSize = mode == AnchorPlacementMode.AutoPlaceVariableSize
            ? new GridCoord3D(
                System.Math.Max(minSize.X, Read(_ancMaxSX)),
                System.Math.Max(minSize.Y, Read(_ancMaxSY)),
                System.Math.Max(minSize.Z, Read(_ancMaxSZ)))
            : size;

        if (mode == AnchorPlacementMode.AutoPlaceVariableSize)
        {
            size = new GridCoord3D(
                System.Math.Clamp(size.X, minSize.X, maxSize.X),
                System.Math.Clamp(size.Y, minSize.Y, maxSize.Y),
                System.Math.Clamp(size.Z, minSize.Z, maxSize.Z));
        }
        return (size, minSize, maxSize);
    }

    private static double ParseAnchorPrice(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0.0;
        if (CompactNumberParser.TryParse(raw, out double value, allowZero: true))
            return value;
        throw new FormatException("Preço da âncora inválido. Use número, notação científica (1e6) ou abreviada (K, M, B, T, Qa, Qi...).");
    }

    private FixedAnchor BuildAnchorFromForm(string instanceId, string displayName, int rotationQuarterTurns = 0, FixedAnchor? original = null)
    {
        var kind = Field((FixedAnchorKind)_ancKindOpt.Selected, anchor => anchor.Kind);
        var mode = Field((AnchorPlacementMode)_ancPlacementModeOpt.Selected, anchor => anchor.PlacementMode);
        var origin = new GridCoord3D(ReadInt(_ancX), ReadInt(_ancY), ReadInt(_ancZ));
        var (size, minSize, maxSize) = ReadAnchorSizes(commit: true);
        if (original is not null)
        {
            origin = original.Origin + (origin - _loadedAnchor!.Origin);
            if (origin.X < 0 || origin.Y < 0 || origin.Z < 0) throw new ArgumentException($"A posição de '{original.DisplayName}' ficaria negativa.");
            size = CatalogEdits.Coordinates(_loadedAnchor.UnrotatedSize, size, original.UnrotatedSize);
            minSize = mode == AnchorPlacementMode.AutoPlaceVariableSize ? CatalogEdits.Coordinates(_loadedAnchor.MinSize, minSize, original.MinSize) : size;
            maxSize = mode == AnchorPlacementMode.AutoPlaceVariableSize ? CatalogEdits.Coordinates(_loadedAnchor.MaxSize, maxSize, original.MaxSize) : size;
        }

        var face = Field((Direction3D)_ancPortFaceOpt.Selected, anchor => anchor.AutoPortFace);
        bool air = Field(_ancAirCatchCheck.ButtonPressed, anchor => anchor.AutoPortCapturesAirborne);
        bool fillEdge = Field(_ancEdgePortsCheck is { ButtonPressed: true }, anchor => anchor.AutoGenerateEdgePorts);
        bool manual = kind == FixedAnchorKind.SellZone && (_ancManualPorts.ButtonPressed &&
            !_initialAnchorFaces.SetEquals(_anchorDraftPorts.Select(AnchorFace)) || Field(_ancManualPorts.ButtonPressed, anchor => anchor.UseManualPorts));
        var (channel, customChannel, rateCap) = ReadAnchorChannel();
        bool channelEdited = _loadedAnchor is null || channel != _loadedAnchor.AutoPortChannel || customChannel != _loadedAnchor.AutoPortCustomChannelId;
        if (original is not null && !channelEdited)
            (channel, customChannel, rateCap) = (original.AutoPortChannel, original.AutoPortCustomChannelId, original.AutoPortMaxRate);
        int captureHeight = original is not null && air == original.AutoPortCapturesAirborne ? original.AutoPortCaptureHeight : air ? 2 : 0;

        var ports = new List<PortDef>();
        if (manual)
        {
            var reference = original ?? _loadedAnchor;
            bool changeAir = reference is not null && reference.AutoPortCapturesAirborne != air;
            var draft = original is null ? _anchorDraftPorts.ToArray() : EditedAnchorPorts(original, size);
            foreach (var port in draft)
            {
                var cell = new TransportPort(port.LocalOffset, port.Face).CellOnBoxFace(size);
                ports.Add(new PortDef(port.Id, cell, port.Face, port.Direction,
                    channelEdited ? channel : port.Channel,
                    channelEdited ? rateCap : port.MaxRatePerSecond, port.Required, port.ItemFilter,
                    changeAir ? air : port.CapturesAirborne, changeAir ? captureHeight : port.CaptureHeight,
                    channelEdited ? customChannel : port.CustomChannelId, port.AcceptsMultipleItems, port.MaxDropSightHeight,
                    port.IsBeltInput));
            }
        }
        else if (original is not null && !original.UseManualPorts && kind == original.Kind && size == original.UnrotatedSize &&
            face == original.AutoPortFace && fillEdge == original.AutoGenerateEdgePorts && !channelEdited && air == original.AutoPortCapturesAirborne)
            ports.AddRange(original.Ports);
        else if (kind == FixedAnchorKind.SellZone)
        {
            if (fillEdge)
                ports.AddRange(FixedAnchor.CreateEdgePorts(size, face, PortDirection.Input, channel, rateCap, capturesAirborne: air, captureHeight: air ? 2 : 0, acceptsMultipleItems: true, customChannelId: customChannel, idPrefix: "sell"));
            else
                ports.Add(new PortDef("sell-in", GridCoord3D.Zero, face, PortDirection.Input, channel, rateCap, capturesAirborne: air, captureHeight: air ? 2 : 0, customChannelId: customChannel, acceptsMultipleItems: true));
        }
        else if (kind == FixedAnchorKind.InputSource)
        {
            if (fillEdge)
                ports.AddRange(FixedAnchor.CreateEdgePorts(size, face, PortDirection.Output, channel, rateCap, acceptsMultipleItems: false, customChannelId: customChannel, idPrefix: "src"));
            else
                ports.Add(new PortDef("src-out", GridCoord3D.Zero, face, PortDirection.Output, channel, rateCap, customChannelId: customChannel));
        }

        return new FixedAnchor(
            instanceId, Field(displayName, anchor => anchor.DisplayName), kind, origin, size, ports, rotationQuarterTurns,
            placementMode: mode,
            minSize: minSize,
            maxSize: maxSize,
            autoGenerateEdgePorts: fillEdge,
            autoPortFace: face,
            autoPortChannel: channel,
            autoPortCustomChannelId: customChannel,
            autoPortMaxRate: rateCap,
            autoPortCapturesAirborne: air,
            autoPortCaptureHeight: captureHeight,
            autoPortAcceptsMultipleItems: original is not null && kind == original.Kind ? original.AutoPortAcceptsMultipleItems : kind == FixedAnchorKind.SellZone,
            purchasePrice: Field(ParseAnchorPrice(_anchorPriceEdit.Text), anchor => anchor.PurchasePrice),
            useManualPorts: manual,
            tags: original is null ? CatalogEditorTabs.ParseCsvTokens(_ancTagsEdit.Text) :
                CatalogEdits.Set(_loadedAnchor!.Tags.Values, CatalogEditorTabs.ParseCsvTokens(_ancTagsEdit.Text), original.Tags.Values));

        T Field<T>(T entered, Func<FixedAnchor, T> value) =>
            original is null ? entered : CatalogEdits.Value(value(_loadedAnchor!), entered, value(original));
    }

    private void CreateNewAnchorFromForm()
    {
        try
        {
            var kind = (FixedAnchorKind)_ancKindOpt.Selected;
            string prefix = kind switch
            {
                FixedAnchorKind.SellZone    => "Sell Zone",
                FixedAnchorKind.InputSource => "Fonte",
                _                           => "Obstáculo"
            };

            string baseName = _ancNameEdit.Text.Trim();
            int nextNum = _session.BuildSpace.FixedAnchors.Count + 1;
            string displayName = string.IsNullOrWhiteSpace(baseName)
                || _session.BuildSpace.FixedAnchors.Any(a => string.Equals(a.DisplayName, baseName, StringComparison.OrdinalIgnoreCase))
                ? $"{prefix} {nextNum}"
                : baseName;

            string baseSlug = displayName.ToLowerInvariant().Replace(' ', '-');
            string uniqueId = baseSlug;
            int suffix = 2;
            while (_session.BuildSpace.FixedAnchors.Any(a => string.Equals(a.InstanceId, uniqueId, StringComparison.OrdinalIgnoreCase)))
                uniqueId = $"{baseSlug}-{suffix++}";

            var anchor = BuildAnchorFromForm(uniqueId, displayName);
            _selectedAnchorId = anchor.InstanceId;
            _session.UpsertFixedAnchor(anchor);
            _session.SelectEntity(anchor.InstanceId);
        }
        catch (Exception ex) { _reportError($"Âncora inválida: {ex.Message}"); }
    }

    private void UpdateSelectedAnchorFromForm()
    {
        try
        {
            string? targetId = ResolveActiveAnchorId();
            if (string.IsNullOrEmpty(targetId))
            {
                CreateNewAnchorFromForm();
                return;
            }

            var existing = _session.BuildSpace.FixedAnchors.FirstOrDefault(a => string.Equals(a.InstanceId, targetId, StringComparison.OrdinalIgnoreCase));
            int rot = existing?.RotationQuarterTurns ?? 0;
            string name = string.IsNullOrWhiteSpace(_ancNameEdit.Text) ? (existing?.DisplayName ?? targetId) : _ancNameEdit.Text.Trim();

            var ids = SelectedIds(_anchorsList);
            if (ids.Count > 1)
            {
                var anchors = _session.BuildSpace.FixedAnchors.Select(anchor => ids.Contains(anchor.InstanceId)
                    ? BuildAnchorFromForm(anchor.InstanceId, name, anchor.RotationQuarterTurns, anchor) : anchor).ToArray();
                SaveTerrain("Editar âncoras", anchors: anchors);
                return;
            }
            var updated = BuildAnchorFromForm(targetId, name, rot);
            _session.ReplaceFixedAnchor(targetId, updated);
        }
        catch (Exception ex) { _reportError($"Erro ao atualizar âncora: {ex.Message}"); }
    }

    private void MoveSelectedAnchor(GridCoord3D delta)
    {
        var selected = _anchorsList.GetSelectedItems();
        if (selected.Length > 1)
        {
            try { _session.MoveMapInBatch(selected.Select(index => (MapBatchKind.Anchor, index)), delta); }
            catch (ArgumentException ex) { _reportError(ex.Message); }
            return;
        }
        string? targetId = ResolveActiveAnchorId();
        if (string.IsNullOrEmpty(targetId))
        {
            _reportError("Selecione uma SellZone/Âncora na lista ou clique nela no 3D para mover.");
            return;
        }
        _session.TryMoveAnchor(targetId, delta);
    }

    private void RotateSelectedAnchor()
    {
        var selected = _anchorsList.GetSelectedItems();
        if (selected.Length > 1)
        {
            var ids = SelectedIds(_anchorsList);
            SaveTerrain("Girar âncoras", anchors: _session.BuildSpace.FixedAnchors.Select(anchor => ids.Contains(anchor.InstanceId)
                ? anchor.WithPlacement(anchor.Origin, newRotationQuarterTurns: anchor.RotationQuarterTurns + 1) : anchor).ToArray());
            return;
        }
        string? targetId = ResolveActiveAnchorId();
        if (string.IsNullOrEmpty(targetId))
        {
            _reportError("Selecione uma SellZone/Âncora na lista ou clique nela no 3D para girar.");
            return;
        }
        _session.TryRotateAnchor(targetId, 1);
    }

    private void DeleteSelectedAnchor()
    {
        var ids = SelectedIds(_anchorsList);
        if (ids.Count > 1)
        {
            _anchorsList.DeselectAll();
            _selectedAnchorId = null;
            SaveTerrain("Remover âncoras", anchors: _session.BuildSpace.FixedAnchors.Where(anchor => !ids.Contains(anchor.InstanceId)).ToArray());
            return;
        }
        string? targetId = ResolveActiveAnchorId();
        if (string.IsNullOrEmpty(targetId)) return;
        _session.RemoveFixedAnchor(targetId);
        _selectedAnchorId = null;
    }

    private string? ResolveActiveAnchorId()
    {
        var sel = _anchorsList.GetSelectedItems();
        if (sel.Length > 0) return _anchorsList.GetItemMetadata(sel[0]).AsString();
        if (!string.IsNullOrEmpty(_selectedAnchorId) &&
            _session.BuildSpace.FixedAnchors.Any(a => string.Equals(a.InstanceId, _selectedAnchorId, StringComparison.OrdinalIgnoreCase)))
            return _selectedAnchorId;
        return null;
    }

    private void ApplyPhysicsFromForm()
    {
        int objectCap = ReadInt(_objectCapSpin);
        int itemCap = ReadInt(_itemCapSpin);
        var updatedPhysics = _session.Physics with
        {
            EnableBallisticArcs = _ballisticEnabledCheck.ButtonPressed,
            BallisticLaunchSpeed = _numbers[_launchSpeedSpin].Read(),
            BallisticLaunchAngleDegrees = _numbers[_launchAngleSpin].Read(),
            MaxBallisticDropCells = ReadInt(_maxBallisticDropSpin),
            MaxTotalObjects = objectCap > 0 ? objectCap : null,
            MaxDroppedItems = itemCap > 0 ? itemCap : null,
            BeltSpeedCellsPerSecond = _numbers[_beltSpeedSpin].Read(),
            AllowMixedItemsOnLine = _sushiBeltsCheck.ButtonPressed,
            AllowBackboardFreefall = _backboardCheck.ButtonPressed,
            AllowDirectCoupling = _directCouplingCheck.ButtonPressed
        };

        GameRuleset nextRules = _session.Ruleset.Is3D
            ? new Voxel3DRuleset(
                _session.Ruleset.Name,
                maxHeightY: _session.Ruleset is Voxel3DRuleset v3 ? v3.MaxHeightY : System.Math.Max(1, _session.BuildArea.Size.Y),
                supportsFreefall: _freefallCheck.ButtonPressed,
                requireGroundOrSupport: _requireSupportCheck.ButtonPressed,
                gravity: _numbers[_gravitySpin].Read())
            : _session.Ruleset;

        _session.ConfigurePhysics(updatedPhysics, nextRules);
    }

    private void OnChannelSelected(long index)
    {
        string id = _channelsList.GetItemMetadata((int)index).AsString();
        if (!_session.Catalog.TryGetChannel(id, out var ch)) return;
        _chIdEdit.Text = ch.Id;
        _chNameEdit.Text = ch.DisplayName;
        _chColorEdit.Text = ch.ColorHex;
        _chGravityCheck.ButtonPressed = ch.SupportsGravity;
        _chWirelessCheck.ButtonPressed = ch.IsWireless;
    }

    private void SaveChannelFromForm()
    {
        try
        {
            string id = _chIdEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Informe o ID do canal.");
            string name = string.IsNullOrWhiteSpace(_chNameEdit.Text) ? id : _chNameEdit.Text.Trim();
            _session.UpsertChannel(new ChannelDef(id, name, _chColorEdit.Text, _chGravityCheck.ButtonPressed, _chWirelessCheck.ButtonPressed));
        }
        catch (Exception ex) { _reportError($"Canal inválido: {ex.Message}"); }
    }

    private void DeleteSelectedChannel()
    {
        var sel = _channelsList.GetSelectedItems();
        if (sel.Length == 0) return;
        _session.DeleteChannel(_channelsList.GetItemMetadata(sel[0]).AsString());
    }

    private BoundingBox3D ReadRegionBox() => new(
        new GridCoord3D(ReadInt(_regMinX), ReadInt(_regMinY), ReadInt(_regMinZ)),
        new GridCoord3D(ReadInt(_regSizeX), ReadInt(_regSizeY), ReadInt(_regSizeZ)));

    private void RemoveSelectedAllowedRegion()
    {
        var sel = _regionsList.GetSelectedItems();
        if (sel.Length == 0) return;
        if (sel.Length > 1)
        {
            var kept = _session.BuildSpace.AllowedRegions.Where((_, index) => !sel.Contains(index)).ToArray();
            if (kept.Length == 0) { _reportError("A plot precisa ter pelo menos 1 região permitida."); return; }
            _regionsList.DeselectAll();
            SaveTerrain("Remover regiões permitidas", regions: kept);
            return;
        }
        if (!_session.RemoveAllowedRegionAt(sel[0]))
            _reportError("A plot precisa ter pelo menos 1 região permitida.");
        else
            _selectedRegionIndex = -1;
    }

    private void OnBlockedRegionSelected(long index)
    {
        int i = (int)index;
        if (i < 0 || i >= _session.BuildSpace.BlockedRegions.Count)
        {
            _selectedBlockedIndex = -1;
            return;
        }
        _selectedBlockedIndex = i;
        var b = _session.BuildSpace.BlockedRegions[i];
        _numbers[_regMinX].Load(b.Min.X);
        _numbers[_regMinY].Load(b.Min.Y);
        _numbers[_regMinZ].Load(b.Min.Z);
        _numbers[_regSizeX].Load(b.Size.X);
        _numbers[_regSizeY].Load(b.Size.Y);
        _numbers[_regSizeZ].Load(b.Size.Z);
    }

    private void RemoveSelectedBlockedRegion()
    {
        int count = _session.BuildSpace.BlockedRegions.Count;
        if (count == 0) return;

        var sel = _blockedList.GetSelectedItems();
        if (sel.Length > 1)
        {
            _blockedList.DeselectAll();
            SaveTerrain("Remover zonas bloqueadas", blocks: _session.BuildSpace.BlockedRegions.Where((_, index) => !sel.Contains(index)).ToArray());
            return;
        }
        int idx = sel.Length > 0 ? sel[0] : _selectedBlockedIndex;
        if (idx < 0 || idx >= count)
        {
            if (count == 1) idx = 0;
            else
            {
                _reportError("Selecione uma zona bloqueada na lista ou use 'Limpar Bloq.'.");
                return;
            }
        }
        if (_session.RemoveBlockedRegionAt(idx))
            _selectedBlockedIndex = System.Math.Min(idx, _session.BuildSpace.BlockedRegions.Count - 1);
    }

    private void AddPlatformFromForm()
    {
        try
        {
            int y = ReadInt(_platY);
            int x = ReadInt(_platX);
            int z = ReadInt(_platZ);
            int sx = ReadInt(_platSX);
            int sz = ReadInt(_platSZ);
            var selected = _platformsList.GetSelectedItems();
            if (selected.Length > 0)
            {
                var old = _session.BuildSpace.Platforms[selected[0]];
                var ids = SelectedIds(_platformsList);
                var updated = _session.BuildSpace.Platforms.Select(platform => !ids.Contains(platform.Id) ? platform :
                    new PlatformFloor(platform.Id, platform.FloorY + y - old.FloorY, platform.MinX + x - old.MinX,
                        platform.MinZ + z - old.MinZ, CatalogEdits.Value(old.SizeX, sx, platform.SizeX),
                        CatalogEdits.Value(old.SizeZ, sz, platform.SizeZ), platform.ObjectCount, platform.BuildCost)).ToArray();
                SaveTerrain("Editar plataformas", platforms: updated);
                return;
            }
            string id = $"plat-y{y}-{_session.BuildSpace.Platforms.Count + 1}";
            _session.UpsertPlatformFloor(new PlatformFloor(id, y, x, z, sx, sz, objectCount: 1));
        }
        catch (Exception ex) { _reportError($"Plataforma inválida: {ex.Message}"); }
    }

    private void DeleteSelectedPlatform()
    {
        var sel = _platformsList.GetSelectedItems();
        if (sel.Length == 0) return;
        if (sel.Length > 1)
        {
            var ids = SelectedIds(_platformsList);
            _platformsList.DeselectAll();
            SaveTerrain("Remover plataformas", platforms: _session.BuildSpace.Platforms.Where(platform => !ids.Contains(platform.Id)).ToArray());
            return;
        }
        _session.RemovePlatformFloor(_platformsList.GetItemMetadata(sel[0]).AsString());
    }

    private static Label MakeTitle(string text)
    {
        var lbl = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        lbl.AddThemeColorOverride("font_color", new Color(0.45f, 0.78f, 1.0f));
        return lbl;
    }

    private static ItemList MakeItemList(float minHeight, string tooltip) => new()
    {
        CustomMinimumSize = new Vector2(0, minHeight),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        FocusMode = Control.FocusModeEnum.None,
        TooltipText = tooltip
    };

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

    private int ReadInt(SpinBox field) => (int)_numbers[field].Read();

    private SpinBox MakeSpinBox(double min, double max, double step, double value, string prefix, string tooltip)
    {
        var field = new SpinBox
        {
            MinValue = min, MaxValue = max, Step = step, Value = value, Prefix = prefix,
            TooltipText = tooltip,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        _numbers.Add(field, new FormNumber(field));
        return field;
    }

    private static Button MakeBtn(string text, Action onClick, string tooltip)
    {
        var btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            FocusMode = Control.FocusModeEnum.None
        };
        btn.Pressed += onClick;
        return btn;
    }
}
