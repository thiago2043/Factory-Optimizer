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
public sealed class CatalogEditorTabs
{
    private readonly FactorySession _session;
    private readonly Action<string> _reportError;
    private FactoryCatalog? _formCatalog;
    private readonly ConfirmationDialog _deleteDialog;
    private Action? _confirmDelete;

    // Aba Itens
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
    private LineEdit _machineBuildCostEdit = null!;
    private LineEdit _machineOpCostEdit = null!;
    private CheckBox _machinePassThroughCheck = null!;
    private CheckBox _machineSharedPtCheck = null!;
    private MachineDef? _machineDraftSource;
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
    private Button _applyDropSightSelectedButton = null!;

    private readonly List<PortDef> _draftPorts = new();
    private readonly HashSet<GridCoord3D> _draftSolidVoxels = new();
    private GridCoord3D _draftVoxelSize;

    // Aba Receitas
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
        var (scroll, box) = CreateScrollTab("TabItens");

        box.AddChild(MakeTitle("ITENS CADASTRADOS"));
        _itemsList = MakeItemList(120, "Clique em um item cadastrado para carregar nos campos abaixo e editar.");
        _itemsList.ItemSelected += OnItemSelected;
        box.AddChild(_itemsList);

        _itemForm = new CatalogForm(box, "item", "Novo item", () => { ClearItemForm(); _itemNameEdit.GrabFocus(); },
            () => _itemForm.Duplicate(_itemNameEdit, _itemsList, _session.Catalog.Items), SaveItemFromForm, DeleteSelectedItem);

        _itemNameEdit = MakeLineEdit(
            "Nome do item",
            "Nome único do item ou fluido.\nExemplo: Minério de Ferro, Barra de Titânio, Água.");
        box.AddChild(_itemNameEdit);

        _itemChannelOpt = MakeEnumOption<FlowChannel>(
            "Tipo de transporte padrão usado por este item.\nSolid = esteira | Fluid = tubo | Gas = duto | Energy = cabo | Signal = fio lógico.");
        box.AddChild(_itemChannelOpt);

        _itemCustomChannelEdit = MakeLineEdit(
            "Canal próprio (opcional)",
            "Se você criou um canal próprio na aba Plot (ex.: torque, slurry, heat), digite o ID dele aqui.\nDeixe vazio para usar o canal padrão acima.");
        box.AddChild(_itemCustomChannelEdit);

        _itemValueEdit = MakeLineEdit(
            "Valor/Preço (ex.: 25, 1.5K, 2e6 ou 500, gem:5)",
            "Preço de venda ou custo unitário do item (pode ficar VAZIO).\nSe colocar apenas um número, ele será o valor em dinheiro.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nTambém aceita outros recursos no formato recurso:qtd separados por vírgula.\nExemplos: 25 | 1.5K | 2.5e6 | gem:5 | 1.5M, token:10");
        box.AddChild(_itemValueEdit);

        _itemRawCheck = new CheckBox
        {
            Text = "Permitir fornecimento externo",
            TooltipText = "Marque se o item puder entrar de fora da fábrica mesmo quando houver uma receita para produzi-lo. Exemplo: petróleo em uma refinaria com reciclagem."
        };
        box.AddChild(_itemRawCheck);

        _itemTagsEdit = MakeLineEdit(
            "Tags (ex: @ore, @madeira)",
            "Etiquetas para agrupar itens em receitas ou filtros de porta.\nExemplo: @ore, @metal (uma receita com '@ore:2' aceitará qualquer item com esta tag).");
        box.AddChild(_itemTagsEdit);
        box.AddChild(MakeTitle("Embalagem opcional"));
        _packageItemEdit = MakeLineEdit("Item contido", "Informe o nome ou ID do item contido em um volume. Deixe vazio para itens soltos.");
        box.AddChild(_packageItemEdit);
        _packageQuantity = MakeSpinBox(2, 100_000, 1, 5, "Unidades por volume ", "Cadastre também a receita que reúne as unidades em um volume.");
        box.AddChild(_packageQuantity);

        box.AddChild(_itemForm.Actions);

