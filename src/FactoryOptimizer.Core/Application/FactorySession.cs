using FactoryOptimizer.Core.Commands;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Application;

public sealed partial class FactorySession
{
    private readonly FactoryOptimizationPipeline _pipeline;
    private readonly IRoutingSolver _router;
    private readonly LayoutValidationPipeline _validator;
    private readonly IProjectRepository _repository;
    private readonly IPlotProfitOptimizer _plotProfitOptimizer;
    private (DateTime ModifiedAt, long Length)? _savedFileVersion;

    private readonly List<SavedTerrain> _savedTerrains = [];
    public IReadOnlyList<SavedTerrain> SavedTerrains => _savedTerrains;
    public string? ActiveTerrainName { get; private set; }
    public FactoryCatalog Catalog { get; private set; }
    public GameRuleset Ruleset { get; private set; }
    public BuildSpace BuildSpace { get; private set; }
    public PhysicsConfig Physics { get; private set; } = PhysicsConfig.Default;
    public BoundingBox3D BuildArea => BuildSpace.OverallBounds;
    public IReadOnlyList<TransportPieceDef> ActiveTransportPieces => Catalog.TransportPieces.Values.ToList();
    public double MaxBeltRatePerSecond => Physics.MaxBeltRatePerSecond;
    public IReadOnlyList<ActiveMachineMinimum> MinimumActiveMachines { get; private set; } = [];

    public CommandHistory History { get; } = new();
    public FullOptimizationReport? LastReport { get; private set; }
    public PlotProfitReport? LastPlotProfitReport { get; private set; }
    public FactoryLayout? ActiveLayout { get; private set; }
    public LayoutValidationReport? LatestValidation { get; private set; }
    private string? _selectedEntityId;
    private readonly HashSet<string> _selectedMapEntities = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> SelectedMapEntities => _selectedMapEntities;
    public string? SelectedEntityId
    {
        get => _selectedEntityId;
        private set
        {
            _selectedEntityId = value;
            _selectedMapEntities.Clear();
            if (value is not null) _selectedMapEntities.Add(value);
        }
    }
    public GridCoord3D? SelectedRouteCell { get; private set; }

    public void SelectRouteCell(GridCoord3D? cell)
    {
        SelectedRouteCell = cell;
        if (cell.HasValue) SelectedEntityId = null;
        StateChanged?.Invoke();
    }

    public string ActiveProfileName { get; private set; } = "Principal";
    public bool IsBuiltInPreset { get; private set; } = true;
    public string? CurrentFilePath { get; private set; }
    public bool HasUnsavedChanges { get; private set; }

    public event Action? StateChanged;
    public event Action<string>? StatusMessage;

    public FactorySession(
        FactoryOptimizationPipeline? pipeline = null,
        IRoutingSolver? router = null,
        LayoutValidationPipeline? validator = null,
        IProjectRepository? repository = null,
        IPlotProfitOptimizer? plotProfitOptimizer = null)
    {
        _pipeline = pipeline ?? new FactoryOptimizationPipeline();
        _router = router ?? new PathFinder3DRouter();
        _validator = validator ?? LayoutValidationPipeline.CreateDefault();
        _repository = repository ?? new JsonProjectRepository();
        _plotProfitOptimizer = plotProfitOptimizer ?? new PlotProfitOptimizer();

        var initial = BuiltinPresets.Create2DGearFactory();
        Catalog = initial.Catalog;
        Ruleset = initial.DefaultRuleset;
        BuildSpace = initial.EffectiveBuildSpace;
        Physics = initial.DefaultPhysics ?? (PhysicsConfig.Default with { MaxBeltRatePerSecond = initial.DefaultMaxBeltRate });
        ActiveProfileName = initial.DisplayName;
        IsBuiltInPreset = true;
        CurrentFilePath = null;
        HasUnsavedChanges = false;
        SyncPresetTransportsIntoCatalog(initial.DefaultTransportPieces);
    }

