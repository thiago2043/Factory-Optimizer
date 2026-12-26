using System.Globalization;
using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Editor genérico do catálogo (Itens, Máquinas e Receitas) com tooltips explicativos e exemplos em cada campo.
/// </summary>
public sealed partial class CatalogEditorTabs
{
    private readonly FactorySession _session;
    private readonly Action<string> _reportError;
    private FactoryCatalog? _formCatalog;
    private readonly ConfirmationDialog _deleteDialog;
    private Action? _confirmDelete;

    // Aba Itens
    private CatalogFormLayout _itemLayout = null!;
    private ItemList _itemsList = null!;
    private CatalogForm _itemForm = null!;
    private LineEdit _itemNameEdit = null!;
    private OptionButton _itemChannelOpt = null!;
    private LineEdit _itemCustomChannelEdit = null!;
    private LineEdit _itemValueEdit = null!;
    private CheckBox _itemRawCheck = null!;
    private LineEdit _itemTagsEdit = null!;
    private LineEdit _packageItemEdit = null!;
    private SpinBox _packageQuantity = null!;

    // Aba Máquinas + Estúdio 3D
    private CatalogFormLayout _machineLayout = null!;
    private ScrollContainer _machineScroll = null!;
    private ItemList _machinesList = null!;
    private CatalogForm _machineForm = null!;
    private MachinePreviewStudio _studio = null!;
    private LineEdit _machineNameEdit = null!;
    private PieceColorEditor _machineColor = null!;
    private SpinBox _machineSizeX = null!;
    private SpinBox _machineSizeY = null!;
    private SpinBox _machineSizeZ = null!;
    private SpinBox _machineSpeedSpin = null!;
    private SpinBox _machineMaxPlotSpin = null!;
    private SpinBox _machineObjectsSpin = null!;
    private CheckBox _machineSupportCheck = null!;
    private LineEdit _machineAllowedRecipes = null!;
    private LineEdit _machineBlockedRecipes = null!;
    private LineEdit _machineBuildCostEdit = null!;
    private LineEdit _machineOpCostEdit = null!;
    private CheckBox _machinePassThroughCheck = null!;
    private CheckBox _machineSharedPtCheck = null!;
    private LineEdit _machineTagsEdit = null!;
    private TextEdit _machineBuffers = null!;
    private TextEdit _machinePaths = null!;
    private LineEdit _machineOutputPriority = null!;
    private OptionButton _machineOutputDistOpt = null!;
    private PassThroughSpec? _draftPassThrough;

    private ItemList _portsList = null!;
    private Label _portConfigTitle = null!;
    private Button _applyPortButton = null!;
    private OptionButton _portChannelOpt = null!;
    private LineEdit _portCustomChannelEdit = null!;
    private SpinBox _portMaxRateSpin = null!;
    private LineEdit _portFilterEdit = null!;
    private LineEdit _portBlockedItemsEdit = null!;
    private CheckBox _portRequiredCheck = null!;
    private CheckBox _portAirCaptureCheck = null!;
    private CheckBox _portMultiItemCheck = null!;
    private SpinBox _portMaxDropSightSpin = null!;
    private Label _dropSightScope = null!;
    private Button _applyDropSightSelectedButton = null!;
    private Func<bool>? _applyPendingBatchDropSight;
    private Action<bool>? _loadBatchDropSight;
    private bool _usePortTemplate;
    private PortFields? _loadedPortFields;
    private string[] _portFieldTargets = [];

    private readonly List<PortDef> _draftPorts = new();
    private readonly HashSet<GridCoord3D> _draftSolidVoxels = new();
    private MachineDef? _machineOverlay;
    private ILookup<string, int>? _overlayDropSight;
    private readonly HashSet<string> _dropEdits = new();
    private readonly HashSet<string> _beltEdits = new();
    private readonly HashSet<string> _ensurePorts = new();
    private readonly HashSet<string> _copiedPortFields = new();
    private readonly HashSet<string> _editedPaths = new();
    private readonly HashSet<string> _recipeInputs = new();
    private GridCoord3D _draftVoxelSize;

    // Aba Receitas
    private CatalogFormLayout _recipeLayout = null!;
    private ItemList _recipesList = null!;
    private CatalogForm _recipeForm = null!;
    private LineEdit _recipeNameEdit = null!;
    private LineEdit _recipeTime = null!;
    private CheckBox _recipePreserveStacks = null!;
    private LineEdit _recipeMachineRefEdit = null!;
    private LineEdit _recipeInputsEdit = null!;
    private LineEdit _recipeOutputsEdit = null!;
    private LineEdit _recipeOpCostsEdit = null!;
    private LineEdit _recipeOpOutputsEdit = null!;
    private LineEdit _recipeTagsEdit = null!;
    private TextEdit _recipePositions = null!;
    private TextEdit _recipeOutputPorts = null!;

