using System.Text.Json;
using System.Text.Json.Serialization;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Persistence;

public sealed class ProjectDocument
{
    public string ProjectName { get; }
    public FactoryCatalog Catalog { get; }
    public GameRuleset Ruleset { get; }
    public BuildSpace BuildSpace { get; }
    public BoundingBox3D BuildArea => BuildSpace.OverallBounds;
    public FactoryLayout? Layout { get; }
    public PhysicsConfig Physics { get; }
    public IReadOnlyList<ActiveMachineMinimum> MinimumActiveMachines { get; init; } = [];
    public IReadOnlyList<SavedTerrain> SavedTerrains { get; init; } = [];

    public ProjectDocument(
        string projectName,
        FactoryCatalog catalog,
        GameRuleset ruleset,
        BoundingBox3D buildArea,
        FactoryLayout? layout = null,
        PhysicsConfig? physics = null)
        : this(projectName, catalog, ruleset, BuildSpace.FromBox(buildArea), layout, physics)
    {
    }

    public ProjectDocument(
        string projectName,
        FactoryCatalog catalog,
        GameRuleset ruleset,
        BuildSpace buildSpace,
        FactoryLayout? layout = null,
        PhysicsConfig? physics = null)
    {
        ProjectName = string.IsNullOrWhiteSpace(projectName) ? "Projeto" : projectName.Trim();
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Ruleset = ruleset ?? throw new ArgumentNullException(nameof(ruleset));
        BuildSpace = buildSpace ?? throw new ArgumentNullException(nameof(buildSpace));
        Layout = layout;
        Physics = physics ?? PhysicsConfig.Default;
    }
}

public interface IProjectRepository
{
    string Serialize(ProjectDocument document);
    ProjectDocument Deserialize(string rawData);
    void SaveToFile(string filePath, ProjectDocument document);
    ProjectDocument LoadFromFile(string filePath);
}

public sealed class JsonProjectRepository : IProjectRepository
{
    private const int CurrentSchemaVersion = 7;
    internal static readonly JsonSerializerOptions SharedJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Serialize(ProjectDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(MapToDto(document), SharedJsonOptions);
    }