    public void CreateNewProject(
        string projectName = "Novo Projeto",
        bool is3D = true,
        bool supportsFreefall = false,
        bool cloneCurrentCatalog = false)
    {
        string cleanName = string.IsNullOrWhiteSpace(projectName) ? "Novo Projeto" : projectName.Trim();

        FactoryCatalog nextCatalog;
        if (cloneCurrentCatalog)
        {
            var snapshot = new ProjectDocument(cleanName, Catalog, Ruleset, BuildSpace, null, Physics);
            nextCatalog = _repository.Deserialize(_repository.Serialize(snapshot)).Catalog;
        }
        else
        {
            nextCatalog = new FactoryCatalog();
        }

        Catalog = nextCatalog;
        Ruleset = is3D
            ? new Voxel3DRuleset(
                supportsFreefall ? "3D Queda Livre Customizado" : "3D Voxel Customizado",
                maxHeightY: 8,
                supportsFreefall: supportsFreefall)
            : new Grid2DRuleset("2D Grade Customizada");

        var box = is3D
            ? new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 8, 12))
            : new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(18, 1, 12));

        BuildSpace = BuildSpace.FromBox(box);
        Physics = PhysicsConfig.Default with { AllowDirectCoupling = false };
        MinimumActiveMachines = [];
        if (!cloneCurrentCatalog) _savedTerrains.Clear();
        ActiveTerrainName = null;
        ActiveProfileName = cleanName;
        IsBuiltInPreset = false;
        CurrentFilePath = null;
        HasUnsavedChanges = true;
        ActiveLayout = new FactoryLayout(BuildSpace, Ruleset, Physics);
        LastReport = null;
        LastPlotProfitReport = null;
        LatestValidation = null;
        SelectedEntityId = null;
        History.Clear();

        Notify($"Novo projeto criado: {ActiveProfileName}.");
    }

    public void RenameProject(string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("O nome do projeto não pode ficar vazio.", nameof(newName));

        ActiveProfileName = newName.Trim();
        IsBuiltInPreset = false;
        HasUnsavedChanges = true;
        Notify($"Projeto renomeado para: {ActiveProfileName}.");
    }

    public void LoadPreset(FactoryPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        // Cada abertura do modelo começa com um catálogo próprio para as edições da sessão.
        Catalog = _repository.Deserialize(_repository.Serialize(new ProjectDocument(
            preset.DisplayName, preset.Catalog, preset.DefaultRuleset, preset.EffectiveBuildSpace))).Catalog;
        Ruleset = preset.DefaultRuleset;
        BuildSpace = preset.EffectiveBuildSpace;
        Physics = preset.DefaultPhysics ?? (PhysicsConfig.Default with { MaxBeltRatePerSecond = preset.DefaultMaxBeltRate });
        MinimumActiveMachines = [];
        _savedTerrains.Clear();
        ActiveTerrainName = null;
        ActiveProfileName = preset.DisplayName;
        IsBuiltInPreset = true;
        CurrentFilePath = null;
        HasUnsavedChanges = false;
        SyncPresetTransportsIntoCatalog(preset.DefaultTransportPieces);
        ActiveLayout = new FactoryLayout(BuildSpace, Ruleset, Physics);
        LastReport = null;
        LastPlotProfitReport = null;
        LatestValidation = null;
        SelectedEntityId = null;
        History.Clear();

        Notify($"Preset carregado: {preset.DisplayName}.");
    }

    public void ConfigureEnvironment(BoundingBox3D buildArea, GameRuleset ruleset) =>
        ConfigureEnvironment(BuildSpace.FromBox(buildArea), ruleset);

    public void ConfigureEnvironment(BuildSpace buildSpace, GameRuleset ruleset)
    {
        BuildSpace = buildSpace ?? throw new ArgumentNullException(nameof(buildSpace));
        Ruleset = ruleset ?? throw new ArgumentNullException(nameof(ruleset));
        HasUnsavedChanges = true;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Ambiente atualizado: {ruleset.Name} ({buildSpace.AllowedRegions.Count} região(ões), {buildSpace.FixedAnchors.Count} âncora(s)).");
    }

    public void ConfigureRulesetOnly(GameRuleset ruleset)
    {
        Ruleset = ruleset ?? throw new ArgumentNullException(nameof(ruleset));
        HasUnsavedChanges = true;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Regras atualizadas: {ruleset.Name} (gravidade {ruleset.Gravity:0.##}).");
    }

    public void ConfigurePhysics(PhysicsConfig physics, GameRuleset? updatedRuleset = null)
    {
        Physics = physics ?? throw new ArgumentNullException(nameof(physics));
        if (updatedRuleset is not null)
            Ruleset = updatedRuleset;
        HasUnsavedChanges = true;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Física calibrada: g={Ruleset.Gravity:0.##}, v0={Physics.BallisticLaunchSpeed:0.##}, ângulo={Physics.BallisticLaunchAngleDegrees:0.#}°.");
    }

    public void ConfigureBeltRate(double maxBeltRatePerSecond)
    {
        double cleanCap = maxBeltRatePerSecond > 0 && double.IsFinite(maxBeltRatePerSecond)
            ? maxBeltRatePerSecond
            : double.PositiveInfinity;
        ConfigurePhysics(Physics with { MaxBeltRatePerSecond = cleanCap });
    }

    // --------------------------------------------------------------------------
    // EDITOR DE PLOT COMPOSTA (Regiões Permitidas, Bloqueadas, Âncoras e Plataformas)
    // --------------------------------------------------------------------------

public void ResizePrimaryPlot(int sizeX, int sizeY, int sizeZ, GameRuleset? updatedRuleset = null)
    {
        if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX), "Dimensões da plot devem ser positivas.");

        var list = BuildSpace.AllowedRegions.ToList();
        var primary = list[0];
        list[0] = new BoundingBox3D(primary.Min, new GridCoord3D(sizeX, sizeY, sizeZ));

        BuildSpace = new BuildSpace(list, BuildSpace.BlockedRegions, BuildSpace.FixedAnchors, BuildSpace.Platforms);

        if (updatedRuleset is not null)
        {
            Ruleset = updatedRuleset;
        }
        else if (Ruleset is Voxel3DRuleset v3)
        {
            int maxH = System.Math.Max(sizeY, BuildSpace.OverallBounds.MaxExclusive.Y);
            Ruleset = new Voxel3DRuleset(v3.Name, maxH, v3.SupportsFreefall, v3.RequireGroundOrSupport, v3.Gravity);
        }

        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Plot redimensionada para {sizeX}x{sizeY}x{sizeZ} (preservando {BuildSpace.FixedAnchors.Count} âncora(s) e {BuildSpace.Platforms.Count} plataforma(s)).");
    }

    public bool UpdateAllowedRegionAt(int index, BoundingBox3D updatedRegion)
    {
        if (index < 0 || index >= BuildSpace.AllowedRegions.Count)
            return false;

        var list = BuildSpace.AllowedRegions.ToList();
        list[index] = updatedRegion;
        BuildSpace = new BuildSpace(list, BuildSpace.BlockedRegions, BuildSpace.FixedAnchors, BuildSpace.Platforms);

        if (Ruleset is Voxel3DRuleset v3 && BuildSpace.OverallBounds.MaxExclusive.Y > v3.MaxHeightY)
        {
            Ruleset = new Voxel3DRuleset(v3.Name, BuildSpace.OverallBounds.MaxExclusive.Y, v3.SupportsFreefall, v3.RequireGroundOrSupport, v3.Gravity);
        }

        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Região permitida #{index + 1} atualizada: {updatedRegion.Min} -> {updatedRegion.Size.X}x{updatedRegion.Size.Y}x{updatedRegion.Size.Z}.");
        return true;
    }

    public bool ReplaceFixedAnchor(string existingInstanceId, FixedAnchor updatedAnchor)
    {
        ArgumentNullException.ThrowIfNull(updatedAnchor);
        var anchors = BuildSpace.FixedAnchors.ToList();
        int idx = anchors.FindIndex(a => string.Equals(a.InstanceId, existingInstanceId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            UpsertFixedAnchor(updatedAnchor);
            return true;
        }

        anchors[idx] = updatedAnchor;
        ApplyAnchorChange(anchors, $"Atualizar {updatedAnchor.DisplayName}");
        if (string.Equals(SelectedEntityId, existingInstanceId, StringComparison.OrdinalIgnoreCase))
            SelectedEntityId = updatedAnchor.InstanceId;
        Notify($"Âncora '{updatedAnchor.DisplayName}' atualizada em {updatedAnchor.Origin} ({updatedAnchor.Bounds.Size.X}x{updatedAnchor.Bounds.Size.Y}x{updatedAnchor.Bounds.Size.Z}).");
        return true;
    }

    public bool TryMoveAnchor(string anchorId, GridCoord3D delta)
    {
        var anchor = BuildSpace.FixedAnchors.FirstOrDefault(a => string.Equals(a.InstanceId, anchorId, StringComparison.OrdinalIgnoreCase));
        if (anchor is null) return false;

        var newOrigin = anchor.Origin + delta;
        if (!Ruleset.Is3D && newOrigin.Y != 0)
        {
            StatusMessage?.Invoke("No modo 2D não é possível mover âncoras no eixo Y.");
            return false;
        }
        if (newOrigin.X < 0 || newOrigin.Y < 0 || newOrigin.Z < 0)
        {
            StatusMessage?.Invoke("Coordenadas da âncora não podem ser negativas.");
            return false;
        }

        var moved = anchor.WithPlacement(newOrigin);

        return ReplaceFixedAnchor(anchor.InstanceId, moved);
    }

    public bool TryRotateAnchor(string anchorId, int quarterTurns = 1)
    {
        var anchor = BuildSpace.FixedAnchors.FirstOrDefault(a => string.Equals(a.InstanceId, anchorId, StringComparison.OrdinalIgnoreCase));
        if (anchor is null) return false;

        var rotated = anchor.WithPlacement(anchor.Origin, newRotationQuarterTurns: anchor.RotationQuarterTurns + quarterTurns);

        return ReplaceFixedAnchor(anchor.InstanceId, rotated);
    }

    public void AddAllowedRegion(BoundingBox3D region)
    {
        BuildSpace = BuildSpace.WithAddedRegion(region);
        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Região permitida adicionada: {region.Min} + {region.Size}.");
    }

    public bool RemoveAllowedRegionAt(int index)
    {
        if (BuildSpace.AllowedRegions.Count <= 1 || index < 0 || index >= BuildSpace.AllowedRegions.Count)
            return false;

        var list = BuildSpace.AllowedRegions.ToList();
        list.RemoveAt(index);
        BuildSpace = new BuildSpace(list, BuildSpace.BlockedRegions, BuildSpace.FixedAnchors, BuildSpace.Platforms);
        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Região permitida #{index + 1} removida.");
        return true;
    }

    public void AddBlockedRegion(BoundingBox3D blocked)
    {
        if (BuildSpace.BlockedRegions.Contains(blocked))
        {
            StatusMessage?.Invoke($"Essa zona bloqueada ({blocked.Min} + {blocked.Size}) já está cadastrada.");
            return;
        }
        BuildSpace = BuildSpace.WithBlockedRegion(blocked);
        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Zona bloqueada adicionada: {blocked.Min} + {blocked.Size}.");
    }

    public bool RemoveBlockedRegionAt(int index)
    {
        if (index < 0 || index >= BuildSpace.BlockedRegions.Count) return false;
        var target = BuildSpace.BlockedRegions[index];
        var list = BuildSpace.BlockedRegions.Where((b, i) => i != index && b != target).ToList();
        BuildSpace = new BuildSpace(BuildSpace.AllowedRegions, list, BuildSpace.FixedAnchors, BuildSpace.Platforms);
        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Zona bloqueada #{index + 1} removida.");
        return true;
    }

    public bool ClearBlockedRegions()
    {
        if (BuildSpace.BlockedRegions.Count == 0) return false;
        BuildSpace = new BuildSpace(BuildSpace.AllowedRegions, Array.Empty<BoundingBox3D>(), BuildSpace.FixedAnchors, BuildSpace.Platforms);
        HasUnsavedChanges = true;
        ActiveTerrainName = null;
        RebuildActiveLayoutPreservingEntities();
        Notify("Todas as zonas bloqueadas foram removidas.");
        return true;
    }

    // --------------------------------------------------------------------------
    // TERRENOS SALVOS (REUTILIZÁVEIS)
    // --------------------------------------------------------------------------

    public SavedTerrain SaveCurrentTerrain(string name, bool includeAnchors = false)
    {
        var terrain = SavedTerrain.CaptureFrom(name, BuildSpace, includeAnchors);
        UpsertSavedTerrain(terrain, markAsUnsaved: true);
        ActiveTerrainName = terrain.Name;
        Notify($"Terreno salvo: {terrain.Name} ({terrain.DescribeSummary()}).");
        return terrain;
    }

    public void UpsertSavedTerrain(SavedTerrain terrain, bool markAsUnsaved = true)
    {
        ArgumentNullException.ThrowIfNull(terrain);
        int idx = _savedTerrains.FindIndex(t => string.Equals(t.Name, terrain.Name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _savedTerrains[idx] = terrain;
        else _savedTerrains.Add(terrain);

        if (markAsUnsaved)
            HasUnsavedChanges = true;
        StateChanged?.Invoke();
    }

    public bool DeleteSavedTerrain(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string cleanName = name.Trim();
        int removed = _savedTerrains.RemoveAll(t => string.Equals(t.Name, cleanName, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;

        if (string.Equals(ActiveTerrainName, cleanName, StringComparison.OrdinalIgnoreCase))
            ActiveTerrainName = null;

        HasUnsavedChanges = true;
        Notify($"Terreno removido: {cleanName}.");
        return true;
    }

    public void ApplySavedTerrain(SavedTerrain terrain)
    {
        ArgumentNullException.ThrowIfNull(terrain);
        var nextSpace = terrain.ApplyTo(BuildSpace);
        ReplaceTerrainBatch(nextSpace, $"Aplicar terreno '{terrain.Name}'");
        ActiveTerrainName = terrain.Name;
        Notify($"Terreno aplicado: {terrain.Name} ({terrain.DescribeSummary()}).");
    }

    public bool ApplySavedTerrainByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var terrain = _savedTerrains.FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (terrain is null) return false;

        ApplySavedTerrain(terrain);
        return true;
    }

    public void UpsertFixedAnchor(FixedAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var anchors = BuildSpace.FixedAnchors
            .Where(a => !string.Equals(a.InstanceId, anchor.InstanceId, StringComparison.OrdinalIgnoreCase))
            .Append(anchor)
            .ToList();
        ApplyAnchorChange(anchors, $"Salvar {anchor.DisplayName}");
        Notify($"Âncora fixa salva: {anchor.DisplayName} ({anchor.Kind}) em {anchor.Origin}.");
    }

    public bool RemoveFixedAnchor(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        var anchors = BuildSpace.FixedAnchors
            .Where(a => !string.Equals(a.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (anchors.Count == BuildSpace.FixedAnchors.Count) return false;

        ApplyAnchorChange(anchors, $"Remover {instanceId}");
        Notify($"Âncora fixa removida: {instanceId}.");
        return true;
    }

    private void ApplyAnchorChange(IEnumerable<FixedAnchor> anchors, string description)
    {
        ActiveLayout ??= new FactoryLayout(BuildSpace, Ruleset, Physics);
        var next = BuildSpace.WithReplacedAnchors(anchors);
        History.Execute(new ReplaceAnchorSpaceCommand(ActiveLayout, next, description));
        BuildSpace = next;
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
    }

    public void UpsertPlatformFloor(PlatformFloor platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var list = BuildSpace.Platforms
            .Where(p => !string.Equals(p.Id, platform.Id, StringComparison.OrdinalIgnoreCase))
            .Append(platform)
            .ToList();
        BuildSpace = new BuildSpace(BuildSpace.AllowedRegions, BuildSpace.BlockedRegions, BuildSpace.FixedAnchors, list);
        HasUnsavedChanges = true;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Plataforma 3D salva: {platform.Id} no andar Y={platform.FloorY} ({platform.SizeX}x{platform.SizeZ}).");
    }

    public bool RemovePlatformFloor(string platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId)) return false;
        var list = BuildSpace.Platforms
            .Where(p => !string.Equals(p.Id, platformId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (list.Count == BuildSpace.Platforms.Count) return false;

        BuildSpace = new BuildSpace(BuildSpace.AllowedRegions, BuildSpace.BlockedRegions, BuildSpace.FixedAnchors, list);
        HasUnsavedChanges = true;
        RebuildActiveLayoutPreservingEntities();
        Notify($"Plataforma 3D removida: {platformId}.");
        return true;
    }

    // --------------------------------------------------------------------------
    // CRUD DE CATÁLOGO (Canais, Itens, Máquinas, Receitas e Transportadores)
    // --------------------------------------------------------------------------

    public void UpsertChannel(ChannelDef channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        Catalog.RegisterChannel(channel);
        HasUnsavedChanges = true;
        Notify($"Canal salvo: {channel.DisplayName} ({channel.Id}).");
    }

    public bool DeleteChannel(string channelId)
    {
        string id = TagSet.NormalizeId(channelId);
        if (Catalog.Items.Values.Any(item => References(item.ChannelId, id)) ||
            Catalog.TransportPieces.Values.Any(piece => References(piece.ChannelId, id)) ||
            Catalog.Machines.Values.Any(machine => machine.Ports.Any(port => References(port.ChannelId, id))) ||
            BuildSpace.FixedAnchors.Any(anchor => anchor.GetExternalPorts().Any(port => References(port.Definition.ChannelId, id))) ||
            ActiveLayout?.Routes.Values.Any(route => References(route.ChannelId, id)) == true)
            return RejectReferencedDeletion("Canal", id);
        if (!Catalog.RemoveChannel(channelId))
        {
            StatusMessage?.Invoke($"Não é possível remover o canal padrão '{channelId}'.");
            return false;
        }
        HasUnsavedChanges = true;
        Notify($"Canal removido: {channelId}.");
        return true;
    }

    public void UpsertItem(ItemDef item, string? previousId = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        string? oldId = string.IsNullOrWhiteSpace(previousId) ? null : TagSet.NormalizeId(previousId);
        bool isRename = oldId is not null && !string.Equals(oldId, item.Id, StringComparison.OrdinalIgnoreCase);
        if (isRename && Catalog.Items.ContainsKey(item.Id))
            throw new ArgumentException($"Já existe um item cadastrado com o nome '{item.DisplayName}'.");

        if (isRename) Catalog.RemoveItem(oldId!);
        Catalog.RegisterItem(item);
        if (isRename) CascadeRenameItem(oldId!, item.Id);

        HasUnsavedChanges = true;
        Notify(isRename
            ? $"Item renomeado: {oldId} → {item.DisplayName} ({item.ChannelId})."
            : $"Item salvo: {item.DisplayName} ({item.ChannelId}).");
    }

    public bool DeleteItem(string itemId)
    {
        string id = TagSet.NormalizeId(itemId);
        if (IsItemReferenced(id)) return RejectReferencedDeletion("Item", id);
        if (!Catalog.RemoveItem(itemId)) return false;
        HasUnsavedChanges = true;
        Notify($"Item removido: {itemId}.");
        return true;
    }

    private bool IsItemReferenced(string id)
    {
        bool Matches(IEnumerable<string> values) => values.Any(value => References(value, id));
        return Catalog.Items.Values.Any(item => item.Id != id &&
                (item.Package?.ItemId == id || Matches(item.ResourceValues.Keys))) ||
            Catalog.Recipes.Values.Any(recipe => Matches(recipe.Inputs.Keys.Concat(recipe.Outputs.Keys)
                .Concat(recipe.OperatingCosts.Keys).Concat(recipe.OperatingOutputs.Keys)
                .Concat(recipe.InputPositions.Select(position => position.ItemId)).Concat(recipe.OutputPorts.Keys))) ||
            Catalog.Machines.Values.Any(machine => Matches(machine.BuildCost.Keys.Concat(machine.OperatingCosts.Keys)) ||
                machine.Ports.Any(port => FilterReferences(port.ItemFilter, id)) ||
                machine.Buffers.Values.Any(buffer => buffer.InitialItems?.Any(item => References(item.ItemId, id)) == true)) ||
            Catalog.TransportPieces.Values.Any(piece => Matches(piece.BuildCost.Keys)) ||
            BuildSpace.FixedAnchors.Any(anchor => anchor.Ports.Any(port => FilterReferences(port.ItemFilter, id))) ||
            ActiveLayout?.Routes.Values.Any(route => route.ItemId == id || route.Package?.ItemId == id ||
                route.Cells.Any(c => string.Equals(c.FilteredItemId, id, StringComparison.OrdinalIgnoreCase))) == true;
    }

    public void UpsertMachine(MachineDef machine, string? previousId = null)
    {
        ArgumentNullException.ThrowIfNull(machine);
        string? oldId = string.IsNullOrWhiteSpace(previousId) ? null : TagSet.NormalizeId(previousId);
        bool isRename = oldId is not null && !string.Equals(oldId, machine.Id, StringComparison.OrdinalIgnoreCase);
        if (isRename && Catalog.Machines.ContainsKey(machine.Id))
            throw new ArgumentException($"Já existe uma máquina cadastrada com o nome '{machine.DisplayName}'.");

        if (isRename) Catalog.RemoveMachine(oldId!);
        Catalog.RegisterMachine(machine);
        if (isRename)
        {
            CascadeRenameMachine(oldId!, machine);
            MinimumActiveMachines = MinimumActiveMachines.Select(minimum => minimum.MachineId == oldId
                ? new ActiveMachineMinimum(machine.Id, minimum.Count) : minimum).ToArray();
        }
        else RefreshActiveLayoutMachineDef(machine);

        if (ActiveLayout is not null) LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        HasUnsavedChanges = true;
        Notify(isRename
            ? $"Máquina renomeada: {oldId} → {machine.DisplayName}."
            : $"Máquina salva: {machine.DisplayName} ({machine.Size.X}x{machine.Size.Y}x{machine.Size.Z}, {machine.Ports.Count} porta(s)).");
    }

    public bool DeleteMachine(string machineId)
    {
        string id = TagSet.NormalizeId(machineId);
        if (MinimumActiveMachines.Any(minimum => minimum.MachineId == id) ||
            Catalog.Recipes.Values.Any(recipe => References(recipe.MachineReference, id)) ||
            ActiveLayout?.Placeables.Values.OfType<MachineInstance>().Any(machine => machine.Definition.Id == id) == true ||
            Physics.FactoryRules?.Any(rule => References(rule.SubjectId, id) || References(rule.NeighborId, id)) == true)
            return RejectReferencedDeletion("Máquina", id);
        if (!Catalog.RemoveMachine(machineId)) return false;
        HasUnsavedChanges = true;
        Notify($"Máquina removida: {machineId}.");
        return true;
    }

    public void UpsertRecipe(RecipeDef recipe, string? previousId = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        string? oldId = string.IsNullOrWhiteSpace(previousId) ? null : TagSet.NormalizeId(previousId);
        bool isRename = oldId is not null && !string.Equals(oldId, recipe.Id, StringComparison.OrdinalIgnoreCase);
        if (isRename && Catalog.Recipes.ContainsKey(recipe.Id))
            throw new ArgumentException($"Já existe uma receita cadastrada com o nome '{recipe.DisplayName}'.");

        foreach (var item in MissingRecipeItems([recipe])) Catalog.RegisterItem(item);

        if (isRename) Catalog.RemoveRecipe(oldId!);
        Catalog.RegisterRecipe(recipe);
        if (isRename) CascadeRenameRecipe(oldId!, recipe.Id);

        HasUnsavedChanges = true;
        Notify(isRename
            ? $"Receita renomeada: {oldId} → {recipe.DisplayName}."
            : $"Receita salva: {recipe.DisplayName} (em {recipe.MachineReference}).");
    }

    public bool DeleteRecipe(string recipeId)
    {
        string id = TagSet.NormalizeId(recipeId);
        if (Catalog.Machines.Values.Any(machine => FilterReferences(machine.AllowedRecipes, id)) ||
            ActiveLayout?.Placeables.Values.OfType<MachineInstance>().Any(machine => machine.AssignedRecipeIds.Contains(id)) == true ||
            Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.DisableRecipe && References(rule.SubjectId, id)) == true)
            return RejectReferencedDeletion("Receita", id);
        if (!Catalog.RemoveRecipe(recipeId)) return false;
        HasUnsavedChanges = true;
        Notify($"Receita removida: {recipeId}.");
        return true;
    }

    private ItemDef[] MissingRecipeItems(IEnumerable<RecipeDef> recipes) => recipes
        .SelectMany(recipe => recipe.Inputs.Keys.Concat(recipe.Outputs.Keys)).SelectMany(TagSet.ExtractConcreteIds)
        .Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !Catalog.Items.ContainsKey(id))
        .Select(id => new ItemDef(id)).ToArray();

    public void UpsertTransportPiece(TransportPieceDef piece, string? previousId = null)
    {
        ArgumentNullException.ThrowIfNull(piece);
        string? oldId = string.IsNullOrWhiteSpace(previousId) ? null : TagSet.NormalizeId(previousId);
        bool isRename = oldId is not null && !string.Equals(oldId, piece.Id, StringComparison.OrdinalIgnoreCase);
        if (isRename && Catalog.TransportPieces.ContainsKey(piece.Id))
            throw new ArgumentException($"Já existe um transportador cadastrado com o nome '{piece.DisplayName}'.");

        if (isRename) Catalog.RemoveTransportPiece(oldId!);
        Catalog.RegisterTransportPiece(piece);
        if (isRename) CascadeRenameTransportPiece(oldId!, piece.Id);

        if (ActiveLayout is not null) LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        HasUnsavedChanges = true;
        Notify(isRename
            ? $"Transportador renomeado: {oldId} → {piece.DisplayName}."
            : $"Transportador salvo: {piece.DisplayName} ({piece.ChannelId}, saída {piece.ExitLocalOffset}).");
    }

    private bool RejectReferencedDeletion(string kind, string id)
    {
        StatusMessage?.Invoke($"{kind} '{id}' em uso. Remova as referências no catálogo, no mapa ou nas regras para excluir.");
        return false;
    }

    private static bool References(string expression, string id) =>
        TagSet.ExtractConcreteIds(expression).Contains(id, StringComparer.OrdinalIgnoreCase);

    private static bool FilterReferences(TagFilter filter, string id) =>
        filter.Whitelist.Concat(filter.Blacklist).Any(expression => References(expression, id));

    private static string ReplaceRef(string value, string oldId, string newId, string separator = " / ") =>
        TagSet.ReplaceConcreteIdInExpression(value, oldId, newId, separator);

    private static Dictionary<string, double> RemapQuantities(IReadOnlyDictionary<string, double> source, string oldId, string newId, out bool changed)
    {
        changed = false;
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in source)
        {
            string nk = ReplaceRef(k, oldId, newId);
            if (!string.Equals(nk, k, StringComparison.OrdinalIgnoreCase)) changed = true;
            dict[nk] = dict.GetValueOrDefault(nk) + v;
        }
        return dict;
    }

    private static TagFilter RemapTagFilter(TagFilter filter, string oldId, string newId, out bool changed)
    {
        changed = false;
        var wl = new List<string>(filter.Whitelist.Count);
        foreach (var entry in filter.Whitelist)
        {
            string n = ReplaceRef(entry, oldId, newId);
            if (!string.Equals(n, entry, StringComparison.OrdinalIgnoreCase)) changed = true;
            wl.Add(n);
        }
        var bl = new List<string>(filter.Blacklist.Count);
        foreach (var entry in filter.Blacklist)
        {
            string n = ReplaceRef(entry, oldId, newId);
            if (!string.Equals(n, entry, StringComparison.OrdinalIgnoreCase)) changed = true;
            bl.Add(n);
        }
        return changed ? new TagFilter(wl, bl) : filter;
    }

    private static PortDef RemapPortItemFilter(PortDef p, string oldId, string newId, out bool changed)
    {
        var nf = RemapTagFilter(p.ItemFilter, oldId, newId, out changed);
        if (!changed) return p;
        return new PortDef(
            p.Id, p.LocalOffset, p.Face, p.Direction, p.Channel, p.MaxRatePerSecond, p.Required,
            nf, p.CapturesAirborne, p.CaptureHeight, p.CustomChannelId, p.AcceptsMultipleItems, p.MaxDropSightHeight, p.IsBeltInput);
    }

    private static MachineDef RebuildMachine(
        MachineDef m,
        IEnumerable<PortDef>? ports = null,
        IReadOnlyDictionary<string, double>? buildCost = null,
        IReadOnlyDictionary<string, double>? operatingCosts = null,
        TagFilter? allowedRecipes = null,
        IEnumerable<MachineBuffer>? buffers = null,
        IEnumerable<string>? tags = null,
        double? speed = null,
        double? purchasePrice = null) =>
        new(
            m.Id, m.Size, m.DisplayName, speed ?? m.SpeedMultiplier, 0.0,
            ports ?? m.Ports, buildCost ?? m.BuildCost, tags ?? m.Tags.Values, allowedRecipes ?? m.AllowedRecipes,
            m.IsPassThrough, m.RequiresFloorSupport, m.OccupiedLocalVoxels, m.PassThrough,
            purchasePrice ?? m.PurchasePrice, operatingCosts ?? m.OperatingCosts, m.MaxCountPerPlot,
            m.SupportsMultiRecipePassThrough, m.ObjectCount, buffers ?? m.Buffers.Values,
            m.InputPaths.Values, m.OutputPriority, m.ColorHex,
            m.Paint.Select(e => new VoxelPaint(e.Key, e.Value)), m.OutputDistribution);

    private void CascadeRenameItem(string oldId, string newId)
    {
        // 1. Outros itens (embalagens e resourceValues)
        foreach (var other in Catalog.Items.Values.ToList())
        {
            if (string.Equals(other.Id, newId, StringComparison.OrdinalIgnoreCase)) continue;
            bool pkgChanged = other.Package is not null && string.Equals(other.Package.ItemId, oldId, StringComparison.OrdinalIgnoreCase);
            var newRes = RemapQuantities(other.ResourceValues, oldId, newId, out bool resChanged);
            if (!pkgChanged && !resChanged) continue;
            var newPkg = pkgChanged ? new PackageContents(newId, other.Package!.Quantity) : other.Package;
            Catalog.RegisterItem(new ItemDef(
                other.Id, other.DisplayName, other.Channel, other.UnitValue, other.Tags.Values,
                other.IsRawResource, other.CustomChannelId, newPkg, newRes));
        }

        // 2. Receitas
        foreach (var r in Catalog.Recipes.Values.ToList())
        {
            var newIn = RemapQuantities(r.Inputs, oldId, newId, out bool c1);
            var newOut = RemapQuantities(r.Outputs, oldId, newId, out bool c2);
            var newOpC = RemapQuantities(r.OperatingCosts, oldId, newId, out bool c3);
            var newOpO = RemapQuantities(r.OperatingOutputs, oldId, newId, out bool c4);
            bool c5 = false;
            var newPos = r.InputPositions.Select(pos =>
            {
                string ni = ReplaceRef(pos.ItemId, oldId, newId);
                if (!string.Equals(ni, pos.ItemId, StringComparison.OrdinalIgnoreCase)) c5 = true;
                return new RecipePosition(pos.BufferId, ni, pos.Quantity);
            }).ToArray();
            bool c6 = false;
            var newOutPorts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in r.OutputPorts)
            {
                string nk = ReplaceRef(k, oldId, newId);
                if (!string.Equals(nk, k, StringComparison.OrdinalIgnoreCase)) c6 = true;
                newOutPorts[nk] = v;
            }
            if (!(c1 || c2 || c3 || c4 || c5 || c6)) continue;
            Catalog.RegisterRecipe(new RecipeDef(
                r.Id, r.DurationSeconds, r.MachineReference, newIn, newOut, r.DisplayName,
                0.0, r.Tags.Values, newOpC, newOpO, newPos, newOutPorts, r.PreserveStacks));
        }

        // 3. Maquinas (filtros de portas, buffers e custos)
        foreach (var m in Catalog.Machines.Values.ToList())
        {
            bool anyPortChanged = false;
            var newPorts = m.Ports.Select(p =>
            {
                var np = RemapPortItemFilter(p, oldId, newId, out bool pc);
                if (pc) anyPortChanged = true;
                return np;
            }).ToList();

            bool anyBufChanged = false;
            var newBuffers = m.Buffers.Values.Select(b =>
            {
                if (b.InitialItems is not { Count: > 0 }) return b;
                bool bc = false;
                var newItems = b.InitialItems.Select(si =>
                {
                    if (!string.Equals(si.ItemId, oldId, StringComparison.OrdinalIgnoreCase)) return si;
                    bc = true;
                    return new MachineStoredItem(newId, si.Quantity);
                }).ToArray();
                if (!bc) return b;
                anyBufChanged = true;
                return new MachineBuffer(b.Id, b.Capacity, newItems, b.ReleasePortId);
            }).ToList();

            var newBuild = RemapQuantities(m.BuildCost, oldId, newId, out bool bcChanged);
            var newOp = RemapQuantities(m.OperatingCosts, oldId, newId, out bool opChanged);
            if (!(anyPortChanged || anyBufChanged || bcChanged || opChanged)) continue;
            var updated = RebuildMachine(m, newPorts, newBuild, newOp, buffers: newBuffers);
            Catalog.RegisterMachine(updated);
            RefreshActiveLayoutMachineDef(updated);
        }

        // 4. Transportes (BuildCost)
        foreach (var tp in Catalog.TransportPieces.Values.ToList())
        {
            var newBuild = RemapQuantities(tp.BuildCost, oldId, newId, out bool bcChanged);
            if (!bcChanged) continue;
            Catalog.RegisterTransportPiece(new TransportPieceDef(
                tp.Id, tp.DisplayName, tp.Channel, tp.SegmentKind, tp.ExitLocalOffset, tp.SweptLocalCells,
                tp.MaxRatePerSecond, tp.RoutingCost, newBuild, tp.CustomChannelId, tp.ObjectCount,
                tp.IsSplitter, tp.IsMerger, tp.IsFilter, tp.IsTeleporter, tp.OutputRateCap, tp.AllowsTurns,
                tp.Connections, tp.AllowedHeadings, tp.MaxPackedRatePerSecond, tp.MaxMixedRatePerSecond,
                tp.ColorHex, tp.StackSize, tp.Paint.Select(e => new VoxelPaint(e.Key, e.Value)),
                tp.BufferCapacity, tp.TakeUnitsPerVolume, tp.Tags.Values, tp.FilterRetentionUnits));
        }

        // 5. Ancoras fixas (filtros de portas)
        bool anyAnchorChanged = false;
        var newAnchors = BuildSpace.FixedAnchors.Select(a =>
        {
            bool pcAny = false;
            var np = a.Ports.Select(p =>
            {
                var rp = RemapPortItemFilter(p, oldId, newId, out bool pc);
                if (pc) pcAny = true;
                return rp;
            }).ToList();
            if (!pcAny) return a;
            anyAnchorChanged = true;
            return new FixedAnchor(
                a.InstanceId, a.DisplayName, a.Kind, a.Origin, a.UnrotatedSize, np,
                a.RotationQuarterTurns, a.PlacementMode, a.MinSize, a.MaxSize, a.AutoGenerateEdgePorts,
                a.AutoPortFace, a.AutoPortChannel, a.AutoPortCustomChannelId, a.AutoPortMaxRate,
                a.AutoPortCapturesAirborne, a.AutoPortCaptureHeight, a.AutoPortAcceptsMultipleItems,
                a.PurchasePrice, a.UseManualPorts, a.Tags.Values);
        }).ToList();
        if (anyAnchorChanged)
        {
            BuildSpace = new BuildSpace(BuildSpace.AllowedRegions, BuildSpace.BlockedRegions, newAnchors, BuildSpace.Platforms);
            RebuildActiveLayoutPreservingEntities();
        }

        // 6. Rotas no layout ativo
        if (ActiveLayout is not null)
        {
            foreach (var r in ActiveLayout.Routes.Values.ToList())
            {
                bool itemMatch = string.Equals(r.ItemId, oldId, StringComparison.OrdinalIgnoreCase);
                bool pkgMatch = r.Package is not null && string.Equals(r.Package.ItemId, oldId, StringComparison.OrdinalIgnoreCase);
                bool filterChanged = false;
                var nextCells = r.Cells;
                if (r.Cells.Any(c => string.Equals(c.FilteredItemId, oldId, StringComparison.OrdinalIgnoreCase)))
                {
                    filterChanged = true;
                    nextCells = r.Cells.Select(c =>
                        string.Equals(c.FilteredItemId, oldId, StringComparison.OrdinalIgnoreCase)
                            ? c with { FilteredItemId = newId }
                            : c).ToList();
                }
                if (!itemMatch && !pkgMatch && !filterChanged) continue;
                var newPkg = pkgMatch ? new PackageContents(newId, r.Package!.Quantity) : r.Package;
                ActiveLayout.SetRoute(new TransportRoute(
                    r.NetId, itemMatch ? newId : r.ItemId, r.Channel, r.RequiredRatePerSecond,
                    r.SourcePort, r.TargetPort, nextCells, r.TotalCost, r.IsDirectCoupling,
                    r.CustomChannelId, r.PlacedObjectCount, newPkg));
            }
        }
    }

    private void CascadeRenameMachine(string oldId, MachineDef updatedMachine)
    {
        string newId = updatedMachine.Id;
        foreach (var r in Catalog.Recipes.Values.ToList())
        {
            string nm = ReplaceRef(r.MachineReference, oldId, newId, ", ");
            if (string.Equals(nm, r.MachineReference, StringComparison.OrdinalIgnoreCase)) continue;
            Catalog.RegisterRecipe(new RecipeDef(
                r.Id, r.DurationSeconds, nm, r.Inputs, r.Outputs, r.DisplayName,
                0.0, r.Tags.Values, r.OperatingCosts, r.OperatingOutputs,
                r.InputPositions, r.OutputPorts, r.PreserveStacks));
        }

        RemapFactoryRules(oldId, newId);

        RefreshActiveLayoutMachineDef(updatedMachine, previousId: oldId);
    }

    private void RefreshActiveLayoutMachineDef(MachineDef updatedMachine, bool refreshEndpoints = true, string? previousId = null)
    {
        if (ActiveLayout is null) return;
        foreach (var mi in ActiveLayout.Placeables.Values.OfType<MachineInstance>()
            .Where(m => string.Equals(m.Definition.Id, previousId ?? updatedMachine.Id, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            ActiveLayout.RemovePlaceable(mi.InstanceId);
            ActiveLayout.AddPlaceable(new MachineInstance(
                mi.InstanceId, updatedMachine, mi.Origin, mi.RotationQuarterTurns,
                mi.AssignedRecipeId, mi.AssignedRecipeIds.Skip(1)));
        }
        if (refreshEndpoints) ActiveLayout.RefreshRouteEndpoints();
    }

    private void CascadeRenameRecipe(string oldId, string newId)
    {
        foreach (var m in Catalog.Machines.Values.ToList())
        {
            var nf = RemapTagFilter(m.AllowedRecipes, oldId, newId, out bool changed);
            if (!changed) continue;
            var updated = RebuildMachine(m, allowedRecipes: nf);
            Catalog.RegisterMachine(updated);
            RefreshActiveLayoutMachineDef(updated);
        }

        if (ActiveLayout is not null)
        {
            foreach (var mi in ActiveLayout.Placeables.Values.OfType<MachineInstance>()
                .Where(m => m.AssignedRecipeIds.Any(id => string.Equals(id, oldId, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                var mapped = mi.AssignedRecipeIds
                    .Select(id => string.Equals(id, oldId, StringComparison.OrdinalIgnoreCase) ? newId : id)
                    .ToList();
                ActiveLayout.RemovePlaceable(mi.InstanceId);
                ActiveLayout.AddPlaceable(new MachineInstance(
                    mi.InstanceId, mi.Definition, mi.Origin, mi.RotationQuarterTurns,
                    mapped[0], mapped.Skip(1)));
            }
        }

        RemapFactoryRules(oldId, newId);
    }

    private void CascadeRenameTransportPiece(string oldId, string newId)
    {
        RemapFactoryRules(oldId, newId);

        if (ActiveLayout is not null)
        {
            foreach (var r in ActiveLayout.Routes.Values.ToList())
            {
                bool changed = false;
                var newCells = r.Cells.Select(seg =>
                {
                    if (seg.Kind != TransportSegmentKind.MachineBypass &&
                        seg.PieceId is not null &&
                        string.Equals(seg.PieceId, oldId, StringComparison.OrdinalIgnoreCase))
                    {
                        changed = true;
                        return seg with { PieceId = newId };
                    }
                    return seg;
                }).ToList();
                if (!changed) continue;
                ActiveLayout.SetRoute(new TransportRoute(
                    r.NetId, r.ItemId, r.Channel, r.RequiredRatePerSecond,
                    r.SourcePort, r.TargetPort, newCells, r.TotalCost, r.IsDirectCoupling,
                    r.CustomChannelId, r.PlacedObjectCount, r.Package));
            }
        }
    }

    private void RemapFactoryRules(string oldId, string newId)
    {
        if (Physics.FactoryRules is not { Count: > 0 } rules) return;
        bool changed = false;
        var updated = rules.Select(rule =>
        {
            string s = ReplaceRef(rule.SubjectId, oldId, newId);
            string n = ReplaceRef(rule.NeighborId, oldId, newId);
            if (!string.Equals(s, rule.SubjectId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(n, rule.NeighborId, StringComparison.OrdinalIgnoreCase))
            {
                changed = true;
                return rule with { SubjectId = s, NeighborId = n };
            }
            return rule;
        }).ToArray();
        if (changed)
        {
            Physics = Physics with { FactoryRules = updated };
            if (ActiveLayout is not null)
                RebuildActiveLayoutPreservingEntities();
        }
    }

    public bool DeleteTransportPiece(string pieceId)
    {
        string id = TagSet.NormalizeId(pieceId);
        if (ActiveLayout?.Routes.Values.SelectMany(route => route.Cells).Any(cell =>
                cell.Kind != TransportSegmentKind.MachineBypass && cell.PieceId == id) == true ||
            Physics.FactoryRules?.Any(rule => References(rule.SubjectId, id) || References(rule.NeighborId, id)) == true)
            return RejectReferencedDeletion("Transportador", id);
        if (!Catalog.RemoveTransportPiece(pieceId)) return false;
        if (ActiveLayout is not null) LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        HasUnsavedChanges = true;
        Notify($"Transportador removido: {pieceId}.");
        return true;
    }

    // --------------------------------------------------------------------------
    // PERSISTÊNCIA NATIVA 100% COMPLETA (.fopt.json v5)
    // --------------------------------------------------------------------------

    public void SaveProjectToFile(string filePath, bool announce = true, bool checkForExternalChanges = false)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (checkForExternalChanges && fullPath == CurrentFilePath && _savedFileVersion is { } saved &&
            ReadFileVersion(fullPath) != saved)
            throw new IOException("O arquivo mudou fora desta janela. Use Salvar arquivo para gravar suas alterações em outra cópia.");
        var doc = new ProjectDocument(ActiveProfileName, Catalog, Ruleset, BuildSpace, ActiveLayout, Physics)
        {
            MinimumActiveMachines = MinimumActiveMachines,
            SavedTerrains = _savedTerrains.ToArray()
        };
        _repository.SaveToFile(fullPath, doc);
        CurrentFilePath = fullPath;
        _savedFileVersion = ReadFileVersion(fullPath);
        IsBuiltInPreset = false;
        HasUnsavedChanges = false;
        if (announce)
            Notify($"Projeto '{ActiveProfileName}' salvo em: {Path.GetFileName(fullPath)} ({ActiveLayout?.Routes.Count ?? 0} rotas).");
    }

    public void LoadProjectFromFile(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var doc = _repository.LoadFromFile(fullPath);
        ActiveProfileName = doc.ProjectName;
        Catalog = doc.Catalog;
        Ruleset = doc.Ruleset;
        BuildSpace = doc.BuildSpace;
        Physics = doc.Physics;
        MinimumActiveMachines = doc.MinimumActiveMachines;
        _savedTerrains.Clear();
        _savedTerrains.AddRange(doc.SavedTerrains);
        ActiveTerrainName = null;
        IsBuiltInPreset = false;
        CurrentFilePath = fullPath;
        _savedFileVersion = ReadFileVersion(fullPath);
        HasUnsavedChanges = false;
        ActiveLayout = doc.Layout ?? new FactoryLayout(BuildSpace, Ruleset, Physics);
        ActiveLayout.Physics = Physics;
        LastReport = null;
        LastPlotProfitReport = null;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        SelectedEntityId = null;
        History.Clear();

        string validationStatus = LatestValidation.Errors.Any(issue => issue.Code == "TRANSPORT_NOT_REGISTERED")
            ? " Há rotas incompatíveis com o catálogo. Recalcule a fábrica."
            : "";
        Notify($"Projeto carregado: {ActiveProfileName} ({ActiveLayout.Placeables.Count} máquinas, {ActiveLayout.Routes.Count} rotas).{validationStatus}");
    }

    private static (DateTime ModifiedAt, long Length)? ReadFileVersion(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
    }

    // --------------------------------------------------------------------------
    // OTIMIZAÇÃO (META FIXA E ENCHER PLOT / MÁXIMO LUCRO)
    // --------------------------------------------------------------------------

    public void ConfigureMinimumActiveMachines(IReadOnlyList<ActiveMachineMinimum> minimum)
    {
        if (MinimumActiveMachines.SequenceEqual(minimum)) return;
        foreach (var entry in minimum)
            if (!Catalog.Machines.ContainsKey(entry.MachineId))
                throw new ArgumentException($"Máquina '{entry.MachineId}' precisa estar cadastrada.", nameof(minimum));
        MinimumActiveMachines = minimum.ToArray();
        HasUnsavedChanges = true;
        StateChanged?.Invoke();
    }

    public FactorySession CreateOptimizationSnapshot(bool includeExistingLayout = false)
    {
        var snapshot = new FactorySession
        {
            Catalog = Catalog.Clone(),
            BuildSpace = BuildSpace,
            Ruleset = Ruleset,
            Physics = Physics,
            MinimumActiveMachines = MinimumActiveMachines
        };
        if (includeExistingLayout && ActiveLayout is { } current && current.Routes.Count > 0)
        {
            // As poses da sessão podem mudar enquanto a otimização usa o layout inicial.
            var starting = new FactoryLayout(BuildSpace, Ruleset, Physics);
            foreach (var machine in current.Placeables.Values.OfType<MachineInstance>())
                starting.AddPlaceable(new MachineInstance(machine.InstanceId, machine.Definition, machine.Origin,
                    machine.RotationQuarterTurns, additionalRecipeIds: machine.AssignedRecipeIds));
            foreach (var route in current.Routes.Values) starting.SetRoute(route);
            snapshot.ActiveLayout = starting;
        }
        return snapshot;
    }

    public RoutingOptions BuildDefaultRoutingOptions() => RoutingOptions.FromPhysics(Physics) with
    {
        TransportPieces = ActiveTransportPieces,
        ChannelCatalog = Catalog.Channels
    };

    public FullOptimizationReport ComputeOptimizationSnapshot(
        string targetItemId,
        double targetRate,
        ProductionObjective objective,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null) =>
        ComputeOptimizationSnapshot(
            new Dictionary<string, double> { [targetItemId] = targetRate },
            objective, placementOptions, routingOptions);

    public FullOptimizationReport ComputeOptimizationSnapshot(
        IReadOnlyDictionary<string, double> targetRates,
        ProductionObjective objective,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null)
    {
        var request = new ProductionRequest(targetRates: targetRates, objective: objective);
        return _pipeline.Optimize(Catalog, request, BuildSpace, Ruleset, placementOptions, routingOptions ?? BuildDefaultRoutingOptions(), Physics);
    }

    public Task<IReadOnlyList<RecipeTreeNode>> ComputeRecipeTreeAsync(
        IReadOnlyDictionary<string, double> targetRates, ProductionObjective objective)
    {
        var catalog = Catalog.Clone();
        var filter = FactoryRuleEvaluator.RecipeFilter(catalog, TagFilter.AllowAll, Ruleset, Physics);
        var request = new ProductionRequest(targetRates, objective, recipeFilter: filter);
        return Task.Run(() =>
        {
            var plan = _pipeline.SolveProduction(catalog, request);
            return new RecipeTreeBuilder(catalog, filter).Build(plan, request.TargetRates);
        });
    }

    public IReadOnlyList<RecipeTreeNode> DescribeOptimization()
    {
        var filter = FactoryRuleEvaluator.RecipeFilter(Catalog, TagFilter.AllowAll, Ruleset, Physics);
        var builder = new RecipeTreeBuilder(Catalog, filter);
        var nodes = new List<RecipeTreeNode>();
        if (LastReport is { } report)
        {
            nodes.AddRange(builder.Build(report.Production, report.AttemptedTargets));
            if (report.Production.DependencyFlows.Any(flow => TagSet.IsReferenceSelector(flow.ItemId)))
                nodes.Add(new RecipeTreeNode("Confira as ligações dos marcadores (@)",
                    "A árvore mostra os itens escolhidos para cada marcador. Confira em Fábrica no mapa quais ligações foram montadas pelo roteador.",
                    IsWarning: true));
            if (!report.IsFullyValid && report.Production.IsMathematicallyOptimal)
                nodes.Add(new RecipeTreeNode("Layout proposto incompleto",
                    "Confira máquinas sem posição, fluxos sem ligação e falhas de rota em Resultado da otimização.",
                    IsWarning: true));
        }
        else if (LastPlotProfitReport is { IsFeasible: false } profit)
        {
            nodes.Add(new RecipeTreeNode("O cálculo de lucro não gerou uma fábrica", profit.Message, IsWarning: true));
        }
        if (ActiveLayout is { } layout && (layout.Placeables.Count > 0 || layout.Routes.Count > 0))
            nodes.Add(builder.DescribeLayout(layout));
        return nodes;
    }

    public PlotProfitReport ComputePlotProfitSnapshot(
        PlotProfitRequest request,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null)
    {
        if (request.MinimumActiveMachines.Count == 0)
            request = request with { MinimumActiveMachines = MinimumActiveMachines };
        return _plotProfitOptimizer.OptimizeForMaxProfit(Catalog, request, BuildSpace, Ruleset, placementOptions,
            routingOptions ?? BuildDefaultRoutingOptions(), Physics, request.MinimumActiveMachines.Count == 0 ? null : ActiveLayout);
    }

    public void ApplyPlotProfitReport(PlotProfitReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        LastPlotProfitReport = report;
        LastReport = report.OptimizationReport;
        if (report.IsFeasible && report.OptimizationReport is { IsFullyValid: true } optimization)
            ApplyValidLayout(optimization);

        Notify(report.IsFeasible
            ? $"Máx. Lucro: ${report.ActualNetProfitPerMinute:N1}/min | {report.ModuleCopiesPlaced}x módulos | Gasto: ${report.TotalMoneySpent:N0}"
            : report.Message);
    }

    public void ApplyOptimizationReport(FullOptimizationReport report, bool markAsUnsaved = true)
    {
        ArgumentNullException.ThrowIfNull(report);
        LastPlotProfitReport = null;
        LastReport = report;
        if (report.IsFullyValid)
            ApplyValidLayout(report, markAsUnsaved);

        string msg = report.IsFullyValid
            ? $"Otimização válida! {report.Layout!.Placeables.Count} máquinas, {report.Routing!.Routes.Count} rotas, {report.Routing.JunctionCells.Count} junções."
            : report.Production.IsMathematicallyOptimal
                ? "O layout proposto ficou incompleto. Consulte os problemas no resultado. O layout anterior foi preservado."
                : report.Production.Message;

        Notify(msg);
    }

    private void ApplyValidLayout(FullOptimizationReport report, bool markAsUnsaved = true)
    {
        ActiveLayout = report.Layout;
        SyncAutoAnchorsFromLayout(report.Layout);
        LatestValidation = report.Validation;
        SelectedEntityId = null;
        History.Clear();
        HasUnsavedChanges |= markAsUnsaved;
    }

    // --------------------------------------------------------------------------
    // CONSTRUÇÃO E EDIÇÃO MANUAL NA PLOT (COM UNDO / REDO)
    // --------------------------------------------------------------------------

    public void SelectEntity(string? entityId) => SelectMapElement(entityId);

    public void SelectMapElement(string? entityId, GridCoord3D? routeCell = null, bool toggle = false)
    {
        if (toggle && entityId is not null)
        {
            if (_selectedMapEntities.Add(entityId)) _selectedEntityId ??= entityId;
            else if (_selectedMapEntities.Remove(entityId) && string.Equals(_selectedEntityId, entityId, StringComparison.OrdinalIgnoreCase))
                _selectedEntityId = _selectedMapEntities.FirstOrDefault();
        }
        else SelectedEntityId = entityId;
        SelectedRouteCell = entityId is null ? routeCell : null;
        StateChanged?.Invoke();
    }

    public bool TryPlaceManualMachine(
        string machineId,
        GridCoord3D origin,
        int rotationQuarterTurns = 0,
        string? assignedRecipeId = null)
    {
        if (string.IsNullOrWhiteSpace(machineId) || !Catalog.Machines.TryGetValue(TagSet.NormalizeId(machineId), out var def))
        {
            StatusMessage?.Invoke($"Máquina '{machineId}' não encontrada no catálogo.");
            return false;
        }

        ActiveLayout ??= new FactoryLayout(BuildSpace, Ruleset, Physics);
        if (def.MaxCountPerPlot.HasValue &&
            ActiveLayout.Placeables.Values.OfType<MachineInstance>()
                .Count(m => string.Equals(m.Definition.Id, def.Id, StringComparison.OrdinalIgnoreCase)) >= def.MaxCountPerPlot.Value)
        {
            StatusMessage?.Invoke($"Limite da plot atingido para {def.DisplayName} ({def.MaxCountPerPlot.Value}).");
            return false;
        }

        int idx = 1;
        string instId;
        do { instId = $"manual-{def.Id}#{idx++}"; }
        while (ActiveLayout.Placeables.ContainsKey(instId));

        if (string.IsNullOrWhiteSpace(assignedRecipeId))
            assignedRecipeId = Catalog.Recipes.Values.FirstOrDefault(r => r.CanRunIn(def))?.Id;

        var instance = new MachineInstance(instId, def, origin, rotationQuarterTurns, assignedRecipeId);
        var check = Ruleset.ValidatePlacement(instance, ActiveLayout.Space);
        if (!check.IsValid)
        {
            StatusMessage?.Invoke(check.Reason ?? "Posição inválida na plot.");
            return false;
        }

        foreach (var v in instance.GetOccupiedWorldVoxels())
        {
            if (ActiveLayout.IsCellOccupiedByPlaceable(v))
            {
                StatusMessage?.Invoke($"Colisão em {v}: célula já ocupada por outra máquina.");
                return false;
            }
        }

        History.Execute(new AddPlaceableCommand(ActiveLayout, instance));
        SelectedEntityId = instance.InstanceId;
        SelectedRouteCell = null;
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify($"Inserida '{instance.InstanceId}' em {origin}.");
        return true;
    }

    public bool TryRemoveSelected()
    {
        if (ActiveLayout is null) return false;
        if (_selectedMapEntities.Count > 1) return RemoveMapSelection();
        if (string.IsNullOrEmpty(SelectedEntityId))
            return SelectedRouteCell.HasValue && TryRemoveTransportAt(SelectedRouteCell.Value);
        if (!ActiveLayout.Placeables.TryGetValue(SelectedEntityId, out var entity))
        {
            if (RemoveFixedAnchor(SelectedEntityId)) { SelectedEntityId = null; StateChanged?.Invoke(); return true; }
            return false;
        }

        History.Execute(new RemovePlaceableCommand(ActiveLayout, entity));
        SelectedEntityId = null;
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify($"Removida '{entity.InstanceId}' da plot (Ctrl+Z desfaz).");
        return true;
    }

    public bool TryMoveSelected(GridCoord3D delta)
    {
        if (ActiveLayout is null) return false;
        if (_selectedMapEntities.Count > 1) return TransformMapSelection(delta);
        if (string.IsNullOrEmpty(SelectedEntityId))
            return SelectedRouteCell.HasValue && TryTransformSelectedManualTransport(delta, 0);
        if (!ActiveLayout.Placeables.TryGetValue(SelectedEntityId, out var entity))
            return TryMoveAnchor(SelectedEntityId, delta);

        var newOrigin = entity.Origin + delta;
        if (!CanTransformMachine(entity, newOrigin, entity.RotationQuarterTurns)) return false;

        History.Execute(new MoveEntityCommand(ActiveLayout, entity, newOrigin));
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify($"Movido '{entity.InstanceId}' para {newOrigin}.");
        return true;
    }

    public bool TryRotateSelected(int quarterTurns = 1)
    {
        if (ActiveLayout is null) return false;
        if (_selectedMapEntities.Count > 1) return TransformMapSelection(GridCoord3D.Zero, quarterTurns);
        if (string.IsNullOrEmpty(SelectedEntityId))
            return SelectedRouteCell.HasValue && TryTransformSelectedManualTransport(null, quarterTurns);
        if (!ActiveLayout.Placeables.TryGetValue(SelectedEntityId, out var entity))
            return TryRotateAnchor(SelectedEntityId, quarterTurns);

        if (!CanTransformMachine(entity, entity.Origin, entity.RotationQuarterTurns + quarterTurns)) return false;
        History.Execute(new RotateEntityCommand(ActiveLayout, entity, quarterTurns));
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify($"Rotacionado '{entity.InstanceId}' ({entity.RotationQuarterTurns * 90}°).");
        return true;
    }

    private bool CanTransformMachine(IPlaceable entity, GridCoord3D origin, int rotation)
    {
        if (ActiveLayout is not { } layout || entity is not MachineInstance machine) return false;
        var candidate = new MachineInstance(machine.InstanceId, machine.Definition, origin, rotation,
            additionalRecipeIds: machine.AssignedRecipeIds);
        if (CanTransformMachine(layout, candidate, out string? reason)) return true;
        StatusMessage?.Invoke(reason!);
        return false;
    }

    private bool CanTransformMachine(FactoryLayout layout, MachineInstance candidate, out string? reason)
    {
        var rules = Ruleset.ValidatePlacement(candidate, layout.Space);
        var voxels = candidate.GetOccupiedWorldVoxels().ToArray();
        bool blocked = voxels.Any(cell => layout.Space.IsCellOccupiedByAnchor(cell) ||
            layout.GetPlaceableIdsAt(cell).Any(id => id != candidate.InstanceId) ||
            layout.GetRouteIdsAt(cell).Any(id => layout.Routes[id].Cells.Any(segment => segment.Cell == cell &&
                (segment.Kind != TransportSegmentKind.MachineBypass || segment.PieceId != candidate.InstanceId))));
        bool needsSupport = Ruleset is Voxel3DRuleset { RequireGroundOrSupport: true } &&
            candidate.Definition.RequiresFloorSupport && candidate.Bounds.Min.Y > 0;
        bool supported = !needsSupport || voxels.Any(cell => cell.Y == candidate.Bounds.Min.Y &&
            (layout.Space.HasPlatformSupportAt(cell) || layout.GetPlaceableIdsAt(cell.Step(Direction3D.Down))
                .Any(id => id != candidate.InstanceId)));

        reason = rules.IsValid && !blocked && supported ? null :
            rules.Reason ?? (blocked ? "Posição ocupada por máquina, âncora ou transporte."
                : "A máquina precisa de apoio abaixo da base.");
        return reason is null;
    }

    public bool Undo()
    {
        if (ActiveLayout is null) return false;
        try { if (!History.Undo()) return false; }
        catch (InvalidOperationException ex) { StatusMessage?.Invoke(ex.Message); return false; }
        BuildSpace = ActiveLayout.Space;
        PruneMapSelection();
        if (SelectedRouteCell.HasValue && !ActiveLayout.IsCellOccupiedByRoute(SelectedRouteCell.Value))
            SelectedRouteCell = null;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        HasUnsavedChanges = true;
        Notify("Ação desfeita (Undo).");
        return true;
    }

    public bool Redo()
    {
        if (ActiveLayout is null) return false;
        try { if (!History.Redo()) return false; }
        catch (InvalidOperationException ex) { StatusMessage?.Invoke(ex.Message); return false; }
        BuildSpace = ActiveLayout.Space;
        PruneMapSelection();
        if (SelectedRouteCell.HasValue && !ActiveLayout.IsCellOccupiedByRoute(SelectedRouteCell.Value))
            SelectedRouteCell = null;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        HasUnsavedChanges = true;
        Notify("Ação refeita (Redo).");
        return true;
    }

    private void PruneMapSelection()
    {
        _selectedMapEntities.RemoveWhere(id => ActiveLayout?.Placeables.ContainsKey(id) != true &&
            !BuildSpace.FixedAnchors.Any(anchor => string.Equals(anchor.InstanceId, id, StringComparison.OrdinalIgnoreCase)));
        if (_selectedEntityId is { } primary && !_selectedMapEntities.Contains(primary))
            _selectedEntityId = _selectedMapEntities.FirstOrDefault();
    }

public bool TryPlaceManualTransport(
        string pieceId,
        GridCoord3D origin,
        Direction3D heading = Direction3D.East)
    {
        if (string.IsNullOrWhiteSpace(pieceId) ||
            !Catalog.TransportPieces.TryGetValue(TagSet.NormalizeId(pieceId), out var piece))
        {
            StatusMessage?.Invoke($"Peça de transporte '{pieceId}' não encontrada no catálogo.");
            return false;
        }

        ActiveLayout ??= new FactoryLayout(BuildSpace, Ruleset, Physics);
        if (!ActiveLayout.Ruleset.Is3D && origin.Y != 0)
        {
            StatusMessage?.Invoke("No modo 2D não é possível inserir transporte acima do andar Y=0.");
            return false;
        }

        if (heading.IsVertical()) heading = Direction3D.East;
        bool headingAdjusted = false;
        if (piece.AllowedHeadings.Count > 0 && !piece.AllowedHeadings.Contains(heading))
        {
            heading = piece.AllowedHeadings[0];
            headingAdjusted = true;
        }
        var (pieceOrigin, worldCells) = ComputeAnchoredTransportCells(piece, origin, heading);
        if (worldCells.Count == 0)
        {
            StatusMessage?.Invoke($"A peça '{piece.DisplayName}' não possui células válidas.");
            return false;
        }

        if (!ValidateTransportCellsFree(ActiveLayout, worldCells, ignoreNetId: null, out string reason))
        {
            StatusMessage?.Invoke(reason);
            return false;
        }

        int idx = 1;
        string netId;
        do { netId = $"manual-transport:{piece.Id}#{idx++}"; }
        while (ActiveLayout.Routes.ContainsKey(netId));

        string itemId = Catalog.Items.Values
            .FirstOrDefault(it => string.Equals(it.ChannelId, piece.ChannelId, StringComparison.OrdinalIgnoreCase))?.Id
            ?? "manual";

        var route = BuildManualTransportRoute(netId, itemId, piece, pieceOrigin, heading, worldCells, ActiveLayout);
        History.Execute(new ReplaceRoutesCommand(
            ActiveLayout,
            Array.Empty<TransportRoute>(),
            [route],
            $"Inserir transporte '{piece.DisplayName}' em {origin}"));

        SelectedEntityId = null;
        SelectedRouteCell = worldCells[0];
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify(headingAdjusted
            ? $"Inserido transporte '{piece.DisplayName}' em {origin} (orientação ajustada para {heading}, única permitida)."
            : $"Inserido transporte '{piece.DisplayName}' em {origin} ({heading}).");
        return true;
    }

    public bool TryRemoveTransportAt(GridCoord3D cell)
    {
        if (ActiveLayout is null) return false;
        var routeIds = ActiveLayout.GetRouteIdsAt(cell).ToList();
        if (routeIds.Count == 0) return false;

        TransportCell? anchorSeg = null;
        foreach (var rid in routeIds)
        {
            if (ActiveLayout.Routes.TryGetValue(rid, out var r))
            {
                var seg = r.Cells.FirstOrDefault(c => c.Cell == cell);
                if (seg.Cell == cell)
                {
                    anchorSeg = seg;
                    break;
                }
            }
        }

        bool matchByPhysicalPiece = anchorSeg is { PieceId: not null, PieceOrigin: not null, PieceHeading: not null };
        var before = new List<TransportRoute>();
        var after = new List<TransportRoute>();

        foreach (var rid in routeIds)
        {
            if (!ActiveLayout.Routes.TryGetValue(rid, out var route)) continue;
            before.Add(route);

            if (rid.StartsWith("manual-transport:", StringComparison.OrdinalIgnoreCase))
                continue;

            var kept = route.Cells.Where(seg =>
                matchByPhysicalPiece
                    ? !(string.Equals(seg.PieceId, anchorSeg!.Value.PieceId, StringComparison.OrdinalIgnoreCase) &&
                        seg.PieceOrigin == anchorSeg.Value.PieceOrigin &&
                        seg.PieceHeading == anchorSeg.Value.PieceHeading)
                    : seg.Cell != cell).ToList();

            if (kept.Count > 0)
            {
                after.Add(new TransportRoute(
                    route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                    route.SourcePort, route.TargetPort, kept, route.TotalCost,
                    isDirectCoupling: false, customChannelId: route.CustomChannelId, package: route.Package));
            }
        }

        if (before.Count == 0) return false;

        History.Execute(new ReplaceRoutesCommand(ActiveLayout, before, after, $"Remover transporte em {cell}"));
        SelectedRouteCell = null;
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        string label = anchorSeg?.PieceId ?? "transporte";
        Notify($"Removido '{label}' em {cell} (Ctrl+Z desfaz).");
        return true;
    }

    public string? GetTransportFilteredItemAt(GridCoord3D cell, out bool isFilterPiece)
    {
        isFilterPiece = false;
        if (ActiveLayout is null) return null;
        foreach (var rid in ActiveLayout.GetRouteIdsAt(cell))
        {
            if (!ActiveLayout.Routes.TryGetValue(rid, out var route)) continue;
            var seg = route.Cells.FirstOrDefault(c => c.Cell == cell && c.Kind != TransportSegmentKind.MachineBypass);
            if (seg.PieceId is null || !Catalog.TransportPieces.TryGetValue(seg.PieceId, out var piece) || !piece.IsFilter)
                continue;
            isFilterPiece = true;
            return seg.FilteredItemId;
        }
        return null;
    }

    public bool TrySetTransportFilteredItem(GridCoord3D cell, string? itemId)
    {
        if (ActiveLayout is null) return false;
        string? normalizedItem = string.IsNullOrWhiteSpace(itemId) ? null : TagSet.NormalizeId(itemId);
        if (normalizedItem is not null && !Catalog.Items.ContainsKey(normalizedItem))
        {
            StatusMessage?.Invoke($"Item '{itemId}' não encontrado no catálogo.");
            return false;
        }

        TransportCell? anchorSeg = null;
        foreach (var rid in ActiveLayout.GetRouteIdsAt(cell))
        {
            if (!ActiveLayout.Routes.TryGetValue(rid, out var route)) continue;
            var seg = route.Cells.FirstOrDefault(c => c.Cell == cell && c.Kind != TransportSegmentKind.MachineBypass);
            if (seg.PieceId is null || !Catalog.TransportPieces.TryGetValue(seg.PieceId, out var piece) || !piece.IsFilter)
                continue;
            anchorSeg = seg;
            break;
        }

        if (anchorSeg is not { PieceId: { } targetPieceId } targetSeg)
        {
            StatusMessage?.Invoke("A célula selecionada não pertence a um container de filtro.");
            return false;
        }

        var before = new List<TransportRoute>();
        var after = new List<TransportRoute>();
        foreach (var route in ActiveLayout.Routes.Values)
        {
            bool changed = false;
            var nextCells = new List<TransportCell>(route.Cells.Count);
            foreach (var c in route.Cells)
            {
                bool sameInst = c.Kind != TransportSegmentKind.MachineBypass &&
                    string.Equals(c.PieceId, targetPieceId, StringComparison.OrdinalIgnoreCase) &&
                    c.PieceOrigin == targetSeg.PieceOrigin &&
                    c.PieceHeading == targetSeg.PieceHeading &&
                    (targetSeg.PieceOrigin.HasValue || c.Cell == targetSeg.Cell);
                if (sameInst && !string.Equals(c.FilteredItemId, normalizedItem, StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                    nextCells.Add(c with { FilteredItemId = normalizedItem });
                }
                else
                {
                    nextCells.Add(c);
                }
            }
            if (!changed) continue;
            before.Add(route);
            after.Add(new TransportRoute(
                route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                route.SourcePort, route.TargetPort, nextCells, route.TotalCost,
                route.IsDirectCoupling, route.CustomChannelId, route.PlacedObjectCount, route.Package));
        }

        if (before.Count == 0) return false;

        string label = normalizedItem ?? "Automático (1º item)";
        History.Execute(new ReplaceRoutesCommand(ActiveLayout, before, after, $"Configurar filtro '{label}' em {cell}"));
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify($"Filtro em {cell} configurado para: {label}.");
        return true;
    }

    private bool TryTransformSelectedManualTransport(GridCoord3D? delta, int rotateQuarterTurns)
    {
        if (ActiveLayout is null || !SelectedRouteCell.HasValue) return false;
        var cell = SelectedRouteCell.Value;
        string? manualId = ActiveLayout.GetRouteIdsAt(cell)
            .FirstOrDefault(id => id.StartsWith("manual-transport:", StringComparison.OrdinalIgnoreCase));

        if (manualId is null || !ActiveLayout.Routes.TryGetValue(manualId, out var route) || route.Cells.Count == 0)
        {
            StatusMessage?.Invoke("Apenas peças de transporte inseridas manualmente podem ser movidas ou giradas; remova-a ou clique em Rotas.");
            return false;
        }

        var firstSeg = route.Cells[0];
        if (firstSeg.PieceId is null || !Catalog.TransportPieces.TryGetValue(firstSeg.PieceId, out var piece))
            return false;

        var curMin = new GridCoord3D(
            route.Cells.Min(c => c.Cell.X),
            route.Cells.Min(c => c.Cell.Y),
            route.Cells.Min(c => c.Cell.Z));

        var newOrigin = delta.HasValue ? curMin + delta.Value : curMin;
        if (!ActiveLayout.Ruleset.Is3D && newOrigin.Y != 0)
        {
            StatusMessage?.Invoke("No modo 2D não é possível mover transporte no eixo vertical Y.");
            return false;
        }

        var curHeading = firstSeg.PieceHeading ?? Direction3D.East;
        if (curHeading.IsVertical()) curHeading = Direction3D.East;
        var newHeading = curHeading;
        if (rotateQuarterTurns != 0)
        {
            if (piece.AllowedHeadings.Count == 1)
            {
                StatusMessage?.Invoke($"A peça '{piece.DisplayName}' possui orientação fixa ({piece.AllowedHeadings[0]}) no mapa.");
                return false;
            }
            if (piece.AllowedHeadings.Count > 1)
            {
                int step = rotateQuarterTurns > 0 ? 1 : -1;
                var candidateHeading = curHeading;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    candidateHeading = candidateHeading.RotateClockwiseY(step);
                    if (piece.AllowedHeadings.Contains(candidateHeading))
                    {
                        newHeading = candidateHeading;
                        break;
                    }
                }
            }
            else
            {
                newHeading = curHeading.RotateClockwiseY(rotateQuarterTurns);
            }
        }

        var (pieceOrigin, newCells) = ComputeAnchoredTransportCells(piece, newOrigin, newHeading);
        if (!ValidateTransportCellsFree(ActiveLayout, newCells, ignoreNetId: route.NetId, out string reason))
        {
            StatusMessage?.Invoke(reason);
            return false;
        }

        var updated = BuildManualTransportRoute(route.NetId, route.ItemId, piece, pieceOrigin, newHeading, newCells, ActiveLayout);
        History.Execute(new ReplaceRoutesCommand(
            ActiveLayout,
            [route],
            [updated],
            delta.HasValue
                ? $"Mover transporte '{piece.DisplayName}' para {newOrigin}"
                : $"Girar transporte '{piece.DisplayName}' ({newHeading})"));

        SelectedRouteCell = newCells[0];
        HasUnsavedChanges = true;
        LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        Notify(delta.HasValue
            ? $"Movido '{piece.DisplayName}' para {newOrigin}."
            : $"Girado '{piece.DisplayName}' ({newHeading}).");
        return true;
    }

    public static (GridCoord3D PieceOrigin, List<GridCoord3D> WorldCells) ComputeAnchoredTransportCells(
        TransportPieceDef piece,
        GridCoord3D targetMinCorner,
        Direction3D heading)
    {
        var zeroCells = piece.ProjectSweptCells(GridCoord3D.Zero, heading);
        if (zeroCells.Count == 0)
            return (targetMinCorner, zeroCells);

        int minX = zeroCells.Min(c => c.X);
        int minY = zeroCells.Min(c => c.Y);
        int minZ = zeroCells.Min(c => c.Z);
        var pieceOrigin = new GridCoord3D(
            targetMinCorner.X - minX,
            targetMinCorner.Y - minY,
            targetMinCorner.Z - minZ);
        return (pieceOrigin, piece.ProjectSweptCells(pieceOrigin, heading));
    }

    public static TransportRoute BuildManualTransportRoute(
        string netId,
        string itemId,
        TransportPieceDef piece,
        GridCoord3D pieceOrigin,
        Direction3D heading,
        IReadOnlyList<GridCoord3D> worldCells,
        FactoryLayout? layout = null)
    {
        var outputByCell = new Dictionary<GridCoord3D, (int Index, Direction3D Face)>();
        bool hasExplicitOutputs = piece.Connections is { Outputs.Count: > 0 };
        int primary = 0;
        var lastCell = worldCells[^1];
        var exitFace = heading;
        if (hasExplicitOutputs)
        {
            var outputs = piece.Connections!.Outputs;
            // A peça manual ainda não tem um destino roteado. Use a primeira
            // saída da orientação atual como referência, mantendo as demais faces.
            var order = layout is null ? Enumerable.Range(0, outputs.Count) : TransportTopology.OrderTransportOutputs(layout, piece, heading);
            primary = order.First();
            lastCell = pieceOrigin + TransportPieceDef.OrientOffset(outputs[primary].ExitCell, heading);
            exitFace = TransportPieceDef.OrientFace(outputs[primary].Face, heading);
            foreach (int oi in order)
            {
                var outCell = pieceOrigin + TransportPieceDef.OrientOffset(outputs[oi].Cell, heading);
                var outFace = TransportPieceDef.OrientFace(outputs[oi].Face, heading);
                outputByCell.TryAdd(outCell, (oi, outFace));
            }
        }

        var cells = new List<TransportCell>(worldCells.Count);
        var entryCell = worldCells[0];
        for (int i = 0; i < worldCells.Count; i++)
        {
            var c = worldCells[i];
            int? outputIndex = null;
            var outDir = heading;
            if (hasExplicitOutputs)
            {
                if (outputByCell.TryGetValue(c, out var matched))
                {
                    outputIndex = matched.Index;
                    outDir = matched.Face;
                }
                else
                {
                    outputIndex = primary;
                }
            }

            cells.Add(new TransportCell(
                c, heading, outDir, piece.Channel, piece.SegmentKind, piece.Id,
                piece.CustomChannelId, pieceOrigin, piece.ObjectCount, heading,
                outputIndex, entryCell, heading, null, null, null));
        }

        double rate = double.IsFinite(piece.MaxRatePerSecond)
            ? System.Math.Min(0.001, System.Math.Max(1e-6, piece.MaxRatePerSecond * 0.5))
            : 0.001;
        var srcPort = new WorldPort(
            new PortDef("manual-in", GridCoord3D.Zero, heading, PortDirection.Output, piece.Channel, customChannelId: piece.CustomChannelId),
            entryCell.Step(heading.Opposite()), heading);
        var dstPort = new WorldPort(
            new PortDef("manual-out", GridCoord3D.Zero, exitFace.Opposite(), PortDirection.Input, piece.Channel, customChannelId: piece.CustomChannelId),
            lastCell.Step(exitFace), exitFace.Opposite());

        return new TransportRoute(
            netId, itemId, piece.Channel, rate, srcPort, dstPort, cells, piece.RoutingCost,
            isDirectCoupling: false, customChannelId: piece.CustomChannelId);
    }

    private static bool ValidateTransportCellsFree(
        FactoryLayout layout,
        IReadOnlyList<GridCoord3D> worldCells,
        string? ignoreNetId,
        out string reason)
    {
        for (int i = 0; i < worldCells.Count; i++)
        {
            var c = worldCells[i];
            if (!layout.Space.Contains(c))
            {
                reason = $"Posição inválida em {c}: fora da área permitida da plot.";
                return false;
            }
            if (layout.Space.IsCellOccupiedByAnchor(c))
            {
                reason = $"Colisão em {c}: célula ocupada por uma âncora fixa.";
                return false;
            }
            if (layout.IsCellOccupiedByPlaceable(c))
            {
                reason = $"Colisão em {c}: célula já ocupada por uma máquina.";
                return false;
            }
            foreach (var existingId in layout.GetRouteIdsAt(c))
            {
                if (!string.Equals(existingId, ignoreNetId, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Colisão em {c}: célula já ocupada por outro transporte.";
                    return false;
                }
            }
        }
        reason = string.Empty;
        return true;
    }

    public RoutingResult? ReRouteActiveLayout(RoutingOptions? options = null)
    {
        if (ActiveLayout is not { } layout) return null;
        var before = layout.Routes.Values.ToArray();
        var manual = before.Where(route => route.NetId.StartsWith("manual-transport:", StringComparison.OrdinalIgnoreCase)).ToArray();
        var routingSpace = new BuildSpace(layout.Space.AllowedRegions, layout.Space.BlockedRegions.Concat(
            manual.SelectMany(route => route.Cells).Select(cell => new BoundingBox3D(cell.Cell, GridCoord3D.One))),
            layout.Space.FixedAnchors, layout.Space.Platforms);
        var working = new FactoryLayout(routingSpace, Ruleset, Physics);
        foreach (var entity in layout.Placeables.Values) working.AddPlaceable(entity);

        var effectiveOptions = options ?? BuildDefaultRoutingOptions();
        RoutingResult result;
        var pickups = before.Where(route => route.IsSidePickup).ToArray();
        if (pickups.Length == 0 && LastReport is { IsFullyValid: true } report)
        {
            var byRecipe = layout.Placeables.Values.OfType<MachineInstance>()
                .SelectMany(machine => machine.AssignedRecipeIds.Select(id => (id, machine)))
                .GroupBy(pair => pair.id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<MachineInstance>)group.Select(pair => pair.machine).ToArray(),
                    StringComparer.OrdinalIgnoreCase);
            var (planRoutes, notes) = FlowPortMatcher.RouteProduction(Catalog, report.Production, byRecipe, working, effectiveOptions, _router,
                includeSurplus: LastPlotProfitReport is null);
            if (notes.Count > 0)
            {
                StatusMessage?.Invoke(notes[0]);
                return planRoutes;
            }
            result = planRoutes;
        }
        else
        {
            var ports = TransportTopology.BuildPortLookup(layout).Values.SelectMany(group => group).DistinctBy(port => port.Key).ToDictionary(port => port.Key);
            var nets = new List<RouteNetRequest>();
            foreach (var route in before.Except(manual).Except(pickups))
            {
                if (!ports.TryGetValue(route.SourcePort.Key, out var from) || !ports.TryGetValue(route.TargetPort.Key, out var to))
                {
                    StatusMessage?.Invoke($"A rota '{route.NetId}' perdeu uma porta. Otimize a fábrica para recalcular as ligações.");
                    return null;
                }
                nets.Add(new RouteNetRequest(route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond, from, to,
                    route.CustomChannelId, Catalog.Items.GetValueOrDefault(route.ItemId)?.Tags, route.Package));
            }
            if (nets.Count == 0)
            {
                StatusMessage?.Invoke("A fábrica não tem rotas conectadas para recalcular.");
                return null;
            }
            result = _router.RouteAll(working, nets, effectiveOptions);
        }
        if (!result.CongestionResolved)
        {
            StatusMessage?.Invoke("As peças cadastradas não atenderam a todos os fluxos. As rotas anteriores foram preservadas.");
            return result;
        }

        working.UpdateSpace(layout.Space);
        foreach (var route in result.Routes.Concat(manual)) working.SetRoute(route);
        if (pickups.Length > 0)
        {
            // Retiradas dependem do trajeto da esteira e não são novas saídas do produtor.
            SidePickupPlanner.Connect(working, Catalog, effectiveOptions.TransportPieces ?? ActiveTransportPieces);
            if (pickups.Any(previous => !working.Routes.TryGetValue(previous.NetId, out var replacement) ||
                !replacement.IsSidePickup || replacement.ItemId != previous.ItemId))
            {
                StatusMessage?.Invoke("A nova esteira não alcança todas as retiradas laterais. As rotas anteriores foram preservadas.");
                return null;
            }
            result = new RoutingResult(result.NegotiationIterations, result.RemainingConflicts,
                working.Routes.Values.Except(manual).ToArray(), result.FailedNetIds, result.JunctionCells);
        }
        var validated = _validator.Validate(working, Catalog.TransportPieces.Values, Catalog);
        if (!validated.IsValid)
        {
            StatusMessage?.Invoke(validated.Errors[0].Message);
            return null;
        }

        History.Execute(new ReplaceRoutesCommand(layout, before, working.Routes.Values.ToArray(), "Re-rotear fábrica"));
        HasUnsavedChanges = true;
        LatestValidation = validated;
        Notify($"Re-roteamento concluído com {result.Routes.Count} rotas.");
        return result;
    }

private void SyncAutoAnchorsFromLayout(FactoryLayout? layout)
    {
        if (layout is null || !BuildSpace.HasAutoPlacedAnchors) return;
        BuildSpace = BuildSpace.WithReplacedAnchors(layout.Space.FixedAnchors);
    }

    private void RebuildActiveLayoutPreservingEntities()
    {
        var previous = ActiveLayout;
        var nextLayout = new FactoryLayout(BuildSpace, Ruleset, Physics);

        if (previous is not null)
        {
            foreach (var p in previous.Placeables.Values)
                nextLayout.AddPlaceable(p);
            foreach (var r in previous.Routes.Values)
                nextLayout.SetRoute(r);
        }

        ActiveLayout = nextLayout;
        LatestValidation = _validator.Validate(nextLayout, Catalog.TransportPieces.Values, Catalog);
    }

    private void SyncPresetTransportsIntoCatalog(IReadOnlyList<TransportPieceDef>? pieces)
    {
        if (pieces is null || Catalog.TransportPieces.Count > 0) return;
        foreach (var p in pieces)
            Catalog.RegisterTransportPiece(p);
    }

    private void Notify(string message)
    {
        StatusMessage?.Invoke(message);
        StateChanged?.Invoke();
    }
    public string ExportFactorySnapshot() =>
        FactorySnapshotExporter.Export(ActiveLayout, LastReport, Physics);
}