    public CatalogEditorTabs(FactorySession session, Action<string> reportError, Node dialogParent)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        _deleteDialog = new ConfirmationDialog { Title = "Excluir cadastro", OkButtonText = "Excluir", CancelButtonText = "Cancelar" };
        _deleteDialog.GetOkButton().TooltipText = "Solicita a exclusão do cadastro selecionado.";
        _deleteDialog.GetCancelButton().TooltipText = "Fecha a confirmação e mantém o cadastro.";
        _deleteDialog.Confirmed += () =>
        {
            var delete = _confirmDelete;
            _confirmDelete = null;
            delete?.Invoke();
        };
        _deleteDialog.Canceled += () => _confirmDelete = null;
        dialogParent.AddChild(_deleteDialog);
    }

    public Control BuildItemsTab()
    {
        _itemLayout = new CatalogFormLayout("TabItens", "Filtrar itens por nome ou tag…");
        var header = _itemLayout.HeaderBox;
        var box = _itemLayout.EssentialBox;
        var adv = _itemLayout.AdvancedBox;

        header.AddChild(MakeTitle("ITENS CADASTRADOS"));
        _itemLayout.SearchEdit.TextChanged += _ => RefreshItemsList();
        header.AddChild(_itemLayout.SearchEdit);
        _itemsList = MakeItemList(95, "Clique em um item cadastrado para carregar nos campos abaixo e editar.");
        header.AddChild(_itemsList);

        _itemForm = new CatalogForm(header, "item", "Novo item", () => { ClearItemForm(); _itemNameEdit.GrabFocus(); },
            () => _itemForm.Duplicate(_itemNameEdit, _itemsList, _session.Catalog.Items), SaveItemFromForm, DeleteSelectedItem);
        _itemForm.BindSelection(_itemsList, OnItemSelected, ClearItemForm);

        _itemNameEdit = MakeLineEdit(
            "Nome do item",
            "Nome único do item ou fluido.\nExemplo: Minério de Ferro, Barra de Titânio, Água.");
        box.AddChild(_itemNameEdit);

        _itemChannelOpt = MakeEnumOption<FlowChannel>(
            "Tipo de transporte padrão usado por este item.\nSolid = esteira | Fluid = tubo | Gas = duto | Energy = cabo | Signal = fio lógico.");
        box.AddChild(_itemChannelOpt);

        _itemValueEdit = MakeLineEdit(
            "Valor/Preço (ex.: 25, 1.5K, 2e6 ou 500, gem:5)",
            "Preço de venda ou custo unitário do item (pode ficar VAZIO).\nSe colocar apenas um número, ele será o valor em dinheiro.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nTambém aceita outros recursos no formato recurso:qtd separados por vírgula.\nExemplos: 25 | 1.5K | 2.5e6 | gem:5 | 1.5M, token:10");
        box.AddChild(_itemValueEdit);

        _itemTagsEdit = MakeLineEdit(
            "Tags (ex: @ore, @madeira)",
            "Etiquetas para agrupar itens em receitas ou filtros de porta.\nExemplo: @ore, @metal (uma receita com '@ore:2' aceitará qualquer item com esta tag).");
        box.AddChild(_itemTagsEdit);

        // Opções avançadas recolhidas por padrão para manter o cadastro rápido.
        _itemCustomChannelEdit = MakeLineEdit(
            "Canal próprio (opcional)",
            "Se você criou um canal próprio na aba Plot (ex.: torque, slurry, heat), digite o ID dele aqui.\nDeixe vazio para usar o canal padrão acima.");
        adv.AddChild(_itemCustomChannelEdit);

        _itemRawCheck = new CheckBox
        {
            Text = "Permitir fornecimento externo",
            TooltipText = "Marque se o item puder entrar de fora da fábrica mesmo quando houver uma receita para produzi-lo. Exemplo: petróleo em uma refinaria com reciclagem."
        };
        adv.AddChild(_itemRawCheck);

        adv.AddChild(MakeTitle("Embalagem opcional"));
        _packageItemEdit = MakeLineEdit("Item contido", "Informe o nome ou ID do item contido em um volume. Deixe vazio para itens soltos.");
        adv.AddChild(_packageItemEdit);
        _packageQuantity = MakeSpinBox(2, 100_000, 1, 5, "Unidades por volume ", "Cadastre também a receita que reúne as unidades em um volume.");
        adv.AddChild(_packageQuantity);

        _itemLayout.FooterBox.AddChild(_itemForm.Actions);
        WireDirtyTracking(_itemForm, _itemNameEdit, _itemChannelOpt, _itemCustomChannelEdit, _itemValueEdit, _itemRawCheck, _itemTagsEdit, _packageItemEdit, _packageQuantity);
        return _itemLayout.Root;
    }

    public Control BuildMachinesTab()
    {
        _machineLayout = new CatalogFormLayout("TabMaquinas", "Filtrar máquinas por nome ou tag…");
        _machineScroll = _machineLayout.Scroll;
        var header = _machineLayout.HeaderBox;
        var box = _machineLayout.EssentialBox;
        var adv = _machineLayout.AdvancedBox;

        header.AddChild(MakeTitle("MÁQUINAS CADASTRADAS"));
        _machineLayout.SearchEdit.TextChanged += _ => RefreshMachinesList();
        header.AddChild(_machineLayout.SearchEdit);
        _machinesList = MakeItemList(85, "Clique em uma máquina para carregar sua prévia 3D, portas e custos.");
        header.AddChild(_machinesList);
        _machineForm = new CatalogForm(header, "máquina", "Nova máquina", () => { ClearMachineForm(); _machineNameEdit.GrabFocus(); },
            () => _machineForm.Duplicate(_machineNameEdit, _machinesList, _session.Catalog.Machines), SaveMachineFromForm, DeleteSelectedMachine);
        _machineForm.BindSelection(_machinesList, OnMachineSelected, ClearMachineForm);

        box.AddChild(MakeTitle("PRÉVIA 3D INTERATIVA (CLIQUE NA FACE)"));
        _studio = new MachinePreviewStudio();
        _studio.FaceClicked += OnStudioFaceClicked;
        _studio.VoxelToggled += OnStudioVoxelToggled;
        box.AddChild(_studio);

        var quickPortBtns = MakeButtonRow(3);
        quickPortBtns.AddChild(MakeButton("Padrão O→L", ApplyDefaultWestEastPorts,
            "Substitui as portas do rascunho por uma entrada no Oeste e uma saída no Leste."));
        quickPortBtns.AddChild(MakeButton("Limpar Portas", ClearDraftPorts,
            "Remove todas as portas da máquina (0 portas é permitido para blocos estruturais/decorativos)."));
        quickPortBtns.AddChild(MakeButton("Encher Voxels", () => { FillAllSolidVoxels(); SyncStudioAndPortsList(); },
            "Preenche novamente todos os cubos da caixa X × Y × Z (desfaz recortes do pincel Voxel)."));
        box.AddChild(quickPortBtns);

        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("ESSENCIAL"));

        _machineNameEdit = MakeLineEdit(
            "Nome da máquina (ex: T1 Cutter, Prensa)",
            "Nome identificador da máquina.\nExemplo: T10 Drill, Dual Assembler, T1 Cutter.");
        box.AddChild(_machineNameEdit);
        _machineColor = new PieceColorEditor(new Color(0.28f, 0.44f, 0.68f));
        _machineColor.Changed += () => { _machineForm.MarkDirty(); SyncStudioAndPortsList(); };
        box.AddChild(_machineColor);

        var sizeGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        sizeGrid.AddThemeConstantOverride("h_separation", 4);
        _machineSizeX = MakeSpinBox(1, 24, 1, 2, "X:", "Largura da máquina em células da grade (eixo Oeste → Leste).");
        _machineSizeY = MakeSpinBox(1, 24, 1, 1, "Y:", "Altura da máquina em andares/voxels (1 = piso único).");
        _machineSizeZ = MakeSpinBox(1, 24, 1, 2, "Z:", "Profundidade da máquina em células (eixo Norte → Sul).");
        _machineSizeX.ValueChanged += _ => OnMachineSizeChanged();
        _machineSizeY.ValueChanged += _ => OnMachineSizeChanged();
        _machineSizeZ.ValueChanged += _ => OnMachineSizeChanged();
        sizeGrid.AddChild(_machineSizeX);
        sizeGrid.AddChild(_machineSizeY);
        sizeGrid.AddChild(_machineSizeZ);
        box.AddChild(sizeGrid);

        _machineSpeedSpin = MakeSpinBox(0.01, 1000, 0.01, 1.0, "Veloc.: ",
            "Multiplicador de velocidade da máquina.\nExemplo: 1.0 = velocidade normal | 2.0 = executa receitas na metade do tempo.");
        box.AddChild(_machineSpeedSpin);

        _machineBuildCostEdit = MakeLineEdit(
            "Custo construção (ex.: 1.5K, 2e6 ou 500K, plate:10)",
            "Custo único para construir a máquina (pode ficar VAZIO).\nSe colocar apenas um número (ex.: 1500, 1.5K, 2e6), ele será usado como o preço em dinheiro da máquina.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nPara itens ou custos mistos, use recurso:qtd separados por vírgula.\nExemplos: 1.2K | 2.5M, steel:10 | money:1e6, circuit:4");
        box.AddChild(_machineBuildCostEdit);

        _machineTagsEdit = MakeLineEdit(
            "Tags (ex: @cutter, @smelter)",
            "Etiquetas de classe da máquina.\nPermite que uma receita aponte para '@cutter' e aceite qualquer tier de cortador.");
        box.AddChild(_machineTagsEdit);

        // Limites e comportamentos menos frequentes ficam na seção avançada recolhida.
        var limGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        limGrid.AddThemeConstantOverride("h_separation", 4);
        _machineMaxPlotSpin = MakeSpinBox(0, 10000, 1, 0, "Máx/Plot:",
            "Limite máximo de unidades desta máquina na plot (0 = sem limite).\nExemplo: 6 para máquinas com cap fixo por terreno.");
        _machineObjectsSpin = MakeSpinBox(0, int.MaxValue, 1, 1, "Objetos ", "Consumo do limite de objetos da fábrica.");
        _machineSupportCheck = new CheckBox { Text = "Exige apoio no piso", ButtonPressed = true,
            TooltipText = "Exige apoio sob a base ao posicionar esta máquina. O terreno e as plataformas definem os apoios disponíveis." };
        limGrid.AddChild(_machineMaxPlotSpin);
        limGrid.AddChild(_machineObjectsSpin);
        adv.AddChild(limGrid);
        adv.AddChild(_machineSupportCheck);
        _machineAllowedRecipes = MakeLineEdit("Receitas permitidas", "Separe IDs ou marcadores por vírgula. Vazio permite todas as receitas compatíveis.");
        _machineBlockedRecipes = MakeLineEdit("Receitas bloqueadas", "Separe IDs ou marcadores por vírgula.");
        adv.AddChild(_machineAllowedRecipes);
        adv.AddChild(_machineBlockedRecipes);

        _machineOpCostEdit = MakeLineEdit(
            "Gastos/s operação (vazio ou power:10, steam:2)",
            "Gasto contínuo por segundo enquanto a máquina opera (pode ficar VAZIO).\nFormato: recurso:taxa/s.\nExemplos: power:15 | steam:4, heat:2");
        adv.AddChild(_machineOpCostEdit);

        var ptRow = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _machinePassThroughCheck = new CheckBox
        {
            Text = "Processamento em travessia",
            TooltipText = "A máquina transforma o item durante a travessia. Defina as entradas e saídas da receita nas portas que a máquina usa.",
            FocusMode = Control.FocusModeEnum.None
        };
        _machineSharedPtCheck = new CheckBox
        {
            Text = "Travessia compartilhada",
            TooltipText = "Permite que 1 única máquina física Pass-Through processe múltiplas receitas diferentes ao mesmo tempo até encher sua capacidade.\nExemplo: 1 Cutter atendendo 2 linhas leves juntas.",
            FocusMode = Control.FocusModeEnum.None
        };
        ptRow.AddChild(_machinePassThroughCheck);
        ptRow.AddChild(_machineSharedPtCheck);
        adv.AddChild(ptRow);

        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("Portas da máquina"));
        _portsList = MakeItemList(100, "Os IDs das portas também aparecem nas receitas.");
        BindStandardSelection(_portsList, OnDraftPortSelectionChanged);
        box.AddChild(_portsList);
        var portActions = MakeButtonRow(2);
        portActions.AddChild(MakeButton("Remover porta", RemoveSelectedDraftPort,
            "Apaga as portas selecionadas, seus caminhos de entrada e suas posições na ordem de saída."));
        portActions.AddChild(MakeButton("Priorizar saída", PrioritizeSelectedOutput,
            "Coloca a saída selecionada em primeiro na ordem padrão."));
        box.AddChild(portActions);
        _portConfigTitle = MakeTitle("Configuração para novas portas");
        box.AddChild(_portConfigTitle);

        var portOptGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        portOptGrid.AddThemeConstantOverride("h_separation", 4);
        _portChannelOpt = MakeEnumOption<FlowChannel>(
            "Canal das portas criadas pela prévia 3D ou em lote.");
        _portMaxRateSpin = MakeSpinBox(0, 100000, 0, 0, "Cap(/s):",
            "Volumes por segundo. Os tipos que usam esta porta dividem a vazão. Use 0 para sem limite.");
        _portMaxRateSpin.AllowGreater = true;
        portOptGrid.AddChild(_portChannelOpt);
        portOptGrid.AddChild(_portMaxRateSpin);
        box.AddChild(portOptGrid);

        var portFlagsGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _portRequiredCheck = new CheckBox
        {
            Text = "Obrigatória",
            TooltipText = "Avisa na validação se a máquina ficar com esta porta desconectada.",
            ButtonPressed = false,
            FocusMode = Control.FocusModeEnum.None
        };
        _portAirCaptureCheck = new CheckBox
        {
            Text = "Captura Aérea",
            TooltipText = "Permite que esta porta pegue itens caindo do ar em queda livre balística (ex.: funis e containers abertos).",
            ButtonPressed = false,
            FocusMode = Control.FocusModeEnum.None
        };
        portFlagsGrid.AddChild(_portRequiredCheck);
        portFlagsGrid.AddChild(_portAirCaptureCheck);
        box.AddChild(portFlagsGrid);

        _dropSightScope = new Label { Name = "EscopoVisaoQueda", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        box.AddChild(_dropSightScope);
        var dropSightRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        dropSightRow.AddThemeConstantOverride("separation", 4);
        _portMaxDropSightSpin = MakeSpinBox(-1, int.MaxValue, 1, -1, "Visão queda: ",
            "Altura máxima de queda em blocos. −1 indica sem limite e 0 indica a mesma altura. Uma regra da fábrica pode definir outro limite para um receptor.");
        _portMaxDropSightSpin.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _applyDropSightSelectedButton = MakeButton("Só visão", ApplyDropSightToSelectedPorts,
            "Aplica a visão de queda às saídas indicadas acima. Salvar alterações grava o valor no projeto.");
        _applyDropSightSelectedButton.Disabled = true;
        dropSightRow.AddChild(_portMaxDropSightSpin);
        dropSightRow.AddChild(_applyDropSightSelectedButton);
        box.AddChild(dropSightRow);
        var editingActions = MakeButtonRow(2);
        _applyPortButton = MakeButton("Aplicar à porta", ApplyDraftPortSettings,
            "Copia todos os campos para as portas selecionadas. Ao trocar de porta ou salvar, só os campos que você editou são aplicados.");
        _applyPortButton.Disabled = true;
        editingActions.AddChild(_applyPortButton);
        editingActions.AddChild(MakeButton("Usar em novas", () =>
        {
            int height = (int)_machineForm.ReadNumber(_portMaxDropSightSpin);
            _usePortTemplate = true;
            _portsList.DeselectAll();
            _machineForm.LoadIntegerSelection(_portMaxDropSightSpin, [height]);
            UpdatePortSelection();
        }, "Mantém os campos como configuração para as próximas portas."));
        box.AddChild(editingActions);

        // Campos avançados de portas, buffers e distribuição.
        adv.AddChild(new HSeparator());
        adv.AddChild(MakeTitle("Opções avançadas de porta"));
        adv.AddChild(new Label
        {
            Text = "Para usar regras diferentes na mesma face, crie uma entrada e uma saída separadas.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
        _portCustomChannelEdit = MakeLineEdit(
            "Canal custom. opcional (ex: torque)",
            "ID de canal customizado (criado na aba Plot) para a próxima porta.\nDeixe vazio para usar o canal padrão acima.");
        adv.AddChild(_portCustomChannelEdit);

        adv.AddChild(new Label { Text = "Itens permitidos", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        _portFilterEdit = MakeLineEdit(
            "Todos os itens deste canal",
            "Separe os itens ou marcadores @ por vírgula. Vazio aceita todos os itens do canal.");
        adv.AddChild(_portFilterEdit);
        _portBlockedItemsEdit = MakeLineEdit("Itens bloqueados (opcional)",
            "Itens ou marcadores @ que esta porta sempre rejeita, separados por vírgula.");
        adv.AddChild(_portBlockedItemsEdit);

        _portMultiItemCheck = new CheckBox
        {
            Text = "Vários tipos ao mesmo tempo",
            TooltipText = "A porta pode receber ou enviar tipos diferentes na mesma operação. Todos dividem a vazão configurada.",
            ButtonPressed = false,
            FocusMode = Control.FocusModeEnum.None
        };
        adv.AddChild(_portMultiItemCheck);
        AddPortBatchControls(adv);

        adv.AddChild(MakeTitle("Buffers (posições e conteúdo inicial)"));
        _machineBuffers = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 82),
            PlaceholderText = "p1 | 3 | copper:1, iron:1\nfila | 1 | - | out-2",
            TooltipText = "Use nome | capacidade em volumes, seguido de conteúdo inicial e saída opcional. Use - como conteúdo para começar vazio."
        };
        adv.AddChild(_machineBuffers);
        adv.AddChild(MakeTitle("Distribuição das saídas"));
        _machineOutputDistOpt = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Prioridade envia sempre pela 1ª saída compatível da lista. Alternar (RoundRobin) divide igualmente entre as saídas conectadas."
        };
        _machineOutputDistOpt.AddItem("Prioridade (1ª saída compatível)");
        _machineOutputDistOpt.AddItem("Alternar entre saídas (RoundRobin)");
        DescribeOptions(_machineOutputDistOpt,
            "Envia pela primeira saída que aceita o item. A saída mantém a prioridade se estiver cheia.",
            "Distribui o fluxo entre as saídas compatíveis conectadas, na ordem cadastrada.");
        adv.AddChild(_machineOutputDistOpt);
        adv.AddChild(MakeTitle("Prioridade / ordem das saídas"));
        _machineOutputPriority = MakeLineEdit(
            "out-2; out-1",
            "Liste todas as alternativas em ordem, separadas por ponto e vírgula. Uma entrada compatível mantém a saída escolhida mesmo se estiver lotada. Uma saída fixada na receita continua valendo.");
        adv.AddChild(_machineOutputPriority);
        adv.AddChild(MakeTitle("Destino de cada porta de entrada"));
        _machinePaths = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 82),
            PlaceholderText = "in-1 | posição | p1\nin-2 | saída | out-1\nin-3 | retirar | p1 | 1 | out-1",
            TooltipText = "Para retirar parte de cada pilha, informe entrada | retirar | posição | unidades | saída do restante. Use prioridade como saída para seguir a ordem configurada."
        };
        adv.AddChild(_machinePaths);
        adv.AddChild(new Label
        {
            Text = "Para retornar pela mesma porta, use uma porta bidirecional e repita seu ID. Exemplo io-1 | saída | io-1.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });

        _machineLayout.FooterBox.AddChild(_machineForm.Actions);
        WireDirtyTracking(_machineForm, _machineNameEdit, _machineSizeX, _machineSizeY, _machineSizeZ, _machineSpeedSpin,
            _machineBuildCostEdit, _machineTagsEdit, _machineMaxPlotSpin, _machineObjectsSpin, _machineSupportCheck,
            _machineAllowedRecipes, _machineBlockedRecipes, _machineOpCostEdit, _machinePassThroughCheck,
            _machineSharedPtCheck, _machineBuffers, _machineOutputDistOpt, _machineOutputPriority, _machinePaths);

        ResetPortSettings();
        FillAllSolidVoxels();
        SyncStudioAndPortsList();
        return _machineLayout.Root;
    }

    public Control BuildRecipesTab()
    {
        _recipeLayout = new CatalogFormLayout("TabReceitas", "Filtrar receitas por nome, máquina ou tag…");
        var header = _recipeLayout.HeaderBox;
        var box = _recipeLayout.EssentialBox;
        var adv = _recipeLayout.AdvancedBox;

        header.AddChild(MakeTitle("RECEITAS CADASTRADAS"));
        _recipeLayout.SearchEdit.TextChanged += _ => RefreshRecipesList();
        header.AddChild(_recipeLayout.SearchEdit);
        _recipesList = MakeItemList(95, "Clique em uma receita para carregar e editar abaixo.");
        header.AddChild(_recipesList);

        _recipeForm = new CatalogForm(header, "receita", "Nova receita", () => { ClearRecipeForm(); _recipeNameEdit.GrabFocus(); },
            () => _recipeForm.Duplicate(_recipeNameEdit, _recipesList, _session.Catalog.Recipes), SaveRecipeFromForm, DeleteSelectedRecipe);
        _recipeForm.BindSelection(_recipesList, OnRecipeSelected, ClearRecipeForm);

        _recipeNameEdit = MakeLineEdit(
            "Nome da receita (ex: Fundir Ferro, Gerador)",
            "Nome identificador desta transformação/receita.\nExemplo: Fundir Barra de Titânio.");
        box.AddChild(_recipeNameEdit);

        box.AddChild(MakeTitle("Tempo por ciclo (s)"));
        _recipeTime = MakeLineEdit("2 ou 1e-8", "Use segundos, com ponto ou vírgula decimal. A notação científica também é aceita.");
        _recipeTime.Text = "2";
        box.AddChild(_recipeTime);

        _recipeMachineRefEdit = MakeLineEdit(
            "Máquina ou @tag (ex: smelter ou @cutter)",
            "Nome exato da máquina OU @tag de máquinas que podem executar esta receita.\nExemplos: t10 smelter | @cutter");
        box.AddChild(_recipeMachineRefEdit);

        _recipeInputsEdit = MakeLineEdit(
            "Entradas: item:qtd, @tag:qtd (vazio=extração)",
            "Itens consumidos por ciclo (deixe VAZIO para extração primária, como brocas ou fazendas).\nExemplo: iron ore:2, coal:1");
        box.AddChild(_recipeInputsEdit);

        _recipeOutputsEdit = MakeLineEdit(
            "Saídas: item:qtd (vazio=sink/gerador)",
            "Itens produzidos por ciclo (deixe VAZIO para incineradores/lixeiras ou geradores puros).\nExemplo: iron plate:2, slag:0.5");
        box.AddChild(_recipeOutputsEdit);
        _recipePreserveStacks = new CheckBox
        {
            Text = "Manter produtos empilhados",
            TooltipText = "Agrupa os produtos dos ciclos feitos com as unidades recebidas juntas. O tempo continua sendo cobrado por ciclo."
        };
        box.AddChild(_recipePreserveStacks);

        // Posições, portas de saída específicas, custos operacionais extras e tags ficam em Avançado.
        adv.AddChild(MakeTitle("Posições de entrada da receita"));
        _recipePositions = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 82),
            PlaceholderText = "p1 | copper | 1\np2 | iron | 1",
            TooltipText = "Uma linha por posição. Informe posição | item | quantidade. A máquina espera pelos itens na frente de cada fila."
        };
        adv.AddChild(_recipePositions);
        adv.AddChild(MakeTitle("Portas de saída da receita"));
        adv.AddChild(new Label
        {
            Text = "Use o ID da porta mostrado em Máquinas. Repita o ID para enviar vários produtos pela mesma face.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
        _recipeOutputPorts = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 58),
            PlaceholderText = "copper plate | out-1\nslag | out-2",
            TooltipText = "Uma linha por produto no formato item | ID da porta. Para compartilhar uma face, repita o mesmo ID e ative Vários tipos ao mesmo tempo na porta."
        };
        adv.AddChild(_recipeOutputPorts);

        _recipeOpCostsEdit = MakeLineEdit(
            "Gastos op. extras (vazio ou power:5, heat:1)",
            "Gasto operacional adicional por segundo desta receita (opcional).\nExemplo: power:10, heat:2");
        adv.AddChild(_recipeOpCostsEdit);

        _recipeOpOutputsEdit = MakeLineEdit(
            "Gerações op. (vazio ou power:50)",
            "Recurso operacional gerado por segundo (opcional, útil para geradores/caldeiras).\nExemplo: power:50");
        adv.AddChild(_recipeOpOutputsEdit);

        _recipeTagsEdit = MakeLineEdit(
            "Tags da receita (ex: @corte, @t10)",
            "Etiquetas opcionais para filtrar ou organizar receitas.\nExemplo: @smelting, @tier10");
        adv.AddChild(_recipeTagsEdit);

        _recipeLayout.FooterBox.AddChild(_recipeForm.Actions);
        WireDirtyTracking(_recipeForm, _recipeNameEdit, _recipeTime, _recipeMachineRefEdit, _recipeInputsEdit,
            _recipeOutputsEdit, _recipePreserveStacks, _recipePositions, _recipeOutputPorts,
            _recipeOpCostsEdit, _recipeOpOutputsEdit, _recipeTagsEdit);
        return _recipeLayout.Root;
    }

    public void RefreshLists()
    {
        if (_itemsList is null) return;
        if (_formCatalog != _session.Catalog)
        {
            _formCatalog = _session.Catalog;
            ClearItemForm();
            ClearMachineForm();
            ClearRecipeForm();
        }

        RefreshItemsList();
        RefreshMachinesList();
        RefreshRecipesList();
    }

    public bool TrySaveItem() => _itemForm?.TriggerSave() ?? false;
    public bool TrySaveMachine() => _machineForm?.TriggerSave() ?? false;
    public bool TrySaveRecipe() => _recipeForm?.TriggerSave() ?? false;

    private static bool MatchesSearch(string? query, string displayName, string id, IEnumerable<string> tags)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        string q = query.Trim();
        return displayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshItemsList()
    {
        if (_itemsList is null) return;
        string? query = _itemLayout?.SearchEdit.Text;
        _itemsList.Clear();
        foreach (var item in _session.Catalog.Items.Values.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (!MatchesSearch(query, item.DisplayName, item.Id, item.Tags.Values)) continue;
            string rawMark = item.IsRawResource ? " [Raw]" : "";
            string packageMark = item.Package is { } package ? $" · {package.Quantity} por volume" : "";
            string valueMark = CompactNumberParser.FormatCostSummary(item.UnitValue, item.ResourceValues, showZeroMoney: true);
            int idx = _itemsList.AddItem($"{item.DisplayName} · {item.ChannelId} · {valueMark}{rawMark}{packageMark}");
            _itemsList.SetItemMetadata(idx, item.Id);
            if (_itemForm.SelectedIds.Contains(item.Id))
            {
                _itemsList.Select(idx, single: false);
                if (item.Id == _itemForm.Id && _itemForm.SelectionChanged(_session.Catalog.Items)) OnItemSelected(idx);
            }
        }
    }

    private void RefreshMachinesList()
    {
        if (_machinesList is null) return;
        string? query = _machineLayout?.SearchEdit.Text;
        _machinesList.Clear();
        foreach (var m in _session.Catalog.Machines.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (!MatchesSearch(query, m.DisplayName, m.Id, m.Tags.Values)) continue;
            string voxMark = m.HasCustomVoxelMask ? " [Vox]" : "";
            var (mMoney, mOthers) = CompactNumberParser.SplitMoneyFromCosts(m.PurchasePrice, m.BuildCost);
            string costText = CompactNumberParser.FormatCostSummary(mMoney, mOthers, showZeroMoney: false);
            string priceMark = costText.Length > 0 ? $" · {costText}" : "";
            int idx = _machinesList.AddItem($"{m.DisplayName} · {m.Size.X}x{m.Size.Y}x{m.Size.Z} · {m.Ports.Count}p{priceMark}{voxMark}");
            _machinesList.SetItemMetadata(idx, m.Id);
            if (_machineForm.SelectedIds.Contains(m.Id))
            {
                _machinesList.Select(idx, single: false);
                if (m.Id == _machineForm.Id && _machineForm.SelectionChanged(_session.Catalog.Machines)) OnMachineSelected(idx);
            }
        }
    }

    private void RefreshRecipesList()
    {
        if (_recipesList is null) return;
        string? query = _recipeLayout?.SearchEdit.Text;
        _recipesList.Clear();
        foreach (var r in _session.Catalog.Recipes.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (!MatchesSearch(query, r.DisplayName, r.Id, r.Tags.Values.Append(r.MachineReference))) continue;
            int idx = _recipesList.AddItem($"{r.DisplayName} ({r.MachineReference}, {r.DurationSeconds:0.##}s)");
            _recipesList.SetItemMetadata(idx, r.Id);
            if (_recipeForm.SelectedIds.Contains(r.Id))
            {
                _recipesList.Select(idx, single: false);
                if (r.Id == _recipeForm.Id && _recipeForm.SelectionChanged(_session.Catalog.Recipes)) OnRecipeSelected(idx);
            }
        }
    }

    // A prévia lê o valor numérico. Aplicar o texto do SpinBox durante a carga pode trazer a dimensão anterior.
    private GridCoord3D CurrentDraftSize => new((int)_machineSizeX.Value, (int)_machineSizeY.Value, (int)_machineSizeZ.Value);

    private void OnMachineSizeChanged()
    {
        var sz = CurrentDraftSize;
        // Uma caixa cheia acompanha a nova dimensão. Máscaras esculpidas preservam seus recortes.
        bool wasFull = _draftSolidVoxels.Count == _draftVoxelSize.X * _draftVoxelSize.Y * _draftVoxelSize.Z;
        var box = new BoundingBox3D(GridCoord3D.Zero, sz);
        _draftSolidVoxels.RemoveWhere(v => !box.Contains(v));
        if (wasFull || _draftSolidVoxels.Count == 0) FillAllSolidVoxels();
        _draftVoxelSize = sz;

        RemoveDraftPorts(p => !_draftSolidVoxels.Contains(p.LocalOffset));
        SyncStudioAndPortsList();
    }

    private void FillAllSolidVoxels()
    {
        _draftSolidVoxels.Clear();
        var sz = CurrentDraftSize;
        _draftVoxelSize = sz;
        for (int y = 0; y < sz.Y; y++)
            for (int z = 0; z < sz.Z; z++)
                for (int x = 0; x < sz.X; x++)
                    _draftSolidVoxels.Add(new GridCoord3D(x, y, z));
    }

    private void OnStudioFaceClicked(GridCoord3D voxel, Direction3D face, StudioToolMode mode)
    {
        if (mode == StudioToolMode.ToggleBelt)
        {
            bool alreadyMarked = _draftPorts.Any(p => p.LocalOffset == voxel && p.Face == face && p.IsBeltInput);
            SetBeltInputs([new TransportPort(voxel, face)], !alreadyMarked);
            SyncStudioAndPortsList();
            return;
        }
        if (mode == StudioToolMode.EditPort)
        {
            var indices = Enumerable.Range(0, _draftPorts.Count)
                .Where(index => _draftPorts[index].LocalOffset == voxel && _draftPorts[index].Face == face).ToArray();
            if (indices.Length == 0)
            {
                _reportError("Esta face ainda não tem porta. Use Entrada, Saída ou Dupla para criar uma.");
                return;
            }
            int index = indices.Contains(SelectedDraftPortIndex) ? SelectedDraftPortIndex : indices[0];
            SelectDraftPort(index);
            if (_machineScroll is not null)
                Callable.From(() => _machineScroll.EnsureControlVisible(_portsList)).CallDeferred();
            if (indices.Length > 1)
                _reportError("Esta face tem mais de uma porta. Escolha na lista a entrada ou a saída que quer editar.");
            return;
        }
        if (mode == StudioToolMode.RemovePort)
        {
            if (RemoveDraftPorts(p => p.LocalOffset == voxel && p.Face == face)) SyncStudioAndPortsList();
            return;
        }

        if (!_draftSolidVoxels.Contains(voxel)) return;

        var dir = mode switch
        {
            StudioToolMode.AddInput  => PortDirection.Input,
            StudioToolMode.AddOutput => PortDirection.Output,
            _                        => PortDirection.Bidirectional
        };

        AddDraftPorts([new TransportPort(voxel, face)], dir);
        SyncStudioAndPortsList();
    }

    private int AddDraftPorts(IEnumerable<TransportPort> faces, PortDirection direction, bool skipExisting = false)
    {
        string prefix = direction switch
        {
            PortDirection.Input  => "in",
            PortDirection.Output => "out",
            _                    => "io"
        };

        var fields = ReadPortFields();
        int height = (int)_machineForm.ReadNumber(_portMaxDropSightSpin);
        var ids = _draftPorts.Concat(_machineOverlay?.Ports ?? []).Select(port => port.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var channel = fields.Channel;
        var customChannel = fields.CustomChannel.Trim();
        string channelId = TagSet.NormalizeId(customChannel.Length > 0 ? customChannel : channel.ToString());
        var occupied = _draftPorts.Where(port => port.ChannelId == channelId &&
            (port.Direction == direction || port.Direction == PortDirection.Bidirectional))
            .ToLookup(port => new TransportPort(port.LocalOffset, port.Face));
        int nextNum = 1;
        int added = 0;
        foreach (var face in faces.Distinct())
        {
            if (skipExisting && occupied.Contains(face))
            {
                foreach (var port in occupied[face]) _ensurePorts.Add(port.Id);
                continue;
            }
            string id;
            do { id = $"{prefix}-{nextNum++}"; } while (!ids.Add(id));
            _draftPorts.Add(CreateDraftPort(id, face.Cell, face.Face, direction, fields, newDropSight: height >= 0 ? height : null));
            added++;
        }
        return added;
    }

    private void SetBeltInputs(IReadOnlyCollection<TransportPort> faces, bool enabled)
    {
        int count = 0;
        for (int i = 0; i < _draftPorts.Count; i++)
        {
            var port = _draftPorts[i];
            if (port.Direction == PortDirection.Output || !faces.Contains(new TransportPort(port.LocalOffset, port.Face))) continue;
            _draftPorts[i] = port.WithBeltInput(enabled);
            _beltEdits.Add(port.Id);
            count++;
        }
        _reportError(count == 0 ? "Primeiro crie uma entrada nessa face."
            : $"{count} entrada(s) marcada(s) como {(enabled ? "esteira" : "comum")}.");
    }

    private void AddPortBatchControls(VBoxContainer box)
    {
        const int dropSightAction = 5;
        box.AddChild(MakeTitle("Portas em lote"));
        var action = BatchOption("Criar entradas", "Criar saídas", "Criar bidirecionais", "Travessia direta", "Processar receitas",
            "Definir visão de queda (saídas)", "Marcar entradas como esteira", "Desmarcar entradas de esteira");
        action.TooltipText = "Escolha como criar ou alterar as portas da seleção. As ações de edição incluem as portas internas já cadastradas.";
        DescribeOptions(action,
            "Cria portas de entrada nas faces externas selecionadas.",
            "Cria portas de saída nas faces externas selecionadas.",
            "Cria portas que podem receber e enviar pela mesma face externa.",
            "Configura as entradas selecionadas para enviar itens diretamente às saídas pela ordem cadastrada.",
            "Remove a travessia direta simples das entradas selecionadas para disponibilizá-las às receitas. Mantém os caminhos que usam buffer.",
            "Ajusta quantos blocos abaixo as saídas selecionadas podem alcançar.",
            "Permite que as entradas selecionadas recebam de peças cuja regra exige uma entrada de esteira.",
            "Retira das entradas selecionadas a marca que permite receber de saídas que exigem esteira.");
        var face = BatchOption("Todas as direções", "Norte", "Leste", "Sul", "Oeste", "Cima", "Baixo");
        face.TooltipText = "Filtra pela direção da face na peça. Criações em lote usam a superfície. Edições também alcançam portas internas.";
        DescribeOptions(face, "Inclui faces em qualquer direção dentro da faixa.",
            "Seleciona faces voltadas ao norte local, no sentido −Z.", "Seleciona faces voltadas ao leste local, no sentido +X.",
            "Seleciona faces voltadas ao sul local, no sentido +Z.", "Seleciona faces voltadas ao oeste local, no sentido −X.",
            "Seleciona faces superiores, inclusive portas internas já cadastradas.", "Seleciona faces inferiores, inclusive portas internas já cadastradas.");
        var axis = BatchOption("Peça inteira", "Faixa em X (Oeste–Leste)", "Faixa em Y (Baixo–Cima)", "Faixa em Z (Norte–Sul)");
        axis.TooltipText = "Use uma faixa de coordenadas locais para limitar o lote a uma parte da peça.";
        DescribeOptions(axis, "Aplica o filtro de faces em toda a peça.",
            "Limita a seleção às colunas X, do oeste ao leste local.",
            "Limita a seleção aos andares Y, de baixo para cima.",
            "Limita a seleção às colunas Z, do norte ao sul local.");
        var range = MakeButtonRow(2);
        var first = MakeSpinBox(0, 23, 1, 0, "De ", "Primeira camada local, contando a partir de zero.");
        var last = MakeSpinBox(0, 23, 1, 0, "Até ", "Última camada local, incluída na seleção.");
        var firstLayer = new FormNumber(first);
        var lastLayer = new FormNumber(last);
        range.AddChild(first);
        range.AddChild(last);
        var rangeFields = new VBoxContainer { Visible = false };
        rangeFields.AddChild(new Label { Text = "Camadas da peça, começando em 0", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        rangeFields.AddChild(range);
        axis.ItemSelected += selected => rangeFields.Visible = selected > 0;
        var batchDropSight = MakeSpinBox(-1, int.MaxValue, 1, -1, "Visão queda: ",
            "Altura máxima de queda das saídas na direção e faixa escolhidas. Uma edição pendente é aplicada ao salvar a máquina. Use -1 para sem limite ou 0 para mesma altura. Misto indica saídas com valores diferentes.");
        var dropSight = new FormNumber(batchDropSight);
        batchDropSight.Visible = false;
        action.ItemSelected += selected =>
        {
            batchDropSight.Visible = selected == dropSightAction;
            _loadBatchDropSight?.Invoke(false);
        };
        face.ItemSelected += _ => _loadBatchDropSight?.Invoke(false);
        axis.ItemSelected += _ => _loadBatchDropSight?.Invoke(false);
        first.ValueChanged += _ => _loadBatchDropSight?.Invoke(false);
        last.ValueChanged += _ => _loadBatchDropSight?.Invoke(false);
        box.AddChild(action);
        box.AddChild(batchDropSight);
        box.AddChild(face);
        box.AddChild(axis);
        box.AddChild(rangeFields);
        box.AddChild(MakeButton("Aplicar às faces", () => Apply(), "Executa a ação na direção e na faixa escolhidas. Use Salvar alterações para gravar na máquina."));
        _applyPendingBatchDropSight = () =>
            action.Selected != dropSightAction || !dropSight.TryReadEditedInteger(out _) || Apply();
        _loadBatchDropSight = reset =>
        {
            if (!reset && dropSight.TryReadEditedInteger(out _)) return;
            int start = (int)first.Value;
            int end = (int)last.Value;
            dropSight.LoadIntegerSelection(DropSightValues(_draftPorts.Where(p => p.Direction != PortDirection.Input &&
                    (face.Selected == 0 || p.Face == (Direction3D)(face.Selected - 1)) &&
                    InRange(p.LocalOffset, start, end))));
        };
        return;

        bool Apply()
        {
            int start = (int)firstLayer.Read();
            int end = (int)lastLayer.Read();
            if (axis.Selected > 0 && start > end)
            {
                _reportError("O início da faixa deve ser menor ou igual ao fim.");
                return false;
            }
            var directions = face.Selected == 0 ? Enum.GetValues<Direction3D>() : [(Direction3D)(face.Selected - 1)];
            bool createsPorts = action.Selected < 3;
            // A superfície limita a criação automática. As edições partem das portas já cadastradas.
            var selectedFaces = createsPorts
                ? _draftSolidVoxels.Where(cell => InRange(cell, start, end)).OrderBy(cell => cell.X).ThenBy(cell => cell.Y).ThenBy(cell => cell.Z)
                    .SelectMany(cell => directions.Select(direction => new TransportPort(cell, direction)))
                    .Where(port => port.IsExternalTo(_draftSolidVoxels)).ToArray()
                : _draftPorts.Where(port => InRange(port.LocalOffset, start, end) && directions.Contains(port.Face))
                    .Select(port => new TransportPort(port.LocalOffset, port.Face)).ToArray();
            if (selectedFaces.Length == 0)
            {
                _reportError(createsPorts ? "A seleção não contém faces externas da máquina."
                    : "A seleção não contém portas cadastradas nessa direção e faixa.");
                return false;
            }

            if (createsPorts)
            {
                var direction = action.Selected switch
                {
                    0 => PortDirection.Input,
                    1 => PortDirection.Output,
                    _ => PortDirection.Bidirectional
                };
                int added = AddDraftPorts(selectedFaces, direction, skipExisting: true);
                _reportError(added > 0 ? $"{added} porta(s) criada(s)." : "A seleção já tem essas portas para o canal escolhido.");
            }
            else if (action.Selected is 6 or 7)
                SetBeltInputs(selectedFaces.ToHashSet(), action.Selected == 6);
            else if (action.Selected == dropSightAction)
            {
                ApplyEditedPortFields();
                int entered = (int)dropSight.Read();
                var faceSet = selectedFaces.ToHashSet();
                int updated = SetDropSight(_draftPorts.Where(port => faceSet.Contains(new TransportPort(port.LocalOffset, port.Face))), entered);
                if (updated == 0)
                {
                    _reportError("Nenhuma porta de saída encontrada na seleção.");
                    return false;
                }
                dropSight.LoadIntegerSelection([entered]);
                _reportError($"Visão de queda atualizada em {updated} saída(s).");
            }
            else
            {
                try { SetBatchInputPaths(selectedFaces.ToHashSet(), toOutputs: action.Selected == 3); }
                catch (Exception ex) when (ex is FormatException or ArgumentException) { _reportError(ex.Message); }
            }
            SyncStudioAndPortsList();
            return true;
        }

        bool InRange(GridCoord3D cell, int start, int end)
        {
            if (axis.Selected == 0) return true;
            int coordinate = axis.Selected switch { 1 => cell.X, 2 => cell.Y, _ => cell.Z };
            return coordinate >= start && coordinate <= end;
        }

        static OptionButton BatchOption(params string[] choices)
        {
            var option = new OptionButton { ClipText = true, FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 40) };
            foreach (string choice in choices) option.AddItem(choice);
            return option;
        }
    }

    private void SetBatchInputPaths(IReadOnlySet<TransportPort> faces, bool toOutputs)
    {
        var inputs = _draftPorts.Where(port => port.Direction != PortDirection.Output &&
            faces.Contains(new TransportPort(port.LocalOffset, port.Face))).ToArray();
        if (inputs.Length == 0) throw new ArgumentException("Crie as portas de entrada na seleção primeiro.");
        var paths = ParseMachinePaths(_machinePaths.Text).ToDictionary(path => TagSet.NormalizeId(path.InputPortId));
        if (toOutputs)
        {
            var order = ReadMachinePriority();
            var outputs = _draftPorts.Where(port => port.Direction != PortDirection.Input &&
                (order.Length == 0 || order.Contains(port.Id, StringComparer.OrdinalIgnoreCase))).ToArray();
            if (inputs.Any(input => !outputs.Any(output => output.ChannelId == input.ChannelId)))
                throw new ArgumentException("Cada entrada precisa de uma saída do mesmo canal na lista de prioridade.");
            if (order.Length == 0) _machineOutputPriority.Text = string.Join("; ", outputs.Select(port => port.Id));
            foreach (var input in inputs)
            {
                paths[input.Id] = new MachinePortPath(input.Id, UseOutputPriority: true);
                _editedPaths.Add(input.Id);
                _recipeInputs.Remove(input.Id);
            }
        }
        else
        {
            foreach (var input in inputs)
            {
                if (paths.TryGetValue(input.Id, out var path) && path.BufferId is null) paths.Remove(input.Id);
                _editedPaths.Remove(input.Id);
                _recipeInputs.Add(input.Id);
            }
        }
        _machinePaths.Text = FormatMachinePaths(paths.Values);
        _reportError(toOutputs ? $"{inputs.Length} entrada(s) em travessia direta." : $"{inputs.Length} entrada(s) disponíveis para receitas.");
    }

    private void ClearDraftPorts()
    {
        _draftPorts.Clear();
        _machinePaths.Text = "";
        _machineOutputPriority.Text = "";
        SyncStudioAndPortsList();
    }

    private bool RemoveDraftPorts(Predicate<PortDef> matches)
    {
        var removed = _draftPorts.Where(port => matches(port)).Select(port => port.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removed.Count == 0) return false;

        _draftPorts.RemoveAll(port => removed.Contains(port.Id));
        // O destino declarado na linha pertence à porta de entrada que inicia o caminho.
        _machinePaths.Text = string.Join("\n", _machinePaths.Text.Split('\n')
            .Where(row => !removed.Contains(TagSet.NormalizeId(row.Split('|', 2)[0]))));
        _machineOutputPriority.Text = string.Join("; ", _machineOutputPriority.Text
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(id => !removed.Contains(TagSet.NormalizeId(id))));
        return true;
    }

    private void OnStudioVoxelToggled(GridCoord3D voxel)
    {
        if (_draftSolidVoxels.Contains(voxel))
        {
            if (_draftSolidVoxels.Count <= 1)
            {
                _reportError("A máquina precisa manter pelo menos 1 voxel sólido.");
                return;
            }
            _draftSolidVoxels.Remove(voxel);
            RemoveDraftPorts(p => p.LocalOffset == voxel);
        }
        else
        {
            _draftSolidVoxels.Add(voxel);
        }

        SyncStudioAndPortsList();
    }

    private void ApplyDefaultWestEastPorts()
    {
        var sz = CurrentDraftSize;
        var left = new GridCoord3D(0, 0, 0);
        var right = new GridCoord3D(sz.X - 1, 0, 0);
        _draftSolidVoxels.Add(left);
        _draftSolidVoxels.Add(right);

        _draftPorts.Clear();
        _machinePaths.Text = "";
        _machineOutputPriority.Text = "";
        _draftPorts.Add(new PortDef("in-1", left, Direction3D.West, PortDirection.Input, (FlowChannel)_portChannelOpt.Selected));
        _draftPorts.Add(new PortDef("out-1", right, Direction3D.East, PortDirection.Output, (FlowChannel)_portChannelOpt.Selected));
        SyncStudioAndPortsList();
    }

    private void SyncStudioAndPortsList()
    {
        ApplyPendingPortDropSight();
        var directInputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in ParseMachinePaths(_machinePaths.Text))
                if (path.UseOutputPriority || path.OutputPortId is not null) directInputs.Add(TagSet.NormalizeId(path.InputPortId));
        }
        catch (FormatException) { directInputs.Clear(); }

        var selectedIds = _portsList is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : _portsList.GetSelectedItems()
                .Where(idx => idx >= 0 && idx < _portsList.ItemCount)
                .Select(idx => _portsList.GetItemMetadata(idx).AsString())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _portsList?.Clear();
        if (_portsList is not null)
        {
            foreach (var p in _draftPorts)
            {
                string req = p.Required ? "*" : "";
                string cap = double.IsFinite(p.MaxRatePerSecond) ? $" {p.MaxRatePerSecond:0.#}/s" : "";
                string direct = directInputs.Contains(p.Id) ? " · Travessia direta" : "";
                string items = p.ItemFilter.Whitelist.Count == 0
                    ? "Qualquer item" : string.Join(", ", p.ItemFilter.Whitelist);
                string direction = p.Direction switch
                {
                    PortDirection.Input => "Entrada",
                    PortDirection.Output => "Saída",
                    _ => "Entrada e saída"
                };
                int index = _portsList.ItemCount;
                string sightMark = p.MaxDropSightHeight.HasValue ? $" · queda≤{p.MaxDropSightHeight.Value}" : "";
                if (p.IsBeltInput) direction += " de esteira";
                _portsList.AddItem($"{p.Id}{req} · {direction} · {TransportEditorTab.FaceName(p.Face)} {p.LocalOffset}{sightMark} · {items}");
                _portsList.SetItemMetadata(index, p.Id);
                if (p.ItemFilter.Blacklist.Count > 0) items += " · Exceto " + string.Join(", ", p.ItemFilter.Blacklist);
                _portsList.SetItemTooltip(index, $"{items} ({p.ChannelId}{cap}){direct}" +
                    (p.AcceptsMultipleItems ? " · Vários tipos ao mesmo tempo" : "") +
                    (p.MaxDropSightHeight.HasValue ? $" · Visão de queda <= {p.MaxDropSightHeight.Value}" : ""));
                if (selectedIds.Contains(p.Id)) _portsList.Select(index, single: false);
            }
            UpdatePortSelection();
        }
        _loadBatchDropSight?.Invoke(false);
        _studio?.UpdatePreview(CurrentDraftSize, _draftSolidVoxels, _draftPorts, _machineColor.CustomColor, directInputs);
    }

    private int SelectedDraftPortIndex => _portsList?.GetSelectedItems().FirstOrDefault(-1) ?? -1;

    private void SelectDraftPort(int index)
    {
        bool updated = ApplyEditedPortFields();
        _portsList.DeselectAll();
        _portsList.Select(index, single: true);
        _portsList.EnsureCurrentIsVisible();
        _usePortTemplate = false;
        LoadPortFields(_draftPorts[index]);
        if (updated) SyncStudioAndPortsList();
        else UpdatePortSelection();
    }

    private void OnDraftPortSelectionChanged()
    {
        bool updated = ApplyEditedPortFields();
        _usePortTemplate = false;
        int index = SelectedDraftPortIndex;
        if (index >= 0) LoadPortFields(_draftPorts[index]);
        if (updated) SyncStudioAndPortsList();
        else UpdatePortSelection();
    }

    private void LoadPortFields(PortDef port)
    {
        _portChannelOpt.Select((int)port.Channel);
        _portCustomChannelEdit.Text = port.CustomChannelId ?? "";
        _machineForm.LoadNumber(_portMaxRateSpin, double.IsFinite(port.MaxRatePerSecond) ? port.MaxRatePerSecond : 0);
        _portFilterEdit.Text = string.Join(", ", port.ItemFilter.Whitelist);
        _portBlockedItemsEdit.Text = string.Join(", ", port.ItemFilter.Blacklist);
        _portRequiredCheck.ButtonPressed = port.Required;
        _portAirCaptureCheck.ButtonPressed = port.CapturesAirborne;
        _portMultiItemCheck.ButtonPressed = port.AcceptsMultipleItems;
        _loadedPortFields = ReadPortFields();
    }

    private void UpdatePortSelection()
    {
        var selected = _portsList?.GetSelectedItems() ?? [];
        _portFieldTargets = selected.Select(i => _draftPorts[i].Id).ToArray();
        if (selected.Length == 0) _loadedPortFields = null;
        _applyPortButton.Disabled = selected.Length == 0;
        _applyPortButton.Text = selected.Length > 1 ? $"Aplicar ({selected.Length} portas)" : "Aplicar à porta";
        var outputs = DropSightTargets().ToArray();
        bool template = _usePortTemplate || (selected.Length == 0 && outputs.Length == 0);
        _dropSightScope.Visible = _portMaxDropSightSpin.Visible = template || outputs.Length > 0;
        _dropSightScope.Text = template ? "Visão da próxima saída" : selected.Length == 0 ? "Visão de todas as saídas" : "Visão das saídas selecionadas";
        _applyDropSightSelectedButton.Visible = outputs.Length > 0;
        _applyDropSightSelectedButton.Disabled = outputs.Length == 0;
        if (!template) _machineForm.LoadIntegerSelection(_portMaxDropSightSpin, DropSightValues(outputs));
        _portConfigTitle.Text = selected.Length switch
        {
            0 => "Configuração para novas portas",
            1 => $"Editando {_draftPorts[selected[0]].Id}",
            _ => $"Editando {selected.Length} portas selecionadas"
        };
    }

    private IEnumerable<PortDef> DropSightTargets() => _draftPorts.Where(port => !_usePortTemplate && port.Direction != PortDirection.Input &&
        (_portFieldTargets.Length == 0 || _portFieldTargets.Contains(port.Id, StringComparer.OrdinalIgnoreCase)));

    private IEnumerable<int> DropSightValues(IEnumerable<PortDef> ports)
    {
        foreach (var port in ports)
        {
            if (_overlayDropSight is not null && _overlayDropSight.Contains(port.Id) && !_dropEdits.Contains(port.Id))
            {
                foreach (int height in _overlayDropSight[port.Id]) yield return height;
            }
            else yield return port.MaxDropSightHeight ?? -1;
        }
    }

    private int SetDropSight(IEnumerable<PortDef> targets, int height)
    {
        var ids = targets.Where(port => port.Direction != PortDirection.Input).Select(port => port.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int? limit = height >= 0 ? height : null;
        for (int i = 0; i < _draftPorts.Count; i++)
        {
            var port = _draftPorts[i];
            if (!ids.Contains(port.Id)) continue;
            _draftPorts[i] = port.WithMaxDropSightHeight(limit);
            _dropEdits.Add(port.Id);
        }
        return ids.Count;
    }

    private bool ApplyPendingPortDropSight(bool applyDisplayedValue = false)
    {
        var targets = DropSightTargets().ToArray();
        if (targets.Length == 0) return false;
        bool edited = _machineForm.TryReadEditedInteger(_portMaxDropSightSpin, out int height);
        if (!edited && !applyDisplayedValue) return false;
        SetDropSight(targets, height);
        _machineForm.LoadNumber(_portMaxDropSightSpin, height);
        return true;
    }

    private readonly record struct PortFields(FlowChannel Channel, string CustomChannel, double Rate,
        string AllowedItems, string BlockedItems, bool Required, bool CapturesAirborne, bool MultipleItems);

    private PortFields ReadPortFields() => new(
        (FlowChannel)_portChannelOpt.Selected, _portCustomChannelEdit.Text, _machineForm.ReadNumber(_portMaxRateSpin),
        _portFilterEdit.Text, _portBlockedItemsEdit.Text, _portRequiredCheck.ButtonPressed,
        _portAirCaptureCheck.ButtonPressed, _portMultiItemCheck.ButtonPressed);

    private static PortDef CreateDraftPort(string id, GridCoord3D cell, Direction3D face, PortDirection direction,
        PortFields fields, PortDef? previous = null, PortFields? loaded = null, int? newDropSight = null)
    {
        // A seleção múltipla mostra os campos de uma só porta. As outras podem ter configurações diferentes.
        var original = loaded.HasValue ? previous : null;
        return new PortDef(id, cell, face, direction,
            original is not null && fields.Channel == loaded?.Channel ? original.Channel : fields.Channel,
            original is not null && fields.Rate == loaded?.Rate ? original.MaxRatePerSecond :
                fields.Rate > 0 ? fields.Rate : double.PositiveInfinity,
            original is not null && fields.Required == loaded?.Required ? original.Required : fields.Required,
            new TagFilter(
                original is not null && fields.AllowedItems == loaded?.AllowedItems ? original.ItemFilter.Whitelist : ParseCsvTokens(fields.AllowedItems),
                original is not null && fields.BlockedItems == loaded?.BlockedItems ? original.ItemFilter.Blacklist : ParseCsvTokens(fields.BlockedItems)),
            original is not null && fields.CapturesAirborne == loaded?.CapturesAirborne ? original.CapturesAirborne : fields.CapturesAirborne,
            previous is { CapturesAirborne: true } ? previous.CaptureHeight : 2,
            original is not null && fields.CustomChannel == loaded?.CustomChannel ? original.CustomChannelId : fields.CustomChannel,
            original is not null && fields.MultipleItems == loaded?.MultipleItems ? original.AcceptsMultipleItems : fields.MultipleItems,
            previous is null ? newDropSight : previous.MaxDropSightHeight,
            previous?.IsBeltInput ?? false);
    }

    private bool ApplyEditedPortFields(bool copyAll = false)
    {
        bool dropEdited = ApplyPendingPortDropSight(copyAll);
        if (_portFieldTargets.Length == 0) return dropEdited;
        var fields = ReadPortFields();
        var loaded = copyAll ? null : _loadedPortFields;
        if (!copyAll && (loaded is null || fields == loaded)) return dropEdited;
        for (int i = 0; i < _draftPorts.Count; i++)
        {
            var port = _draftPorts[i];
            if (!_portFieldTargets.Contains(port.Id, StringComparer.OrdinalIgnoreCase)) continue;
            _draftPorts[i] = CreateDraftPort(port.Id, port.LocalOffset, port.Face, port.Direction, fields, port, loaded);
            if (copyAll) _copiedPortFields.Add(port.Id);
        }
        _loadedPortFields = fields;
        return true;
    }

    private void ResetPortSettings()
    {
        _portsList.DeselectAll();
        _usePortTemplate = false;
        _portFieldTargets = [];
        _loadedPortFields = null;
        _portChannelOpt.Select((int)FlowChannel.Solid);
        _portCustomChannelEdit.Text = "";
        _machineForm.LoadNumber(_portMaxRateSpin, 0);
        _portFilterEdit.Text = "";
        _portBlockedItemsEdit.Text = "";
        _portRequiredCheck.ButtonPressed = false;
        _portAirCaptureCheck.ButtonPressed = false;
        _portMultiItemCheck.ButtonPressed = false;
        _portMaxDropSightSpin.Suffix = "";
        _machineForm.LoadNumber(_portMaxDropSightSpin, -1);
    }

    private void ApplyDraftPortSettings()
    {
        var selected = _portsList.GetSelectedItems();
        if (!ApplyEditedPortFields(copyAll: true)) return;
        SyncStudioAndPortsList();
        _reportError(selected.Length == 1
            ? $"Porta {_draftPorts[selected[0]].Id} atualizada no rascunho da máquina."
            : $"{selected.Length} portas atualizadas no rascunho da máquina.");
    }

    private void ApplyDropSightToSelectedPorts()
    {
        int entered = (int)_machineForm.ReadNumber(_portMaxDropSightSpin);
        int updated = SetDropSight(DropSightTargets(), entered);
        _machineForm.LoadNumber(_portMaxDropSightSpin, entered);
        SyncStudioAndPortsList();
        _reportError(updated > 0
            ? $"Visão de queda aplicada a {updated} saída(s)."
            : "Selecione ao menos uma porta de saída ou bidirecional.");
    }

    private void OnItemSelected(long index)
    {
        string id = _itemsList.GetItemMetadata((int)index).AsString();
        if (!_session.Catalog.Items.TryGetValue(id, out var item)) return;

        _itemForm.SuppressDirty = true;
        try
        {
            _itemForm.SetEditing(item.Id, item.DisplayName, item);
            _itemForm.RememberSelection(_session.Catalog.Items);
            _itemNameEdit.Text = item.DisplayName;
            _itemChannelOpt.Selected = (int)item.Channel;
            _itemCustomChannelEdit.Text = item.CustomChannelId ?? "";
            _itemValueEdit.Text = CompactNumberParser.FormatCostExpression(item.UnitValue, item.ResourceValues, emptyWhenZero: false);
            _itemRawCheck.ButtonPressed = item.IsRawResource;
            _itemTagsEdit.Text = string.Join(", ", item.Tags.Values);
            _packageItemEdit.Text = item.Package?.ItemId ?? "";
            _itemForm.LoadNumber(_packageQuantity, item.Package?.Quantity ?? 5);
            UpdateItemAdvancedCount();
        }
        finally { _itemForm.SuppressDirty = false; }
    }

    private bool SaveItemFromForm()
    {
        try
        {
            string name = _itemNameEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Informe o nome do item.");

            string contentId = TagSet.NormalizeId(_packageItemEdit.Text);
            if (contentId.Length > 0 && !_session.Catalog.Items.ContainsKey(contentId))
                throw new ArgumentException($"Cadastre primeiro o item contido '{contentId}'.");
            var (itemMoneyValue, itemResourceValues) = CompactNumberParser.ParseCostExpression(_itemValueEdit.Text);
            string? previousId = _itemForm.Id;
            string newId = _itemForm.IdForSave(name);
            if (!string.Equals(previousId, newId, StringComparison.OrdinalIgnoreCase) && _session.Catalog.Items.ContainsKey(newId))
                throw new ArgumentException("Já existe um item cadastrado com esse nome.");

            var item = new ItemDef(
                id: newId,
                displayName: name,
                channel: (FlowChannel)_itemChannelOpt.Selected,
                unitValue: itemMoneyValue,
                tags: ParseCsvTokens(_itemTagsEdit.Text),
                isRawResource: _itemRawCheck.ButtonPressed,
                customChannelId: _itemCustomChannelEdit.Text,
                package: contentId.Length == 0 ? null : new PackageContents(contentId, (int)_itemForm.ReadNumber(_packageQuantity)),
                resourceValues: itemResourceValues);
            if (_itemForm.IsMultiple && _itemForm.LoadedDefinition is ItemDef itemBefore)
            {
                _session.ReplaceCatalogBatch(_itemForm.SelectedIds.Select(id => CatalogEdits.Item(itemBefore, item,
                    _session.Catalog.Items[id])).ToArray());
                _itemForm.ClearDirty();
                UpdateItemAdvancedCount();
                return true;
            }
            _itemForm.LoadedDefinition = item;
            _session.UpsertItem(item, previousId);
            _itemForm.SetEditing(item.Id, item.DisplayName, item);
            UpdateItemAdvancedCount();
            return true;
        }
        catch (Exception ex) { _reportError($"Item inválido: {ex.Message}"); return false; }
    }

    private void ClearItemForm()
    {
        _itemForm.SuppressDirty = true;
        try
        {
            _itemForm.SetEditing(null);
            _itemsList.DeselectAll();
            _itemNameEdit.Text = "";
            _itemChannelOpt.Selected = 0;
            _itemCustomChannelEdit.Text = "";
            _itemValueEdit.Text = "0";
            _itemRawCheck.ButtonPressed = false;
            _itemTagsEdit.Text = "";
            _packageItemEdit.Text = "";
            _itemForm.LoadNumber(_packageQuantity, 5);
            UpdateItemAdvancedCount();
        }
        finally { _itemForm.SuppressDirty = false; }
    }

    private void UpdateItemAdvancedCount()
    {
        int count = 0;
        if (!string.IsNullOrWhiteSpace(_itemCustomChannelEdit.Text)) count++;
        if (_itemRawCheck.ButtonPressed) count++;
        if (!string.IsNullOrWhiteSpace(_packageItemEdit.Text)) count++;
        _itemLayout?.SetAdvancedCount(count);
    }

    private void DeleteSelectedItem()
    {
        if (_itemForm.Id is { } id && _session.Catalog.Items.TryGetValue(id, out var item))
            ConfirmDeletion(item.DisplayName, () => { if (_session.DeleteItem(id)) ClearItemForm(); });
    }

    private void OnMachineSelected(long index)
    {
        string id = _machinesList.GetItemMetadata((int)index).AsString();
        if (!_session.Catalog.Machines.TryGetValue(id, out var m)) return;

        _machineForm.SuppressDirty = true;
        try
        {
            _machineForm.SetEditing(m.Id, m.DisplayName, m);
            var selected = _machineForm.RememberSelection(_session.Catalog.Machines);
            ResetMachineOverlay(selected);
            m = _machineOverlay ?? m;
            _machineNameEdit.Text = m.DisplayName;
            _machineColor.LoadColor(m.ColorHex);
            _machineForm.LoadNumber(_machineSizeX, m.Size.X);
            _machineForm.LoadNumber(_machineSizeY, m.Size.Y);
            _machineForm.LoadNumber(_machineSizeZ, m.Size.Z);
            _machineForm.LoadNumber(_machineSpeedSpin, m.SpeedMultiplier);
            _machinePassThroughCheck.ButtonPressed = m.IsPassThrough;
            _draftPassThrough = m.PassThrough;
            _machineSharedPtCheck.ButtonPressed = m.SupportsMultiRecipePassThrough;
            _machineForm.LoadNumber(_machineMaxPlotSpin, m.MaxCountPerPlot ?? 0);
            _machineForm.LoadNumber(_machineObjectsSpin, m.ObjectCount);
            _machineSupportCheck.ButtonPressed = m.RequiresFloorSupport;
            _machineAllowedRecipes.Text = string.Join(", ", m.AllowedRecipes.Whitelist);
            _machineBlockedRecipes.Text = string.Join(", ", m.AllowedRecipes.Blacklist);
            _machineTagsEdit.Text = string.Join(", ", m.Tags.Values);

            var (mMoneyLoad, mOthersLoad) = CompactNumberParser.SplitMoneyFromCosts(m.PurchasePrice, m.BuildCost);
            _machineBuildCostEdit.Text = CompactNumberParser.FormatCostExpression(mMoneyLoad, mOthersLoad, emptyWhenZero: true);
            _machineOpCostEdit.Text = FormatQuantities(m.OperatingCosts);
            _machineBuffers.Text = string.Join("\n", m.Buffers.Values.Select(buffer =>
            {
                string initial = buffer.InitialItems is { Count: > 0 } stored
                    ? string.Join(", ", stored.Select(item => $"{item.ItemId}:{item.Quantity}")) : "-";
                string line = $"{buffer.Id} | {buffer.Capacity}";
                if (buffer.ReleasePortId is { } output) return $"{line} | {initial} | {output}";
                return initial == "-" ? line : $"{line} | {initial}";
            }));
            _machineOutputPriority.Text = string.Join("; ", m.OutputPriority);
            _machineOutputDistOpt.Selected = m.OutputDistribution == OutputDistribution.RoundRobin ? 1 : 0;
            _machinePaths.Text = FormatMachinePaths(m.InputPaths.Values);

            _draftSolidVoxels.Clear();
            _draftVoxelSize = m.Size;
            foreach (var v in m.EnumerateLocalVoxels()) _draftSolidVoxels.Add(v);

            _draftPorts.Clear();
            ResetPortSettings();
            _draftPorts.AddRange(m.Ports);
            _loadBatchDropSight?.Invoke(true);
            _studio.LoadPaint(m.Paint);
            SyncStudioAndPortsList();
            UpdateMachineAdvancedCount();
        }
        finally { _machineForm.SuppressDirty = false; }
    }

    private void RemoveSelectedDraftPort()
    {
        var selected = _portsList.GetSelectedItems().Select(index => _draftPorts[index].Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (RemoveDraftPorts(port => selected.Contains(port.Id))) SyncStudioAndPortsList();
    }

    private void PrioritizeSelectedOutput()
    {
        var selected = _portsList.GetSelectedItems();
        if (selected.Length == 0 || _draftPorts[selected[0]].Direction == PortDirection.Input)
        {
            _reportError("Selecione uma saída na lista de portas.");
            return;
        }

        string id = _draftPorts[selected[0]].Id;
        var order = ReadMachinePriority();
        var alternatives = order.Length > 0 ? order : _draftPorts
            .Where(port => port.Direction != PortDirection.Input).Select(port => port.Id);
        _machineOutputPriority.Text = string.Join("; ", alternatives.Where(output => !string.Equals(id, output, StringComparison.OrdinalIgnoreCase)).Prepend(id));
        _reportError($"Saída {id} em primeiro na ordem padrão.");
    }

    private bool SaveMachineFromForm()
    {
        try
        {
            string name = _machineNameEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Informe o nome da máquina.");

            if (ApplyEditedPortFields()) SyncStudioAndPortsList();
            var size = new GridCoord3D((int)_machineForm.ReadNumber(_machineSizeX),
                (int)_machineForm.ReadNumber(_machineSizeY), (int)_machineForm.ReadNumber(_machineSizeZ));
            if (_applyPendingBatchDropSight?.Invoke() == false) return false;
            var (purchasePrice, buildCosts) = CompactNumberParser.ParseCostExpression(_machineBuildCostEdit.Text);
            var opCosts = ParseQuantities(_machineOpCostEdit.Text, allowEmpty: true);
            int maxPerPlot = (int)_machineForm.ReadNumber(_machineMaxPlotSpin);

            var boxVol = size.X * size.Y * size.Z;
            IEnumerable<GridCoord3D>? mask = _draftSolidVoxels.Count < boxVol ? _draftSolidVoxels.ToList() : null;

            PassThroughSpec? ptSpec = null;
            if (_machinePassThroughCheck.ButtonPressed)
            {
                if (_draftPassThrough is { } saved &&
                    _draftPorts.Any(port => port.Id == saved.InputPortId && port.Direction != PortDirection.Output) &&
                    _draftPorts.Any(port => port.Id == saved.OutputPortId && port.Direction != PortDirection.Input))
                {
                    ptSpec = saved;
                }
                else
                {
                    var firstIn = _draftPorts.FirstOrDefault(p => p.Direction != PortDirection.Output);
                    var firstOut = _draftPorts.FirstOrDefault(p => p.Direction != PortDirection.Input);
                    if (firstIn is not null && firstOut is not null)
                        ptSpec = new PassThroughSpec(firstIn.Id, firstOut.Id);
                }
            }

            string? previousId = _machineForm.Id;
            string newId = _machineForm.IdForSave(name);
            if (!string.Equals(previousId, newId, StringComparison.OrdinalIgnoreCase) && _session.Catalog.Machines.ContainsKey(newId))
                throw new ArgumentException("Já existe uma máquina cadastrada com esse nome.");

            var machine = new MachineDef(
                id: newId,
                size: size,
                displayName: name,
                speedMultiplier: _machineForm.ReadNumber(_machineSpeedSpin),
                powerUsage: 0.0,
                ports: _draftPorts,
                buildCost: buildCosts,
                tags: ParseCsvTokens(_machineTagsEdit.Text),
                allowedRecipes: new TagFilter(ParseCsvTokens(_machineAllowedRecipes.Text), ParseCsvTokens(_machineBlockedRecipes.Text)),
                isPassThrough: _machinePassThroughCheck.ButtonPressed,
                requiresFloorSupport: _machineSupportCheck.ButtonPressed,
                occupiedLocalVoxels: mask,
                passThrough: ptSpec,
                purchasePrice: purchasePrice,
                operatingCosts: opCosts,
                maxCountPerPlot: maxPerPlot > 0 ? maxPerPlot : null,
                supportsMultiRecipePassThrough: _machineSharedPtCheck.ButtonPressed,
                objectCount: (int)_machineForm.ReadNumber(_machineObjectsSpin),
                buffers: ParseMachineBuffers(_machineBuffers.Text),
                inputPaths: ParseMachinePaths(_machinePaths.Text),
                outputPriority: ReadMachinePriority(),
                outputDistribution: _machineOutputDistOpt.Selected == 1 ? OutputDistribution.RoundRobin : OutputDistribution.FirstCompatible,
                colorHex: _machineColor.ColorHex,
                paint: _studio.Paint.Select(entry => new VoxelPaint(entry.Key, entry.Value)));

            if (_machineOverlay is { } overlay)
            {
                var edited = _machineForm.SelectedIds.Select(id => CatalogEdits.Machine(overlay, machine,
                    _session.Catalog.Machines[id], _dropEdits, _beltEdits, _ensurePorts, _copiedPortFields,
                    _editedPaths, _recipeInputs, _studio.PaintEdits)).ToArray();
                _session.ReplaceCatalogBatch(edited);
                _machineForm.ClearDirty();
                UpdateMachineAdvancedCount();
                return true;
            }
            _machineForm.LoadedDefinition = machine;
            _session.UpsertMachine(machine, previousId);
            _machineForm.SetEditing(machine.Id, machine.DisplayName, machine);
            UpdateMachineAdvancedCount();
            SyncStudioAndPortsList();
            return true;
        }
        catch (Exception ex) { _reportError($"Máquina inválida: {ex.Message}"); return false; }
    }

    private void ClearMachineForm()
    {
        _machineForm.SuppressDirty = true;
        try
        {
            ResetMachineOverlay([]);
            _machineForm.SetEditing(null);
            _machinesList.DeselectAll();
            _machineNameEdit.Text = "";
            _machineColor.LoadColor(null);
            _machineBuffers.Text = "";
            _machinePaths.Text = "";
            _machineOutputPriority.Text = "";
            if (_machineOutputDistOpt is not null) _machineOutputDistOpt.Selected = 0;
            _machineForm.LoadNumber(_machineSizeX, 2);
            _machineForm.LoadNumber(_machineSizeY, 1);
            _machineForm.LoadNumber(_machineSizeZ, 2);
            _machineForm.LoadNumber(_machineSpeedSpin, 1);
            _machineBuildCostEdit.Text = "";
            _machineOpCostEdit.Text = "";
            _machinePassThroughCheck.ButtonPressed = false;
            _draftPassThrough = null;
            _machineSharedPtCheck.ButtonPressed = false;
            _machineForm.LoadNumber(_machineMaxPlotSpin, 0);
            _machineForm.LoadNumber(_machineObjectsSpin, 1);
            _machineSupportCheck.ButtonPressed = true;
            _machineAllowedRecipes.Text = "";
            _machineBlockedRecipes.Text = "";
            _machineTagsEdit.Text = "";
            _draftPorts.Clear();
            ResetPortSettings();
            _loadBatchDropSight?.Invoke(true);
            _studio.LoadPaint(null);
            FillAllSolidVoxels();
            SyncStudioAndPortsList();
            UpdateMachineAdvancedCount();
        }
        finally { _machineForm.SuppressDirty = false; }
    }

    private void UpdateMachineAdvancedCount()
    {
        int count = 0;
        if (_machineMaxPlotSpin.Value > 0) count++;
        if ((int)_machineObjectsSpin.Value != 1) count++;
        if (!_machineSupportCheck.ButtonPressed) count++;
        if (!string.IsNullOrWhiteSpace(_machineAllowedRecipes.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_machineBlockedRecipes.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_machineOpCostEdit.Text)) count++;
        if (_machinePassThroughCheck.ButtonPressed) count++;
        if (_machineSharedPtCheck.ButtonPressed) count++;
        if (!string.IsNullOrWhiteSpace(_machineBuffers.Text)) count++;
        if (_machineOutputDistOpt.Selected != 0) count++;
        if (!string.IsNullOrWhiteSpace(_machineOutputPriority.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_machinePaths.Text)) count++;
        _machineLayout?.SetAdvancedCount(count);
    }

    private void ResetMachineOverlay(MachineDef[] selected)
    {
        _machineOverlay = selected.Length > 1 ? CatalogEdits.OverlayMachines(selected) : null;
        _overlayDropSight = _machineOverlay is { } overlay ? CatalogEdits.MachineDropHeights(overlay, selected) : null;
        _dropEdits.Clear();
        _beltEdits.Clear();
        _ensurePorts.Clear();
        _copiedPortFields.Clear();
        _editedPaths.Clear();
        _recipeInputs.Clear();
    }

    private void DeleteSelectedMachine()
    {
        if (_machineForm.Id is { } id && _session.Catalog.Machines.TryGetValue(id, out var machine))
            ConfirmDeletion(machine.DisplayName, () => { if (_session.DeleteMachine(id)) ClearMachineForm(); });
    }

    private void OnRecipeSelected(long index)
    {
        string id = _recipesList.GetItemMetadata((int)index).AsString();
        if (!_session.Catalog.Recipes.TryGetValue(id, out var r)) return;

        _recipeForm.SuppressDirty = true;
        try
        {
            _recipeForm.SetEditing(r.Id, r.DisplayName, r);
            _recipeForm.RememberSelection(_session.Catalog.Recipes);
            _recipeNameEdit.Text = r.DisplayName;
            _recipeTime.Text = r.DurationSeconds.ToString(CultureInfo.InvariantCulture);
            _recipePreserveStacks.ButtonPressed = r.PreserveStacks;
            _recipeMachineRefEdit.Text = r.MachineReference;
            _recipeTagsEdit.Text = string.Join(", ", r.Tags.Values);
            _recipeInputsEdit.Text = FormatQuantities(r.Inputs);
            _recipeOutputsEdit.Text = FormatQuantities(r.Outputs);
            _recipeOpCostsEdit.Text = FormatQuantities(r.OperatingCosts);
            _recipeOpOutputsEdit.Text = FormatQuantities(r.OperatingOutputs);
            _recipePositions.Text = string.Join("\n", r.InputPositions.Select(position => $"{position.BufferId} | {position.ItemId} | {position.Quantity}"));
            _recipeOutputPorts.Text = string.Join("\n", r.OutputPorts.Select(entry => $"{entry.Key} | {entry.Value}"));
            UpdateRecipeAdvancedCount();
        }
        finally { _recipeForm.SuppressDirty = false; }
    }

    private bool SaveRecipeFromForm()
    {
        try
        {
            string name = _recipeNameEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Informe o nome da receita.");

            string machineRef = _recipeMachineRefEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(machineRef))
                throw new ArgumentException("Informe a máquina ou @tag da receita.");

            var inputs = ParseQuantities(_recipeInputsEdit.Text, allowEmpty: true);
            var outputs = ParseQuantities(_recipeOutputsEdit.Text, allowEmpty: true);
            var opCosts = ParseQuantities(_recipeOpCostsEdit.Text, allowEmpty: true);
            var opOutputs = ParseQuantities(_recipeOpOutputsEdit.Text, allowEmpty: true);
            var positions = ParseRows(_recipePositions.Text, 3, 3)
                .Select(row => new RecipePosition(row[0], row[1], ParseCount(row[2]))).ToArray();
            if (inputs.Count == 0 && positions.Length > 0)
                inputs = positions.GroupBy(position => TagSet.NormalizeReferenceExpression(position.ItemId, " / "))
                    .ToDictionary(group => group.Key, group => group.Sum(position => (double)position.Quantity));
            var outputPorts = ParseRows(_recipeOutputPorts.Text, 2, 2).ToDictionary(row => row[0], row => row[1]);

            string? previousId = _recipeForm.Id;
            string newId = _recipeForm.IdForSave(name);
            if (!string.Equals(previousId, newId, StringComparison.OrdinalIgnoreCase) && _session.Catalog.Recipes.ContainsKey(newId))
                throw new ArgumentException("Já existe uma receita cadastrada com esse nome.");

            var recipe = new RecipeDef(
                id: newId,
                durationSeconds: ParseRecipeDuration(_recipeTime.Text),
                machineReference: machineRef,
                inputs: inputs,
                outputs: outputs,
                displayName: name,
                extraPower: 0.0,
                tags: ParseCsvTokens(_recipeTagsEdit.Text),
                operatingCosts: opCosts,
                operatingOutputs: opOutputs,
                inputPositions: positions,
                outputPorts: outputPorts,
                preserveStacks: _recipePreserveStacks.ButtonPressed);
            if (_recipeForm.IsMultiple && _recipeForm.LoadedDefinition is RecipeDef recipeBefore)
            {
                _session.ReplaceCatalogBatch(_recipeForm.SelectedIds.Select(id => CatalogEdits.Recipe(recipeBefore, recipe,
                    _session.Catalog.Recipes[id])).ToArray());
                _recipeForm.ClearDirty();
                UpdateRecipeAdvancedCount();
                return true;
            }
            _recipeForm.LoadedDefinition = recipe;
            _session.UpsertRecipe(recipe, previousId);
            _recipeForm.SetEditing(recipe.Id, recipe.DisplayName, recipe);
            UpdateRecipeAdvancedCount();
            return true;
        }
        catch (Exception ex) { _reportError($"Receita inválida: {ex.Message}"); return false; }
    }

    private void ClearRecipeForm()
    {
        _recipeForm.SuppressDirty = true;
        try
        {
            _recipeForm.SetEditing(null);
            _recipesList.DeselectAll();
            _recipeNameEdit.Text = "";
            _recipeTime.Text = "2";
            _recipePreserveStacks.ButtonPressed = false;
            _recipeMachineRefEdit.Text = "";
            _recipeInputsEdit.Text = "";
            _recipeOutputsEdit.Text = "";
            _recipeOpCostsEdit.Text = "";
            _recipeOpOutputsEdit.Text = "";
            _recipeTagsEdit.Text = "";
            _recipePositions.Text = "";
            _recipeOutputPorts.Text = "";
            UpdateRecipeAdvancedCount();
        }
        finally { _recipeForm.SuppressDirty = false; }
    }

    private void UpdateRecipeAdvancedCount()
    {
        int count = 0;
        if (!string.IsNullOrWhiteSpace(_recipePositions.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_recipeOutputPorts.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_recipeOpCostsEdit.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_recipeOpOutputsEdit.Text)) count++;
        if (!string.IsNullOrWhiteSpace(_recipeTagsEdit.Text)) count++;
        _recipeLayout?.SetAdvancedCount(count);
    }

private string[] ReadMachinePriority()
    {
        var items = _machineOutputPriority.Text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (items.Length == 0 && _machineOutputDistOpt?.Selected == 1)
            return _draftPorts.Where(p => p.Direction != PortDirection.Input).Select(p => p.Id).ToArray();
        return items;
    }

    private static double ParseRecipeDuration(string text)
    {
        if (!double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double duration))
            throw new FormatException("Informe o tempo por ciclo em segundos, por exemplo 0,5 ou 1e-8.");
        return duration;
    }

    private static IEnumerable<MachinePortPath> ParseMachinePaths(string text) =>
        ParseRows(text, 2, 5).Select(row => row[1].ToLowerInvariant() switch
        {
            "posição" or "posicao" when row.Length == 3 => new MachinePortPath(row[0], BufferId: row[2]),
            "saída" or "saida" when row.Length == 3 => new MachinePortPath(row[0], OutputPortId: row[2]),
            "prioridade" when row.Length == 2 => new MachinePortPath(row[0], UseOutputPriority: true),
            "retirar" when row.Length == 5 && row[4].Equals("prioridade", StringComparison.OrdinalIgnoreCase) =>
                new MachinePortPath(row[0], BufferId: row[2], UseOutputPriority: true, TakeUnitsPerVolume: ParseCount(row[3])),
            "retirar" when row.Length == 5 =>
                new MachinePortPath(row[0], BufferId: row[2], OutputPortId: row[4], TakeUnitsPerVolume: ParseCount(row[3])),
            _ => throw new FormatException("Use posição, saída, prioridade ou retirar no destino da porta.")
        });

    private static string FormatMachinePaths(IEnumerable<MachinePortPath> paths) =>
        string.Join("\n", paths.Select(path =>
            path.TakeUnitsPerVolume > 0 ? $"{path.InputPortId} | retirar | {path.BufferId} | {path.TakeUnitsPerVolume} | {(path.UseOutputPriority ? "prioridade" : path.OutputPortId)}" :
            path.UseOutputPriority ? $"{path.InputPortId} | prioridade" :
            path.BufferId is { } buffer ? $"{path.InputPortId} | posição | {buffer}" :
            $"{path.InputPortId} | saída | {path.OutputPortId}"));

    private static IEnumerable<string[]> ParseRows(string text, int minFields, int maxFields)
    {
        foreach (string line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', StringSplitOptions.TrimEntries);
            if (fields.Length < minFields || fields.Length > maxFields || fields.Any(string.IsNullOrEmpty))
                throw new FormatException($"Separe os campos da linha '{line}' com |.");
            yield return fields;
        }
    }

    private static int ParseCount(string value) => int.TryParse(value, CultureInfo.InvariantCulture, out int count) && count > 0
        ? count : throw new FormatException($"Use uma quantidade inteira positiva em '{value}'.");

    private static IEnumerable<MachineBuffer> ParseMachineBuffers(string text)
    {
        foreach (var row in ParseRows(text, 2, 4))
        {
            var initial = new List<MachineStoredItem>();
            if (row.Length >= 3 && row[2] != "-")
            {
                foreach (string part in row[2].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = part.LastIndexOf(':');
                    if (colon <= 0) throw new FormatException($"Use item:quantidade em '{part}'.");
                    initial.Add(new MachineStoredItem(part[..colon].Trim(), ParseCount(part[(colon + 1)..])));
                }
            }
            yield return new MachineBuffer(row[0], ParseCount(row[1]), initial, row.Length == 4 ? row[3] : null);
        }
    }

    private void DeleteSelectedRecipe()
    {
        if (_recipeForm.Id is { } id && _session.Catalog.Recipes.TryGetValue(id, out var recipe))
            ConfirmDeletion(recipe.DisplayName, () => { if (_session.DeleteRecipe(id)) ClearRecipeForm(); });
    }

    internal void ConfirmDeletion(string displayName, Action delete)
    {
        var catalog = _session.Catalog;
        _confirmDelete = () => { if (catalog == _session.Catalog) delete(); };
        _deleteDialog.DialogText = $"Excluir \"{displayName}\" do projeto?";
        _deleteDialog.PopupCentered();
    }

    internal static void WireDirtyTracking(CatalogForm form, params Control[] controls)
    {
        foreach (var ctrl in controls)
        {
            switch (ctrl)
            {
                case LineEdit le:
                    le.TextChanged += _ => form.MarkDirty();
                    break;
                case TextEdit te:
                    te.TextChanged += () => form.MarkDirty();
                    break;
                case SpinBox sb:
                    sb.ValueChanged += _ => form.MarkDirty();
                    break;
                case CheckBox cb:
                    cb.Toggled += _ => form.MarkDirty();
                    break;
                case OptionButton ob:
                    ob.ItemSelected += _ => form.MarkDirty();
                    break;
            }
        }
    }

    internal sealed class CatalogForm
    {
        private readonly string _kind;
        private readonly Label _mode;
        private readonly Button _save;
        private readonly Button _saveAndNew;
        private readonly Button _delete;
        private readonly Button _duplicate;
        private readonly Func<bool> _saveAction;
        private readonly Dictionary<SpinBox, FormNumber> _numbers = new();
        private string? _originalName;
        private string _baseModeText = "";
        private object[] _loadedSelection = [];

        public string? Id { get; private set; }
        public object? LoadedDefinition { get; set; }
        public string[] SelectedIds { get; private set; } = [];
        public bool IsMultiple => SelectedIds.Length > 1;
        public bool IsDirty { get; private set; }
        public bool SuppressDirty { get; set; }
        public Control Actions { get; }

        public CatalogForm(VBoxContainer box, string kind, string newLabel, Action startNew, Action duplicate, Func<bool> save, Action delete)
        {
            _kind = kind;
            _saveAction = save;
            _mode = MakeTitle("");
            _mode.MaxLinesVisible = 2;
            box.AddChild(_mode);
            var entryActions = MakeButtonRow(2);
            var newButton = MakeButton(newLabel, startNew, "Abre um formulário vazio.");
            _duplicate = MakeButton($"Duplicar {kind}", duplicate, "Abre uma cópia dos campos atuais para salvar como um novo cadastro.");
            newButton.CustomMinimumSize = _duplicate.CustomMinimumSize = new Vector2(0, 38);
            entryActions.AddChild(newButton);
            entryActions.AddChild(_duplicate);
            box.AddChild(entryActions);

            var actions = MakeButtonRow(3);
            _save = MakeButton("", () => _saveAction(), "Aplica o cadastro ao projeto (atalho: Ctrl+S). O arquivo é gravado automaticamente.");
            _saveAndNew = MakeButton("Salvar e Novo", () => { if (_saveAction()) startNew(); },
                "Salva o cadastro atual e já limpa o formulário para criar o próximo.");
            _delete = MakeButton("Excluir", delete, "Exclui o cadastro selecionado após confirmação.");
            actions.AddChild(_save);
            actions.AddChild(_saveAndNew);
            actions.AddChild(_delete);
            Actions = actions;
            SetEditing(null);
        }

        public bool TriggerSave() => _saveAction();

        public void MarkDirty()
        {
            if (SuppressDirty || IsDirty) return;
            IsDirty = true;
            _mode.Text = $"{_baseModeText} • não salvo";
        }

        public void ClearDirty()
        {
            if (!IsDirty) return;
            IsDirty = false;
            _mode.Text = _baseModeText;
        }

        public void SetEditing(string? id, string? displayName = null, object? definition = null)
        {
            Id = id;
            LoadedDefinition = definition;
            _originalName = displayName;
            IsDirty = false;
            if (id is null) { SelectedIds = []; _loadedSelection = []; }
            else if (!SelectedIds.Contains(id)) SelectedIds = [id];
            _baseModeText = id is null ? $"Criando {_kind}" : IsMultiple ? $"{SelectedIds.Length} selecionados · {displayName}" : $"Editando {_kind} · {displayName}";
            _mode.Text = _baseModeText;
            _mode.TooltipText = id is null ? _mode.Text : $"{_mode.Text}\nID do cadastro: {id}";
            _save.Text = id is null ? $"Criar {_kind}" : "Salvar alterações";
            _delete.Disabled = id is null || IsMultiple;
            _duplicate.Disabled = id is null || IsMultiple;
        }

        public void BindSelection(ItemList list, Action<long> load, Action clear)
        {
            BindStandardSelection(list, Select);
            void Select()
            {
                var indices = list.GetSelectedItems();
                if (indices.Length == 0) { clear(); return; }
                int primary = indices.FirstOrDefault(index => list.GetItemMetadata(index).AsString() == Id, indices[0]);
                var order = indices.Where(index => index != primary).Prepend(primary);
                var ids = order.Select(index => list.GetItemMetadata(index).AsString()).ToArray();
                if (SelectedIds.SequenceEqual(ids)) return;
                SelectedIds = ids;
                load(primary);
            }
        }

        public T[] RememberSelection<T>(IReadOnlyDictionary<string, T> catalog) where T : class
        {
            var definitions = SelectedIds.Select(id => catalog.GetValueOrDefault(id)).OfType<T>().ToArray();
            _loadedSelection = definitions;
            return definitions;
        }

        public bool SelectionChanged<T>(IReadOnlyDictionary<string, T> catalog) where T : class =>
            IsMultiple ? !_loadedSelection.SequenceEqual(SelectedIds.Select(id => catalog.GetValueOrDefault(id))) :
            Id is { } id && !ReferenceEquals(LoadedDefinition, catalog.GetValueOrDefault(id));

        public void Duplicate<T>(LineEdit name, ItemList list, IReadOnlyDictionary<string, T> entries)
        {
            if (Id is null) return;
            string original = name.Text.Trim();
            if (original.Length == 0) original = Id;
            string proposed = $"{original} (cópia)";
            for (int index = 2; entries.ContainsKey(TagSet.NormalizeId(proposed)); index++)
                proposed = $"{original} (cópia {index})";
            SetEditing(null);
            list.DeselectAll();
            name.Text = proposed;
            name.GrabFocus();
            name.SelectAll();
        }

        public void LoadNumber(SpinBox field, double value)
        {
            if (!_numbers.TryGetValue(field, out var number))
            {
                number = new FormNumber(field);
                _numbers.Add(field, number);
            }
            number.Load(value);
        }

        public double ReadNumber(SpinBox field) => _numbers[field].Read();

        public void LoadIntegerSelection(SpinBox field, IEnumerable<int> values) => _numbers[field].LoadIntegerSelection(values);

        public bool TryReadEditedInteger(SpinBox field, out int value) => _numbers[field].TryReadEditedInteger(out value);

        public string IdForSave(string name)
        {
            string id = TagSet.NormalizeId(name);
            // Cadastros importados podem usar um ID diferente do nome exibido.
            return Id is { } current && (IsMultiple || (_originalName is { } original && id == TagSet.NormalizeId(original))) ? current : id;
        }
    }

    internal static void BindStandardSelection(ItemList list, Action selected)
    {
        list.SelectMode = ItemList.SelectModeEnum.Multi;
        list.FocusMode = Control.FocusModeEnum.All;
        list.TooltipText += "\nClique para selecionar um registro. Use Ctrl para adicionar ou tirar, e Shift para selecionar um intervalo.";
        bool pending = false;
        list.ItemSelected += _ => QueueSelection();
        list.MultiSelected += (_, _) => QueueSelection();

        void QueueSelection()
        {
            if (pending) return;
            pending = true;
            // Um gesto com Shift emite um sinal por item. Leia a seleção quando a lista terminar de atualizá-la.
            Callable.From(() =>
            {
                pending = false;
                if (GodotObject.IsInstanceValid(list) && list.IsInsideTree()) selected();
            }).CallDeferred();
        }
    }

    public static List<string> ParseCsvTokens(string raw) =>
        raw.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Where(t => !string.IsNullOrWhiteSpace(t))
           .ToList();

    public static Dictionary<string, double> ParseQuantities(string raw, bool allowEmpty)
    {
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var entries = raw.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var entry in entries)
        {
            int sep = entry.IndexOf(':');
            if (sep <= 0 || sep == entry.Length - 1)
                throw new FormatException($"Formato inválido '{entry}'. Use recurso:quantidade (ex: iron ore:2 ou iron ore:1.5K).");

            string key = entry[..sep].Trim();
            string qtyStr = entry[(sep + 1)..].Trim();
            if (!CompactNumberParser.TryParse(qtyStr, out double qty, allowZero: false))
                throw new FormatException($"Quantidade inválida em '{entry}'. Aceita número, científica (1e6) ou abreviada (1.5K, 2M).");

            dict[key] = dict.GetValueOrDefault(key) + qty;
        }

        if (!allowEmpty && dict.Count == 0)
            throw new ArgumentException("Informe pelo menos um item no formato recurso:quantidade.");

        return dict;
    }

    public static string FormatQuantities(IReadOnlyDictionary<string, double> map) =>
        string.Join(", ", map.Select(kv => $"{kv.Key}:{CompactNumberParser.FormatEditable(kv.Value)}"));

    public static (ScrollContainer Scroll, VBoxContainer Box) CreateScrollTab(string nodeName)
    {
        var scroll = new ScrollContainer
        {
            Name = nodeName,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };

        var margin = new MarginContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        margin.AddThemeConstantOverride("margin_left", 8);
        margin.AddThemeConstantOverride("margin_right", 18);
        margin.AddThemeConstantOverride("margin_top", 8);
        margin.AddThemeConstantOverride("margin_bottom", 8);
        scroll.AddChild(margin);

        var box = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 6);
        margin.AddChild(box);

        return (scroll, box);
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
        TooltipText = tooltip
    };

    private static LineEdit MakeLineEdit(string placeholder, string tooltip) => new()
    {
        PlaceholderText = placeholder,
        TooltipText = tooltip,
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    };

    internal static void DescribeOptions(OptionButton option, params string[] descriptions)
    {
        var popup = option.GetPopup();
        for (int i = 0; i < descriptions.Length; i++) popup.SetItemTooltip(i, descriptions[i]);
    }

    internal static readonly string[] FlowChannelDescriptions =
    [
        "Itens sólidos transportados em volumes, como minério solto ou pilhas.",
        "Líquidos transferidos por portas e peças do canal de fluido.",
        "Gases transferidos por portas e peças do canal de gás.",
        "Energia usada ou gerada pelas máquinas.",
        "Sinais enviados e recebidos pelas portas do canal de sinais."
    ];

    private static OptionButton MakeEnumOption<TEnum>(string tooltip) where TEnum : struct, Enum
    {
        var opt = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            FitToLongestItem = false,
            TooltipText = tooltip
        };
        foreach (var name in Enum.GetNames<TEnum>()) opt.AddItem(name);
        if (typeof(TEnum) == typeof(FlowChannel)) DescribeOptions(opt, FlowChannelDescriptions);
        return opt;
    }

    private static SpinBox MakeSpinBox(double min, double max, double step, double value, string prefix, string tooltip) => new()
    {
        MinValue = min, MaxValue = max, Step = step, Value = value, Prefix = prefix,
        TooltipText = tooltip,
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    };

    private static GridContainer MakeButtonRow(int columns)
    {
        var grid = new GridContainer { Columns = columns, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 4);
        return grid;
    }

    private static Button MakeButton(string text, Action onClick, string tooltip)
    {
        var btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true
        };
        btn.Pressed += onClick;
        return btn;
    }
}