    public ProjectDocument Deserialize(string rawData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawData);
        var dto = JsonSerializer.Deserialize<ProjectFileDto>(rawData, SharedJsonOptions)
            ?? throw new InvalidDataException("Arquivo de projeto vazio ou inválido.");
        if (dto.SchemaVersion < 0 || dto.SchemaVersion > CurrentSchemaVersion)
            throw new InvalidDataException($"Versão de projeto {dto.SchemaVersion} incompatível com esta versão do aplicativo.");
        // Os campos opcionais e o fallback de BuildArea em MapFromDto completam os arquivos antigos.
        return MapFromDto(dto);
    }

    public void SaveToFile(string filePath, ProjectDocument document)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        // Grave ao lado do destino para trocar o arquivo inteiro sem truncar a versão anterior.
        string temporaryPath = Path.Combine(dir!, $".fopt-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, Serialize(document), new System.Text.UTF8Encoding(false));
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public ProjectDocument LoadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Arquivo de projeto não encontrado.", filePath);

        return Deserialize(File.ReadAllText(filePath));
    }

    private static ProjectFileDto MapToDto(ProjectDocument doc)
    {
        var rulesetDto = new RulesetDto
        {
            Name = doc.Ruleset.Name,
            Kind = !doc.Ruleset.Is3D ? "2d_grid" : (doc.Ruleset.SupportsFreefall ? "3d_freefall" : "3d_voxel"),
            MaxHeightY = doc.Ruleset is Voxel3DRuleset v3 ? v3.MaxHeightY : 1,
            RequireGroundOrSupport = doc.Ruleset is Voxel3DRuleset { RequireGroundOrSupport: true },
            Gravity = doc.Ruleset.Gravity
        };

        var physicsDto = new PhysicsDto
        {
            EnableBallisticArcs = doc.Physics.EnableBallisticArcs,
            BallisticLaunchSpeed = doc.Physics.BallisticLaunchSpeed,
            BallisticLaunchAngleDegrees = doc.Physics.BallisticLaunchAngleDegrees,
            BallisticArcCostMultiplier = doc.Physics.BallisticArcCostMultiplier,
            MaxBallisticDropCells = doc.Physics.MaxBallisticDropCells,
            MaxBeltRatePerSecond = double.IsFinite(doc.Physics.MaxBeltRatePerSecond) ? doc.Physics.MaxBeltRatePerSecond : null,
            MaxTotalObjects = doc.Physics.MaxTotalObjects,
            MaxDroppedItems = doc.Physics.MaxDroppedItems,
            BeltSpeedCellsPerSecond = doc.Physics.BeltSpeedCellsPerSecond,
            AllowMixedItemsOnLine = doc.Physics.AllowMixedItemsOnLine,
            AllowBackboardFreefall = doc.Physics.AllowBackboardFreefall,
            AllowDirectCoupling = doc.Physics.AllowDirectCoupling,
            FactoryRules = doc.Physics.FactoryRules?.ToList(),
            ObjectCapPenaltyWeight = doc.Physics.ObjectCapPenaltyWeight,
            InTransitItemPenaltyWeight = doc.Physics.InTransitItemPenaltyWeight
        };

        var spaceDto = MapBuildSpaceToDto(doc.BuildSpace);

        var channels = doc.Catalog.Channels.Values
            .OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ChannelDto
            {
                Id = c.Id,
                DisplayName = c.DisplayName,
                ColorHex = c.ColorHex,
                SupportsGravity = c.SupportsGravity,
                IsWireless = c.IsWireless
            }).ToList();

        var items = doc.Catalog.Items.Values
            .OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .Select(i => new ItemDto
            {
                Id = i.Id,
                DisplayName = i.DisplayName,
                Channel = i.Channel,
                CustomChannelId = i.CustomChannelId,
                UnitValue = i.UnitValue,
                ResourceValues = i.ResourceValues.Count > 0 ? new Dictionary<string, double>(i.ResourceValues, StringComparer.OrdinalIgnoreCase) : null,
                IsRawResource = i.IsRawResource,
                Package = i.Package,
                Tags = i.Tags.Values.OrderBy(t => t).ToList()
            }).ToList();

        var machines = doc.Catalog.Machines.Values
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Select(m => new MachineDto
            {
                Id = m.Id,
                DisplayName = m.DisplayName,
                Size = CoordDto.From(m.Size),
                SpeedMultiplier = m.SpeedMultiplier,
                PowerUsage = m.PowerUsage,
                PurchasePrice = m.PurchasePrice,
                IsPassThrough = m.IsPassThrough,
                RequiresFloorSupport = m.RequiresFloorSupport,
                Buffers = m.Buffers.Values.ToList(),
                InputPaths = m.InputPaths.Values.ToList(),
                OutputPriority = m.OutputPriority.ToList(),
                OutputDistribution = m.OutputDistribution,
                ColorHex = m.ColorHex,
                Paint = m.Paint.Select(entry => new VoxelPaint(entry.Key, entry.Value)).ToList(),
                MaxCountPerPlot = m.MaxCountPerPlot,
                SupportsMultiRecipePassThrough = m.SupportsMultiRecipePassThrough,
                ObjectCount = m.ObjectCount,
                OccupiedLocalVoxels = m.OccupiedLocalVoxels?.Select(CoordDto.From).ToList(),
                PassThrough = m.PassThrough is null ? null : new PassThroughDto
                {
                    Enabled = m.PassThrough.Enabled,
                    InputPortId = m.PassThrough.InputPortId,
                    OutputPortId = m.PassThrough.OutputPortId,
                    RequiresMultiInputSync = m.PassThrough.RequiresMultiInputSync,
                    StoresItemsInternally = m.PassThrough.StoresItemsInternally,
                    ProcessLocalVoxels = m.PassThrough.ProcessLocalVoxels.Select(CoordDto.From).ToList()
                },
                Tags = m.Tags.Values.OrderBy(t => t).ToList(),
                AllowedRecipesWhitelist = m.AllowedRecipes.Whitelist.ToList(),
                AllowedRecipesBlacklist = m.AllowedRecipes.Blacklist.ToList(),
                BuildCost = new Dictionary<string, double>(m.BuildCost),
                OperatingCosts = new Dictionary<string, double>(m.OperatingCosts),
                Ports = m.Ports.Select(MapPortToDto).ToList()
            }).ToList();

        var recipes = doc.Catalog.Recipes.Values
            .OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(r => new RecipeDto
            {
                Id = r.Id,
                DisplayName = r.DisplayName,
                DurationSeconds = r.DurationSeconds,
                MachineReference = r.MachineReference,
                ExtraPower = r.ExtraPower,
                Tags = r.Tags.Values.OrderBy(t => t).ToList(),
                Inputs = new Dictionary<string, double>(r.Inputs),
                InputPositions = r.InputPositions.ToList(),
                OutputPorts = new Dictionary<string, string>(r.OutputPorts),
                PreserveStacks = r.PreserveStacks,
                Outputs = new Dictionary<string, double>(r.Outputs),
                OperatingCosts = new Dictionary<string, double>(r.OperatingCosts),
                OperatingOutputs = new Dictionary<string, double>(r.OperatingOutputs)
            }).ToList();

        var transports = doc.Catalog.TransportPieces.Values
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(t => new TransportPieceDto
            {
                Id = t.Id,
                DisplayName = t.DisplayName,
                Tags = t.Tags.Values.ToList(),
                Channel = t.Channel,
                CustomChannelId = t.CustomChannelId,
                SegmentKind = t.SegmentKind,
                ExitLocalOffset = CoordDto.From(t.ExitLocalOffset),
                SweptLocalCells = t.SweptLocalCells.Select(CoordDto.From).ToList(),
                MaxRatePerSecond = double.IsFinite(t.MaxRatePerSecond) ? t.MaxRatePerSecond : null,
                MaxPackedRatePerSecond = t.MaxPackedRatePerSecond,
                MaxMixedRatePerSecond = t.MaxMixedRatePerSecond,
                StackSize = t.StackSize,
                BufferCapacity = t.BufferCapacity,
                TakeUnitsPerVolume = t.TakeUnitsPerVolume,
                FilterRetentionUnits = t.FilterRetentionUnits,
                ColorHex = t.ColorHex,
                Paint = t.Paint.Select(entry => new VoxelPaint(entry.Key, entry.Value)).ToList(),
                RoutingCost = t.RoutingCost,
                ObjectCount = t.ObjectCount,
                IsSplitter = t.IsSplitter,
                IsMerger = t.IsMerger,
                IsFilter = t.IsFilter,
                IsTeleporter = t.IsTeleporter,
                OutputRateCap = t.OutputRateCap,
                AllowsTurns = t.AllowsTurns,
                Connections = t.Connections,
                AllowedHeadings = t.AllowedHeadings.ToList(),
                BuildCost = new Dictionary<string, double>(t.BuildCost)
            }).ToList();

        var placed = new List<PlacedMachineDto>();
        var routes = new List<RouteDto>();

        if (doc.Layout is not null)
        {
            foreach (var inst in doc.Layout.Placeables.Values.OfType<MachineInstance>())
            {
                placed.Add(new PlacedMachineDto
                {
                    InstanceId = inst.InstanceId,
                    MachineId = inst.Definition.Id,
                    Origin = CoordDto.From(inst.Origin),
                    RotationQuarterTurns = inst.RotationQuarterTurns,
                    AssignedRecipeId = inst.AssignedRecipeId,
                    AssignedRecipeIds = inst.AssignedRecipeIds.ToList()
                });
            }

            foreach (var route in doc.Layout.Routes.Values)
            {
                routes.Add(new RouteDto
                {
                    NetId = route.NetId,
                    ItemId = route.ItemId,
                    Channel = route.Channel,
                    CustomChannelId = route.CustomChannelId,
                    RequiredRatePerSecond = route.RequiredRatePerSecond,
                    Package = route.Package,
                    TotalCost = route.TotalCost,
                    IsDirectCoupling = route.IsDirectCoupling,
                    PlacedObjectCount = route.PlacedObjectCount,
                    SourcePort = MapWorldPortToDto(route.SourcePort),
                    TargetPort = MapWorldPortToDto(route.TargetPort),
                    Cells = route.Cells.Select(c => new RouteCellDto
                    {
                        Cell = CoordDto.From(c.Cell),
                        IncomingDirection = c.IncomingDirection,
                        OutgoingDirection = c.OutgoingDirection,
                        Channel = c.Channel,
                        CustomChannelId = c.CustomChannelId,
                        Kind = c.Kind,
                        PieceId = c.PieceId,
                        PieceOrigin = c.PieceOrigin is { } origin ? CoordDto.From(origin) : null,
                        PieceObjectCount = c.PieceObjectCount,
                        PieceHeading = c.PieceHeading,
                        OutputIndex = c.OutputIndex,
                        PieceEntryCell = c.PieceEntryCell is { } entry ? CoordDto.From(entry) : null,
                        PieceEntryDirection = c.PieceEntryDirection,
                        MachineEntryPortId = c.MachineEntryPortId,
                        MachineExitPortId = c.MachineExitPortId,
                        UnitsPerVolume = c.UnitsPerVolume,
                        IsSidePickup = c.IsSidePickup,
                        FilteredItemId = c.FilteredItemId
                    }).ToList()
                });
            }
        }

        return new ProjectFileDto
        {
            SchemaVersion = CurrentSchemaVersion,
            ProjectName = doc.ProjectName,
            MinimumActiveMachines = doc.MinimumActiveMachines.Count == 0 ? null : doc.MinimumActiveMachines,
            SavedTerrains = doc.SavedTerrains.Count == 0 ? null : doc.SavedTerrains.Select(MapSavedTerrainToDto).ToList(),
            BuildAreaMin = CoordDto.From(doc.BuildArea.Min),
            BuildAreaSize = CoordDto.From(doc.BuildArea.Size),
            BuildSpace = spaceDto,
            Ruleset = rulesetDto,
            Physics = physicsDto,
            Channels = channels,
            Items = items,
            Machines = machines,
            Recipes = recipes,
            TransportPieces = transports,
            PlacedMachines = placed,
            Routes = routes
        };
    }

    private static ProjectDocument MapFromDto(ProjectFileDto dto)
    {
        BuildSpace space;
        if (dto.BuildSpace is { AllowedRegions.Count: > 0 })
        {
            space = MapBuildSpaceFromDto(dto.BuildSpace);
        }
        else
        {
            var areaMin = dto.BuildAreaMin?.ToCoord() ?? GridCoord3D.Zero;
            var areaSize = dto.BuildAreaSize?.ToCoord() ?? new GridCoord3D(16, 6, 12);
            space = BuildSpace.FromBox(new BoundingBox3D(areaMin, areaSize));
        }

        var r = dto.Ruleset ?? new RulesetDto();
        GameRuleset ruleset = r.Kind switch
        {
            "2d_grid" => new Grid2DRuleset(string.IsNullOrWhiteSpace(r.Name) ? "Grade 2D" : r.Name),
            "3d_freefall" => new Voxel3DRuleset(
                string.IsNullOrWhiteSpace(r.Name) ? "3D Queda Livre" : r.Name,
                maxHeightY: System.Math.Max(1, r.MaxHeightY),
                supportsFreefall: true,
                requireGroundOrSupport: r.RequireGroundOrSupport,
                gravity: r.Gravity > 0 ? r.Gravity : 9.81),
            _ => new Voxel3DRuleset(
                string.IsNullOrWhiteSpace(r.Name) ? "3D Voxel" : r.Name,
                maxHeightY: System.Math.Max(1, r.MaxHeightY),
                supportsFreefall: false,
                requireGroundOrSupport: r.RequireGroundOrSupport,
                gravity: r.Gravity > 0 ? r.Gravity : 9.81)
        };

        var physics = dto.Physics is null
            ? PhysicsConfig.Default
            : new PhysicsConfig(
                EnableBallisticArcs: dto.Physics.EnableBallisticArcs,
                BallisticLaunchSpeed: dto.Physics.BallisticLaunchSpeed > 0 ? dto.Physics.BallisticLaunchSpeed : 4.4,
                BallisticLaunchAngleDegrees: dto.Physics.BallisticLaunchAngleDegrees,
                BallisticArcCostMultiplier: dto.Physics.BallisticArcCostMultiplier > 0 ? dto.Physics.BallisticArcCostMultiplier : 0.65,
                MaxBeltRatePerSecond: dto.Physics.MaxBeltRatePerSecond ?? double.PositiveInfinity,
                MaxTotalObjects: dto.Physics.MaxTotalObjects,
                MaxDroppedItems: dto.Physics.MaxDroppedItems,
                BeltSpeedCellsPerSecond: dto.Physics.BeltSpeedCellsPerSecond > 0.05 ? dto.Physics.BeltSpeedCellsPerSecond : 4.0,
                AllowMixedItemsOnLine: dto.Physics.AllowMixedItemsOnLine,
                AllowBackboardFreefall: dto.Physics.AllowBackboardFreefall,
                ObjectCapPenaltyWeight: dto.Physics.ObjectCapPenaltyWeight >= 0 ? dto.Physics.ObjectCapPenaltyWeight : 0.25,
                InTransitItemPenaltyWeight: dto.Physics.InTransitItemPenaltyWeight >= 0 ? dto.Physics.InTransitItemPenaltyWeight : 0.04,
                AllowDirectCoupling: dto.Physics.AllowDirectCoupling,
                MaxBallisticDropCells: dto.Physics.MaxBallisticDropCells > 0 ? dto.Physics.MaxBallisticDropCells : PhysicsConfig.Default.MaxBallisticDropCells,
                FactoryRules: dto.Physics.FactoryRules);

        var catalog = new FactoryCatalog();

        foreach (var chDto in dto.Channels ?? new())
        {
            if (!string.IsNullOrWhiteSpace(chDto.Id))
                catalog.RegisterChannel(new ChannelDef(chDto.Id, chDto.DisplayName, chDto.ColorHex ?? "#E0AD33", chDto.SupportsGravity, chDto.IsWireless));
        }

        foreach (var itemDto in dto.Items ?? new())
        {
            catalog.RegisterItem(new ItemDef(
                itemDto.Id, itemDto.DisplayName, itemDto.Channel,
                itemDto.UnitValue, itemDto.Tags, itemDto.IsRawResource, itemDto.CustomChannelId, itemDto.Package, itemDto.ResourceValues));
        }

        foreach (var mDto in dto.Machines ?? new())
        {
            var ports = (mDto.Ports ?? new()).Select(MapPortFromDto).ToList();
            catalog.RegisterMachine(new MachineDef(
                mDto.Id,
                mDto.Size?.ToCoord() ?? GridCoord3D.One,
                mDto.DisplayName,
                mDto.SpeedMultiplier,
                mDto.PowerUsage,
                ports,
                mDto.BuildCost,
                mDto.Tags,
                new TagFilter(mDto.AllowedRecipesWhitelist, mDto.AllowedRecipesBlacklist),
                mDto.IsPassThrough,
                mDto.RequiresFloorSupport,
                mDto.OccupiedLocalVoxels?.Select(c => c.ToCoord()),
                mDto.PassThrough is null ? null : new PassThroughSpec(
                    mDto.PassThrough.InputPortId,
                    mDto.PassThrough.OutputPortId,
                    mDto.PassThrough.ProcessLocalVoxels?.Select(c => c.ToCoord()),
                    mDto.PassThrough.RequiresMultiInputSync,
                    mDto.PassThrough.StoresItemsInternally,
                    mDto.PassThrough.Enabled),
                mDto.PurchasePrice,
                mDto.OperatingCosts,
                mDto.MaxCountPerPlot,
                mDto.SupportsMultiRecipePassThrough,
                mDto.ObjectCount > 0 ? mDto.ObjectCount : 1,
                mDto.Buffers, mDto.InputPaths, mDto.OutputPriority, mDto.ColorHex, mDto.Paint, mDto.OutputDistribution));
        }

        foreach (var rDto in dto.Recipes ?? new())
        {
            catalog.RegisterRecipe(new RecipeDef(
                rDto.Id,
                rDto.DurationSeconds,
                rDto.MachineReference,
                rDto.Inputs,
                rDto.Outputs,
                rDto.DisplayName,
                rDto.ExtraPower,
                rDto.Tags,
                rDto.OperatingCosts,
                rDto.OperatingOutputs, rDto.InputPositions, rDto.OutputPorts, rDto.PreserveStacks));
        }

        foreach (var tDto in dto.TransportPieces ?? new())
        {
            var exit = tDto.ExitLocalOffset?.ToCoord() ?? new GridCoord3D(1, 0, 0);
            var swept = tDto.SweptLocalCells is { Count: > 0 }
                ? tDto.SweptLocalCells.Select(c => c.ToCoord())
                : new[] { exit };

            catalog.RegisterTransportPiece(new TransportPieceDef(
                tDto.Id,
                tDto.DisplayName ?? tDto.Id,
                tDto.Channel,
                tDto.SegmentKind,
                exit,
                swept,
                tDto.MaxRatePerSecond ?? double.PositiveInfinity,
                tDto.RoutingCost > 0 ? tDto.RoutingCost : 1.0,
                tDto.BuildCost,
                tDto.CustomChannelId,
                tDto.ObjectCount >= 0 ? tDto.ObjectCount : 1,
                tDto.IsSplitter,
                tDto.IsMerger,
                tDto.IsFilter,
                tDto.IsTeleporter,
                tDto.OutputRateCap,
                tDto.AllowsTurns,
                tDto.Connections,
                tDto.AllowedHeadings, tDto.MaxPackedRatePerSecond, tDto.MaxMixedRatePerSecond, tDto.ColorHex, tDto.StackSize, tDto.Paint, tDto.BufferCapacity, tDto.TakeUnitsPerVolume, tDto.Tags, tDto.FilterRetentionUnits));
        }

        var layout = new FactoryLayout(space, ruleset, physics);
        foreach (var pDto in dto.PlacedMachines ?? new())
        {
            if (catalog.Machines.TryGetValue(pDto.MachineId, out var machineDef))
            {
                layout.AddPlaceable(new MachineInstance(
                    pDto.InstanceId,
                    machineDef,
                    pDto.Origin?.ToCoord() ?? GridCoord3D.Zero,
                    pDto.RotationQuarterTurns,
                    pDto.AssignedRecipeId,
                    pDto.AssignedRecipeIds));
            }
        }

        foreach (var rtDto in dto.Routes ?? new())
        {
            if (rtDto.SourcePort is null || rtDto.TargetPort is null) continue;
            var cells = (rtDto.Cells ?? new()).Select(c => new TransportCell(
                c.Cell?.ToCoord() ?? GridCoord3D.Zero,
                c.IncomingDirection,
                c.OutgoingDirection,
                c.Channel,
                c.Kind,
                c.PieceId,
                c.CustomChannelId,
                c.PieceOrigin?.ToCoord(),
                c.PieceObjectCount, c.PieceHeading, c.OutputIndex,
                c.PieceEntryCell?.ToCoord(), c.PieceEntryDirection, c.MachineEntryPortId, c.MachineExitPortId,
                c.UnitsPerVolume is > 0 ? c.UnitsPerVolume : null, c.IsSidePickup, c.FilteredItemId)).ToList();

            layout.SetRoute(new TransportRoute(
                rtDto.NetId,
                rtDto.ItemId,
                rtDto.Channel,
                rtDto.RequiredRatePerSecond,
                MapWorldPortFromDto(rtDto.SourcePort),
                MapWorldPortFromDto(rtDto.TargetPort),
                cells,
                rtDto.TotalCost,
                rtDto.IsDirectCoupling,
                rtDto.CustomChannelId,
                rtDto.PlacedObjectCount,
                rtDto.Package is { Quantity: > 0 } ? rtDto.Package : catalog.Items.GetValueOrDefault(rtDto.ItemId)?.Package));
        }

        layout.RefreshRouteEndpoints();
        var savedTerrains = dto.SavedTerrains?
            .Select(MapSavedTerrainFromDto)
            .Where(t => t is not null)
            .Cast<SavedTerrain>()
            .ToArray() ?? [];
        return new ProjectDocument(dto.ProjectName ?? "Projeto", catalog, ruleset, space, layout, physics)
        {
            MinimumActiveMachines = dto.MinimumActiveMachines ?? [],
            SavedTerrains = savedTerrains
        };
    }

    internal static BuildSpaceDto MapBuildSpaceToDto(BuildSpace space) => new()
    {
        AllowedRegions = space.AllowedRegions.Select(BoxDto.From).ToList(),
        BlockedRegions = space.BlockedRegions.Select(BoxDto.From).ToList(),
        FixedAnchors = space.FixedAnchors.Select(a => new AnchorDto
        {
            InstanceId = a.InstanceId,
            DisplayName = a.DisplayName,
            Kind = a.Kind,
            Tags = a.Tags.Values.ToList(),
            Origin = CoordDto.From(a.Origin),
            Size = CoordDto.From(a.UnrotatedSize),
            RotationQuarterTurns = a.RotationQuarterTurns,
            PlacementMode = a.PlacementMode,
            MinSize = CoordDto.From(a.MinSize),
            MaxSize = CoordDto.From(a.MaxSize),
            AutoGenerateEdgePorts = a.AutoGenerateEdgePorts,
            UseManualPorts = a.UseManualPorts,
            AutoPortFace = a.AutoPortFace,
            AutoPortChannel = a.AutoPortChannel,
            AutoPortCustomChannelId = a.AutoPortCustomChannelId,
            AutoPortMaxRate = double.IsFinite(a.AutoPortMaxRate) ? a.AutoPortMaxRate : null,
            AutoPortCapturesAirborne = a.AutoPortCapturesAirborne,
            AutoPortCaptureHeight = a.AutoPortCaptureHeight,
            AutoPortAcceptsMultipleItems = a.AutoPortAcceptsMultipleItems,
            PurchasePrice = a.PurchasePrice,
            Ports = a.Ports.Select(MapPortToDto).ToList()
        }).ToList(),
        Platforms = space.Platforms.Select(p => new PlatformDto
        {
            Id = p.Id,
            FloorY = p.FloorY,
            MinX = p.MinX,
            MinZ = p.MinZ,
            SizeX = p.SizeX,
            SizeZ = p.SizeZ,
            ObjectCount = p.ObjectCount,
            BuildCost = new Dictionary<string, double>(p.BuildCost)
        }).ToList()
    };

    internal static BuildSpace MapBuildSpaceFromDto(BuildSpaceDto dto)
    {
        var allowed = dto.AllowedRegions!.Select(b => b.ToBox()).ToList();
        var blocked = dto.BlockedRegions?.Select(b => b.ToBox()).ToList();
        var anchors = dto.FixedAnchors?.Select(a => new FixedAnchor(
            a.InstanceId,
            a.DisplayName ?? a.InstanceId,
            a.Kind,
            a.Origin?.ToCoord() ?? GridCoord3D.Zero,
            a.Size?.ToCoord() ?? GridCoord3D.One,
            a.Ports?.Select(MapPortFromDto),
            a.RotationQuarterTurns,
            a.PlacementMode,
            a.MinSize?.ToCoord(),
            a.MaxSize?.ToCoord(),
            a.AutoGenerateEdgePorts,
            a.AutoPortFace,
            a.AutoPortChannel,
            a.AutoPortCustomChannelId,
            a.AutoPortMaxRate,
            a.AutoPortCapturesAirborne,
            a.AutoPortCaptureHeight,
            a.AutoPortAcceptsMultipleItems,
            a.PurchasePrice,
            a.UseManualPorts,
            a.Tags)).ToList();
        var platforms = dto.Platforms?.Select(p => new PlatformFloor(p.Id, p.FloorY, p.MinX, p.MinZ, p.SizeX, p.SizeZ, p.ObjectCount, p.BuildCost)).ToList();
        return new BuildSpace(allowed, blocked, anchors, platforms);
    }

    internal static SavedTerrainDto MapSavedTerrainToDto(SavedTerrain terrain) => new()
    {
        Name = terrain.Name,
        IncludeAnchors = terrain.IncludeAnchors,
        BuildSpace = MapBuildSpaceToDto(terrain.Space)
    };

    internal static SavedTerrain? MapSavedTerrainFromDto(SavedTerrainDto? dto)
    {
        if (dto is null || string.IsNullOrWhiteSpace(dto.Name) || dto.BuildSpace is not { AllowedRegions.Count: > 0 })
            return null;
        return new SavedTerrain(dto.Name, MapBuildSpaceFromDto(dto.BuildSpace), dto.IncludeAnchors);
    }

    private static PortDto MapPortToDto(PortDef p) => new()
    {
        Id = p.Id,
        LocalOffset = CoordDto.From(p.LocalOffset),
        Face = p.Face,
        Direction = p.Direction,
        Channel = p.Channel,
        CustomChannelId = p.CustomChannelId,
        MaxRatePerSecond = double.IsFinite(p.MaxRatePerSecond) ? p.MaxRatePerSecond : null,
        Required = p.Required,
        CapturesAirborne = p.CapturesAirborne,
        CaptureHeight = p.CaptureHeight,
        AcceptsMultipleItems = p.AcceptsMultipleItems,
        MaxDropSightHeight = p.MaxDropSightHeight,
        IsBeltInput = p.IsBeltInput,
        Whitelist = p.ItemFilter.Whitelist.ToList(),
        Blacklist = p.ItemFilter.Blacklist.ToList()
    };

    private static PortDef MapPortFromDto(PortDto p) => new(
        p.Id,
        p.LocalOffset?.ToCoord() ?? GridCoord3D.Zero,
        p.Face,
        p.Direction,
        p.Channel,
        p.MaxRatePerSecond ?? double.PositiveInfinity,
        p.Required,
        new TagFilter(p.Whitelist, p.Blacklist),
        p.CapturesAirborne,
        p.CaptureHeight,
        p.CustomChannelId,
        p.AcceptsMultipleItems,
        p.MaxDropSightHeight, p.IsBeltInput);

    private static WorldPortDto MapWorldPortToDto(WorldPort wp) => new()
    {
        WorldCell = CoordDto.From(wp.WorldCell),
        WorldFace = wp.WorldFace,
        Port = MapPortToDto(wp.Definition)
    };

    private static WorldPort MapWorldPortFromDto(WorldPortDto dto) => new(
        dto.Port is not null ? MapPortFromDto(dto.Port) : new PortDef("p", GridCoord3D.Zero, dto.WorldFace, PortDirection.Bidirectional),
        dto.WorldCell?.ToCoord() ?? GridCoord3D.Zero,
        dto.WorldFace);

    private sealed class ProjectFileDto
    {
        public int SchemaVersion { get; set; }
        public string? ProjectName { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ActiveMachineMinimum>? MinimumActiveMachines { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<SavedTerrainDto>? SavedTerrains { get; set; }
        public CoordDto? BuildAreaMin { get; set; }
        public CoordDto? BuildAreaSize { get; set; }
        public BuildSpaceDto? BuildSpace { get; set; }
        public RulesetDto? Ruleset { get; set; }
        public PhysicsDto? Physics { get; set; }
        public List<ChannelDto>? Channels { get; set; }
        public List<ItemDto>? Items { get; set; }
        public List<MachineDto>? Machines { get; set; }
        public List<RecipeDto>? Recipes { get; set; }
        public List<TransportPieceDto>? TransportPieces { get; set; }
        public List<PlacedMachineDto>? PlacedMachines { get; set; }
        public List<RouteDto>? Routes { get; set; }
    }

    internal sealed class SavedTerrainDto
    {
        public string? Name { get; set; }
        public bool IncludeAnchors { get; set; }
        public BuildSpaceDto? BuildSpace { get; set; }
    }

    internal sealed class CoordDto
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public static CoordDto From(GridCoord3D c) => new() { X = c.X, Y = c.Y, Z = c.Z };
        public GridCoord3D ToCoord() => new(X, Y, Z);
    }

    internal sealed class BoxDto
    {
        public CoordDto Min { get; set; } = new();
        public CoordDto Size { get; set; } = new();
        public static BoxDto From(BoundingBox3D b) => new() { Min = CoordDto.From(b.Min), Size = CoordDto.From(b.Size) };
        public BoundingBox3D ToBox() => new(Min.ToCoord(), Size.ToCoord());
    }

    internal sealed class AnchorDto
    {
        public double PurchasePrice { get; set; }
        public string InstanceId { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public FixedAnchorKind Kind { get; set; }
        public List<string>? Tags { get; set; }
        public CoordDto? Origin { get; set; }
        public CoordDto? Size { get; set; }
        public int RotationQuarterTurns { get; set; }
        public AnchorPlacementMode PlacementMode { get; set; } = AnchorPlacementMode.Fixed;
        public CoordDto? MinSize { get; set; }
        public CoordDto? MaxSize { get; set; }
        public bool? AutoGenerateEdgePorts { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool UseManualPorts { get; set; }
        public Direction3D? AutoPortFace { get; set; }
        public FlowChannel? AutoPortChannel { get; set; }
        public string? AutoPortCustomChannelId { get; set; }
        public double? AutoPortMaxRate { get; set; }
        public bool? AutoPortCapturesAirborne { get; set; }
        public int? AutoPortCaptureHeight { get; set; }
        public bool? AutoPortAcceptsMultipleItems { get; set; }
        public List<PortDto>? Ports { get; set; }
    }

    internal sealed class BuildSpaceDto
    {
        public List<BoxDto>? AllowedRegions { get; set; }
        public List<BoxDto>? BlockedRegions { get; set; }
        public List<AnchorDto>? FixedAnchors { get; set; }
        public List<PlatformDto>? Platforms { get; set; }
    }

    private sealed class RulesetDto
    {
        public string Name { get; set; } = "3D Voxel";
        public string Kind { get; set; } = "3d_voxel";
        public int MaxHeightY { get; set; } = 8;
        public bool RequireGroundOrSupport { get; set; }
        public double Gravity { get; set; } = 9.81;
    }

    private sealed class PhysicsDto
    {
        public bool EnableBallisticArcs { get; set; } = true;
        public double BallisticLaunchSpeed { get; set; } = 4.4;
        public double BallisticLaunchAngleDegrees { get; set; }
        public double BallisticArcCostMultiplier { get; set; } = 0.65;
        public int MaxBallisticDropCells { get; set; } = 10;
        public double? MaxBeltRatePerSecond { get; set; }
        public int? MaxTotalObjects { get; set; }
        public int? MaxDroppedItems { get; set; }
        public double BeltSpeedCellsPerSecond { get; set; } = 4.0;
        public bool AllowMixedItemsOnLine { get; set; }
        public bool AllowBackboardFreefall { get; set; } = true;
        public bool AllowDirectCoupling { get; set; } = true;
        public List<FactoryRule>? FactoryRules { get; set; }
        public double ObjectCapPenaltyWeight { get; set; } = 0.25;
        public double InTransitItemPenaltyWeight { get; set; } = 0.04;
    }

    private sealed class ChannelDto
    {
        public string Id { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public string? ColorHex { get; set; }
        public bool SupportsGravity { get; set; }
        public bool IsWireless { get; set; }
    }

    private sealed class ItemDto
    {
        public string Id { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public FlowChannel Channel { get; set; }
        public string? CustomChannelId { get; set; }
        public double UnitValue { get; set; }
        public Dictionary<string, double>? ResourceValues { get; set; }
        public bool IsRawResource { get; set; }
        public PackageContents? Package { get; set; }
        public List<string>? Tags { get; set; }
    }

    internal sealed class PortDto
    {
        public string Id { get; set; } = string.Empty;
        public CoordDto? LocalOffset { get; set; }
        public Direction3D Face { get; set; }
        public PortDirection Direction { get; set; }
        public FlowChannel Channel { get; set; }
        public string? CustomChannelId { get; set; }
        public double? MaxRatePerSecond { get; set; }
        public bool Required { get; set; }
        public bool CapturesAirborne { get; set; }
        public int CaptureHeight { get; set; }
        public bool AcceptsMultipleItems { get; set; }
        public int? MaxDropSightHeight { get; set; }
        public bool IsBeltInput { get; set; }
        public List<string>? Whitelist { get; set; }
        public List<string>? Blacklist { get; set; }
    }

    private sealed class WorldPortDto
    {
        public CoordDto? WorldCell { get; set; }
        public Direction3D WorldFace { get; set; }
        public PortDto? Port { get; set; }
    }

    private sealed class PassThroughDto
    {
        public bool Enabled { get; set; } = true;
        public string InputPortId { get; set; } = string.Empty;
        public string OutputPortId { get; set; } = string.Empty;
        public bool RequiresMultiInputSync { get; set; }
        public bool StoresItemsInternally { get; set; }
        public List<CoordDto>? ProcessLocalVoxels { get; set; }
    }

    private sealed class MachineDto
    {
        public List<VoxelPaint>? Paint { get; set; }
        public List<MachineBuffer>? Buffers { get; set; }
        public List<MachinePortPath>? InputPaths { get; set; }
        public List<string>? OutputPriority { get; set; }
        public OutputDistribution OutputDistribution { get; set; } = OutputDistribution.FirstCompatible;
        public string? ColorHex { get; set; }
        public string Id { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public CoordDto? Size { get; set; }
        public double SpeedMultiplier { get; set; } = 1.0;
        public double PowerUsage { get; set; }
        public double PurchasePrice { get; set; }
        public bool IsPassThrough { get; set; }
        public bool RequiresFloorSupport { get; set; } = true;
        public int? MaxCountPerPlot { get; set; }
        public bool SupportsMultiRecipePassThrough { get; set; }
        public int ObjectCount { get; set; } = 1;
        public List<CoordDto>? OccupiedLocalVoxels { get; set; }
        public PassThroughDto? PassThrough { get; set; }
        public List<string>? Tags { get; set; }
        public List<string>? AllowedRecipesWhitelist { get; set; }
        public List<string>? AllowedRecipesBlacklist { get; set; }
        public Dictionary<string, double>? BuildCost { get; set; }
        public Dictionary<string, double>? OperatingCosts { get; set; }
        public List<PortDto>? Ports { get; set; }
    }

    private sealed class RecipeDto
    {
        public bool PreserveStacks { get; set; }
        public List<RecipePosition>? InputPositions { get; set; }
        public Dictionary<string, string>? OutputPorts { get; set; }
        public string Id { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public double DurationSeconds { get; set; } = 1.0;
        public string MachineReference { get; set; } = string.Empty;
        public double ExtraPower { get; set; }
        public List<string>? Tags { get; set; }
        public Dictionary<string, double>? Inputs { get; set; }
        public Dictionary<string, double>? Outputs { get; set; }
        public Dictionary<string, double>? OperatingCosts { get; set; }
        public Dictionary<string, double>? OperatingOutputs { get; set; }
    }

    private sealed class TransportPieceDto
    {
        public List<string>? Tags { get; set; }
        public List<VoxelPaint>? Paint { get; set; }
        public int StackSize { get; set; } = 1;
        public int BufferCapacity { get; set; }
        public int TakeUnitsPerVolume { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int FilterRetentionUnits { get; set; }
        public double? MaxPackedRatePerSecond { get; set; }
        public double? MaxMixedRatePerSecond { get; set; }
        public string? ColorHex { get; set; }
        public string Id { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public FlowChannel Channel { get; set; }
        public string? CustomChannelId { get; set; }
        public TransportSegmentKind SegmentKind { get; set; }
        public CoordDto? ExitLocalOffset { get; set; }
        public List<CoordDto>? SweptLocalCells { get; set; }
        public double? MaxRatePerSecond { get; set; }
        public double RoutingCost { get; set; } = 1.0;
        public int ObjectCount { get; set; } = 1;
        public Dictionary<string, double>? BuildCost { get; set; }
        public bool IsSplitter { get; set; }
        public bool IsMerger { get; set; }
        public bool IsFilter { get; set; }
        public bool IsTeleporter { get; set; }
        public double? OutputRateCap { get; set; }
        public bool AllowsTurns { get; set; }
        public TransportConnections? Connections { get; set; }
        public List<Direction3D>? AllowedHeadings { get; set; }
    }

    internal sealed class PlatformDto
    {
        public string Id { get; set; } = string.Empty;
        public int FloorY { get; set; } = 1;
        public int MinX { get; set; }
        public int MinZ { get; set; }
        public int SizeX { get; set; } = 4;
        public int SizeZ { get; set; } = 4;
        public int ObjectCount { get; set; } = 1;
        public Dictionary<string, double>? BuildCost { get; set; }
    }

    private sealed class PlacedMachineDto
    {
        public string InstanceId { get; set; } = string.Empty;
        public string MachineId { get; set; } = string.Empty;
        public CoordDto? Origin { get; set; }
        public int RotationQuarterTurns { get; set; }
        public string? AssignedRecipeId { get; set; }
        public List<string>? AssignedRecipeIds { get; set; }
    }

    private sealed class RouteCellDto
    {
        public CoordDto? Cell { get; set; }
        public Direction3D IncomingDirection { get; set; }
        public Direction3D OutgoingDirection { get; set; }
        public FlowChannel Channel { get; set; }
        public string? CustomChannelId { get; set; }
        public TransportSegmentKind Kind { get; set; }
        public string? PieceId { get; set; }
        public CoordDto? PieceOrigin { get; set; }
        public int? PieceObjectCount { get; set; }
        public Direction3D? PieceHeading { get; set; }
        public int? OutputIndex { get; set; }
        public CoordDto? PieceEntryCell { get; set; }
        public Direction3D? PieceEntryDirection { get; set; }
        public string? MachineEntryPortId { get; set; }
        public string? MachineExitPortId { get; set; }
        public int? UnitsPerVolume { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsSidePickup { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FilteredItemId { get; set; }
    }

    private sealed class RouteDto
    {
        public string NetId { get; set; } = string.Empty;
        public string ItemId { get; set; } = string.Empty;
        public FlowChannel Channel { get; set; }
        public string? CustomChannelId { get; set; }
        public double RequiredRatePerSecond { get; set; }
        public PackageContents? Package { get; set; }
        public double TotalCost { get; set; }
        public bool IsDirectCoupling { get; set; }
        public int? PlacedObjectCount { get; set; }
        public WorldPortDto? SourcePort { get; set; }
        public WorldPortDto? TargetPort { get; set; }
        public List<RouteCellDto>? Cells { get; set; }
    }
}
