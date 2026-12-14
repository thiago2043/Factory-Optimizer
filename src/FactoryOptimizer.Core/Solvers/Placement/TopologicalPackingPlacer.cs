using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Posicionador 2D/3D com Decomposição Modular, Andares de Gravidade 3D, Ordem Topológica e Annealing curto.
/// - Respeita orçamento de volumes/s no compartilhamento Pass-Through (inclusive em loops separáveis);
/// - Evita levitar máquinas por portas opcionais/Down na base;
/// - Adapta corredores à largura real das peças de transporte cadastradas.
/// </summary>
public sealed class TopologicalPackingPlacer : IPlacementSolver
{
    private readonly record struct MachineLink(MachineInstance Source, MachineInstance Target, double Weight);
    private readonly record struct PoseSnapshot(GridCoord3D Origin, int Rotation);
    private readonly record struct FanClearanceRules(
        HashSet<string> NeedsInputClearance,
        HashSet<string> NeedsOutputClearance);

private readonly IModuleDecomposer _moduleDecomposer;

private static bool NeedsUpperDeckAdjacentBelt(FactoryLayout layout, MachineDef machineDef)
    {
        if (FactoryRuleEvaluator.RequiresAdjacentInput(layout, machineDef.Id, Direction3D.East, machineDef.Tags) ||
            FactoryRuleEvaluator.RequiresAdjacentInput(layout, machineDef.Id, Direction3D.West, machineDef.Tags))
            return true;

        var outputs = machineDef.Ports.Where(p => p.Direction != PortDirection.Input).ToList();
        return outputs.Count > 0 && outputs.All(p => p.MaxDropSightHeight is int ds && ds < machineDef.Size.Y);
    }

    private static bool IsDedicatedUpwardTransport(TransportPieceDef p) =>
        p.IsTeleporter
        || p.SegmentKind == TransportSegmentKind.RampOrLiftUp
        || (p.BufferCapacity <= 0 && p.StackSize <= 1 && p.TakeUnitsPerVolume <= 0 && p.SweptLocalCells.Any(c => c.Y > 0));

    public TopologicalPackingPlacer(IModuleDecomposer? moduleDecomposer = null)
    {
        _moduleDecomposer = moduleDecomposer ?? new RatioModuleDecomposer();
    }

    public PlacementResult Place(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BoundingBox3D buildArea,
        GameRuleset ruleset,
        PlacementOptions? options = null) =>
        Place(catalog, plan, BuildSpace.FromBox(buildArea), ruleset, options);

    public PlacementResult Place(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(buildSpace);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ruleset);

        var opt = options ?? new PlacementOptions();
        if (!plan.IsMathematicallyOptimal || plan.Allocations.Count == 0)
        {
            return new PlacementResult(
                new FactoryLayout(buildSpace, ruleset, opt.Physics),
                new Dictionary<string, IReadOnlyList<MachineInstance>>(),
                Array.Empty<UnplacedMachineEntry>(),
                0.0, 0.0, 0);
        }

bool skipModuleTiling = (ruleset.Is3D && ruleset.SupportsFreefall
            && ruleset is not Voxel3DRuleset { RequireGroundOrSupport: true }
            && !catalog.TransportPieces.Values.Any(p => p.ChannelId == "solid" && p.IsTeleporter)
            && plan.Allocations.Sum(a => catalog.Machines.TryGetValue(a.MachineId, out var md) ? (long)a.RoundedMachines * md.Size.X * md.Size.Z : 0L)
               > buildSpace.AllowedRegions.Sum(r => r.FootprintArea) * 0.55)
            || buildSpace.BlockedRegions.Count > 0 || buildSpace.OverallBounds.Min.Y > 0;

        OptimizationRunContext.ThrowIfCancellationRequested();
        var swPlace = System.Diagnostics.Stopwatch.StartNew();
        string placeSummary = string.Join(",", plan.Allocations
            .GroupBy(a => a.MachineId, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{g.Key}:{g.Sum(x => x.RoundedMachines)}"));
        OptimizationRunContext.SetPhase($"Posicionando {plan.TotalRoundedMachines} máquinas [{placeSummary}]...");
        OptimizationRunContext.Log($"PLACE_START [{placeSummary}] total={plan.TotalRoundedMachines}");

        if (opt.UseRepeatableModules && !skipModuleTiling && plan.TotalRoundedMachines >= 4)
        {
            var decomposition = _moduleDecomposer.Decompose(plan);
            if (decomposition.UnitCount >= 2)
            {
                var tiledResult = TryPlaceAsRepeatableModules(catalog, plan, decomposition, buildSpace, ruleset, opt);
                if (tiledResult is not null && tiledResult.AllPlaced)
                {
                    OptimizationRunContext.Log($"PLACE_END [{placeSummary}] tiled=True allPlaced=True ({swPlace.ElapsedMilliseconds}ms)");
                    return tiledResult;
                }
            }
        }

        var indivResult = PlaceIndividually(catalog, plan.Allocations, plan.FlowRequirements, buildSpace, ruleset, opt);
        OptimizationRunContext.Log($"PLACE_END [{placeSummary}] allPlaced={indivResult.AllPlaced} unp={indivResult.UnplacedMachines.Count} ({swPlace.ElapsedMilliseconds}ms)");
        return indivResult;
    }

    private PlacementResult? TryPlaceAsRepeatableModules(
        FactoryCatalog catalog,
        ProductionPlan fullPlan,
        ModuleDecomposition decomposition,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions opt)
    {
        var unitFlows = fullPlan.FlowRequirements
            .Select(f => f with { RatePerSecond = f.RatePerSecond / decomposition.UnitCount })
            .ToList();

        var scratchArea = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, buildSpace.OverallBounds.Size));
        var unitResult = PlaceIndividually(catalog, decomposition.UnitAllocations, unitFlows, scratchArea, ruleset, opt);

        if (!unitResult.AllPlaced || unitResult.UsedBounds is not { } usedBox)
            return null;

        var templateMachines = unitResult.Layout.Placeables.Values
            .OfType<MachineInstance>()
            .Select(m => (
                RecipeId: m.AssignedRecipeId ?? string.Empty,
                Def: m.Definition,
                LocalOrigin: m.Origin - usedBox.Min,
                Rotation: m.RotationQuarterTurns))
            .ToList();

        var unitSize = usedBox.Size;
        int minCorridor = ComputeMinTransportCorridor(catalog);
        int[] gapCandidates = new[] { System.Math.Max(opt.CorridorSpacing, minCorridor), opt.CorridorSpacing, 0 }.Distinct().ToArray();

        foreach (int gap in gapCandidates)
        {
            var layout = new FactoryLayout(buildSpace, ruleset, opt.Physics);
            var instancesByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
            var placedAll = new List<MachineInstance>();
            var recipeCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            int stepX = unitSize.X + gap;
            int stepZ = unitSize.Z + gap;
            int stepY = unitSize.Y + (ruleset.Is3D ? gap : 0);

            var tileOrigins = GenerateTileOrigins(buildSpace, unitSize, stepX, stepY, stepZ, ruleset.Is3D, decomposition.UnitCount);
            if (tileOrigins.Count < decomposition.UnitCount)
                continue;

            bool allValid = true;
            for (int t = 0; t < decomposition.UnitCount && allValid; t++)
            {
                var tileOrigin = tileOrigins[t];
                foreach (var tmpl in templateMachines)
                {
                    int nextNum = recipeCounters.GetValueOrDefault(tmpl.RecipeId) + 1;
                    recipeCounters[tmpl.RecipeId] = nextNum;

                    var inst = new MachineInstance(
                        $"{tmpl.RecipeId}#m{t + 1}_{nextNum}",
                        tmpl.Def,
                        tileOrigin + tmpl.LocalOrigin,
                        tmpl.Rotation,
                        tmpl.RecipeId);

                    if (!IsPlacementHardValid(inst, layout, ignoreEntityId: null))
                    {
                        allValid = false;
                        break;
                    }

                    layout.AddPlaceable(inst);
                    placedAll.Add(inst);

                    if (!instancesByRecipe.TryGetValue(tmpl.RecipeId, out var list))
                    {
                        list = new List<MachineInstance>();
                        instancesByRecipe[tmpl.RecipeId] = list;
                    }
                    list.Add(inst);
                }
            }

            if (allValid)
            {
                var links = BuildInstanceLinks(fullPlan.FlowRequirements, instancesByRecipe);
                var linkPairs = BuildDirectedLinkPairSet(links);
                var clearance = ComputeInstanceClearanceRules(placedAll, links);
                double cost = EvaluateLayoutCost(layout, placedAll, links, linkPairs, clearance, opt, minCorridor);
                var readOnlyMap = instancesByRecipe.ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyList<MachineInstance>)kv.Value,
                    StringComparer.OrdinalIgnoreCase);

