using FactoryOptimizer.Core.Domain;
using System.Text;
using System.Text.RegularExpressions;
using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Godot.Viewport;
using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Coordena os formulários Godot e a sessão compartilhada com o mapa da fábrica.
/// </summary>
public partial class FactoryHudController : CanvasLayer
{
    private const string PreferencesPath = "user://workspace.cfg";
    private const string LastOptimizeLogPath = "user://last_optimize.log";
    private const string LocalProjectsPath = "user://projects";
    private const string TerrainsLibraryPath = "user://terrains.json";
    private enum WorkspacePage { Planner, Project, Items, Machines, Recipes, Transport, Plot, Inspection, Result, View, FactoryRules, RecipeTree }
    private readonly ConfigFile _preferences = new();
    private readonly ITerrainLibraryRepository _terrainLibraryRepo = new JsonTerrainLibraryRepository();
    private readonly List<SavedTerrain> _globalTerrains = [];
    private bool _updatingTerrainSelectors;

    private FactorySession _session = null!;
    private IReadOnlyList<FactoryPreset> _presets = Array.Empty<FactoryPreset>();
    private CatalogEditorTabs _catalogTabs = null!;
    private TransportEditorTab _transportTab = null!;
    private PlotAndPhysicsTab _plotTab = null!;
    private FactoryRulesTab _factoryRulesTab = null!;

    private PanelContainer _sidePanel = null!;
    private PanelContainer _projectBannerBg = null!;
    private Label _projectBannerLabel = null!;
    private Label _projectStateLabel = null!;
    private Label _appTitle = null!;
    private OptionButton _sectionOption = null!;
    private TabContainer _tabs = null!;

    private Button _btnToggleMenu = null!;
    private Button _btnToggle2D3D = null!;
    private PopupMenu _viewMenu = null!;
    private Label _statusLabel = null!;

    private OptionButton _presetOption = null!;
    private OptionButton _rulesModeOption = null!;
    private SpinBox _areaXSpin = null!;
    private SpinBox _areaYSpin = null!;
    private SpinBox _areaZSpin = null!;

    private OptionButton _layerModeOption = null!;
    private SpinBox _layerYSpin = null!;
    private SpinBox _beltCapSpin = null!;

    private OptionButton _plannerModeOption = null!;
    private OptionButton _plannerTerrainOption = null!;
    private VBoxContainer _fixedTargetBox = null!;
    private VBoxContainer _plotProfitBox = null!;

    private OptionButton _targetItemOption = null!;
    private SpinBox _targetRateSpin = null!;
    private ItemList _multiTargetsList = null!;
    private readonly Dictionary<string, double> _multiTargets = new(StringComparer.OrdinalIgnoreCase);
    private OptionButton _objectiveOption = null!;

    private OptionButton _profitFocusItemOption = null!;
    private TextEdit _minimumMachinesEdit = null!;
    private LineEdit _budgetEdit = null!;
    private CheckBox _inventoryOnlyCheck = null!;
    private TextEdit _inventoryTextEdit = null!;

    private CheckBox _useModulesCheck = null!;
    private Button _btnOptimize = null!;
    private Button _btnRecipeTree = null!;
    private RecipeTreePanel _recipeTree = null!;
    private int _recipeTreeRequest;
    private Label _plannerHint = null!;
    private FoldableContainer _extraTargets = null!;

    private RichTextLabel _inspectorText = null!;
    private VBoxContainer _filterItemBox = null!;
    private OptionButton _filterItemOption = null!;
    private bool _updatingFilterOption;
    private RichTextLabel _reportText = null!;
    private BuildGuidePanel _buildGuidePanel = null!;
    private CameraCompassWidget _compassWidget = null!;

    private OptionButton _manualMachineOpt = null!;
    private OptionButton _manualTransportOpt = null!;
    private OptionButton _manualTransportHeadingOpt = null!;
    private SpinBox _manXSpin = null!;
    private SpinBox _manYSpin = null!;
    private SpinBox _manZSpin = null!;

    private ConfirmationDialog _newProjectDialog = null!;
    private LineEdit _newProjectNameEdit = null!;
    private OptionButton _newProjectModeOpt = null!;
    private OptionButton _newProjectTerrainOpt = null!;
    private CheckBox _newProjectCloneCheck = null!;

    private ConfirmationDialog _saveTerrainDialog = null!;
    private LineEdit _saveTerrainNameEdit = null!;
    private CheckBox _saveTerrainAnchorsCheck = null!;

    private ConfirmationDialog _renameProjectDialog = null!;
    private LineEdit _renameProjectEdit = null!;

    private AcceptDialog _helpDialog = null!;
    private ConfirmationDialog _discardDialog = null!;
    private Action? _replaceProject;
    private FileDialog _saveProjectDialog = null!;
    private FileDialog _loadProjectDialog = null!;
    private global::Godot.Timer _autoSaveTimer = null!;
    private global::Godot.Timer _plannerPreferencesTimer = null!;
    private global::Godot.Timer _optimizeUiTimer = null!;
    private readonly System.Diagnostics.Stopwatch _optimizeStopwatch = new();
    private Label _optimizeTimerLabel = null!;
    private Button _btnCancelOptimize = null!;
    private Button _btnCopyOptimizeLog = null!;
    private FoldableContainer _optimizeLogBox = null!;
    private TextEdit _optimizeLogText = null!;
    private OptionButton _cpuModeOption = null!;
    private SpinBox _cpuThreadsSpin = null!;
    private OptionButton _ramCapOption = null!;
    private Label _resUsageLabel = null!;
    private OptimizationRunControl? _activeOptimizeRun;
    private string _lastOptimizeLogText = string.Empty;
    private int _lastOptimizeLogVersion = -1;
    private TimeSpan? _lastOptimizeElapsed;
    private bool _autoSaveFailed;
    private bool _restoringPlannerPrefs;

    private ViewportRenderSettings _renderSettings = ViewportRenderSettings.Default;
    private ViewportPickResult _currentPick = ViewportPickResult.Empty;
    private bool _isOptimizing;
    private int _sessionRevision;

    public event Action<bool>? ViewMode2DToggled;
    public event Action? RefocusCameraRequested;
    public event Action<Vector3, float>? FocusBoundsCameraRequested;
    public event Action<float, float>? SnapCameraOrientationRequested;
    public event Action? FrameSelectionRequested;
    public event Action<ViewportRenderSettings>? RenderSettingsChanged;
    public event Action<Rect2>? MapViewportRectChanged;
    public event Action? ResetFlySpeedRequested;

    public ViewportRenderSettings CurrentRenderSettings => _renderSettings;
    public BoundingBox3D? ActiveBuildGuideStepBounds => _buildGuidePanel?.CurrentStepBounds;

    public void Initialize(FactorySession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _presets = BuiltinPresets.GetAll();
        _catalogTabs = new CatalogEditorTabs(_session, msg => _statusLabel.Text = msg, this);
        _transportTab = new TransportEditorTab(_session, msg => _statusLabel.Text = msg, _catalogTabs.ConfirmDeletion);
        _plotTab = new PlotAndPhysicsTab(
            _session,
            msg => _statusLabel.Text = msg,
            GetMergedSavedTerrains,
            SaveCurrentTerrainFromUi,
            ApplySavedTerrainFromUi,
            DeleteSavedTerrainFromUi);
        _factoryRulesTab = new FactoryRulesTab(_session, msg => _statusLabel.Text = msg);

        BuildUiTree();
        LoadGlobalTerrains();
        _autoSaveTimer = new global::Godot.Timer { Name = "ProjectAutoSave", WaitTime = 1, OneShot = true };
        _autoSaveTimer.Timeout += () => TryAutoSave();
        AddChild(_autoSaveTimer);
        _plannerPreferencesTimer = new global::Godot.Timer { WaitTime = 0.4, OneShot = true };
        _plannerPreferencesTimer.Timeout += SavePlannerPreferences;
        AddChild(_plannerPreferencesTimer);
        _optimizeUiTimer = new global::Godot.Timer { Name = "OptimizeElapsedTimer", WaitTime = 0.1, OneShot = false };
        _optimizeUiTimer.Timeout += UpdateOptimizeElapsedDisplay;
        AddChild(_optimizeUiTimer);
        GetTree().AutoAcceptQuit = false;
        GetWindow().CloseRequested += () =>
        {
            SavePlannerPreferences();
            SavePersistedOptimizeLog(_activeOptimizeRun?.BuildLogText() ?? _lastOptimizeLogText);
            ContinueAfterSaving(() => GetTree().Quit());
        };
        UpdateWorkspaceLayout();
        GetViewport().SizeChanged += UpdateWorkspaceLayout;

        _session.StateChanged += RefreshFromSession;
        _session.StatusMessage += msg =>
        {
            // A seleção no mapa atualiza a interface sem alterar a revisão do cálculo.
            _sessionRevision++;
            _statusLabel.Text = msg;
            if (_tabs.CurrentTab == (int)WorkspacePage.RecipeTree)
                Callable.From(() => { _ = RefreshRecipeTreeAsync(); }).CallDeferred();
        };

        _preferences.Load(PreferencesPath);
        string lastProject = _preferences.GetValue("workspace", "project_file", "").AsString();
        if (string.IsNullOrEmpty(lastProject) || !TryLoadProject(lastProject))
        {
            string lastPreset = _preferences.GetValue("workspace", "preset_id", "").AsString();
            int index = _presets.ToList().FindIndex(preset => preset.Id == lastPreset);
            LoadSelectedPreset(Math.Max(0, index));
        }
        LoadPlannerPreferences();
        HookPlannerPreferencePersistence();
        LoadPersistedOptimizeLog();
    }

    public override void _Notification(int what)
    {
        if (what == NotificationApplicationPaused && _autoSaveTimer is not null)
        {
            SavePlannerPreferences();
            SavePersistedOptimizeLog(_activeOptimizeRun?.BuildLogText() ?? _lastOptimizeLogText);
            TryAutoSave();
        }
    }

    public void SetPickInspection(ViewportPickResult pick)
    {
        _currentPick = pick;
        RefreshInspectorText();
    }

    private void UpdateWorkspaceLayout()
    {
        var vpSize = GetViewport().GetVisibleRect().Size;
        float width = vpSize.X;
        bool compact = width < 820f;
        _appTitle.Visible = !compact;
        _sidePanel.OffsetRight = compact ? width - 8f : 440f;
        _btnToggleMenu.Text = _sidePanel.Visible ? (compact ? "Mapa" : "Ocultar painel") : "Abrir painel";

        // No desktop, o SubViewport 3D ocupa apenas a área livre à direita do painel lateral.
        float left = (_sidePanel.Visible && !compact) ? (_sidePanel.OffsetRight + 8f) : 0f;
        float top = 56f;
        float right = Mathf.Max(left + 64f, width);
        float bottom = Mathf.Max(top + 64f, vpSize.Y - 54f);
        MapViewportRectChanged?.Invoke(new Rect2(left, top, right - left, bottom - top));
    }

    private void BuildUiTree()
    {
        var workspace = new Control { Name = "Workspace", Theme = FactoryHudTheme.Create(), MouseFilter = Control.MouseFilterEnum.Ignore };
        AddChild(workspace);
        workspace.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var topBg = new PanelContainer
        {
            AnchorRight = 1f,
            OffsetBottom = 56f,
        };
        topBg.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(FactoryHudTheme.Canvas, paddingX: 8, paddingY: 6));
        workspace.AddChild(topBg);
        var topBar = new HBoxContainer
        {
            Name = "Toolbar"
        };
        topBar.AddThemeConstantOverride("separation", 8);
        topBg.AddChild(topBar);

