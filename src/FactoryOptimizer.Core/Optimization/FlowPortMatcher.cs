using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public static partial class FlowPortMatcher
{
    private readonly record struct OwnedPort(WorldPort Port, string OwnerId);

    internal static (RoutingResult Result, List<string> Notes) RouteProduction(FactoryCatalog catalog, ProductionPlan plan,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe, FactoryLayout layout,
        RoutingOptions options, IRoutingSolver router, bool includeSurplus = true, bool abortOnUnpairedNotes = false)
    {
        var (nets, notes) = BuildRouteNets(catalog, plan, instancesByRecipe, layout.Space, options.MaxChannelRatePerCell, layout,
            includeSurplus: includeSurplus);
        if (abortOnUnpairedNotes && notes.Count > 0)
            return (new RoutingResult(0, 0, Array.Empty<TransportRoute>(), Array.Empty<string>()), notes);
        var result = router.RouteAll(layout, nets, options);
        var grouped = catalog.Recipes.Values.Where(recipe => recipe.PreserveStacks && recipe.Inputs.Count == 1 &&
            instancesByRecipe.ContainsKey(recipe.Id)).ToArray();

        // Uma rota pode só empilhar depois de sair da produtora. Use o grupo que realmente chega à receita.
        bool canBenefitFromStackRefinement = result.RemainingConflicts == 0;
        var usedCycles = new Dictionary<string, int>();
        for (int pass = 0; canBenefitFromStackRefinement && pass < grouped.Length; pass++)
        {
            var cycles = EstimateCycles(catalog, instancesByRecipe, layout, grouped, result.Routes);
            if (!cycles.Any(pair => pair.Value > usedCycles.GetValueOrDefault(pair.Key, 1))) break;
            var (refinedNets, refinedNotes) = BuildRouteNets(catalog, plan, instancesByRecipe, layout.Space,
                options.MaxChannelRatePerCell, layout, cycles, includeSurplus);
            var refined = router.RouteAll(layout, refinedNets, options);
            var confirmed = EstimateCycles(catalog, instancesByRecipe, layout, grouped, refined.Routes);
            if (refined.FailedNetIds.Count > result.FailedNetIds.Count || refined.RemainingConflicts > result.RemainingConflicts ||
                refinedNotes.Count > notes.Count || cycles.Any(pair => confirmed.GetValueOrDefault(pair.Key, 1) < pair.Value))
                break;
            result = refined;
            notes = refinedNotes;
            usedCycles = cycles;
        }
        return (result, notes);
    }

    private static Dictionary<string, int> EstimateCycles(FactoryCatalog catalog,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe, FactoryLayout layout,
        IEnumerable<RecipeDef> grouped, IReadOnlyList<TransportRoute> routes)
    {
        var byTarget = routes.ToLookup(route => route.TargetPort.Key);
        var estimates = new Dictionary<string, int>();
        foreach (var recipe in grouped)
        {
            var ingredient = recipe.Inputs.Single();
            int cycles = instancesByRecipe[recipe.Id].Select(machine => machine.GetExternalPorts()
                .SelectMany(port => byTarget[port.Key])
                .Where(route => TagSet.MatchesReference(route.ItemId, catalog.Items.GetValueOrDefault(route.ItemId)?.Tags ?? TagSet.Empty, ingredient.Key))
                .Select(route => ArrivesIntact(route)
                    ? (int)System.Math.Clamp(System.Math.Floor(route.ArrivalUnitsPerVolume / ingredient.Value), 1, int.MaxValue)
                    : 1)
                .DefaultIfEmpty(1).Min()).DefaultIfEmpty(1).Min();
            if (cycles > 1) estimates.Add(recipe.Id, cycles);
        }
        return estimates;

        bool ArrivesIntact(TransportRoute route) =>
            (route.Package is null || route.Package.ItemId == route.ItemId) &&
            !route.Cells.Any(cell => cell.Kind == TransportSegmentKind.MachineBypass &&
                cell.PieceId is { } id && cell.MachineEntryPortId is { } input &&
                layout.Placeables.GetValueOrDefault(id) is MachineInstance machine &&
                machine.Definition.InputPaths.GetValueOrDefault(input)?.TakeUnitsPerVolume > 0);
    }

    internal static FactoryLayout? TryRouteThroughSidePickups(FactoryCatalog catalog, ProductionPlan plan,
        PlacementResult placement, RoutingOptions options, IRoutingSolver router, SidePickupBusPlan? busPlan = null)
    {
        var registered = options.TransportPieces ?? [];
        if (!registered.Any(piece => piece.TakeUnitsPerVolume > 0)) return null;
        var current = placement.Layout;
        var grouped = catalog.Recipes.Values.Where(recipe => recipe.PreserveStacks && recipe.Inputs.Count == 1 &&
            placement.InstancesByRecipe.ContainsKey(recipe.Id)).ToArray();
        if (busPlan?.UnifiedCascadedDualAlignedSpec is { } unifiedCascadedAlignedSpec)
            return TryRouteUnifiedCascadedDualAlignedBus(catalog, plan, placement, options, unifiedCascadedAlignedSpec);
        if (busPlan?.UnifiedCascadedDualSpec is { } unifiedCascadedSpec)
            return TryRouteUnifiedCascadedDualBus(catalog, plan, placement, options, unifiedCascadedSpec);
        if (busPlan?.CentralLPostSpec is { } centralPostSpec)
            return TryRouteCentralLPostBus(catalog, placement, options, router, centralPostSpec);
        if (busPlan?.CentralLSpec is { } centralSpec)
            return TryRouteCentralLBus(catalog, plan, placement, options, busPlan, centralSpec);
        if (busPlan?.UnifiedLSpec is { } unifiedSpec)
            return TryRouteUnifiedLBus(catalog, plan, placement, options, busPlan, unifiedSpec);

        if (busPlan?.Sectors is { Count: > 0 } sectors)
        {
            var merged = new FactoryLayout(current.Space, current.Ruleset, current.Physics);
            foreach (var machine in current.Placeables.Values) merged.AddPlaceable(machine);
            var reusable = new List<(SidePickupBusPlan Plan, FactoryLayout Routed)>();
            foreach (var sector in sectors)
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                var local = sector.Plan;
                var space = local.Placement.Layout.Space;
                bool canReuse = space.BlockedRegions.Count == 0 && space.FixedAnchors.All(anchor => anchor.IsAutoPlaced);
                var reused = canReuse ? reusable.FirstOrDefault(entry =>
                    entry.Routed.Space.OverallBounds.Size == space.OverallBounds.Size &&
                    entry.Plan.EffectivePlan.Allocations.Select(AllocationKey)
                        .SequenceEqual(local.EffectivePlan.Allocations.Select(AllocationKey))) : default;
                var routed = reused.Routed ?? TryRouteThroughSidePickups(catalog, local.EffectivePlan, local.Placement, options, router, local);
                if (routed is null) return null;
                if (canReuse && reused.Routed is null) reusable.Add((local, routed));
                var offset = space.OverallBounds.Min - routed.Space.OverallBounds.Min;
                foreach (var route in routed.Routes.Values)
                {
                    var shifted = route.Cells.Select(cell => cell with
                    {
                        Cell = cell.Cell + offset,
                        PieceOrigin = cell.PieceOrigin + offset,
                        PieceEntryCell = cell.PieceEntryCell + offset,
                        PieceId = cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId is { } owner
                            ? sector.MachineIdMap.GetValueOrDefault(owner, owner)
                            : cell.PieceId
                    }).ToArray();
                    var source = new WorldPort(route.SourcePort.Definition, route.SourcePort.WorldCell + offset, route.SourcePort.WorldFace);
                    var target = new WorldPort(route.TargetPort.Definition, route.TargetPort.WorldCell + offset, route.TargetPort.WorldFace);
                    string netId = sector.ZoneIndex == 0 ? route.NetId : $"t{sector.ZoneIndex}_{route.NetId}";
                    merged.SetRoute(new TransportRoute(netId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                        source, target, shifted, route.TotalCost, route.IsDirectCoupling, route.CustomChannelId, package: route.Package));
                }
            }
            return merged;

            static (string Recipe, string Machine, int Count, double Rate) AllocationKey(RecipeAllocation allocation) =>
                (allocation.RecipeId, allocation.MachineId, allocation.RoundedMachines, allocation.CyclesPerSecond);
        }

        var (nets, notes) = Pair([]);
        if (notes.Count > 0 && busPlan?.SupplyZones is not { Count: > 0 })
        {
            OptimizationRunContext.Log($"SIDE_PICKUP_TRUNKS notes={string.Join(" | ", notes.Take(3))}");
            return null;
        }

        var buffers = current.Placeables.Values.OfType<MachineInstance>().SelectMany(machine => machine.GetExternalPorts()
            .Where(port => machine.Definition.InputPaths.GetValueOrDefault(port.Definition.Id)?.BufferId is not null)
            .Select(port => (port.Key, Buffer: (machine.InstanceId, machine.Definition.InputPaths[port.Definition.Id].BufferId!))))
            .ToDictionary(entry => entry.Key, entry => entry.Buffer);
        var groupedNets = FindSharedLines(nets);
        if (groupedNets.Length == 0) return null;

        var candidate = new FactoryLayout(current.Space, current.Ruleset, current.Physics);
        foreach (var entity in current.Placeables.Values) candidate.AddPlaceable(entity);
        var lineOptions = options with { TransportPieces = registered.Where(piece => piece.TakeUnitsPerVolume == 0).ToArray() };
        var pieceById = registered.ToDictionary(piece => piece.Id);
        var lockedCells = new HashSet<GridCoord3D>();
        var salePorts = current.Space.FixedAnchors.Where(anchor => anchor.Kind == FixedAnchorKind.SellZone)
            .Select(anchor => anchor.GetExternalPorts()).ToArray();
        var sales = salePorts.SelectMany(ports => ports).Select(port => port.Key).ToHashSet();
        var sharedIds = groupedNets.SelectMany(group => group).Select(net => net.NetId).ToHashSet();
        var upstreamItems = nets.Where(net => !sharedIds.Contains(net.NetId)).GroupBy(net => net.ItemId)
            .OrderByDescending(group => group.Count()).ToArray();
        var saleItems = upstreamItems.Where(group => group.All(net => sales.Contains(net.TargetPort.Key))).ToArray();
        var supplyItems = upstreamItems.Except(saleItems).Select(group => group.Key).ToArray();
        var rawRecipes = catalog.Recipes.Values.Where(recipe => recipe.IsExtractionRecipe)
            .Select(recipe => recipe.Id).ToHashSet();
        var rawSources = placement.InstancesByRecipe.Where(entry => rawRecipes.Contains(entry.Key))
            .SelectMany(entry => entry.Value).SelectMany(machine => machine.GetExternalPorts())
            .Select(port => port.Key).ToHashSet();
        var rawItems = upstreamItems.Where(group => group.All(net => rawSources.Contains(net.SourcePort.Key)))
            .Select(group => group.Key).ToHashSet();
        var cycles = new Dictionary<string, int>();
        var reservedBusCells = new HashSet<GridCoord3D>();
        var committedTransportCells = new HashSet<GridCoord3D>();
        bool compactBus = busPlan?.Trunks.Any(trunk => trunk.CompactCorridor is not null) == true;

        var ownerByPortKey = current.Placeables.Values.OfType<MachineInstance>()
            .SelectMany(machine => machine.GetExternalPorts().Select(port => (port.Key, machine.InstanceId)))
            .ToDictionary(entry => entry.Key, entry => entry.InstanceId);

        if (busPlan?.SupplyZones is { Count: > 0 } supplyZones)
        {
            if (!RouteSales()) return null;
            foreach (var zone in busPlan.ReservedBusZones)
                for (int y = zone.Min.Y; y < zone.MaxExclusive.Y; y++)
                    for (int z = zone.Min.Z; z < zone.MaxExclusive.Z; z++)
                        for (int x = zone.Min.X; x < zone.MaxExclusive.X; x++)
                        {
                            var cell = new GridCoord3D(x, y, z);
                            if (lockedCells.Add(cell)) reservedBusCells.Add(cell);
                        }

            // Pré-semeia fator de empilhamento para receitas PreserveStacks (evita duplicar linhas de lingote/fibra).
            var seededCycles = ComputeSeededStackCycles(grouped, registered, nets, sharedIds, rawItems, plan, catalog, cycles);
            if (seededCycles.Count > 0)
            {
                var (nextNets, nextNotes) = Pair(cycles);
                if (nextNotes.Count > 0 && busPlan.SupplyZones is not { Count: > 0 }) return null;
                nets = nextNets;
                UpdateSharedLines();
            }

            // Roteia os suprimentos zona por zona, isolando extratores e processadores de cada barramento.
            bool zonesOk = RouteSupplyZones(supplyZones, seededCycles);
            foreach (var cell in reservedBusCells) lockedCells.Remove(cell);
            if (!zonesOk) return null;
        }
        else if (busPlan is not null)
        {
            if (!RouteSales()) return null;
            foreach (var zone in busPlan.ReservedBusZones)
                for (int y = zone.Min.Y; y < zone.MaxExclusive.Y; y++)
                    for (int z = zone.Min.Z; z < zone.MaxExclusive.Z; z++)
                        for (int x = zone.Min.X; x < zone.MaxExclusive.X; x++)
                        {
                            var cell = new GridCoord3D(x, y, z);
                            if (lockedCells.Add(cell)) reservedBusCells.Add(cell);
                        }
            // Ordena cadeias de múltiplos estágios de jusante para montante (intermediários finais antes dos anteriores)
            // e só depois os minérios brutos, evitando que rotas a montante bloqueiem as saídas mais curtas.
            var supplySet = new HashSet<string>(supplyItems, StringComparer.OrdinalIgnoreCase);
            var interProducersByItem = nets
                .Where(n => !sharedIds.Contains(n.NetId) && supplySet.Contains(n.ItemId) && !rawItems.Contains(n.ItemId))
                .GroupBy(n => n.ItemId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(n => ownerByPortKey.GetValueOrDefault(n.SourcePort.Key))
                    .Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.OrdinalIgnoreCase)!,
                    StringComparer.OrdinalIgnoreCase);
            var supplySourceOwners = nets
                .Where(n => !sharedIds.Contains(n.NetId) && supplySet.Contains(n.ItemId))
                .Select(n => ownerByPortKey.GetValueOrDefault(n.SourcePort.Key))
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var interConsumerOwnersByItem = nets
                .Where(n => !sharedIds.Contains(n.NetId) && supplySet.Contains(n.ItemId) && !rawItems.Contains(n.ItemId))
                .GroupBy(n => n.ItemId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(n => ownerByPortKey.GetValueOrDefault(n.TargetPort.Key))
                    .Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.OrdinalIgnoreCase)!,
                    StringComparer.OrdinalIgnoreCase);
            var itemDepthMemo = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var itemDepthVisiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int IntermediateDepthFromDownstream(string item)
            {
                if (itemDepthMemo.TryGetValue(item, out int cached)) return cached;
                if (!itemDepthVisiting.Add(item)) return 0;
                int depth = 0;
                if (interConsumerOwnersByItem.TryGetValue(item, out var consumers))
                {
                    foreach (var (otherItem, producers) in interProducersByItem)
                    {
                        if (string.Equals(otherItem, item, StringComparison.OrdinalIgnoreCase)) continue;
                        if (consumers.Any(producers.Contains))
                            depth = System.Math.Max(depth, 1 + IntermediateDepthFromDownstream(otherItem));
                    }
                }
                itemDepthVisiting.Remove(item);
                itemDepthMemo[item] = depth;
                return depth;
            }
            var feedsIntermediate = nets
                .Where(n => !sharedIds.Contains(n.NetId) && supplySet.Contains(n.ItemId) &&
                            ownerByPortKey.TryGetValue(n.TargetPort.Key, out var dst) &&
                            supplySourceOwners.Contains(dst))
                .Select(n => n.ItemId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            int SupplyOrder(string item) =>
                !rawItems.Contains(item) ? 0
                : feedsIntermediate.Contains(item) ? 1
                : 2;
            var orderedSupplies = supplyItems
                .OrderBy(SupplyOrder)
                .ThenBy(item => !rawItems.Contains(item) ? IntermediateDepthFromDownstream(item) : 0)
                .ThenBy(item =>
                {
                    int minTargetY = nets.Where(n => n.ItemId == item && !sharedIds.Contains(n.NetId))
                        .Select(n => n.TargetPort.WorldCell.Y).DefaultIfEmpty(int.MaxValue).Min();
                    // Roteia primeiro os intermediários com alvo mais alto (subida mais longa/restrita).
                    return !rawItems.Contains(item) ? -minTargetY : minTargetY;
                })
                .ToArray();

            var seededCycles = ComputeSeededStackCycles(grouped, registered, nets, sharedIds, rawItems, plan, catalog, cycles);
            if (seededCycles.Count > 0)
            {
                var (nextNets, nextNotes) = Pair(cycles);
                if (nextNotes.Count > 0 && busPlan.SupplyZones is not { Count: > 0 }) return null;
                nets = nextNets;
                UpdateSharedLines();
            }

            bool suppliesOk = RouteSupplies(orderedSupplies, seededCycles);
            if (suppliesOk && seededCycles.Count > 0)
            {
                var confirmed = EstimateCycles(catalog, placement.InstancesByRecipe, candidate, grouped, candidate.Routes.Values.ToArray());
                foreach (var kv in seededCycles)
                {
                    if (confirmed.GetValueOrDefault(kv.Key, 1) < kv.Value)
                    {
                        OptimizationRunContext.Log($"SIDE_PICKUP_BUS seeded stack not confirmed recipe={kv.Key} expected={kv.Value} got={confirmed.GetValueOrDefault(kv.Key, 1)}");
                        suppliesOk = false;
                        break;
                    }
                }
            }
            // Libera as células reservadas antes de construir os troncos guiados e as retiradas laterais.
            foreach (var cell in reservedBusCells) lockedCells.Remove(cell);
            if (!suppliesOk) return null;
        }
        else if (!RouteSales() || !RouteSupplies(supplyItems))
        {
            if (rawItems.Count == 0 || saleItems.Length == 0) return null;
            // O corredor de venda pode bloquear uma coleta. Deixe as saídas procurarem outro caminho com a coleta montada.
            foreach (var id in candidate.Routes.Keys.ToArray())
                candidate.RemoveRoute(id);
            lockedCells.Clear();
            committedTransportCells.Clear();
            cycles.Clear();
            (nets, notes) = Pair(cycles);
            UpdateSharedLines();
            if (!RouteSupplies(supplyItems.Where(rawItems.Contains)) || !RouteSales() ||
                !RouteSupplies(supplyItems.Where(item => !rawItems.Contains(item)))) return null;
        }

        var required = new HashSet<((string, string) Buffer, string ItemId)>();
        var tails = new List<RouteNetRequest>();
        foreach (var group in groupedNets)
        {
            var tail = group.MaxBy(net => net.SourcePort.WorldCell.ManhattanDistanceTo(net.TargetPort.WorldCell))!;
            foreach (var net in group)
                required.Add((buffers[net.TargetPort.Key], net.ItemId));
            // Dimensione a linha pelo fluxo na origem. A simulação verifica a entrega após cada retirada.
            tails.Add(tail with { NetId = $"trunk-{tail.NetId}", RequiredRatePerSecond = group.Sum(net => net.RequiredRatePerSecond) });
        }

        OptimizationRunContext.Log($"SIDE_PICKUP_TRUNKS lines={groupedNets.Length} buffers={required.Count} guided={busPlan is not null}");
        if (busPlan is not null)
        {
            // Constrói cada tronco deterministicamente ao longo do barramento antes de encaixar as retiradas laterais.
            foreach (var spec in busPlan.Trunks)
            {
                var matchingGroup = groupedNets.FirstOrDefault(g =>
                    string.Equals(g[0].ItemId, spec.ItemId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(ownerByPortKey.GetValueOrDefault(g[0].SourcePort.Key), spec.Producer.InstanceId, StringComparison.OrdinalIgnoreCase))
                    ?? groupedNets.FirstOrDefault(g =>
                        string.Equals(g[0].ItemId, spec.ItemId, StringComparison.OrdinalIgnoreCase));
                var prodNets = nets.Where(n =>
                    string.Equals(n.ItemId, spec.ItemId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(ownerByPortKey.GetValueOrDefault(n.SourcePort.Key), spec.Producer.InstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
                var sampleNet = prodNets.FirstOrDefault() ?? matchingGroup?[0] ?? nets.FirstOrDefault(n =>
                    string.Equals(n.ItemId, spec.ItemId, StringComparison.OrdinalIgnoreCase));
                if (sampleNet is null)
                {
                    OptimizationRunContext.Log($"SIDE_PICKUP_BUS missing net for item={spec.ItemId} zone={spec.ZoneIndex}");
                    return null;
                }
                double totalRate = prodNets.Length > 0
                    ? prodNets.Sum(n => n.RequiredRatePerSecond)
                    : (matchingGroup is not null
                        ? matchingGroup.Sum(n => n.RequiredRatePerSecond)
                        : nets.Where(n => string.Equals(n.ItemId, spec.ItemId, StringComparison.OrdinalIgnoreCase))
                            .Sum(n => n.RequiredRatePerSecond));
                var guided = TryBuildGuidedBusTrunk(candidate, catalog, registered, spec, sampleNet, totalRate, lockedCells,
                    uniqueTrunkId: busPlan.Trunks.Count > 2 ? $"trunk-z{spec.ZoneIndex}-{spec.ItemId}" : null);
                if (guided is null)
                {
                    OptimizationRunContext.Log($"SIDE_PICKUP_BUS failed trunk item={spec.ItemId} zone={spec.ZoneIndex}");
                    return null;
                }
                candidate.SetRoute(guided);
                foreach (var step in guided.Cells)
                {
                    lockedCells.Add(step.Cell);
                    if (step.PieceId is { } id && step.PieceOrigin is { } origin && step.PieceHeading is { } heading &&
                        pieceById.TryGetValue(id, out var piece))
                        lockedCells.UnionWith(piece.ProjectSweptCells(origin, heading));
                }
            }
        }
        else if (tails.Count == 0 || !RouteBatch("distribuição", tails))
            return null;

        var missing = BindPickups(shareOutputs: false);
        if (missing.Count > 0 && !compactBus)
        {
            // A retirada compartilhada pode caber onde faltou espaço para dois Limits.
            // Primeiro preserve a cadência independente de cada buffer quando ela for viável.
            foreach (var pickup in candidate.Routes.Values.Where(r => r.IsSidePickup).ToArray())
                candidate.RemoveRoute(pickup.NetId);
            missing = BindPickups(shareOutputs: true);
        }
        OptimizationRunContext.Log($"SIDE_PICKUP_TRUNKS unserved={missing.Count}" +
            (missing.Count > 0 ? " [" + string.Join(", ", missing.Select(r => $"{r.Buffer.Item1}.{r.Buffer.Item2}:{r.ItemId}")) + "]" : ""));
        return missing.Count == 0 ? candidate : null;

        HashSet<((string, string) Buffer, string ItemId)> BindPickups(bool shareOutputs)
        {
            SidePickupPlanner.Connect(candidate, catalog, registered, shareOutputs);
            var unserved = required.ToHashSet();
            foreach (var route in candidate.Routes.Values)
                if (buffers.TryGetValue(route.TargetPort.Key, out var buffer))
                    unserved.Remove((buffer, route.ItemId));
            return unserved;
        }

        bool RouteSales()
        {
            foreach (var sale in saleItems)
            {
                var deliveries = sale.ToArray();
                if (RouteBatch(sale.Key, deliveries.Select(AllowNearbySale).ToArray())) continue;
                var collectors = GroupSaleLines(deliveries);
                if (ReferenceEquals(collectors, deliveries) || !RouteBatch(sale.Key, collectors, shortTrial: true)) return false;
            }
            return true;
        }

        static Dictionary<string, int> ComputeSeededStackCycles(
            RecipeDef[] groupedRecipes,
            IReadOnlyList<TransportPieceDef> allPieces,
            List<RouteNetRequest> currentNets,
            HashSet<string> currentSharedIds,
            HashSet<string> currentRawItems,
            ProductionPlan currentPlan,
            FactoryCatalog cat,
            Dictionary<string, int> targetCycles)
        {
            var supplySet = currentNets
                .Where(n => !currentSharedIds.Contains(n.NetId))
                .Select(n => n.ItemId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seeded = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var unstackedFlatCaps = allPieces
                .Where(p => p.IsFlatHorizontal && !p.IsTeleporter && p.StackSize == 1 &&
                            p.TakeUnitsPerVolume == 0 && !p.IsJunctionOnly)
                .GroupBy(p => p.ChannelId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Max(p => p.MaxRatePerSecond), StringComparer.OrdinalIgnoreCase);
            var stackSizesByChannel = allPieces
                .Where(p => p.StackSize > 1 && p.TakeUnitsPerVolume == 0)
                .GroupBy(p => p.ChannelId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(p => p.StackSize).Where(s => s > 1).Distinct().OrderBy(s => s).ToArray(),
                    StringComparer.OrdinalIgnoreCase);
            foreach (var recipe in groupedRecipes)
            {
                bool outputsIntermediateSupply = recipe.Outputs.Keys.Any(outItem =>
                    supplySet.Contains(outItem) && !currentRawItems.Contains(outItem));
                if (!outputsIntermediateSupply) continue;
                var ingredient = recipe.Inputs.Single();
                string chId = cat.Items.GetValueOrDefault(ingredient.Key)?.ChannelId ?? "solid";
                if (!unstackedFlatCaps.TryGetValue(chId, out double flatCap)) continue;
                if (!stackSizesByChannel.TryGetValue(chId, out var stackSizes) || stackSizes.Length == 0) continue;
                double incomingRate = currentPlan.FlowRequirements
                    .Where(f => string.Equals(f.TargetId, recipe.Id, StringComparison.OrdinalIgnoreCase))
                    .Sum(f => f.RatePerSecond);
                int processors = currentPlan.Allocations.Where(allocation => allocation.RecipeId == recipe.Id)
                    .Sum(allocation => allocation.RoundedMachines);
                if (incomingRate <= flatCap * System.Math.Max(1, processors) + 1e-9) continue;
                int cyclesPerVolume = (int)System.Math.Clamp(System.Math.Floor(stackSizes[0] / ingredient.Value), 1, int.MaxValue);
                if (cyclesPerVolume < 2) continue;
                seeded[recipe.Id] = cyclesPerVolume;
                targetCycles[recipe.Id] = cyclesPerVolume;
            }
            return seeded;
        }

        void AddPendingSupplyGuards(
            IReadOnlyList<RouteNetRequest> currentBatch,
            IReadOnlyList<RouteNetRequest> pendingNets,
            List<GridCoord3D> addedGuards)
        {
            if (pendingNets.Count == 0) return;
            bool IsCellNavigableOnLayout(GridCoord3D c) =>
                current.Space.Contains(c) && !current.IsCellOccupiedByPlaceable(c) && !current.Space.IsCellOccupiedByAnchor(c);

            var batchPorts = new HashSet<GridCoord3D>();
            foreach (var n in currentBatch)
            {
                batchPorts.Add(n.SourcePort.ExternalNeighborCell);
                batchPorts.Add(n.TargetPort.ExternalNeighborCell);
            }
            // Protege a saída imediata de todas as rotas de suprimento ainda pendentes.
            foreach (var pending in pendingNets)
            {
                var exitCell = pending.SourcePort.ExternalNeighborCell;
                if (!batchPorts.Contains(exitCell) && lockedCells.Add(exitCell))
                    addedGuards.Add(exitCell);
            }
            // Protege as faixas de aterrissagem de extratores em cânion de largura 1 (queda dy=1).
            var canyonDrops = new List<(GridCoord3D Landing, GridCoord3D Partner, Direction3D OutFace, GridCoord3D TargetCell)>();
            foreach (var pending in pendingNets)
            {
                if (!rawSources.Contains(pending.SourcePort.Key)) continue;
                var exitCell = pending.SourcePort.ExternalNeighborCell;
                var outFace = pending.SourcePort.WorldFace;
                if (outFace.IsVertical() || IsCellNavigableOnLayout(exitCell.Step(outFace))) continue;
                var landing = exitCell.Step(Direction3D.Down);
                if (IsCellNavigableOnLayout(landing))
                    canyonDrops.Add((landing, landing.Step(outFace.Opposite()), outFace, pending.TargetPort.WorldCell));
            }
            var plotBounds = current.Space.OverallBounds;
            foreach (var grp in canyonDrops.GroupBy(d => (
                d.Landing.Y,
                d.OutFace,
                FixedCoord: d.OutFace is Direction3D.East or Direction3D.West ? d.Landing.X : d.Landing.Z)))
            {
                bool alongX = grp.Key.OutFace is Direction3D.East or Direction3D.West;
                int minPerp = grp.Min(d => alongX ? d.Landing.Z : d.Landing.X);
                int maxPerp = grp.Max(d => alongX ? d.Landing.Z : d.Landing.X);
                var sample = grp.First();
                int partnerFixed = alongX ? sample.Partner.X : sample.Partner.Z;
                for (int perp = minPerp; perp <= maxPerp; perp++)
                {
                    var landCell = alongX
                        ? new GridCoord3D(grp.Key.FixedCoord, grp.Key.Y, perp)
                        : new GridCoord3D(perp, grp.Key.Y, grp.Key.FixedCoord);
                    if (IsCellNavigableOnLayout(landCell) && !batchPorts.Contains(landCell) && lockedCells.Add(landCell))
                        addedGuards.Add(landCell);
                    var partCell = alongX
                        ? new GridCoord3D(partnerFixed, grp.Key.Y, perp)
                        : new GridCoord3D(perp, grp.Key.Y, partnerFixed);
                    if (IsCellNavigableOnLayout(partCell) && !batchPorts.Contains(partCell) && lockedCells.Add(partCell))
                        addedGuards.Add(partCell);
                }

                // Quando o alvo fica bem abaixo da aterrissagem em cânion e a extremidade é flanqueada por máquina,
                // preserva o poço vertical de saída para evitar selamento pelas rotas intermediárias.
                int plotMinPerp = alongX ? plotBounds.Min.Z : plotBounds.Min.X;
                int plotMaxPerp = alongX ? plotBounds.MaxExclusive.Z - 1 : plotBounds.MaxExclusive.X - 1;
                if (plotMaxPerp - plotMinPerp >= 1)
                {
                    var deepTargets = grp.Where(d => d.TargetCell.Y <= grp.Key.Y - 3).ToArray();
                    if (deepTargets.Length > 0)
                    {
                        var endGroups = deepTargets.GroupBy(d =>
                        {
                            int targetPerp = alongX ? d.TargetCell.Z : d.TargetCell.X;
                            return System.Math.Abs(targetPerp - plotMinPerp) <= System.Math.Abs(targetPerp - plotMaxPerp)
                                ? plotMinPerp
                                : plotMaxPerp - 1;
                        });
                        int flankFixed = partnerFixed + (partnerFixed - grp.Key.FixedCoord);
                        foreach (var endGroup in endGroups)
                        {
                            int nearEndStart = endGroup.Key;
                            int minEndTargetY = endGroup.Min(d => d.TargetCell.Y);
                            int shaftMinY = System.Math.Max(plotBounds.Min.Y, minEndTargetY + 2);
                            int shaftMaxY = grp.Key.Y - 1;
                            if (shaftMinY > shaftMaxY) continue;

                            int checkY = System.Math.Clamp(grp.Key.Y - 2, shaftMinY, shaftMaxY);
                            bool flanked = false;
                            for (int perp = nearEndStart; perp <= nearEndStart + 1 && !flanked; perp++)
                            {
                                var flankCell = alongX
                                    ? new GridCoord3D(flankFixed, checkY, perp)
                                    : new GridCoord3D(perp, checkY, flankFixed);
                                flanked = current.IsCellOccupiedByPlaceable(flankCell);
                            }
                            if (!flanked) continue;

                            for (int y = shaftMinY; y <= shaftMaxY; y++)
                                for (int perp = nearEndStart; perp <= nearEndStart + 1; perp++)
                                {
                                    var c1 = alongX
                                        ? new GridCoord3D(grp.Key.FixedCoord, y, perp)
                                        : new GridCoord3D(perp, y, grp.Key.FixedCoord);
                                    if (IsCellNavigableOnLayout(c1) && !batchPorts.Contains(c1) &&
                                        !reservedBusCells.Contains(c1) && lockedCells.Add(c1))
                                        addedGuards.Add(c1);
                                    var c2 = alongX
                                        ? new GridCoord3D(partnerFixed, y, perp)
                                        : new GridCoord3D(perp, y, partnerFixed);
                                    if (IsCellNavigableOnLayout(c2) && !batchPorts.Contains(c2) &&
                                        !reservedBusCells.Contains(c2) && lockedCells.Add(c2))
                                        addedGuards.Add(c2);
                                }
                        }
                    }
                }
            }
            // Protege os corredores internos de extratores ainda não roteados, deixando bordas em Z abertas.
            int safeZMin = plotBounds.Min.Z + 2;
            int safeZMax = plotBounds.MaxExclusive.Z - 3;
            var lowerExtCols = pendingNets
                .Where(n => rawSources.Contains(n.SourcePort.Key))
                .GroupBy(n => (n.SourcePort.ExternalNeighborCell.X, n.SourcePort.ExternalNeighborCell.Y));
            foreach (var col in lowerExtCols)
            {
                int zStart = System.Math.Max(safeZMin, col.Min(n => n.SourcePort.ExternalNeighborCell.Z));
                int zEnd = System.Math.Min(safeZMax, col.Max(n => n.SourcePort.ExternalNeighborCell.Z));
                for (int z = zStart; z <= zEnd; z++)
                {
                    var guard = new GridCoord3D(col.Key.X, col.Key.Y, z);
                    if (!batchPorts.Contains(guard) && lockedCells.Add(guard))
                        addedGuards.Add(guard);
                }
            }
        }

        bool RouteSupplyZones(IReadOnlyList<SidePickupSupplyZone> zones, IReadOnlyDictionary<string, int> seededCycles)
        {
            var rawRecipeSet = catalog.Recipes.Values.Where(r => r.IsExtractionRecipe).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var zone in zones)
            {
                var zoneMachineIds = new HashSet<string>(zone.AssignedExtractorIds, StringComparer.OrdinalIgnoreCase)
                {
                    zone.Final0InstanceId,
                    zone.Final1InstanceId
                };
                if (zone.Pre1InstanceId is not null) zoneMachineIds.Add(zone.Pre1InstanceId);

                var zoneByRecipe = new Dictionary<string, IReadOnlyList<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in placement.InstancesByRecipe)
                {
                    var filtered = kv.Value.Where(m => zoneMachineIds.Contains(m.InstanceId)).ToArray();
                    if (filtered.Length > 0) zoneByRecipe[kv.Key] = filtered;
                }

                // Monta um subplano proporcional apenas para a zona atual (evita misturar 84 minas de 4 zonas!).
                var f0 = (MachineInstance)current.Placeables[zone.Final0InstanceId];
                var f1 = (MachineInstance)current.Placeables[zone.Final1InstanceId];
                var p1 = zone.Pre1InstanceId is not null ? (MachineInstance)current.Placeables[zone.Pre1InstanceId] : null;
                var extMachines = zone.AssignedExtractorIds.Select(id => (MachineInstance)current.Placeables[id]).ToArray();
                int zExt0Count = extMachines.Count(m =>
                    catalog.Recipes.TryGetValue(m.AssignedRecipeIds[0], out var r) &&
                    r.Outputs.Keys.Any(o => catalog.Recipes[f0.AssignedRecipeIds[0]].Inputs.ContainsKey(o)));
                int zExt1Count = extMachines.Length - zExt0Count;
                double ratePerExt = extMachines.Length > 0
                    ? extMachines.Select(m => catalog.Recipes[m.AssignedRecipeIds[0]].CyclesPerSecond(m.Definition, 1) *
                        catalog.Recipes[m.AssignedRecipeIds[0]].Outputs.Values.Max()).First()
                    : 0.2;

                var zoneAllocs = new List<RecipeAllocation>();
                void AddAlloc(string rId, string mId, int count, double cyclesPerSec)
                {
                    var rec = catalog.Recipes[rId];
                    var ins = rec.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * cyclesPerSec, StringComparer.OrdinalIgnoreCase);
                    var outs = rec.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * cyclesPerSec, StringComparer.OrdinalIgnoreCase);
                    zoneAllocs.Add(new RecipeAllocation(rId, mId, count, count, cyclesPerSec, 0, 0, ins, outs));
                }
                foreach (var grp in extMachines.GroupBy(m => (R: m.AssignedRecipeIds[0], M: m.Definition.Id)))
                    AddAlloc(grp.Key.R, grp.Key.M, grp.Count(), grp.Count() * catalog.Recipes[grp.Key.R].CyclesPerSecond(grp.First().Definition, 1));
                AddAlloc(f0.AssignedRecipeIds[0], f0.Definition.Id, 1, System.Math.Max(1e-3, zExt0Count * ratePerExt));
                if (p1 is not null)
                {
                    AddAlloc(p1.AssignedRecipeIds[0], p1.Definition.Id, 1, System.Math.Max(1e-3, zExt1Count * ratePerExt));
                    AddAlloc(f1.AssignedRecipeIds[0], f1.Definition.Id, 1, System.Math.Max(1e-3, zExt1Count * ratePerExt));
                }
                else
                {
                    AddAlloc(f1.AssignedRecipeIds[0], f1.Definition.Id, 1, System.Math.Max(1e-3, zExt1Count * ratePerExt));
                }

                var emptyRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var zoneFlows = ProductionFlows.Build(zoneAllocs, emptyRates, emptyRates, emptyRates, 1e-9, null, catalog);
                var zonePlan = new ProductionPlan(ProductionSolveStatus.Optimal, "zone", 0, zoneAllocs,
                    emptyRates, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), emptyRates, emptyRates, zoneFlows, 0, 0, 0);

                var (zNets, zNotes) = BuildRouteNets(catalog, zonePlan, zoneByRecipe, current.Space,
                    options.MaxChannelRatePerCell, current, seededCycles, includeSurplus: false);
                if (zNotes.Count > 0)
                {
                    OptimizationRunContext.Log($"SIDE_PICKUP_ZONE z={zone.ZoneIndex} notes={string.Join(" | ", zNotes.Take(2))}");
                    return false;
                }

                // Ordena lotes da zona: intermediários (pre1->f1) primeiro, depois matérias-primas de andares mais altos
                // (evita que o lote inferior sele a descida dos extratores superiores para seus processadores).
                var zItemOrder = zNets
                    .GroupBy(n => n.ItemId, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.All(n => rawSources.Contains(n.SourcePort.Key)) ? 1 : 0)
                    .ThenByDescending(g => g.Average(n => n.SourcePort.WorldCell.Y))
                    .ThenBy(g => g.Min(n => n.TargetPort.WorldCell.Y))
                    .Select(g => g.Key)
                    .ToArray();

                // Protege saídas, corredores, quedas de cânion e portas horizontais de processadores das outras zonas pendentes.
                var pendingOtherOutputs = new List<GridCoord3D>();
                var zoneNetKeys = zNets.Select(n => n.SourcePort.ExternalNeighborCell).ToHashSet();
                var plotBounds = current.Space.OverallBounds;
                int safeZMin = plotBounds.Min.Z + 2;
                int safeZMax = plotBounds.MaxExclusive.Z - 3;
                bool IsNavigableHere(GridCoord3D c) =>
                    current.Space.Contains(c) && !current.IsCellOccupiedByPlaceable(c) && !current.Space.IsCellOccupiedByAnchor(c);
                var otherExtExitsByCol = new Dictionary<(int X, int Y), (int MinZ, int MaxZ)>();
                var otherCanyonDrops = new List<(GridCoord3D Landing, GridCoord3D Partner, Direction3D OutFace)>();
                foreach (var other in zones)
                {
                    if (other.ZoneIndex <= zone.ZoneIndex) continue;
                    foreach (var extId in other.AssignedExtractorIds)
                    {
                        var ext = (MachineInstance)current.Placeables[extId];
                        foreach (var p in ext.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input))
                        {
                            var air = p.ExternalNeighborCell;
                            if (!zoneNetKeys.Contains(air) && lockedCells.Add(air))
                                pendingOtherOutputs.Add(air);
                            var colKey = (air.X, air.Y);
                            if (otherExtExitsByCol.TryGetValue(colKey, out var span))
                                otherExtExitsByCol[colKey] = (System.Math.Min(span.MinZ, air.Z), System.Math.Max(span.MaxZ, air.Z));
                            else
                                otherExtExitsByCol[colKey] = (air.Z, air.Z);
                            if (!p.WorldFace.IsVertical() && !IsNavigableHere(air.Step(p.WorldFace)))
                            {
                                var landing = air.Step(Direction3D.Down);
                                if (IsNavigableHere(landing))
                                    otherCanyonDrops.Add((landing, landing.Step(p.WorldFace.Opposite()), p.WorldFace));
                            }
                        }
                    }
                    // Protege vizinhos de entrada horizontal dos processadores de zonas futuras.
                    var otherProcs = new[] { other.Final0InstanceId, other.Final1InstanceId, other.Pre1InstanceId }
                        .Where(id => id is not null)
                        .Select(id => (MachineInstance)current.Placeables[id!]);
                    foreach (var proc in otherProcs)
                    {
                        foreach (var p in proc.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output && !p.WorldFace.IsVertical()))
                        {
                            var nCell = p.ExternalNeighborCell;
                            if (IsNavigableHere(nCell) && !zoneNetKeys.Contains(nCell) && !reservedBusCells.Contains(nCell) && lockedCells.Add(nCell))
                                pendingOtherOutputs.Add(nCell);
                        }
                    }
                }
                foreach (var grp in otherCanyonDrops.GroupBy(d => (
                    d.Landing.Y,
                    d.OutFace,
                    FixedCoord: d.OutFace is Direction3D.East or Direction3D.West ? d.Landing.X : d.Landing.Z)))
                {
                    bool alongX = grp.Key.OutFace is Direction3D.East or Direction3D.West;
                    int minPerp = grp.Min(d => alongX ? d.Landing.Z : d.Landing.X);
                    int maxPerp = grp.Max(d => alongX ? d.Landing.Z : d.Landing.X);
                    var sample = grp.First();
                    int partnerFixed = alongX ? sample.Partner.X : sample.Partner.Z;
                    for (int perp = minPerp; perp <= maxPerp; perp++)
                    {
                        var landCell = alongX
                            ? new GridCoord3D(grp.Key.FixedCoord, grp.Key.Y, perp)
                            : new GridCoord3D(perp, grp.Key.Y, grp.Key.FixedCoord);
                        if (IsNavigableHere(landCell) && !zoneNetKeys.Contains(landCell) && lockedCells.Add(landCell))
                            pendingOtherOutputs.Add(landCell);
                        var partCell = alongX
                            ? new GridCoord3D(partnerFixed, grp.Key.Y, perp)
                            : new GridCoord3D(perp, grp.Key.Y, partnerFixed);
                        if (IsNavigableHere(partCell) && !zoneNetKeys.Contains(partCell) && lockedCells.Add(partCell))
                            pendingOtherOutputs.Add(partCell);
                    }
                }
                foreach (var (colKey, span) in otherExtExitsByCol)
                {
                    int zStart = System.Math.Max(safeZMin, span.MinZ);
                    int zEnd = System.Math.Min(safeZMax, span.MaxZ);
                    for (int z = zStart; z <= zEnd; z++)
                    {
                        var guard = new GridCoord3D(colKey.X, colKey.Y, z);
                        if (!zoneNetKeys.Contains(guard) && lockedCells.Add(guard))
                            pendingOtherOutputs.Add(guard);
                    }
                }

                // Roteia item por item dentro da zona com prefixo único no NetId.
                for (int bi = 0; bi < zItemOrder.Length; bi++)
                {
                    string item = zItemOrder[bi];
                    var batch = zNets
                        .Where(n => string.Equals(n.ItemId, item, StringComparison.OrdinalIgnoreCase))
                        .Select(n => RequirePlannedPacking(n, seededCycles) with { NetId = $"z{zone.ZoneIndex}-{n.NetId}" })
                        .ToArray();

                    var addedGuards = new List<GridCoord3D>();
                    var pendingSet = zItemOrder.Skip(bi + 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var pendingInZone = zNets.Where(n => pendingSet.Contains(n.ItemId)).ToArray();
                    AddPendingSupplyGuards(batch, pendingInZone, addedGuards);
                    // Protege vizinhos de entrada horizontal dos destinos pendentes desta zona.
                    var batchTargets = batch
                        .SelectMany(n => n.TargetPortOptions ?? [n.TargetPort])
                        .Select(p => ownerByPortKey.GetValueOrDefault(p.Key))
                        .Where(id => !string.IsNullOrEmpty(id))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var batchAirCells = batch
                        .SelectMany(n => (n.SourcePortOptions ?? [n.SourcePort]).Concat(n.TargetPortOptions ?? [n.TargetPort]))
                        .Select(p => p.ExternalNeighborCell)
                        .ToHashSet();
                    var pendingTargetIds = pendingInZone
                        .SelectMany(n => n.TargetPortOptions ?? [n.TargetPort])
                        .Select(p => ownerByPortKey.GetValueOrDefault(p.Key))
                        .Where(id => !string.IsNullOrEmpty(id) && !batchTargets.Contains(id!))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var targetId in pendingTargetIds)
                    {
                        var proc = (MachineInstance)current.Placeables[targetId!];
                        foreach (var p in proc.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output && !p.WorldFace.IsVertical()))
                        {
                            var nCell = p.ExternalNeighborCell;
                            if (IsNavigableHere(nCell) && !batchAirCells.Contains(nCell) && !reservedBusCells.Contains(nCell) && lockedCells.Add(nCell))
                                addedGuards.Add(nCell);
                        }
                    }
                    bool ok = RouteBatch($"z{zone.ZoneIndex}-{item}", batch);
                    foreach (var g in addedGuards) lockedCells.Remove(g);
                    if (!ok)
                    {
                        foreach (var g in pendingOtherOutputs) lockedCells.Remove(g);
                        return false;
                    }
                }
                foreach (var g in pendingOtherOutputs) lockedCells.Remove(g);
            }
            return true;
        }

        bool RouteSupplies(IEnumerable<string> items, IReadOnlyDictionary<string, int>? seededCycles = null)
        {
            // A coleta estabelece o tamanho real das pilhas antes de distribuir aos buffers.
            var remaining = items.ToList();
            while (remaining.Count > 0)
            {
                string item = remaining[0];
                remaining.RemoveAt(0);
                var batch = nets.Where(net => net.ItemId == item && !sharedIds.Contains(net.NetId))
                    .Select(net => RequirePlannedPacking(net, seededCycles)).ToArray();
                List<GridCoord3D>? addedGuards = null;
                if (busPlan is not null && remaining.Count > 0)
                {
                    addedGuards = [];
                    var pendingItems = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
                    var pendingNets = nets.Where(n => !sharedIds.Contains(n.NetId) && pendingItems.Contains(n.ItemId)).ToArray();
                    AddPendingSupplyGuards(batch, pendingNets, addedGuards);
                }
                bool ok = RouteBatch(item, batch);
                if (addedGuards is not null)
                    foreach (var cell in addedGuards)
                        lockedCells.Remove(cell);
                if (!ok) return false;
                var arrivals = EstimateCycles(catalog, placement.InstancesByRecipe, candidate, grouped, candidate.Routes.Values.ToArray());
                if (seededCycles is { Count: > 0 })
                {
                    var remainingSet = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in seededCycles)
                    {
                        var rec = grouped.FirstOrDefault(r => string.Equals(r.Id, kv.Key, StringComparison.OrdinalIgnoreCase));
                        string? inKey = rec?.Inputs.Single().Key;
                        bool stillPending = inKey is not null && remainingSet.Any(p =>
                            TagSet.MatchesReference(p, catalog.Items.GetValueOrDefault(p)?.Tags ?? TagSet.Empty, inKey));
                        if (stillPending)
                        {
                            if (arrivals.GetValueOrDefault(kv.Key, 1) < kv.Value)
                                arrivals[kv.Key] = kv.Value;
                        }
                        else if (arrivals.GetValueOrDefault(kv.Key, 1) < kv.Value)
                        {
                            OptimizationRunContext.Log($"SIDE_PICKUP_BUS seeded stack failed after input route recipe={kv.Key} expected={kv.Value} got={arrivals.GetValueOrDefault(kv.Key, 1)}");
                            return false;
                        }
                    }
                }
                if (!arrivals.Any(pair => pair.Value != cycles.GetValueOrDefault(pair.Key, 1))) continue;
                cycles = arrivals;
                (nets, notes) = Pair(cycles);
                if (notes.Count > 0) return false;
                UpdateSharedLines();
            }
            return true;
        }

        RouteNetRequest RequirePlannedPacking(RouteNetRequest net, IReadOnlyDictionary<string, int>? seededCycles)
        {
            if (seededCycles is not { Count: > 0 } ||
                !ownerByPortKey.TryGetValue(net.TargetPort.Key, out string? owner) ||
                current.Placeables[owner] is not MachineInstance machine)
                return net;
            foreach (string id in machine.AssignedRecipeIds)
            {
                if (!seededCycles.TryGetValue(id, out int cycles)) continue;
                var ingredient = catalog.Recipes[id].Inputs.Single();
                if (!TagSet.MatchesReference(net.ItemId, net.ItemTags ?? TagSet.Empty, ingredient.Key)) continue;
                return net with { MinimumArrivalUnitsPerVolume = (int)System.Math.Ceiling(cycles * ingredient.Value - 1e-9) };
            }
            return net;
        }

        void UpdateSharedLines()
        {
            groupedNets = FindSharedLines(nets);
            sharedIds = groupedNets.SelectMany(group => group).Select(net => net.NetId).ToHashSet();
        }

        (List<RouteNetRequest> Nets, List<string> Notes) Pair(Dictionary<string, int> stackCycles) =>
            BuildRouteNets(catalog, plan, placement.InstancesByRecipe, current.Space,
                options.MaxChannelRatePerCell, current, stackCycles, includeSurplus: false);

        RouteNetRequest[][] FindSharedLines(List<RouteNetRequest> paired) => paired.Where(net => buffers.ContainsKey(net.TargetPort.Key))
            .GroupBy(net => (net.SourcePort.Key, net.ItemId, net.Package))
            .Where(group => group.Count() >= 3).Select(group => group.ToArray()).ToArray();

        RouteNetRequest[] GroupSaleLines(RouteNetRequest[] batch)
        {
            var first = batch[0];
            var belts = registered.Where(piece => piece.ChannelId == first.EffectiveChannelId && piece.IsFlatHorizontal &&
                piece.StackSize == 1 && piece.TakeUnitsPerVolume == 0 && !piece.IsJunctionOnly).ToArray();
            if (batch.Length < 2 || belts.Length == 0) return batch;

            var faces = salePorts.SelectMany(ports => ports
                .Where(port => port.Definition.AllowsItem(PortDirection.Input, first.EffectiveChannelId, first.ItemId,
                    first.ItemTags ?? TagSet.Empty))
                .GroupBy(port => port.WorldFace).Select(face => face.ToArray())).ToList();
            var allTargets = faces.SelectMany(face => face).ToArray();
            var connections = new List<RouteNetRequest>(batch.Length);
            var toRoute = new List<RouteNetRequest>(batch.Length);
            foreach (var net in batch)
            {
                var outputs = net.SourcePortOptions ?? [net.SourcePort];
                var direct = allTargets.Where(port => outputs.Any(output => output.IsDirectlyConnectedTo(port))).ToArray();
                if (options.AllowDirectCoupling && direct.Length > 0)
                    connections.Add(net with { TargetPort = direct[0], TargetPortOptions = direct });
                else
                    toRoute.Add(net);
            }
            if (toRoute.Count < 2) return batch;

            bool alongX = toRoute.Max(net => net.SourcePort.WorldCell.X) - toRoute.Min(net => net.SourcePort.WorldCell.X) >=
                toRoute.Max(net => net.SourcePort.WorldCell.Z) - toRoute.Min(net => net.SourcePort.WorldCell.Z);
            var ordered = toRoute.OrderBy(net => alongX ? net.SourcePort.WorldCell.X : net.SourcePort.WorldCell.Z).ToArray();
            var line = new List<RouteNetRequest>();
            double loose = 0;
            double packed = 0;
            foreach (var net in ordered)
            {
                double looseRate = net.Package is null ? net.RequiredRatePerSecond : 0;
                double packedRate = net.Package is null ? 0 : net.RequiredRatePerSecond;
                if (line.Count > 0 && (loose + packed + looseRate + packedRate > options.GetChannelRateCap(first.EffectiveChannelId) + 1e-9 ||
                    !belts.Any(belt => belt.SupportsRates(loose + looseRate, packed + packedRate))))
                    FinishLine();
                line.Add(net);
                loose += looseRate;
                packed += packedRate;
            }
            FinishLine();
            return connections.ToArray();

            void FinishLine()
            {
                // Uma face dá às rotas da linha um destino em comum e deixa outras faces livres para outra linha.
                var face = faces.Where(ports => ports.Any(port => port.Definition.MaxRatePerSecond >= loose + packed))
                    .MinBy(ports => line.Sum(net => ports.Min(port => Distance(net, port))));
                if (face is null)
                    connections.AddRange(line);
                else
                {
                    faces.Remove(face);
                    foreach (var net in line)
                        connections.Add(net with { TargetPort = face.MinBy(port => Distance(net, port)), TargetPortOptions = face });
                }
                loose = packed = 0;
                line.Clear();
            }

            int Distance(RouteNetRequest net, WorldPort port) => (net.SourcePortOptions ?? [net.SourcePort])
                .Min(output => output.ExternalNeighborCell.ManhattanDistanceTo(port.ExternalNeighborCell));
        }

        RouteNetRequest AllowNearbySale(RouteNetRequest net)
        {
            if (!sales.Contains(net.TargetPort.Key)) return net;
            var outputs = net.SourcePortOptions ?? [net.SourcePort];
            var alternatives = salePorts.Select(ports => ports.Where(port => port.Definition.AllowsItem(
                    PortDirection.Input, net.EffectiveChannelId, net.ItemId, net.ItemTags ?? TagSet.Empty))
                .OrderByDescending(port => outputs.Any(output => output.IsDirectlyConnectedTo(port)))
                .ThenBy(port => outputs.Min(output => output.ExternalNeighborCell.ManhattanDistanceTo(port.ExternalNeighborCell)))
                .FirstOrDefault()).Where(port => port.Definition is not null);
            return net with { TargetPortOptions = (net.TargetPortOptions ?? [net.TargetPort]).Concat(alternatives).Distinct().ToArray() };
        }

        bool RouteBatch(string name, IReadOnlyList<RouteNetRequest> batch, bool shortTrial = false)
        {
            bool isSalesBatch = batch.All(net => sales.Contains(net.TargetPort.Key));
            var space = current.Space;
            if (lockedCells.Count > 0)
                space = new BuildSpace(space.AllowedRegions,
                    space.BlockedRegions.Concat(lockedCells.Select(cell => new BoundingBox3D(cell, GridCoord3D.One))),
                    space.FixedAnchors, space.Platforms);
            var working = new FactoryLayout(space, current.Ruleset, current.Physics);
            // Mantém todas as máquinas em working.Placeables para que o roteador enxergue portas reais
            // nas checagens de prioridade FirstCompatible, proibindo apenas MachineBypass não participante.
            foreach (var entity in current.Placeables.Values)
                working.AddPlaceable(entity);
            var batchOptions = isSalesBatch
                ? lineOptions with { SameItemSharingDiscount = System.Math.Max(lineOptions.SameItemSharingDiscount, lineOptions.StepCost) }
                : lineOptions;
            if (busPlan is not null && !isSalesBatch)
            {
                var participatingMachines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var net in batch)
                {
                    foreach (var port in (net.SourcePortOptions ?? [net.SourcePort]))
                        if (ownerByPortKey.TryGetValue(port.Key, out var srcOwner))
                            participatingMachines.Add(srcOwner);
                    foreach (var port in (net.TargetPortOptions ?? [net.TargetPort]))
                        if (ownerByPortKey.TryGetValue(port.Key, out var dstOwner))
                            participatingMachines.Add(dstOwner);
                }
                var nonParticipatingMachines = current.Placeables.Values
                    .OfType<MachineInstance>()
                    .Where(m => !participatingMachines.Contains(m.InstanceId))
                    .Select(m => m.InstanceId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var reservedOrCommitted = new HashSet<GridCoord3D>(reservedBusCells);
                reservedOrCommitted.UnionWith(committedTransportCells);
                batchOptions = batchOptions with
                {
                    ForbiddenBypassMachineIds = nonParticipatingMachines,
                    ReservedFutureTransportCells = reservedOrCommitted,
                    DisableNegotiationFastFail = busPlan.SupplyZones is { Count: > 0 }
                };
            }
            if (shortTrial)
                batchOptions = batchOptions with { MaxNodeExpansionsPerNet = System.Math.Min(batchOptions.MaxNodeExpansionsPerNet, 12_000) };
            var routing = router.RouteAll(working, batch, batchOptions);
            if (routing.CongestionResolved && routing.Routes.Any(route => route.Cells.Any(IsHorizontalGap)))
            {
                // Uma esteira de outro trajeto do mesmo lote pode aparar a queda antes do destino do salto.
                // Confira o lote montado e tente novamente nessas posições, permitindo colocar peças no vão.
                foreach (var route in routing.Routes) candidate.SetRoute(route);
                var missingInputs = TransportTopology.ResolveOutputPriorities(candidate, registered, pieceById, catalog)
                    .MissingInputs.Where(issue => issue.RequiresBelt).Select(issue => issue.NetId).ToHashSet();
                bool retry = routing.Routes.Any(route => missingInputs.Contains(route.NetId) && route.Cells.Any(IsHorizontalGap));
                foreach (var route in routing.Routes) candidate.RemoveRoute(route.NetId);
                if (retry)
                {
                    OptimizationRunContext.Log($"SIDE_PICKUP_ROUTE {name} repair horizontal gaps");
                    routing = router.RouteAll(working, batch, batchOptions with { AllowHorizontalAirGaps = false });
                }
            }
            OptimizationRunContext.Log($"SIDE_PICKUP_ROUTE {name} {routing.Routes.Count}/{batch.Count} failed={routing.FailedNetIds.Count} conflicts={routing.RemainingConflicts}");
            if (!routing.CongestionResolved)
            {
                int logged = 0;
                foreach (string id in routing.FailedNetIds.Take(2))
                    if (PathFinder3DRouter.LastNetDiagnostics.TryGetValue(id, out string? diagnostic))
                    {
                        OptimizationRunContext.Log($"SIDE_PICKUP_ROUTE {id} {diagnostic}");
                        logged++;
                    }
                if (logged == 0)
                    foreach (var entry in PathFinder3DRouter.LastNetDiagnostics.Take(3))
                        OptimizationRunContext.Log($"SIDE_PICKUP_ROUTE {entry.Key} {entry.Value}");
                foreach (var conflict in PathFinder3DRouter.LastNetDiagnostics.Where(entry => entry.Key.StartsWith("CONFLICT@", StringComparison.Ordinal)).Take(2))
                    OptimizationRunContext.Log($"SIDE_PICKUP_ROUTE {conflict.Key} {conflict.Value}");
                return false;
            }
            foreach (var route in routing.Routes)
            {
                candidate.SetRoute(route);
                foreach (var step in route.Cells)
                {
                    lockedCells.Add(step.Cell);
                    committedTransportCells.Add(step.Cell);
                    if (step.PieceId is { } id && step.PieceOrigin is { } origin && step.PieceHeading is { } heading &&
                        pieceById.TryGetValue(id, out var piece))
                    {
                        var swept = piece.ProjectSweptCells(origin, heading);
                        lockedCells.UnionWith(swept);
                        committedTransportCells.UnionWith(swept);
                    }
                }
                if (busPlan is not null && !isSalesBatch)
                {
                    // Protege saídas-irmãs prioritárias não utilizadas de peças FirstCompatible comprometidas
                    // para impedir que lotes posteriores capturem prioridade de rotas anteriores.
                    foreach (var inst in route.Cells
                        .Where(c => c.PieceId is not null && c.PieceOrigin.HasValue && c.PieceHeading.HasValue && c.OutputIndex.HasValue)
                        .DistinctBy(c => (c.PieceId, c.PieceOrigin, c.PieceHeading, c.OutputIndex)))
                    {
                        if (!pieceById.TryGetValue(inst.PieceId!, out var piece) ||
                            piece.Connections is not { Distribution: OutputDistribution.FirstCompatible, Outputs.Count: > 1 } conn)
                            continue;
                        var origin = inst.PieceOrigin!.Value;
                        var heading = inst.PieceHeading!.Value;
                        int usedOutIdx = inst.OutputIndex!.Value;
                        foreach (int hiIdx in TransportTopology.OrderTransportOutputs(candidate, piece, heading))
                        {
                            if (hiIdx == usedOutIdx) break;
                            var hiOut = conn.Outputs[hiIdx];
                            var hiCell = origin + TransportPieceDef.OrientOffset(hiOut.ExitCell, heading);
                            var hiFace = TransportPieceDef.OrientFace(hiOut.Face, heading);
                            var airCell = hiCell.Step(hiFace);
                            if (!current.Space.Contains(airCell) ||
                                current.IsCellOccupiedByPlaceable(airCell) ||
                                current.Space.IsCellOccupiedByAnchor(airCell))
                                continue;
                            lockedCells.Add(airCell);
                            if (current.Ruleset.SupportsFreefall && hiFace != Direction3D.Up &&
                                hiOut.MaxDropSightHeight is int sight && sight > 0)
                            {
                                for (int dy = 1; dy <= sight; dy++)
                                {
                                    var dropCell = new GridCoord3D(airCell.X, airCell.Y - dy, airCell.Z);
                                    if (!current.Space.Contains(dropCell) ||
                                        current.IsCellOccupiedByPlaceable(dropCell) ||
                                        current.Space.IsCellOccupiedByAnchor(dropCell))
                                        break;
                                    lockedCells.Add(dropCell);
                                }
                            }
                        }
                    }
                }
            }
            return true;
        }

        static bool IsHorizontalGap(TransportCell cell) =>
            cell.PieceId is null && cell.Kind == TransportSegmentKind.FreefallDrop && !cell.OutgoingDirection.IsVertical();
    }

    public static (List<RouteNetRequest> Nets, List<string> Notes) BuildRouteNets(
        FactoryCatalog catalog,
        ProductionPlan plan,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe,
        BuildSpace? space = null,
        double maxChannelRatePerLine = double.PositiveInfinity,
        FactoryLayout? layout = null,
        IReadOnlyDictionary<string, int>? cyclesPerVolume = null,
        bool includeSurplus = true)
    {
        var nets = new List<RouteNetRequest>();
        var notes = new List<string>();

        var effectiveSpace = space ?? layout?.Space;
        var allocByRecipe = plan.Allocations.ToLookup(a => a.RecipeId, StringComparer.OrdinalIgnoreCase);
        var assignedOutputItem = new Dictionary<(GridCoord3D, Direction3D, string), string>();
        var assignedInputItem = new Dictionary<(GridCoord3D, Direction3D, string), string>();
        int netCounter = 1;

        var sellAnchors = effectiveSpace?.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).ToList() ?? new List<FixedAnchor>();
        var sourceAnchors = effectiveSpace?.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.InputSource).ToList() ?? new List<FixedAnchor>();

        foreach (var (flow, position) in ExpandPositionFlows(plan.FlowRequirements, catalog)
            .OrderBy(entry => entry.Flow.TargetId.StartsWith("SURPLUS:", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(entry => catalog.Recipes.GetValueOrDefault(entry.Flow.SourceId)?
                .GetOutputPort(entry.Flow.ItemId, catalog.Items.GetValueOrDefault(entry.Flow.ItemId)?.Tags ?? TagSet.Empty) is not null))
        {
            bool isRawFlow = flow.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase);
            bool isSurplusFlow = flow.TargetId.StartsWith("SURPLUS:", StringComparison.OrdinalIgnoreCase);
            bool isTargetFlow = isSurplusFlow || flow.TargetId.StartsWith("TARGET:", StringComparison.OrdinalIgnoreCase);
            if (isSurplusFlow && !includeSurplus) continue;

            var channel = catalog.Items.TryGetValue(flow.ItemId, out var itemDef) ? itemDef.Channel : FlowChannel.Solid;
            string channelId = itemDef?.ChannelId ?? channel.ToString().ToLowerInvariant();
            var itemTags = itemDef?.Tags ?? TagSet.Empty;
            if (isSurplusFlow && !sellAnchors.SelectMany(anchor => anchor.GetExternalPorts()).Any(port =>
                port.Definition.AllowsItem(PortDirection.Input, channelId, flow.ItemId, itemTags)))
                continue;

            var sourceRecipe = catalog.Recipes.GetValueOrDefault(flow.SourceId);
            int unitsPerVolume = sourceRecipe?.PreserveStacks == true
                ? (int)sourceRecipe.Outputs.FirstOrDefault(output => TagSet.MatchesReference(flow.ItemId, itemTags, output.Key)).Value : 1;
            unitsPerVolume = (int)System.Math.Min(int.MaxValue,
                (long)unitsPerVolume * (cyclesPerVolume?.GetValueOrDefault(flow.SourceId, 1) ?? 1));
            var package = itemDef?.Package ?? (unitsPerVolume > 1 ? new PackageContents(flow.ItemId, unitsPerVolume) : null);
            var volumeRate = itemDef?.Package is null && unitsPerVolume > 1 ? flow.RatePerSecond / unitsPerVolume : flow.RatePerSecond;

            List<OwnedPort> candidateOutputs;
            int producerEntityCount;
            var sourcePriorities = new Dictionary<WorldPort, IReadOnlyList<WorldPort>>();

            if (isRawFlow)
            {
                if (sourceAnchors.Count == 0)
                {
                    notes.Add($"O fluxo de '{flow.ItemId}' depende de uma fonte externa. Cadastre uma Fonte de entrada ou uma receita de produção.");
                    continue;
                }
                candidateOutputs = CollectAnchorPorts(sourceAnchors, PortDirection.Output, channelId, flow.ItemId, itemTags, assignedOutputItem);
                producerEntityCount = sourceAnchors.Count;
            }
            else
            {
                if (!instancesByRecipe.TryGetValue(flow.SourceId, out var producers) || producers.Count == 0)
                {
                    notes.Add($"Nenhuma máquina produtora posicionada para '{flow.ItemId}' ({flow.SourceId}).");
                    continue;
                }
                candidateOutputs = CollectMachinePorts(producers, PortDirection.Output, channelId, flow.ItemId, itemTags, assignedOutputItem,
                    sourceRecipe?.GetOutputPort(flow.ItemId, itemTags), sourcePriorities: sourcePriorities, layout: layout);
                producerEntityCount = producers.Count;
            }

            List<OwnedPort> candidateInputs;
            int consumerEntityCount;

            if (isTargetFlow)
            {
                if (sellAnchors.Count == 0) continue;
                candidateInputs = CollectAnchorPorts(sellAnchors, PortDirection.Input, channelId, flow.ItemId, itemTags, assignedInputItem);
                consumerEntityCount = sellAnchors.Count;
            }
            else
            {
                if (!instancesByRecipe.TryGetValue(flow.TargetId, out var consumers) || consumers.Count == 0)
                {
                    notes.Add($"Nenhuma máquina consumidora posicionada para '{flow.ItemId}' ({flow.TargetId}).");
                    continue;
                }
                candidateInputs = CollectMachinePorts(consumers, PortDirection.Input, channelId, flow.ItemId, itemTags, assignedInputItem,
                    bufferId: position?.BufferId);
                consumerEntityCount = consumers.Count;
            }

            if (candidateOutputs.Count == 0 || candidateInputs.Count == 0)
            {
                notes.Add($"Fluxo '{flow.ItemId}' ({flow.SourceId} -> {flow.TargetId}) sem portas compatíveis livres ({channelId}).");
                continue;
            }

            int neededOutputs = candidateOutputs.Count;
            double srcTotalOut = allocByRecipe[flow.SourceId].Sum(allocation => allocation.OutputRates.GetValueOrDefault(flow.ItemId));
            if (!isRawFlow && srcTotalOut > 1e-9)
            {
                double ratePerProd = srcTotalOut / System.Math.Max(1, producerEntityCount);
                int neededProd = System.Math.Clamp((int)System.Math.Ceiling(flow.RatePerSecond / ratePerProd - 1e-9), 1, producerEntityCount);
                neededOutputs = System.Math.Min(candidateOutputs.Count, neededProd);
            }

            int neededInputs = candidateInputs.Count;
            double dstTotalIn = allocByRecipe[flow.TargetId].Sum(allocation => allocation.InputRates.GetValueOrDefault(flow.ItemId));
            if (!isTargetFlow && dstTotalIn > 1e-9)
            {
                if (position is not null && catalog.Recipes.TryGetValue(flow.TargetId, out var recipe))
                {
                    double totalQuantity = recipe.InputPositions
                        .Where(input => TagSet.MatchesReference(flow.ItemId, itemTags, input.ItemId)).Sum(input => (double)input.Quantity);
                    dstTotalIn *= position.Quantity / totalQuantity;
                }
                double ratePerCons = dstTotalIn / System.Math.Max(1, consumerEntityCount);
                int neededCons = System.Math.Clamp((int)System.Math.Ceiling(flow.RatePerSecond / ratePerCons - 1e-9), 1, consumerEntityCount);
                neededInputs = System.Math.Min(candidateInputs.Count, neededCons);
            }

            double pieceCap = catalog.TransportPieces.Values
                .Where(p => p.ChannelId == channelId && !p.IsJunctionOnly)
                .Select(p => package is not null
                    ? System.Math.Min(p.MaxRatePerSecond, p.MaxPackedRatePerSecond ?? double.PositiveInfinity)
                    : p.MaxRatePerSecond).DefaultIfEmpty(double.PositiveInfinity).Max();
            double lineCap = channelId == "solid" ? System.Math.Min(pieceCap, maxChannelRatePerLine) : pieceCap;
            int maxPairs = System.Math.Max(candidateOutputs.Count, candidateInputs.Count);
            int minLinesForCap = double.IsFinite(lineCap) && lineCap > 1e-9
                ? (int)System.Math.Min(maxPairs, System.Math.Ceiling(volumeRate / lineCap - 1e-9))
                : 1;

            if (isTargetFlow)
                neededInputs = System.Math.Min(candidateInputs.Count, System.Math.Max(neededOutputs, minLinesForCap));

            int desiredOutputs = System.Math.Min(candidateOutputs.Count, System.Math.Max(neededOutputs, minLinesForCap));
            int desiredInputs = System.Math.Min(candidateInputs.Count, System.Math.Max(neededInputs, minLinesForCap));

            var remainingOuts = new List<OwnedPort>(candidateOutputs);
            var remainingIns = new List<OwnedPort>(candidateInputs);
            var usedOutsInFlow = new List<OwnedPort>();
            var usedInsInFlow = new List<OwnedPort>();
            var outLoadByOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var inLoadByOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pairs = new List<(OwnedPort Src, OwnedPort Dst)>();

            // Fase 1: pareamento 1-para-1 priorizando ativar TODAS as máquinas distintas (evita sobrecarregar a máquina #1)
            var distinctProducers = candidateOutputs.Select(o => o.OwnerId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var distinctConsumers = candidateInputs.Select(i => i.OwnerId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int requiredRrArity = !isRawFlow && !isTargetFlow && distinctProducers.Count >= 2 && distinctConsumers.Count > distinctProducers.Count
                ? RoundRobinFanoutGuide.DetectRequiredRoundRobinArity(catalog.TransportPieces.Values, channelId)
                : 0;
            var powerGroups = requiredRrArity >= 2
                ? RoundRobinFanoutGuide.PartitionConsumersIntoPowerOfArityGroups(distinctProducers.Count, distinctConsumers.Count, requiredRrArity)
                : null;

            bool useGroupedDropColumns = powerGroups is null
                && layout?.Ruleset.SupportsFreefall == true
                && !isRawFlow && !isTargetFlow
                && desiredOutputs > desiredInputs
                && distinctConsumers.Count >= 2;

            if (powerGroups is not null)
            {
                // Particiona consumidores entre múltiplos produtores em tamanhos que sejam potências exatas da
                // aridade RoundRobin (ex.: 11 em 4 produtores → 4+4+2+1; 11 em 3 → 8+2+1), garantindo árvores
                // balanceadas válidas para cada produtor.
                var outsByProd = candidateOutputs.ToLookup(o => o.OwnerId, StringComparer.OrdinalIgnoreCase);
                var insByCons = candidateInputs.ToLookup(i => i.OwnerId, StringComparer.OrdinalIgnoreCase);

                double spanX = distinctConsumers.Max(cid => insByCons[cid].Average(p => p.Port.WorldCell.X))
                    - distinctConsumers.Min(cid => insByCons[cid].Average(p => p.Port.WorldCell.X));
                double spanZ = distinctConsumers.Max(cid => insByCons[cid].Average(p => p.Port.WorldCell.Z))
                    - distinctConsumers.Min(cid => insByCons[cid].Average(p => p.Port.WorldCell.Z));
                bool splitByZ = spanZ >= spanX;

                var orderedProds = distinctProducers
                    .OrderBy(pid => splitByZ ? outsByProd[pid].Average(p => p.Port.WorldCell.Z) : outsByProd[pid].Average(p => p.Port.WorldCell.X))
                    .ThenBy(pid => splitByZ ? outsByProd[pid].Average(p => p.Port.WorldCell.X) : outsByProd[pid].Average(p => p.Port.WorldCell.Z))
                    .ToList();
                var orderedCons = distinctConsumers
                    .OrderBy(cid => splitByZ ? insByCons[cid].Average(p => p.Port.WorldCell.Z) : insByCons[cid].Average(p => p.Port.WorldCell.X))
                    .ThenBy(cid => splitByZ ? insByCons[cid].Average(p => p.Port.WorldCell.X) : insByCons[cid].Average(p => p.Port.WorldCell.Z))
                    .ToList();

                int consCursor = 0;
                for (int pi = 0; pi < orderedProds.Count && consCursor < orderedCons.Count; pi++)
                {
                    var pPorts = outsByProd[orderedProds[pi]].ToList();
                    int take = System.Math.Min(powerGroups[pi], orderedCons.Count - consCursor);
                    for (int k = 0; k < take; k++)
                    {
                        var cPorts = insByCons[orderedCons[consCursor++]].ToList();
                        if (!TryFindBalancedClosestPair(pPorts, cPorts, layout, sourcePriorities,
                            outLoadByOwner, inLoadByOwner, preferUnusedOwners: false, out int bi, out int bj, out var resolvedSrc))
                            continue;
                        var src = new OwnedPort(resolvedSrc, pPorts[bi].OwnerId);
                        var dst = cPorts[bj];
                        pairs.Add((src, dst));
                        outLoadByOwner[src.OwnerId] = outLoadByOwner.GetValueOrDefault(src.OwnerId) + 1;
                        inLoadByOwner[dst.OwnerId] = inLoadByOwner.GetValueOrDefault(dst.OwnerId) + 1;
                    }
                }
            }
            else if (useGroupedDropColumns)
            {
                var portsByConsumer = candidateInputs.ToLookup(i => i.OwnerId, StringComparer.OrdinalIgnoreCase);
                double spanX = distinctConsumers.Max(cid => portsByConsumer[cid].Average(p => p.Port.WorldCell.X))
                    - distinctConsumers.Min(cid => portsByConsumer[cid].Average(p => p.Port.WorldCell.X));
                double spanZ = distinctConsumers.Max(cid => portsByConsumer[cid].Average(p => p.Port.WorldCell.Z))
                    - distinctConsumers.Min(cid => portsByConsumer[cid].Average(p => p.Port.WorldCell.Z));
                bool splitByZ = spanZ >= spanX;

                var columns = GroupIntoAdjacentBays(candidateOutputs)
                    .OrderBy(col => splitByZ ? col.Average(o => o.Port.ExternalNeighborCell.Z) : col.Average(o => o.Port.ExternalNeighborCell.X))
                    .ThenBy(col => splitByZ ? col.Average(o => o.Port.ExternalNeighborCell.X) : col.Average(o => o.Port.ExternalNeighborCell.Z))
                    .ToList();

                var orderedConsumers = distinctConsumers
                    .OrderBy(cid => splitByZ ? portsByConsumer[cid].Average(p => p.Port.WorldCell.Z) : portsByConsumer[cid].Average(p => p.Port.WorldCell.X))
                    .ThenBy(cid => splitByZ ? portsByConsumer[cid].Average(p => p.Port.WorldCell.X) : portsByConsumer[cid].Average(p => p.Port.WorldCell.Z))
                    .ToList();

                double ratePerOutput = desiredOutputs > 0 ? volumeRate / desiredOutputs : volumeRate;
                int maxSafePerConsumer = double.IsFinite(lineCap) && ratePerOutput > 1e-9
                    ? System.Math.Max(1, (int)System.Math.Floor(lineCap / ratePerOutput + 1e-6))
                    : int.MaxValue;

                int remainingOutputsTotal = columns.Sum(c => c.Count);
                int consumerIdx = 0;

                foreach (var col in columns)
                {
                    while (consumerIdx < orderedConsumers.Count - 1)
                    {
                        int remConsumers = orderedConsumers.Count - consumerIdx;
                        int curLoad = inLoadByOwner.GetValueOrDefault(orderedConsumers[consumerIdx]);
                        int dynTarget = (int)System.Math.Ceiling((double)(remainingOutputsTotal + curLoad) / remConsumers);
                        int remAfterAdvance = remainingOutputsTotal;
                        int maxOthersCapacity = (remConsumers - 1) * maxSafePerConsumer;

                        bool exceedsCap = curLoad + col.Count > maxSafePerConsumer;
                        bool exceedsBalancedTarget = curLoad > 0 && curLoad + col.Count > dynTarget && remAfterAdvance <= maxOthersCapacity;
                        if (exceedsCap || exceedsBalancedTarget)
                            consumerIdx++;
                        else
                            break;
                    }

                    var targetId = orderedConsumers[consumerIdx];
                    int loadNow = inLoadByOwner.GetValueOrDefault(targetId);
                    if (loadNow + col.Count > maxSafePerConsumer && maxSafePerConsumer < int.MaxValue)
                    {
                        int take = System.Math.Max(0, maxSafePerConsumer - loadNow);
                        if (take > 0)
                            AssignColumnToConsumer(col.Take(take).ToList(), portsByConsumer[targetId].ToList());
                        var overflow = col.Skip(take).ToList();
                        if (overflow.Count > 0)
                        {
                            var fallbackId = orderedConsumers
                                .OrderBy(cid => inLoadByOwner.GetValueOrDefault(cid))
                                .First();
                            AssignColumnToConsumer(overflow, portsByConsumer[fallbackId].ToList());
                        }
                    }
                    else
                    {
                        AssignColumnToConsumer(col, portsByConsumer[targetId].ToList());
                    }

                    remainingOutputsTotal -= col.Count;
                }

                void AssignColumnToConsumer(List<OwnedPort> col, List<OwnedPort> cPorts)
                {
                    foreach (var src in col)
                    {
                        if (pairs.Count >= desiredOutputs) break;
                        var bestDst = cPorts
                            .Where(p => src.Port.Definition.CanConnectTo(p.Port.Definition) && IsPortExternallyNavigable(p.Port, layout))
                            .OrderBy(p => src.Port.ExternalNeighborCell.ManhattanDistanceTo(p.Port.ExternalNeighborCell))
                            .FirstOrDefault();
                        if (bestDst.Port.Definition is null) continue;
                        pairs.Add((src, bestDst));
                        outLoadByOwner[src.OwnerId] = outLoadByOwner.GetValueOrDefault(src.OwnerId) + 1;
                        inLoadByOwner[bestDst.OwnerId] = inLoadByOwner.GetValueOrDefault(bestDst.OwnerId) + 1;
                    }
                }
            }
            else
            {
                int directTarget = System.Math.Min(desiredOutputs, desiredInputs);
                while (pairs.Count < directTarget && remainingOuts.Count > 0 && remainingIns.Count > 0)
                {
                    if (!TryFindBalancedClosestPair(remainingOuts, remainingIns, layout, sourcePriorities,
                        outLoadByOwner, inLoadByOwner, preferUnusedOwners: true, out int bi, out int bj, out var resolvedSrc))
                        break;

                    var src = new OwnedPort(resolvedSrc, remainingOuts[bi].OwnerId);
                    var dst = remainingIns[bj];
                    pairs.Add((src, dst));
                    usedOutsInFlow.Add(src);
                    usedInsInFlow.Add(dst);
                    outLoadByOwner[src.OwnerId] = outLoadByOwner.GetValueOrDefault(src.OwnerId) + 1;
                    inLoadByOwner[dst.OwnerId] = inLoadByOwner.GetValueOrDefault(dst.OwnerId) + 1;
                    remainingOuts.RemoveAt(bi);
                    remainingIns.RemoveAt(bj);
                }

                while (pairs.Count < desiredInputs && remainingIns.Count > 0 && usedOutsInFlow.Count > 0)
                {
                    int minOutLoad = usedOutsInFlow.Min(o => outLoadByOwner.GetValueOrDefault(o.OwnerId));
                    var balancedOuts = usedOutsInFlow.Where(o => outLoadByOwner.GetValueOrDefault(o.OwnerId) == minOutLoad).ToList();
                    // Em fluxos máquina→máquina com múltiplas consumidoras, exige cobrir consumidoras ainda sem
                    // entrada antes de duplicar entradas na mesma máquina (evita mascarar máquina isolada sem suprimento).
                    var poolIns = !isTargetFlow && distinctConsumers.Count > 1 &&
                        inLoadByOwner.Count < System.Math.Min(distinctConsumers.Count, neededInputs)
                        ? remainingIns.Where(i => inLoadByOwner.GetValueOrDefault(i.OwnerId) == 0).ToList()
                        : remainingIns;
                    if (poolIns.Count == 0) break;
                    if (!TryFindBalancedClosestPair(balancedOuts, poolIns, layout, sourcePriorities,
                        outLoadByOwner, inLoadByOwner, preferUnusedOwners: true, out int bi, out int bj, out var resolvedSrc))
                        break;

                    var src = new OwnedPort(resolvedSrc, balancedOuts[bi].OwnerId);
                    var dst = poolIns[bj];
                    pairs.Add((src, dst));
                    usedInsInFlow.Add(dst);
                    outLoadByOwner[src.OwnerId] = outLoadByOwner.GetValueOrDefault(src.OwnerId) + 1;
                    inLoadByOwner[dst.OwnerId] = inLoadByOwner.GetValueOrDefault(dst.OwnerId) + 1;
                    remainingIns.Remove(dst);
                }

                var activeConsumerIds = usedInsInFlow.Select(i => i.OwnerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var activeConsumerPorts = candidateInputs.Where(i => activeConsumerIds.Contains(i.OwnerId)).ToList();
                while (pairs.Count < desiredOutputs && remainingOuts.Count > 0 && activeConsumerPorts.Count > 0)
                {
                    int minInLoad = activeConsumerIds.Min(id => inLoadByOwner.GetValueOrDefault(id));
                    var balancedIns = activeConsumerPorts.Where(i => inLoadByOwner.GetValueOrDefault(i.OwnerId) == minInLoad).ToList();

                    if (!TryFindBalancedClosestPair(remainingOuts, balancedIns, layout, sourcePriorities,
                        outLoadByOwner, inLoadByOwner, preferUnusedOwners: false, out int bi, out int bj, out var resolvedSrc))
                        break;

                    var src = new OwnedPort(resolvedSrc, remainingOuts[bi].OwnerId);
                    var dst = balancedIns[bj];
                    pairs.Add((src, dst));
                    usedOutsInFlow.Add(src);
                    outLoadByOwner[src.OwnerId] = outLoadByOwner.GetValueOrDefault(src.OwnerId) + 1;
                    inLoadByOwner[dst.OwnerId] = inLoadByOwner.GetValueOrDefault(dst.OwnerId) + 1;
                    remainingOuts.RemoveAt(bi);
                }
            }

            if (!isTargetFlow && !isRawFlow)
            {
                int reqDistinctCons = System.Math.Min(distinctConsumers.Count, neededInputs);
                var pairedCons = pairs.Select(p => p.Dst.OwnerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (pairedCons.Count < reqDistinctCons)
                {
                    var missing = distinctConsumers.Where(id => !pairedCons.Contains(id)).Take(3).ToArray();
                    OptimizationRunContext.Log($"PAIR_FAIL_CONSUMER item={flow.ItemId} {flow.SourceId}->{flow.TargetId} buf={position?.BufferId ?? "-"} covered={pairedCons.Count}/{reqDistinctCons} missing=[{string.Join(",", missing)}]");
                    notes.Add($"Fluxo '{flow.ItemId}' ({flow.SourceId} -> {flow.TargetId}) sem entrada alcançável em [{string.Join(", ", missing)}].");
                    continue;
                }
            }

            if (pairs.Count == 0)
            {
                int navOuts = candidateOutputs.Count(o => (sourcePriorities.GetValueOrDefault(o.Port) ?? [o.Port]).Any(sp => IsPortExternallyNavigable(sp, layout)));
                int navIns  = candidateInputs.Count(i => IsPortExternallyNavigable(i.Port, layout));
                string DescribeCell(GridCoord3D cell)
                {
                    if (layout is null) return "noLayout";
                    if (!layout.Space.Contains(cell)) return "OUT_OF_BOUNDS";
                    if (layout.Space.IsCellOccupiedByAnchor(cell))
                        return "ANCHOR:" + string.Join(",", layout.Space.FixedAnchors.Where(a => a.Bounds.Contains(cell)).Select(a => $"{a.InstanceId}@{a.Bounds.Min}..{a.Bounds.MaxExclusive}"));
                    var pls = layout.GetPlaceableIdsAt(cell);
                    if (pls.Count > 0)
                        return "PLACEABLE:" + string.Join(",", pls.Select(id => layout.Placeables.TryGetValue(id, out var pl) ? $"{id}@{pl.Bounds.Min}..{pl.Bounds.MaxExclusive}" : id));
                    return "FREE";
                }
                var outDetails = candidateOutputs.Take(2).Select(o =>
                {
                    var allP = sourcePriorities.GetValueOrDefault(o.Port) ?? [o.Port];
                    return $"{o.OwnerId}[{string.Join(";", allP.Select(sp => $"{sp.Definition.Id}@{sp.WorldCell}({sp.WorldFace})->ext{sp.ExternalNeighborCell}={DescribeCell(sp.ExternalNeighborCell)}"))}]";
                });
                OptimizationRunContext.Log($"PAIR_FAIL item={flow.ItemId} {flow.SourceId}->{flow.TargetId} buf={position?.BufferId ?? "-"} outs={candidateOutputs.Count}(nav={navOuts}) ins={candidateInputs.Count}(nav={navIns}) details=[{string.Join(" | ", outDetails)}]");
                notes.Add($"Fluxo '{flow.ItemId}' ({flow.SourceId} -> {flow.TargetId}) sem par de portas utilizável.");
                continue;
            }

            double ratePerNet = volumeRate / pairs.Count;

            var inputsByOwner = candidateInputs.ToLookup(op => op.OwnerId, op => op.Port, StringComparer.OrdinalIgnoreCase);

            foreach (var (srcOwned, dstOwned) in pairs)
            {
                var src = srcOwned.Port;
                var dst = dstOwned.Port;
                assignedOutputItem[(src.WorldCell, src.WorldFace, src.Definition.Id)] = flow.ItemId;
                assignedInputItem[(dst.WorldCell, dst.WorldFace, dst.Definition.Id)] = flow.ItemId;

                var ownerTargets = inputsByOwner[dstOwned.OwnerId].ToArray();
                IReadOnlyList<WorldPort>? targetOptions = ownerTargets.Length > 1 ? ownerTargets : null;

                nets.Add(new RouteNetRequest(
                    NetId: $"net-{netCounter++}-{flow.ItemId}",
                    ItemId: flow.ItemId,
                    Channel: channel,
                    RequiredRatePerSecond: ratePerNet,
                    SourcePort: src,
                    TargetPort: dst,
                    CustomChannelId: itemDef?.CustomChannelId,
                    ItemTags: itemTags,
                    Package: package,
                    SourcePortOptions: sourcePriorities.GetValueOrDefault(src),
                    TargetPortOptions: targetOptions,
                    PreferPackedDelivery: catalog.Recipes.GetValueOrDefault(flow.TargetId)?.PreserveStacks == true));
            }
        }

        return (nets, notes);
    }

    private static IEnumerable<(ItemFlowRequirement Flow, RecipePosition? Position)> ExpandPositionFlows(
        IEnumerable<ItemFlowRequirement> flows, FactoryCatalog catalog)
    {
        foreach (var flow in flows)
        {
            var tags = catalog.Items.GetValueOrDefault(flow.ItemId)?.Tags ?? TagSet.Empty;
            var positions = catalog.Recipes.GetValueOrDefault(flow.TargetId)?.InputPositions
                .Where(position => TagSet.MatchesReference(flow.ItemId, tags, position.ItemId)).ToArray();
            if (positions is not { Length: > 0 })
            {
                yield return (flow, null);
                continue;
            }

            double total = positions.Sum(position => (double)position.Quantity);
            foreach (var position in positions)
                yield return (flow with { RatePerSecond = flow.RatePerSecond * position.Quantity / total }, position);
        }
    }

    private static List<OwnedPort> CollectMachinePorts(
        IReadOnlyList<MachineInstance> machines,
        PortDirection wantedDirection,
        string channelId,
        string itemId,
        TagSet itemTags,
        Dictionary<(GridCoord3D, Direction3D, string), string> assignedMap,
        string? outputPortId = null,
        string? bufferId = null,
        Dictionary<WorldPort, IReadOnlyList<WorldPort>>? sourcePriorities = null,
        FactoryLayout? layout = null)
    {
        var result = new List<OwnedPort>();
        foreach (var machine in machines)
        {
            var ports = machine.GetExternalPorts().Where(port =>
            {
                if (!port.Definition.AllowsItem(wantedDirection, channelId, itemId, itemTags)) return false;
                if (wantedDirection == PortDirection.Output) return outputPortId is null || port.Definition.Id == outputPortId;
                var path = machine.Definition.InputPaths.GetValueOrDefault(port.Definition.Id);
                return !machine.Definition.IsBypassInput(port.Definition.Id) && path?.BufferId == bufferId;
            }).ToArray();

            if (sourcePriorities is not null && outputPortId is null && machine.Definition.OutputPriority.Count > 0 &&
                machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible)
            {
                var ordered = TransportTopology.OrderMachineOutputs(layout, machine, ports)
                    .Where(port => port.Definition.AcceptsMultipleItems ||
                        !assignedMap.TryGetValue(port.Key, out var existing) ||
                        string.Equals(existing, itemId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (ordered.Length > 0)
                {
                    foreach (var op in ordered) sourcePriorities[op] = ordered;
                    result.Add(new OwnedPort(ordered[0], machine.InstanceId));
                    continue;
                }
            }

            result.AddRange(ports.Where(port => port.Definition.AcceptsMultipleItems ||
                !assignedMap.TryGetValue(port.Key, out var existing) ||
                string.Equals(existing, itemId, StringComparison.OrdinalIgnoreCase))
                .Select(port => new OwnedPort(port, machine.InstanceId)));
        }
        return result;
    }

    private static List<OwnedPort> CollectAnchorPorts(
        IReadOnlyList<FixedAnchor> anchors,
        PortDirection wantedDirection,
        string channelId,
        string itemId,
        TagSet itemTags,
        Dictionary<(GridCoord3D, Direction3D, string), string> assignedMap)
    {
        return anchors
            .SelectMany(a => a.GetExternalPorts().Select(p => new OwnedPort(p, a.InstanceId)))
            .Where(op => op.Port.Definition.AllowsItem(wantedDirection, channelId, itemId, itemTags)
                && (op.Port.Definition.AcceptsMultipleItems || !assignedMap.TryGetValue(op.Port.Key, out var existing)
                    || string.Equals(existing, itemId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static bool IsPortExternallyNavigable(WorldPort port, FactoryLayout? layout)
    {
        if (layout is null) return true;
        var cell = port.ExternalNeighborCell;
        if (!layout.Space.Contains(cell)) return false;
        if (!layout.Ruleset.Is3D && cell.Y != 0) return false;
        if (layout.Space.IsCellOccupiedByAnchor(cell)) return false;
        return !layout.IsCellOccupiedByPlaceable(cell) || (layout.Physics.AllowDirectCoupling &&
            TransportTopology.MachinePassages(layout).Any(passage =>
                port.IsDirectlyConnectedTo(passage.Input) || passage.Output.IsDirectlyConnectedTo(port)));
    }

    private static bool TryFindBalancedClosestPair(
        List<OwnedPort> outs,
        List<OwnedPort> ins,
        FactoryLayout? layout,
        IReadOnlyDictionary<WorldPort, IReadOnlyList<WorldPort>> sourcePriorities,
        Dictionary<string, int> outLoadByOwner,
        Dictionary<string, int> inLoadByOwner,
        bool preferUnusedOwners,
        out int bestI,
        out int bestJ,
        out WorldPort bestSource)
    {
        bestI = -1;
        bestJ = -1;
        bestSource = default;
        int bestPriorityRank = int.MaxValue;
        int bestDist = int.MaxValue;

        for (int i = 0; i < outs.Count; i++)
        {
            int outUsed = outLoadByOwner.GetValueOrDefault(outs[i].OwnerId) > 0 ? 1 : 0;
            var srcList = sourcePriorities.GetValueOrDefault(outs[i].Port) ?? [outs[i].Port];
            for (int si = 0; si < srcList.Count; si++)
            {
                var source = srcList[si];
                bool srcNav = IsPortExternallyNavigable(source, layout);
                for (int j = 0; j < ins.Count; j++)
                {
                    if (!source.Definition.CanConnectTo(ins[j].Port.Definition)) continue;

                    bool direct = source.IsDirectlyConnectedTo(ins[j].Port);
                    if (direct && layout?.Physics.AllowDirectCoupling == false) continue;
                    if (!direct && (!srcNav || !IsPortExternallyNavigable(ins[j].Port, layout)))
                        continue;

                    int inUsed = inLoadByOwner.GetValueOrDefault(ins[j].OwnerId) > 0 ? 1 : 0;
                    int rank = preferUnusedOwners ? (outUsed + inUsed) : 0;
                    int climbPenalty = (!direct && ins[j].Port.ExternalNeighborCell.Y > source.WorldCell.Y) ? 500 : 0;
                    int dist = direct
                        ? si * 2
                        : source.ExternalNeighborCell.ManhattanDistanceTo(ins[j].Port.ExternalNeighborCell) + 1 + climbPenalty + si * 2;

                    if (rank < bestPriorityRank || (rank == bestPriorityRank && dist < bestDist))
                    {
                        bestPriorityRank = rank;
                        bestDist = dist;
                        bestI = i;
                        bestJ = j;
                        bestSource = source;
                    }
                }
            }
        }
        return bestI >= 0;
    }
    private static List<List<OwnedPort>> GroupIntoAdjacentBays(List<OwnedPort> outputs)
    {
        var byXZ = outputs
            .GroupBy(o => (o.Port.ExternalNeighborCell.X, o.Port.ExternalNeighborCell.Z))
            .ToDictionary(g => g.Key, g => g.ToList());

        var visited = new HashSet<(int X, int Z)>();
        var bays = new List<List<OwnedPort>>();

        foreach (var startKey in byXZ.Keys.OrderBy(k => k.X).ThenBy(k => k.Z))
        {
            if (!visited.Add(startKey)) continue;

            var bay = new List<OwnedPort>();
            var queue = new Queue<(int X, int Z)>();
            queue.Enqueue(startKey);

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                bay.AddRange(byXZ[cur]);

                (int X, int Z)[] neighbors =
                [
                    (cur.X + 1, cur.Z), (cur.X - 1, cur.Z),
                    (cur.X, cur.Z + 1), (cur.X, cur.Z - 1)
                ];

                foreach (var nb in neighbors)
                {
                    if (byXZ.ContainsKey(nb) && visited.Add(nb))
                        queue.Enqueue(nb);
                }
            }

            // Ordena por Y para que qualquer eventual fatiamento separe andares em vez de lados opostos do mesmo corredor
            bay.Sort((a, b) =>
            {
                int cmpY = a.Port.WorldCell.Y.CompareTo(b.Port.WorldCell.Y);
                if (cmpY != 0) return cmpY;
                int cmpX = a.Port.ExternalNeighborCell.X.CompareTo(b.Port.ExternalNeighborCell.X);
                return cmpX != 0 ? cmpX : a.Port.ExternalNeighborCell.Z.CompareTo(b.Port.ExternalNeighborCell.Z);
            });

            bays.Add(bay);
        }

        return bays;
    }

    /// <summary>
    /// Constrói deterministicamente um tronco guiado de barramento duplo com peças registradas do catálogo,
    /// respeitando a ordem de prioridade das saídas (PreferLeftOutput / PreferRightOutput) e o empilhamento real.
    /// </summary>
    internal static TransportRoute? TryBuildGuidedBusTrunk(
        FactoryLayout layout,
        FactoryCatalog catalog,
        IReadOnlyList<TransportPieceDef> registered,
        SidePickupTrunkSpec spec,
        RouteNetRequest sampleNet,
        double requiredRate,
        HashSet<GridCoord3D> lockedCells,
        string? uniqueTrunkId = null)
    {
        var channelPieces = registered
            .Where(p => p.ChannelId == sampleNet.EffectiveChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 && p.Connections is { Outputs.Count: > 0 })
            .ToArray();
        var flatByLen = channelPieces
            .Where(p => p.IsFlatHorizontal && (spec.CompactCorridor is null ||
                p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1 == 2))
            .GroupBy(p => p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.RoutingCost).First());
        if (!flatByLen.TryGetValue(1, out var belt1))
        {
            OptimizationRunContext.Log($"SIDE_PICKUP_BUS no belt1 for item={sampleNet.ItemId}");
            return null;
        }
        flatByLen.TryGetValue(3, out var belt3);

        var descRamp = channelPieces
            .Where(p => !p.IsFlatHorizontal && p.BeltInputs.Count > 0 &&
                        p.Connections!.Outputs.All(o => !o.Face.IsVertical() && o.Cell.Y == 0))
            .OrderBy(p => p.SweptLocalCells.Count)
            .FirstOrDefault();

        var stackPacer = registered
            .Where(p => p.ChannelId == sampleNet.EffectiveChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize > 1 && p.Connections is { Outputs.Count: > 0 })
            .OrderBy(p => p.SweptLocalCells.Count)
            .ThenBy(p => p.RoutingCost)
            .FirstOrDefault();
        int stackLen = stackPacer is null ? 0
            : stackPacer.SweptLocalCells.Max(c => c.X) - stackPacer.SweptLocalCells.Min(c => c.X) + 1;
        int stackW = stackPacer is null ? 0
            : stackPacer.SweptLocalCells.Max(c => c.Z) - stackPacer.SweptLocalCells.Min(c => c.Z) + 1;
        int stackH = stackPacer is null ? 0
            : stackPacer.SweptLocalCells.Max(c => c.Y) - stackPacer.SweptLocalCells.Min(c => c.Y) + 1;

        int unitsPerVolume = sampleNet.SourceUnitsPerVolume;
        var package = sampleNet.Package;
        double volumeRate = package is not null && catalog.Items.GetValueOrDefault(sampleNet.ItemId)?.Package is null
            ? requiredRate
            : requiredRate;
        var cells = new List<TransportCell>();
        var usedCells = new HashSet<GridCoord3D>();
        double totalCost = 0.0;

        bool IsCellFree(GridCoord3D cell) =>
            layout.Space.Contains(cell) &&
            !layout.IsCellOccupiedByPlaceable(cell) &&
            !layout.Space.IsCellOccupiedByAnchor(cell) &&
            !lockedCells.Contains(cell) &&
            !usedCells.Contains(cell);

        bool TryFindOriginForBox(TransportPieceDef piece, Direction3D heading, BoundingBox3D targetBox, out GridCoord3D origin)
        {
            origin = default;
            var minLocal = new GridCoord3D(
                piece.SweptLocalCells.Min(c => c.X),
                piece.SweptLocalCells.Min(c => c.Y),
                piece.SweptLocalCells.Min(c => c.Z));
            var sampleWorld = piece.ProjectSweptCells(GridCoord3D.Zero, heading);
            var minSample = new GridCoord3D(
                sampleWorld.Min(c => c.X),
                sampleWorld.Min(c => c.Y),
                sampleWorld.Min(c => c.Z));
            var sizeSample = new GridCoord3D(
                sampleWorld.Max(c => c.X) - minSample.X + 1,
                sampleWorld.Max(c => c.Y) - minSample.Y + 1,
                sampleWorld.Max(c => c.Z) - minSample.Z + 1);
            if (sizeSample != targetBox.Size) return false;
            origin = targetBox.Min - minSample;
            var swept = piece.ProjectSweptCells(origin, heading);
            return swept.All(c => targetBox.Contains(c) && IsCellFree(c));
        }

        bool AppendPiece(TransportPieceDef piece, Direction3D heading, BoundingBox3D box,
            GridCoord3D entryCell, Direction3D entryDir, out WorldPort exitPort)
        {
            exitPort = default;
            if (!TryFindOriginForBox(piece, heading, box, out var origin))
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS blocked piece={piece.Id} h={heading} box={box}");
                return false;
            }
            if (!piece.AcceptsInputAt(origin, heading, entryCell, entryDir.Opposite(), requireBelt: false))
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS bad entry piece={piece.Id} h={heading} origin={origin} entry={entryCell} dir={entryDir}");
                return false;
            }
            var ordered = TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray();
            int outIdx = ordered[0];
            var outDef = piece.Connections!.Outputs[outIdx];
            var outWorldCell = origin + TransportPieceDef.OrientOffset(outDef.Cell, heading);
            var outWorldFace = TransportPieceDef.OrientFace(outDef.Face, heading);
            var swept = piece.ProjectSweptCells(origin, heading);
            // O empilhador limita os volumes que libera. A etapa já representa a pilha que sai dele.
            unitsPerVolume = System.Math.Max(unitsPerVolume, piece.StackSize);
            foreach (var c in swept.OrderBy(c => c == outWorldCell))
            {
                cells.Add(new TransportCell(c, entryDir, outWorldFace, piece.Channel, piece.SegmentKind,
                    piece.Id, piece.CustomChannelId, origin, piece.ObjectCount, heading, outIdx,
                    entryCell, entryDir, UnitsPerVolume: unitsPerVolume));
                usedCells.Add(c);
            }
            totalCost += piece.RoutingCost;
            exitPort = new WorldPort(new PortDef("out", outDef.Cell, outDef.Face, PortDirection.Output, piece.Channel,
                customChannelId: piece.CustomChannelId), outWorldCell, outWorldFace);
            return true;
        }

        bool AppendFreefall(GridCoord3D startAir, int endY, Direction3D incomingDir)
        {
            for (int y = startAir.Y; y >= endY; y--)
            {
                var air = new GridCoord3D(startAir.X, y, startAir.Z);
                if (!IsCellFree(air))
                {
                    OptimizationRunContext.Log($"SIDE_PICKUP_BUS blocked drop air={air}");
                    return false;
                }
                cells.Add(new TransportCell(air, y == startAir.Y ? incomingDir : Direction3D.Down, Direction3D.Down, sampleNet.Channel,
                    TransportSegmentKind.FreefallDrop, PieceId: null, CustomChannelId: sampleNet.CustomChannelId,
                    UnitsPerVolume: unitsPerVolume));
                usedCells.Add(air);
            }
            totalCost += (startAir.Y - endY + 1) * 0.5;
            return true;
        }

        bool AppendFlatRun(int startCoord, int endCoord, bool alongX, int fixedOther, int y,
            Direction3D heading, GridCoord3D firstEntryCell, Direction3D firstEntryDir,
            out WorldPort lastExit, bool forceFirstLen1 = false)
        {
            lastExit = default;
            int dir = endCoord >= startCoord ? 1 : -1;
            int cur = startCoord;
            int remaining = System.Math.Abs(endCoord - startCoord) + 1;
            var entryCell = firstEntryCell;
            var entryDir = firstEntryDir;
            bool first = true;
            while (remaining > 0)
            {
                bool use3 = !forceFirstLen1 && belt3 is not null && remaining >= 3;
                if (first && forceFirstLen1) first = false;
                else first = false;
                var piece = use3 ? belt3! : belt1;
                int len = use3 ? 3 : 1;
                int minC = dir > 0 ? cur : cur - len + 1;
                var box = alongX
                    ? new BoundingBox3D(new GridCoord3D(minC, y, fixedOther), new GridCoord3D(len, 1, 2))
                    : new BoundingBox3D(new GridCoord3D(fixedOther, y, minC), new GridCoord3D(2, 1, len));
                if (!AppendPiece(piece, heading, box, entryCell, entryDir, out lastExit))
                    return false;
                remaining -= len;
                cur += dir * len;
                entryCell = lastExit.ExternalNeighborCell;
                entryDir = lastExit.WorldFace;
                forceFirstLen1 = false;
            }
            return true;
        }

        // Seleciona a saída prioritária do produtor.
        var prodOutputs = TransportTopology.OrderMachineOutputs(layout, spec.Producer, spec.Producer.GetExternalPorts())
            .Where(p => p.Definition.Direction != PortDirection.Input && p.Definition.ChannelId == sampleNet.EffectiveChannelId)
            .ToArray();
        if (prodOutputs.Length == 0)
        {
            OptimizationRunContext.Log($"SIDE_PICKUP_BUS no prodOutputs for {spec.Producer.InstanceId}");
            return null;
        }
        var sourcePort = prodOutputs[0];
        int spineWidth = spec.SpineZMax - spec.SpineZMin + 1;
        if (spineWidth != 2)
        {
            OptimizationRunContext.Log($"SIDE_PICKUP_BUS invalid spineWidth={spineWidth} for item={spec.ItemId}");
            return null;
        }

        bool exitNorth = spec.ProducerExitHeading == Direction3D.North;
        bool spineEast = spec.SpineHeading == Direction3D.East;
        string trunkNetId = uniqueTrunkId ?? $"trunk-{sampleNet.NetId}";

        bool AppendSpine(GridCoord3D entry, Direction3D incoming, out WorldPort lastExit)
        {
            if (spec.CompactCorridor is not { } corridor)
                return AppendFlatRun(spec.SpineStartX, spec.SpineEndX, alongX: true, fixedOther: spec.SpineZMin, y: spec.SpineY,
                    heading: spec.SpineHeading, firstEntryCell: entry, firstEntryDir: incoming, out lastExit, forceFirstLen1: true);

            lastExit = default;
            int x = spec.SpineStartX;
            int north = corridor.NorthZ;
            WorldPort exit = default;
            bool Run(int start, int end, int cross, Direction3D heading)
            {
                if (!AppendFlatRun(start, end, heading is Direction3D.East or Direction3D.West, cross,
                    spec.SpineY, heading, entry, incoming, out exit))
                    return false;
                entry = exit.ExternalNeighborCell;
                incoming = exit.WorldFace;
                return true;
            }

            if (spec.TailOnNorthRow)
            {
                // A esteira superior troca de margem entre posições de receita.
                // A curva fica entre as retiradas e mantém os relés dentro do corredor.
                int z = corridor.UpperStartZ;
                for (int column = corridor.Columns - 1; column >= 0; column--)
                {
                    int bend = corridor.WestX + column * corridor.Pitch + 2;
                    bool south = column % 2 == 0;
                    if (x < bend + 2 || !Run(x, bend + 2, z, Direction3D.West) ||
                        !Run(south ? north : north + corridor.Depth - 1, north + 2, bend,
                            south ? Direction3D.South : Direction3D.North))
                        return false;
                    x = bend + 1;
                    z = south ? north + corridor.Depth - 2 : north;
                }
                if (!Run(corridor.WestX + 2, corridor.WestX + 2, z, Direction3D.West) ||
                    !Run(north + corridor.Depth - 1, north, corridor.WestX, Direction3D.North))
                    return false;
            }
            else
            {
                // O tronco inferior muda só uma célula: libera alternadamente a borda
                // de cada fileira para o Limit, conservando a continuação reta da pilha.
                for (int column = (corridor.Columns - 1) / 2 * 2; column >= 0; column -= 2)
                {
                    int start = corridor.WestX + column * corridor.Pitch;
                    int shiftSouth = start + corridor.Pitch + 3;
                    if (x > shiftSouth && !Run(x, shiftSouth + 1, north + 1, Direction3D.West))
                        return false;
                    int southStart = System.Math.Min(x, shiftSouth);
                    if (southStart < start + 4 || !Run(southStart, start + 4, north + 2, Direction3D.West) ||
                        !Run(north + 3, north + 3, start + 2, Direction3D.North))
                        return false;
                    x = start + 3;
                }
                if (!Run(corridor.WestX + 2, corridor.WestX + 2, north + 1, Direction3D.West) ||
                    !Run(north + 2, north + corridor.Depth - 1, corridor.WestX, Direction3D.South))
                    return false;
            }

            lastExit = exit;
            return true;
        }

        WorldPort spineEntryExit;
        bool TryAppendVerticalHead(int zStart, int zEnd, int outMinX, int y, WorldPort srcPort, out WorldPort vertExit)
        {
            int spanZ = System.Math.Abs(zEnd - zStart) + 1;
            var exitHeading = exitNorth ? Direction3D.North : Direction3D.South;
            if (spec.PreferStackPacer && stackPacer is not null && stackW == spineWidth && spanZ >= stackLen)
            {
                int boxMinZ = exitNorth ? zStart - stackLen + 1 : zStart;
                var pacerBox = new BoundingBox3D(new GridCoord3D(outMinX, y, boxMinZ),
                    new GridCoord3D(spineWidth, stackH, stackLen));
                if (!AppendPiece(stackPacer, exitHeading, pacerBox,
                        srcPort.ExternalNeighborCell, srcPort.WorldFace, out var pacerExit))
                {
                    vertExit = default;
                    return false;
                }
                if (spanZ == stackLen)
                {
                    if (pacerExit.WorldCell.Y > y)
                    {
                        var drop = pacerExit.ExternalNeighborCell;
                        if (!AppendFreefall(drop, y + 1, pacerExit.WorldFace))
                        {
                            vertExit = default;
                            return false;
                        }
                        vertExit = new WorldPort(new PortDef("out", GridCoord3D.Zero, Direction3D.Down, PortDirection.Output,
                            sampleNet.Channel, customChannelId: sampleNet.CustomChannelId),
                            new GridCoord3D(drop.X, y + 1, drop.Z), Direction3D.Down);
                        return true;
                    }
                    vertExit = pacerExit;
                    return true;
                }
                int nextZ = exitNorth ? zStart - stackLen : zStart + stackLen;
                if (pacerExit.WorldCell.Y > y)
                {
                    var drop = pacerExit.ExternalNeighborCell;
                    if (!AppendFreefall(drop, y + 1, pacerExit.WorldFace))
                    {
                        vertExit = default;
                        return false;
                    }
                    return AppendFlatRun(nextZ, zEnd, alongX: false, fixedOther: outMinX, y: y,
                        heading: exitHeading, firstEntryCell: new GridCoord3D(drop.X, y, drop.Z),
                        firstEntryDir: Direction3D.Down, out vertExit, forceFirstLen1: true);
                }
                return AppendFlatRun(nextZ, zEnd, alongX: false, fixedOther: outMinX, y: y,
                    heading: exitHeading, firstEntryCell: pacerExit.ExternalNeighborCell,
                    firstEntryDir: pacerExit.WorldFace, out vertExit, forceFirstLen1: true);
            }
            return AppendFlatRun(zStart, zEnd, alongX: false, fixedOther: outMinX, y: y,
                heading: exitHeading, firstEntryCell: srcPort.ExternalNeighborCell,
                firstEntryDir: srcPort.WorldFace, out vertExit);
        }

        if (spec.HighStageProducerDropStart is null)
        {
            // Tronco inferior (Item0): sai verticalmente até a espinha, curva em direção à coluna de queda, cai até SpineY.
            int vertStartZ = sourcePort.ExternalNeighborCell.Z;
            int vertEndZ = exitNorth ? spec.SpineZMax + 1 : spec.SpineZMin - 1;
            int outMinX = System.Math.Min(sourcePort.WorldCell.X, prodOutputs.Length > 1 ? prodOutputs[1].WorldCell.X : sourcePort.WorldCell.X);
            WorldPort turnExit;
            if (spec.OverflowConsumer is not null && spec.OverflowBeltX < outMinX && !exitNorth && vertEndZ - 2 >= vertStartZ)
            {
                if (!TryAppendVerticalHead(vertStartZ, vertEndZ - 2, outMinX, spec.UpperDropY, sourcePort, out var southExit))
                    return null;
                WorldPort shiftEntry = southExit;
                int shiftStartZ = vertEndZ - 1;
                if (southExit.ExternalNeighborCell.X > spec.OverflowBeltX + 1)
                {
                    if (!AppendFlatRun(southExit.ExternalNeighborCell.X, spec.OverflowBeltX + 2, alongX: true,
                            fixedOther: vertEndZ - 1, y: spec.UpperDropY, heading: Direction3D.West,
                            firstEntryCell: southExit.ExternalNeighborCell, firstEntryDir: southExit.WorldFace,
                            out var westJogExit, forceFirstLen1: true))
                        return null;
                    shiftEntry = westJogExit;
                    shiftStartZ = westJogExit.ExternalNeighborCell.Z;
                }
                if (!AppendFlatRun(shiftStartZ, vertEndZ, alongX: false, fixedOther: spec.OverflowBeltX, y: spec.UpperDropY,
                        heading: Direction3D.South, firstEntryCell: shiftEntry.ExternalNeighborCell,
                        firstEntryDir: shiftEntry.WorldFace, out var shiftSouthExit, forceFirstLen1: true))
                    return null;
                if (!AppendFlatRun(spec.OverflowBeltX, spec.UpperDropX - 1, alongX: true, fixedOther: spec.SpineZMin, y: spec.UpperDropY,
                        heading: Direction3D.East, firstEntryCell: shiftSouthExit.ExternalNeighborCell,
                        firstEntryDir: shiftSouthExit.WorldFace, out turnExit, forceFirstLen1: true))
                    return null;
            }
            else
            {
                if (!TryAppendVerticalHead(vertStartZ, vertEndZ, outMinX, spec.UpperDropY, sourcePort, out var vertExit))
                    return null;

                // Se a coluna de queda fica a Leste do produtor, desloca para Leste (ex.: Bus 1W/2/3);
                // se fica a Oeste, desloca para Oeste (ex.: Bus 1E).
                bool moveEastToDrop = spec.UpperDropX > outMinX + 1;
                int xStart = vertExit.ExternalNeighborCell.X;
                int xEnd = moveEastToDrop ? spec.UpperDropX - 1 : spec.UpperDropX + 1;
                var hDir = moveEastToDrop ? Direction3D.East : Direction3D.West;
                if (!AppendFlatRun(xStart, xEnd, alongX: true, fixedOther: spec.SpineZMin, y: spec.UpperDropY,
                        heading: hDir, firstEntryCell: vertExit.ExternalNeighborCell,
                        firstEntryDir: vertExit.WorldFace, out turnExit, forceFirstLen1: true))
                    return null;
            }

            var dropStart = turnExit.ExternalNeighborCell;
            if (!AppendFreefall(dropStart, spec.SpineY + 1, turnExit.WorldFace)) return null;

            if (!AppendSpine(new GridCoord3D(dropStart.X, spec.SpineY, dropStart.Z), Direction3D.Down, out spineEntryExit))
                return null;
        }
        else
        {
            // Tronco superior (Item1): sai em Y=final1Y, desloca horizontalmente até UpperDropX e cai para SpineY.
            int upperY = spec.HighStageProducerDropStart.Value.Y;
            int vertStartZ = sourcePort.ExternalNeighborCell.Z;
            if (spec.OverflowConsumer is not null && !exitNorth && !spineEast && upperY >= spec.UpperDropY + 2 &&
                spec.OverflowBeltX > spec.UpperDropX + 1 &&
                spec.PreferStackPacer && stackPacer is not null && stackW == spineWidth && stackH >= 2 &&
                vertStartZ < spec.SpineZMin && spec.SpineZMin - vertStartZ >= stackLen + 1)
            {
                int outMinX = System.Math.Min(sourcePort.WorldCell.X, prodOutputs.Length > 1 ? prodOutputs[1].WorldCell.X : sourcePort.WorldCell.X);
                var pacerBox = new BoundingBox3D(new GridCoord3D(outMinX, upperY, vertStartZ),
                    new GridCoord3D(spineWidth, stackH, stackLen));
                if (!AppendPiece(stackPacer, Direction3D.South, pacerBox,
                        sourcePort.ExternalNeighborCell, sourcePort.WorldFace, out var pacerExit))
                    return null;
                if (pacerExit.WorldCell.Y <= upperY) return null;
                int pacerY = pacerExit.WorldCell.Y;

                if (!AppendFlatRun(vertStartZ + stackLen, spec.SpineZMin - 1, alongX: false, fixedOther: outMinX, y: pacerY,
                        heading: Direction3D.South, firstEntryCell: pacerExit.ExternalNeighborCell,
                        firstEntryDir: pacerExit.WorldFace, out var southExit, forceFirstLen1: true))
                    return null;

                if (!AppendFlatRun(outMinX, spec.OverflowBeltX - 1, alongX: true, fixedOther: spec.SpineZMin, y: pacerY,
                        heading: Direction3D.East, firstEntryCell: southExit.ExternalNeighborCell,
                        firstEntryDir: southExit.WorldFace, out var highExit, forceFirstLen1: true))
                    return null;

                var drop1 = highExit.ExternalNeighborCell;
                int ovY = upperY;
                if (!AppendFreefall(drop1, ovY + 1, highExit.WorldFace)) return null;

                if (!AppendFlatRun(spec.OverflowBeltX, spec.UpperDropX + 1, alongX: true, fixedOther: spec.SpineZMin, y: ovY,
                        heading: Direction3D.West, firstEntryCell: new GridCoord3D(drop1.X, ovY, drop1.Z),
                        firstEntryDir: Direction3D.Down, out var ovExit, forceFirstLen1: true))
                    return null;

                var drop2 = ovExit.ExternalNeighborCell;
                if (!AppendFreefall(drop2, spec.SpineY + 1, ovExit.WorldFace)) return null;

                if (!AppendSpine(new GridCoord3D(drop2.X, spec.SpineY, drop2.Z), Direction3D.Down, out spineEntryExit))
                    return null;
            }
            else if (spec.OverflowConsumer is null)
            {
                // Barramento limpo sem consumidor excedente: cai diretamente em UpperDropX para SpineY.
                WorldPort highExit;
                bool approachingSpine = exitNorth ? vertStartZ > spec.SpineZMax : vertStartZ < spec.SpineZMin;
                if (approachingSpine)
                {
                    int outMinX = System.Math.Min(sourcePort.WorldCell.X, prodOutputs.Length > 1 ? prodOutputs[1].WorldCell.X : sourcePort.WorldCell.X);
                    int vertEndZ = exitNorth ? spec.SpineZMax + 1 : spec.SpineZMin - 1;
                    if (!TryAppendVerticalHead(vertStartZ, vertEndZ, outMinX, upperY, sourcePort, out var vertExit))
                        return null;
                    bool moveEastToDrop = spec.UpperDropX > (spec.CompactCorridor is null ? outMinX + 1 : vertExit.WorldCell.X);
                    int xStart = vertExit.ExternalNeighborCell.X;
                    int xEnd = moveEastToDrop ? spec.UpperDropX - 1 : spec.UpperDropX + 1;
                    var hDir = moveEastToDrop ? Direction3D.East : Direction3D.West;
                    if (!AppendFlatRun(xStart, xEnd, alongX: true, fixedOther: spec.SpineZMin, y: upperY,
                            heading: hDir, firstEntryCell: vertExit.ExternalNeighborCell,
                            firstEntryDir: vertExit.WorldFace, out highExit, forceFirstLen1: true))
                        return null;
                }
                else
                {
                    int upperXStart = spineEast ? sourcePort.WorldCell.X : (prodOutputs.Length > 1 ? System.Math.Max(sourcePort.WorldCell.X, prodOutputs[1].WorldCell.X) : sourcePort.WorldCell.X);
                    int upperXEnd = spineEast ? spec.UpperDropX - 1 : spec.UpperDropX + 1;
                    if (!AppendFlatRun(upperXStart, upperXEnd, alongX: true, fixedOther: spec.SpineZMin, y: upperY,
                            heading: spineEast ? Direction3D.East : Direction3D.West,
                            firstEntryCell: sourcePort.ExternalNeighborCell, firstEntryDir: sourcePort.WorldFace, out highExit))
                        return null;
                }

                var dropDirect = highExit.ExternalNeighborCell;
                if (!AppendFreefall(dropDirect, spec.SpineY + 1, highExit.WorldFace)) return null;

                if (!AppendSpine(new GridCoord3D(dropDirect.X, spec.SpineY, dropDirect.Z), Direction3D.Down, out spineEntryExit))
                    return null;
            }
            else
            {
                WorldPort highExit;
                if (vertStartZ < spec.SpineZMin)
                {
                    int outMinX = System.Math.Min(sourcePort.WorldCell.X, prodOutputs.Length > 1 ? prodOutputs[1].WorldCell.X : sourcePort.WorldCell.X);
                    if (!TryAppendVerticalHead(vertStartZ, spec.SpineZMin - 1, outMinX, upperY, sourcePort, out var southExit))
                        return null;
                    if (!AppendFlatRun(southExit.ExternalNeighborCell.X, spec.OverflowBeltX + 1, alongX: true, fixedOther: spec.SpineZMin, y: upperY,
                            heading: Direction3D.West, firstEntryCell: southExit.ExternalNeighborCell,
                            firstEntryDir: southExit.WorldFace, out highExit, forceFirstLen1: true))
                        return null;
                }
                else
                {
                    int upperXStart = sourcePort.WorldCell.X;
                    if (prodOutputs.Length > 1) upperXStart = System.Math.Max(upperXStart, prodOutputs[1].WorldCell.X);
                    int upperXEnd = spec.OverflowBeltX + 1;
                    if (!AppendFlatRun(upperXStart, upperXEnd, alongX: true, fixedOther: spec.SpineZMin, y: upperY,
                            heading: Direction3D.West, firstEntryCell: sourcePort.ExternalNeighborCell,
                            firstEntryDir: sourcePort.WorldFace, out highExit))
                        return null;
                }

                var drop1 = highExit.ExternalNeighborCell;
                if (!AppendFreefall(drop1, spec.UpperDropY + 1, highExit.WorldFace)) return null;

                var ovBox = new BoundingBox3D(new GridCoord3D(spec.OverflowBeltX, spec.UpperDropY, spec.SpineZMin),
                    new GridCoord3D(1, 1, 2));
                if (!AppendPiece(belt1, Direction3D.West, ovBox,
                        new GridCoord3D(drop1.X, spec.UpperDropY, drop1.Z), Direction3D.Down, out var ovExit))
                    return null;

                var drop2 = ovExit.ExternalNeighborCell;
                if (!AppendFreefall(drop2, spec.SpineY + 1, ovExit.WorldFace)) return null;

                if (!AppendSpine(new GridCoord3D(drop2.X, spec.SpineY, drop2.Z), Direction3D.Down, out spineEntryExit))
                    return null;
            }
        }

        if (spec.CompactCorridor is not null)
        {
            var next = spineEntryExit.ExternalNeighborCell;
            var target = spec.TailPorts.FirstOrDefault(p => p.Definition.IsBeltInput &&
                (spec.TailOnNorthRow
                    ? p.WorldFace == Direction3D.Up && p.WorldCell.X == next.X && p.WorldCell.Z == next.Z && p.WorldCell.Y < next.Y
                    : p.WorldFace == Direction3D.North && p.WorldCell == next));
            return target.Definition is null ? null : new TransportRoute(trunkNetId, sampleNet.ItemId, sampleNet.Channel,
                volumeRate, sourcePort, target, cells, totalCost, customChannelId: sampleNet.CustomChannelId, package: package);
        }

        // Curva da cauda na extremidade do barramento (Oeste ou Leste) até a porta da máquina-cauda.
        var wantedTailFace = spec.TailOnNorthRow ? Direction3D.South : Direction3D.North;
        var tailCandidates = spec.TailPorts.Where(p => p.WorldFace == wantedTailFace && p.Definition.IsBeltInput).ToArray();
        if (tailCandidates.Length == 0)
            tailCandidates = spec.TailPorts.Where(p => p.WorldFace == wantedTailFace).ToArray();
        if (tailCandidates.Length == 0)
        {
            OptimizationRunContext.Log($"SIDE_PICKUP_BUS no tailCandidates face={wantedTailFace} tail={spec.TailMachine.InstanceId} item={spec.ItemId}");
            return null;
        }
        int tailXMin = tailCandidates.Min(p => p.WorldCell.X);
        int tailZ = spec.TailOnNorthRow
            ? tailCandidates.Max(p => p.WorldCell.Z)
            : tailCandidates.Min(p => p.WorldCell.Z);
        int tailY = tailCandidates.Min(p => p.WorldCell.Y);
        tailCandidates = tailCandidates.Where(p => p.WorldCell.Y == tailY).ToArray();
        int turnStartZ = spineEntryExit.ExternalNeighborCell.Z;
        if (spec.TailOnNorthRow)
        {
            int northEndZ = tailZ + 1;
            if (spec.SpineY == tailY)
            {
                // Tronco térreo virando reto para Norte até a máquina-cauda (zero rampa).
                if (!AppendFlatRun(turnStartZ, northEndZ, alongX: false, fixedOther: tailXMin, y: spec.SpineY,
                        heading: Direction3D.North, firstEntryCell: spineEntryExit.ExternalNeighborCell,
                        firstEntryDir: spineEntryExit.WorldFace, out var northExitFlat, forceFirstLen1: true))
                    return null;

                var tailPortFlat = tailCandidates.FirstOrDefault(p => p.WorldCell == northExitFlat.ExternalNeighborCell && p.WorldFace == northExitFlat.WorldFace.Opposite());
                if (tailPortFlat.Definition is null) tailPortFlat = tailCandidates[0];
                return new TransportRoute(trunkNetId, sampleNet.ItemId, sampleNet.Channel, volumeRate,
                    sourcePort, tailPortFlat, cells, totalCost, customChannelId: sampleNet.CustomChannelId, package: package);
            }

            if (descRamp is null)
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS no descRamp for item={spec.ItemId}");
                return null;
            }
            int rampLen = descRamp.SweptLocalCells.Max(c => c.X) - descRamp.SweptLocalCells.Min(c => c.X) + 1;
            int rampH = descRamp.SweptLocalCells.Max(c => c.Y) - descRamp.SweptLocalCells.Min(c => c.Y) + 1;
            int rampMinZ = tailZ + 1;
            int rampMaxZ = rampMinZ + rampLen - 1;
            int rampEntryZ = rampMinZ + rampLen;
            var entryToRamp = spineEntryExit;
            if (tailXMin > spec.SpineEndX && !spineEast)
            {
                // Caso a cauda fique deslocada em X (ex.: Bus 3 X=4..5), alinha na espinha antes de dobrar para Norte.
                if (!AppendFlatRun(spec.SpineEndX - 1, tailXMin - 1, alongX: true, fixedOther: spec.SpineZMin, y: spec.SpineY,
                        heading: Direction3D.East, firstEntryCell: spineEntryExit.ExternalNeighborCell,
                        firstEntryDir: spineEntryExit.WorldFace, out entryToRamp, forceFirstLen1: true))
                    return null;
            }

            var rampOutFace = descRamp.Connections!.Outputs[0].Face;
            var rampHeading = Direction3D.East.RotateClockwiseY((int)Direction3D.North - (int)rampOutFace);
            var rampBox = new BoundingBox3D(new GridCoord3D(tailXMin, spec.SpineY - (rampH - 1), rampMinZ),
                new GridCoord3D(2, rampH, rampLen));

            WorldPort rampInputPort = entryToRamp;
            if (entryToRamp.ExternalNeighborCell.Z >= rampEntryZ)
            {
                if (!AppendFlatRun(entryToRamp.ExternalNeighborCell.Z, rampEntryZ, alongX: false, fixedOther: tailXMin, y: spec.SpineY,
                        heading: Direction3D.North, firstEntryCell: entryToRamp.ExternalNeighborCell,
                        firstEntryDir: entryToRamp.WorldFace, out rampInputPort, forceFirstLen1: true))
                    return null;
            }
            else if (entryToRamp.ExternalNeighborCell.Z != rampMaxZ)
            {
                return null;
            }

            if (!AppendPiece(descRamp, rampHeading, rampBox,
                    rampInputPort.ExternalNeighborCell, rampInputPort.WorldFace, out var rampExit))
                return null;

            var tailPort = tailCandidates.FirstOrDefault(p => p.WorldCell == rampExit.ExternalNeighborCell && p.WorldFace == rampExit.WorldFace.Opposite());
            if (tailPort.Definition is null) tailPort = tailCandidates[0];
            return new TransportRoute(trunkNetId, sampleNet.ItemId, sampleNet.Channel, volumeRate,
                sourcePort, tailPort, cells, totalCost, customChannelId: sampleNet.CustomChannelId, package: package);
        }
        else
        {
            int southEndZ = tailZ - 1;
            bool needReturnU = spec.SpineY > tailY && (spineEast ? tailXMin < spec.SpineEndX : tailXMin > spec.SpineEndX);
            if (needReturnU)
            {
                // Retorno em U elevado (Oeste->Leste ou espelho Leste->Oeste) para alimentar a 2ª entrada da cauda.
                var drop1 = spineEntryExit.ExternalNeighborCell;
                int midY = spec.SpineY - 1;
                if (!AppendFreefall(drop1, midY + 1, spineEntryExit.WorldFace)) return null;

                int returnEndX = spineEast ? tailXMin + 2 : tailXMin - 1;
                var returnHeading = spineEast ? Direction3D.West : Direction3D.East;
                if (!AppendFlatRun(drop1.X, returnEndX, alongX: true, fixedOther: drop1.Z, y: midY,
                        heading: returnHeading, firstEntryCell: new GridCoord3D(drop1.X, midY, drop1.Z),
                        firstEntryDir: Direction3D.Down, out var returnExit, forceFirstLen1: true))
                    return null;

                var drop2 = returnExit.ExternalNeighborCell;
                if (!AppendFreefall(drop2, tailY + 1, returnExit.WorldFace)) return null;

                if (!AppendFlatRun(drop2.Z, southEndZ, alongX: false, fixedOther: tailXMin, y: tailY,
                        heading: Direction3D.South, firstEntryCell: new GridCoord3D(drop2.X, tailY, drop2.Z),
                        firstEntryDir: Direction3D.Down, out var southTailExit))
                    return null;

                var tailPort = tailCandidates.FirstOrDefault(p => p.WorldCell == southTailExit.ExternalNeighborCell && p.WorldFace == southTailExit.WorldFace.Opposite());
                if (tailPort.Definition is null) tailPort = tailCandidates[0];
                return new TransportRoute(trunkNetId, sampleNet.ItemId, sampleNet.Channel, volumeRate,
                    sourcePort, tailPort, cells, totalCost, customChannelId: sampleNet.CustomChannelId, package: package);
            }

            if (!AppendFlatRun(turnStartZ, southEndZ, alongX: false, fixedOther: tailXMin, y: spec.SpineY,
                    heading: Direction3D.South, firstEntryCell: spineEntryExit.ExternalNeighborCell,
                    firstEntryDir: spineEntryExit.WorldFace, out var southTailExitFlat, forceFirstLen1: true))
                return null;

            var tailPortFlat = tailCandidates.FirstOrDefault(p => p.WorldCell == southTailExitFlat.ExternalNeighborCell && p.WorldFace == southTailExitFlat.WorldFace.Opposite());
            if (tailPortFlat.Definition is null) tailPortFlat = tailCandidates[0];
            return new TransportRoute(trunkNetId, sampleNet.ItemId, sampleNet.Channel, volumeRate,
                sourcePort, tailPortFlat, cells, totalCost, customChannelId: sampleNet.CustomChannelId, package: package);
        }
    }
}
