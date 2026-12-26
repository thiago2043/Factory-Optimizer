using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    private static readonly AsyncLocal<bool> InResidualPass = new();
    private static readonly AsyncLocal<DateTime?> ResidualDeadlineUtc = new();

    private static bool IsResidualTimedOut() =>
        ResidualDeadlineUtc.Value is { } deadline && DateTime.UtcNow >= deadline;

    private EvaluatedCandidate TryFillResidualSpace(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        BuildSpace originalSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        EvaluatedCandidate currentBest,
        double profitBoundPerSecond,
        ref int evaluatedCount)
    {
        if (currentBest.Report.Layout is null || !originalSpace.HasAutoPlacedAnchors)
            return currentBest;

        var sellTemplate = originalSpace.FixedAnchors.FirstOrDefault(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone);
        if (sellTemplate is null)
            return currentBest;

        var best = currentBest;
        const int maxResidualPasses = 5;
        ResidualDeadlineUtc.Value = DateTime.UtcNow.AddSeconds(request.FocusItemId is null ? 35 : 45);
        // No modo livre, tenta preencher primeiro com o item vencedor da base (4x mais rápido);
        // somente quando o item principal não couber mais tenta 1 passe livre para produtos menores.
        bool freeFallbackTried = request.FocusItemId is not null;
        try
        {
        for (int pass = 1; pass <= maxResidualPasses; pass++)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            if (IsResidualTimedOut() || best.NetProfitPerSecond >= profitBoundPerSecond - 1e-6)
                break;

            var baseLayout = best.Report.Layout!;
            var blockedVoxels = CollectOccupiedAndReservedCells(baseLayout, originalSpace, ruleset, rOpt.TransportPieces);
            var totalVolume = originalSpace.OverallBounds.Volume;
            if (totalVolume - blockedVoxels.Count < 125)
                break;

            string? preferredFocus = request.FocusItemId;
            if (preferredFocus is null && !freeFallbackTried && best.SoldRates.Count > 0)
                preferredFocus = best.SoldRates.OrderByDescending(kv => kv.Value).First().Key;

            var residualReq = BuildResidualRequest(catalog, request, best, focusOverride: preferredFocus);
            if (residualReq is null)
                break;

            var (minSkyDeckH, twoTierDeckH) = ComputeResidualDeckHeights(catalog, best);
            var deckLevels = SelectResidualDeckLevels(originalSpace, ruleset, blockedVoxels, minSkyDeckH, twoTierDeckH);
            EvaluatedCandidate? passBest = null;

            foreach (var (yStart, freeAtY) in deckLevels)
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                if (IsResidualTimedOut()) break;
                var slicedAllowed = SliceRegionsFromY(originalSpace.AllowedRegions, yStart);
                if (slicedAllowed.Count == 0) continue;

                var slicedBounds = slicedAllowed[0];
                for (int ri = 1; ri < slicedAllowed.Count; ri++)
                    slicedBounds = slicedBounds.Union(slicedAllowed[ri]);

                var deckBlockedVoxels = yStart == originalSpace.OverallBounds.Min.Y
                    ? blockedVoxels
                    : blockedVoxels.Where(c => c.Y >= yStart).ToHashSet();
                var blockedBoxes = CompressVoxelsToBoxes(deckBlockedVoxels, slicedBounds);
                var existingBlocked = SliceRegionsFromY(originalSpace.BlockedRegions, yStart);

                var resSell = sellTemplate.WithIdentityAndPlacement(
                    $"{sellTemplate.InstanceId}-res-{pass}",
                    $"{sellTemplate.DisplayName} (res {pass})",
                    new GridCoord3D(sellTemplate.Origin.X, yStart, sellTemplate.Origin.Z),
                    newRotationQuarterTurns: sellTemplate.RotationQuarterTurns);

                var fixedOnlyAnchors = originalSpace.FixedAnchors.Where(a => !a.IsAutoPlaced && a.Bounds.MaxExclusive.Y > yStart);
                var residualSpace = new BuildSpace(
                    slicedAllowed,
                    existingBlocked.Concat(blockedBoxes),
                    fixedOnlyAnchors.Append(resSell),
                    originalSpace.Platforms.Where(p => p.FloorY >= yStart));

                PlotProfitReport resReport;
                InResidualPass.Value = true;
                try
                {
                    OptimizationRunContext.Log($"RESIDUAL_START pass={pass} yStart={yStart} freeAtY={freeAtY} blockedCells={deckBlockedVoxels.Count} boxes={blockedBoxes.Count} base=${best.NetProfitPerSecond * 60:N1}/min");
                    resReport = OptimizeForMaxProfit(
                        catalog, residualReq, residualSpace, ruleset,
                        pOpt with { UseRepeatableModules = true }, rOpt, effectivePhysics);
                }
                finally
                {
                    InResidualPass.Value = false;
                }

                evaluatedCount += resReport.EvaluatedPhysicalCandidates;
                if (!resReport.IsFeasible || resReport.OptimizationReport is not { IsFullyValid: true, Layout: not null } resOpt ||
                    resReport.ActualNetProfitPerSecond <= Eps)
                    continue;

                var mergedCounts = new Dictionary<string, int>(best.Report.Production.RoundedMachinesByType, StringComparer.OrdinalIgnoreCase);
                foreach (var (mId, qty) in resOpt.Production.RoundedMachinesByType)
                    mergedCounts[mId] = mergedCounts.GetValueOrDefault(mId) + qty;

                bool exceedsPlotCap = false;
                foreach (var (mId, qty) in mergedCounts)
                {
                    if (catalog.Machines.TryGetValue(mId, out var md) && md.MaxCountPerPlot.HasValue && qty > md.MaxCountPerPlot.Value)
                    {
                        exceedsPlotCap = true;
                        break;
                    }
                }
                if (exceedsPlotCap) continue;

                var (mergedLayout, addedRouteIds) = MergeResidualLayout(baseLayout, resOpt.Layout, originalSpace, $"-res-{pass}");
                if (mergedLayout is null) continue;

                evaluatedCount++;
                var validation = _validationPipeline.Validate(mergedLayout, rOpt.TransportPieces, catalog);
                if (!validation.IsValid)
                {
                    OptimizationRunContext.Log($"RESIDUAL_INVALID pass={pass} yStart={yStart} errs=[{string.Join(", ", validation.Errors.Take(3).Select(e => e.Code))}]");
                    continue;
                }

                if (!VerifyMergedSteadyState(catalog, baseLayout, mergedLayout, addedRouteIds))
                    continue;

                var (_, mergedMachineCost) = ComputePurchaseBreakdown(catalog, request, mergedCounts);
                double mergedInfraCost = ComputeInfrastructureCost(catalog, request, mergedLayout, rOpt);
                if (request.CashBudget is { } budget && mergedMachineCost + mergedInfraCost > budget + 1e-6)
                    continue;

                var mergedPlan = MergeProductionPlans(best.Report.Production, resOpt.Production);
                var instances = mergedLayout.Placeables.Values.OfType<MachineInstance>()
                    .SelectMany(m => m.AssignedRecipeIds.Select(id => (Id: id, Machine: m)))
                    .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<MachineInstance>)g.Select(p => p.Machine).ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                var basePlace = best.Report.Placement!;
                var resPlace = resOpt.Placement!;
                var mergedPlacement = new PlacementResult(
                    mergedLayout, instances, [],
                    basePlace.InitialCost + resPlace.InitialCost,
                    basePlace.FinalCost + resPlace.FinalCost,
                    basePlace.RefinementIterations + resPlace.RefinementIterations,
                    moduleTileCount: basePlace.ModuleTileCount + resPlace.ModuleTileCount);
                var mergedJunctions = (best.Report.Routing?.JunctionCells ?? Array.Empty<GridCoord3D>())
                    .Concat(resOpt.Routing?.JunctionCells ?? Array.Empty<GridCoord3D>()).Distinct().ToArray();
                var mergedRouting = new RoutingResult(
                    (best.Report.Routing?.NegotiationIterations ?? 0) + (resOpt.Routing?.NegotiationIterations ?? 0),
                    0, mergedLayout.Routes.Values.ToArray(), [], mergedJunctions);
                var mergedFull = new FullOptimizationReport(mergedPlan, mergedPlacement, mergedRouting, validation);

                var mergedSold = new Dictionary<string, double>(best.SoldRates, StringComparer.OrdinalIgnoreCase);
                foreach (var (item, rate) in resReport.SoldItemsPerSecond)
                    mergedSold[item] = mergedSold.GetValueOrDefault(item) + rate;

                var mergedUtil = new Dictionary<string, double>(best.MachineUtilization, StringComparer.OrdinalIgnoreCase);
                foreach (var (mId, exact) in mergedPlan.ExactMachinesByType)
                {
                    int rounded = mergedPlan.RoundedMachinesByType.GetValueOrDefault(mId, 0);
                    if (rounded > 0) mergedUtil[mId] = System.Math.Min(1.0, exact / rounded);
                }

                var candidate = new EvaluatedCandidate(
                    mergedFull, mergedSold, mergedUtil,
                    mergedPlan.NetProfitPerSecond,
                    best.ModuleCopies + resReport.ModuleCopiesPlaced,
                    mergedInfraCost, mergedMachineCost);

                if (candidate.IsBetterThan(passBest ?? best))
                {
                    OptimizationRunContext.Log($"RESIDUAL_CANDIDATE pass={pass} yStart={yStart} added=+${resReport.ActualNetProfitPerMinute:N1}/min total=${candidate.NetProfitPerSecond * 60:N1}/min");
                    passBest = candidate;
                }
            }

            if (passBest is null)
            {
                if (!freeFallbackTried && !IsResidualTimedOut())
                {
                    // Item principal não coube neste passe: libera 1 passe livre para produtos alternativos menores.
                    freeFallbackTried = true;
                    pass--;
                    continue;
                }
                break;
            }

            OptimizationRunContext.Log($"RESIDUAL_ACCEPTED pass={pass} total=${passBest.NetProfitPerSecond * 60:N1}/min");
            best = passBest;
        }
        }
        finally
        {
            ResidualDeadlineUtc.Value = null;
        }

        return best;
    }

    private static HashSet<GridCoord3D> CollectOccupiedAndReservedCells(
        FactoryLayout layout, BuildSpace buildSpace, GameRuleset ruleset, IReadOnlyList<TransportPieceDef>? transportPieces)
    {
        var pieces = (transportPieces ?? Array.Empty<TransportPieceDef>()).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var solid = layout.EnumeratePlaceableOccupancy().Select(p => p.Key).ToHashSet();
        foreach (var anchor in layout.Space.FixedAnchors.Cast<IPlaceable>())
            solid.UnionWith(anchor.GetOccupiedWorldVoxels());

        var routeCells = layout.Routes.Values.SelectMany(r => r.Cells).ToArray();
        var pieceInstances = routeCells
            .Where(c => c.PieceOrigin.HasValue && c.PieceHeading.HasValue && c.PieceId is not null)
            .DistinctBy(c => (c.PieceId, c.PieceOrigin, c.PieceHeading))
            .ToArray();
        foreach (var seg in pieceInstances)
            if (pieces.TryGetValue(seg.PieceId!, out var piece))
                solid.UnionWith(piece.ProjectSweptCells(seg.PieceOrigin!.Value, seg.PieceHeading!.Value));

        var blocked = new HashSet<GridCoord3D>(solid);
        blocked.UnionWith(layout.EnumerateRouteOccupancy().Select(p => p.Key));
        blocked.UnionWith(ComputeActiveOutputClearance(
            layout, buildSpace, ruleset, pieces, solid, routeCells, pieceInstances, clipToBounds: true));

        var field = buildSpace.OverallBounds;
        foreach (var route in layout.Routes.Values)
            if (field.Contains(route.TargetPort.ExternalNeighborCell))
                blocked.Add(route.TargetPort.ExternalNeighborCell);

        foreach (var anchor in layout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone))
            foreach (var port in anchor.GetExternalPorts())
                if (field.Contains(port.ExternalNeighborCell))
                    blocked.Add(port.ExternalNeighborCell);

        return blocked;
    }

    private static List<BoundingBox3D> CompressVoxelsToBoxes(HashSet<GridCoord3D> voxels, BoundingBox3D bounds)
    {
        int sx = bounds.Size.X, sy = bounds.Size.Y, sz = bounds.Size.Z;
        if (sx <= 0 || sy <= 0 || sz <= 0 || (long)sx * sy * sz > 500_000)
            return voxels.Select(c => new BoundingBox3D(c, GridCoord3D.One)).ToList();

        var grid = new bool[sx * sy * sz];
        int strideY = sx * sz;
        foreach (var c in voxels)
        {
            int lx = c.X - bounds.Min.X, ly = c.Y - bounds.Min.Y, lz = c.Z - bounds.Min.Z;
            if ((uint)lx < (uint)sx && (uint)ly < (uint)sy && (uint)lz < (uint)sz)
                grid[ly * strideY + lz * sx + lx] = true;
        }

        var boxes = new List<BoundingBox3D>();
        for (int y = 0; y < sy; y++)
        for (int z = 0; z < sz; z++)
        for (int x = 0; x < sx; x++)
        {
            if (!grid[y * strideY + z * sx + x]) continue;

            int dx = 1;
            while (x + dx < sx && grid[y * strideY + z * sx + (x + dx)]) dx++;

            int dz = 1;
            while (z + dz < sz)
            {
                bool rowOk = true;
                int rowOff = y * strideY + (z + dz) * sx + x;
                for (int ix = 0; ix < dx; ix++)
                    if (!grid[rowOff + ix]) { rowOk = false; break; }
                if (!rowOk) break;
                dz++;
            }

            int dy = 1;
            while (y + dy < sy)
            {
                bool planeOk = true;
                for (int iz = 0; iz < dz && planeOk; iz++)
                {
                    int rowOff = (y + dy) * strideY + (z + iz) * sx + x;
                    for (int ix = 0; ix < dx; ix++)
                        if (!grid[rowOff + ix]) { planeOk = false; break; }
                }
                if (!planeOk) break;
                dy++;
            }

            for (int iy = 0; iy < dy; iy++)
            for (int iz = 0; iz < dz; iz++)
            {
                int rowOff = (y + iy) * strideY + (z + iz) * sx + x;
                for (int ix = 0; ix < dx; ix++)
                    grid[rowOff + ix] = false;
            }

            boxes.Add(new BoundingBox3D(
                new GridCoord3D(bounds.Min.X + x, bounds.Min.Y + y, bounds.Min.Z + z),
                new GridCoord3D(dx, dy, dz)));
        }

        return boxes;
    }

    private static PlotProfitRequest? BuildResidualRequest(
        FactoryCatalog catalog, PlotProfitRequest original, EvaluatedCandidate baseCand, string? focusOverride = null)
    {
        var usedByType = baseCand.Report.Production.RoundedMachinesByType;
        var remInventory = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mId, qty) in original.MachineInventory)
        {
            int rem = qty - usedByType.GetValueOrDefault(mId, 0);
            if (rem > 0) remInventory[mId] = rem;
        }
        if (original.InventoryOnly && remInventory.Count == 0)
            return null;

        double? remBudget = original.CashBudget is { } b
            ? System.Math.Max(0.0, b - baseCand.TotalCost)
            : null;
        double? remPower = original.MaxTotalPower is { } mp
            ? System.Math.Max(0.0, mp - baseCand.Report.Production.TotalPower)
            : null;
        int? remMachines = original.MaxTotalMachines is { } mm
            ? mm - baseCand.Report.Production.TotalRoundedMachines
            : null;
        if (remMachines is <= 0)
            return null;

        var remRaw = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (itemId, limit) in original.RawSupplyLimits)
            remRaw[itemId] = System.Math.Max(0.0, limit - baseCand.Report.Production.RawMaterialRates.GetValueOrDefault(itemId, 0.0));

        return new PlotProfitRequest(
            machineInventory: remInventory,
            cashBudget: remBudget,
            inventoryOnly: original.InventoryOnly,
            energyCostPerUnit: original.EnergyCostPerUnit,
            maxTotalPower: remPower,
            maxTotalMachines: remMachines,
            maxModuleCopiesToSearch: System.Math.Min(8, original.MaxModuleCopiesToSearch),
            plotFillFactor: original.PlotFillFactor,
            focusItemId: focusOverride ?? original.FocusItemId,
            rawSupplyLimits: remRaw,
            rawSupplyCosts: original.RawSupplyCosts,
            recipeFilter: original.RecipeFilter,
            machineFilter: original.MachineFilter);
    }

    private static (FactoryLayout? Layout, HashSet<string> AddedRouteIds) MergeResidualLayout(
        FactoryLayout baseLayout, FactoryLayout resLayout, BuildSpace originalSpace, string suffix)
    {
        var existingAnchors = baseLayout.Space.FixedAnchors;
        var existingAnchorIds = existingAnchors.Select(a => a.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingMachineIds = baseLayout.Placeables.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingRouteIds = baseLayout.Routes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var newAutoAnchors = resLayout.Space.FixedAnchors
            .Where(a => a.IsAutoPlaced)
            .Select(a =>
            {
                string id = a.InstanceId;
                while (existingAnchorIds.Contains(id)) id += suffix;
                existingAnchorIds.Add(id);
                return id == a.InstanceId ? a : a.WithIdentityAndPlacement(id, a.DisplayName, a.Origin, newRotationQuarterTurns: a.RotationQuarterTurns);
            }).ToArray();

        var mergedSpace = originalSpace.WithReplacedAnchors(existingAnchors.Concat(newAutoAnchors));
        var merged = new FactoryLayout(mergedSpace, baseLayout.Ruleset, baseLayout.Physics);

        foreach (var placed in baseLayout.Placeables.Values)
            merged.AddPlaceable(placed);

        var machineIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in resLayout.Placeables.Values.OfType<MachineInstance>())
        {
            string newId = machine.InstanceId + suffix;
            while (existingMachineIds.Contains(newId)) newId += "-r";
            existingMachineIds.Add(newId);
            machineIdMap[machine.InstanceId] = newId;
            if (!merged.Space.Contains(machine.Bounds) || merged.Space.IntersectsAnyAnchor(machine.Bounds))
                return (null, new HashSet<string>());
            merged.AddPlaceable(new MachineInstance(newId, machine.Definition, machine.Origin,
                machine.RotationQuarterTurns, additionalRecipeIds: machine.AssignedRecipeIds));
        }

        foreach (var route in baseLayout.Routes.Values)
            merged.SetRoute(route);

        var addedRouteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in resLayout.Routes.Values)
        {
            string netId = route.NetId + suffix;
            while (existingRouteIds.Contains(netId)) netId += "-r";
            existingRouteIds.Add(netId);
            addedRouteIds.Add(netId);

            var cells = route.Cells.Select(cell => cell with
            {
                PieceId = cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId is not null &&
                    machineIdMap.TryGetValue(cell.PieceId, out var mapped) ? mapped : cell.PieceId
            }).ToArray();

            merged.SetRoute(new TransportRoute(
                netId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                route.SourcePort, route.TargetPort, cells, route.TotalCost, route.IsDirectCoupling,
                route.CustomChannelId, route.PlacedObjectCount, route.Package));
        }

        return (merged, addedRouteIds);
    }

    private static bool VerifyMergedSteadyState(
        FactoryCatalog catalog, FactoryLayout baseLayout, FactoryLayout mergedLayout, HashSet<string> addedRouteIds)
    {
        if (mergedLayout.Routes.Count == 0) return false;
        const double warmupSeconds = 120.0;
        const double sampleSeconds = 480.0;

        // Fábricas com muitos ramais podem atingir o limite da prévia antes de completar a janela de medição.
        const int validationEvents = 400_000;
        var warmup = TransportTimeline.Run(mergedLayout, catalog, seconds: warmupSeconds, maxEvents: validationEvents);
        var simulation = TransportTimeline.Run(mergedLayout, catalog, seconds: warmupSeconds + sampleSeconds, maxEvents: validationEvents);
        if (warmup.Truncated || simulation.Truncated || simulation.Machines.Any(m => m.WrongItemAtFront))
        {
            OptimizationRunContext.Log($"RESIDUAL_SIM_REJECTED trunc={warmup.Truncated}/{simulation.Truncated} wrongFront={simulation.Machines.Any(m => m.WrongItemAtFront)}");
            return false;
        }

        // Separa máquinas do layout base e máquinas recém-adicionadas pelo passe residual:
        // não rejeita um módulo residual válido por acúmulo de fila que já existia no layout base
        // (desde que todas as rotas de venda do base continuem entregando >= 98% do esperado acima).
        var baseMachineIds = baseLayout.Placeables.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int addedInitWaiting = warmup.Machines.Where(m => !baseMachineIds.Contains(m.MachineId)).Sum(m => m.WaitingOutside);
        int addedFinalWaiting = simulation.Machines.Where(m => !baseMachineIds.Contains(m.MachineId)).Sum(m => m.WaitingOutside);
        if (addedFinalWaiting > addedInitWaiting + 2)
        {
            int baseInitWaiting = warmup.Machines.Where(m => baseMachineIds.Contains(m.MachineId)).Sum(m => m.WaitingOutside);
            int baseFinalWaiting = simulation.Machines.Where(m => baseMachineIds.Contains(m.MachineId)).Sum(m => m.WaitingOutside);
            var topWait = simulation.Machines.Where(m => !baseMachineIds.Contains(m.MachineId))
                .OrderByDescending(m => m.WaitingOutside).FirstOrDefault();
            OptimizationRunContext.Log($"RESIDUAL_QUEUE_REJECTED added={addedInitWaiting}->{addedFinalWaiting} base={baseInitWaiting}->{baseFinalWaiting} top={topWait?.MachineId}:{topWait?.WaitingOutside}");
            return false;
        }

        var sellZones = mergedLayout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).ToArray();
        var sales = mergedLayout.Routes.Values.Where(r => sellZones.Any(a => a.Bounds.Contains(r.TargetPort.WorldCell))).ToArray();
        if (sales.Length == 0) return false;

        var initial = warmup.Deliveries.ToDictionary(d => d.RouteId, d => d.Units, StringComparer.OrdinalIgnoreCase);
        var delivered = simulation.Deliveries.ToDictionary(d => d.RouteId, d => d.Units, StringComparer.OrdinalIgnoreCase);

        bool anyAddedDelivered = false;
        foreach (var r in sales)
        {
            long delta = delivered.GetValueOrDefault(r.NetId) - initial.GetValueOrDefault(r.NetId);
            double expected = r.UnitsPerSecond * sampleSeconds;
            if (addedRouteIds.Contains(r.NetId))
            {
                if (delta > 0) anyAddedDelivered = true;
                if (expected >= 2.0 && delta < expected * 0.95 - 1.5)
                {
                    OptimizationRunContext.Log($"RESIDUAL_SALES_LOW {r.NetId}({r.ItemId})={delta}/{expected:0.#}");
                    return false;
                }
            }
            else if (delta < expected * 0.98 - 2.0)
            {
                OptimizationRunContext.Log($"RESIDUAL_BASE_DEGRADED {r.NetId}({r.ItemId})={delta}/{expected:0.#}");
                return false;
            }
        }

        return anyAddedDelivered;
    }

    private static ProductionPlan MergeProductionPlans(ProductionPlan first, ProductionPlan second)
    {
        static Dictionary<string, double> AddDoubleDict(IReadOnlyDictionary<string, double> a, IReadOnlyDictionary<string, double> b)
        {
            var dict = new Dictionary<string, double>(a, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in b) dict[k] = dict.GetValueOrDefault(k) + v;
            return dict;
        }

        static Dictionary<string, int> AddIntDict(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b)
        {
            var dict = new Dictionary<string, int>(a, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in b) dict[k] = dict.GetValueOrDefault(k) + v;
            return dict;
        }

        var mergedAllocs = new Dictionary<(string RecipeId, string MachineId), RecipeAllocation>();
        foreach (var a in first.Allocations.Concat(second.Allocations))
        {
            var key = (a.RecipeId.ToLowerInvariant(), a.MachineId.ToLowerInvariant());
            if (!mergedAllocs.TryGetValue(key, out var existing))
            {
                mergedAllocs[key] = a;
            }
            else
            {
                mergedAllocs[key] = existing with
                {
                    ExactMachines = existing.ExactMachines + a.ExactMachines,
                    RoundedMachines = existing.RoundedMachines + a.RoundedMachines,
                    CyclesPerSecond = existing.CyclesPerSecond + a.CyclesPerSecond,
                    PowerUsage = existing.PowerUsage + a.PowerUsage,
                    ExactFootprintArea = existing.ExactFootprintArea + a.ExactFootprintArea,
                    InputRates = AddDoubleDict(existing.InputRates, a.InputRates),
                    OutputRates = AddDoubleDict(existing.OutputRates, a.OutputRates)
                };
            }
        }

        return new ProductionPlan(
            first.Status,
            "Layout otimizado com preenchimento residual validado.",
            first.SimplexIterations + second.SimplexIterations,
            mergedAllocs.Values.ToArray(),
            AddDoubleDict(first.ExactMachinesByType, second.ExactMachinesByType),
            AddIntDict(first.RoundedMachinesByType, second.RoundedMachinesByType),
            AddDoubleDict(first.RawMaterialRates, second.RawMaterialRates),
            AddDoubleDict(first.SurplusRates, second.SurplusRates),
            first.FlowRequirements.Concat(second.FlowRequirements).ToArray(),
            first.TotalPower + second.TotalPower,
            first.TotalFootprintArea + second.TotalFootprintArea,
            first.NetProfitPerSecond + second.NetProfitPerSecond,
            first.DependencyFlows.Concat(second.DependencyFlows).ToArray(),
            AddDoubleDict(first.TargetRates, second.TargetRates));
    }

    /// <summary>
    /// Calcula a altura mínima para um deck plano elevado (maior máquina ativa da cadeia) e para
    /// um deck em 2 níveis gravitacionais (maior processadora + maior extratora), sem valores fixos de jogo.
    /// </summary>
    private static (int MinSkyDeckHeight, int TwoTierDeckHeight) ComputeResidualDeckHeights(
        FactoryCatalog catalog, EvaluatedCandidate baseCand)
    {
        int maxExtY = 0;
        int maxProcY = 0;
        int maxAnyY = 0;

        foreach (var alloc in baseCand.Report.Production.Allocations)
        {
            if (!catalog.Machines.TryGetValue(alloc.MachineId, out var mDef)) continue;
            maxAnyY = System.Math.Max(maxAnyY, mDef.Size.Y);
            if (catalog.Recipes.TryGetValue(alloc.RecipeId, out var rec) && rec.IsExtractionRecipe)
                maxExtY = System.Math.Max(maxExtY, mDef.Size.Y);
            else
                maxProcY = System.Math.Max(maxProcY, mDef.Size.Y);
        }

        int minSky = maxAnyY > 0 ? maxAnyY : 5;
        int twoTier = (maxExtY > 0 && maxProcY > 0) ? (maxProcY + maxExtY) : (minSky + 4);
        return (minSky, twoTier);
    }

    internal static List<(int YStart, int FreeCells)> SelectResidualDeckLevels(
        BuildSpace space, GameRuleset ruleset, HashSet<GridCoord3D> blockedVoxels,
        int minSkyDeckHeight = 5, int twoTierDeckHeight = 9)
    {
        var bounds = space.OverallBounds;
        int minY = bounds.Min.Y;
        int maxExclY = bounds.MaxExclusive.Y;

        int CountFreeAtY(int y)
        {
            if (y < minY || y >= maxExclY) return 0;
            int free = 0;
            for (int z = bounds.Min.Z; z < bounds.MaxExclusive.Z; z++)
                for (int x = bounds.Min.X; x < bounds.MaxExclusive.X; x++)
                {
                    var c = new GridCoord3D(x, y, z);
                    if (space.Contains(c) && !blockedVoxels.Contains(c))
                        free++;
                }
            return free;
        }

        int groundFree = CountFreeAtY(minY);
        var levels = new List<(int YStart, int FreeCells)>();

        bool canFloat = ruleset.Is3D && ruleset is not Voxel3DRuleset { RequireGroundOrSupport: true };
        int maxCandidateY = maxExclY - System.Math.Max(2, minSkyDeckHeight);
        if (canFloat && maxCandidateY >= minY + 2)
        {
            // Avalia dois perfis de decks elevados 3D:
            // 1) Deck em 2 níveis (headroom >= twoTierDeckHeight, ex.: yStart=5 com processadoras em Y=5..8 e minas em Y=9..13);
            // 2) Sky-deck plano acima das camadas inferiores (headroom >= minSkyDeckHeight, ex.: yStart=9 com todas as máquinas em Y=9..13).
            var twoTierCandidates = new List<(int Y, int FreeAtY, double Score)>();
            var flatSkyCandidates = new List<(int Y, int FreeAtY, double Score)>();
            int procOffset = System.Math.Max(2, twoTierDeckHeight - minSkyDeckHeight);

            for (int y = minY + 2; y <= maxCandidateY; y++)
            {
                int free = CountFreeAtY(y);
                int headroom = maxExclY - y;
                if (headroom >= twoTierDeckHeight)
                {
                    if (free < 60) continue;
                    int freeUpper = CountFreeAtY(y + procOffset);
                    double score = (free + freeUpper * 0.85) * 1.20;
                    twoTierCandidates.Add((y, free, score));
                }
                else
                {
                    // Sky-deck plano precisa de boa área aberta tanto na base quanto no topo do andar
                    if (free < 140) continue;
                    int freeTop = CountFreeAtY(y + minSkyDeckHeight - 1);
                    if (freeTop < 140) continue;
                    double score = System.Math.Min(free, freeTop) * 1.15;
                    flatSkyCandidates.Add((y, free, score));
                }
            }

            var pickedY = new HashSet<int>();
            // Seleciona o melhor deck em 2 níveis (se existir) e o melhor sky-deck plano distinto (se existir),
            // garantindo que o otimizador tente tanto empilhamento vertical quanto um andar livre no topo da plot.
            var bestTwoTier = twoTierCandidates.OrderByDescending(x => x.Score).FirstOrDefault();
            var bestFlatSky = flatSkyCandidates.OrderByDescending(x => x.Score).FirstOrDefault();

            var orderedPicks = new List<(int Y, int FreeAtY, double Score)>();
            if (bestTwoTier.FreeAtY > 0) orderedPicks.Add(bestTwoTier);
            if (bestFlatSky.FreeAtY > 0 && (!orderedPicks.Any(p => System.Math.Abs(p.Y - bestFlatSky.Y) <= 1)))
                orderedPicks.Add(bestFlatSky);
            if (orderedPicks.Count < 2)
            {
                foreach (var c in twoTierCandidates.Concat(flatSkyCandidates).OrderByDescending(x => x.Score))
                {
                    if (orderedPicks.Count >= 2) break;
                    if (orderedPicks.Any(p => System.Math.Abs(p.Y - c.Y) <= 1)) continue;
                    orderedPicks.Add(c);
                }
            }

            foreach (var pick in orderedPicks.OrderByDescending(x => x.Score))
            {
                if (pickedY.Add(pick.Y))
                    levels.Add((pick.Y, pick.FreeAtY));
            }
        }

        if (groundFree >= 40)
            levels.Add((minY, groundFree));

        return levels;
    }

    private static List<BoundingBox3D> SliceRegionsFromY(IReadOnlyList<BoundingBox3D> regions, int yStart)
    {
        var sliced = new List<BoundingBox3D>(regions.Count);
        foreach (var r in regions)
        {
            if (r.MaxExclusive.Y <= yStart) continue;
            int minY = System.Math.Max(r.Min.Y, yStart);
            int sizeY = r.MaxExclusive.Y - minY;
            if (sizeY > 0)
                sliced.Add(new BoundingBox3D(new GridCoord3D(r.Min.X, minY, r.Min.Z), new GridCoord3D(r.Size.X, sizeY, r.Size.Z)));
        }
        return sliced;
    }
}