        _appTitle = new Label { Text = "Factory Optimizer" };
        _appTitle.AddThemeFontSizeOverride("font_size", 20);
        topBar.AddChild(_appTitle);
        _btnToggleMenu = MakeTopButton("Mapa", () => SetPanelVisible(!_sidePanel.Visible), "Alterna entre o painel de trabalho e o mapa.");
        topBar.AddChild(_btnToggleMenu);
        topBar.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore });

        _btnToggle2D3D = MakeTopButton("Vista 3D", ToggleViewMode, "Alterna entre perspectiva 3D e vista 2D de cima.");
        topBar.AddChild(_btnToggle2D3D);
        topBar.AddChild(MakeTopButton("Focar", () => RefocusCameraRequested?.Invoke(), "Centraliza a câmera na fábrica."));
        var more = new MenuButton { Text = "Mais", Flat = false, FocusMode = Control.FocusModeEnum.All,
            TooltipText = "Abre os controles de exibição, o histórico de edição e a ajuda." };
        topBar.AddChild(more);
        _viewMenu = more.GetPopup();
        _viewMenu.AddCheckItem("Nomes das máquinas", 0);
        _viewMenu.SetItemChecked(0, _renderSettings.ShowLabels);
        _viewMenu.AddCheckItem("Setas de transporte", 1);
        _viewMenu.SetItemChecked(1, _renderSettings.ShowDirectionArrows);
        _viewMenu.AddItem("Filtrar andares", 2);
        _viewMenu.AddSeparator();
        _viewMenu.AddItem("Desfazer", 3);
        _viewMenu.AddItem("Refazer", 4);
        _viewMenu.AddItem("Ajuda", 5);
        _viewMenu.SetItemTooltip(_viewMenu.GetItemIndex(0), "Mostra ou oculta os nomes acima das máquinas no mapa.");
        _viewMenu.SetItemTooltip(_viewMenu.GetItemIndex(1), "Mostra ou oculta as setas na posição das saídas de transporte.");
        _viewMenu.SetItemTooltip(_viewMenu.GetItemIndex(2), "Abre os controles para isolar ou destacar um andar.");
        _viewMenu.SetItemTooltip(_viewMenu.GetItemIndex(3), "Desfaz a última edição registrada no mapa.");
        _viewMenu.SetItemTooltip(_viewMenu.GetItemIndex(4), "Refaz a edição de mapa que acabou de ser desfeita.");
        _viewMenu.SetItemTooltip(_viewMenu.GetItemIndex(5), "Abre o guia do projeto, do catálogo e da otimização.");
        _viewMenu.IdPressed += OnViewMenuAction;

        var statusBg = new PanelContainer
        {
            AnchorRight = 1f, AnchorTop = 1f, AnchorBottom = 1f,
            OffsetTop = -54,
        };
        statusBg.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(FactoryHudTheme.Canvas, paddingX: 12));
        workspace.AddChild(statusBg);

        _statusLabel = new Label
        {
            Text = "Defina a meta de produção para começar.",
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MaxLinesVisible = 2
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 14);
        _statusLabel.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        statusBg.AddChild(_statusLabel);

        _sidePanel = new PanelContainer
        {
            Name = "WorkPanel",
            AnchorLeft = 0f, AnchorTop = 0f, AnchorBottom = 1f,
            OffsetLeft = 8, OffsetTop = 64, OffsetRight = 440, OffsetBottom = -62
        };
        _sidePanel.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(FactoryHudTheme.Surface, paddingX: 8, paddingY: 8));
        workspace.AddChild(_sidePanel);

        var panelRootVBox = new VBoxContainer();
        panelRootVBox.AddThemeConstantOverride("separation", 10);
        _sidePanel.AddChild(panelRootVBox);

        _projectBannerBg = new PanelContainer();
        _projectBannerBg.AddThemeStyleboxOverride("panel", FactoryHudTheme.Box(FactoryHudTheme.Canvas, paddingX: 10, paddingY: 8));
        panelRootVBox.AddChild(_projectBannerBg);

        var banner = new VBoxContainer();
        _projectBannerBg.AddChild(banner);
        _projectBannerLabel = new Label { TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        _projectBannerLabel.AddThemeFontSizeOverride("font_size", 22);
        _projectStateLabel = new Label { TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        _projectStateLabel.AddThemeFontSizeOverride("font_size", 14);
        _projectStateLabel.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        banner.AddChild(_projectStateLabel);
        banner.AddChild(_projectBannerLabel);

        _sectionOption = MakeOptionButton("Escolha a seção do painel.");
        _sectionOption.Name = "SectionSelector";
        panelRootVBox.AddChild(_sectionOption);

        _tabs = new TabContainer
        {
            Name = "Pages",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            TabsVisible = false,
        };
        panelRootVBox.AddChild(_tabs);

        AddPage("Planejar produção", BuildOptimizeTab(), "Define metas, orçamento, inventário e recursos para calcular a fábrica.");
        AddPage("Projeto e arquivos", BuildProjectTab(), "Cria, abre, salva e renomeia projetos.");
        AddPage("Itens", _catalogTabs.BuildItemsTab(), "Configura materiais, produtos, valores e canais do catálogo.");
        AddPage("Máquinas", _catalogTabs.BuildMachinesTab(), "Configura o tamanho, as portas e o funcionamento de cada máquina.");
        AddPage("Receitas", _catalogTabs.BuildRecipesTab(), "Vincula insumos, produtos e tempo de produção às máquinas.");
        AddPage("Peças de transporte", _transportTab.BuildTab(), "Configura a geometria, os giros, as entradas e as saídas das peças.");
        AddPage("Terreno e física", _plotTab.BuildTab(), "Configura regiões, obstáculos, plataformas, canais e zonas de venda.");
        AddPage("Inspecionar e editar mapa", BuildInspectionTab(), "Mostra dados da seleção e permite colocar ou mover peças manualmente.");
        AddPage("Resultado da otimização", BuildResultTab(), "Mostra o plano calculado, a validação e a simulação de fluxo.");
        AddPage("Exibição do mapa", BuildViewTab(), "Controla os andares que aparecem no mapa.");
        AddPage("Regras da fábrica", _factoryRulesTab.BuildTab(), "Define exceções de posicionamento, produção e transferência.");
        _recipeTree = new RecipeTreePanel();
        _recipeTree.SourceChanged += () => _ = RefreshRecipeTreeAsync();
        AddPage("Árvore de receitas", _recipeTree, "Mostra quais materiais e receitas alimentam cada etapa da meta ou fábrica.");

        _compassWidget = new CameraCompassWidget { Name = "CameraCompass" };
        _compassWidget.SnapRequested += (yaw, pitch) =>
        {
            bool pureTopView = float.IsNaN(yaw) && pitch > 80f;
            if (!pureTopView && _btnToggle2D3D.Text.Contains("2D"))
                SetViewMode2D(false);
            SnapCameraOrientationRequested?.Invoke(yaw, pitch);
        };
        _compassWidget.FrameRequested += () => FrameSelectionRequested?.Invoke();
        _compassWidget.ResetSpeedRequested += () => ResetFlySpeedRequested?.Invoke();
        workspace.AddChild(_compassWidget);

        _sectionOption.ItemSelected += index => _tabs.CurrentTab = (int)index;
        _tabs.TabChanged += index =>
        {
            _sectionOption.Select((int)index);
            if (index == (int)WorkspacePage.RecipeTree) _ = RefreshRecipeTreeAsync();
        };

        BuildProjectDialogs();
    }

    private void AddPage(string title, Control page, string description)
    {
        _tabs.AddChild(page);
        _sectionOption.AddItem(title);
        _sectionOption.GetPopup().SetItemTooltip(_sectionOption.ItemCount - 1, description);
        _tabs.SetTabTitle(_tabs.GetTabCount() - 1, title);
    }

    private void SetPanelVisible(bool visible)
    {
        _sidePanel.Visible = visible;
        UpdateWorkspaceLayout();
    }

    private void ShowPage(WorkspacePage page)
    {
        _tabs.CurrentTab = (int)page;
        SetPanelVisible(true);
    }

    private void OnViewMenuAction(long id)
    {
        switch (id)
        {
            case 0: ToggleLabels(); break;
            case 1: ToggleArrows(); break;
            case 2: ShowPage(WorkspacePage.View); break;
            case 3: _session.Undo(); break;
            case 4: _session.Redo(); break;
            case 5: OpenHelpDialog(); break;
        }
    }

    private void BuildProjectDialogs()
    {
        _discardDialog = new ConfirmationDialog
        {
            Title = "Alterações pendentes",
            DialogText = "O projeto não pôde ser salvo automaticamente. Continuar sem as alterações pendentes?",
            OkButtonText = "Continuar sem salvar",
            CancelButtonText = "Voltar"
        };
        _discardDialog.Confirmed += () =>
        {
            var replace = _replaceProject;
            _replaceProject = null;
            // O próximo diálogo deve abrir depois que a confirmação perder a modalidade.
            Callable.From(() => replace?.Invoke()).CallDeferred();
        };
        _discardDialog.Canceled += () => _replaceProject = null;
        _discardDialog.GetOkButton().TooltipText = "Continua a ação pendente descartando as alterações que não puderam ser salvas.";
        _discardDialog.GetCancelButton().TooltipText = "Volta ao projeto e mantém as alterações pendentes.";
        AddChild(_discardDialog);

        _newProjectDialog = new ConfirmationDialog
        {
            Title = "Novo projeto",
            OkButtonText = "Criar projeto",
            CancelButtonText = "Cancelar",
        };
        _newProjectDialog.Confirmed += () => ContinueAfterSaving(ConfirmCreateNewProject);
        _newProjectDialog.GetOkButton().TooltipText = "Cria o projeto com o nome, o tipo de grade e o catálogo escolhidos.";
        _newProjectDialog.GetCancelButton().TooltipText = "Fecha este formulário e volta ao projeto aberto.";

        var newBox = new VBoxContainer();
        newBox.AddThemeConstantOverride("separation", 8);
        _newProjectDialog.AddChild(newBox);

        newBox.AddChild(new Label { Text = "Nome do novo projeto:" });
        _newProjectNameEdit = new LineEdit
        {
            PlaceholderText = "Ex.: Fábrica de componentes",
            TooltipText = "Nome exibido para o projeto e usado para sugerir o nome do arquivo.",
            Text = "Meu Projeto",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        _newProjectNameEdit.TextSubmitted += _ => { _newProjectDialog.Hide(); ContinueAfterSaving(ConfirmCreateNewProject); };
        newBox.AddChild(_newProjectNameEdit);

        newBox.AddChild(new Label { Text = "Tipo inicial de ambiente:" });
        _newProjectModeOpt = MakeOptionButton("Escolha uma grade plana ou com altura. A queda de itens é configurada em Terreno e física.");
        _newProjectModeOpt.AddItem("Grade 2D");
        _newProjectModeOpt.AddItem("Grade 3D");
        CatalogEditorTabs.DescribeOptions(_newProjectModeOpt, "Começa com uma fábrica plana de uma camada.",
            "Começa com um ambiente que suporta andares e posicionamento em altura.");
        newBox.AddChild(_newProjectModeOpt);

        _newProjectCloneCheck = new CheckBox
        {
            Text = "Copiar catálogo atual",
            TooltipText = "Deixe desmarcado para começar com um catálogo vazio."
        };
        newBox.AddChild(new Label { Text = "Terreno inicial:" });
        _newProjectTerrainOpt = MakeOptionButton("Opcional: cria o projeto já usando um terreno salvo.");
        newBox.AddChild(_newProjectTerrainOpt);
        newBox.AddChild(_newProjectCloneCheck);
        AddChild(_newProjectDialog);

        _saveTerrainDialog = new ConfirmationDialog
        {
            Title = "Salvar terreno",
            OkButtonText = "Salvar",
            CancelButtonText = "Cancelar"
        };
        _saveTerrainDialog.Confirmed += ConfirmSaveTerrainFromDialog;
        _saveTerrainDialog.GetOkButton().TooltipText = "Salva o terreno atual no projeto e na biblioteca local.";
        _saveTerrainDialog.GetCancelButton().TooltipText = "Fecha sem salvar o terreno.";

        var saveTerrainBox = new VBoxContainer();
        saveTerrainBox.AddThemeConstantOverride("separation", 8);
        _saveTerrainDialog.AddChild(saveTerrainBox);
        saveTerrainBox.AddChild(new Label { Text = "Nome do terreno:" });
        _saveTerrainNameEdit = new LineEdit
        {
            PlaceholderText = "Ex.: Plot L (3 blocos)",
            TooltipText = "Nome usado para encontrar e reaproveitar este terreno.",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        _saveTerrainNameEdit.TextSubmitted += _ => { _saveTerrainDialog.Hide(); ConfirmSaveTerrainFromDialog(); };
        saveTerrainBox.AddChild(_saveTerrainNameEdit);
        _saveTerrainAnchorsCheck = new CheckBox
        {
            Text = "Incluir âncoras/SellZones no terreno",
            TooltipText = "Quando marcado, salva e restaura âncoras manuais e modelos automáticos junto com o terreno."
        };
        saveTerrainBox.AddChild(_saveTerrainAnchorsCheck);
        AddChild(_saveTerrainDialog);

        _renameProjectDialog = new ConfirmationDialog
        {
            Title = "Renomear Projeto Ativo",
            OkButtonText = "Salvar Nome",
            CancelButtonText = "Cancelar",
        };
        _renameProjectDialog.Confirmed += ConfirmRenameProject;
        _renameProjectDialog.GetOkButton().TooltipText = "Aplica o novo nome ao projeto aberto.";
        _renameProjectDialog.GetCancelButton().TooltipText = "Volta ao projeto sem aplicar o nome digitado.";

        var renBox = new VBoxContainer();
        renBox.AddThemeConstantOverride("separation", 6);
        _renameProjectDialog.AddChild(renBox);

        renBox.AddChild(new Label { Text = "Novo nome do projeto:" });
        _renameProjectEdit = new LineEdit { PlaceholderText = "Digite o nome do projeto", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Altera o nome exibido. Para escolher outro nome de arquivo, use Salvar arquivo." };
        _renameProjectEdit.TextSubmitted += _ => { ConfirmRenameProject(); _renameProjectDialog.Hide(); };
        renBox.AddChild(_renameProjectEdit);
        AddChild(_renameProjectDialog);

        _helpDialog = new AcceptDialog
        {
            Title = "Guia rápido",
            OkButtonText = "Fechar"
        };
        var helpRich = new RichTextLabel
        {
            BbcodeEnabled = true,
            ScrollActive = true,
            SelectionEnabled = true,
            CustomMinimumSize = new Vector2(0, 160),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            Text = BuildHelpGuideBbcode()
        };
        _helpDialog.GetOkButton().TooltipText = "Fecha o guia e volta ao painel.";
        _helpDialog.AddChild(helpRich);
        AddChild(_helpDialog);

        _saveProjectDialog = new FileDialog
        {
            Title = "Salvar Projeto (.fopt.json)",
            FileMode = FileDialog.FileModeEnum.SaveFile,
            Access = FileDialog.AccessEnum.Filesystem,
            Filters = new[] { "*.fopt.json ; Projeto Factory Optimizer", "*.json ; JSON" }
        };
        _saveProjectDialog.FileSelected += OnSaveProjectSelected;
        AddChild(_saveProjectDialog);

        _loadProjectDialog = new FileDialog
        {
            Title = "Abrir Projeto (.fopt.json)",
            FileMode = FileDialog.FileModeEnum.OpenFile,
            Access = FileDialog.AccessEnum.Filesystem,
            Filters = new[] { "*.fopt.json ; Projeto Factory Optimizer", "*.json ; JSON" }
        };
        _loadProjectDialog.FileSelected += path => ContinueAfterSaving(() => TryLoadProject(path, rememberDirectory: true));
        AddChild(_loadProjectDialog);
    }

    private void ContinueAfterSaving(Action next)
    {
        if (TryAutoSave())
        {
            next();
            return;
        }
        _replaceProject = next;
        _discardDialog.PopupCentered();
    }

    private void OpenHelpDialog() => _helpDialog.PopupCenteredClamped(new Vector2I(660, 540), 0.92f);

    private static string BuildHelpGuideBbcode() =>
@"[b][color=#8ad9dd]Planejar produção[/color][/b]
• Defina o produto, a taxa em itens/s e a prioridade. Abra [b]Metas adicionais[/b] para produzir vários itens juntos.
• Para buscar lucro, informe o orçamento e as máquinas que já possui. Use a notação [code]t10 drill: 2, t10 smelter: 2[/code] no inventário.
• Consulte [b]Resultado da otimização[/b] para ver a produção calculada, o espaço ocupado e os problemas de transporte.

[b][color=#8ad9dd]Projeto e arquivos[/color][/b]
• Crie um projeto vazio, copie o catálogo atual ou abra um modelo de exemplo. Os arquivos [code].fopt.json[/code] incluem o catálogo e o layout.
• Defina as dimensões X, Y e Z em células. Para terrenos em L ou obstáculos, abra [b]Terreno e física[/b].
• Cadastre as peças que o jogo oferece em [b]Peças de transporte[/b]. Ajuste a queda de itens, o suporte e a conexão direta em [b]Terreno e física[/b].

[b][color=#8ad9dd]Itens[/color][/b]
• [b]Canal / Canal custom.:[/b] define se o item vai em esteira (Solid), tubo (Fluid), duto (Gas), cabo (Energy) ou um canal próprio (ex.: [code]torque[/code]).
• [b]Valor:[/b] preço de venda ou custo unitário (ex.: [code]25[/code]).
• [b]Recurso bruto:[/b] marque só se o item puder entrar de fora mesmo tendo receita produtora (ex.: petróleo em loop de refinaria).
• [b]Tags:[/b] rótulos compartilhados (ex.: [code]@ore, @metal[/code]) para receitas genéricas.

[b][color=#8ad9dd]Máquinas[/color][/b]
• [b]Entrada (verde)[/b] recebe itens ou fluidos.
• [b]Saída (laranja)[/b] envia itens ou fluidos.
• [b]Dupla (azul-violeta)[/b] permite entrada e saída pelo mesmo conector.
• [b]Remover porta[/b] apaga as portas da face escolhida.
• [b]Voxel:[/b] esculpe o formato 3D (clique em um cubo para abrir túnel/arco/L).
• [b]Focar[/b] centraliza a câmera da prévia.
• [b]Custo construção / Gastos/s:[/b] 0, 1 ou vários recursos (ex.: vazio, [code]money:500[/code] ou [code]steel:10, circuit:4[/code] e [code]power:12, steam:3[/code]).
• [b]Máx/Plot:[/b] teto de quantas unidades desta máquina cabem na plot (0 = sem limite).
• [b]Pass-Through / PT Compartilhado:[/b] máquinas de passagem contínua (ex.: Cutter); compartilhado permite 1 máquina atender várias receitas leves juntas.
• [b]Multi-Item / Captura Aérea (porta):[/b] aceita itens misturados (Sushi/Sell Zone) ou captura itens caindo do ar.

[b][color=#8ad9dd]Receitas[/color][/b]
• [b]Máquina ou @tag:[/b] ex.: [code]smelter[/code] ou [code]@cutter[/code].
• [b]Entradas:[/b] ex.: [code]iron ore:2, coal:1[/code] (deixe vazio para brocas/extração).
• [b]Saídas:[/b] ex.: [code]iron plate:2[/code] (deixe vazio para lixeiras/sinks ou geradores puros).
• [b]Gastos op. / Gerações op.:[/b] ex.: [code]power:50[/code] em gerações para um gerador.

[b][color=#8ad9dd]Peças de transporte[/color][/b]
• [b]Geometria[/b] aceita dimensões como [code]3x1x2[/code] ou uma lista de células.
• [b]Conexões da peça[/b] permite escolher as faces de entrada e ordenar as saídas. A primeira saída compatível mantém a prioridade mesmo com a vazão esgotada.
• [b]dX, dY, dZ:[/b] quanto a peça avança à frente, sobe/desce e desloca para o lado.
• [b]Voxels ocupados:[/b] lista [code]x,y,z; ...[/code]. Exemplo rampa 2×2: [code]1,0,0; 1,1,0; 2,1,0[/code]. Omitir células do meio cria túneis/pontes (ex.: [code]3,0,0[/code]).
• [b]Obj:[/b] quantos objetos a peça gasta no Object Cap (ex.: Esteira 1×4 = [code]1[/code] obj; Teleporter = [code]2[/code]).
• [b]Teleporte, divisor, combinador e filtro[/b] definem o papel da peça na rota.

[b][color=#8ad9dd]Terreno e física[/color][/b]
• [b]g / v0 / ang:[/b] calibram a parábola da queda livre balística.
• [b]ObjCap / ItmCap / vEst:[/b] limites globais de objetos e itens físicos em trânsito.
• [b]Sushi Belts / Backboard:[/b] habilitam esteiras mistas e queda vertical reta (dx=0).
• [b]Canais Customizados:[/b] crie canais próprios com cor (ex.: [code]torque[/code], [code]#FF8800[/code]).
• [b]Regiões / Bloqueios / Âncoras / Plataformas 3D:[/b] monte plots em L, buracos, Sell Zones com portas em toda a borda e pisos elevados para 2º/3º andar.
• [b]Terrenos salvos:[/b] salve terrenos em [b]Terreno e física[/b] ou em [b]Planejar produção[/b] para reutilizá-los ao criar projetos ou layouts.

[b][color=#8ad9dd]Regras da fábrica[/color][/b]
• Escolha um alvo, uma condição e uma ação. Use essa área para bloquear transferências, proibir posições ou desativar receitas num tipo de grade.

[b][color=#8ad9dd]Mapa e Atalhos[/color][/b]
• No computador (3D): segure o botão direito para olhar/voar livremente com [b]WASD[/b] e [b]Q/E[/b] (gire a roda do mouse enquanto segura para ajustar a velocidade); [b]Alt + botão esquerdo[/b] orbita no alvo; [b]botão do meio[/b] move a câmera; [b]roda[/b] aproxima na direção do cursor.
• Use [b]F[/b] para focar a seleção, o bloco do guia ou a fábrica inteira; clique em [b]N/S/L/O/T/B[/b] no gizmo para alinhar a vista; use [b][[/b] e [b]][/b] para avançar/voltar no guia de montagem; use [b]Ctrl+S[/b] para salvar o cadastro ativo.
• Em telas sensíveis ao toque, arraste para girar, deslize com dois dedos para mover e use pinça para aproximar.
• Selecione uma peça no mapa e abra [b]Inspecionar e editar mapa[/b]. Em [b]Mais[/b] você pode filtrar andares, desfazer ou refazer edições.";

    private Control BuildProjectTab()
    {
        var (scroll, rootBox) = CatalogEditorTabs.CreateScrollTab("Project");
        rootBox.AddChild(MakeSectionTitle("Arquivos do projeto"));
        var fileGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        fileGrid.AddChild(MakeActionButton("Novo projeto", OpenNewProjectDialog, "Comece com um catálogo vazio ou copie o catálogo atual."));
        fileGrid.AddChild(MakeActionButton("Abrir arquivo", OpenLoadProjectDialog, "Abre um projeto salvo neste dispositivo ou em outra pasta."));
        fileGrid.AddChild(MakeActionButton("Salvar arquivo", OpenSaveProjectDialog, "Salva catálogo, terreno, máquinas e rotas em um arquivo .fopt.json."));
        fileGrid.AddChild(MakeActionButton("Renomear", OpenRenameProjectDialog, "Altera o nome do projeto aberto."));
        rootBox.AddChild(fileGrid);
        rootBox.AddChild(new Label
        {
            Text = "O app grava automaticamente as alterações aplicadas. Projetos novos ficam salvos neste dispositivo.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });

        rootBox.AddChild(new HSeparator());
        rootBox.AddChild(MakeSectionTitle("Modelos de exemplo"));
        _presetOption = MakeOptionButton("Mostra o projeto customizado ativo ou permite carregar um dos presets de exemplo.");
        _presetOption.AddItem("— Projeto Customizado —");
        _presetOption.GetPopup().SetItemTooltip(0, "Identifica o projeto próprio que está aberto.");
        foreach (var preset in _presets)
        {
            _presetOption.AddItem(preset.DisplayName);
            var area = preset.DefaultBuildArea.Size;
            _presetOption.GetPopup().SetItemTooltip(_presetOption.ItemCount - 1,
                $"Carrega um catálogo de exemplo com área {area.X}×{area.Y}×{area.Z} e meta inicial de {preset.DefaultTargetItemId}.");
        }
        _presetOption.ItemSelected += OnPresetDropdownSelected;
        rootBox.AddChild(_presetOption);

        rootBox.AddChild(new HSeparator());
        rootBox.AddChild(MakeSectionTitle("Grade e tamanho da região principal"));
        _rulesModeOption = MakeOptionButton("Em 2D a região principal tem uma camada. Em 3D a altura é configurável.");
        _rulesModeOption.AddItem("Grade 2D");
        _rulesModeOption.AddItem("Grade 3D");
        CatalogEditorTabs.DescribeOptions(_rulesModeOption, "Usa uma região principal com uma camada.",
            "Permite definir uma altura para a região principal e organizar a fábrica em vários andares.");
        _rulesModeOption.ItemSelected += _ => ApplyGradeDimension();
        rootBox.AddChild(_rulesModeOption);

        var areaGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        areaGrid.AddThemeConstantOverride("h_separation", 4);
        _areaXSpin = MakeSpinBox(1, 1000, 1, 16, "X:", "Largura em células. Para somar regiões ou criar obstáculos, use Terreno e física.");
        _areaYSpin = MakeSpinBox(1, 256, 1, 6, "Y:", "Altura máxima Y da plot em andares (em 2D fica fixo em 1).");
        _areaZSpin = MakeSpinBox(1, 1000, 1, 12, "Z:", "Profundidade da região principal em células.");
        _areaXSpin.ValueChanged += _ => ResizePrimaryPlot();
        _areaYSpin.ValueChanged += _ => ResizePrimaryPlot();
        _areaZSpin.ValueChanged += _ => ResizePrimaryPlot();
        areaGrid.AddChild(_areaXSpin);
        areaGrid.AddChild(_areaYSpin);
        areaGrid.AddChild(_areaZSpin);
        rootBox.AddChild(areaGrid);

        rootBox.AddChild(new HSeparator());
        rootBox.AddChild(MakeFieldLabel("Limite adicional do canal sólido (itens/s)"));
        _beltCapSpin = MakeSpinBox(0, 100000, 0.01, 0, "", "Use 0 para deixar o limite a cargo da vazão de cada peça.");
        _beltCapSpin.ValueChanged += rate => _session.ConfigureBeltRate(rate);
        rootBox.AddChild(_beltCapSpin);
        return scroll;
    }

    private Control BuildOptimizeTab()
    {
        var (scroll, rootBox) = CatalogEditorTabs.CreateScrollTab("Planner");
        rootBox.AddChild(MakeSectionTitle("Objetivo"));
        _plannerModeOption = MakeOptionButton("Meta Fixa: produz uma taxa exata (/s).\nEncher Plot: maximiza lucro ($/min) usando inventário, orçamento e espaço.");
        _plannerModeOption.AddItem("Atingir uma taxa de produção");
        _plannerModeOption.AddItem("Buscar o maior lucro");
        CatalogEditorTabs.DescribeOptions(_plannerModeOption, "Calcula as receitas e máquinas para a taxa de produção informada.",
            "Busca o plano mais lucrativo dentro do espaço, orçamento e estoque disponíveis.");
        _plannerModeOption.ItemSelected += idx => UpdatePlannerModeVisibility((int)idx);
        rootBox.AddChild(_plannerModeOption);

        _fixedTargetBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _fixedTargetBox.AddThemeConstantOverride("separation", 6);
        rootBox.AddChild(_fixedTargetBox);

        _fixedTargetBox.AddChild(MakeFieldLabel("Produto"));
        _targetItemOption = MakeOptionButton("Item final que você deseja produzir na fábrica.");
        _fixedTargetBox.AddChild(_targetItemOption);

        _fixedTargetBox.AddChild(MakeFieldLabel("Meta em itens por segundo"));
        _targetRateSpin = MakeSpinBox(0.01, 10000, 0.01, 2.0, "", "Quantidade desejada por segundo do item escolhido.\nExemplo: 2 = 120 itens/min.");
        _fixedTargetBox.AddChild(_targetRateSpin);

        _fixedTargetBox.AddChild(MakeFieldLabel("Prioridade"));
        _objectiveOption = MakeOptionButton("Critério matemático principal que o Simplex LP vai minimizar.");
        _objectiveOption.AddItem("Menos máquinas");
        _objectiveOption.AddItem("Menor área no chão");
        _objectiveOption.AddItem("Menor consumo de energia");
        _objectiveOption.AddItem("Menor custo de matéria-prima");
        CatalogEditorTabs.DescribeOptions(_objectiveOption, "Dá prioridade à quantidade de máquinas necessárias.",
            "Dá prioridade à soma das áreas das bases das máquinas.",
            "Dá prioridade ao menor consumo de energia cadastrado.",
            "Dá prioridade ao menor custo cadastrado dos insumos externos.");
        _fixedTargetBox.AddChild(_objectiveOption);
        _btnRecipeTree = MakeActionButton("Ver árvore da meta", () => OpenRecipeTree(false),
            "Calcula receitas, insumos e máquinas para a meta sem alterar o mapa.");
        _fixedTargetBox.AddChild(_btnRecipeTree);

        _plotProfitBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Visible = false };
        _plotProfitBox.AddThemeConstantOverride("separation", 6);
        rootBox.AddChild(_plotProfitBox);

        _plotProfitBox.AddChild(MakeFieldLabel("Produto para vender"));
        _profitFocusItemOption = MakeOptionButton("Escolha um produto específico para maximizar ou deixe em Automático para o Simplex escolher o mais lucrativo.");
        _plotProfitBox.AddChild(_profitFocusItemOption);

        _plotProfitBox.AddChild(MakeFieldLabel("Mínimo de máquinas em produção"));
        _minimumMachinesEdit = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 62),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            WrapMode = TextEdit.LineWrappingMode.Boundary,
            PlaceholderText = "Nome da máquina: quantidade",
            TooltipText = "Informe um tipo de máquina e a quantidade mínima em cada linha. A meta exige entregas de produção e é salva no projeto."
        };
        _minimumMachinesEdit.FocusExited += () => TrySaveMinimumMachineGoals();
        _plotProfitBox.AddChild(_minimumMachinesEdit);

        _plotProfitBox.AddChild(MakeFieldLabel("Orçamento para compras (0 ou vazio = sem limite)"));
        _budgetEdit = new LineEdit
        {
            Text = "5000",
            PlaceholderText = "Ex.: 0, 5000, 1.5M, 2.5e9, 4Qa",
            TooltipText = "Dinheiro disponível para comprar máquinas, transporte e estruturas.\nDeixe 0 ou vazio para orçamento ilimitado.\nAceita notação científica (1e6, 2.5e9) e abreviada (K, M, B, T, Qa, Qi...).\nExemplos: 5000 | 1.5M | 2.5B | 4Qa | 1e12",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        _plotProfitBox.AddChild(_budgetEdit);

        _inventoryOnlyCheck = new CheckBox
        {
            Text = "Usar apenas o inventário",
            TooltipText = "Trava compras em $0. Informe as máquinas e peças que você já tem."
        };
        _inventoryOnlyCheck.Toggled += on => _budgetEdit.Editable = !on;
        _plotProfitBox.AddChild(_inventoryOnlyCheck);

        _plotProfitBox.AddChild(MakeFieldLabel("Inventário de máquinas e peças"));
        _inventoryTextEdit = new TextEdit
        {
            CustomMinimumSize = new Vector2(0, 62),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            PlaceholderText = "Ex.: t10 drill: 2, t10 smelter: 2",
            WrapMode = TextEdit.LineWrappingMode.Boundary,
            TooltipText = "Máquinas que você já possui (custo $0).\nFormatos aceitos: 'T10 Drill: 2' ou 'T10 Smelter x2' separados por vírgula ou quebra de linha."
        };
        _plotProfitBox.AddChild(_inventoryTextEdit);

        rootBox.AddChild(MakeFieldLabel("Terreno para o layout"));
        var terrainRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _plannerTerrainOption = MakeOptionButton("Aplica um terreno salvo (regiões, bloqueios e plataformas) antes de otimizar.");
        _plannerTerrainOption.ItemSelected += idx => OnPlannerTerrainSelected((int)idx);
        var btnSaveTerrain = MakeActionButton("Salvar", OpenSaveTerrainDialog, "Salva o terreno atual para reutilizar em outros layouts e projetos.");
        btnSaveTerrain.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        btnSaveTerrain.CustomMinimumSize = new Vector2(88, 44);
        terrainRow.AddChild(_plannerTerrainOption);
        terrainRow.AddChild(btnSaveTerrain);
        rootBox.AddChild(terrainRow);

        _plannerHint = MakeFieldLabel("");
        _plannerHint.Visible = false;
        rootBox.AddChild(_plannerHint);
        _btnOptimize = MakeActionButton("Otimizar fábrica", () => RunOptimizationAsync(showResult: true), "Calcula produção, posicionamento, rotas e validação.");
        _btnOptimize.Name = "Optimize";
        _btnOptimize.ThemeTypeVariation = "OptimizeButton";
        _btnOptimize.CustomMinimumSize = new Vector2(0, 46);
        rootBox.AddChild(_btnOptimize);
        _optimizeTimerLabel = MakeFieldLabel("");
        _optimizeTimerLabel.Visible = false;
        rootBox.AddChild(_optimizeTimerLabel);

        var optLogActions = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _btnCancelOptimize = MakeActionButton("Cancelar", CancelActiveOptimization, "Interrompe a otimização em andamento imediatamente.");
        _btnCancelOptimize.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _btnCancelOptimize.Visible = false;
        optLogActions.AddChild(_btnCancelOptimize);
        _btnCopyOptimizeLog = MakeActionButton("Copiar log", CopyOptimizeLogToClipboard, "Copia o log passo a passo da otimização para a área de transferência.");
        _btnCopyOptimizeLog.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _btnCopyOptimizeLog.Visible = false;
        optLogActions.AddChild(_btnCopyOptimizeLog);
        rootBox.AddChild(optLogActions);

        _optimizeLogBox = new FoldableContainer { Title = "Log do otimizador", Folded = false, Visible = false };
        _optimizeLogText = new TextEdit
        {
            Editable = false,
            CustomMinimumSize = new Vector2(0, 150),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            WrapMode = TextEdit.LineWrappingMode.Boundary,
            PlaceholderText = "O progresso passo a passo do otimizador aparecerá aqui…",
            TooltipText = "Mostra as tentativas de cálculo e os motivos de falhas ou interrupções."
        };
        _optimizeLogBox.AddChild(_optimizeLogText);
        rootBox.AddChild(_optimizeLogBox);

        var resBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        resBox.AddChild(MakeFieldLabel("CPU & RAM (ajustável antes ou durante o cálculo)"));

        var cpuRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _cpuModeOption = MakeOptionButton("Controla quantas tarefas do cálculo rodam ao mesmo tempo e com qual prioridade.");
        _cpuModeOption.AddItem("CPU: Automático", (int)CpuScheduleMode.Auto);
        _cpuModeOption.AddItem("CPU: Econômico", (int)CpuScheduleMode.Eco);
        _cpuModeOption.AddItem("CPU: Balanceado", (int)CpuScheduleMode.Balanced);
        _cpuModeOption.AddItem("CPU: Máximo", (int)CpuScheduleMode.Max);
        CatalogEditorTabs.DescribeOptions(_cpuModeOption,
            "Ajusta o paralelismo e a prioridade de acordo com o foco da janela.",
            "Usa uma tarefa de cálculo por vez, com prioridade de CPU baixa.",
            "Usa até metade do limite de tarefas escolhido, com prioridade abaixo da normal.",
            "Usa todo o limite de tarefas escolhido, com prioridade normal.");
        _cpuModeOption.ItemSelected += _ => ApplyResourceControlsToActiveRun();
        cpuRow.AddChild(_cpuModeOption);

        int maxCpus = System.Math.Max(1, System.Environment.ProcessorCount);
        _cpuThreadsSpin = new SpinBox
        {
            MinValue = 1,
            MaxValue = maxCpus,
            Step = 1,
            Value = maxCpus,
            Prefix = "Núcleos: ",
            TooltipText = $"Número máximo de threads paralelas (1 a {maxCpus})."
        };
        _cpuThreadsSpin.ValueChanged += _ => ApplyResourceControlsToActiveRun();
        cpuRow.AddChild(_cpuThreadsSpin);
        resBox.AddChild(cpuRow);

        _ramCapOption = MakeOptionButton("Escolha o limite manual de memória a partir do qual o otimizador tenta reduzir o consumo.");
        _ramCapOption.AddItem("RAM: Sem limite", 0);
        _ramCapOption.AddItem("RAM: 512 MB", 512);
        _ramCapOption.AddItem("RAM: 1024 MB", 1024);
        _ramCapOption.AddItem("RAM: 2048 MB", 2048);
        _ramCapOption.AddItem("RAM: 4096 MB", 4096);
        _ramCapOption.GetPopup().SetItemTooltip(0, "Mantém o cálculo sem um limite manual de memória.");
        for (int i = 1; i < _ramCapOption.ItemCount; i++)
            _ramCapOption.GetPopup().SetItemTooltip(i, $"Ao atingir {_ramCapOption.GetItemId(i)} MB, o otimizador reduz o paralelismo e tenta liberar memória.");
        _ramCapOption.ItemSelected += _ => ApplyResourceControlsToActiveRun();
        resBox.AddChild(_ramCapOption);

        _resUsageLabel = MakeFieldLabel($"RAM: {OptimizationRunControl.GetCurrentMemoryBytes() / (1024.0 * 1024.0):0.0}MB | Workers: 0/{maxCpus}");
        resBox.AddChild(_resUsageLabel);
        rootBox.AddChild(resBox);

        _extraTargets = new FoldableContainer { Title = "Metas adicionais", Folded = true };
        rootBox.AddChild(_extraTargets);
        var multiBox = new VBoxContainer();
        _extraTargets.AddChild(multiBox);
        multiBox.AddChild(MakeFieldLabel("Selecione o produto e a taxa acima. A lista substitui a meta única."));
        var multiBtns = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        multiBtns.AddChild(MakeActionButton("Adicionar meta", AddCurrentToMultiTargets, "Adiciona à lista o produto e a taxa selecionados."));
        multiBtns.AddChild(MakeActionButton("Limpar metas", () => { _multiTargets.Clear(); RefreshMultiTargetsList(); }, "Volta a usar apenas a meta única."));
        multiBox.AddChild(multiBtns);
        _multiTargetsList = new ItemList { CustomMinimumSize = new Vector2(0, 60),
            TooltipText = "Mostra os itens e as taxas que foram adicionados como metas da fábrica." };
        multiBox.AddChild(_multiTargetsList);

        _useModulesCheck = new CheckBox
        {
            Text = "Agrupar módulos repetidos",
            TooltipText = "Quando há várias cópias da mesma cadeia, agrupa em blocos idênticos organizados em fileiras.",
            ButtonPressed = true
        };
        rootBox.AddChild(_useModulesCheck);
        return scroll;
    }

    private Control BuildInspectionTab()
    {
        var (scroll, rootBox) = CatalogEditorTabs.CreateScrollTab("Inspection");
        _buildGuidePanel = new BuildGuidePanel { Name = "BuildGuidePanel" };
        _buildGuidePanel.VisualStateChanged += SyncRenderSettingsFromGuide;
        _buildGuidePanel.FocusBoundsRequested += FocusOnBoundingBox;
        _buildGuidePanel.ProgressChanged += SaveBuildGuideProgress;
        rootBox.AddChild(_buildGuidePanel);
        rootBox.AddChild(new HSeparator());

        rootBox.AddChild(MakeSectionTitle("Seleção no mapa"));
        _inspectorText = new RichTextLabel
        {
            CustomMinimumSize = new Vector2(0, 92),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            BbcodeEnabled = true,
            Text = "Clique ou toque para selecionar uma peça. Use Ctrl e clique para adicionar ou retirar peças da seleção."
        };
        rootBox.AddChild(_inspectorText);

        _filterItemBox = new VBoxContainer { Visible = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _filterItemBox.AddThemeConstantOverride("separation", 4);
        _filterItemBox.AddChild(MakeFieldLabel("Item filtrado (Filter Container)"));
        _filterItemOption = MakeOptionButton("Escolha qual item este filtro deve puxar manualmente ou deixe em Automático (1º item que chegar).");
        _filterItemOption.ItemSelected += idx => OnInspectorFilterItemSelected((int)idx);
        _filterItemBox.AddChild(_filterItemOption);
        rootBox.AddChild(_filterItemBox);

        var editGrid = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        editGrid.AddThemeConstantOverride("h_separation", 4);
        editGrid.AddThemeConstantOverride("v_separation", 4);
        editGrid.AddChild(MakeActionButton("← X-", () => _session.TryMoveSelected(new GridCoord3D(-1, 0, 0)), "Move a máquina selecionada 1 célula para Oeste (X-)."));
        editGrid.AddChild(MakeActionButton("→ X+", () => _session.TryMoveSelected(new GridCoord3D(1, 0, 0)), "Move a máquina selecionada 1 célula para Leste (X+)."));
        editGrid.AddChild(MakeActionButton("↑ Z-", () => _session.TryMoveSelected(new GridCoord3D(0, 0, -1)), "Move a máquina selecionada 1 célula para Norte (Z-)."));
        editGrid.AddChild(MakeActionButton("↓ Z+", () => _session.TryMoveSelected(new GridCoord3D(0, 0, 1)), "Move a máquina selecionada 1 célula para Sul (Z+)."));
        editGrid.AddChild(MakeActionButton("▲ Y+", () => _session.TryMoveSelected(new GridCoord3D(0, 1, 0)), "Sobe a máquina selecionada 1 andar (Y+, modo 3D)."));
        editGrid.AddChild(MakeActionButton("▼ Y-", () => _session.TryMoveSelected(new GridCoord3D(0, -1, 0)), "Desce a máquina selecionada 1 andar (Y-, modo 3D)."));
        editGrid.AddChild(MakeActionButton("↻ Girar", () => _session.TryRotateSelected(1), "Gira a máquina selecionada 90° no sentido horário (atalho: R)."));
        editGrid.AddChild(MakeActionButton("🔄 Rotas", () => _session.ReRouteActiveLayout(), "Recalcula apenas as esteiras/tubos mantendo as máquinas onde você colocou."));
        rootBox.AddChild(editGrid);

        rootBox.AddChild(new HSeparator());
        rootBox.AddChild(MakeSectionTitle("Inserir máquina"));
        _manualMachineOpt = MakeOptionButton("Escolha uma máquina do catálogo para inserir manualmente na plot.");
        rootBox.AddChild(_manualMachineOpt);

        var manualPosGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        manualPosGrid.AddThemeConstantOverride("h_separation", 4);
        _manXSpin = MakeSpinBox(0, 1000, 1, 0, "mX:", "Coordenada X onde a máquina manual será inserida.");
        _manYSpin = MakeSpinBox(0, 255, 1, 0, "mY:", "Andar Y onde a máquina manual será inserida.");
        _manZSpin = MakeSpinBox(0, 1000, 1, 0, "mZ:", "Coordenada Z onde a máquina manual será inserida.");
        manualPosGrid.AddChild(_manXSpin);
        manualPosGrid.AddChild(_manYSpin);
        manualPosGrid.AddChild(_manZSpin);
        rootBox.AddChild(manualPosGrid);

        var manualButtons = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        manualButtons.AddChild(MakeActionButton("Inserir", PlaceManualMachineFromInputs, "Insere a máquina escolhida na coordenada acima."));
        manualButtons.AddChild(MakeActionButton("Remover seleção", () => _session.TryRemoveSelected(), "Remove a máquina selecionada no mapa."));
        rootBox.AddChild(manualButtons);

        rootBox.AddChild(new HSeparator());
        rootBox.AddChild(MakeSectionTitle("Inserir transporte"));
        _manualTransportOpt = MakeOptionButton("Escolha uma peça de transporte do catálogo para inserir manualmente na coordenada mX/mY/mZ acima.");
        rootBox.AddChild(_manualTransportOpt);

        _manualTransportHeadingOpt = MakeOptionButton("Direção inicial da peça de transporte ao inserir (também pode girar depois com R).");
        _manualTransportHeadingOpt.AddItem("Direção: Leste (+X)");
        _manualTransportHeadingOpt.AddItem("Direção: Sul (+Z)");
        _manualTransportHeadingOpt.AddItem("Direção: Oeste (-X)");
        _manualTransportHeadingOpt.AddItem("Direção: Norte (-Z)");
        CatalogEditorTabs.DescribeOptions(_manualTransportHeadingOpt,
            "Gira o eixo leste local da peça para +X do mapa.", "Gira o eixo leste local da peça para +Z do mapa.",
            "Gira o eixo leste local da peça para −X do mapa.", "Gira o eixo leste local da peça para −Z do mapa.");
        rootBox.AddChild(_manualTransportHeadingOpt);

        var transportButtons = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        transportButtons.AddChild(MakeActionButton("Inserir transp.", PlaceManualTransportFromInputs, "Insere a peça de transporte escolhida na coordenada mX/mY/mZ acima."));
        transportButtons.AddChild(MakeActionButton("Remover transp.", RemoveSelectedTransportFromUi, "Remove a peça de transporte selecionada no mapa (ou use Del)."));
        rootBox.AddChild(transportButtons);
        return scroll;
    }

    private Control BuildResultTab()
    {
        var (scroll, rootBox) = CatalogEditorTabs.CreateScrollTab("Result");
        rootBox.AddChild(MakeSectionTitle("Relatório de produção e layout"));
        rootBox.AddChild(MakeActionButton("Ver árvore da fábrica", () => OpenRecipeTree(true),
            "Mostra os fluxos calculados e as ligações montadas no mapa."));
        rootBox.AddChild(MakeActionButton("Simular fluxo", ShowTransportTimeline,
            "Simula 30 s. Em linhas com retiradas laterais, mede 5 min após o enchimento das esteiras."));
        _reportText = new RichTextLabel
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FitContent = true,
            ScrollActive = false,
            SelectionEnabled = true,
            BbcodeEnabled = true
        };
        rootBox.AddChild(_reportText);
        return scroll;
    }

    private void ShowTransportTimeline()
    {
        if (_session.ActiveLayout is not { } layout ||
            (layout.Routes.Count == 0 && !layout.Placeables.Values.OfType<MachineInstance>().Any(machine => machine.Definition.Buffers.Count > 0)))
        {
            _statusLabel.Text = "Calcule as rotas do layout antes de simular o fluxo.";
            return;
        }

        var lines = new List<string>();
        foreach (var group in (_session.LatestValidation?.Errors ?? [])
            .Where(e => e.Code is "BELT_INPUT_REQUIRED" or "OFFSET_EXIT_DISCONNECTED" or "OUTPUT_DROP_SIGHT_EXCEEDED").GroupBy(e => e.Code))
            lines.Add($"Rotas sem conexão válida: {group.Select(e => e.EntityId).Distinct().Count()}. {group.First().Message}");
        var conflicts = _session.LatestValidation?.Errors
            .Where(e => e.Code is "MACHINE_OUTPUT_PRIORITY" or "TRANSPORT_OUTPUT_PRIORITY")
            .ToArray();
        if (conflicts is { Length: > 0 })
        {
            int blockedRoutes = conflicts.Select(e => e.EntityId).Distinct().Count();
            lines.Add($"Rotas bloqueadas pela prioridade de saída: {blockedRoutes}. Confira {conflicts[0].EntityId} em {conflicts[0].Location}.");
        }
        TransportTimelineResult result;
        if (layout.Routes.Values.Any(r => r.IsSidePickup))
        {
            var (warmup, measured) = TransportTimeline.MeasureProduction(layout, _session.Catalog);
            result = measured;
            if (!warmup.Truncated && !result.Truncated)
            {
                lines.Add($"Medição de {result.Seconds / 60:0.#} min após {warmup.Seconds / 60:0.#} min de partida");
                var sellers = layout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone)
                    .SelectMany(a => a.GetExternalPorts()).Select(p => p.Key).ToHashSet();
                foreach (var group in result.Deliveries.Where(d => layout.Routes.TryGetValue(d.RouteId, out var r) &&
                    sellers.Contains(r.TargetPort.Key)).GroupBy(d => d.ItemId))
                {
                    bool packed = _session.Catalog.Items.GetValueOrDefault(group.Key)?.Package is not null;
                    double sold = group.Sum(d => packed ? d.Volumes : (double)d.Units);
                    lines.Add($"{group.Key} · {sold * 60 / result.Seconds:N1}/min vendidos em {group.Count(d => d.Units > 0)} rotas");
                }
                lines.Add($"Volumes em espera nas entradas · início {warmup.Machines.Sum(m => m.WaitingOutside)} · fim {result.Machines.Sum(m => m.WaitingOutside)}");
            }
        }
        else result = TransportTimeline.Run(layout, _session.Catalog);
        lines.Add($"Janela de {result.Seconds:0.#} s • pico de fila nas peças: {result.PeakTransportQueue} volumes");
        lines.Add($"Lotes esperando processamento: {result.PeakPackingQueue}");
        lines.Add("A produção de origem segue a vazão planejada.");
        if (result.Truncated) lines.Add("O ensaio atingiu o limite de eventos.");
        if (result.MixedCapacityUnmeasured) lines.Add("Há trechos mistos sem um limite específico cadastrado.");
        foreach (var delivery in result.Deliveries.Take(16))
            lines.Add($"{delivery.RouteId} · {delivery.ItemId} · {delivery.Volumes} volume(s) · {delivery.Units} unidade(s)");
        if (result.Deliveries.Count > 16) lines.Add($"Mais {result.Deliveries.Count - 16} rotas.");
        foreach (var machine in result.Machines.OrderByDescending(machine => machine.WrongItemAtFront).Take(6))
        {
            string blocked = machine.WrongItemAtFront ? " · travada por item à frente" : "";
            lines.Add($"{machine.MachineId}{blocked} · {machine.Contents} · em espera na entrada: {machine.WaitingOutside}");
        }

        var dialog = new AcceptDialog { Title = "Simulação de transporte" };
        var log = new RichTextLabel { Text = string.Join("\n", lines), SelectionEnabled = true, CustomMinimumSize = new Vector2(216, 210) };
        dialog.AddChild(log);
        dialog.Confirmed += dialog.QueueFree;
        dialog.Canceled += dialog.QueueFree;
        AddChild(dialog);
        dialog.PopupCenteredClamped(new Vector2I(540, 420), 0.9f);
    }

    private Control BuildViewTab()
    {
        var (scroll, rootBox) = CatalogEditorTabs.CreateScrollTab("View");
        rootBox.AddChild(MakeSectionTitle("Andares visíveis"));
        _layerModeOption = MakeOptionButton("Controla quais andares Y aparecem no mapa.");
        _layerModeOption.AddItem("Todos os andares");
        _layerModeOption.AddItem("Apenas o andar selecionado");
        _layerModeOption.AddItem("Até o andar selecionado");
        _layerModeOption.AddItem("Raio X do andar selecionado");
        CatalogEditorTabs.DescribeOptions(_layerModeOption, "Mostra peças de todas as alturas.",
            "Oculta as peças que não passam pelo andar Y escolhido.",
            "Mostra o andar Y escolhido e tudo que fica abaixo dele.",
            "Destaca o andar Y escolhido e mostra os demais andares de forma translúcida.");
        _layerModeOption.ItemSelected += _ => UpdateLayerFilterFromInputs();
        rootBox.AddChild(_layerModeOption);
        _layerYSpin = MakeSpinBox(0, 255, 1, 0, "Y", "Andar focado pelo filtro de camadas.");
        _layerYSpin.ValueChanged += _ => UpdateLayerFilterFromInputs();
        rootBox.AddChild(_layerYSpin);
        return scroll;
    }

    private void OpenNewProjectDialog()
    {
        _newProjectNameEdit.Text = "Meu Projeto";
        _newProjectModeOpt.Selected = _rulesModeOption.Selected;
        PopulateSavedTerrainSelectors();
        _newProjectTerrainOpt.Selected = 0;
        _newProjectCloneCheck.ButtonPressed = false;
        _newProjectDialog.PopupCentered();
        _newProjectNameEdit.GrabFocus();
        _newProjectNameEdit.SelectAll();
    }

    private void ConfirmCreateNewProject()
    {
        string rawName = _newProjectNameEdit.Text.Trim();
        string projectName = string.IsNullOrWhiteSpace(rawName) ? "Novo Projeto" : rawName;

        bool is3D = _newProjectModeOpt.Selected == 1;
        bool cloneCatalog = _newProjectCloneCheck.ButtonPressed;
        SavedTerrain? initialTerrain = null;
        if (_newProjectTerrainOpt.Selected > 0 && _newProjectTerrainOpt.Selected < _newProjectTerrainOpt.ItemCount)
        {
            string terrainName = _newProjectTerrainOpt.GetItemMetadata(_newProjectTerrainOpt.Selected).AsString();
            initialTerrain = GetMergedSavedTerrains()
                .FirstOrDefault(t => string.Equals(t.Name, terrainName, StringComparison.OrdinalIgnoreCase));
        }

        _multiTargets.Clear();
        RefreshMultiTargetsList();
        _currentPick = ViewportPickResult.Empty;

        _session.CreateNewProject(projectName, is3D: is3D, cloneCurrentCatalog: cloneCatalog);
        if (initialTerrain is not null)
            _session.ApplySavedTerrain(initialTerrain);
        SyncControlsFromSession();
        RefocusCameraRequested?.Invoke();
        ShowPage(cloneCatalog ? WorkspacePage.Planner : WorkspacePage.Items);
    }

    private void OpenSaveTerrainDialog()
    {
        _saveTerrainNameEdit.Text = _session.ActiveTerrainName ?? "";
        _saveTerrainAnchorsCheck.ButtonPressed = false;
        _saveTerrainDialog.PopupCentered();
        _saveTerrainNameEdit.GrabFocus();
        _saveTerrainNameEdit.SelectAll();
    }

    private void ConfirmSaveTerrainFromDialog()
    {
        string name = _saveTerrainNameEdit.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _statusLabel.Text = "Informe um nome para salvar o terreno.";
            return;
        }
        SaveCurrentTerrainFromUi(name, _saveTerrainAnchorsCheck.ButtonPressed);
    }

    private void LoadGlobalTerrains()
    {
        try
        {
            string path = ProjectSettings.GlobalizePath(TerrainsLibraryPath);
            _globalTerrains.Clear();
            _globalTerrains.AddRange(_terrainLibraryRepo.LoadFromFile(path));
        }
        catch (Exception ex)
        {
            _globalTerrains.Clear();
            GD.PushWarning($"Não foi possível carregar a biblioteca de terrenos: {ex.Message}");
        }
    }

    private void SaveGlobalTerrains()
    {
        try
        {
            string path = ProjectSettings.GlobalizePath(TerrainsLibraryPath);
            _terrainLibraryRepo.SaveToFile(path, _globalTerrains);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Não foi possível salvar a biblioteca de terrenos: {ex.Message}");
            _statusLabel.Text = $"Falha ao gravar biblioteca local de terrenos: {ex.Message}";
        }
    }

    private IReadOnlyList<SavedTerrain> GetMergedSavedTerrains()
    {
        var merged = new Dictionary<string, SavedTerrain>(StringComparer.OrdinalIgnoreCase);
        foreach (var terrain in _globalTerrains)
            merged[terrain.Name] = terrain;
        foreach (var terrain in _session.SavedTerrains)
            merged[terrain.Name] = terrain;

        return merged.Values
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void SaveCurrentTerrainFromUi(string name, bool includeAnchors)
    {
        try
        {
            var saved = _session.SaveCurrentTerrain(name, includeAnchors);
            int globalIdx = _globalTerrains.FindIndex(t => string.Equals(t.Name, saved.Name, StringComparison.OrdinalIgnoreCase));
            if (globalIdx >= 0) _globalTerrains[globalIdx] = saved;
            else _globalTerrains.Add(saved);

            SaveGlobalTerrains();
            PopulateSavedTerrainSelectors();
            _plotTab.RefreshSavedTerrainsList();
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Erro ao salvar terreno: {ex.Message}";
        }
    }

    private void ApplySavedTerrainFromUi(string name)
    {
        var terrain = GetMergedSavedTerrains()
            .FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (terrain is null)
        {
            _statusLabel.Text = $"Terreno '{name}' não encontrado.";
            return;
        }

        _session.ApplySavedTerrain(terrain);
        SyncControlsFromSession();
        RefocusCameraRequested?.Invoke();
    }

    private void DeleteSavedTerrainFromUi(string name)
    {
        string cleanName = name.Trim();
        if (string.IsNullOrWhiteSpace(cleanName)) return;

        int removedGlobal = _globalTerrains.RemoveAll(t => string.Equals(t.Name, cleanName, StringComparison.OrdinalIgnoreCase));
        if (removedGlobal > 0)
            SaveGlobalTerrains();

        bool removedProject = _session.DeleteSavedTerrain(cleanName);
        if (!removedProject && removedGlobal > 0)
            _statusLabel.Text = $"Terreno removido da biblioteca: {cleanName}.";

        PopulateSavedTerrainSelectors();
        _plotTab.RefreshSavedTerrainsList();
    }

    private void OnPlannerTerrainSelected(int idx)
    {
        if (_updatingTerrainSelectors || idx <= 0 || idx >= _plannerTerrainOption.ItemCount)
            return;
        string name = _plannerTerrainOption.GetItemMetadata(idx).AsString();
        if (!string.IsNullOrWhiteSpace(name))
            ApplySavedTerrainFromUi(name);
    }

    private void PopulateSavedTerrainSelectors()
    {
        if (_plannerTerrainOption is null && _newProjectTerrainOpt is null)
            return;

        _updatingTerrainSelectors = true;
        try
        {
            var terrains = GetMergedSavedTerrains();
            var size = _session.BuildSpace.OverallBounds.Size;
            string currentSummary = _session.BuildSpace.AllowedRegions.Count == 1
                ? $"Terreno atual ({size.X}×{size.Y}×{size.Z})"
                : $"Terreno atual ({_session.BuildSpace.AllowedRegions.Count} reg. {size.X}×{size.Y}×{size.Z})";

            if (_plannerTerrainOption is not null)
            {
                _plannerTerrainOption.Clear();
                _plannerTerrainOption.AddItem(currentSummary);
                _plannerTerrainOption.SetItemMetadata(0, "");
                int selectedIdx = 0;
                bool hasExplicitActive = !string.IsNullOrWhiteSpace(_session.ActiveTerrainName) &&
                    terrains.Any(t => string.Equals(t.Name, _session.ActiveTerrainName, StringComparison.OrdinalIgnoreCase));
                bool matchedGeometry = false;

                for (int i = 0; i < terrains.Count; i++)
                {
                    var t = terrains[i];
                    int optIdx = _plannerTerrainOption.ItemCount;
                    _plannerTerrainOption.AddItem($"{t.Name} · {t.DescribeSummary()}");
                    _plannerTerrainOption.SetItemMetadata(optIdx, t.Name);

                    bool isActive = hasExplicitActive
                        ? string.Equals(t.Name, _session.ActiveTerrainName, StringComparison.OrdinalIgnoreCase)
                        : (!matchedGeometry && t.MatchesGeometry(_session.BuildSpace));
                    if (isActive)
                    {
                        selectedIdx = optIdx;
                        matchedGeometry = true;
                    }
                }

                _plannerTerrainOption.Selected = selectedIdx;
            }

            if (_newProjectTerrainOpt is not null)
            {
                string? prevName = _newProjectTerrainOpt.ItemCount > 0 && _newProjectTerrainOpt.Selected > 0
                    ? _newProjectTerrainOpt.GetItemMetadata(_newProjectTerrainOpt.Selected).AsString()
                    : null;

                _newProjectTerrainOpt.Clear();
                _newProjectTerrainOpt.AddItem("Padrão (retangular)");
                _newProjectTerrainOpt.SetItemMetadata(0, "");
                int selectedIdx = 0;

                for (int i = 0; i < terrains.Count; i++)
                {
                    var t = terrains[i];
                    int optIdx = _newProjectTerrainOpt.ItemCount;
                    _newProjectTerrainOpt.AddItem($"{t.Name} · {t.DescribeSummary()}");
                    _newProjectTerrainOpt.SetItemMetadata(optIdx, t.Name);
                    if (!string.IsNullOrEmpty(prevName) && string.Equals(t.Name, prevName, StringComparison.OrdinalIgnoreCase))
                        selectedIdx = optIdx;
                }

                _newProjectTerrainOpt.Selected = selectedIdx;
            }
        }
        finally
        {
            _updatingTerrainSelectors = false;
        }
    }

    private void OpenRenameProjectDialog()
    {
        _renameProjectEdit.Text = _session.ActiveProfileName;
        _renameProjectDialog.PopupCentered();
        _renameProjectEdit.GrabFocus();
        _renameProjectEdit.SelectAll();
    }

    private void ConfirmRenameProject()
    {
        string name = _renameProjectEdit.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _statusLabel.Text = "Digite um nome válido para renomear o projeto.";
            return;
        }
        _session.RenameProject(name);
    }

    private void OpenSaveProjectDialog()
    {
        _saveProjectDialog.CurrentDir = ProjectDialogDirectory();
        _saveProjectDialog.CurrentFile = $"{ProjectFileStem()}.fopt.json";
        _saveProjectDialog.PopupCenteredClamped(new Vector2I(700, 440), 0.95f);
    }

    private void OpenLoadProjectDialog()
    {
        _loadProjectDialog.CurrentDir = ProjectDialogDirectory();
        _loadProjectDialog.CurrentFile = "";
        _loadProjectDialog.PopupCenteredClamped(new Vector2I(700, 440), 0.95f);
    }

    private string ProjectDialogDirectory()
    {
        string last = _preferences.GetValue("workspace", "project_directory", "").AsString();
        if (Directory.Exists(last)) return last;

        string? current = Path.GetDirectoryName(_session.CurrentFilePath);
        string local = Path.GetFullPath(ProjectSettings.GlobalizePath(LocalProjectsPath));
        if (current is not null && Directory.Exists(current) &&
            !string.Equals(Path.TrimEndingDirectorySeparator(current), Path.TrimEndingDirectorySeparator(local), StringComparison.OrdinalIgnoreCase))
            return current;

        string bundled = ProjectSettings.GlobalizePath("res://");
        return Directory.Exists(bundled) ? bundled : Path.GetDirectoryName(OS.GetExecutablePath()) ?? local;
    }

    private string ProjectFileStem()
    {
        string name = Regex.Replace(_session.ActiveProfileName.ToLowerInvariant(), @"[^a-z0-9_\-]+", "_").Trim('_');
        if (name.Length > 80) name = name[..80];
        return name.Length == 0 ? "projeto" : name;
    }

    private void OnPresetDropdownSelected(long dropdownIndex)
    {
        int idx = (int)dropdownIndex;
        if (idx <= 0)
        {
            if (_session.IsBuiltInPreset) SyncProjectBannerAndSelector();
            return;
        }
        SyncProjectBannerAndSelector();
        ContinueAfterSaving(() => LoadSelectedPreset(idx - 1));
    }

    private void SyncProjectBannerAndSelector()
    {
        if (_projectBannerLabel is null || _projectBannerBg is null) return;

        bool isCustom = !_session.IsBuiltInPreset;
        _projectBannerLabel.Text = _session.ActiveProfileName;
        _projectBannerLabel.TooltipText = _session.ActiveProfileName;
        string projectKind = isCustom ? "Projeto próprio" : "Modelo de exemplo";
        string saveState = _session.HasUnsavedChanges
            ? _autoSaveFailed ? " · Gravação pendente" : " · Salvando…"
            : _session.CurrentFilePath is not null ? " · Salvo" : "";
        _projectStateLabel.Text = projectKind + saveState;
        _projectStateLabel.TooltipText = _session.CurrentFilePath ?? _projectStateLabel.Text;

        var win = GetWindow();
        if (win is not null)
        {
            string star = _session.HasUnsavedChanges ? " *" : "";
            win.Title = $"Factory Optimizer · {_session.ActiveProfileName}{star}";
        }

        if (_presetOption is not null && _presetOption.ItemCount > 0)
        {
            if (isCustom)
            {
                _presetOption.SetItemText(0, "Escolher um modelo");
                _presetOption.Selected = 0;
            }
            else
            {
                _presetOption.SetItemText(0, "Escolher um modelo");
                int matchIdx = -1;
                for (int i = 0; i < _presets.Count; i++)
                {
                    if (string.Equals(_presets[i].DisplayName, _session.ActiveProfileName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchIdx = i;
                        break;
                    }
                }
                if (matchIdx >= 0 && matchIdx + 1 < _presetOption.ItemCount)
                    _presetOption.Selected = matchIdx + 1;
            }
        }
    }

    private void UpdatePlannerModeVisibility(int modeIndex)
    {
        bool isProfitMode = modeIndex == 1;
        _fixedTargetBox.Visible = !isProfitMode;
        _plotProfitBox.Visible = isProfitMode;
        _extraTargets.Visible = !isProfitMode;
        RefreshPlannerAction();
    }

    private void RefreshPlannerAction()
    {
        bool profit = _plannerModeOption.Selected == 1;
        bool canPlan = profit ? _session.Catalog.Recipes.Count > 0 : _targetItemOption.ItemCount > 0;
        _btnOptimize.Disabled = _isOptimizing || !canPlan;
        _btnRecipeTree.Disabled = _targetItemOption.ItemCount == 0;
        _btnOptimize.Text = _isOptimizing
            ? $"Calculando layout… ({FormatElapsed(_optimizeStopwatch.Elapsed)})"
            : profit ? "Calcular melhor lucro" : "Otimizar fábrica";
        _extraTargets.Title = _multiTargets.Count > 0 ? $"Metas adicionais ({_multiTargets.Count})" : "Metas adicionais";
        _plannerHint.Text = !canPlan
            ? "Cadastre itens, máquinas e receitas no painel para poder otimizar."
            : $"Serão usadas as {_multiTargets.Count} metas da lista.";
_plannerHint.Visible = !canPlan || (!profit && _multiTargets.Count > 0);
        if (_btnCancelOptimize is not null)
        {
            bool cancelling = _activeOptimizeRun?.IsCancellationRequested == true;
            _btnCancelOptimize.Visible = _isOptimizing;
            _btnCancelOptimize.Disabled = !_isOptimizing || cancelling;
            _btnCancelOptimize.Text = cancelling ? "Cancelando…" : "Cancelar";
        }
        if (_btnCopyOptimizeLog is not null)
        {
            bool hasLog = _activeOptimizeRun is not null || !string.IsNullOrEmpty(_lastOptimizeLogText);
            _btnCopyOptimizeLog.Visible = hasLog;
            _btnCopyOptimizeLog.Disabled = !hasLog;
        }
    }

    private void PopulateManualMachineDropdown()
    {
        if (_manualMachineOpt is null) return;
        string? prev = (_manualMachineOpt.ItemCount > 0 && _manualMachineOpt.Selected >= 0)
            ? _manualMachineOpt.GetItemMetadata(_manualMachineOpt.Selected).AsString()
            : null;

        _manualMachineOpt.Clear();
        var machines = _session.Catalog.Machines.Values.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        int sel = 0;
        for (int i = 0; i < machines.Count; i++)
        {
            _manualMachineOpt.AddItem(machines[i].DisplayName);
            _manualMachineOpt.GetPopup().SetItemTooltip(i, $"Máquina {machines[i].Size} com {machines[i].Ports.Count} porta(s).");
            _manualMachineOpt.SetItemMetadata(i, machines[i].Id);
            if (!string.IsNullOrEmpty(prev) && string.Equals(machines[i].Id, prev, StringComparison.OrdinalIgnoreCase))
                sel = i;
        }
        if (machines.Count > 0) _manualMachineOpt.Selected = sel;
        PopulateManualTransportDropdown();
    }

    private void PopulateManualTransportDropdown()
    {
        if (_manualTransportOpt is null) return;
        string? prev = (_manualTransportOpt.ItemCount > 0 && _manualTransportOpt.Selected >= 0)
            ? _manualTransportOpt.GetItemMetadata(_manualTransportOpt.Selected).AsString()
            : null;

        _manualTransportOpt.Clear();
        var pieces = _session.Catalog.TransportPieces.Values
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        int sel = 0;
        for (int i = 0; i < pieces.Count; i++)
        {
            _manualTransportOpt.AddItem(pieces[i].DisplayName);
            _manualTransportOpt.GetPopup().SetItemTooltip(i,
                $"Peça do canal {pieces[i].ChannelId} com {pieces[i].SweptLocalCells.Count} célula(s) de hitbox.");
            _manualTransportOpt.SetItemMetadata(i, pieces[i].Id);
            if (!string.IsNullOrEmpty(prev) && string.Equals(pieces[i].Id, prev, StringComparison.OrdinalIgnoreCase))
                sel = i;
        }
        if (pieces.Count > 0) _manualTransportOpt.Selected = sel;
    }

    private void PlaceManualTransportFromInputs()
    {
        if (_manualTransportOpt is null || _manualTransportOpt.ItemCount == 0 || _manualTransportOpt.Selected < 0) return;
        string pieceId = _manualTransportOpt.GetItemMetadata(_manualTransportOpt.Selected).AsString();
        var origin = new GridCoord3D((int)_manXSpin.Value, (int)_manYSpin.Value, (int)_manZSpin.Value);
        var heading = _manualTransportHeadingOpt?.Selected switch
        {
            1 => Direction3D.South,
            2 => Direction3D.West,
            3 => Direction3D.North,
            _ => Direction3D.East
        };
        if (_session.TryPlaceManualTransport(pieceId, origin, heading))
            _currentPick = ViewportPickResult.Empty;
    }

    private void RemoveSelectedTransportFromUi()
    {
        var cell = _session.SelectedRouteCell ?? (_currentPick.HasRoute ? _currentPick.RouteCell : null);
        if (!cell.HasValue) return;
        if (_session.TryRemoveTransportAt(cell.Value))
            _currentPick = ViewportPickResult.Empty;
    }

    private void PlaceManualMachineFromInputs()
    {
        if (_manualMachineOpt is null || _manualMachineOpt.ItemCount == 0 || _manualMachineOpt.Selected < 0) return;
        string mId = _manualMachineOpt.GetItemMetadata(_manualMachineOpt.Selected).AsString();
        var origin = new GridCoord3D((int)_manXSpin.Value, (int)_manYSpin.Value, (int)_manZSpin.Value);
        _session.TryPlaceManualMachine(mId, origin);
    }

    private void UpdateLayerFilterFromInputs()
    {
        var mode = (LayerViewMode)_layerModeOption.Selected;
        int y = Mathf.Clamp((int)_layerYSpin.Value, 0, Mathf.Max(0, _session.BuildArea.Size.Y - 1));
        _renderSettings = _renderSettings with { LayerMode = mode, TargetLayerY = y };
        RenderSettingsChanged?.Invoke(_renderSettings);
    }

    private void ToggleLabels()
    {
        bool next = !_renderSettings.ShowLabels;
        _renderSettings = _renderSettings with { ShowLabels = next };
        _viewMenu.SetItemChecked(0, next);
        RenderSettingsChanged?.Invoke(_renderSettings);
    }

    private void ToggleArrows()
    {
        bool next = !_renderSettings.ShowDirectionArrows;
        _renderSettings = _renderSettings with { ShowDirectionArrows = next };
        _viewMenu.SetItemChecked(1, next);
        RenderSettingsChanged?.Invoke(_renderSettings);
    }

    private void AddCurrentToMultiTargets()
    {
        if (_targetItemOption.ItemCount == 0 || _targetItemOption.Selected < 0) return;
        string itemId = _targetItemOption.GetItemMetadata(_targetItemOption.Selected).AsString();
        _multiTargets[itemId] = _targetRateSpin.Value;
        RefreshMultiTargetsList();
        _statusLabel.Text = $"Meta adicionada: {itemId} ({_targetRateSpin.Value:0.##}/s).";
    }

    private void RefreshMultiTargetsList()
    {
        if (_multiTargetsList is null) return;
        _multiTargetsList.Clear();
        RefreshPlannerAction();
        if (_multiTargets.Count == 0)
        {
            _multiTargetsList.AddItem("Nenhuma meta adicionada");
            return;
        }
        foreach (var (id, rate) in _multiTargets.OrderBy(kv => kv.Key))
            _multiTargetsList.AddItem($"• {id}: {rate:0.##}/s");
    }

    private void LoadSelectedPreset(int index)
    {
        if (index < 0 || index >= _presets.Count) return;
        var preset = _presets[index];
        _multiTargets.Clear();
        RefreshMultiTargetsList();
        _currentPick = ViewportPickResult.Empty;
        _session.LoadPreset(preset);
        RememberWorkspace(null, preset.Id);

        SyncControlsFromSession(preset.DefaultTargetItemId);
        _targetRateSpin.SetValueNoSignal(preset.DefaultTargetRate);
        _plannerModeOption.Select(0);
        UpdatePlannerModeVisibility(0);

        RefocusCameraRequested?.Invoke();
        RunOptimizationAsync(showResult: false);
    }

    private void SyncControlsFromSession(string? preferredTargetItem = null)
    {
        var primaryReg = _session.BuildSpace.AllowedRegions[0];
        _areaXSpin.SetValueNoSignal(primaryReg.Size.X);
        _areaYSpin.SetValueNoSignal(primaryReg.Size.Y);
        _areaZSpin.SetValueNoSignal(primaryReg.Size.Z);
        _layerYSpin.MaxValue = Mathf.Max(0, _session.BuildArea.Size.Y - 1);
        _beltCapSpin?.SetValueNoSignal(double.IsFinite(_session.MaxBeltRatePerSecond) ? _session.MaxBeltRatePerSecond : 0.0);
        _rulesModeOption.Selected = _session.Ruleset.Is3D ? 1 : 0;
        _areaYSpin.Editable = _session.Ruleset.Is3D;

        SyncProjectBannerAndSelector();
        PopulateSavedTerrainSelectors();
        PopulateTargetItems(preferredTargetItem);
        _catalogTabs.RefreshLists();
        _transportTab.RefreshList();
        _plotTab.RefreshFromSession();
        PopulateManualMachineDropdown();
    }

    private void ResizePrimaryPlot()
    {
        int y = _session.Ruleset.Is3D ? (int)_areaYSpin.Value : 1;
        _layerYSpin.MaxValue = Mathf.Max(0, y - 1);
        _session.ResizePrimaryPlot((int)_areaXSpin.Value, y, (int)_areaZSpin.Value);
    }

    private void ApplyGradeDimension()
    {
        bool is3D = _rulesModeOption.Selected == 1;
        if (is3D == _session.Ruleset.Is3D) return;
        GameRuleset ruleset = is3D
            ? new Voxel3DRuleset("Grade 3D", maxHeightY: Mathf.Max(1, _session.BuildSpace.OverallBounds.MaxExclusive.Y))
            : new Grid2DRuleset("Grade 2D");

        int y = is3D ? (int)_areaYSpin.Value : 1;
        _session.ResizePrimaryPlot((int)_areaXSpin.Value, y, (int)_areaZSpin.Value, ruleset);
        SyncControlsFromSession();
    }

    private void PopulateTargetItems(string? preferredItemId = null)
    {
        string? currentTarget = preferredItemId;
        if (string.IsNullOrEmpty(currentTarget) && _targetItemOption.ItemCount > 0 && _targetItemOption.Selected >= 0)
            currentTarget = _targetItemOption.GetItemMetadata(_targetItemOption.Selected).AsString();

        string? currentProfitFocus = (_profitFocusItemOption.ItemCount > 0 && _profitFocusItemOption.Selected >= 0)
            ? _profitFocusItemOption.GetItemMetadata(_profitFocusItemOption.Selected).AsString()
            : "";

        _targetItemOption.Clear();
        _profitFocusItemOption.Clear();
        _profitFocusItemOption.AddItem("Foco: Automático (Item Mais Lucrativo)");
        _profitFocusItemOption.GetPopup().SetItemTooltip(0, "Deixa o otimizador escolher quais produtos finais priorizar pelo lucro.");
        _profitFocusItemOption.SetItemMetadata(0, "");

        var items = _session.Catalog.Items.Values.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        int targetIdx = 0;
        int profitIdx = 0;

        for (int i = 0; i < items.Count; i++)
        {
            _targetItemOption.AddItem($"{items[i].DisplayName} ({items[i].Id})");
            _targetItemOption.GetPopup().SetItemTooltip(i, $"Usa {items[i].DisplayName} como item final da meta. Canal {items[i].ChannelId}.");
            _targetItemOption.SetItemMetadata(i, items[i].Id);

            _profitFocusItemOption.AddItem($"Foco: {items[i].DisplayName} ({CompactNumberParser.FormatCostSummary(items[i].UnitValue, items[i].ResourceValues, showZeroMoney: true)})");
            _profitFocusItemOption.GetPopup().SetItemTooltip(i + 1, $"Direciona a busca de lucro para a produção de {items[i].DisplayName}.");
            _profitFocusItemOption.SetItemMetadata(i + 1, items[i].Id);

            if (!string.IsNullOrEmpty(currentTarget) &&
                string.Equals(items[i].Id, currentTarget, StringComparison.OrdinalIgnoreCase))
                targetIdx = i;

            if (!string.IsNullOrEmpty(currentProfitFocus) &&
                string.Equals(items[i].Id, currentProfitFocus, StringComparison.OrdinalIgnoreCase))
                profitIdx = i + 1;
        }

        if (items.Count > 0) _targetItemOption.Selected = targetIdx;
        _profitFocusItemOption.Selected = profitIdx;
        PopulateMinimumMachines();
    }

    private void PopulateMinimumMachines()
    {
        if (!_minimumMachinesEdit.HasFocus())
            _minimumMachinesEdit.Text = string.Join("\n", _session.MinimumActiveMachines
                .Select(entry => $"{entry.MachineId}: {entry.Count}"));
    }

    private bool TrySaveMinimumMachineGoals()
    {
        try
        {
            var counts = InventoryTextParser.ParseMachineInventory(_minimumMachinesEdit.Text, _session.Catalog,
                requireRegisteredMachines: true);
            _session.ConfigureMinimumActiveMachines(counts.Select(entry => new ActiveMachineMinimum(entry.Key, entry.Value)).ToArray());
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            _statusLabel.Text = ex is OverflowException ? "Quantidade mínima excede o limite de inteiro." : ex.Message;
            return false;
        }
    }

    private void RunOptimizationAsync(bool showResult)
    {
        if (_btnOptimize.Disabled) return;

        bool isProfitMode = _plannerModeOption.Selected == 1;
        if (isProfitMode && !TrySaveMinimumMachineGoals()) return;
        var snapshot = _session.CreateOptimizationSnapshot(
            includeExistingLayout: isProfitMode && _session.MinimumActiveMachines.Count > 0);
        var placementOpt = new PlacementOptions { UseRepeatableModules = _useModulesCheck.ButtonPressed };

        if (isProfitMode)
        {
            var inv = InventoryTextParser.ParseMachineInventory(_inventoryTextEdit.Text, _session.Catalog);
            bool invOnly = _inventoryOnlyCheck.ButtonPressed;
            string budgetRaw = _budgetEdit.Text;
            string focusItem = _profitFocusItemOption.GetItemMetadata(_profitFocusItemOption.Selected).AsString();

            _ = CalculateAndShowAsync(
                () =>
                {
                    double? budget = null;
                    if (invOnly)
                    {
                        budget = 0.0;
                    }
                    else if (!string.IsNullOrWhiteSpace(budgetRaw))
                    {
                        if (!CompactNumberParser.TryParse(budgetRaw, out double parsedBudget, allowZero: true))
                            throw new FormatException("Orçamento inválido. Use número, notação científica (1e6) ou abreviada (K, M, B, T, Qa, Qi...).");
                        if (parsedBudget > 0.0) budget = parsedBudget;
                    }

                    var profitReq = new PlotProfitRequest(
                        machineInventory: inv,
                        cashBudget: budget,
                        inventoryOnly: invOnly,
                        focusItemId: string.IsNullOrWhiteSpace(focusItem) ? null : focusItem);

                    return snapshot.ComputePlotProfitSnapshot(profitReq, placementOpt);
                },
                _session.ApplyPlotProfitReport, showResult);
            return;
        }

        var targets = ReadTargetRates();
        var objective = ReadProductionObjective();

        _ = CalculateAndShowAsync(
            () => snapshot.ComputeOptimizationSnapshot(targets, objective, placementOpt),
            report => _session.ApplyOptimizationReport(report, markAsUnsaved: showResult), showResult);
    }

    private Dictionary<string, double> ReadTargetRates() =>
        _multiTargets.Count > 0
            ? new Dictionary<string, double>(_multiTargets, StringComparer.OrdinalIgnoreCase)
            : _targetItemOption.Selected < 0 ? new() : new(StringComparer.OrdinalIgnoreCase)
            {
                [_targetItemOption.GetItemMetadata(_targetItemOption.Selected).AsString()] = _targetRateSpin.Value
            };

    private ProductionObjective ReadProductionObjective() => _objectiveOption.Selected switch
        {
            1 => ProductionObjective.MinimizeFootprint(),
            2 => ProductionObjective.MinimizePower(),
            3 => ProductionObjective.MinimizeRawCost(),
            _ => ProductionObjective.MinimizeMachines()
        };

    private void OpenRecipeTree(bool showFactory)
    {
        _recipeTree.ShowFactory = showFactory;
        if (_tabs.CurrentTab == (int)WorkspacePage.RecipeTree)
            _ = RefreshRecipeTreeAsync();
        ShowPage(WorkspacePage.RecipeTree);
    }

    private async Task RefreshRecipeTreeAsync()
    {
        if (_tabs.CurrentTab != (int)WorkspacePage.RecipeTree) return;
        int request = ++_recipeTreeRequest;
        int revision = _sessionRevision;
        try
        {
            if (_recipeTree.ShowFactory)
            {
                _recipeTree.ShowNodes(_session.DescribeOptimization(),
                    "Otimize uma fábrica ou abra um projeto que já tenha máquinas e rotas.");
                return;
            }
            var targets = ReadTargetRates();
            if (targets.Count == 0)
            {
                _recipeTree.ShowNodes([], "Cadastre um item para definir uma meta em Planejar produção.");
                return;
            }
            _recipeTree.ShowNodes([], "Calculando as dependências da meta…");
            var nodes = await _session.ComputeRecipeTreeAsync(targets, ReadProductionObjective());
            if (IsCurrent()) _recipeTree.ShowNodes(nodes);
        }
        catch (Exception ex)
        {
            if (IsCurrent()) _recipeTree.ShowNodes([], $"Não foi possível montar a árvore. {ex.Message}");
        }

        bool IsCurrent() => IsInsideTree() && _tabs.CurrentTab == (int)WorkspacePage.RecipeTree
            && request == _recipeTreeRequest && revision == _sessionRevision;
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 60.0
            ? $"{elapsed.TotalSeconds:0.0}s"
            : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}.{elapsed.Milliseconds / 100}s";

private void ApplyResourceControlsToActiveRun()
    {
        int cpus = System.Math.Max(1, System.Environment.ProcessorCount);
        CpuScheduleMode mode = _cpuModeOption is not null && _cpuModeOption.Selected >= 0
            ? (CpuScheduleMode)_cpuModeOption.GetSelectedId()
            : CpuScheduleMode.Auto;
        int requestedThreads = _cpuThreadsSpin is not null
            ? System.Math.Clamp((int)_cpuThreadsSpin.Value, 1, cpus)
            : cpus;
        int capMb = _ramCapOption is not null && _ramCapOption.Selected >= 0
            ? _ramCapOption.GetSelectedId()
            : 0;
        long capBytes = capMb > 0 ? (long)capMb * 1024L * 1024L : 0L;
        bool focused = global::Godot.DisplayServer.WindowIsFocused();

        _activeOptimizeRun?.ConfigureResources(mode, requestedThreads, capBytes, focused);

        if (_resUsageLabel is not null)
        {
            double memMb = OptimizationRunControl.GetCurrentMemoryBytes() / (1024.0 * 1024.0);
            int active = _activeOptimizeRun?.ActiveWorkers ?? 0;
            int target = _activeOptimizeRun?.GetEffectiveWorkerTarget() ?? requestedThreads;
            string capTxt = capMb > 0 ? $"/{capMb}MB" : "";
            _resUsageLabel.Text = $"RAM: {memMb:0.0}MB{capTxt} | Workers: {active}/{target} (CPU max {requestedThreads}/{cpus})";
        }
    }

    private void CancelActiveOptimization()
    {
        if (!_isOptimizing || _activeOptimizeRun is null) return;
        _activeOptimizeRun.Cancel();
        RefreshOptimizeLogUi(force: true);
        RefreshPlannerAction();
        _statusLabel.Text = $"Cancelando otimização ({FormatElapsed(_optimizeStopwatch.Elapsed)})…";
    }

    private void CopyOptimizeLogToClipboard()
    {
        string text = _activeOptimizeRun is not null
            ? _activeOptimizeRun.BuildLogText()
            : _lastOptimizeLogText;
        if (string.IsNullOrWhiteSpace(text))
            text = "(nenhuma entrada registrada ainda)";
        global::Godot.DisplayServer.ClipboardSet(text);
        int lines = text.Split('\n').Length;
        _statusLabel.Text = $"Log da otimização copiado ({lines} linhas) para o Ctrl+V.";
    }

    private static string ResolveOptimizeLogFilePath() =>
        global::Godot.ProjectSettings.GlobalizePath(LastOptimizeLogPath);

    private static (string Tail, int TotalLines) ExtractLogTail(string logText, int maxTailLines = 250)
    {
        if (string.IsNullOrEmpty(logText)) return (string.Empty, 0);
        var lines = logText.Split('\n');
        int total = lines.Length;
        if (total > 0 && lines[^1].Length == 0) total--;
        if (total <= maxTailLines)
            return (logText, total);
        return (string.Join('\n', lines, total - maxTailLines, maxTailLines), total);
    }

    private void SavePersistedOptimizeLog(string logText)
    {
        // Persiste o último log completo em disco para sobreviver a reinícios do app.
        if (string.IsNullOrWhiteSpace(logText)) return;
        try
        {
            string fullPath = ResolveOptimizeLogFilePath();
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(fullPath, logText, System.Text.Encoding.UTF8);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Não foi possível salvar o log da otimização: {ex.Message}");
        }
    }

    private void LoadPersistedOptimizeLog()
    {
        try
        {
            string fullPath = ResolveOptimizeLogFilePath();
            if (!File.Exists(fullPath)) return;
            string text = File.ReadAllText(fullPath, System.Text.Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return;
            _lastOptimizeLogText = text;
            RefreshOptimizeLogUi(force: true);
            if (_optimizeLogBox is not null)
                _optimizeLogBox.Folded = true;
            RefreshPlannerAction();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Não foi possível carregar o último log da otimização: {ex.Message}");
        }
    }

    private void RefreshOptimizeLogUi(bool force = false)
    {
        if (_optimizeLogText is null || _optimizeLogBox is null) return;
        if (_activeOptimizeRun is { } run)
        {
            int ver = run.Version;
            if (!force && ver == _lastOptimizeLogVersion) return;
            _lastOptimizeLogVersion = ver;
            string tail = run.BuildLogText(maxTailLines: 250);

            var vbar = _optimizeLogText.GetVScrollBar();
            bool wasNearBottom = vbar is null
                || vbar.MaxValue <= vbar.Page + 1.0
                || (vbar.Value + vbar.Page) >= (vbar.MaxValue - 3.0);

            _optimizeLogText.Text = string.IsNullOrEmpty(tail) ? "Aguardando primeiras entradas do otimizador…" : tail;
            _optimizeLogBox.Title = $"Log do otimizador ({ver})";
            _optimizeLogBox.Visible = true;

            if (wasNearBottom)
                CallDeferred(nameof(ScrollOptimizeLogToBottom));
        }
        else if (force && !string.IsNullOrEmpty(_lastOptimizeLogText))
        {
            var (tail, totalLines) = ExtractLogTail(_lastOptimizeLogText, maxTailLines: 250);
            _optimizeLogText.Text = tail;
            _optimizeLogBox.Title = $"Log do otimizador ({totalLines})";
            _optimizeLogBox.Visible = true;
        }
    }

    private void ScrollOptimizeLogToBottom()
    {
        if (_optimizeLogText is null) return;
        int lastLine = System.Math.Max(0, _optimizeLogText.GetLineCount() - 1);
        _optimizeLogText.SetCaretLine(lastLine, adjustViewport: true);
        var vbar = _optimizeLogText.GetVScrollBar();
        if (vbar is not null)
            vbar.Value = vbar.MaxValue;
        else
            _optimizeLogText.ScrollVertical = lastLine;
    }

    private void UpdateOptimizeElapsedDisplay()
    {
        if (!_isOptimizing) return;
        ApplyResourceControlsToActiveRun();
        string t = FormatElapsed(_optimizeStopwatch.Elapsed);
        string phase = _activeOptimizeRun?.CurrentPhase ?? "Calculando…";
        _btnOptimize.Text = $"Calculando layout… ({t})";
        if (_optimizeTimerLabel is not null)
        {
            _optimizeTimerLabel.Text = $"Tempo decorrido: {t} — {phase}";
            _optimizeTimerLabel.Visible = true;
        }
        _statusLabel.Text = $"{phase} ({t})";
        RefreshOptimizeLogUi();
    }

    private async Task CalculateAndShowAsync<T>(Func<T> compute, Action<T> apply, bool showResult)
    {
        var run = new OptimizationRunControl();
        _activeOptimizeRun = run;
        ApplyResourceControlsToActiveRun();
        _lastOptimizeLogVersion = -1;
        _lastOptimizeLogText = string.Empty;
        _isOptimizing = true;
        _optimizeStopwatch.Restart();
        if (_optimizeTimerLabel is not null)
        {
            _optimizeTimerLabel.Text = "Tempo decorrido: 0,0s — Iniciando…";
            _optimizeTimerLabel.Visible = true;
        }
        if (_optimizeLogBox is not null && _optimizeLogText is not null)
        {
            _optimizeLogText.Text = "Iniciando otimização…";
            _optimizeLogBox.Title = "Log do otimizador";
            _optimizeLogBox.Visible = true;
            _optimizeLogBox.Folded = false;
        }
        _optimizeUiTimer.Start();
        RefreshPlannerAction();
        _statusLabel.Text = "Calculando produção, posições e rotas… (0,0s)";
        int revision = _sessionRevision;
        try
        {
            var report = await Task.Run(() =>
            {
                using var _ = OptimizationRunContext.Enter(run);
                return compute();
            });
            _optimizeStopwatch.Stop();
            _optimizeUiTimer.Stop();
            run.StopClock();
            string finalTime = FormatElapsed(_optimizeStopwatch.Elapsed);
            run.Log($"DONE em {finalTime}");
            _lastOptimizeLogText = run.BuildLogText();
            SavePersistedOptimizeLog(_lastOptimizeLogText);
            RefreshOptimizeLogUi(force: true);
            // O resultado pertence à revisão que iniciou o cálculo. A sessão pode mudar enquanto ele roda.
            if (_sessionRevision != revision)
            {
                if (_optimizeTimerLabel is not null)
                {
                    _optimizeTimerLabel.Text = $"Descartado após {finalTime}";
                    _optimizeTimerLabel.Visible = true;
                }
                _statusLabel.Text = $"O projeto mudou durante o cálculo ({finalTime}). Otimize novamente para atualizá-lo.";
                return;
            }
            _lastOptimizeElapsed = _optimizeStopwatch.Elapsed;
            _currentPick = ViewportPickResult.Empty;
            apply(report);
            if (_optimizeTimerLabel is not null)
            {
                _optimizeTimerLabel.Text = $"Tempo de geração: {finalTime}";
                _optimizeTimerLabel.Visible = true;
            }
            if (_optimizeLogBox is not null) _optimizeLogBox.Folded = true;
            if (_session.LastReport?.UnpairedFlowNotes.Count > 0)
                _statusLabel.Text = $"O cálculo deixou fluxos sem ligação ({finalTime}). Confira o resultado da otimização.";
            else if (!string.IsNullOrWhiteSpace(_statusLabel.Text))
                _statusLabel.Text = $"{_statusLabel.Text} ({finalTime})";
            else
                _statusLabel.Text = $"Fábrica gerada em {finalTime}.";
            if (showResult && _tabs.CurrentTab == (int)WorkspacePage.Planner && _sidePanel.Visible)
                ShowPage(WorkspacePage.Result);
            RefocusCameraRequested?.Invoke();
        }
        catch (OperationCanceledException)
        {
            _optimizeStopwatch.Stop();
            _optimizeUiTimer.Stop();
            run.StopClock();
            string finalTime = FormatElapsed(_optimizeStopwatch.Elapsed);
            run.Log($"CANCELLED após {finalTime}");
            _lastOptimizeLogText = run.BuildLogText();
            SavePersistedOptimizeLog(_lastOptimizeLogText);
            RefreshOptimizeLogUi(force: true);
            if (_optimizeTimerLabel is not null)
            {
                _optimizeTimerLabel.Text = $"Cancelado pelo usuário após {finalTime}";
                _optimizeTimerLabel.Visible = true;
            }
            _statusLabel.Text = $"Otimização cancelada após {finalTime}. Clique em 'Copiar log' para inspecionar.";
        }
        catch (Exception ex)
        {
            _optimizeStopwatch.Stop();
            _optimizeUiTimer.Stop();
            run.StopClock();
            string finalTime = FormatElapsed(_optimizeStopwatch.Elapsed);
            run.Log($"ERROR após {finalTime}: {ex.Message}");
            _lastOptimizeLogText = run.BuildLogText();
            SavePersistedOptimizeLog(_lastOptimizeLogText);
            RefreshOptimizeLogUi(force: true);
            GD.PushError(ex.ToString());
            if (_optimizeTimerLabel is not null)
            {
                _optimizeTimerLabel.Text = $"Falhou após {finalTime}";
                _optimizeTimerLabel.Visible = true;
            }
            _statusLabel.Text = $"Falha ao calcular ({finalTime}): {ex.Message}";
        }
        finally
        {
            _optimizeUiTimer.Stop();
            _optimizeStopwatch.Stop();
            if (ReferenceEquals(_activeOptimizeRun, run))
                _activeOptimizeRun = null;
            run.Dispose();
            _isOptimizing = false;
            RefreshPlannerAction();
        }
    }

    private void OnSaveProjectSelected(string path)
    {
        try
        {
            string finalPath = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? path : $"{path}.fopt.json";
            _session.SaveProjectToFile(finalPath);
            RememberWorkspace(_session.CurrentFilePath, rememberDirectory: true);
        }
        catch (Exception ex) { _statusLabel.Text = $"Erro ao salvar: {ex.Message}"; }
    }

    private bool TryAutoSave()
    {
        _autoSaveTimer.Stop();
        if (!_session.HasUnsavedChanges) return true;

        try
        {
            bool newFile = _session.CurrentFilePath is null;
            string path = _session.CurrentFilePath ?? Path.Combine(ProjectSettings.GlobalizePath(LocalProjectsPath),
                $"{ProjectFileStem()}-{Guid.NewGuid():N}.fopt.json");
            _session.SaveProjectToFile(path, announce: false, checkForExternalChanges: true);
            _autoSaveFailed = false;
            if (newFile) RememberWorkspace(path);
            SyncProjectBannerAndSelector();
            return true;
        }
        catch (Exception ex)
        {
            _autoSaveFailed = true;
            SyncProjectBannerAndSelector();
            _statusLabel.Text = $"Falha no salvamento automático: {ex.Message}";
            return false;
        }
    }

    private bool TryLoadProject(string path, bool rememberDirectory = false)
    {
        try
        {
            _session.LoadProjectFromFile(path);
            _multiTargets.Clear();
            RefreshMultiTargetsList();
            _currentPick = ViewportPickResult.Empty;
            SyncControlsFromSession();
            RefreshInspectorText();
            RefocusCameraRequested?.Invoke();
            RememberWorkspace(_session.CurrentFilePath, rememberDirectory: rememberDirectory);
            return true;
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Erro ao abrir: {ex.Message}";
            return false;
        }
    }

    private void RememberWorkspace(string? projectFile, string? presetId = null, bool rememberDirectory = false)
    {
        _preferences.SetValue("workspace", "project_file", projectFile ?? "");
        _preferences.SetValue("workspace", "preset_id", presetId ?? "");
        if (rememberDirectory && Path.GetDirectoryName(projectFile) is { } directory)
            _preferences.SetValue("workspace", "project_directory", directory);
        if (_preferences.Save(PreferencesPath) != Error.Ok)
            _statusLabel.Text = "O último projeto não pôde ser registrado para a próxima abertura.";
    }

    private void HookPlannerPreferencePersistence()
    {
        _plannerModeOption.ItemSelected += _ => SavePlannerPreferences();
        _targetItemOption.ItemSelected += _ => SavePlannerPreferences();
        _targetRateSpin.ValueChanged += _ => SavePlannerPreferences();
        _objectiveOption.ItemSelected += _ => SavePlannerPreferences();
        _profitFocusItemOption.ItemSelected += _ => SavePlannerPreferences();
        _budgetEdit.TextChanged += _ => _plannerPreferencesTimer.Start();
        _inventoryOnlyCheck.Toggled += _ => SavePlannerPreferences();
        _inventoryTextEdit.TextChanged += () => _plannerPreferencesTimer.Start();
        _useModulesCheck.Toggled += _ => SavePlannerPreferences();
        _cpuModeOption.ItemSelected += _ => SavePlannerPreferences();
        _cpuThreadsSpin.ValueChanged += _ => SavePlannerPreferences();
        _ramCapOption.ItemSelected += _ => SavePlannerPreferences();
    }

    private void SavePlannerPreferences()
    {
        if (_restoringPlannerPrefs) return;
        _plannerPreferencesTimer.Stop();
        string targetId = _targetItemOption.ItemCount > 0 && _targetItemOption.Selected >= 0
            ? _targetItemOption.GetItemMetadata(_targetItemOption.Selected).AsString()
            : "";
        string focusId = _profitFocusItemOption.ItemCount > 0 && _profitFocusItemOption.Selected >= 0
            ? _profitFocusItemOption.GetItemMetadata(_profitFocusItemOption.Selected).AsString()
            : "";

        _preferences.SetValue("planner", "mode", _plannerModeOption.Selected);
        _preferences.SetValue("planner", "target_item_id", targetId);
        _preferences.SetValue("planner", "target_rate", _targetRateSpin.Value);
        _preferences.SetValue("planner", "objective", _objectiveOption.Selected);
        _preferences.SetValue("planner", "profit_focus_item_id", focusId);
        _preferences.SetValue("planner", "budget", _budgetEdit.Text ?? "");
        _preferences.SetValue("planner", "inventory_only", _inventoryOnlyCheck.ButtonPressed);
        _preferences.SetValue("planner", "inventory_text", _inventoryTextEdit.Text ?? "");
        _preferences.SetValue("planner", "use_modules", _useModulesCheck.ButtonPressed);
        _preferences.SetValue("resources", "cpu_mode", _cpuModeOption.Selected);
        _preferences.SetValue("resources", "cpu_threads", (int)_cpuThreadsSpin.Value);
        _preferences.SetValue("resources", "ram_cap", _ramCapOption.Selected);
        _preferences.Save(PreferencesPath);
    }

    private void LoadPlannerPreferences()
    {
        _restoringPlannerPrefs = true;
        try
        {
            if (_preferences.HasSectionKey("planner", "mode"))
            {
                int mode = _preferences.GetValue("planner", "mode", _plannerModeOption.Selected).AsInt32();
                if (mode >= 0 && mode < _plannerModeOption.ItemCount)
                {
                    _plannerModeOption.Select(mode);
                    _plannerModeOption.EmitSignal(OptionButton.SignalName.ItemSelected, (long)mode);
                }
            }
            if (_preferences.HasSectionKey("planner", "target_item_id"))
            {
                string savedTarget = _preferences.GetValue("planner", "target_item_id", "").AsString();
                for (int i = 0; i < _targetItemOption.ItemCount; i++)
                {
                    if (string.Equals(_targetItemOption.GetItemMetadata(i).AsString(), savedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        _targetItemOption.Select(i);
                        _targetItemOption.EmitSignal(OptionButton.SignalName.ItemSelected, (long)i);
                        break;
                    }
                }
            }
            if (_preferences.HasSectionKey("planner", "target_rate"))
            {
                double rate = _preferences.GetValue("planner", "target_rate", _targetRateSpin.Value).AsDouble();
                if (rate > 0) _targetRateSpin.Value = Math.Clamp(rate, _targetRateSpin.MinValue, _targetRateSpin.MaxValue);
            }
            if (_preferences.HasSectionKey("planner", "objective"))
            {
                int obj = _preferences.GetValue("planner", "objective", _objectiveOption.Selected).AsInt32();
                if (obj >= 0 && obj < _objectiveOption.ItemCount)
                {
                    _objectiveOption.Select(obj);
                    _objectiveOption.EmitSignal(OptionButton.SignalName.ItemSelected, (long)obj);
                }
            }
            if (_preferences.HasSectionKey("planner", "profit_focus_item_id"))
            {
                string savedFocus = _preferences.GetValue("planner", "profit_focus_item_id", "").AsString();
                for (int i = 0; i < _profitFocusItemOption.ItemCount; i++)
                {
                    if (string.Equals(_profitFocusItemOption.GetItemMetadata(i).AsString(), savedFocus, StringComparison.OrdinalIgnoreCase))
                    {
                        _profitFocusItemOption.Select(i);
                        _profitFocusItemOption.EmitSignal(OptionButton.SignalName.ItemSelected, (long)i);
                        break;
                    }
                }
            }
            if (_preferences.HasSectionKey("planner", "budget"))
                _budgetEdit.Text = _preferences.GetValue("planner", "budget", "").AsString();
            if (_preferences.HasSectionKey("planner", "inventory_only"))
            {
                bool invOnly = _preferences.GetValue("planner", "inventory_only", false).AsBool();
                _inventoryOnlyCheck.ButtonPressed = invOnly;
                _inventoryOnlyCheck.EmitSignal(BaseButton.SignalName.Toggled, invOnly);
            }
            if (_preferences.HasSectionKey("planner", "inventory_text"))
                _inventoryTextEdit.Text = _preferences.GetValue("planner", "inventory_text", "").AsString();
            if (_preferences.HasSectionKey("planner", "use_modules"))
            {
                bool useMod = _preferences.GetValue("planner", "use_modules", _useModulesCheck.ButtonPressed).AsBool();
                _useModulesCheck.ButtonPressed = useMod;
                _useModulesCheck.EmitSignal(BaseButton.SignalName.Toggled, useMod);
            }
            if (_preferences.HasSectionKey("resources", "cpu_mode"))
            {
                int cpuMode = _preferences.GetValue("resources", "cpu_mode", _cpuModeOption.Selected).AsInt32();
                if (cpuMode >= 0 && cpuMode < _cpuModeOption.ItemCount)
                {
                    _cpuModeOption.Select(cpuMode);
                    _cpuModeOption.EmitSignal(OptionButton.SignalName.ItemSelected, (long)cpuMode);
                }
            }
            if (_preferences.HasSectionKey("resources", "cpu_threads"))
            {
                int th = _preferences.GetValue("resources", "cpu_threads", (int)_cpuThreadsSpin.Value).AsInt32();
                _cpuThreadsSpin.Value = Math.Clamp(th, _cpuThreadsSpin.MinValue, _cpuThreadsSpin.MaxValue);
            }
            if (_preferences.HasSectionKey("resources", "ram_cap"))
            {
                int ramIdx = _preferences.GetValue("resources", "ram_cap", _ramCapOption.Selected).AsInt32();
                if (ramIdx >= 0 && ramIdx < _ramCapOption.ItemCount)
                {
                    _ramCapOption.Select(ramIdx);
                    _ramCapOption.EmitSignal(OptionButton.SignalName.ItemSelected, (long)ramIdx);
                }
            }
            RefreshPlannerAction();
        }
        finally
        {
            _restoringPlannerPrefs = false;
        }
    }

    private void ToggleViewMode() => SetViewMode2D(_btnToggle2D3D.Text.Contains("3D"));

    private void SetViewMode2D(bool enable2D)
    {
        _btnToggle2D3D.Text = enable2D ? "Vista 2D" : "Vista 3D";
        ViewMode2DToggled?.Invoke(enable2D);
    }

    private void RefreshFromSession()
    {
        if (_session.HasUnsavedChanges)
            _autoSaveTimer.Start();
        else
        {
            _autoSaveTimer.Stop();
            _autoSaveFailed = false;
        }
        _viewMenu.SetItemDisabled(_viewMenu.GetItemIndex(3), !_session.History.CanUndo);
        _viewMenu.SetItemDisabled(_viewMenu.GetItemIndex(4), !_session.History.CanRedo);

        SyncProjectBannerAndSelector();
        PopulateSavedTerrainSelectors();
        PopulateTargetItems();
        RefreshPlannerAction();
        _catalogTabs.RefreshLists();
        _transportTab.RefreshList();
        _plotTab.RefreshFromSession();
        _factoryRulesTab.Refresh();
        PopulateManualMachineDropdown();
        SyncBuildGuideFromSession();
        RefreshInspectorText();
        _reportText.Text = BuildFormattedReport();
    }

    public void SyncCameraCompass(Basis cameraBasis, bool is2D, float flySpeed) =>
        _compassWidget?.SyncCamera(cameraBasis, is2D, flySpeed);

    public void UpdateHoverCoordinate(GridCoord3D? hoveredCell, GridCoord3D? referenceCell) =>
        _compassWidget?.UpdateHoverCoordinate(hoveredCell, referenceCell);

    public bool TryStepBuildGuide(int delta) => _buildGuidePanel?.StepDelta(delta) ?? false;

    public bool TrySaveActiveCatalogForm() => (WorkspacePage)_tabs.CurrentTab switch
    {
        WorkspacePage.Items => _catalogTabs.TrySaveItem(),
        WorkspacePage.Machines => _catalogTabs.TrySaveMachine(),
        WorkspacePage.Recipes => _catalogTabs.TrySaveRecipe(),
        WorkspacePage.Transport => _transportTab.TrySaveTransport(),
        _ => false
    };

    private void SyncRenderSettingsFromGuide()
    {
        _renderSettings = _renderSettings with
        {
            BuildGuide = _buildGuidePanel?.CurrentRenderState,
            HighlightItemId = _buildGuidePanel?.HighlightItemId
        };
        RenderSettingsChanged?.Invoke(_renderSettings);
    }

    private void FocusOnBoundingBox(BoundingBox3D bounds)
    {
        var center = new Vector3(
            bounds.Min.X + bounds.Size.X * 0.5f,
            bounds.Min.Y + bounds.Size.Y * 0.5f,
            bounds.Min.Z + bounds.Size.Z * 0.5f);
        float diag = Mathf.Sqrt(
            bounds.Size.X * bounds.Size.X +
            bounds.Size.Y * bounds.Size.Y +
            bounds.Size.Z * bounds.Size.Z);
        float radius = Mathf.Max(6.0f, diag * 0.68f);
        FocusBoundsCameraRequested?.Invoke(center, radius);
    }

    private string BuildGuideProjectKey()
    {
        string raw = string.IsNullOrWhiteSpace(_session.CurrentFilePath)
            ? $"name:{_session.ActiveProfileName}"
            : _session.CurrentFilePath;
        return Regex.Replace(raw.ToLowerInvariant(), @"[^a-z0-9_]+", "_").Trim('_');
    }

    private void SaveBuildGuideProgress(string signature, int stepIndex, bool active)
    {
        _preferences.SetValue("build_guide", BuildGuideProjectKey(), $"{signature}|{stepIndex}|{(active ? 1 : 0)}");
        _preferences.Save(PreferencesPath);
    }

    private (string Signature, int StepIndex, bool Active)? LoadBuildGuideProgress()
    {
        string key = BuildGuideProjectKey();
        if (!_preferences.HasSectionKey("build_guide", key)) return null;
        string raw = _preferences.GetValue("build_guide", key, "").AsString();
        var parts = raw.Split('|');
        if (parts.Length != 3 || !int.TryParse(parts[1], out int stepIdx)) return null;
        return (parts[0], stepIdx, parts[2] == "1");
    }

    private void SyncBuildGuideFromSession()
    {
        if (_buildGuidePanel is null) return;
        _buildGuidePanel.SyncLayout(_session.ActiveLayout, _session.Catalog, LoadBuildGuideProgress());
        _renderSettings = _renderSettings with
        {
            BuildGuide = _buildGuidePanel.CurrentRenderState,
            HighlightItemId = _buildGuidePanel.HighlightItemId
        };
        RenderSettingsChanged?.Invoke(_renderSettings);
    }

    private void RefreshInspectorText()
    {
        if (_filterItemBox is not null)
            _filterItemBox.Visible = false;
        var sb = new StringBuilder();
        var layout = _session.ActiveLayout;
        if (_session.SelectedMapEntities.Count > 1)
        {
            _inspectorText.Text = $"[b]{_session.SelectedMapEntities.Count} peças selecionadas[/b]\n" +
                string.Join("\n", _session.SelectedMapEntities);
            return;
        }

        if (!string.IsNullOrEmpty(_session.SelectedEntityId) &&
            layout is not null &&
            layout.Placeables.TryGetValue(_session.SelectedEntityId, out var sel))
        {
            sb.AppendLine($"[b][color=#facc15]{sel.InstanceId}[/color][/b] em {sel.Origin} ({sel.RotationQuarterTurns * 90}°)");
            if (sel is MachineInstance mi)
            {
                double price = mi.Definition.EstimateUnitMoneyCost(_session.Catalog);
                sb.AppendLine($"Tipo: {mi.Definition.DisplayName} ({mi.Definition.Size.X}x{mi.Definition.Size.Y}x{mi.Definition.Size.Z}) · Preço: ${CompactNumberParser.FormatCompact(price)}");
                if (mi.AssignedRecipeIds.Count > 0)
                    sb.AppendLine($"Receita(s): [b]{string.Join(" + ", mi.AssignedRecipeIds)}[/b]");

                var ports = mi.GetExternalPorts();
                if (mi.Definition.OutputPriority.Count > 1)
                {
                    string mode = mi.Definition.OutputDistribution == OutputDistribution.RoundRobin ? "Alternância" : "Prioridade";
                    var order = TransportTopology.OrderMachineOutputs(layout, mi, ports);
                    sb.AppendLine($"{mode} · " + string.Join(" → ", order.Select(p =>
                        $"{p.Definition.Id} {p.WorldCell} {TransportEditorTab.FaceName(p.WorldFace)}")));
                }
                sb.AppendLine($"Portas ({ports.Count}): " + string.Join(", ", ports.Select(p => $"{p.Definition.Id}({p.Definition.Direction}/{p.WorldFace}/{p.Definition.ChannelId})")));
            }
            _inspectorText.Text = sb.ToString();
            return;
        }

if (!string.IsNullOrEmpty(_session.SelectedEntityId) && layout is not null)
        {
            var selAnchor = layout.Space.FixedAnchors.FirstOrDefault(a =>
                string.Equals(a.InstanceId, _session.SelectedEntityId, StringComparison.OrdinalIgnoreCase));
            if (selAnchor is not null)
            {
                var sz = selAnchor.Bounds.Size;
                sb.AppendLine($"[b][color=#4ade80][ÂNCORA] {selAnchor.DisplayName}[/color][/b] ({selAnchor.Kind}) em {selAnchor.Origin} ({selAnchor.RotationQuarterTurns * 90}°)");
                string modeDesc = selAnchor.PlacementMode switch
                {
                    AnchorPlacementMode.AutoPlaceFixedSize    => "Auto-Posição (Tam. Fixo)",
                    AnchorPlacementMode.AutoPlaceVariableSize => $"Auto-Posição + Tam. Variável ({selAnchor.MinSize.X}x{selAnchor.MinSize.Z}..{selAnchor.MaxSize.X}x{selAnchor.MaxSize.Z})",
                    _                                         => "Fixa (Manual)"
                };
                sb.AppendLine($"Tamanho: {sz.X}x{sz.Y}x{sz.Z} · Portas: {selAnchor.Ports.Count} · Modo: [b]{modeDesc}[/b]");
                sb.AppendLine("Setas/PgUp/R/Del movem/giram/removem · Redimensione na aba [b]Plot[/b].");
                _inspectorText.Text = sb.ToString();
                return;
            }
        }

        var activeRouteCell = _session.SelectedRouteCell ?? (_currentPick.HasRoute ? _currentPick.RouteCell : null);
        if (activeRouteCell is { } cell && layout is not null)
        {
            var routeIds = layout.GetRouteIdsAt(cell);
            var routes = (routeIds.Count > 0 ? routeIds : _currentPick.RouteNetIds)
                .Where(id => layout.Routes.ContainsKey(id))
                .Select(id => layout.Routes[id])
                .Where(route => route.Cells.Any(segment => segment.Cell == cell))
                .ToList();

            if (routes.Count > 0)
            {
                var first = routes[0];
                var seg = first.Cells.FirstOrDefault(c => c.Cell == cell);
                string kindLabel = routes.Count > 1 || seg.Kind == TransportSegmentKind.SplitterOrMerger
                    ? "Splitter / Merger (Junção)"
                    : seg.Kind.ToString();

                double totalVolumes = routes.Sum(route => route.VolumeRate(route.Cells.First(segment => segment.Cell == cell)));
                double totalUnits = routes.Sum(route => route.UnitsPerSecond);
                string pieceTag = string.IsNullOrEmpty(seg.PieceId) ? "" : $" · Peça: [b]{seg.PieceId}[/b]";
                sb.AppendLine($"[b][color=#38bdf8]Transporte em {cell}[/color][/b] · {kindLabel}");
                var items = string.Join(", ", routes.Select(route => route.ItemId).Distinct(StringComparer.OrdinalIgnoreCase));
                sb.AppendLine($"Itens: [b]{items}[/b] ({first.ChannelId}) · Planejado: {totalVolumes:0.##} vol/s · {totalUnits:0.##} un/s");
                if (seg.OutputIndex.HasValue && seg.PieceId is { } pieceId &&
                    _session.Catalog.TransportPieces.TryGetValue(pieceId, out var piece))
                {
                    if (piece.Connections is { Outputs.Count: > 1 } connections &&
                        seg.PieceHeading is { } heading && seg.PieceOrigin is { } origin)
                    {
                        string mode = connections.Distribution switch
                        {
                            OutputDistribution.RoundRobin => "Alternância",
                            OutputDistribution.RoundRobinByFace => "Alternância por face",
                            _ => "Prioridade"
                        };
                        if (connections.RoundRobinSequence is { Count: > 0 } rrSeq)
                            mode += $" (ciclo {string.Join(",", rrSeq)})";
                        var order = TransportTopology.OrderTransportOutputs(layout, piece, heading)
                            .Select(i => connections.Outputs[i]);
                        sb.AppendLine($"{mode} · " + string.Join(" → ", order.Select(p =>
                            $"{origin + TransportPieceDef.OrientOffset(p.ExitCell, heading)} {TransportEditorTab.FaceName(TransportPieceDef.OrientFace(p.Face, heading))}")));
                    }
                    if (piece.IsFilter)
                    {
                        string filterLabel = _session.GetTransportFilteredItemAt(cell, out bool isFilter) ?? "Automático (1º item)";
                        if (isFilter)
                        {
                            sb.AppendLine($"Filtro: [b]{filterLabel}[/b] (retém {piece.EffectiveFilterRetentionUnits} un.)");
                            PopulateInspectorFilterDropdown(cell);
                        }
                    }
                    var ports = new HashSet<string>();
                    foreach (var route in routes)
                    {
                        var segment = route.Cells.FirstOrDefault(c => c.Cell == cell);
                        if (segment.PieceEntryCell == cell && segment.PieceEntryDirection is { } incoming)
                            ports.Add($"Entrada {TransportEditorTab.FaceName(incoming.Opposite())}");
                        if (piece.GetUsedOutput(_session.LatestValidation?.ResolveExit(route.NetId, segment) ?? segment) is { } output)
                            ports.Add($"Saída {TransportEditorTab.FaceName(output.Face)} em {output.Cell}");
                    }
                    sb.AppendLine($"{(ports.Count > 0 ? string.Join(" · ", ports) : "Sem porta usada nesta célula")}{pieceTag} · Rotas: {routes.Count}");
                }
                else
                {
                    sb.AppendLine($"Fluxo: {seg.IncomingDirection} → {seg.OutgoingDirection}{pieceTag} · Rotas: {routes.Count}");
                }
                _inspectorText.Text = sb.ToString();
                return;
            }
        }

        _inspectorText.Text = "Clique/toque em uma máquina ou esteira/tubo para inspecionar.\nAtalhos: Setas=Mover, PgUp/PgDn=Altura Y, R=Girar, Del=Remover, WASD=Câmera.";
    }

    private void PopulateInspectorFilterDropdown(GridCoord3D cell)
    {
        if (_filterItemBox is null || _filterItemOption is null) return;
        string? current = _session.GetTransportFilteredItemAt(cell, out bool isFilter);
        _filterItemBox.Visible = isFilter;
        if (!isFilter) return;

        _updatingFilterOption = true;
        try
        {
            _filterItemOption.Clear();
            _filterItemOption.AddItem("Automático (1º item)");
            _filterItemOption.SetItemMetadata(0, "");
            int selected = 0;

            var items = _session.Catalog.Items.Values.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
            for (int i = 0; i < items.Count; i++)
            {
                int optIdx = _filterItemOption.ItemCount;
                _filterItemOption.AddItem($"{items[i].DisplayName} ({items[i].Id})");
                _filterItemOption.SetItemMetadata(optIdx, items[i].Id);
                if (!string.IsNullOrEmpty(current) && string.Equals(items[i].Id, current, StringComparison.OrdinalIgnoreCase))
                    selected = optIdx;
            }
            _filterItemOption.Selected = selected;
        }
        finally
        {
            _updatingFilterOption = false;
        }
    }

    private void OnInspectorFilterItemSelected(int idx)
    {
        if (_updatingFilterOption || idx < 0 || idx >= _filterItemOption.ItemCount) return;
        var activeRouteCell = _session.SelectedRouteCell ?? (_currentPick.HasRoute ? _currentPick.RouteCell : null);
        if (!activeRouteCell.HasValue) return;
        string selectedItem = _filterItemOption.GetItemMetadata(idx).AsString();
        _session.TrySetTransportFilteredItem(activeRouteCell.Value, string.IsNullOrWhiteSpace(selectedItem) ? null : selectedItem);
    }

    private string BuildFormattedReport()
    {
        var sb = new StringBuilder();
        var pr = _session.LastPlotProfitReport;

        if (pr is null && _lastOptimizeElapsed is { } directElapsed && _session.LastReport is not null)
            sb.AppendLine($"• Tempo de geração: [b]{FormatElapsed(directElapsed)}[/b]");

        if (pr is not null)
        {
            sb.AppendLine(pr.IsFeasible
                ? $"[color=#4ade80][b]Lucro estimado: ${pr.ActualNetProfitPerMinute:N1}/min[/b][/color] (${pr.ActualNetProfitPerSecond:N2}/s)"
                : $"[color=#f87171][b]Busca de lucro sem resultado[/b][/color]\n{pr.Message}");

            string elapsedSuffix = _lastOptimizeElapsed is { } el ? $" | Tempo: [b]{FormatElapsed(el)}[/b]" : "";
            if (pr.LpUpperBoundProfitPerMinute > 0)
                sb.AppendLine($"• Teto LP: ${pr.LpUpperBoundProfitPerMinute:N1}/min | Gap: {pr.OptimalityGapPercent:F1}% | Testes: {pr.EvaluatedPhysicalCandidates}{elapsedSuffix}");
            else if (_lastOptimizeElapsed is { } elOnly)
                sb.AppendLine($"• Tempo de geração: [b]{FormatElapsed(elOnly)}[/b]");

            if (pr.IsFeasible)
            {
                if (pr.VerifiedActiveMachines.Count > 0)
                    sb.AppendLine("• Em produção confirmada: [b]" + string.Join(", ", pr.VerifiedActiveMachines.Select(active =>
                        $"{active.Count} × {_session.Catalog.Machines.GetValueOrDefault(active.MachineId)?.DisplayName ?? active.MachineId}")) + "[/b]");
                sb.AppendLine($"• Módulos: {pr.ModuleCopiesPlaced}x | Uso da Plot: {pr.SpaceUtilizationPercent:F1}%");
                string rem = pr.RemainingBudget.HasValue ? $" | Sobra: ${CompactNumberParser.FormatCompact(pr.RemainingBudget.Value)}" : "";
                string pb = pr.PaybackMinutes > 0 ? $" | Payback: {pr.PaybackMinutes:F2} min" : "";
                sb.AppendLine($"• Gasto: ${CompactNumberParser.FormatCompact(pr.TotalMoneySpent)}{rem}{pb}");
                if (pr.InfrastructureMoneySpent > 0)
                    sb.AppendLine($"  Transporte e estruturas: ${CompactNumberParser.FormatCompact(pr.InfrastructureMoneySpent)}");

                if (_session.ActiveLayout is not null)
                {
                    int objs = _session.ActiveLayout.ComputeTotalPlacedObjects();
                    double transit = _session.ActiveLayout.ComputeEstimatedInTransitItems();
                    string objCap = _session.Physics.MaxTotalObjects.HasValue ? $"/{_session.Physics.MaxTotalObjects.Value}" : "";
                    string itmCap = _session.Physics.MaxDroppedItems.HasValue ? $"/{_session.Physics.MaxDroppedItems.Value}" : "";
                    sb.AppendLine($"• Objetos: [b]{objs}{objCap}[/b] | Em trânsito: ~[b]{transit:0.#}{itmCap}[/b]");
                }

                if (pr.MachineBreakdown.Count > 0)
                {
                    sb.AppendLine("\n[b]Inventário & Compras:[/b]");
                    foreach (var b in pr.MachineBreakdown)
                        sb.AppendLine($"  - {b.MachineId}: {b.TotalNeeded}x (inv: {b.UsedFromInventory}, comprar: {b.ToBuy} = ${b.TotalBuyCost:N0})");
                }

                if (pr.SoldItemsPerSecond.Count > 0)
                    sb.AppendLine("[b]Vendas:[/b] " + string.Join(", ", pr.SoldItemsPerSecond.Select(kv => $"{kv.Key}: {kv.Value:0.##}/s")));
            }

            if (pr.UpgradeRecommendations.Count > 0)
            {
                sb.AppendLine("\n[b]Próximos Upgrades:[/b]");
                foreach (var up in pr.UpgradeRecommendations.Take(3))
                {
                    string extra = up.EstimatedGainPerMinute > 0 ? $" (+${up.EstimatedGainPerMinute:N0}/min, payback {up.PaybackMinutes:F2}m)" : "";
                    sb.AppendLine($"  • [b]{up.Title}[/b]{extra}");
                }
            }

            var valP = pr.OptimizationReport?.Validation;
            if (valP is not null)
            {
                sb.AppendLine(valP.IsValid
                    ? "\n[color=#4ade80][b]✔ Validação Física: ZERO ERROS[/b][/color]"
                    : $"\n[color=#f87171][b]✘ Validação: {valP.Errors.Count} erro(s)[/b][/color]");
            }
            if (pr.OptimizationReport is { } profitDetails)
                AppendUnpairedFlows(sb, profitDetails);
            return sb.ToString();
        }

        var rep = _session.LastReport;
        if (rep is null)
        {
            if (_session.LatestValidation is { IsValid: false } current)
                return string.Join("\n", current.Errors.Take(6).Select(error => $"• {error.Message}"));
            return "Abra Planejar produção e execute a otimização para gerar o relatório.";
        }

        sb.AppendLine(rep.Production.IsMathematicallyOptimal
            ? "[color=#4ade80][b]Plano matemático calculado[/b][/color]"
            : $"[color=#f87171][b]Falha no plano de produção[/b][/color]\n{rep.Production.Message}");

        if (rep.Production.IsMathematicallyOptimal)
        {
            sb.AppendLine($"• Máquinas: {rep.Production.TotalExactMachines:F2} exatas ({rep.Production.TotalRoundedMachines} reais)");
            sb.AppendLine($"• Energia: {rep.Production.TotalPower:F1} | Área base: {rep.Production.TotalFootprintArea:F0}");
            foreach (var (mId, qty) in rep.Production.RoundedMachinesByType)
                sb.AppendLine($"   - {mId}: {qty}x ({rep.Production.ExactMachinesByType[mId]:F2})");
        }

        if (rep.Placement is not null)
        {
            var ub = rep.Placement.UsedBounds;
            string boxText = ub.HasValue ? $"{ub.Value.Size.X}x{ub.Value.Size.Y}x{ub.Value.Size.Z}" : "-";
            string modInfo = rep.Placement.ModuleTileCount > 1 && rep.Placement.ModuleUnitBounds is { } mb
                ? $" | {rep.Placement.ModuleTileCount}x módulos ({mb.Size.X}x{mb.Size.Y}x{mb.Size.Z})"
                : "";
            sb.AppendLine($"\n[b]Posicionamento[/b]\nEspaço ocupado {boxText}{modInfo}");
            if (rep.Placement.UnplacedMachines.Count > 0)
                sb.AppendLine($"[color=#fbbf24]⚠ {rep.Placement.UnplacedMachines.Count} máquina(s) não couberam.[/color]");
        }

        if (rep.Routing is not null)
        {
            int totalCells = rep.Routing.Routes.Sum(r => r.Cells.Count);
            int drops = rep.Routing.Routes.Sum(r => r.FreefallDrops);
            int placedObjs = rep.Layout?.ComputeTotalPlacedObjects() ?? 0;
            double transitItems = rep.Layout?.ComputeEstimatedInTransitItems() ?? 0.0;
            string objCapTxt = _session.Physics.MaxTotalObjects.HasValue ? $"/{_session.Physics.MaxTotalObjects.Value}" : "";
            string itmCapTxt = _session.Physics.MaxDroppedItems.HasValue ? $"/{_session.Physics.MaxDroppedItems.Value}" : "";

            sb.AppendLine($"\n[b]Transporte[/b]\n{rep.Routing.Routes.Count} rotas, {totalCells} segmentos, {rep.Routing.JunctionCells.Count} junções, {drops} quedas");
            if (rep.Routing.FailedNetIds.Count > 0)
                sb.AppendLine($"[color=#fbbf24]Fluxos sem rota utilizável: {string.Join(", ", rep.Routing.FailedNetIds.Take(8))}[/color]");
            if (rep.Routing.RemainingConflicts > 0)
                sb.AppendLine($"[color=#fbbf24]Células com conflito de espaço, vazão ou junção: {rep.Routing.RemainingConflicts}[/color]");
            sb.AppendLine($"• Objetos: [b]{placedObjs}{objCapTxt}[/b] | Itens em trânsito: ~[b]{transitItems:0.#}{itmCapTxt}[/b]");

            if (rep.Layout is not null)
            {
                var bom = TransportBillOfMaterials.Compute(rep.Layout, _session.Catalog);
                if (bom.Pieces.Count > 0)
                    sb.AppendLine("[b]Peças & Estrutura (BOM):[/b] " + string.Join(", ", bom.Pieces.Select(p => $"{p.Quantity}x {p.DisplayName}")));
            }
        }

        AppendUnpairedFlows(sb, rep);
        var val = rep.Validation;
        if (val is not null)
        {
            sb.AppendLine(val.IsValid
                ? "\n[color=#4ade80][b]✔ Validação Física: ZERO ERROS[/b][/color]"
                : $"\n[color=#f87171][b]✘ Validação: {val.Errors.Count} erro(s)[/b][/color]");

            foreach (var err in val.Errors.Take(4))
                sb.AppendLine($"[color=#fca5a5]• {err.Message}[/color]");
            foreach (var warn in val.Warnings.Take(3))
                sb.AppendLine($"[color=#fde047]• {warn.Message}[/color]");
        }

        return sb.ToString();
    }

    private static void AppendUnpairedFlows(StringBuilder report, FullOptimizationReport details)
    {
        if (details.UnpairedFlowNotes.Count == 0) return;
        report.AppendLine($"\n[color=#fbbf24][b]Fluxos sem ligação ({details.UnpairedFlowNotes.Count})[/b][/color]");
        foreach (string note in details.UnpairedFlowNotes)
            report.AppendLine($"• {note}");
    }

    private static Label MakeSectionTitle(string text)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.AddThemeFontSizeOverride("font_size", 20);
        label.AddThemeColorOverride("font_color", FactoryHudTheme.Accent);
        return label;
    }

    private static Label MakeFieldLabel(string text)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        return label;
    }

    private static OptionButton MakeOptionButton(string tooltip) => new()
    {
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        ClipText = true,
        FitToLongestItem = false,
        CustomMinimumSize = new Vector2(0, 44),
        TooltipText = tooltip
    };

    private static Button MakeTopButton(string text, Action onClick, string tooltip)
    {
        var btn = new Button { Text = text, TooltipText = tooltip, CustomMinimumSize = new Vector2(0, 44) };
        btn.Pressed += onClick;
        return btn;
    }

    private static Button MakeActionButton(string text, Action onClick, string tooltip)
    {
        var btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 44),
            ClipText = true
        };
        btn.Pressed += onClick;
        return btn;
    }

    private static SpinBox MakeSpinBox(double min, double max, double step, double value, string prefix, string tooltip) => new()
    {
        MinValue = min, MaxValue = max, Step = step, Value = value, Prefix = prefix,
        TooltipText = tooltip,
        CustomMinimumSize = new Vector2(0, 44),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    };
}