        return scroll;
    }

    public Control BuildMachinesTab()
    {
        var (scroll, box) = CreateScrollTab("TabMaquinas");

        box.AddChild(MakeTitle("MÁQUINAS CADASTRADAS"));
        _machinesList = MakeItemList(95, "Clique em uma máquina para carregar sua prévia 3D, portas e custos.");
        _machinesList.ItemSelected += OnMachineSelected;
        box.AddChild(_machinesList);
        _machineForm = new CatalogForm(box, "máquina", "Nova máquina", () => { ClearMachineForm(); _machineNameEdit.GrabFocus(); },
            () => _machineForm.Duplicate(_machineNameEdit, _machinesList, _session.Catalog.Machines), SaveMachineFromForm, DeleteSelectedMachine);

        box.AddChild(new HSeparator());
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
        box.AddChild(MakeTitle("DADOS & CUSTOS GENÉRICOS (0, 1 OU VÁRIOS)"));

        _machineNameEdit = MakeLineEdit(
            "Nome da máquina (ex: T1 Cutter, Prensa)",
            "Nome identificador da máquina.\nExemplo: T10 Drill, Dual Assembler, T1 Cutter.");
        box.AddChild(_machineNameEdit);
        _machineColor = new PieceColorEditor(new Color(0.28f, 0.44f, 0.68f));
        _machineColor.Changed += SyncStudioAndPortsList;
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

        var limGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        limGrid.AddThemeConstantOverride("h_separation", 4);
        _machineSpeedSpin = MakeSpinBox(0.01, 1000, 0.01, 1.0, "Veloc.: ",
            "Multiplicador de velocidade da máquina.\nExemplo: 1.0 = velocidade normal | 2.0 = executa receitas na metade do tempo.");
        _machineMaxPlotSpin = MakeSpinBox(0, 10000, 1, 0, "Máx/Plot:",
            "Limite máximo de unidades desta máquina na plot (0 = sem limite).\nExemplo: 6 para máquinas com cap fixo por terreno.");
        limGrid.AddChild(_machineSpeedSpin);
        limGrid.AddChild(_machineMaxPlotSpin);
        box.AddChild(limGrid);

        _machineBuildCostEdit = MakeLineEdit(
            "Custo construção (ex.: 1.5K, 2e6 ou 500K, plate:10)",
            "Custo único para construir a máquina (pode ficar VAZIO).\nSe colocar apenas um número (ex.: 1500, 1.5K, 2e6), ele será usado como o preço em dinheiro da máquina.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nPara itens ou custos mistos, use recurso:qtd separados por vírgula.\nExemplos: 1.2K | 2.5M, steel:10 | money:1e6, circuit:4");
        box.AddChild(_machineBuildCostEdit);

        _machineOpCostEdit = MakeLineEdit(
            "Gastos/s operação (vazio ou power:10, steam:2)",
            "Gasto contínuo por segundo enquanto a máquina opera (pode ficar VAZIO).\nFormato: recurso:taxa/s.\nExemplos: power:15 | steam:4, heat:2");
        box.AddChild(_machineOpCostEdit);

        _machineTagsEdit = MakeLineEdit(
            "Tags (ex: @cutter, @smelter)",
            "Etiquetas de classe da máquina.\nPermite que uma receita aponte para '@cutter' e aceite qualquer tier de cortador.");
        box.AddChild(_machineTagsEdit);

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
        box.AddChild(ptRow);

        box.AddChild(new HSeparator());
        box.AddChild(MakeTitle("Portas da máquina"));
        _portsList = MakeItemList(110, "Selecione uma ou mais portas (Ctrl/Shift) para editar. Os IDs também aparecem nas receitas.");
        _portsList.SelectMode = ItemList.SelectModeEnum.Multi;
        _portsList.MultiSelected += (index, selected) => OnDraftPortMultiSelected((int)index, selected);
        box.AddChild(_portsList);
        box.AddChild(new Label
        {
            Text = "Para usar regras diferentes na mesma face, crie uma entrada e uma saída separadas.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
        var portActions = MakeButtonRow(2);
        portActions.AddChild(MakeButton("Remover porta", RemoveSelectedDraftPort, "Apaga a porta selecionada."));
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

        _portCustomChannelEdit = MakeLineEdit(
            "Canal custom. opcional (ex: torque)",
            "ID de canal customizado (criado na aba Plot) para a próxima porta.\nDeixe vazio para usar o canal padrão acima.");
        box.AddChild(_portCustomChannelEdit);

        box.AddChild(new Label { Text = "Itens permitidos", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        _portFilterEdit = MakeLineEdit(
            "Todos os itens deste canal",
            "Separe os itens ou marcadores @ por vírgula. Vazio aceita todos os itens do canal.");
        box.AddChild(_portFilterEdit);
        _portBlockedItemsEdit = MakeLineEdit("Itens bloqueados (opcional)",
            "Itens ou marcadores @ que esta porta sempre rejeita, separados por vírgula.");
        box.AddChild(_portBlockedItemsEdit);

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
        _portMultiItemCheck = new CheckBox
        {
            Text = "Vários tipos ao mesmo tempo",
            TooltipText = "A porta pode receber ou enviar tipos diferentes na mesma operação. Todos dividem a vazão configurada.",
            ButtonPressed = false,
            FocusMode = Control.FocusModeEnum.None
        };
        portFlagsGrid.AddChild(_portRequiredCheck);
        portFlagsGrid.AddChild(_portAirCaptureCheck);
        box.AddChild(portFlagsGrid);
        box.AddChild(_portMultiItemCheck);
        var dropSightRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        dropSightRow.AddThemeConstantOverride("separation", 4);
        _portMaxDropSightSpin = MakeSpinBox(-1, 64, 1, -1, "Visão queda: ",
            "Altura máxima de queda que a porta de saída enxerga (em blocos).\n-1 = sem limite (padrão). 0 = apenas na mesma altura (ignora quedas). Ex.: 2 = vê até 2 blocos abaixo e ignora o resto.");
        _portMaxDropSightSpin.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _applyDropSightSelectedButton = MakeButton("Só visão", ApplyDropSightToSelectedPorts,
            "Aplica apenas a visão de queda às portas de saída selecionadas na lista (preserva canal, vazão e filtros).");
        _applyDropSightSelectedButton.Disabled = true;
        dropSightRow.AddChild(_portMaxDropSightSpin);
        dropSightRow.AddChild(_applyDropSightSelectedButton);
        box.AddChild(dropSightRow);
        var editingActions = MakeButtonRow(2);
        _applyPortButton = MakeButton("Aplicar à porta", ApplyDraftPortSettings,
            "Atualiza a porta selecionada. Use Salvar alterações para gravar a máquina.");
        _applyPortButton.Disabled = true;
        editingActions.AddChild(_applyPortButton);
        editingActions.AddChild(MakeButton("Usar em novas", () =>
        {
            _portsList.DeselectAll();
            UpdatePortSelection();
        }, "Mantém os campos como configuração para as próximas portas."));
        box.AddChild(editingActions);
        AddPortBatchControls(box);

        box.AddChild(MakeTitle("Buffers (posições e conteúdo inicial)"));
        _machineBuffers = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 82),
            PlaceholderText = "p1 | 3 | copper:1, iron:1\nfila | 1 | - | out-2",
            TooltipText = "Use nome | capacidade em volumes, seguido de conteúdo inicial e saída opcional. Use - como conteúdo para começar vazio."
        };
        box.AddChild(_machineBuffers);
box.AddChild(MakeTitle("Distribuição das saídas"));
        _machineOutputDistOpt = new OptionButton
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Prioridade envia sempre pela 1ª saída compatível da lista. Alternar (RoundRobin) divide igualmente entre as saídas conectadas."
        };
        _machineOutputDistOpt.AddItem("Prioridade (1ª saída compatível)");
        _machineOutputDistOpt.AddItem("Alternar entre saídas (RoundRobin)");
        box.AddChild(_machineOutputDistOpt);
        box.AddChild(MakeTitle("Prioridade / ordem das saídas"));
        _machineOutputPriority = MakeLineEdit(
            "out-2; out-1",
            "Liste todas as alternativas em ordem, separadas por ponto e vírgula. Uma entrada compatível mantém a saída escolhida mesmo se estiver lotada. Uma saída fixada na receita continua valendo.");
        box.AddChild(_machineOutputPriority);
        box.AddChild(MakeTitle("Destino de cada porta de entrada"));
        _machinePaths = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 82),
            PlaceholderText = "in-1 | posição | p1\nin-2 | saída | out-1\nin-3 | retirar | p1 | 1 | out-1",
            TooltipText = "Para retirar parte de cada pilha, informe entrada | retirar | posição | unidades | saída do restante. Use prioridade como saída para seguir a ordem configurada."
        };
        box.AddChild(_machinePaths);
        box.AddChild(new Label
        {
            Text = "Para retornar pela mesma porta, use uma porta bidirecional e repita seu ID. Exemplo io-1 | saída | io-1.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });

        box.AddChild(new HSeparator());
        box.AddChild(_machineForm.Actions);

        FillAllSolidVoxels();
        SyncStudioAndPortsList();
        return scroll;
    }

    public Control BuildRecipesTab()
    {
        var (scroll, box) = CreateScrollTab("TabReceitas");

        box.AddChild(MakeTitle("RECEITAS CADASTRADAS"));
        _recipesList = MakeItemList(110, "Clique em uma receita para carregar e editar abaixo.");
        _recipesList.ItemSelected += OnRecipeSelected;
        box.AddChild(_recipesList);

        _recipeForm = new CatalogForm(box, "receita", "Nova receita", () => { ClearRecipeForm(); _recipeNameEdit.GrabFocus(); },
            () => _recipeForm.Duplicate(_recipeNameEdit, _recipesList, _session.Catalog.Recipes), SaveRecipeFromForm, DeleteSelectedRecipe);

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
        box.AddChild(MakeTitle("Posições de entrada da receita"));
        _recipePositions = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 82),
            PlaceholderText = "p1 | copper | 1\np2 | iron | 1",
            TooltipText = "Uma linha por posição. Informe posição | item | quantidade. A máquina espera pelos itens na frente de cada fila."
        };
        box.AddChild(_recipePositions);
        box.AddChild(MakeTitle("Portas de saída da receita"));
        box.AddChild(new Label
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
        box.AddChild(_recipeOutputPorts);

        _recipeOpCostsEdit = MakeLineEdit(
            "Gastos op. extras (vazio ou power:5, heat:1)",
            "Gasto operacional adicional por segundo desta receita (opcional).\nExemplo: power:10, heat:2");
        box.AddChild(_recipeOpCostsEdit);

        _recipeOpOutputsEdit = MakeLineEdit(
            "Gerações op. (vazio ou power:50)",
            "Recurso operacional gerado por segundo (opcional, útil para geradores/caldeiras).\nExemplo: power:50");
        box.AddChild(_recipeOpOutputsEdit);

        _recipeTagsEdit = MakeLineEdit(
            "Tags da receita (ex: @corte, @t10)",
            "Etiquetas opcionais para filtrar ou organizar receitas.\nExemplo: @smelting, @tier10");
        box.AddChild(_recipeTagsEdit);

        box.AddChild(_recipeForm.Actions);

        return scroll;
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

        _itemsList.Clear();
        foreach (var item in _session.Catalog.Items.Values.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            string rawMark = item.IsRawResource ? " [Raw]" : "";
            string packageMark = item.Package is { } package ? $" · {package.Quantity} por volume" : "";
            string valueMark = CompactNumberParser.FormatCostSummary(item.UnitValue, item.ResourceValues, showZeroMoney: true);
            int idx = _itemsList.AddItem($"{item.DisplayName} · {item.ChannelId} · {valueMark}{rawMark}{packageMark}");
            _itemsList.SetItemMetadata(idx, item.Id);
            if (item.Id == _itemForm.Id) _itemsList.Select(idx);
        }

        _machinesList.Clear();
        foreach (var m in _session.Catalog.Machines.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            string voxMark = m.HasCustomVoxelMask ? " [Vox]" : "";
            var (mMoney, mOthers) = CompactNumberParser.SplitMoneyFromCosts(m.PurchasePrice, m.BuildCost);
            string costText = CompactNumberParser.FormatCostSummary(mMoney, mOthers, showZeroMoney: false);
            string priceMark = costText.Length > 0 ? $" · {costText}" : "";
            int idx = _machinesList.AddItem($"{m.DisplayName} · {m.Size.X}x{m.Size.Y}x{m.Size.Z} · {m.Ports.Count}p{priceMark}{voxMark}");
            _machinesList.SetItemMetadata(idx, m.Id);
            if (m.Id == _machineForm.Id) _machinesList.Select(idx);
        }

        _recipesList.Clear();
        foreach (var r in _session.Catalog.Recipes.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            int idx = _recipesList.AddItem($"{r.DisplayName} ({r.MachineReference}, {r.DurationSeconds:0.##}s)");
            _recipesList.SetItemMetadata(idx, r.Id);
            if (r.Id == _recipeForm.Id) _recipesList.Select(idx);
        }
    }

    private GridCoord3D CurrentDraftSize => new((int)_machineForm.ReadNumber(_machineSizeX),
        (int)_machineForm.ReadNumber(_machineSizeY), (int)_machineForm.ReadNumber(_machineSizeZ));

    private void OnMachineSizeChanged()
    {
        var sz = CurrentDraftSize;
        // Uma caixa cheia acompanha a nova dimensão. Máscaras esculpidas preservam seus recortes.
        bool wasFull = _draftSolidVoxels.Count == _draftVoxelSize.X * _draftVoxelSize.Y * _draftVoxelSize.Z;
        var box = new BoundingBox3D(GridCoord3D.Zero, sz);
        _draftSolidVoxels.RemoveWhere(v => !box.Contains(v));
        if (wasFull || _draftSolidVoxels.Count == 0) FillAllSolidVoxels();
        _draftVoxelSize = sz;

        _draftPorts.RemoveAll(p => !_draftSolidVoxels.Contains(p.LocalOffset));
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
            if (_portsList.FindParent("TabMaquinas") is ScrollContainer scroll)
                Callable.From(() => scroll.EnsureControlVisible(_portsList)).CallDeferred();
            if (indices.Length > 1)
                _reportError("Esta face tem mais de uma porta. Escolha na lista a entrada ou a saída que quer editar.");
            return;
        }
        if (mode == StudioToolMode.RemovePort)
        {
            int removed = _draftPorts.RemoveAll(p => p.LocalOffset == voxel && p.Face == face);
            if (removed > 0) SyncStudioAndPortsList();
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

        var ids = _draftPorts.Select(port => port.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var channel = (FlowChannel)_portChannelOpt.Selected;
        var customChannel = _portCustomChannelEdit.Text.Trim();
        string channelId = TagSet.NormalizeId(customChannel.Length > 0 ? customChannel : channel.ToString());
        var occupied = _draftPorts.Where(port => port.ChannelId == channelId &&
            (port.Direction == direction || port.Direction == PortDirection.Bidirectional))
            .Select(port => new TransportPort(port.LocalOffset, port.Face)).ToHashSet();
        int nextNum = 1;
        int added = 0;
        foreach (var face in faces)
        {
            if (skipExisting && !occupied.Add(face)) continue;
            string id;
            do { id = $"{prefix}-{nextNum++}"; } while (!ids.Add(id));
            _draftPorts.Add(ReadDraftPortSettings(id, face.Cell, face.Face, direction));
            added++;
        }
        return added;
    }

    private void AddPortBatchControls(VBoxContainer box)
    {
        box.AddChild(MakeTitle("Portas em lote"));
        var action = BatchOption("Criar entradas", "Criar saídas", "Criar bidirecionais", "Travessia direta", "Processar receitas", "Definir visão de queda (saídas)");
        action.TooltipText = "A prévia marca em roxo as entradas de travessia direta. Use Processar receitas para desfazer a travessia direta na seleção.";
        var face = BatchOption("Todas as faces externas", "Norte", "Leste", "Sul", "Oeste", "Cima", "Baixo");
        var axis = BatchOption("Peça inteira", "Faixa em X (Oeste–Leste)", "Faixa em Y (Baixo–Cima)", "Faixa em Z (Norte–Sul)");
        var range = MakeButtonRow(2);
        var first = MakeSpinBox(0, 23, 1, 0, "De ", "Primeira camada local, contando a partir de zero.");
        var last = MakeSpinBox(0, 23, 1, 0, "Até ", "Última camada local, incluída na seleção.");
        range.AddChild(first);
        range.AddChild(last);
        var rangeFields = new VBoxContainer { Visible = false };
        rangeFields.AddChild(new Label { Text = "Camadas da peça, começando em 0", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        rangeFields.AddChild(range);
        axis.ItemSelected += selected => rangeFields.Visible = selected > 0;
        var batchDropSight = MakeSpinBox(-1, 64, 1, -1, "Visão queda: ",
            "Altura máxima de queda aplicada a todas as portas de saída da seleção (-1 = sem limite, 0 = mesma altura).");
        batchDropSight.Visible = false;
        action.ItemSelected += selected => batchDropSight.Visible = selected == 5;
        box.AddChild(action);
        box.AddChild(batchDropSight);
        box.AddChild(face);
        box.AddChild(axis);
        box.AddChild(rangeFields);
        box.AddChild(MakeButton("Aplicar às faces", Apply, "As portas existentes são preservadas ao criar portas em lote."));
        return;

        void Apply()
        {
            if (axis.Selected > 0 && first.Value > last.Value)
            {
                _reportError("O início da faixa deve ser menor ou igual ao fim.");
                return;
            }
            var directions = face.Selected == 0 ? Enum.GetValues<Direction3D>() : [(Direction3D)(face.Selected - 1)];
            var selectedFaces = _draftSolidVoxels.Where(InRange).OrderBy(cell => cell.X).ThenBy(cell => cell.Y).ThenBy(cell => cell.Z)
                .SelectMany(cell => directions.Select(direction => new TransportPort(cell, direction)))
                .Where(port => port.IsExternalTo(_draftSolidVoxels)).ToArray();
            if (selectedFaces.Length == 0)
            {
                _reportError("A seleção não contém faces externas da máquina.");
                return;
            }

            if (action.Selected < 3)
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
            else if (action.Selected == 5)
            {
                int? limit = (int)batchDropSight.Value >= 0 ? (int)batchDropSight.Value : null;
                var faceSet = selectedFaces.ToHashSet();
                int updated = 0;
                for (int i = 0; i < _draftPorts.Count; i++)
                {
                    var p = _draftPorts[i];
                    if (p.Direction == PortDirection.Input) continue;
                    if (!faceSet.Contains(new TransportPort(p.LocalOffset, p.Face))) continue;
                    _draftPorts[i] = p.WithMaxDropSightHeight(limit);
                    updated++;
                }
                _reportError(updated > 0
                    ? $"Visão de queda definida ({(limit.HasValue ? $"<= {limit}" : "sem limite")}) em {updated} saída(s)."
                    : "Nenhuma porta de saída encontrada na seleção.");
            }
            else
            {
                try { SetBatchInputPaths(selectedFaces.ToHashSet(), toOutputs: action.Selected == 3); }
                catch (Exception ex) when (ex is FormatException or ArgumentException) { _reportError(ex.Message); }
            }
            SyncStudioAndPortsList();
        }

        bool InRange(GridCoord3D cell)
        {
            if (axis.Selected == 0) return true;
            int coordinate = axis.Selected switch { 1 => cell.X, 2 => cell.Y, _ => cell.Z };
            return coordinate >= first.Value && coordinate <= last.Value;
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
            foreach (var input in inputs) paths[input.Id] = new MachinePortPath(input.Id, UseOutputPriority: true);
        }
        else
        {
            foreach (var input in inputs)
                if (paths.TryGetValue(input.Id, out var path) && path.BufferId is null) paths.Remove(input.Id);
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
            _draftPorts.RemoveAll(p => p.LocalOffset == voxel);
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
        _studio?.UpdatePreview(CurrentDraftSize, _draftSolidVoxels, _draftPorts, _machineColor.CustomColor, directInputs);
    }

    private int SelectedDraftPortIndex => _portsList?.GetSelectedItems().FirstOrDefault(-1) ?? -1;

    private void SelectDraftPort(int index)
    {
        _portsList.DeselectAll();
        _portsList.Select(index, single: true);
        _portsList.EnsureCurrentIsVisible();
        LoadPortFields(_draftPorts[index]);
        UpdatePortSelection();
    }

    private void OnDraftPortMultiSelected(int index, bool selected)
    {
        if (selected && index >= 0 && index < _draftPorts.Count)
            LoadPortFields(_draftPorts[index]);
        else if (_portsList.GetSelectedItems() is { Length: > 0 } sel && sel[0] >= 0 && sel[0] < _draftPorts.Count)
            LoadPortFields(_draftPorts[sel[0]]);
        UpdatePortSelection();
    }

    private void LoadPortFields(PortDef port)
    {
        _portChannelOpt.Select((int)port.Channel);
        _portCustomChannelEdit.Text = port.CustomChannelId ?? "";
        _portMaxRateSpin.SetValueNoSignal(double.IsFinite(port.MaxRatePerSecond) ? port.MaxRatePerSecond : 0);
        _portFilterEdit.Text = string.Join(", ", port.ItemFilter.Whitelist);
        _portBlockedItemsEdit.Text = string.Join(", ", port.ItemFilter.Blacklist);
        _portRequiredCheck.ButtonPressed = port.Required;
        _portAirCaptureCheck.ButtonPressed = port.CapturesAirborne;
        _portMultiItemCheck.ButtonPressed = port.AcceptsMultipleItems;
        _portMaxDropSightSpin.SetValueNoSignal(port.MaxDropSightHeight ?? -1);
    }

    private void UpdatePortSelection()
    {
        var selected = _portsList?.GetSelectedItems() ?? [];
        _applyPortButton.Disabled = selected.Length == 0;
        _applyPortButton.Text = selected.Length > 1 ? $"Aplicar ({selected.Length} portas)" : "Aplicar à porta";
        bool hasSelectedOutput = selected.Any(i => i >= 0 && i < _draftPorts.Count && _draftPorts[i].Direction != PortDirection.Input);
        if (_applyDropSightSelectedButton is not null)
            _applyDropSightSelectedButton.Disabled = !hasSelectedOutput;
        _portConfigTitle.Text = selected.Length switch
        {
            0 => "Configuração para novas portas",
            1 => $"Editando {_draftPorts[selected[0]].Id}",
            _ => $"Editando {selected.Length} portas selecionadas"
        };
    }

    private PortDef ReadDraftPortSettings(string id, GridCoord3D cell, Direction3D face, PortDirection direction,
        PortDef? previous = null)
    {
        double cap = _portMaxRateSpin.Value > 0 ? _portMaxRateSpin.Value : double.PositiveInfinity;
        bool captures = _portAirCaptureCheck.ButtonPressed;
        int? maxDropSight = direction != PortDirection.Input && (int)_portMaxDropSightSpin.Value >= 0
            ? (int)_portMaxDropSightSpin.Value
            : null;
        return new PortDef(id, cell, face, direction, (FlowChannel)_portChannelOpt.Selected, cap,
            _portRequiredCheck.ButtonPressed, new TagFilter(ParseCsvTokens(_portFilterEdit.Text), ParseCsvTokens(_portBlockedItemsEdit.Text)),
            captures, previous is { CapturesAirborne: true } ? previous.CaptureHeight : 2,
            _portCustomChannelEdit.Text, _portMultiItemCheck.ButtonPressed, maxDropSight);
    }

    private void ResetPortSettings()
    {
        _portsList.DeselectAll();
        _portChannelOpt.Select((int)FlowChannel.Solid);
        _portCustomChannelEdit.Text = "";
        _portMaxRateSpin.SetValueNoSignal(0);
        _portFilterEdit.Text = "";
        _portBlockedItemsEdit.Text = "";
        _portRequiredCheck.ButtonPressed = false;
        _portAirCaptureCheck.ButtonPressed = false;
        _portMultiItemCheck.ButtonPressed = false;
        _portMaxDropSightSpin.SetValueNoSignal(-1);
    }

    private void ApplyDraftPortSettings()
    {
        var selected = _portsList.GetSelectedItems();
        if (selected.Length == 0) return;
        foreach (int index in selected)
        {
            if (index < 0 || index >= _draftPorts.Count) continue;
            var port = _draftPorts[index];
            _draftPorts[index] = ReadDraftPortSettings(port.Id, port.LocalOffset, port.Face, port.Direction, port);
        }
        SyncStudioAndPortsList();
        _reportError(selected.Length == 1
            ? $"Porta {_draftPorts[selected[0]].Id} atualizada no rascunho da máquina."
            : $"{selected.Length} portas atualizadas no rascunho da máquina.");
    }

    private void ApplyDropSightToSelectedPorts()
    {
        var selected = _portsList.GetSelectedItems();
        if (selected.Length == 0) return;
        int? limit = (int)_portMaxDropSightSpin.Value >= 0 ? (int)_portMaxDropSightSpin.Value : null;
        int updated = 0;
        foreach (int index in selected)
        {
            if (index < 0 || index >= _draftPorts.Count) continue;
            var port = _draftPorts[index];
            if (port.Direction == PortDirection.Input) continue;
            _draftPorts[index] = port.WithMaxDropSightHeight(limit);
            updated++;
        }
        SyncStudioAndPortsList();
        _reportError(updated > 0
            ? $"Visão de queda ({(limit.HasValue ? $"<= {limit}" : "sem limite")}) aplicada a {updated} saída(s)."
            : "Selecione ao menos uma porta de saída ou bidirecional.");
    }

    private void OnItemSelected(long index)
    {
        string id = _itemsList.GetItemMetadata((int)index).AsString();
        if (!_session.Catalog.Items.TryGetValue(id, out var item)) return;

        _itemForm.SetEditing(item.Id, item.DisplayName);
        _itemNameEdit.Text = item.DisplayName;
        _itemChannelOpt.Selected = (int)item.Channel;
        _itemCustomChannelEdit.Text = item.CustomChannelId ?? "";
        _itemValueEdit.Text = CompactNumberParser.FormatCostExpression(item.UnitValue, item.ResourceValues, emptyWhenZero: false);
        _itemRawCheck.ButtonPressed = item.IsRawResource;
        _itemTagsEdit.Text = string.Join(", ", item.Tags.Values);
        _packageItemEdit.Text = item.Package?.ItemId ?? "";
        _itemForm.LoadNumber(_packageQuantity, item.Package?.Quantity ?? 5);
    }

    private void SaveItemFromForm()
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
            string newId = TagSet.NormalizeId(name);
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
            _session.UpsertItem(item, previousId);
            _itemForm.SetEditing(item.Id, item.DisplayName);
        }
        catch (Exception ex) { _reportError($"Item inválido: {ex.Message}"); }
    }

    private void ClearItemForm()
    {
        _itemForm.SetEditing(null);
        _itemForm.ResetNumbers();
        _itemsList.DeselectAll();
        _itemNameEdit.Text = "";
        _itemChannelOpt.Selected = 0;
        _itemCustomChannelEdit.Text = "";
        _itemValueEdit.Text = "0";
        _itemRawCheck.ButtonPressed = false;
        _itemTagsEdit.Text = "";
        _packageItemEdit.Text = "";
        _packageQuantity.Value = 5;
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

        _machineDraftSource = m;
        _machineForm.SetEditing(m.Id, m.DisplayName);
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
        _machineOutputDistOpt.Selected = m.OutputDistribution == OutputDistribution.RoundRobin ? 1 : 0;
        _machinePaths.Text = FormatMachinePaths(m.InputPaths.Values);

        _draftSolidVoxels.Clear();
        _draftVoxelSize = m.Size;
        foreach (var v in m.EnumerateLocalVoxels()) _draftSolidVoxels.Add(v);

        _draftPorts.Clear();
        ResetPortSettings();
        _draftPorts.AddRange(m.Ports);
        _studio.LoadPaint(m.Paint);
        SyncStudioAndPortsList();
    }

    private void RemoveSelectedDraftPort()
    {
        var sel = _portsList.GetSelectedItems();
        if (sel.Length == 0) return;
        foreach (int idx in sel.OrderByDescending(i => i))
        {
            if (idx >= 0 && idx < _draftPorts.Count)
                _draftPorts.RemoveAt(idx);
        }
        SyncStudioAndPortsList();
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

    private void SaveMachineFromForm()
    {
        try
        {
            string name = _machineNameEdit.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Informe o nome da máquina.");

            var size = CurrentDraftSize;
            var (purchasePrice, buildCosts) = CompactNumberParser.ParseCostExpression(_machineBuildCostEdit.Text);
            var opCosts = ParseQuantities(_machineOpCostEdit.Text, allowEmpty: true);
            var previous = _machineDraftSource;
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
            string newId = TagSet.NormalizeId(name);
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
                allowedRecipes: previous?.AllowedRecipes,
                isPassThrough: _machinePassThroughCheck.ButtonPressed,
                requiresFloorSupport: previous?.RequiresFloorSupport ?? true,
                occupiedLocalVoxels: mask,
                passThrough: ptSpec,
                purchasePrice: purchasePrice,
                operatingCosts: opCosts,
                maxCountPerPlot: maxPerPlot > 0 ? maxPerPlot : null,
                supportsMultiRecipePassThrough: _machineSharedPtCheck.ButtonPressed,
                objectCount: previous?.ObjectCount ?? 1,
                buffers: ParseMachineBuffers(_machineBuffers.Text),
                inputPaths: ParseMachinePaths(_machinePaths.Text),
                outputPriority: ReadMachinePriority(),
                outputDistribution: _machineOutputDistOpt.Selected == 1 ? OutputDistribution.RoundRobin : OutputDistribution.FirstCompatible,
                colorHex: _machineColor.ColorHex,
                paint: _studio.Paint.Select(entry => new VoxelPaint(entry.Key, entry.Value)));

            _session.UpsertMachine(machine, previousId);
            _machineDraftSource = machine;
            _machineForm.SetEditing(machine.Id, machine.DisplayName);
            SyncStudioAndPortsList();
        }
        catch (Exception ex) { _reportError($"Máquina inválida: {ex.Message}"); }
    }

    private void ClearMachineForm()
    {
        _machineDraftSource = null;
        _machineForm.SetEditing(null);
        _machineForm.ResetNumbers();
        _machinesList.DeselectAll();
        _machineNameEdit.Text = "";
        _machineColor.LoadColor(null);
        _machineBuffers.Text = "";
        _machinePaths.Text = "";
        _machineOutputPriority.Text = "";
        if (_machineOutputDistOpt is not null) _machineOutputDistOpt.Selected = 0;
        _machineSizeX.SetValueNoSignal(2);
        _machineSizeY.SetValueNoSignal(1);
        _machineSizeZ.SetValueNoSignal(2);
        _machineSpeedSpin.Value = 1.0;
        _machineBuildCostEdit.Text = "";
        _machineOpCostEdit.Text = "";
        _machinePassThroughCheck.ButtonPressed = false;
        _draftPassThrough = null;
        _machineSharedPtCheck.ButtonPressed = false;
        _machineMaxPlotSpin.Value = 0;
        _machineTagsEdit.Text = "";
        _draftPorts.Clear();
        ResetPortSettings();
        _studio.LoadPaint(null);
        FillAllSolidVoxels();
        SyncStudioAndPortsList();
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

        _recipeForm.SetEditing(r.Id, r.DisplayName);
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
    }

    private void SaveRecipeFromForm()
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
            string newId = TagSet.NormalizeId(name);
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
            _session.UpsertRecipe(recipe, previousId);
            _recipeForm.SetEditing(recipe.Id, recipe.DisplayName);
        }
        catch (Exception ex) { _reportError($"Receita inválida: {ex.Message}"); }
    }

    private void ClearRecipeForm()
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

    internal sealed class CatalogForm
    {
        private readonly string _kind;
        private readonly Label _mode;
        private readonly Button _save;
        private readonly Button _delete;
        private readonly Button _duplicate;
        private readonly Dictionary<SpinBox, (double Displayed, double Original)?> _loadedNumbers = new();

        public string? Id { get; private set; }
        public Control Actions { get; }

        public CatalogForm(VBoxContainer box, string kind, string newLabel, Action startNew, Action duplicate, Action save, Action delete)
        {
            _kind = kind;
            _mode = MakeTitle("");
            _mode.MaxLinesVisible = 2;
            box.AddChild(_mode);
            var entryActions = MakeButtonRow(2);
            var newButton = MakeButton(newLabel, startNew, "Abre um formulário vazio.");
            _duplicate = MakeButton($"Duplicar {kind}", duplicate, "Abre uma cópia dos campos atuais para salvar como um novo cadastro.");
            newButton.CustomMinimumSize = _duplicate.CustomMinimumSize = new Vector2(0, 40);
            entryActions.AddChild(newButton);
            entryActions.AddChild(_duplicate);
            box.AddChild(entryActions);

            var actions = MakeButtonRow(2);
            _save = MakeButton("", save, "Aplica o cadastro ao projeto. O arquivo é gravado automaticamente.");
            _delete = MakeButton("Excluir", delete, "Exclui o cadastro selecionado após confirmação.");
            actions.AddChild(_save);
            actions.AddChild(_delete);
            Actions = actions;
            SetEditing(null);
        }

        public void SetEditing(string? id, string? displayName = null)
        {
            Id = id;
            _mode.Text = id is null ? $"Criando {_kind}" : $"Editando {_kind} · {displayName}";
            _mode.TooltipText = id is null ? _mode.Text : $"{_mode.Text}\nID do cadastro: {id}";
            _save.Text = id is null ? $"Criar {_kind}" : "Salvar alterações";
            _delete.Disabled = id is null;
            _duplicate.Disabled = id is null;
        }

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
            if (_loadedNumbers.TryAdd(field, null))
                field.ValueChanged += _ => _loadedNumbers[field] = null;
            field.SetValueNoSignal(value);
            _loadedNumbers[field] = (field.Value, value);
        }

        // Valores carregados podem ter mais precisão do que o passo do controle.
        public double ReadNumber(SpinBox field) =>
            _loadedNumbers.GetValueOrDefault(field) is { } loaded && field.Value == loaded.Displayed ? loaded.Original : field.Value;
        public void ResetNumbers()
        {
            foreach (var field in _loadedNumbers.Keys.ToArray()) _loadedNumbers[field] = null;
        }

        public string SaveId<T>(string name, IReadOnlyDictionary<string, T> entries)
        {
            if (Id is { } current) return current;
            string id = TagSet.NormalizeId(name);
            if (entries.ContainsKey(id))
                throw new ArgumentException("Já existe um cadastro com esse identificador. Selecione-o na lista para editar ou use outro nome.");
            return id;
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