                return new PlacementResult(
                    layout,
                    readOnlyMap,
                    Array.Empty<UnplacedMachineEntry>(),
                    initialCost: unitResult.InitialCost * decomposition.UnitCount,
                    finalCost: cost,
                    refinementIterations: unitResult.RefinementIterations,
                    moduleTileCount: decomposition.UnitCount,
                    moduleUnitBounds: new BoundingBox3D(GridCoord3D.Zero, unitSize));
            }
        }

        return null;
    }

    private static List<GridCoord3D> GenerateTileOrigins(
        BuildSpace space,
        GridCoord3D unitSize,
        int stepX,
        int stepY,
        int stepZ,
        bool is3D,
        int requiredCount)
    {
        var area = space.OverallBounds;
        var origins = new List<GridCoord3D>(requiredCount);
        int maxY = is3D ? area.MaxExclusive.Y - unitSize.Y : area.Min.Y;

        for (int y = area.Min.Y; y <= maxY && origins.Count < requiredCount; y += System.Math.Max(1, stepY))
        {
            for (int z = area.Min.Z; z <= area.MaxExclusive.Z - unitSize.Z && origins.Count < requiredCount; z += System.Math.Max(1, stepZ))
            {
                for (int x = area.Min.X; x <= area.MaxExclusive.X - unitSize.X && origins.Count < requiredCount; x += System.Math.Max(1, stepX))
                {
                    var o = new GridCoord3D(x, y, z);
                    var box = new BoundingBox3D(o, unitSize);
                    if (space.Contains(box) && !space.IntersectsAnyAnchor(box))
                        origins.Add(o);
                }
            }
        }

        return origins;
    }

    private static PlacementResult PlaceIndividually(
        FactoryCatalog catalog,
        IReadOnlyList<RecipeAllocation> allocations,
        IReadOnlyList<ItemFlowRequirement> flowRequirements,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions opt)
    {
        var layout = new FactoryLayout(buildSpace, ruleset, opt.Physics);
        var instancesByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
        var placedList = new List<MachineInstance>();
        var unplaced = new List<UnplacedMachineEntry>();

        var recipeStages = ComputeTopologicalStages(allocations, flowRequirements);
        var orderedAllocations = allocations
            .OrderBy(a => recipeStages.GetValueOrDefault(a.RecipeId, 0))
            .ThenByDescending(a => catalog.Machines.TryGetValue(a.MachineId, out var m) ? (long)m.Size.X * m.Size.Y * m.Size.Z : 0L)
            .ThenBy(a => a.RecipeId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var upstreamByRecipe = BuildUpstreamRecipeMap(flowRequirements);
        var recipeClearance = ComputeRecipeClearanceRules(catalog, allocations, flowRequirements);
        int minTransportSpan = ComputeMinTransportCorridor(catalog);
        int minEntryLength = ComputeMinTransportEntryLength(catalog);

        var validRecipeFlowPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var flow in flowRequirements)
            validRecipeFlowPairs.Add($"{flow.SourceId}->{flow.TargetId}");

        // Detecta arquitetura 3D por gravidade (sem transporte de subida vertical e área > 55% do piso):
        // eleva extratores (estágio 0) para andares acima dos processadores e esteiras do térreo!
        bool hasUpwardSolid = catalog.TransportPieces.Values.Any(p =>
            p.ChannelId == "solid" && IsDedicatedUpwardTransport(p) &&
            (!ruleset.SupportsFreefall || p.IsTeleporter || p.SweptLocalCells.Count < 6));
        bool hasTeleporterSolid = catalog.TransportPieces.Values.Any(p =>
            p.ChannelId == "solid" && p.IsTeleporter);
        bool freefallNoSupport = ruleset.Is3D && ruleset.SupportsFreefall &&
            ruleset is not Voxel3DRuleset { RequireGroundOrSupport: true } && !hasTeleporterSolid;
        bool supportsGravityStacking = ruleset.Is3D && ruleset.SupportsFreefall && !hasTeleporterSolid;
        bool hasSideEntryBelt = catalog.TransportPieces.Values.Any(p =>
            p.ChannelId == "solid" && !p.IsTeleporter && !p.IsJunctionOnly &&
            (p.Connections?.AllExternalInputs == true || p.SweptLocalCells.Count == 1));

        long totalFootprint = allocations.Sum(a => catalog.Machines.TryGetValue(a.MachineId, out var md)
            ? (long)a.RoundedMachines * md.Size.X * md.Size.Z : 0L);
        long plotFloorArea = buildSpace.AllowedRegions.Sum(r => r.FootprintArea);

        int downstreamDeckHeight = allocations
            .Where(a => recipeStages.GetValueOrDefault(a.RecipeId, 0) > 0 && catalog.Machines.ContainsKey(a.MachineId))
            .Select(a => catalog.Machines[a.MachineId].Size.Y)
            .DefaultIfEmpty(1)
            .Max();

        if (opt.UseShallowSourceDeck)
        {
            // A queda só precisa passar acima dos primeiros receptores. As máquinas mais altas podem ficar ao lado.
            var receivers = flowRequirements.Where(flow =>
                recipeStages.TryGetValue(flow.SourceId, out int fromStage) && fromStage == 0 &&
                recipeStages.TryGetValue(flow.TargetId, out int toStage) && toStage > 0)
                .Select(flow => flow.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            downstreamDeckHeight = allocations.Where(a => receivers.Contains(a.RecipeId))
                .Select(a => catalog.Machines[a.MachineId].Size.Y)
                .DefaultIfEmpty(downstreamDeckHeight)
                .Max();
        }

        int maxStage0Height = allocations
            .Where(a => recipeStages.GetValueOrDefault(a.RecipeId, 0) == 0 && catalog.Machines.ContainsKey(a.MachineId))
            .Select(a => catalog.Machines[a.MachineId].Size.Y)
            .DefaultIfEmpty(1)
            .Max();

        int stage0MachineCount = allocations
            .Where(a => recipeStages.GetValueOrDefault(a.RecipeId, 0) == 0)
            .Sum(a => a.RoundedMachines);
        int downstreamMachineCount = allocations
            .Where(a => recipeStages.GetValueOrDefault(a.RecipeId, 0) > 0)
            .Sum(a => a.RoundedMachines);

        bool useGravityUpperDecks = freefallNoSupport
            && downstreamMachineCount > 0
            && (totalFootprint > plotFloorArea * 0.35 || stage0MachineCount >= 4 || downstreamMachineCount >= 3)
            && downstreamDeckHeight + maxStage0Height <= buildSpace.OverallBounds.Size.Y;

        var sharedPassThroughResidual = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var sharedPassThroughVolumeResidual = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        bool hasFilterPiece = catalog.TransportPieces.Values.Any(p => p.IsFilter);
        var activeDropColumnsXZ = new HashSet<(int X, int Z)>();

        // Agrupa cadeias lineares 1:1 em estagios >= 1 (ex.: 3x furnace -> 3x extruder) para posicionar linha a linha com acoplamento direto
        var allocRecipeIds = new HashSet<string>(orderedAllocations.Select(a => a.RecipeId), StringComparer.OrdinalIgnoreCase);
        var downstreamMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var upstreamMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var flow in flowRequirements)
        {
            if (!allocRecipeIds.Contains(flow.SourceId) || !allocRecipeIds.Contains(flow.TargetId)) continue;
            if (string.Equals(flow.SourceId, flow.TargetId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!downstreamMap.TryGetValue(flow.SourceId, out var dSet))
            {
                dSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                downstreamMap[flow.SourceId] = dSet;
            }
            dSet.Add(flow.TargetId);
            if (!upstreamMap.TryGetValue(flow.TargetId, out var uSet))
            {
                uSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                upstreamMap[flow.TargetId] = uSet;
            }
            uSet.Add(flow.SourceId);
        }

        var placementChains = new List<List<RecipeAllocation>>();
        var visitedChainRecipes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alloc in orderedAllocations)
        {
            if (!visitedChainRecipes.Add(alloc.RecipeId)) continue;
            var chain = new List<RecipeAllocation> { alloc };

            if (recipeStages.GetValueOrDefault(alloc.RecipeId, 0) >= 1 && alloc.RoundedMachines >= 2 && alloc.ExactMachines > 1.0 + 1e-6)
            {
                while (true)
                {
                    var tail = chain[^1];
                    if (!downstreamMap.TryGetValue(tail.RecipeId, out var dSet) || dSet.Count != 1) break;
                    var nextId = dSet.First();
                    if (visitedChainRecipes.Contains(nextId)) break;
                    if (!upstreamMap.TryGetValue(nextId, out var uSet) || uSet.Count != 1) break;
                    var nextAlloc = orderedAllocations.FirstOrDefault(a => string.Equals(a.RecipeId, nextId, StringComparison.OrdinalIgnoreCase));
                    if (nextAlloc is null
                        || nextAlloc.RoundedMachines != tail.RoundedMachines
                        || nextAlloc.ExactMachines <= 1.0 + 1e-6
                        || recipeStages.GetValueOrDefault(nextId, 0) <= recipeStages.GetValueOrDefault(tail.RecipeId, 0))
                        break;

                    chain.Add(nextAlloc);
                    visitedChainRecipes.Add(nextId);
                }
            }

            placementChains.Add(chain);
        }

        int sellZoneMinDepth = buildSpace.FixedAnchors
            .Where(a => a.Kind == FixedAnchorKind.SellZone)
            .Select(a => System.Math.Min(a.Bounds.Size.X, a.Bounds.Size.Z))
            .DefaultIfEmpty(3)
            .Min();

        var requiredHeadroomByRecipe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int ComputeChainHeadroom(string recipeId, int depthGuard = 0)
        {
            if (depthGuard > 8) return 0;
            if (requiredHeadroomByRecipe.TryGetValue(recipeId, out int cached)) return cached;
            int needed = sellZoneMinDepth;
            if (downstreamMap.TryGetValue(recipeId, out var dSet) && dSet.Count > 0)
            {
                int maxDown = 0;
                foreach (var nextId in dSet)
                {
                    var nextAlloc = orderedAllocations.FirstOrDefault(a => string.Equals(a.RecipeId, nextId, StringComparison.OrdinalIgnoreCase));
                    if (nextAlloc is null || !catalog.Machines.TryGetValue(nextAlloc.MachineId, out var nm)) continue;
                    int nextLen = System.Math.Max(nm.Size.X, nm.Size.Z);
                    int sub = nextLen + ComputeChainHeadroom(nextId, depthGuard + 1);
                    if (sub > maxDown) maxDown = sub;
                }
                if (maxDown > 0) needed = System.Math.Min(12, maxDown);
            }
            requiredHeadroomByRecipe[recipeId] = needed;
            return needed;
        }
        foreach (var alloc in orderedAllocations)
            ComputeChainHeadroom(alloc.RecipeId);

        MachineInstance? PlaceOneForAllocation(
            RecipeAllocation allocation,
            MachineDef machineDef,
            List<MachineInstance> recipeInstances,
            int instanceNumber,
            List<(MachineInstance Producer, double Weight)> instanceUpstream,
            int stage,
            bool forbidDirectIn,
            bool forbidDirectOut,
            int minDeckY,
            int maxDeckY,
            double allocOutVolumeRate,
            double singleLineCap)
        {
            OptimizationRunContext.ThrowIfCancellationRequested(); string instanceId = $"{allocation.RecipeId}#{instanceNumber}";
            var bestPlacement = FindBestConstructivePose(
                instanceId, machineDef, allocation.RecipeId,
                layout, placedList, instanceUpstream,
                validRecipeFlowPairs, forbidDirectIn, forbidDirectOut, recipeClearance,
                minTransportSpan, minDeckY, maxDeckY, useGravityUpperDecks && stage == 0,
                stage >= 1 ? activeDropColumnsXZ : null, activeDropColumnsXZ, opt, minEntryLength,
                hasUpwardSolid, hasSideEntryBelt, supportsGravityStacking,
                stage >= 1 ? requiredHeadroomByRecipe.GetValueOrDefault(allocation.RecipeId, 0) : 0);

            if (bestPlacement is null && useGravityUpperDecks && stage == 0 && minDeckY > buildSpace.OverallBounds.Min.Y)
            {
                // Se os andares superiores de extração estiverem lotados (ex.: preenchimento residual com
                // sky-deck ativo em Y=9..13), permite que extratores excedentes utilizem espaço livre no piso base.
                bestPlacement = FindBestConstructivePose(
                    instanceId, machineDef, allocation.RecipeId,
                    layout, placedList, instanceUpstream,
                    validRecipeFlowPairs, forbidDirectIn, forbidDirectOut, recipeClearance,
                    minTransportSpan, buildSpace.OverallBounds.Min.Y, maxDeckY, false,
                    null, activeDropColumnsXZ, opt, minEntryLength,
                    hasUpwardSolid, hasSideEntryBelt, supportsGravityStacking, 0);
            }

            if (bestPlacement is null)
            {
                unplaced.Add(new UnplacedMachineEntry(
                    allocation.RecipeId,
                    allocation.MachineId,
                    "Nao ha espaco valido livre na area de construcao respeitando as regras do jogo."));
                return null;
            }

            layout.AddPlaceable(bestPlacement);
            placedList.Add(bestPlacement);
            recipeInstances.Add(bestPlacement);

            if (useGravityUpperDecks && stage == 0 && bestPlacement.Origin.Y >= buildSpace.OverallBounds.Min.Y + downstreamDeckHeight)
            {
                bool usesDirectDropShaft = !NeedsUpperDeckAdjacentBelt(layout, bestPlacement.Definition);
                if (usesDirectDropShaft)
                {
                    foreach (var p in bestPlacement.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input))
                    {
                        var ext = p.ExternalNeighborCell;
                        activeDropColumnsXZ.Add((ext.X, ext.Z));
                    }
                }
            }

            if (machineDef.SupportsMultiRecipePassThrough)
            {
                double usedSlice = instanceNumber == allocation.RoundedMachines
                    ? allocation.ExactMachines - (allocation.RoundedMachines - 1)
                    : 1.0;
                double sliceVol = instanceNumber == allocation.RoundedMachines && allocation.RoundedMachines > 1
                    ? allocOutVolumeRate * (usedSlice / allocation.ExactMachines)
                    : allocOutVolumeRate;
                sharedPassThroughResidual[bestPlacement.InstanceId] = System.Math.Max(0.0, 1.0 - usedSlice);
                sharedPassThroughVolumeResidual[bestPlacement.InstanceId] = System.Math.Max(0.0, singleLineCap - sliceVol);
            }

            return bestPlacement;
        }

        // Ativa empilhamento vertical de processadores baixos no piso térreo somente quando a densidade
        // real de área dos processadores aperta a plot (> 24% da área), mantendo layouts leves no Y=0
        // para facilitar o roteamento rápido e limpo. (O TryPlaceDenseGroundFallback sempre empilha se unplaced > 0.)
        long groundProcFloorArea = orderedAllocations
            .Where(a => recipeStages.GetValueOrDefault(a.RecipeId, 0) >= 1 && catalog.Machines.ContainsKey(a.MachineId))
            .Sum(a => (long)a.RoundedMachines * catalog.Machines[a.MachineId].Size.X * catalog.Machines[a.MachineId].Size.Z);
        bool allowGroundProcessorStacking = freefallNoSupport &&
            groundProcFloorArea > buildSpace.OverallBounds.FootprintArea * 0.24;

        foreach (var chain in placementChains)
        {
            if (chain.Count == 1)
            {
                var allocation = chain[0];
                if (!catalog.Machines.TryGetValue(allocation.MachineId, out var machineDef))
                {
                    unplaced.Add(new UnplacedMachineEntry(allocation.RecipeId, allocation.MachineId, "Definicao da maquina nao encontrada no catalogo."));
                    continue;
                }

                if (!instancesByRecipe.TryGetValue(allocation.RecipeId, out var recipeInstances))
                {
                    recipeInstances = new List<MachineInstance>(allocation.RoundedMachines);
                    instancesByRecipe[allocation.RecipeId] = recipeInstances;
                }

                int stage = recipeStages.GetValueOrDefault(allocation.RecipeId, 0);
                var upstreamInstances = CollectUpstreamInstances(allocation.RecipeId, upstreamByRecipe, instancesByRecipe);
                bool forbidDirectIn = recipeClearance.NeedsInputClearance.Contains(allocation.RecipeId);
                bool forbidDirectOut = recipeClearance.NeedsOutputClearance.Contains(allocation.RecipeId);

                double allocOutVolumeRate = EstimateAllocationVolumeRate(catalog, allocation);
                double singleLineCap = TransportCapacityEstimator.ComputeBestSingleOutputLineRate(catalog, machineDef);
                bool machinePortsSupportMixed =
                    machineDef.Ports.Where(p => p.Direction != PortDirection.Input).All(p => p.AcceptsMultipleItems) &&
                    machineDef.Ports.Where(p => p.Direction != PortDirection.Output && !machineDef.IsBypassInput(p.Id)).All(p => p.AcceptsMultipleItems);

                if (machineDef.SupportsMultiRecipePassThrough && allocation.ExactMachines <= 1.0 + 1e-6 && machinePortsSupportMixed)
                {
                    var reusable = placedList.FirstOrDefault(m =>
                    {
                        if (!string.Equals(m.Definition.Id, machineDef.Id, StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (!sharedPassThroughResidual.TryGetValue(m.InstanceId, out var remTime) || remTime + 1e-6 < allocation.ExactMachines)
                            return false;
                        if (!sharedPassThroughVolumeResidual.TryGetValue(m.InstanceId, out var remVol) || remVol + 1e-6 < allocOutVolumeRate)
                            return false;

                        bool feedsEachOther = m.AssignedRecipeIds.Any(prevId =>
                            validRecipeFlowPairs.Contains($"{prevId}->{allocation.RecipeId}") ||
                            validRecipeFlowPairs.Contains($"{allocation.RecipeId}->{prevId}"));
                        if (feedsEachOther && !hasFilterPiece && machineDef.OutputPriority.Count > 0)
                            return false;

                        if (!hasFilterPiece)
                        {
                            string curPrefix = $"{allocation.RecipeId}->";
                            var curDown = validRecipeFlowPairs
                                .Where(p => p.StartsWith(curPrefix, StringComparison.OrdinalIgnoreCase))
                                .Select(p => p.Substring(curPrefix.Length))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);

                            bool incompatibleDownstream = m.AssignedRecipeIds.Any(prevId =>
                            {
                                string prevPrefix = $"{prevId}->";
                                var prevDown = validRecipeFlowPairs
                                    .Where(p => p.StartsWith(prevPrefix, StringComparison.OrdinalIgnoreCase))
                                    .Select(p => p.Substring(prevPrefix.Length))
                                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                                return !prevDown.SetEquals(curDown);
                            });

                            if (incompatibleDownstream)
                                return false;

                            if (curDown.Count > 0)
                            {
                                bool downstreamAcceptsMixed = curDown.All(dstRecipeId =>
                                {
                                    var dstAlloc = placementChains.SelectMany(c => c)
                                        .FirstOrDefault(a => string.Equals(a.RecipeId, dstRecipeId, StringComparison.OrdinalIgnoreCase));
                                    return dstAlloc is not null &&
                                        catalog.Machines.TryGetValue(dstAlloc.MachineId, out var dstM) &&
                                        dstM.Buffers.Count <= 1 &&
                                        dstM.Ports.Where(p => p.Direction != PortDirection.Output && !dstM.IsBypassInput(p.Id))
                                            .Any(p => p.AcceptsMultipleItems);
                                });
                                if (!downstreamAcceptsMixed)
                                    return false;
                            }
                        }

                        return true;
                    });

                    if (reusable is not null)
                    {
                        reusable.AssignAdditionalRecipe(allocation.RecipeId);
                        recipeInstances.Add(reusable);
                        sharedPassThroughResidual[reusable.InstanceId] -= allocation.ExactMachines;
                        sharedPassThroughVolumeResidual[reusable.InstanceId] -= allocOutVolumeRate;
                        continue;
                    }
                }

                int minDeckY = buildSpace.OverallBounds.Min.Y;
                int maxDeckY = ruleset.Is3D ? buildSpace.OverallBounds.MaxExclusive.Y - machineDef.Size.Y : minDeckY;
                if (useGravityUpperDecks)
                {
                    if (stage == 0)
                    {
                        minDeckY = System.Math.Min(maxDeckY, buildSpace.OverallBounds.Min.Y + downstreamDeckHeight);
                    }
                    else
                    {
                        int groundCeilingY = buildSpace.OverallBounds.Min.Y + downstreamDeckHeight;
                        int minUpY = upstreamInstances.Count > 0 ? upstreamInstances.Min(u => u.Producer.Origin.Y) : groundCeilingY;
                        int stackMaxY = allowGroundProcessorStacking && machineDef.Size.Y < downstreamDeckHeight
                            ? System.Math.Min(groundCeilingY - machineDef.Size.Y, minUpY)
                            : buildSpace.OverallBounds.Min.Y;
                        maxDeckY = System.Math.Max(minDeckY, System.Math.Min(maxDeckY, stackMaxY));
                    }
                }
                else if (freefallNoSupport && upstreamInstances.Count > 0)
                {
                    int minUpY = upstreamInstances.Min(u => u.Producer.Origin.Y);
                    maxDeckY = System.Math.Min(maxDeckY, minUpY);
                }

                var upstreamClusters = PartitionUpstreamForInstances(upstreamInstances, allocation.RoundedMachines, splitByZ: useGravityUpperDecks);
                for (int i = 1; i <= allocation.RoundedMachines; i++)
                {
                    PlaceOneForAllocation(allocation, machineDef, recipeInstances, i, upstreamClusters[i - 1],
                        stage, forbidDirectIn, forbidDirectOut, minDeckY, maxDeckY, allocOutVolumeRate, singleLineCap);
                }
            }
            else
            {
                var headAlloc = chain[0];
                var headUpstream = CollectUpstreamInstances(headAlloc.RecipeId, upstreamByRecipe, instancesByRecipe);
                var headClusters = PartitionUpstreamForInstances(headUpstream, headAlloc.RoundedMachines, splitByZ: useGravityUpperDecks);

                for (int lane = 1; lane <= headAlloc.RoundedMachines; lane++)
                {
                    MachineInstance? prevInLane = null;
                    for (int stepIdx = 0; stepIdx < chain.Count; stepIdx++)
                    {
                        var stepAlloc = chain[stepIdx];
                        if (!catalog.Machines.TryGetValue(stepAlloc.MachineId, out var stepDef))
                        {
                            unplaced.Add(new UnplacedMachineEntry(stepAlloc.RecipeId, stepAlloc.MachineId, "Definicao da maquina nao encontrada no catalogo."));
                            prevInLane = null;
                            continue;
                        }

                        if (!instancesByRecipe.TryGetValue(stepAlloc.RecipeId, out var stepInstances))
                        {
                            stepInstances = new List<MachineInstance>(stepAlloc.RoundedMachines);
                            instancesByRecipe[stepAlloc.RecipeId] = stepInstances;
                        }

                        int stepStage = recipeStages.GetValueOrDefault(stepAlloc.RecipeId, 0);
                        bool stepForbidIn = recipeClearance.NeedsInputClearance.Contains(stepAlloc.RecipeId);
                        bool stepForbidOut = recipeClearance.NeedsOutputClearance.Contains(stepAlloc.RecipeId);
                        double stepVolRate = EstimateAllocationVolumeRate(catalog, stepAlloc);
                        double stepLineCap = TransportCapacityEstimator.ComputeBestSingleOutputLineRate(catalog, stepDef);

                        List<(MachineInstance Producer, double Weight)> stepUpstream;
                        if (stepIdx == 0)
                        {
                            stepUpstream = headClusters[lane - 1];
                        }
                        else
                        {
                            var allStepUp = CollectUpstreamInstances(stepAlloc.RecipeId, upstreamByRecipe, instancesByRecipe);
                            stepUpstream = prevInLane is not null
                                ? allStepUp.Where(u => ReferenceEquals(u.Producer, prevInLane)).ToList()
                                : allStepUp;
                            if (stepUpstream.Count == 0) stepUpstream = allStepUp;
                        }

                        int minDeckY = buildSpace.OverallBounds.Min.Y;
                        int maxDeckY = ruleset.Is3D ? buildSpace.OverallBounds.MaxExclusive.Y - stepDef.Size.Y : minDeckY;
                        if (useGravityUpperDecks)
                        {
                            int groundCeilingY = buildSpace.OverallBounds.Min.Y + downstreamDeckHeight;
                            int minUpY = stepUpstream.Count > 0 ? stepUpstream.Min(u => u.Producer.Origin.Y) : groundCeilingY;
                            int stackMaxY = allowGroundProcessorStacking && stepDef.Size.Y < downstreamDeckHeight
                                ? System.Math.Min(groundCeilingY - stepDef.Size.Y, minUpY)
                                : buildSpace.OverallBounds.Min.Y;
                            maxDeckY = System.Math.Max(minDeckY, System.Math.Min(maxDeckY, stackMaxY));
                        }
                        else if (freefallNoSupport && stepUpstream.Count > 0)
                        {
                            int minUpY = stepUpstream.Min(u => u.Producer.Origin.Y);
                            maxDeckY = System.Math.Min(maxDeckY, minUpY);
                        }

                        prevInLane = PlaceOneForAllocation(stepAlloc, stepDef, stepInstances, lane, stepUpstream,
                            stepStage, stepForbidIn, stepForbidOut, minDeckY, maxDeckY, stepVolRate, stepLineCap);
                    }
                }
            }
        }
        // Fallback de empacotamento denso no piso térreo: quando a ordem topológica fragmentou o piso
        // (ex.: processadores menores no centro impedindo grandes montadoras de caber), reempacota o
        // estágio >= 1 ordenando por maior área total primeiro com faixas alinhadas e empilhamento vertical.
        if (useGravityUpperDecks && unplaced.Count > 0 &&
            unplaced.All(u => recipeStages.GetValueOrDefault(u.RecipeId, 0) >= 1))
        {
            var denseRes = TryPlaceDenseGroundFallback(
                catalog, orderedAllocations, flowRequirements, buildSpace, ruleset, opt,
                recipeStages, validRecipeFlowPairs, recipeClearance, upstreamByRecipe,
                minTransportSpan, minEntryLength, hasUpwardSolid, hasSideEntryBelt,
                supportsGravityStacking, freefallNoSupport, downstreamDeckHeight,
                placedList.Where(m => m.AssignedRecipeIds.Any(r => recipeStages.GetValueOrDefault(r, 0) == 0)).ToList(),
                activeDropColumnsXZ, requiredHeadroomByRecipe);
            if (denseRes is not null && denseRes.UnplacedMachines.Count < unplaced.Count)
                return denseRes;
        }

        var links = BuildInstanceLinks(flowRequirements, instancesByRecipe);
        var linkPairs = BuildDirectedLinkPairSet(links);
        var instanceClearance = ComputeInstanceClearanceRules(placedList, links);
        double initialCost = EvaluateLayoutCost(layout, placedList, links, linkPairs, instanceClearance, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);

        int executedSteps = 0;
        double finalCost = initialCost;

        bool allowUpwardMoves = !freefallNoSupport;
        if (!useGravityUpperDecks && placedList.Count >= 2 && opt.AnnealingSteps > 0)
        {
            var effectiveOpt = placedList.Count > 30 ? opt with { AnnealingSteps = System.Math.Min(opt.AnnealingSteps, 60) } : opt;
            (finalCost, executedSteps) = RunAnnealingRefinement(layout, placedList, links, linkPairs, instanceClearance, initialCost, allowUpwardMoves, effectiveOpt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
        }

        if (!useGravityUpperDecks)
        {
            finalCost = RepairBlockedPortsDeterministically(layout, placedList, links, linkPairs, instanceClearance, finalCost, allowUpwardMoves, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
        }
        else
        {
            // Mesmo em arquitetura de andares por gravidade (extratores acima, processadores no térreo),
            // repara deterministicamente apenas máquinas de processamento (estágio >= 1) cujas portas ficaram
            // bloqueadas por vizinhas, mantendo Y fixo e preservando intacta a grade das mineradoras superiores.
            var groundProcessors = placedList
                .Where(m => m.AssignedRecipeIds.Any(r => recipeStages.GetValueOrDefault(r, 0) >= 1))
                .ToList();
            if (groundProcessors.Count > 0)
            {
                finalCost = RepairBlockedPortsDeterministically(layout, placedList, links, linkPairs, instanceClearance, finalCost, allowUpwardMoves: false, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking, repairSubset: groundProcessors);
            }
        }

        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);

        return new PlacementResult(layout, readOnlyMap, unplaced, initialCost, finalCost, executedSteps);
    }

    /// <summary>
    /// Fallback de empacotamento denso no piso térreo para layouts 3D por gravidade com alta ocupação:
    /// mantém intactas as mineradoras nos andares superiores e reempacota os processadores (estágio >= 1)
    /// em ordem decrescente de área total ocupada, evitando fragmentação por máquinas menores no centro
    /// e aproveitando o empilhamento vertical dentro da altura disponível abaixo do andar dos extratores.
    /// </summary>
    private static PlacementResult? TryPlaceDenseGroundFallback(
        FactoryCatalog catalog,
        List<RecipeAllocation> orderedAllocations,
        IReadOnlyList<ItemFlowRequirement> flowRequirements,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions opt,
        Dictionary<string, int> recipeStages,
        HashSet<string> validRecipeFlowPairs,
        FanClearanceRules recipeClearance,
        Dictionary<string, List<(string SourceRecipe, double Rate)>> upstreamByRecipe,
        int minTransportSpan,
        int minEntryLength,
        bool hasUpwardSolid,
        bool hasSideEntryBelt,
        bool supportsGravityStacking,
        bool freefallNoSupport,
        int downstreamDeckHeight,
        List<MachineInstance> upperDeckMachines,
        HashSet<(int X, int Z)> activeDropColumnsXZ,
        Dictionary<string, int> requiredHeadroomByRecipe)
    {
        var denseLayout = new FactoryLayout(buildSpace, ruleset, opt.Physics);
        var denseInstances = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
        var densePlaced = new List<MachineInstance>(upperDeckMachines.Count + 32);
        var denseUnplaced = new List<UnplacedMachineEntry>();

        foreach (var up in upperDeckMachines)
        {
            var clone = new MachineInstance(up.InstanceId, up.Definition, up.Origin, up.RotationQuarterTurns,
                additionalRecipeIds: up.AssignedRecipeIds);
            denseLayout.AddPlaceable(clone);
            densePlaced.Add(clone);
            foreach (var rId in clone.AssignedRecipeIds)
            {
                if (!denseInstances.TryGetValue(rId, out var rList))
                {
                    rList = new List<MachineInstance>();
                    denseInstances[rId] = rList;
                }
                rList.Add(clone);
            }
        }

        // Mapa de consumidores downstream para atrair processadores colocados depois das montadoras finais.
        var downstreamByRecipe = new Dictionary<string, List<(string TargetRecipe, double Rate)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var flow in flowRequirements)
        {
            if (flow.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase) ||
                flow.TargetId.StartsWith("SURPLUS:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!downstreamByRecipe.TryGetValue(flow.SourceId, out var dList))
            {
                dList = new List<(string, double)>();
                downstreamByRecipe[flow.SourceId] = dList;
            }
            dList.Add((flow.TargetId, flow.RatePerSecond));
        }

        // Ordena processadores (estágio >= 1) pela maior área total primeiro (maiores blocos contínuos primeiro),
        // desempatando por maior altura (máquinas mais altas fixam o piso, mais baixas empilham acima).
        var groundAllocs = orderedAllocations
            .Where(a => recipeStages.GetValueOrDefault(a.RecipeId, 0) >= 1)
            .OrderByDescending(a => catalog.Machines.TryGetValue(a.MachineId, out var md)
                ? (long)a.RoundedMachines * md.Size.X * md.Size.Z : 0L)
            .ThenByDescending(a => catalog.Machines.TryGetValue(a.MachineId, out var md) ? md.Size.Y : 0)
            .ThenByDescending(a => catalog.Machines.TryGetValue(a.MachineId, out var md) ? md.Size.X * md.Size.Z : 0)
            .ThenBy(a => a.RecipeId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var area = buildSpace.OverallBounds;
        int groundCeilingY = area.Min.Y + downstreamDeckHeight;

        foreach (var alloc in groundAllocs)
        {
            if (!catalog.Machines.TryGetValue(alloc.MachineId, out var machineDef))
            {
                denseUnplaced.Add(new UnplacedMachineEntry(alloc.RecipeId, alloc.MachineId, "Definicao da maquina nao encontrada no catalogo."));
                continue;
            }

            if (!denseInstances.TryGetValue(alloc.RecipeId, out var recipeList))
            {
                recipeList = new List<MachineInstance>(alloc.RoundedMachines);
                denseInstances[alloc.RecipeId] = recipeList;
            }

            bool forbidIn = recipeClearance.NeedsInputClearance.Contains(alloc.RecipeId);
            bool forbidOut = recipeClearance.NeedsOutputClearance.Contains(alloc.RecipeId);
            var upstream = CollectUpstreamInstances(alloc.RecipeId, upstreamByRecipe, denseInstances);

            // Também atrai processadores para perto de consumidores já posicionados (quando colocados antes).
            var guideAnchors = new List<(MachineInstance Producer, double Weight)>(upstream);
            if (downstreamByRecipe.TryGetValue(alloc.RecipeId, out var downRecipes))
            {
                foreach (var (dstId, rate) in downRecipes)
                {
                    if (!denseInstances.TryGetValue(dstId, out var dstInsts) || dstInsts.Count == 0) continue;
                    double w = rate / dstInsts.Count;
                    foreach (var di in dstInsts)
                        guideAnchors.Add((di, w));
                }
            }

            int minDeckY = area.Min.Y;
            int minUpY = upstream.Count > 0 ? upstream.Min(u => u.Producer.Origin.Y) : groundCeilingY;
            int stackMaxY = freefallNoSupport && machineDef.Size.Y < downstreamDeckHeight
                ? System.Math.Min(groundCeilingY - machineDef.Size.Y, minUpY)
                : minDeckY;
            int maxDeckY = System.Math.Max(minDeckY, System.Math.Min(area.MaxExclusive.Y - machineDef.Size.Y, stackMaxY));

            var clusters = PartitionUpstreamForInstances(guideAnchors, alloc.RoundedMachines, splitByZ: true);

            for (int i = 1; i <= alloc.RoundedMachines; i++)
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                string instId = $"{alloc.RecipeId}#{i}";
                var currentGround = densePlaced.Where(m => m.Origin.Y < groundCeilingY).ToList();
                var usedBox = currentGround.Count > 0
                    ? currentGround.Select(m => m.Bounds).Aggregate((a, b) => a.Union(b))
                    : (BoundingBox3D?)null;

                var denseCandidates = BuildDenseGroundCandidates(
                    machineDef, buildSpace, currentGround, minDeckY, maxDeckY, minTransportSpan);

                MachineInstance? best = null;
                double bestScore = double.PositiveInfinity;
                var clusterUp = clusters[i - 1];

                void EvalDense(GridCoord3D origin)
                {
                    for (int rot = 0; rot < 4; rot++)
                    {
                        var cand = new MachineInstance(instId, machineDef, origin, rot, alloc.RecipeId);
                        if (!IsPlacementHardValid(cand, denseLayout, ignoreEntityId: null))
                            continue;

                        double score = ScoreConstructiveCandidate(
                            cand, denseLayout, usedBox, clusterUp,
                            validRecipeFlowPairs, forbidIn, forbidOut, recipeClearance,
                            activeDropColumnsXZ, minTransportSpan, opt, minEntryLength,
                            hasUpwardSolid, hasSideEntryBelt, supportsGravityStacking,
                            requiredHeadroomByRecipe.GetValueOrDefault(alloc.RecipeId, 0));

                        // Favorece fileiras ordenadas encostadas nas bordas (reduz frestas inutilizáveis < 3 células)
                        // e desempata empilhamento vertical de máquinas baixas sobre outras baixas quando o piso aperta.
                        score += origin.Z * 0.65 + origin.X * 0.35;
                        int gapLeft = cand.Bounds.Min.X - area.Min.X;
                        int gapRight = area.MaxExclusive.X - cand.Bounds.MaxExclusive.X;
                        int gapNorth = cand.Bounds.Min.Z - area.Min.Z;
                        int gapSouth = area.MaxExclusive.Z - cand.Bounds.MaxExclusive.Z;
                        if (gapLeft is > 0 and < 2) score += 14.0;
                        if (gapRight is > 0 and < 2) score += 14.0;
                        if (gapNorth is > 0 and < 2) score += 14.0;
                        if (gapSouth is > 0 and < 2) score += 14.0;

                        if (score < bestScore)
                        {
                            bestScore = score;
                            best = cand;
                        }
                    }
                }

                foreach (var origin in denseCandidates)
                    EvalDense(origin);

                if (best is null)
                {
                    for (int y = minDeckY; y <= maxDeckY && best is null; y++)
                        for (int z = area.Min.Z; z < area.MaxExclusive.Z; z++)
                            for (int x = area.Min.X; x < area.MaxExclusive.X; x++)
                                EvalDense(new GridCoord3D(x, y, z));
                }

                if (best is null)
                {
                    denseUnplaced.Add(new UnplacedMachineEntry(
                        alloc.RecipeId, alloc.MachineId,
                        "Nao ha espaco valido livre na area de construcao respeitando as regras do jogo."));
                    continue;
                }

                denseLayout.AddPlaceable(best);
                densePlaced.Add(best);
                recipeList.Add(best);
            }
        }

        var links = BuildInstanceLinks(flowRequirements, denseInstances);
        var linkPairs = BuildDirectedLinkPairSet(links);
        var clearance = ComputeInstanceClearanceRules(densePlaced, links);
        double initCost = EvaluateLayoutCost(denseLayout, densePlaced, links, linkPairs, clearance, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
        var groundOnly = densePlaced.Where(m => m.Origin.Y < groundCeilingY).ToList();
        double finalCost = groundOnly.Count > 0
            ? RepairBlockedPortsDeterministically(denseLayout, densePlaced, links, linkPairs, clearance, initCost, allowUpwardMoves: false, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking, repairSubset: groundOnly)
            : initCost;

        var readOnly = denseInstances.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);

        return new PlacementResult(denseLayout, readOnly, denseUnplaced, initCost, finalCost, 0);
    }

    private static HashSet<GridCoord3D> BuildDenseGroundCandidates(
        MachineDef machineDef,
        BuildSpace space,
        List<MachineInstance> groundPlaced,
        int minDeckY,
        int maxDeckY,
        int minTransportSpan)
    {
        var area = space.OverallBounds;
        var set = new HashSet<GridCoord3D>();
        int s = System.Math.Max(1, minTransportSpan);
        int maxW = System.Math.Max(machineDef.Size.X, machineDef.Size.Z);
        int minW = System.Math.Min(machineDef.Size.X, machineDef.Size.Z);

        void Add(int x, int y, int z)
        {
            if (x >= area.Min.X && x < area.MaxExclusive.X &&
                y >= minDeckY && y <= maxDeckY &&
                z >= area.Min.Z && z < area.MaxExclusive.Z)
                set.Add(new GridCoord3D(x, y, z));
        }

        // Grade regular em faixas alinhadas às bordas (stride 2 no plano para cobrir toda a plot sem fragmentar)
        int step = area.Size.X * area.Size.Z > 1600 ? 3 : 2;
        for (int z = area.Min.Z; z <= area.MaxExclusive.Z - minW; z += step)
            for (int x = area.Min.X; x <= area.MaxExclusive.X - minW; x += step)
                Add(x, minDeckY, z);

        // Bordas exatas (encostado nas 4 extremidades da plot)
        for (int z = area.Min.Z; z <= area.MaxExclusive.Z - minW; z += step)
        {
            Add(area.Min.X, minDeckY, z);
            Add(area.MaxExclusive.X - machineDef.Size.X, minDeckY, z);
            Add(area.MaxExclusive.X - machineDef.Size.Z, minDeckY, z);
        }
        for (int x = area.Min.X; x <= area.MaxExclusive.X - minW; x += step)
        {
            Add(x, minDeckY, area.Min.Z);
            Add(x, minDeckY, area.MaxExclusive.Z - machineDef.Size.Z);
            Add(x, minDeckY, area.MaxExclusive.Z - machineDef.Size.X);
        }

        // Adjacências exatas (gap 0, 1, s, s+1) e empilhamento vertical sobre máquinas mais baixas
        int[] gaps = { 0, 1, s, s + 1 };
        foreach (var ex in groundPlaced)
        {
            var b = ex.Bounds;
            var max = b.MaxExclusive;
            foreach (int g in gaps)
            {
                Add(max.X + g, minDeckY, b.Min.Z);
                Add(b.Min.X - maxW - g, minDeckY, b.Min.Z);
                Add(b.Min.X - minW - g, minDeckY, b.Min.Z);
                Add(b.Min.X, minDeckY, max.Z + g);
                Add(b.Min.X, minDeckY, b.Min.Z - maxW - g);
                Add(b.Min.X, minDeckY, b.Min.Z - minW - g);
            }
            if (max.Y <= maxDeckY)
            {
                Add(b.Min.X, max.Y, b.Min.Z);
                Add(max.X - machineDef.Size.X, max.Y, b.Min.Z);
                Add(b.Min.X, max.Y, max.Z - machineDef.Size.Z);
                Add(max.X - machineDef.Size.Z, max.Y, b.Min.Z);
                Add(b.Min.X, max.Y, max.Z - machineDef.Size.X);
            }
        }

        return set;
    }

    private static HashSet<string> BuildDirectedLinkPairSet(List<MachineLink> links)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
            set.Add($"{link.Source.InstanceId}->{link.Target.InstanceId}");
        return set;
    }

    private static bool ArePortsAllowedDirectFlow(
        string ownerA, string ownerB,
        PortDirection dirA, PortDirection dirB,
        HashSet<string> validDirectedPairs)
    {
        if (dirA == PortDirection.Output && dirB == PortDirection.Input)
            return validDirectedPairs.Contains($"{ownerA}->{ownerB}");
        if (dirA == PortDirection.Input && dirB == PortDirection.Output)
            return validDirectedPairs.Contains($"{ownerB}->{ownerA}");
        return validDirectedPairs.Contains($"{ownerA}->{ownerB}")
            || validDirectedPairs.Contains($"{ownerB}->{ownerA}");
    }

    private static FanClearanceRules ComputeRecipeClearanceRules(
        FactoryCatalog catalog,
        IReadOnlyList<RecipeAllocation> allocations,
        IReadOnlyList<ItemFlowRequirement> flows)
    {
        var needsIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsOut = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allocMap = allocations.ToDictionary(a => a.RecipeId, StringComparer.OrdinalIgnoreCase);
        var targetsBySource = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var flow in flows)
        {
            if (!allocMap.TryGetValue(flow.SourceId, out var srcAlloc))
                continue;

            if (!flow.TargetId.StartsWith("SURPLUS:", StringComparison.OrdinalIgnoreCase))
            {
                if (!targetsBySource.TryGetValue(flow.SourceId, out var tSet))
                {
                    tSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    targetsBySource[flow.SourceId] = tSet;
                }
                tSet.Add(flow.TargetId);
            }

            if (!allocMap.TryGetValue(flow.TargetId, out var dstAlloc))
                continue;

            int srcCount = srcAlloc.RoundedMachines;
            int dstCount = dstAlloc.RoundedMachines;

            int srcOutPorts = catalog.Machines.TryGetValue(srcAlloc.MachineId, out var sm)
                ? (sm.OutputDistribution == OutputDistribution.FirstCompatible
                    ? 1
                    : System.Math.Max(1, sm.Ports.Count(p => p.Direction != PortDirection.Input)))
                : 1;
            int dstInPorts = catalog.Machines.TryGetValue(dstAlloc.MachineId, out var dm)
                ? System.Math.Max(1, dm.Ports.Count(p => p.Direction != PortDirection.Output && !dm.IsBypassInput(p.Id)))
                : 1;

            if (srcCount > dstCount * dstInPorts || (dm is not null && dm.Buffers.Count > 1))
                needsIn.Add(dstAlloc.RecipeId);
            if (dstCount > srcCount * srcOutPorts)
                needsOut.Add(srcAlloc.RecipeId);
        }

        foreach (var (srcId, targets) in targetsBySource)
        {
            if (targets.Count > 1)
                needsOut.Add(srcId);
        }

        return new FanClearanceRules(needsIn, needsOut);
    }

    private static FanClearanceRules ComputeInstanceClearanceRules(
        List<MachineInstance> machines,
        List<MachineLink> links)
    {
        var inCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var outCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var outTargetsByInstance = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var link in links)
        {
            outCounts[link.Source.InstanceId] = outCounts.GetValueOrDefault(link.Source.InstanceId) + 1;
            inCounts[link.Target.InstanceId] = inCounts.GetValueOrDefault(link.Target.InstanceId) + 1;
            if (!outTargetsByInstance.TryGetValue(link.Source.InstanceId, out var tSet))
            {
                tSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                outTargetsByInstance[link.Source.InstanceId] = tSet;
            }
            tSet.Add(link.Target.InstanceId);
        }

        var needsIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsOut = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in machines)
        {
            int inPorts = System.Math.Max(1, m.Definition.Ports.Count(p => p.Direction != PortDirection.Output && !m.Definition.IsBypassInput(p.Id)));
            int outPorts = m.Definition.OutputDistribution == OutputDistribution.FirstCompatible
                ? 1
                : System.Math.Max(1, m.Definition.Ports.Count(p => p.Direction != PortDirection.Input));

            if (inCounts.GetValueOrDefault(m.InstanceId) > inPorts || m.Definition.Buffers.Count > 1)
                needsIn.Add(m.InstanceId);
            if (outCounts.GetValueOrDefault(m.InstanceId) > outPorts ||
                m.AssignedRecipeIds.Count > 1 ||
                (outTargetsByInstance.TryGetValue(m.InstanceId, out var targets) && targets.Count > 1))
                needsOut.Add(m.InstanceId);
        }

        return new FanClearanceRules(needsIn, needsOut);
    }

    private static Dictionary<string, int> ComputeTopologicalStages(
        IReadOnlyList<RecipeAllocation> allocations,
        IReadOnlyList<ItemFlowRequirement> flows)
    {
        var recipeIds = allocations.Select(a => a.RecipeId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var recipeSet = new HashSet<string>(recipeIds, StringComparer.OrdinalIgnoreCase);

        var inDegree = recipeIds.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var outgoing = recipeIds.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        foreach (var flow in flows)
        {
            if (recipeSet.Contains(flow.SourceId) && recipeSet.Contains(flow.TargetId) &&
                !string.Equals(flow.SourceId, flow.TargetId, StringComparison.OrdinalIgnoreCase))
            {
                if (outgoing[flow.SourceId].Add(flow.TargetId))
                    inDegree[flow.TargetId]++;
            }
        }

        var stages = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (var id in recipeIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (inDegree[id] == 0)
            {
                stages[id] = 0;
                queue.Enqueue(id);
            }
        }

        int maxStage = 0;
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            int currentStage = stages[current];
            maxStage = System.Math.Max(maxStage, currentStage);

            foreach (var next in outgoing[current])
            {
                stages[next] = System.Math.Max(stages.GetValueOrDefault(next, 0), currentStage + 1);
                inDegree[next]--;
                if (inDegree[next] == 0)
                    queue.Enqueue(next);
            }
        }

        foreach (var id in recipeIds)
        {
            if (!stages.ContainsKey(id))
                stages[id] = maxStage + 1;
        }

        return stages;
    }

    private static Dictionary<string, List<(string SourceRecipe, double Rate)>> BuildUpstreamRecipeMap(IReadOnlyList<ItemFlowRequirement> flows)
    {
        var map = new Dictionary<string, List<(string, double)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var flow in flows)
        {
            if (flow.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!map.TryGetValue(flow.TargetId, out var list))
            {
                list = new List<(string, double)>();
                map[flow.TargetId] = list;
            }
            list.Add((flow.SourceId, flow.RatePerSecond));
        }
        return map;
    }

    private static List<(MachineInstance Producer, double Weight)> CollectUpstreamInstances(
        string recipeId,
        Dictionary<string, List<(string SourceRecipe, double Rate)>> upstreamByRecipe,
        Dictionary<string, List<MachineInstance>> instancesByRecipe)
    {
        var result = new List<(MachineInstance, double)>();
        if (!upstreamByRecipe.TryGetValue(recipeId, out var sources))
            return result;

        foreach (var (srcRecipe, rate) in sources)
        {
            if (instancesByRecipe.TryGetValue(srcRecipe, out var instances))
            {
                double perInstanceWeight = instances.Count > 0 ? rate / instances.Count : rate;
                foreach (var inst in instances)
                    result.Add((inst, perInstanceWeight));
            }
        }
        return result;
    }

    private static MachineInstance? FindBestConstructivePose(
        string instanceId,
        MachineDef machineDef,
        string recipeId,
        FactoryLayout layout,
        List<MachineInstance> alreadyPlaced,
        List<(MachineInstance Producer, double Weight)> upstream,
        HashSet<string> validRecipeFlowPairs,
        bool forbidDirectIn,
        bool forbidDirectOut,
        FanClearanceRules recipeClearance,
        int minTransportSpan,
        int minDeckY,
        int maxDeckY,
        bool isGravityExtractorDeck,
        HashSet<(int X, int Z)>? avoidDropColumnsXZ,
        HashSet<(int X, int Z)> existingDropColumnsXZ,
        PlacementOptions opt,
        int minEntryLength = 1,
        bool hasUpwardSolid = true,
        bool hasSideEntryBelt = false,
        bool supportsGravityStacking = false,
        int requiredOutputHeadroom = 0)
    {
        var area = layout.BuildArea;

        // Modo dedicado para bancos de extratores nos andares superiores (pareamento costas-a-costas com poços de 1 célula)
        if (isGravityExtractorDeck)
        {
            var deckBest = FindBestUpperDeckExtractorPose(
                instanceId, machineDef, recipeId, layout, minDeckY, maxDeckY, minTransportSpan, existingDropColumnsXZ);
            if (deckBest is not null)
                return deckBest;

                        bool needsDeckAdjacent = NeedsUpperDeckAdjacentBelt(layout, machineDef);
            if (needsDeckAdjacent)
                return null;
        }

        var anchor = ComputeIdealAnchor(area, layout.Ruleset, upstream, minDeckY, maxDeckY, opt);
        var candidateOrigins = GenerateCandidateOrigins(
            machineDef, layout.Space, layout.Ruleset, alreadyPlaced, anchor, opt,
            minTransportSpan, minDeckY, maxDeckY);

        if (opt.AllowDirectCoupling && upstream.Count > 0 && upstream.Count <= 4)
        {
            var consumerInPorts = machineDef.Ports
                .Where(p => p.Direction != PortDirection.Output && !machineDef.IsBypassInput(p.Id))
                .ToList();
            foreach (var (prod, _) in upstream)
            {
                var prodOuts = prod.Definition.OutputPriority.Count > 0
                    ? TransportTopology.OrderMachineOutputs(layout, prod, prod.GetExternalPorts()).Take(1)
                    : prod.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input);
                foreach (var pOut in prodOuts)
                {
                    var ext = pOut.ExternalNeighborCell;
                    foreach (var cIn in consumerInPorts)
                    {
                        if (!pOut.Definition.CanConnectTo(cIn)) continue;
                        for (int rot = 0; rot < 4; rot++)
                        {
                            if (cIn.Face.RotateClockwiseY(rot) != pOut.WorldFace.Opposite()) continue;
                            var rotOff = GridTransform.RotateLocalCoordY(cIn.LocalOffset, machineDef.Size, rot);
                            var org = ext - rotOff;
                            if (org.Y >= minDeckY && org.Y <= maxDeckY && area.Contains(org))
                                candidateOrigins.Add(org);
                        }
                    }
                }
            }
        }
        var currentUsedBox = layout.ComputeUsedBoundingBox();

        MachineInstance? best = null;
        double bestScore = double.PositiveInfinity;

        void EvaluateOrigin(GridCoord3D origin)
        {
            for (int rot = 0; rot < 4; rot++)
            {
                var candidate = new MachineInstance(instanceId, machineDef, origin, rot, recipeId);
                if (!IsPlacementHardValid(candidate, layout, ignoreEntityId: null))
                    continue;

                double score = ScoreConstructiveCandidate(
                    candidate, layout, currentUsedBox, upstream,
                    validRecipeFlowPairs, forbidDirectIn, forbidDirectOut, recipeClearance,
                    avoidDropColumnsXZ, minTransportSpan, opt, minEntryLength,
                    hasUpwardSolid, hasSideEntryBelt, supportsGravityStacking, requiredOutputHeadroom);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
        }

        foreach (var origin in candidateOrigins)
            EvaluateOrigin(origin);

        if (best is null)
        {
            for (int y = minDeckY; y <= maxDeckY; y++)
            {
                for (int z = area.Min.Z; z < area.MaxExclusive.Z; z++)
                {
                    for (int x = area.Min.X; x < area.MaxExclusive.X; x++)
                    {
                        var origin = new GridCoord3D(x, y, z);
                        if (candidateOrigins.Contains(origin)) continue;
                        EvaluateOrigin(origin);
                    }
                }
                if (best is not null) break;
            }
        }

        return best;
    }

    private static MachineInstance? FindBestUpperDeckExtractorPose(
        string instanceId,
        MachineDef machineDef,
        string recipeId,
        FactoryLayout layout,
        int minDeckY,
        int maxDeckY,
        int minTransportSpan,
        HashSet<(int X, int Z)> existingDropColumnsXZ)
    {
        var area = layout.BuildArea;
        int sx = machineDef.Size.X;
        int sy = machineDef.Size.Y;
        int sz = machineDef.Size.Z;

                bool needsAdjacentInput = NeedsUpperDeckAdjacentBelt(layout, machineDef);
        int shaftWidth = needsAdjacentInput ? System.Math.Max(1, minTransportSpan) : 1;

        List<(int X, int Z, int Rot)> BuildPerpSlots(int startX)
        {
            var result = new List<(int X, int Z, int Rot)>();
            for (int px = startX; px + sz <= area.MaxExclusive.X; px += sz)
            {
                int cz = area.Min.Z;
                bool northOfShaft = true;
                while (cz + sx <= area.MaxExclusive.Z)
                {
                    if (northOfShaft)
                    {
                        if (cz + sx + shaftWidth <= area.MaxExclusive.Z)
                            result.Add((px, cz, 1));
                        cz += sx + shaftWidth;
                    }
                    else
                    {
                        result.Add((px, cz, 3));
                        cz += sx;
                    }
                    northOfShaft = !northOfShaft;
                }
            }
            return result;
        }

        // Plano 1 (plano padrao em Y = minDeckY, minDeckY + sy, ... + faixa perpendicular)
        var colPairs = new List<(int X, int Rot)>();
        int cx = area.Min.X;
        bool leftOfShaft = true;
        while (cx + sx <= area.MaxExclusive.X)
        {
            if (leftOfShaft)
            {
                if (cx + sx + shaftWidth <= area.MaxExclusive.X)
                    colPairs.Add((cx, 0));
                cx += sx + shaftWidth;
            }
            else
            {
                colPairs.Add((cx, 2));
                cx += sx;
            }
            leftOfShaft = !leftOfShaft;
        }

        int remStartX = colPairs.Count > 0 ? colPairs.Max(p => p.X) + sx : area.Min.X;
        var flatPerpSlots = BuildPerpSlots(remStartX);

        var flatSlots = new List<(int X, int Y, int Z, int Rot)>();
        for (int y = minDeckY; y <= maxDeckY; y += sy)
        {
            for (int c = 0; c < colPairs.Count; c += 2)
            {
                for (int z = area.Min.Z; z + sz <= area.MaxExclusive.Z; z += sz)
                {
                    flatSlots.Add((colPairs[c].X, y, z, colPairs[c].Rot));
                    if (c + 1 < colPairs.Count)
                        flatSlots.Add((colPairs[c + 1].X, y, z, colPairs[c + 1].Rot));
                }
            }
            foreach (var (px, pz, rot) in flatPerpSlots)
                flatSlots.Add((px, y, pz, rot));
        }

        // Plano 2 (escalonamento vertical: coluna baixa em Y_low encaixa sua esteira de altura 1 sob a coluna alta adjacente em Y_high = Y_low + 1)
        var bestSlots = flatSlots;
        const int beltHeight = 1;
        int staggerPitch = sy + beltHeight;
        int rowsZ = sz > 0 ? area.Size.Z / sz : 0;

        if (needsAdjacentInput && shaftWidth >= 2 && sx >= shaftWidth - 1 && rowsZ > 0 && maxDeckY >= minDeckY + beltHeight)
        {
            var lowYs = new List<int>();
            for (int y = minDeckY; y <= maxDeckY; y += staggerPitch) lowYs.Add(y);
            var highYs = new List<int>();
            for (int y = minDeckY + beltHeight; y <= maxDeckY; y += staggerPitch) highYs.Add(y);

            if (lowYs.Count > 0 && highYs.Count > 0)
            {
                int totalW = area.Size.X;
                int pairW = 2 * sx + shaftWidth;
                int tripleW = 3 * sx + shaftWidth + 1; // [Low(rot=0) | vao 1 | High(rot=0) | shaftWidth | High(rot=2)]
                int singleW = sx + shaftWidth;

                int pairCap = 2 * highYs.Count * rowsZ;
                int tripleCap = (lowYs.Count + 2 * highYs.Count) * rowsZ;
                int singleCap = highYs.Count * rowsZ;

                var dp = new int[totalW + 1];
                var prevW = new int[totalW + 1];
                var blockKind = new int[totalW + 1]; // 1=Pair, 2=TuckedTriple, 3=Single
                Array.Fill(dp, -1);
                dp[0] = 0;

                for (int w = 0; w <= totalW; w++)
                {
                    if (dp[w] < 0) continue;

                    void TryTransition(int bw, int cap, int kind)
                    {
                        int nw = w + bw;
                        if (nw > totalW) return;
                        int candCap = dp[w] + cap;
                        if (candCap > dp[nw])
                        {
                            dp[nw] = candCap;
                            prevW[nw] = w;
                            blockKind[nw] = kind;
                        }
                    }

                    TryTransition(pairW, pairCap, 1);
                    TryTransition(tripleW, tripleCap, 2);
                    TryTransition(singleW, singleCap, 3);
                }

                int bestW = 0;
                int bestTotalCap = 0;
                for (int w = 0; w <= totalW; w++)
                {
                    if (dp[w] < 0) continue;
                    int remPerp = BuildPerpSlots(area.Min.X + w).Count * lowYs.Count;
                    int totalCap = dp[w] + remPerp;
                    if (totalCap > bestTotalCap)
                    {
                        bestTotalCap = totalCap;
                        bestW = w;
                    }
                }

                if (bestTotalCap > flatSlots.Count)
                {
                    var blocks = new List<int>();
                    for (int cur = bestW; cur > 0; cur = prevW[cur])
                        blocks.Add(blockKind[cur]);
                    blocks.Reverse();

                    var flatYs = new List<int>();
                    for (int y = minDeckY; y <= maxDeckY; y += sy) flatYs.Add(y);

                    var flatGroups = new List<List<(int X, int Rot)>>();
                    var highCols = new List<(int X, int Rot)>();
                    var lowCols = new List<(int X, int Rot)>();
                    int curX = area.Min.X;
                    foreach (int kind in blocks)
                    {
                        if (kind == 1) // Par padrao compacto em Y = minDeckY, minDeckY + sy...
                        {
                            flatGroups.Add(new List<(int X, int Rot)> { (curX, 0), (curX + sx + shaftWidth, 2) });
                            curX += pairW;
                        }
                        else if (kind == 2) // Trio escalonado (Low + 1 + High + shaft + Flat)
                        {
                            lowCols.Add((curX, 0));
                            highCols.Add((curX + sx + 1, 0));
                            flatGroups.Add(new List<(int X, int Rot)> { (curX + 2 * sx + 1 + shaftWidth, 2) });
                            curX += tripleW;
                        }
                        else if (kind == 3) // Coluna simples compacta
                        {
                            flatGroups.Add(new List<(int X, int Rot)> { (curX, 0) });
                            curX += singleW;
                        }
                    }

                    var staggeredPerp = BuildPerpSlots(curX);
                    var staggeredSlots = new List<(int X, int Y, int Z, int Rot)>(bestTotalCap);

                    // Preenche corredores pareados linha-por-linha em Z para minimizar comprimento de esteira
                    foreach (int y in flatYs)
                    {
                        foreach (var group in flatGroups)
                        {
                            for (int z = area.Min.Z; z + sz <= area.MaxExclusive.Z; z += sz)
                                foreach (var (x, rot) in group)
                                    staggeredSlots.Add((x, y, z, rot));
                        }
                    }

                    foreach (int y in highYs)
                    {
                        foreach (var (x, rot) in highCols)
                        {
                            for (int z = area.Min.Z; z + sz <= area.MaxExclusive.Z; z += sz)
                                staggeredSlots.Add((x, y, z, rot));
                        }
                    }

                    foreach (int y in lowYs)
                    {
                        foreach (var (x, rot) in lowCols)
                        {
                            for (int z = area.Min.Z; z + sz <= area.MaxExclusive.Z; z += sz)
                                staggeredSlots.Add((x, y, z, rot));
                        }
                        foreach (var (px, pz, rot) in staggeredPerp)
                            staggeredSlots.Add((px, y, pz, rot));
                    }

                    if (staggeredSlots.Count > flatSlots.Count)
                        bestSlots = staggeredSlots;
                }
            }
        }

        bool IsValidDeckPose(MachineInstance cand)
        {
            if (!IsPlacementHardValid(cand, layout, ignoreEntityId: null))
                return false;
            return cand.GetExternalPorts().Any(p =>
            {
                if (p.Definition.Direction == PortDirection.Input) return false;
                if (!layout.Space.Contains(p.ExternalNeighborCell) || layout.IsCellOccupiedByPlaceable(p.ExternalNeighborCell))
                    return false;
                if (needsAdjacentInput && shaftWidth >= 2)
                {
                    var far = p.WorldCell.Step(p.WorldFace, shaftWidth);
                    if (!layout.Space.Contains(far) || layout.IsCellOccupiedByPlaceable(far))
                        return false;
                }
                return true;
            });
        }

        // Separa corredores/poços por receita de extração para evitar que dois itens distintos se encarem
        // no mesmo corredor estreito de largura 2 (onde esteiras 2xN se misturariam/colidiriam).
        (int Y, int Axis, int ShaftCoord, int AlongCoord)? GetPrimaryShaftKey(MachineInstance inst)
        {
            foreach (var p in inst.GetExternalPorts())
            {
                if (p.Definition.Direction == PortDirection.Input || p.WorldFace.IsVertical()) continue;
                var ext = p.ExternalNeighborCell;
                if (p.WorldFace is Direction3D.East or Direction3D.West)
                {
                    int minShaftX = p.WorldFace == Direction3D.East ? ext.X : ext.X - (shaftWidth - 1);
                    return (ext.Y, 0, minShaftX, ext.Z);
                }
                else
                {
                    int minShaftZ = p.WorldFace == Direction3D.South ? ext.Z : ext.Z - (shaftWidth - 1);
                    return (ext.Y, 1, minShaftZ, ext.X);
                }
            }
            return null;
        }

        var shaftSameCount = new Dictionary<(int Y, int Axis, int ShaftCoord), int>();
        var shaftForeignCoords = new Dictionary<(int Y, int Axis, int ShaftCoord), List<int>>();
        foreach (var placed in layout.Placeables.Values.OfType<MachineInstance>())
        {
            if (placed.Origin.Y < minDeckY) continue;
            var keyInfo = GetPrimaryShaftKey(placed);
            if (keyInfo is not { } sk) continue;
            var sKey = (sk.Y, sk.Axis, sk.ShaftCoord);
            bool isSame = string.Equals(placed.AssignedRecipeId, recipeId, StringComparison.OrdinalIgnoreCase);
            if (isSame)
            {
                shaftSameCount[sKey] = shaftSameCount.GetValueOrDefault(sKey) + 1;
            }
            else
            {
                if (!shaftForeignCoords.TryGetValue(sKey, out var list))
                {
                    list = new List<int>();
                    shaftForeignCoords[sKey] = list;
                }
                list.Add(sk.AlongCoord);
            }
        }

        MachineInstance? bestCand = null;
        int bestTier = int.MaxValue;
        int bestSecondary = int.MaxValue; // menor índice no Tier 0/1; maior afastamento (-minDist) no Tier 2

        for (int idx = 0; idx < bestSlots.Count; idx++)
        {
            var (x, y, z, rot) = bestSlots[idx];
            var cand = new MachineInstance(instanceId, machineDef, new GridCoord3D(x, y, z), rot, recipeId);
            if (!IsValidDeckPose(cand))
                continue;

            int tier = 1;
            int secondary = idx;
            if (GetPrimaryShaftKey(cand) is { } csk)
            {
                var sKey = (csk.Y, csk.Axis, csk.ShaftCoord);
                bool hasForeign = shaftForeignCoords.TryGetValue(sKey, out var foreignList) && foreignList.Count > 0;
                bool hasSame = shaftSameCount.GetValueOrDefault(sKey) > 0;
                if (!hasForeign && hasSame)
                {
                    tier = 0; // Continua preenchendo corredor puro do mesmo item
                    secondary = idx;
                }
                else if (!hasForeign)
                {
                    tier = 1; // Abre corredor vazio exclusivo para este item
                    secondary = idx;
                }
                else
                {
                    tier = 2; // Último recurso: fica o mais distante possível do item estrangeiro no corredor
                    int minForeignDist = foreignList!.Min(fc => System.Math.Abs(fc - csk.AlongCoord));
                    secondary = -minForeignDist * 1000 + idx;
                }
            }

            if (tier < bestTier || (tier == bestTier && secondary < bestSecondary))
            {
                bestTier = tier;
                bestSecondary = secondary;
                bestCand = cand;
                if (tier == 0) break; // Primeiro slot válido em corredor puro do mesmo item já é ótimo
            }
        }

        return bestCand;
    }

    private static GridCoord3D ComputeIdealAnchor(
        BoundingBox3D area,
        GameRuleset ruleset,
        List<(MachineInstance Producer, double Weight)> upstream,
        int minDeckY,
        int maxDeckY,
        PlacementOptions opt)
    {
        int margin = System.Math.Max(1, opt.CorridorSpacing);

        if (upstream.Count > 0)
        {
            double sumX = 0, sumY = 0, sumZ = 0, totalW = 0;
            foreach (var (prod, w) in upstream)
            {
                double weight = System.Math.Max(0.01, w);
                sumX += (prod.Bounds.MaxExclusive.X + margin) * weight;
                sumY += prod.Origin.Y * weight;
                sumZ += prod.Origin.Z * weight;
                totalW += weight;
            }

            int ax = Clamp((int)System.Math.Round(sumX / totalW), area.Min.X, area.MaxExclusive.X - 1);
            int ay = ruleset.Is3D ? Clamp((int)System.Math.Round(sumY / totalW), minDeckY, maxDeckY) : area.Min.Y;
            int az = Clamp((int)System.Math.Round(sumZ / totalW), area.Min.Z, area.MaxExclusive.Z - 1);
            return new GridCoord3D(ax, ay, az);
        }

        int startX = Clamp(area.Min.X + margin, area.Min.X, area.MaxExclusive.X - 1);
        int startZ = Clamp(area.Min.Z + margin, area.Min.Z, area.MaxExclusive.Z - 1);
        return new GridCoord3D(startX, minDeckY, startZ);
    }

    private static HashSet<GridCoord3D> GenerateCandidateOrigins(
        MachineDef machineDef,
        BuildSpace space,
        GameRuleset ruleset,
        List<MachineInstance> alreadyPlaced,
        GridCoord3D anchor,
        PlacementOptions opt,
        int minTransportSpan,
        int minDeckY,
        int maxDeckY)
    {
        var area = space.OverallBounds;
        var candidates = new HashSet<GridCoord3D>();
        int s = System.Math.Max(opt.CorridorSpacing, minTransportSpan);
        int maxDim = System.Math.Max(machineDef.Size.X, machineDef.Size.Z);

        void TryAdd(int x, int y, int z)
        {
            if (x >= area.Min.X && x < area.MaxExclusive.X &&
                y >= minDeckY && y <= maxDeckY &&
                z >= area.Min.Z && z < area.MaxExclusive.Z &&
                (ruleset.Is3D || y == 0))
            {
                candidates.Add(new GridCoord3D(x, y, z));
            }
        }

        for (int dz = -4; dz <= 4; dz++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                TryAdd(anchor.X + dx, anchor.Y, anchor.Z + dz);
                if (ruleset.Is3D)
                {
                    TryAdd(anchor.X + dx, anchor.Y + 1, anchor.Z + dz);
                    TryAdd(anchor.X + dx, anchor.Y - 1, anchor.Z + dz);
                }
            }
        }

        TryAdd(area.Min.X, minDeckY, area.Min.Z);
        TryAdd(area.Min.X + s, minDeckY, area.Min.Z + s);

        if (ruleset.Is3D)
        {
            foreach (var plat in space.Platforms)
            {
                TryAdd(plat.MinX, plat.FloorY, plat.MinZ);
                TryAdd(plat.MinX + s, plat.FloorY, plat.MinZ + s);
                TryAdd(plat.MinX + plat.SizeX / 2, plat.FloorY, plat.MinZ + plat.SizeZ / 2);
            }
        }

        var candPortsByRot = new IReadOnlyList<WorldPort>[4];
        for (int r = 0; r < 4; r++)
            candPortsByRot[r] = new MachineInstance("__probe", machineDef, GridCoord3D.Zero, r).GetExternalPorts();

        var gaps = new HashSet<int> { 0, opt.CorridorSpacing, s, s + 1 };
        foreach (var existing in alreadyPlaced)
        {
            var b = existing.Bounds;
            var max = b.MaxExclusive;

            // Gera origens exatas de acoplamento direto porta-a-porta para maquinas no mesmo andar Y
            if (opt.AllowDirectCoupling && b.Min.Y <= maxDeckY && max.Y > minDeckY)
            {
                foreach (var exPort in existing.GetExternalPorts())
                {
                    if (exPort.Definition.Direction == PortDirection.Input) continue;
                    var targetCell = exPort.ExternalNeighborCell;
                    var neededFace = exPort.WorldFace.Opposite();
                    for (int r = 0; r < 4; r++)
                    {
                        foreach (var cp in candPortsByRot[r])
                        {
                            if (cp.Definition.Direction == PortDirection.Output || machineDef.IsBypassInput(cp.Definition.Id))
                                continue;
                            if (cp.WorldFace != neededFace || !exPort.Definition.CanConnectTo(cp.Definition))
                                continue;
                            TryAdd(targetCell.X - cp.WorldCell.X, targetCell.Y - cp.WorldCell.Y, targetCell.Z - cp.WorldCell.Z);
                        }
                    }
                }
            }

            // Gera origens exatas frente-a-frente compartilhando o mesmo corredor coletor (largura minTransportSpan)
            if (b.Min.Y <= maxDeckY && max.Y > minDeckY)
            {
                foreach (var exPort in existing.GetExternalPorts())
                {
                    if (exPort.Definition.Direction == PortDirection.Input || exPort.WorldFace.IsVertical()) continue;
                    var oppExtTarget = exPort.WorldCell.Step(exPort.WorldFace, System.Math.Max(1, minTransportSpan));
                    var neededOutFace = exPort.WorldFace.Opposite();
                    for (int r = 0; r < 4; r++)
                    {
                        foreach (var cp in candPortsByRot[r])
                        {
                            if (cp.Definition.Direction == PortDirection.Input || cp.WorldFace != neededOutFace) continue;
                            var relExt = cp.ExternalNeighborCell;
                            TryAdd(oppExtTarget.X - relExt.X, oppExtTarget.Y - relExt.Y, oppExtTarget.Z - relExt.Z);
                            if (ruleset.Is3D)
                                TryAdd(oppExtTarget.X - relExt.X, max.Y, oppExtTarget.Z - relExt.Z);
                        }
                    }
                }
            }

            foreach (int gap in gaps)
            {
                for (int shift = -1; shift <= 1; shift++)
                {
                    TryAdd(max.X + gap, b.Min.Y, b.Min.Z + shift);
                    TryAdd(b.Min.X - maxDim - gap, b.Min.Y, b.Min.Z + shift);
                    TryAdd(b.Min.X + shift, b.Min.Y, max.Z + gap);
                    TryAdd(b.Min.X + shift, b.Min.Y, b.Min.Z - maxDim - gap);
                }
            }

            if (ruleset.Is3D)
            {
                TryAdd(b.Min.X, max.Y, b.Min.Z);
                TryAdd(b.Min.X, max.Y + 1, b.Min.Z);
                if (max.Y <= maxDeckY)
                {
                    TryAdd(max.X - machineDef.Size.X, max.Y, b.Min.Z);
                    TryAdd(b.Min.X, max.Y, max.Z - machineDef.Size.Z);
                    TryAdd(max.X - machineDef.Size.Z, max.Y, b.Min.Z);
                    TryAdd(b.Min.X, max.Y, max.Z - machineDef.Size.X);
                }
            }
        }

        // Grade espaçada no piso livre para posicionar processadores sob poços de gravidade
        if (maxDeckY == minDeckY && alreadyPlaced.All(m => m.Origin.Y > maxDeckY))
        {
            int gx = System.Math.Max(2, machineDef.Size.X + s);
            int gz = System.Math.Max(2, machineDef.Size.Z + s);
            for (int z = area.Min.Z + 1; z + machineDef.Size.Z < area.MaxExclusive.Z; z += gz)
                for (int x = area.Min.X + 1; x + machineDef.Size.X < area.MaxExclusive.X; x += gx)
                    TryAdd(x, minDeckY, z);
        }

        return candidates;
    }

    private static double ScoreConstructiveCandidate(
        MachineInstance candidate,
        FactoryLayout layout,
        BoundingBox3D? currentUsedBox,
        List<(MachineInstance Producer, double Weight)> upstream,
        HashSet<string> validRecipeFlowPairs,
        bool forbidDirectIn,
        bool forbidDirectOut,
        FanClearanceRules recipeClearance,
        HashSet<(int X, int Z)>? avoidDropColumnsXZ,
        int minTransportSpan,
        PlacementOptions opt,
        int minEntryLength = 1,
        bool hasUpwardSolid = true,
        bool hasSideEntryBelt = false,
        bool supportsGravityStacking = false,
        int requiredOutputHeadroom = 0)
    {
        double cost = 0.0;
        var candPorts = candidate.GetExternalPorts();
        string candRecipe = candidate.AssignedRecipeId ?? string.Empty;
        int minUpstreamY = upstream.Count > 0 ? upstream.Min(u => u.Producer.Origin.Y) : int.MaxValue;

        foreach (var (producer, weight) in upstream)
        {
            double dist = ComputeMinCompatiblePortDistance(producer, candidate, out bool directCoupled, layout, hasUpwardSolid);
            cost += opt.WirelengthWeight * System.Math.Max(0.25, weight) * dist;
            if (directCoupled)
            {
                bool prodNeedsOutSpace = producer.AssignedRecipeIds.Count > 1 ||
                    producer.AssignedRecipeIds.Any(recipeClearance.NeedsOutputClearance.Contains);
                cost += (forbidDirectIn || prodNeedsOutSpace) ? opt.BlockedPortPenalty : -opt.DirectCouplingBonus * (upstream.Count == 1 ? 4.5 : 1.0);
            }
        }

        var newUnion = currentUsedBox.HasValue ? currentUsedBox.Value.Union(candidate.Bounds) : candidate.Bounds;
        cost += opt.CompactnessWeight * (newUnion.FootprintArea + opt.HeightWeight * newUnion.Size.Y);
        // Em layouts densos por gravidade, empilhar uma máquina baixa diretamente sobre outra máquina baixa
        // (ex.: furnace h=2 em Y=2 sobre laser cutter h=2 em Y=0) economiza 100% da área de piso sem precisar de rampa.
        bool stackedAboveProcessor = supportsGravityStacking && candidate.Origin.Y > layout.BuildArea.Min.Y &&
            upstream.Count > 0 && candidate.Origin.Y <= minUpstreamY &&
            layout.IsCellOccupiedByPlaceable(new GridCoord3D(candidate.Origin.X, candidate.Origin.Y - 1, candidate.Origin.Z));
        if (stackedAboveProcessor)
            cost -= 35.0;
        else
            cost += candidate.Origin.Y * opt.HeightWeight * (supportsGravityStacking && upstream.Count == 0 ? 0.45 : 1.5);

        // Evita colar processadoras nas bordas da plot quando há peças de transporte largas (ex.: 3x1x2)
        if (candidate.Definition.Ports.Any(p => p.Direction != PortDirection.Output))
        {
            var area = layout.BuildArea;
            var cb = candidate.Bounds;
            if (cb.Min.X == area.Min.X || cb.MaxExclusive.X == area.MaxExclusive.X ||
                cb.Min.Z == area.Min.Z || cb.MaxExclusive.Z == area.MaxExclusive.Z)
                cost += 18.0;

            if (requiredOutputHeadroom > 0)
            {
                var primOut = candidate.Definition.OutputPriority.Count > 0
                    ? TransportTopology.OrderMachineOutputs(layout, candidate, candPorts).FirstOrDefault()
                    : candPorts.FirstOrDefault(p => p.Definition.Direction != PortDirection.Input && !p.WorldFace.IsVertical());
                if (primOut.Definition is not null && !primOut.WorldFace.IsVertical())
                {
                    int roomToWall = primOut.WorldFace switch
                    {
                        Direction3D.East  => (area.MaxExclusive.X - 1) - primOut.WorldCell.X,
                        Direction3D.West  => primOut.WorldCell.X - area.Min.X,
                        Direction3D.South => (area.MaxExclusive.Z - 1) - primOut.WorldCell.Z,
                        Direction3D.North => primOut.WorldCell.Z - area.Min.Z,
                        _ => requiredOutputHeadroom
                    };
                    if (roomToWall < requiredOutputHeadroom)
                        cost += 220.0 + (requiredOutputHeadroom - roomToWall) * 40.0;

                    // Garante espaço físico mínimo à frente da saída prioritária: evita becos sem saída contra a parede
                    // (roomToWall < minTransportSpan) e reserva bolsão completo 3x2 para máquinas de fanout (forbidDirectOut).
                    if (minTransportSpan >= 2 || minEntryLength >= 2)
                    {
                        var outNeighbor = primOut.ExternalNeighborCell;
                        bool directOutAllowed = opt.AllowDirectCoupling && !forbidDirectOut &&
                            layout.Space.Contains(outNeighbor) &&
                            (layout.Space.FixedAnchors.Any(a => a.Kind == FixedAnchorKind.SellZone && a.Bounds.Contains(outNeighbor)) ||
                             layout.GetPlaceableIdsAt(outNeighbor).Any(id =>
                                 layout.Placeables.TryGetValue(id, out var pl) && pl is MachineInstance om &&
                                 validRecipeFlowPairs.Contains($"{candRecipe}->{om.AssignedRecipeId ?? string.Empty}") &&
                                 om.GetExternalPorts().Any(op => op.Definition.Direction != PortDirection.Output && primOut.IsDirectlyConnectedTo(op))));
                        if (!directOutAllowed)
                        {
                            if (roomToWall < minTransportSpan)
                                cost += opt.BlockedPortPenalty * 18.0;
                            else if (forbidDirectOut &&
                                !IsHorizontalEntryFootprintClear(layout, primOut, candidate.InstanceId, System.Math.Max(minTransportSpan + 1, 3), minTransportSpan))
                                cost += opt.BlockedPortPenalty * 18.0;
                        }
                    }
                }
            }
        }

        if (avoidDropColumnsXZ is { Count: > 0 })
        {
            var b = candidate.Bounds;
            var max = b.MaxExclusive;
            for (int z = b.Min.Z; z < max.Z; z++)
                for (int x = b.Min.X; x < max.X; x++)
                    if (avoidDropColumnsXZ.Contains((x, z)))
                        cost += 8.0;
        }

        // Garante acessibilidade individual de cada buffer (ex.: slot1 e slot2 do Dual Assembler) no piso alcancavel
        if (candidate.Definition.Buffers.Count > 0)
        {
            int reachableYLimit = (!hasUpwardSolid && upstream.Count > 0) ? minUpstreamY : candidate.Origin.Y;
            foreach (var buf in candidate.Definition.Buffers)
            {
                bool hasAnyBufPort = false;
                bool hasAccessibleBufPort = false;
                bool hasCorridorBufPort = false;

                foreach (var bp in candPorts)
                {
                    if (bp.Definition.Direction == PortDirection.Output || candidate.Definition.IsBypassInput(bp.Definition.Id))
                        continue;
                    var path = candidate.Definition.InputPaths.GetValueOrDefault(bp.Definition.Id);
                    if (!string.Equals(path?.BufferId, buf.Key, StringComparison.OrdinalIgnoreCase))
                        continue;

                    hasAnyBufPort = true;
                    bool reachable = (!bp.WorldFace.IsVertical() && bp.WorldCell.Y <= reachableYLimit)
                        || (bp.WorldFace == Direction3D.Up && bp.Definition.CapturesAirborne && bp.ExternalNeighborCell.Y <= reachableYLimit)
                        || (hasUpwardSolid && !bp.WorldFace.IsVertical());
                    if (!reachable) continue;

                    var nCell = bp.ExternalNeighborCell;
                    if (!layout.Space.Contains(nCell) || layout.Space.IsCellOccupiedByAnchor(nCell))
                        continue;

                    var occs = layout.GetPlaceableIdsAt(nCell);
                    if (occs.Count == 0)
                    {
                        hasAccessibleBufPort = true;
                        if (minTransportSpan <= 1)
                        {
                            hasCorridorBufPort = true;
                            break;
                        }
                        var farCell = nCell.Step(bp.WorldFace);
                        if (layout.Space.Contains(farCell) && !layout.Space.IsCellOccupiedByAnchor(farCell) &&
                            !layout.IsCellOccupiedByPlaceable(farCell))
                        {
                            hasCorridorBufPort = true;
                            break;
                        }
                    }
                    else if (!forbidDirectIn && opt.AllowDirectCoupling)
                    {
                        foreach (var occId in occs)
                        {
                            if (layout.Placeables.TryGetValue(occId, out var opl) && opl is MachineInstance om &&
                                om.AssignedRecipeIds.Count <= 1 &&
                                validRecipeFlowPairs.Contains($"{om.AssignedRecipeId ?? string.Empty}->{candRecipe}") &&
                                om.GetExternalPorts().Any(op => op.Definition.Direction != PortDirection.Input && op.IsDirectlyConnectedTo(bp)))
                            {
                                hasAccessibleBufPort = true;
                                hasCorridorBufPort = true;
                                break;
                            }
                        }
                        if (hasCorridorBufPort) break;
                    }
                }

                if (hasAnyBufPort)
                {
                    // Hierarquia estrita: corredor completo (0) < vão de 1 célula (14x) < buffer 100% bloqueado (40x).
                    // Jamais deve preferir encostar um buffer na parede/mina superior em vez de deixar corredor livre.
                    if (!hasAccessibleBufPort)
                        cost += opt.BlockedPortPenalty * 40.0;
                    else if (!hasCorridorBufPort)
                        cost += opt.BlockedPortPenalty * 14.0;
                }
            }
        }

        // 1. Checa portas da nova máquina sem levitar por portas opcionais/Down
int totalInPorts = 0, freeInPorts = 0;
        int totalHorizInPorts = 0, accessibleHorizInPorts = 0;
        int totalReachableInPorts = 0, accessibleReachableInPorts = 0;
        int totalOutPorts = 0, freeOutPorts = 0;

        foreach (var port in candPorts)
        {
            bool isIn = port.Definition.Direction != PortDirection.Output && !candidate.Definition.IsBypassInput(port.Definition.Id);
            bool isOut = port.Definition.Direction != PortDirection.Input;
            bool isHorizIn = isIn && !port.WorldFace.IsVertical();
            bool isReachableIn = isIn && (hasUpwardSolid || upstream.Count == 0
                ? (!port.WorldFace.IsVertical() && port.WorldCell.Y == candidate.Origin.Y)
                : ((!port.WorldFace.IsVertical() && port.WorldCell.Y <= minUpstreamY)
                    || (port.WorldFace == Direction3D.Up && port.Definition.CapturesAirborne && port.ExternalNeighborCell.Y <= minUpstreamY)));
            if (isIn) totalInPorts++;
            if (isHorizIn) totalHorizInPorts++;
            if (isReachableIn) totalReachableInPorts++;
            if (isOut) totalOutPorts++;

            var neighborCell = port.ExternalNeighborCell;
            if (!layout.Space.Contains(neighborCell))
            {
                cost += isOut
                    ? opt.BlockedPortPenalty * 25.0
                    : (port.Definition.Required ? opt.BlockedPortPenalty : 0.05);
                continue;
            }

            if (layout.Space.IsCellOccupiedByAnchor(neighborCell))
            {
                bool directSell = isOut && opt.AllowDirectCoupling && !forbidDirectOut
                    && layout.Space.FixedAnchors.Any(a => a.Kind == FixedAnchorKind.SellZone && a.Bounds.Contains(neighborCell));
                bool directSource = isIn && opt.AllowDirectCoupling && !forbidDirectIn
                    && layout.Space.FixedAnchors.Any(a => a.Kind == FixedAnchorKind.InputSource && a.Bounds.Contains(neighborCell));

                if (directSell)
                {
                    freeOutPorts++;
                }
                else if (directSource)
                {
                    freeInPorts++;
                    if (isHorizIn) accessibleHorizInPorts++;
                    if (isReachableIn) accessibleReachableInPorts++;
                }
                else
                {
                    cost += isOut
                        ? opt.BlockedPortPenalty * 25.0
                        : (port.Definition.Required ? opt.BlockedPortPenalty : 0.05);
                }
                continue;
            }

            bool blocked = false;
            bool validDirect = false;
            foreach (var occId in layout.GetPlaceableIdsAt(neighborCell))
            {
                if (string.Equals(occId, candidate.InstanceId, StringComparison.OrdinalIgnoreCase)) continue;
                blocked = true;

                if (layout.Placeables.TryGetValue(occId, out var other) && other is MachineInstance otherM)
                {
                    string otherRecipe = otherM.AssignedRecipeId ?? string.Empty;
                    bool otherForbidIn = otherM.Definition.Buffers.Count > 1 ||
                        otherM.AssignedRecipeIds.Any(recipeClearance.NeedsInputClearance.Contains);
                    bool otherForbidOut = otherM.AssignedRecipeIds.Count > 1 ||
                        otherM.AssignedRecipeIds.Any(recipeClearance.NeedsOutputClearance.Contains);

                    foreach (var otherPort in otherM.GetExternalPorts())
                    {
                        if (!opt.AllowDirectCoupling || candidate.Definition.IsBypassInput(port.Definition.Id) || otherM.Definition.IsBypassInput(otherPort.Definition.Id) || !port.IsDirectlyConnectedTo(otherPort)) continue;
                        if (!ArePortsAllowedDirectFlow(candRecipe, otherRecipe, port.Definition.Direction, otherPort.Definition.Direction, validRecipeFlowPairs))
                            continue;

                        bool forbidThis =
                            (forbidDirectIn && port.Definition.Direction == PortDirection.Input) ||
                            (forbidDirectOut && port.Definition.Direction == PortDirection.Output) ||
                            (otherForbidIn && otherPort.Definition.Direction == PortDirection.Input) ||
                            (otherForbidOut && otherPort.Definition.Direction == PortDirection.Output);

                        if (!forbidThis) { validDirect = true; break; }
                    }
                }
            }

            if (!blocked || validDirect)
            {
                if (isIn)
                {
                    freeInPorts++;
                    if (isHorizIn)
                    {
                        if (validDirect || (minEntryLength <= 1 && minTransportSpan <= 1))
                        {
                            accessibleHorizInPorts++;
                            if (isReachableIn) accessibleReachableInPorts++;
                        }
                        else
                        {
                            bool entryClear = IsHorizontalEntryFootprintClear(layout, port, candidate.InstanceId, minEntryLength, minTransportSpan);
                            if (entryClear)
                            {
                                accessibleHorizInPorts++;
                                if (isReachableIn) accessibleReachableInPorts++;
                            }
                            else cost += opt.BlockedPortPenalty * (candidate.Definition.Buffers.Count > 1 ? 12.0 : 0.45);
                        }
                    }
                    else if (isReachableIn)
                    {
                        accessibleReachableInPorts++;
                    }
                }
                if (isOut)
                {
                    freeOutPorts++;
                    if (!validDirect && minTransportSpan >= 2)
                    {
                        bool tightBlocked = false;
                        for (int step = 2; step <= minTransportSpan; step++)
                        {
                            var farCell = port.WorldCell.Step(port.WorldFace, step);
                            if (!layout.Space.Contains(farCell) || layout.Space.IsCellOccupiedByAnchor(farCell) || layout.IsCellOccupiedByPlaceable(farCell))
                            {
                                cost += opt.BlockedPortPenalty * 12.0;
                                tightBlocked = true;
                                break;
                            }
                        }
                        if (!tightBlocked)
                        {
                            for (int step = minTransportSpan + 1; step <= minTransportSpan + 2; step++)
                            {
                                var farCell = port.WorldCell.Step(port.WorldFace, step);
                                if (!layout.Space.Contains(farCell) || layout.Space.IsCellOccupiedByAnchor(farCell))
                                {
                                    cost += opt.BlockedPortPenalty * 0.25;
                                    break;
                                }
                                if (layout.IsCellOccupiedByPlaceable(farCell))
                                {
                                    bool faceToFaceShared = hasSideEntryBelt && step == minTransportSpan + 1
                                        && layout.GetPlaceableIdsAt(farCell).Any(oid =>
                                            layout.Placeables.TryGetValue(oid, out var opl) && opl is MachineInstance om &&
                                            CanShareCollectorCorridor(candidate, om, layout) &&
                                            om.GetExternalPorts().Any(op =>
                                                op.Definition.Direction != PortDirection.Input &&
                                                op.WorldFace == port.WorldFace.Opposite() &&
                                                op.WorldCell == farCell));
                                    if (!faceToFaceShared)
                                        cost += opt.BlockedPortPenalty * 0.25;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                bool secondaryOnDirectFace = isOut && !forbidDirectOut && candidate.AssignedRecipeIds.Count <= 1 && opt.AllowDirectCoupling &&
                    candPorts.Any(op =>
                        op.Definition.Direction != PortDirection.Input &&
                        op.WorldFace == port.WorldFace &&
                        !op.Key.Equals(port.Key) &&
                        layout.GetPlaceableIdsAt(op.ExternalNeighborCell).Any(occId =>
                            !string.Equals(occId, candidate.InstanceId, StringComparison.OrdinalIgnoreCase) &&
                            layout.Placeables.TryGetValue(occId, out var occPl) &&
                            occPl is MachineInstance occM &&
                            occM.Definition.Buffers.Count <= 1 &&
                            !occM.AssignedRecipeIds.Any(recipeClearance.NeedsInputClearance.Contains) &&
                            occM.GetExternalPorts().Any(tp =>
                                !occM.Definition.IsBypassInput(tp.Definition.Id) &&
                                op.IsDirectlyConnectedTo(tp) &&
                                ArePortsAllowedDirectFlow(candRecipe, occM.AssignedRecipeId ?? string.Empty, op.Definition.Direction, tp.Definition.Direction, validRecipeFlowPairs))));

                if (!secondaryOnDirectFace)
                {
                    cost += isOut
                        ? opt.BlockedPortPenalty * 25.0
                        : (port.Definition.Required ? opt.BlockedPortPenalty : 0.25);
                }
            }
        }

        if (totalInPorts > 0 && freeInPorts == 0) cost += opt.BlockedPortPenalty;
        if (totalHorizInPorts > 0 && accessibleHorizInPorts == 0) cost += opt.BlockedPortPenalty * 15.0;
        if (totalReachableInPorts > 0 && accessibleReachableInPorts == 0) cost += opt.BlockedPortPenalty * 25.0;
        if (totalOutPorts > 0 && freeOutPorts == 0) cost += opt.BlockedPortPenalty;

        // 2. Checa se o corpo da nova máquina tampa portas críticas de máquinas já posicionadas
        foreach (var existing in layout.Placeables.Values.OfType<MachineInstance>())
        {
            string exRecipe = existing.AssignedRecipeId ?? string.Empty;
            bool exForbidIn = existing.Definition.Buffers.Count > 1 ||
                existing.AssignedRecipeIds.Any(recipeClearance.NeedsInputClearance.Contains);
            bool exForbidOut = existing.AssignedRecipeIds.Count > 1 ||
                existing.AssignedRecipeIds.Any(recipeClearance.NeedsOutputClearance.Contains);

            foreach (var exPort in existing.GetExternalPorts())
            {
                bool hitsNear = candidate.Bounds.Contains(exPort.ExternalNeighborCell);
                if (!hitsNear)
                {
                    bool exIsGroundHorizIn = exPort.Definition.Direction != PortDirection.Output
                        && !existing.Definition.IsBypassInput(exPort.Definition.Id)
                        && !exPort.WorldFace.IsVertical()
                        && exPort.WorldCell.Y == existing.Origin.Y;
                    if (exIsGroundHorizIn && (minEntryLength >= 2 || minTransportSpan >= 2))
                    {
                        bool alreadyDirectIn = opt.AllowDirectCoupling && layout.GetPlaceableIdsAt(exPort.ExternalNeighborCell).Count > 0;
                        if (!alreadyDirectIn &&
                            IsHorizontalEntryFootprintClear(layout, exPort, existing.InstanceId, minEntryLength, minTransportSpan) &&
                            !IsHorizontalEntryFootprintClear(layout, exPort, existing.InstanceId, minEntryLength, minTransportSpan, candidate.Bounds))
                        {
                            cost += opt.BlockedPortPenalty * (existing.Definition.Buffers.Count > 1 ? 25.0 : 12.0);
                        }
                    }

                    if (minTransportSpan >= 2 && exPort.Definition.Direction != PortDirection.Input)
                    {
                        bool alreadyDirect = opt.AllowDirectCoupling && layout.GetPlaceableIdsAt(exPort.ExternalNeighborCell).Count > 0;
                        if (!alreadyDirect)
                        {
                            bool hitTight = false;
                            int reqOutLen = exForbidOut ? System.Math.Max(minTransportSpan + 1, 3) : minTransportSpan;
                            if (!exPort.WorldFace.IsVertical() &&
                                existing.Definition.Ports.Any(p => p.Direction != PortDirection.Output) &&
                                IsHorizontalEntryFootprintClear(layout, exPort, existing.InstanceId, reqOutLen, minTransportSpan) &&
                                !IsHorizontalEntryFootprintClear(layout, exPort, existing.InstanceId, reqOutLen, minTransportSpan, candidate.Bounds))
                            {
                                cost += opt.BlockedPortPenalty * 16.0;
                                hitTight = true;
                            }
                            for (int step = 2; step <= minTransportSpan && !hitTight; step++)
                            {
                                if (candidate.Bounds.Contains(exPort.WorldCell.Step(exPort.WorldFace, step)))
                                {
                                    cost += opt.BlockedPortPenalty * 12.0;
                                    hitTight = true;
                                    break;
                                }
                            }
                            bool sharedCorridorPair = hasSideEntryBelt && CanShareCollectorCorridor(candidate, existing, layout);
                            bool isExactFaceToFace = sharedCorridorPair && candPorts.Any(cp =>
                                cp.Definition.Direction != PortDirection.Input &&
                                cp.WorldCell.Y == exPort.WorldCell.Y &&
                                cp.WorldFace == exPort.WorldFace.Opposite() &&
                                cp.ExternalNeighborCell == exPort.WorldCell.Step(exPort.WorldFace, System.Math.Max(1, minTransportSpan)));

                            if (!hitTight)
                            {
                                for (int step = minTransportSpan + 1; step <= minTransportSpan + 2; step++)
                                {
                                    if (candidate.Bounds.Contains(exPort.WorldCell.Step(exPort.WorldFace, step)))
                                    {
                                        if (!(isExactFaceToFace && step == minTransportSpan + 1))
                                            cost += opt.BlockedPortPenalty * 0.25;
                                        break;
                                    }
                                }
                            }

                            if (isExactFaceToFace)
                            {
                                // Recompensa pareamento frente-a-frente no mesmo corredor coletor (economiza 50% de esteira!)
                                cost -= 18.0;
                            }
                            else
                            {
                                // Evita duas maquinas incompatíveis no mesmo andar Y apontando saidas para a mesma faixa de esteira
                                bool exactOutputClash = false;
                                bool adjOutputClash = false;
                                foreach (var cPort in candPorts)
                                {
                                    if (cPort.Definition.Direction == PortDirection.Input || cPort.WorldCell.Y != exPort.WorldCell.Y)
                                        continue;
                                    for (int s1 = 1; s1 <= minTransportSpan && !exactOutputClash; s1++)
                                    {
                                        var cCell = cPort.WorldCell.Step(cPort.WorldFace, s1);
                                        for (int s2 = 1; s2 <= minTransportSpan; s2++)
                                        {
                                            var eCell = exPort.WorldCell.Step(exPort.WorldFace, s2);
                                            int md = System.Math.Abs(cCell.X - eCell.X) + System.Math.Abs(cCell.Z - eCell.Z);
                                            if (md == 0) { exactOutputClash = true; break; }
                                            if (md == 1) adjOutputClash = true;
                                        }
                                    }
                                    if (exactOutputClash) break;
                                }
                                if (exactOutputClash)
                                    cost += opt.BlockedPortPenalty * 12.0;
                                else if (adjOutputClash)
                                    cost += opt.BlockedPortPenalty * 1.5;
                            }

                            // Evita sobreposicao entre a faixa de saida da maquina existente e a faixa de entrada horizontal da candidata
                            if (minEntryLength >= 2)
                            {
                                bool outInZoneConflict = false;
                                foreach (var cPort in candPorts)
                                {
                                    if (cPort.Definition.Direction == PortDirection.Output
                                        || candidate.Definition.IsBypassInput(cPort.Definition.Id)
                                        || cPort.WorldFace.IsVertical()
                                        || cPort.WorldCell.Y != exPort.WorldCell.Y)
                                        continue;

                                    for (int s1 = 1; s1 <= minEntryLength && !outInZoneConflict; s1++)
                                    {
                                        var cCell = cPort.WorldCell.Step(cPort.WorldFace, s1);
                                        for (int s2 = 1; s2 <= minTransportSpan; s2++)
                                        {
                                            var eCell = exPort.WorldCell.Step(exPort.WorldFace, s2);
                                            if (cCell == eCell)
                                            {
                                                outInZoneConflict = true;
                                                break;
                                            }
                                        }
                                    }
                                    if (outInZoneConflict)
                                    {
                                        cost += opt.BlockedPortPenalty * 0.85;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    continue;
                }


                bool validDirect = false;
                foreach (var cp in candPorts)
                {
                    if (!opt.AllowDirectCoupling || existing.Definition.IsBypassInput(exPort.Definition.Id) || candidate.Definition.IsBypassInput(cp.Definition.Id) || !exPort.IsDirectlyConnectedTo(cp)) continue;
                    if (!ArePortsAllowedDirectFlow(exRecipe, candRecipe, exPort.Definition.Direction, cp.Definition.Direction, validRecipeFlowPairs))
                        continue;

                    bool forbidThis =
                        (exForbidIn && exPort.Definition.Direction == PortDirection.Input) ||
                        (exForbidOut && exPort.Definition.Direction == PortDirection.Output) ||
                        (forbidDirectIn && cp.Definition.Direction == PortDirection.Input) ||
                        (forbidDirectOut && cp.Definition.Direction == PortDirection.Output);

                    if (!forbidThis) { validDirect = true; break; }
                }

                if (!validDirect)
                {
                    if (exPort.Definition.Direction != PortDirection.Input)
                    {
                        bool secondaryOnDirectFace = !exForbidOut && !forbidDirectIn && candidate.Definition.Buffers.Count <= 1 && opt.AllowDirectCoupling &&
                            existing.GetExternalPorts().Any(op =>
                                op.Definition.Direction != PortDirection.Input &&
                                op.WorldFace == exPort.WorldFace &&
                                !op.Key.Equals(exPort.Key) &&
                                candPorts.Any(cp =>
                                    !candidate.Definition.IsBypassInput(cp.Definition.Id) &&
                                    op.IsDirectlyConnectedTo(cp) &&
                                    ArePortsAllowedDirectFlow(exRecipe, candRecipe, op.Definition.Direction, cp.Definition.Direction, validRecipeFlowPairs)));

                        if (!secondaryOnDirectFace)
                            cost += opt.BlockedPortPenalty * 25.0;
                    }
                    else
                    {
                        bool critical = exPort.Definition.Required;
                        cost += critical ? opt.BlockedPortPenalty : 0.25;
                    }
                }
            }
        }

        // 2b. Recompensa empilhamento 3D sobre o mesmo eixo coletor (reduz comprimento e custo de esteira)
        if (supportsGravityStacking && upstream.Count == 0)
        {
            bool stackedOverCollector = false;
            bool alignedOnCollectorAxis = false;
            foreach (var cPort in candPorts)
            {
                if (cPort.Definition.Direction == PortDirection.Input || cPort.WorldFace.IsVertical()) continue;
                var cExt = cPort.ExternalNeighborCell;
                foreach (var existing in layout.Placeables.Values.OfType<MachineInstance>())
                {
                    if (!CanShareCollectorCorridor(candidate, existing, layout)) continue;
                    foreach (var exPort in existing.GetExternalPorts())
                    {
                        if (exPort.Definition.Direction == PortDirection.Input || exPort.WorldFace.IsVertical()) continue;
                        var eExt = exPort.ExternalNeighborCell;
                        if (cPort.WorldCell.Y > exPort.WorldCell.Y && cExt.X == eExt.X && cExt.Z == eExt.Z && cPort.WorldFace == exPort.WorldFace)
                        {
                            stackedOverCollector = true;
                            break;
                        }
                        if (cPort.WorldCell.Y == exPort.WorldCell.Y && cPort.WorldFace == exPort.WorldFace)
                        {
                            bool alongZ = cPort.WorldFace is Direction3D.East or Direction3D.West;
                            if ((alongZ && cExt.X == eExt.X) || (!alongZ && cExt.Z == eExt.Z))
                                alignedOnCollectorAxis = true;
                        }
                    }
                    if (stackedOverCollector) break;
                }
                if (stackedOverCollector) break;
            }
            if (stackedOverCollector) cost -= 14.0;
            else if (alignedOnCollectorAxis) cost -= 8.0;
        }

        // 2c. Penaliza fortemente se o corpo da nova maquina bloquear a ultima entrada horizontal de piso de uma maquina existente
        if (!hasUpwardSolid)
        {
            foreach (var existing in layout.Placeables.Values.OfType<MachineInstance>())
            {
                var exGroundHorizIns = existing.GetExternalPorts()
                    .Where(p => p.Definition.Direction != PortDirection.Output &&
                        !existing.Definition.IsBypassInput(p.Definition.Id) &&
                        !p.WorldFace.IsVertical() &&
                        p.WorldCell.Y == existing.Origin.Y)
                    .ToList();
                if (exGroundHorizIns.Count == 0) continue;

                bool touchesAny = exGroundHorizIns.Any(p => candidate.Bounds.Contains(p.ExternalNeighborCell));
                if (!touchesAny) continue;

                bool anyRemains = exGroundHorizIns.Any(p =>
                {
                    var ext = p.ExternalNeighborCell;
                    if (!layout.Space.Contains(ext) || layout.Space.IsCellOccupiedByAnchor(ext)) return false;
                    if (candidate.Bounds.Contains(ext))
                    {
                        return opt.AllowDirectCoupling && candPorts.Any(cp =>
                            cp.Definition.Direction != PortDirection.Input &&
                            cp.IsDirectlyConnectedTo(p) &&
                            ArePortsAllowedDirectFlow(candRecipe, existing.AssignedRecipeId ?? string.Empty, cp.Definition.Direction, p.Definition.Direction, validRecipeFlowPairs));
                    }
                    return !layout.IsCellOccupiedByPlaceable(ext);
                });

                if (!anyRemains)
                    cost += opt.BlockedPortPenalty * 25.0;
            }
        }
        // 3. Checa se o corpo da nova máquina bloqueia portas de âncoras fixas (SellZone / InputSource)
        foreach (var anchor in layout.Space.FixedAnchors)
        {
            var anchorPorts = anchor.GetExternalPorts();
            if (anchorPorts.Count == 0) continue;

            int freeAfter = anchorPorts.Count(ap =>
                layout.Space.Contains(ap.ExternalNeighborCell) &&
                !layout.IsCellOccupiedByPlaceable(ap.ExternalNeighborCell) &&
                !candidate.Bounds.Contains(ap.ExternalNeighborCell));

            foreach (var ap in anchorPorts)
            {
                if (!candidate.Bounds.Contains(ap.ExternalNeighborCell)) continue;
                bool validDirect = opt.AllowDirectCoupling && candPorts.Any(cp =>
                    !candidate.Definition.IsBypassInput(cp.Definition.Id) && ap.IsDirectlyConnectedTo(cp));
                if (!validDirect && (freeAfter == 0 || anchorPorts.Count <= 4))
                    cost += opt.BlockedPortPenalty;
            }
        }

        return cost;
    }

    private static (double BestCost, int Steps) RunAnnealingRefinement(
        FactoryLayout layout,
        List<MachineInstance> machines,
        List<MachineLink> links,
        HashSet<string> validLinkPairs,
        FanClearanceRules clearance,
        double initialCost,
        bool allowUpwardMoves,
        PlacementOptions opt,
        int minTransportSpan = 1,
        bool hasUpwardSolid = true,
        int minEntryLength = 1,
        bool hasSideEntryBelt = false,
        bool supportsGravityStacking = false)
    {
        var rng = new Random(opt.RandomSeed);
        double currentCost = initialCost;
        double bestCost = initialCost;
        var bestSnapshot = CaptureSnapshot(machines);

        int steps = opt.AnnealingSteps;
        double t0 = System.Math.Max(0.01, opt.InitialTemperature);
        double t1 = System.Math.Max(0.001, System.Math.Min(opt.FinalTemperature, t0));

        for (int step = 0; step < steps; step++)
        {
            double progress = steps <= 1 ? 1.0 : (double)step / (steps - 1);
            double temperature = t0 * System.Math.Pow(t1 / t0, progress);

            int idxA = rng.Next(machines.Count);
            var machineA = machines[idxA];
            int moveType = rng.Next(3);

            if (moveType == 0)
            {
                var oldOrigin = machineA.Origin;
                int oldRot = machineA.RotationQuarterTurns;
                machineA.Rotate(rng.Next(1, 4));
                layout.RefreshPlaceableIndex(machineA.InstanceId);

                if (!IsPlacementHardValid(machineA, layout, machineA.InstanceId))
                {
                    RestorePose(machineA, oldOrigin, oldRot, layout);
                    continue;
                }

                double candidateCost = EvaluateLayoutCost(layout, machines, links, validLinkPairs, clearance, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
                if (AcceptAnnealingMove(candidateCost - currentCost, temperature, rng))
                {
                    currentCost = candidateCost;
                    if (currentCost < bestCost - 1e-9) { bestCost = currentCost; bestSnapshot = CaptureSnapshot(machines); }
                }
                else RestorePose(machineA, oldOrigin, oldRot, layout);
            }
            else if (moveType == 1)
            {
                var oldOrigin = machineA.Origin;
                int oldRot = machineA.RotationQuarterTurns;
                int dx = rng.Next(-2, 3);
                int dz = rng.Next(-2, 3);
                int dy = (layout.Ruleset.Is3D && allowUpwardMoves) ? rng.Next(-1, 2) : 0;
                if (dx == 0 && dy == 0 && dz == 0) continue;

                machineA.MoveTo(oldOrigin + new GridCoord3D(dx, dy, dz));
                layout.RefreshPlaceableIndex(machineA.InstanceId);

                if (!IsPlacementHardValid(machineA, layout, machineA.InstanceId) ||
                    !AllMachinesMaintainSupportIfRequired(layout, machines))
                {
                    RestorePose(machineA, oldOrigin, oldRot, layout);
                    continue;
                }

                double candidateCost = EvaluateLayoutCost(layout, machines, links, validLinkPairs, clearance, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
                if (AcceptAnnealingMove(candidateCost - currentCost, temperature, rng))
                {
                    currentCost = candidateCost;
                    if (currentCost < bestCost - 1e-9) { bestCost = currentCost; bestSnapshot = CaptureSnapshot(machines); }
                }
                else RestorePose(machineA, oldOrigin, oldRot, layout);
            }
            else
            {
                int idxB = rng.Next(machines.Count);
                if (idxA == idxB) continue;

                var machineB = machines[idxB];
                var oldOriginA = machineA.Origin;
                int oldRotA = machineA.RotationQuarterTurns;
                var oldOriginB = machineB.Origin;
                int oldRotB = machineB.RotationQuarterTurns;

                machineA.MoveTo(oldOriginB);
                machineB.MoveTo(oldOriginA);
                layout.RefreshPlaceableIndex(machineA.InstanceId);
                layout.RefreshPlaceableIndex(machineB.InstanceId);

                if ((!allowUpwardMoves && oldOriginA.Y != oldOriginB.Y) ||
                    !IsPlacementHardValid(machineA, layout, machineA.InstanceId) ||
                    !IsPlacementHardValid(machineB, layout, machineB.InstanceId) ||
                    !AllMachinesMaintainSupportIfRequired(layout, machines))
                {
                    RestorePose(machineA, oldOriginA, oldRotA, layout);
                    RestorePose(machineB, oldOriginB, oldRotB, layout);
                    continue;
                }

                double candidateCost = EvaluateLayoutCost(layout, machines, links, validLinkPairs, clearance, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
                if (AcceptAnnealingMove(candidateCost - currentCost, temperature, rng))
                {
                    currentCost = candidateCost;
                    if (currentCost < bestCost - 1e-9) { bestCost = currentCost; bestSnapshot = CaptureSnapshot(machines); }
                }
                else
                {
                    RestorePose(machineA, oldOriginA, oldRotA, layout);
                    RestorePose(machineB, oldOriginB, oldRotB, layout);
                }
            }
        }

        for (int i = 0; i < machines.Count; i++)
            RestorePose(machines[i], bestSnapshot[i].Origin, bestSnapshot[i].Rotation, layout);

        return (bestCost, steps);
    }

    private static double RepairBlockedPortsDeterministically(
        FactoryLayout layout,
        List<MachineInstance> machines,
        List<MachineLink> links,
        HashSet<string> validLinkPairs,
        FanClearanceRules clearance,
        double currentCost,
        bool allowUpwardMoves,
        PlacementOptions opt,
        int minTransportSpan = 1,
        bool hasUpwardSolid = true,
        int minEntryLength = 1,
        bool hasSideEntryBelt = false,
        bool supportsGravityStacking = false,
        List<MachineInstance>? repairSubset = null)
    {
        var targets = repairSubset ?? machines;
        for (int pass = 0; pass < 3; pass++)
        {
            bool improvedAny = false;
            foreach (var machine in targets)
            {
                double portPenalty = ComputeBlockedPortPenaltyForInstance(machine, layout, validLinkPairs, clearance, opt, minTransportSpan, hasUpwardSolid: hasUpwardSolid, minEntryLength: minEntryLength);
                if (portPenalty < opt.BlockedPortPenalty * 0.5)
                    continue;

                var bestOrigin = machine.Origin;
                int bestRot = machine.RotationQuarterTurns;
                double bestCost = currentCost;

                for (int dz = -3; dz <= 3; dz++)
                {
                    for (int dx = -3; dx <= 3; dx++)
                    {
                        int minDy = (layout.Ruleset.Is3D && allowUpwardMoves) ? -1 : 0;
                        int maxDy = (layout.Ruleset.Is3D && allowUpwardMoves) ? 1 : 0;
                        for (int dy = minDy; dy <= maxDy; dy++)
                        {
                            var testOrigin = bestOrigin + new GridCoord3D(dx, dy, dz);
                            for (int rot = 0; rot < 4; rot++)
                            {
                                RestorePose(machine, testOrigin, rot, layout);
                                if (!IsPlacementHardValid(machine, layout, machine.InstanceId) ||
                                    !AllMachinesMaintainSupportIfRequired(layout, machines))
                                    continue;

                                double c = EvaluateLayoutCost(layout, machines, links, validLinkPairs, clearance, opt, minTransportSpan, hasUpwardSolid, minEntryLength, hasSideEntryBelt, supportsGravityStacking);
                                if (c < bestCost - 1e-6)
                                {
                                    bestCost = c;
                                    bestOrigin = testOrigin;
                                    bestRot = rot;
                                    improvedAny = true;
                                }
                            }
                        }
                    }
                }

                RestorePose(machine, bestOrigin, bestRot, layout);
                currentCost = bestCost;
            }

            if (!improvedAny) break;
        }

        return currentCost;
    }

    private static bool AcceptAnnealingMove(double deltaCost, double temperature, Random rng) =>
        deltaCost <= 0.0 || rng.NextDouble() < System.Math.Exp(-deltaCost / temperature);

    private static bool CanShareCollectorCorridor(MachineInstance a, MachineInstance b, FactoryLayout layout)
    {
        if (ReferenceEquals(a, b)) return false;
        return !string.IsNullOrEmpty(a.AssignedRecipeId) &&
            string.Equals(a.AssignedRecipeId, b.AssignedRecipeId, StringComparison.OrdinalIgnoreCase);
    }

    private static double EvaluateLayoutCost(
        FactoryLayout layout,
        List<MachineInstance> machines,
        List<MachineLink> links,
        HashSet<string> validLinkPairs,
        FanClearanceRules clearance,
        PlacementOptions opt,
        int minTransportSpan = 1,
        bool hasUpwardSolid = true,
        int minEntryLength = 1,
        bool hasSideEntryBelt = false,
        bool supportsGravityStacking = false)
    {
        double cost = 0.0;
        foreach (var link in links)
        {
            double dist = ComputeMinCompatiblePortDistance(link.Source, link.Target, out bool directCoupled, layout, hasUpwardSolid);
            cost += opt.WirelengthWeight * System.Math.Max(0.25, link.Weight) * dist;
            if (directCoupled)
            {
                bool forbidDirect = !opt.AllowDirectCoupling || link.Source.AssignedRecipeIds.Count > 1
                    || clearance.NeedsOutputClearance.Contains(link.Source.InstanceId)
                    || clearance.NeedsInputClearance.Contains(link.Target.InstanceId);
                cost += forbidDirect ? opt.BlockedPortPenalty : -opt.DirectCouplingBonus * 3.0;
            }
        }

        var used = layout.ComputeUsedBoundingBox();
        if (used.HasValue)
            cost += opt.CompactnessWeight * (used.Value.FootprintArea + opt.HeightWeight * used.Value.Size.Y);

        foreach (var machine in machines)
            cost += ComputeBlockedPortPenaltyForInstance(machine, layout, validLinkPairs, clearance, opt, minTransportSpan,
                hasUpwardSolid: hasUpwardSolid, minEntryLength: minEntryLength);

        // Recompensa galeria 3D (frente-a-frente no mesmo corredor + empilhamento sobre o mesmo eixo coletor)
        if (hasSideEntryBelt || supportsGravityStacking)
        {
            int span = System.Math.Max(1, minTransportSpan);
            for (int i = 0; i < machines.Count; i++)
            {
                var mi = machines[i];
                var portsI = mi.GetExternalPorts();
                for (int j = i + 1; j < machines.Count; j++)
                {
                    var mj = machines[j];
                    if (!CanShareCollectorCorridor(mi, mj, layout)) continue;
                    var portsJ = mj.GetExternalPorts();
                    bool paired = false;
                    foreach (var pi in portsI)
                    {
                        if (pi.Definition.Direction == PortDirection.Input || pi.WorldFace.IsVertical()) continue;
                        foreach (var pj in portsJ)
                        {
                            if (pj.Definition.Direction == PortDirection.Input || pj.WorldFace.IsVertical()) continue;
                            if (hasSideEntryBelt && pi.WorldCell.Y == pj.WorldCell.Y &&
                                pi.WorldFace == pj.WorldFace.Opposite() &&
                                pj.ExternalNeighborCell == pi.WorldCell.Step(pi.WorldFace, span))
                            {
                                cost -= 18.0;
                                paired = true;
                                break;
                            }
                            if (supportsGravityStacking && pi.WorldCell.Y != pj.WorldCell.Y &&
                                pi.WorldFace == pj.WorldFace &&
                                pi.ExternalNeighborCell.X == pj.ExternalNeighborCell.X &&
                                pi.ExternalNeighborCell.Z == pj.ExternalNeighborCell.Z)
                            {
                                cost -= 14.0;
                                paired = true;
                                break;
                            }
                        }
                        if (paired) break;
                    }
                }
            }
        }

        if (minTransportSpan >= 2)
        {
            for (int i = 0; i < machines.Count; i++)
            {
                var mi = machines[i];
                var outI = mi.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToList();
                if (outI.Count == 0) continue;
                for (int j = i + 1; j < machines.Count; j++)
                {
                    var mj = machines[j];
                    if (CanShareCollectorCorridor(mi, mj, layout)) continue;
                    var outJ = mj.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToList();
                    bool clash = false;
                    foreach (var pi in outI)
                    {
                        foreach (var pj in outJ)
                        {
                            if (pi.WorldCell.Y != pj.WorldCell.Y) continue;
                            for (int s1 = 1; s1 <= minTransportSpan && !clash; s1++)
                            {
                                var ci = pi.WorldCell.Step(pi.WorldFace, s1);
                                for (int s2 = 1; s2 <= minTransportSpan; s2++)
                                {
                                    if (ci == pj.WorldCell.Step(pj.WorldFace, s2)) { clash = true; break; }
                                }
                            }
                            if (clash) break;
                        }
                        if (clash) break;
                    }
                    if (clash) cost += opt.BlockedPortPenalty * 12.0;
                }
            }
        }

        return cost;
    }

    private static bool IsHorizontalEntryFootprintClear(
        FactoryLayout layout,
        WorldPort port,
        string ignoreInstanceId,
        int minEntryLength,
        int minTransportSpan,
        BoundingBox3D? extraBlocked = null)
    {
        int width = System.Math.Max(1, minTransportSpan);
        int len = System.Math.Max(1, System.Math.Max(minEntryLength, width));
        if (len <= 1 && width <= 1) return true;

        var perp = port.WorldFace is Direction3D.East or Direction3D.West
            ? Direction3D.South
            : Direction3D.East;

        for (int shift = -(width - 1); shift <= 0; shift++)
        {
            bool stripClear = true;
            for (int step = 1; step <= len && stripClear; step++)
            {
                var baseCell = port.WorldCell.Step(port.WorldFace, step);
                for (int w = 0; w < width; w++)
                {
                    var cell = baseCell.Step(perp, shift + w);
                    if (!layout.Space.Contains(cell) || layout.Space.IsCellOccupiedByAnchor(cell) ||
                        (extraBlocked.HasValue && extraBlocked.Value.Contains(cell)) ||
                        layout.GetPlaceableIdsAt(cell).Any(id => !string.Equals(id, ignoreInstanceId, StringComparison.OrdinalIgnoreCase)))
                    {
                        stripClear = false;
                        break;
                    }
                }
            }
            if (stripClear) return true;
        }
        return false;
    }

    private static double ComputeBlockedPortPenaltyForInstance(
        MachineInstance candidate,
        FactoryLayout layout,
        HashSet<string> validLinkPairs,
        FanClearanceRules clearance,
        PlacementOptions opt,
        int minTransportSpan = 1,
        bool checkTransportSpan = true,
        bool hasUpwardSolid = true,
        int minEntryLength = 1)
    {
        double penalty = 0.0;
        bool forbidIn = clearance.NeedsInputClearance.Contains(candidate.InstanceId);
        bool forbidOut = clearance.NeedsOutputClearance.Contains(candidate.InstanceId);

        var candPorts = candidate.GetExternalPorts();
        int totalIn = candPorts.Count(p => p.Definition.Direction != PortDirection.Output && !candidate.Definition.IsBypassInput(p.Definition.Id));
        int totalOut = candPorts.Count(p => p.Definition.Direction != PortDirection.Input);
        bool hasNonDownIn = candPorts.Any(p => p.WorldFace != Direction3D.Down && p.Definition.Direction != PortDirection.Output && !candidate.Definition.IsBypassInput(p.Definition.Id));
        bool hasNonDownOut = candPorts.Any(p => p.WorldFace != Direction3D.Down && p.Definition.Direction != PortDirection.Input);
        int totalGroundHorizIn = 0, accessibleGroundHorizIn = 0;
        int freeIn = 0, freeOut = 0;

        // Verifica acessibilidade individual por buffer (ex.: montadoras multi-buffer) para que o reparo
        // determinístico rotacione máquinas cujo algum buffer ficou totalmente selado contra parede ou andar superior.
        if (candidate.Definition.Buffers.Count > 1)
        {
            foreach (var buf in candidate.Definition.Buffers)
            {
                bool hasBufPort = false;
                bool hasFreeBufPort = false;
                foreach (var bp in candPorts)
                {
                    if (bp.Definition.Direction == PortDirection.Output || candidate.Definition.IsBypassInput(bp.Definition.Id))
                        continue;
                    var path = candidate.Definition.InputPaths.GetValueOrDefault(bp.Definition.Id);
                    if (!string.Equals(path?.BufferId, buf.Key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    hasBufPort = true;
                    var nCell = bp.ExternalNeighborCell;
                    if (!layout.Space.Contains(nCell) || layout.Space.IsCellOccupiedByAnchor(nCell))
                        continue;
                    if (!layout.IsCellOccupiedByPlaceable(nCell))
                    {
                        hasFreeBufPort = true;
                        break;
                    }
                }
                if (hasBufPort && !hasFreeBufPort)
                    penalty += opt.BlockedPortPenalty * 40.0;
            }
        }

        foreach (var port in candPorts)
        {
            bool isBypass = candidate.Definition.IsBypassInput(port.Definition.Id);
            bool isIn = port.Definition.Direction != PortDirection.Output && !isBypass;
            bool isOut = port.Definition.Direction != PortDirection.Input;
            bool isGroundHorizIn = isIn && !port.WorldFace.IsVertical() && port.WorldCell.Y == candidate.Origin.Y;
            if (isGroundHorizIn) totalGroundHorizIn++;
            var neighborCell = port.ExternalNeighborCell;
            bool isFloorDown = port.WorldFace == Direction3D.Down && neighborCell.Y < layout.Space.OverallBounds.Min.Y
                && ((isIn && hasNonDownIn) || (isOut && hasNonDownOut) || isBypass);
            bool isCritical = port.Definition.Required || (!isFloorDown && !isBypass && ((isIn && totalIn <= 4) || (isOut && totalOut <= 4)));

            if (!layout.Space.Contains(neighborCell) || layout.Space.IsCellOccupiedByAnchor(neighborCell))
            {
                penalty += isOut ? opt.BlockedPortPenalty * 25.0 : (isCritical ? opt.BlockedPortPenalty : 0.05);
                continue;
            }

            var occupants = layout.GetPlaceableIdsAt(neighborCell);
            bool blockedByOther = false;
            bool validDirect = false;

            foreach (var occId in occupants)
            {
                if (string.Equals(occId, candidate.InstanceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                blockedByOther = true;
                if (layout.Placeables.TryGetValue(occId, out var otherPlaceable))
                {
                    bool otherIsMultiBuf = otherPlaceable is MachineInstance om && om.Definition.Buffers.Count > 1;
                    bool otherForbidIn = otherIsMultiBuf || clearance.NeedsInputClearance.Contains(occId);
                    bool otherForbidOut = clearance.NeedsOutputClearance.Contains(occId);

                    foreach (var otherPort in otherPlaceable.GetExternalPorts())
                    {
                        if (!opt.AllowDirectCoupling || !port.IsDirectlyConnectedTo(otherPort)) continue;
                        if (candidate.Definition.IsBypassInput(port.Definition.Id)) continue;
                        if (otherPlaceable is MachineInstance om2 && om2.Definition.IsBypassInput(otherPort.Definition.Id)) continue;
                        if (!ArePortsAllowedDirectFlow(candidate.InstanceId, occId, port.Definition.Direction, otherPort.Definition.Direction, validLinkPairs))
                            continue;

                        bool forbidThis =
                            (forbidIn && port.Definition.Direction == PortDirection.Input) ||
                            (forbidOut && port.Definition.Direction == PortDirection.Output) ||
                            (otherForbidIn && otherPort.Definition.Direction == PortDirection.Input) ||
                            (otherForbidOut && otherPort.Definition.Direction == PortDirection.Output);

                        if (!forbidThis) { validDirect = true; break; }
                    }
                }
            }

            if (blockedByOther && !validDirect && isCritical && !port.Definition.Required && ((isIn && !forbidIn && candidate.Definition.Buffers.Count <= 1) || (isOut && !forbidOut && candidate.AssignedRecipeIds.Count <= 1)))
            {
                bool siblingDirectOnSameFace = candPorts.Any(op =>
                    !op.Key.Equals(port.Key) &&
                    op.WorldFace == port.WorldFace &&
                    (isIn ? (op.Definition.Direction != PortDirection.Output && !candidate.Definition.IsBypassInput(op.Definition.Id))
                          : (op.Definition.Direction != PortDirection.Input)) &&
                    layout.GetPlaceableIdsAt(op.ExternalNeighborCell).Any(oid =>
                        !string.Equals(oid, candidate.InstanceId, StringComparison.OrdinalIgnoreCase) &&
                        layout.Placeables.TryGetValue(oid, out var opl) &&
                        opl.GetExternalPorts().Any(tp =>
                            opt.AllowDirectCoupling &&
                            op.IsDirectlyConnectedTo(tp) &&
                            ArePortsAllowedDirectFlow(candidate.InstanceId, oid, op.Definition.Direction, tp.Definition.Direction, validLinkPairs))));
                if (siblingDirectOnSameFace)
                    isCritical = false;
            }

            if (!blockedByOther || validDirect)
            {
                if (isIn)
                {
                    freeIn++;
                    if (isGroundHorizIn)
                    {
                        if (validDirect || (minEntryLength <= 1 && minTransportSpan <= 1))
                        {
                            accessibleGroundHorizIn++;
                        }
                        else if (IsHorizontalEntryFootprintClear(layout, port, candidate.InstanceId, minEntryLength, minTransportSpan))
                        {
                            accessibleGroundHorizIn++;
                        }
                    }
                }
                if (isOut)
                {
                    freeOut++;
                    if (checkTransportSpan && !validDirect && minTransportSpan >= 2)
                    {
                        for (int step = 2; step <= minTransportSpan; step++)
                        {
                            var farCell = port.WorldCell.Step(port.WorldFace, step);
                            if (!layout.Space.Contains(farCell)
                                || layout.Space.IsCellOccupiedByAnchor(farCell)
                                || layout.GetPlaceableIdsAt(farCell).Any(id => !string.Equals(id, candidate.InstanceId, StringComparison.OrdinalIgnoreCase)))
                            {
                                penalty += opt.BlockedPortPenalty * 4.0;
                                break;
                            }
                        }
                    }
                }
            }
            else
            {
                bool secondaryOnDirectFace = isOut && !forbidOut && opt.AllowDirectCoupling && occupants.Any(occId =>
                    !string.Equals(occId, candidate.InstanceId, StringComparison.OrdinalIgnoreCase) &&
                    !clearance.NeedsInputClearance.Contains(occId) &&
                    layout.Placeables.TryGetValue(occId, out var occPl) &&
                    (occPl is not MachineInstance occMi || occMi.Definition.Buffers.Count <= 1) &&
                    candPorts.Any(op => op.Definition.Direction != PortDirection.Input && op.WorldFace == port.WorldFace &&
                        occPl.GetExternalPorts().Any(tp =>
                            (occPl is not MachineInstance occMi2 || !occMi2.Definition.IsBypassInput(tp.Definition.Id)) &&
                            op.IsDirectlyConnectedTo(tp) &&
                            ArePortsAllowedDirectFlow(candidate.InstanceId, occId, op.Definition.Direction, tp.Definition.Direction, validLinkPairs))));

                if (!secondaryOnDirectFace)
                    penalty += isOut ? opt.BlockedPortPenalty * 25.0 : (isCritical ? opt.BlockedPortPenalty : 0.25);
            }
        }

        if (totalIn > 0 && freeIn == 0) penalty += opt.BlockedPortPenalty * 10.0;
        if (!hasUpwardSolid && totalGroundHorizIn > 0 && accessibleGroundHorizIn == 0) penalty += opt.BlockedPortPenalty * 15.0;
        if (totalOut > 0 && freeOut == 0) penalty += opt.BlockedPortPenalty * 40.0;

        foreach (var anchor in layout.Space.FixedAnchors)
        {
            var anchorPorts = anchor.GetExternalPorts();
            if (anchorPorts.Count == 0) continue;

            int freeAfter = anchorPorts.Count(ap =>
                layout.Space.Contains(ap.ExternalNeighborCell) &&
                !layout.IsCellOccupiedByPlaceable(ap.ExternalNeighborCell));

            foreach (var ap in anchorPorts)
            {
                if (!candidate.Bounds.Contains(ap.ExternalNeighborCell)) continue;
                bool validDirect = opt.AllowDirectCoupling && candPorts.Any(cp =>
                    !candidate.Definition.IsBypassInput(cp.Definition.Id) && ap.IsDirectlyConnectedTo(cp));
                if (!validDirect && (freeAfter == 0 || anchorPorts.Count <= 4))
                    penalty += opt.BlockedPortPenalty;
            }
        }

        return penalty;
    }

    private static double ComputeMinCompatiblePortDistance(
        MachineInstance producer,
        MachineInstance consumer,
        out bool directCoupled,
        FactoryLayout? layout = null,
        bool hasUpwardSolid = true)
    {
        directCoupled = false;
        var allOutPorts = producer.GetExternalPorts();
        var outPorts = producer.Definition.OutputPriority.Count > 0
            ? TransportTopology.OrderMachineOutputs(layout, producer, allOutPorts).Take(1).ToList()
            : allOutPorts.Where(p => p.Definition.Direction != PortDirection.Input).ToList();
        var inPorts = consumer.GetExternalPorts();

        double best = double.PositiveInfinity;
        foreach (var pOut in outPorts)
        {
            foreach (var pIn in inPorts)
            {
                if (pIn.Definition.Direction == PortDirection.Output || consumer.Definition.IsBypassInput(pIn.Definition.Id)) continue;
                if (!pOut.Definition.CanConnectTo(pIn.Definition)) continue;

                if (pOut.IsDirectlyConnectedTo(pIn))
                {
                    if (consumer.Definition.Buffers.Count > 1 || producer.AssignedRecipeIds.Count > 1)
                        continue;
                    directCoupled = true;
                    return 0.0;
                }

                if (!hasUpwardSolid && pOut.Definition.ChannelId == "solid")
                {
                    if (pIn.ExternalNeighborCell.Y > pOut.WorldCell.Y) continue;
                    if (pIn.WorldFace == Direction3D.Down && pIn.ExternalNeighborCell.Y < (layout?.Space.OverallBounds.Min.Y ?? 0)) continue;
                }

                double dist = pOut.ExternalNeighborCell.ManhattanDistanceTo(pIn.ExternalNeighborCell) + 1.0;
                if (dist < best) best = dist;
            }
        }

        return double.IsPositiveInfinity(best)
            ? producer.Origin.ManhattanDistanceTo(consumer.Origin) + (hasUpwardSolid ? 0.0 : 40.0)
            : best;
    }

    private static List<MachineLink> BuildInstanceLinks(
        IReadOnlyList<ItemFlowRequirement> flows,
        Dictionary<string, List<MachineInstance>> instancesByRecipe)
    {
        var links = new List<MachineLink>();
        foreach (var flow in flows)
        {
            if (!instancesByRecipe.TryGetValue(flow.SourceId, out var producers) || producers.Count == 0) continue;
            if (!instancesByRecipe.TryGetValue(flow.TargetId, out var consumers) || consumers.Count == 0) continue;

            int pairCount = System.Math.Max(producers.Count, consumers.Count);
            double weightPerLink = flow.RatePerSecond / pairCount;

            for (int i = 0; i < pairCount; i++)
            {
                var src = producers[i % producers.Count];
                var dst = consumers[i % consumers.Count];
                if (!ReferenceEquals(src, dst))
                    links.Add(new MachineLink(src, dst, weightPerLink));
            }
        }
        return links;
    }

    private static bool IsPlacementHardValid(MachineInstance candidate, FactoryLayout layout, string? ignoreEntityId)
    {
        if (!layout.Ruleset.ValidatePlacement(candidate, layout.Space).IsValid)
            return false;

        var bounds = candidate.Bounds;
        var max = bounds.MaxExclusive;

        foreach (var cell in candidate.GetOccupiedWorldVoxels())
        {
            var ids = layout.GetPlaceableIdsAt(cell);
            for (int k = 0; k < ids.Count; k++)
            {
                if (ignoreEntityId is null || !string.Equals(ids[k], ignoreEntityId, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        if (layout.Ruleset is Voxel3DRuleset { RequireGroundOrSupport: true } &&
            candidate.Definition.RequiresFloorSupport &&
            bounds.Min.Y > 0)
        {
            int supportY = bounds.Min.Y - 1;
            bool supported = false;
            for (int z = bounds.Min.Z; z < max.Z && !supported; z++)
            {
                for (int x = bounds.Min.X; x < max.X && !supported; x++)
                {
                    var belowIds = layout.GetPlaceableIdsAt(new GridCoord3D(x, supportY, z));
                    if (layout.Space.HasPlatformSupportAt(new GridCoord3D(x, bounds.Min.Y, z)) ||
                        belowIds.Any(id => ignoreEntityId is null || !string.Equals(id, ignoreEntityId, StringComparison.OrdinalIgnoreCase)))
                        supported = true;
                }
            }
            if (!supported) return false;
        }

        return true;
    }

    private static bool AllMachinesMaintainSupportIfRequired(FactoryLayout layout, List<MachineInstance> machines)
    {
        if (layout.Ruleset is not Voxel3DRuleset { RequireGroundOrSupport: true })
            return true;

        foreach (var machine in machines)
        {
            if (!machine.Definition.RequiresFloorSupport || machine.Bounds.Min.Y <= 0)
                continue;

            int supportY = machine.Bounds.Min.Y - 1;
            var max = machine.Bounds.MaxExclusive;
            bool supported = false;
            for (int z = machine.Bounds.Min.Z; z < max.Z && !supported; z++)
            {
                for (int x = machine.Bounds.Min.X; x < max.X && !supported; x++)
                {
                    if (layout.Space.HasPlatformSupportAt(new GridCoord3D(x, machine.Bounds.Min.Y, z)) ||
                        layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, supportY, z)))
                        supported = true;
                }
            }
            if (!supported) return false;
        }
        return true;
    }

    private static int ComputeMinTransportCorridor(FactoryCatalog catalog)
    {
        var allSolid = catalog.TransportPieces.Values
            .Where(p => p.ChannelId == "solid" && !p.IsTeleporter && !p.IsJunctionOnly)
            .ToList();
        if (allSolid.Count == 0) return 1;

        var horizontalPieces = allSolid
            .Where(p => p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)
                && !p.IsPurelyVertical
                && (p.Connections is null || p.Connections.Outputs.Any(o => !o.Face.IsVertical())))
            .ToList();
        var candidates = horizontalPieces.Count > 0 ? horizontalPieces : allSolid;

        int minSpan = int.MaxValue;
        foreach (var p in candidates)
        {
            int spanX = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
            int spanZ = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
            int crossWidth;
            if (p.Connections is { Outputs.Count: > 0 } conn)
            {
                var horizOutputs = conn.Outputs.Where(o => !o.Face.IsVertical()).ToList();
                crossWidth = horizOutputs.Count > 0
                    ? horizOutputs.Min(o => o.Face is Direction3D.East or Direction3D.West ? spanZ : spanX)
                    : System.Math.Min(spanX, spanZ);
            }
            else if (System.Math.Abs(p.ExitLocalOffset.X) > System.Math.Abs(p.ExitLocalOffset.Z))
            {
                crossWidth = spanZ;
            }
            else if (System.Math.Abs(p.ExitLocalOffset.Z) > System.Math.Abs(p.ExitLocalOffset.X))
            {
                crossWidth = spanX;
            }
            else
            {
                crossWidth = System.Math.Min(spanX, spanZ);
            }

            if (crossWidth < minSpan) minSpan = crossWidth;
        }
        return System.Math.Max(1, minSpan == int.MaxValue ? 1 : minSpan);
    }

    private static int ComputeMinTransportEntryLength(FactoryCatalog catalog)
    {
        var solidPieces = catalog.TransportPieces.Values
            .Where(p => p.ChannelId == "solid" && !p.IsTeleporter && !p.IsJunctionOnly)
            .ToList();
        if (solidPieces.Count == 0) return 1;

        int minLen = int.MaxValue;
        foreach (var p in solidPieces)
        {
            int spanX = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
            int spanZ = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
            int pieceLen = p.Connections is { Outputs.Count: > 0 } conn
                ? conn.Outputs.Min(o => o.Face is Direction3D.East or Direction3D.West ? spanX : spanZ)
                : System.Math.Min(spanX, spanZ);
            if (pieceLen < minLen) minLen = pieceLen;
        }
        return System.Math.Max(1, minLen == int.MaxValue ? 1 : minLen);
    }

    private static double EstimateAllocationVolumeRate(FactoryCatalog catalog, RecipeAllocation allocation)
    {
        double totalVol = 0.0;
        bool preserve = catalog.Recipes.TryGetValue(allocation.RecipeId, out var rec) && rec.PreserveStacks;
        int maxStack = preserve
            ? catalog.TransportPieces.Values.Where(p => p.ChannelId == "solid").Select(p => p.StackSize).DefaultIfEmpty(1).Max()
            : 1;

        foreach (var (itemId, rate) in allocation.OutputRates)
        {
            if (catalog.Items.TryGetValue(itemId, out var it) && it.Package is not null)
                totalVol += rate;
            else
                totalVol += rate / System.Math.Max(1, maxStack);
        }
        return totalVol;
    }

    private static PoseSnapshot[] CaptureSnapshot(List<MachineInstance> machines)
    {
        var snap = new PoseSnapshot[machines.Count];
        for (int i = 0; i < machines.Count; i++)
            snap[i] = new PoseSnapshot(machines[i].Origin, machines[i].RotationQuarterTurns);
        return snap;
    }

    private static void RestorePose(MachineInstance machine, GridCoord3D origin, int rotation, FactoryLayout layout)
    {
        machine.MoveTo(origin);
        int deltaRot = GridTransform.NormalizeQuarterTurns(rotation - machine.RotationQuarterTurns);
        if (deltaRot != 0) machine.Rotate(deltaRot);
        layout.RefreshPlaceableIndex(machine.InstanceId);
    }

    private static int Clamp(int value, int min, int max) => value < min ? min : (value > max ? max : value);
    private static List<List<(MachineInstance Producer, double Weight)>> PartitionUpstreamForInstances(
        List<(MachineInstance Producer, double Weight)> upstream,
        int instanceCount,
        bool splitByZ = false)
    {
        var clusters = Enumerable.Range(0, System.Math.Max(1, instanceCount))
            .Select(_ => new List<(MachineInstance Producer, double Weight)>())
            .ToList();

        if (instanceCount <= 1 || upstream.Count == 0)
        {
            clusters[0].AddRange(upstream);
            return clusters;
        }

        // Quando há menos produtores do que consumidores (ex.: 1 press alimentando N dual assemblers),
        // distribui os produtores entre todos os clusters para que nenhuma máquina consumidora fique
        // sem âncora espacial e acabe espalhada longe da linha de produção.
        if (upstream.Count < instanceCount)
        {
            var orderedSmall = (splitByZ
                ? upstream.OrderBy(u => u.Producer.Origin.Z).ThenBy(u => u.Producer.Origin.X)
                : upstream.OrderBy(u => u.Producer.Origin.X).ThenBy(u => u.Producer.Origin.Z))
                .ThenBy(u => u.Producer.Origin.Y)
                .ToList();

            for (int c = 0; c < instanceCount; c++)
            {
                int srcIdx = (int)((long)c * orderedSmall.Count / instanceCount);
                clusters[c].Add(orderedSmall[System.Math.Clamp(srcIdx, 0, orderedSmall.Count - 1)]);
            }
            return clusters;
        }

        var ordered = (splitByZ
            ? upstream.OrderBy(u => u.Producer.Origin.Z).ThenBy(u => u.Producer.Origin.X)
            : upstream.OrderBy(u => u.Producer.Origin.X).ThenBy(u => u.Producer.Origin.Z))
            .ThenBy(u => u.Producer.Origin.Y)
            .ToList();

        for (int idx = 0; idx < ordered.Count; idx++)
        {
            int bucket = (int)((long)idx * instanceCount / ordered.Count);
            clusters[System.Math.Clamp(bucket, 0, instanceCount - 1)].Add(ordered[idx]);
        }

        return clusters;
    }
}
