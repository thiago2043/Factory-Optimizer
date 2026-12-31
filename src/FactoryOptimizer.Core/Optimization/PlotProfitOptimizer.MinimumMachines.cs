using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    private static List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)> BuildMachineMinimumTrials(
        FactoryCatalog catalog, PlotProfitRequest request, List<RecipeMachinePair> pairs,
        Dictionary<int, double> continuousCounts, RoutingOptions routing, GameRuleset ruleset,
        double buildableArea, double buildableVolume, IReadOnlyList<ActiveMachineMinimum> minimums)
    {
        var batch = new List<(Dictionary<RecipeMachinePair, int>, int, int)>();
        var grouped = continuousCounts.GroupBy(kv => pairs[kv.Key].MachineId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(entry => entry.Value).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        if (minimums.Any(rule => !grouped.ContainsKey(rule.MachineId))) return batch;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pieces = routing.TransportPieces ?? Array.Empty<TransportPieceDef>();
        double scale = minimums.Max(rule => rule.Count / grouped[rule.MachineId].Sum(entry => entry.Value));
        var main = pairs[grouped[minimums[0].MachineId][0].Key];
        foreach (double utilization in new[] { 1.0, 0.9, 0.8 })
        {
            var counts = new Dictionary<RecipeMachinePair, int>();
            foreach (var (index, amount) in continuousCounts)
            {
                var pair = pairs[index];
                counts[pair] = System.Math.Max(1, (int)System.Math.Ceiling(amount * scale * utilization - Eps));
            }
            foreach (var rule in minimums)
            {
                int missing = rule.Count - counts.Where(entry => entry.Key.MachineId == rule.MachineId).Sum(entry => entry.Value);
                if (missing > 0) counts[pairs[grouped[rule.MachineId][0].Key]] += missing;
            }
            Add(counts);

            // Receitas com os mesmos rendimentos podem ter entradas espelhadas e liberar corredores.
            var mirror = pairs.FirstOrDefault(pair => pair.MachineId == main.MachineId &&
                !counts.ContainsKey(pair) && SameThroughputRecipe(main, pair));
            if (mirror is not null && counts.GetValueOrDefault(main) >= 2)
            {
                var mixed = new Dictionary<RecipeMachinePair, int>(counts);
                mixed[mirror] = mixed[main] / 2;
                mixed[main] -= mixed[mirror];
                Add(mixed);
            }
        }
        return batch;

        void Add(Dictionary<RecipeMachinePair, int> counts)
        {
            // Retiradas laterais podem compartilhar uma linha sem dividir as consumidoras em grupos Round Robin.
            if (pieces.Any(piece => piece.TakeUnitsPerVolume > 0) &&
                counts.Keys.Any(pair => pair.Recipe.InputPositions.Count > 0))
                TryAdd(counts);
            var balanced = new Dictionary<RecipeMachinePair, int>(counts);
            ApplyBalancedRoundRobinCounts(balanced, catalog, pieces, maxGroupSize: 4);
            TryAdd(FitsConstraints(balanced) ? balanced : counts);
        }

        void TryAdd(Dictionary<RecipeMachinePair, int> counts)
        {
            if (FitsConstraints(counts) && seen.Add(BuildCountsKey(counts)))
                batch.Add((counts, 1, minimums[0].Count));
        }

        bool FitsConstraints(Dictionary<RecipeMachinePair, int> counts) =>
            IsWithinInventoryAndBudget(catalog, request, counts) &&
            counts.Sum(kv => (double)kv.Value * (ruleset.Is3D
                ? kv.Key.Machine.Size.X * (double)kv.Key.Machine.Size.Y * kv.Key.Machine.Size.Z
                : kv.Key.Machine.Size.X * (double)kv.Key.Machine.Size.Z)) <=
                    (ruleset.Is3D ? buildableVolume : buildableArea);
    }

    private EvaluatedCandidate? EvaluateMachineMinimum(
        FactoryCatalog catalog, PlotProfitRequest request, List<RecipeMachinePair> eligiblePairs,
        FactoryLayout layout, RoutingOptions routing, IReadOnlyList<ActiveMachineMinimum> minimums, int moduleCopies)
    {
        if (layout.Routes.Count == 0) return null;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        var types = minimums.Select(entry => entry.MachineId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requestedMachines = machines.Where(machine => types.Contains(machine.Definition.Id)).ToArray();

        var placedCounts = machines.GroupBy(machine => machine.Definition.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        if (machines.Any(machine => !catalog.Machines.ContainsKey(machine.Definition.Id) ||
                !request.MachineFilter.Allows(machine.Definition.Id, machine.Definition.Tags)) ||
            !IsWithinInventoryAndBudget(catalog, request, placedCounts))
            return null;

        var pairs = eligiblePairs.ToDictionary(pair => (pair.MachineId, pair.RecipeId));
        var counts = new Dictionary<RecipeMachinePair, int>();
        foreach (var machine in machines)
            foreach (string recipe in machine.AssignedRecipeIds)
            {
                if (!pairs.TryGetValue((machine.Definition.Id, recipe), out var pair)) return null;
                counts[pair] = counts.GetValueOrDefault(pair) + 1;
            }

        var sidePickupCells = layout.Routes.Values
            .Where(r => r.IsSidePickup && r.Cells.Count > 0)
            .Select(r => r.Cells[0].Cell)
            .ToHashSet();
        bool hasSidePickups = sidePickupCells.Count > 0;

        var validation = _validationPipeline.Validate(layout, routing.TransportPieces, catalog);
        if (!validation.IsValid)
        {
            if (hasSidePickups)
                OptimizationRunContext.Log($"SIDE_PICKUP_VERIFY_FAIL validation errors={validation.Errors.Count} [{string.Join("; ", validation.Errors.Take(4).Select(e => $"{e.Code}:{e.Message}"))}]");
            return null;
        }

        OptimizationRunContext.ThrowIfCancellationRequested();
        double slowestCycle = (requestedMachines.Length > 0 ? requestedMachines : machines)
            .SelectMany(machine => machine.AssignedRecipeIds.Select(recipe =>
                1.0 / catalog.Recipes[recipe].CyclesPerSecond(machine.Definition, 1)))
            .DefaultIfEmpty(1).Max();
        var (before, after) = TransportTimeline.MeasureProduction(layout, catalog, slowestCycle);
        long maxVolumeUnits = System.Math.Max(1L, catalog.TransportPieces.Values
            .Select(piece => (long)piece.StackSize)
            .DefaultIfEmpty(1L)
            .Max());
        int trunkCount = !hasSidePickups
            ? 1
            : System.Math.Max(1, layout.Routes.Values.Count(r => !r.IsSidePickup && r.Cells.Any(c => sidePickupCells.Contains(c.Cell))));
        int sidePickupConsumerCount = !hasSidePickups
            ? 0
            : layout.Routes.Values.Where(r => r.IsSidePickup)
                .SelectMany(r => layout.GetPlaceableIdsAt(r.TargetPort.WorldCell))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
        int busGroups = System.Math.Max(1, System.Math.Max((trunkCount + 1) / 2, (sidePickupConsumerCount + 10) / 11));
        long waitTolerance = 2 * maxVolumeUnits * busGroups;
        long waitBefore = before.Machines.Sum(machine => machine.WaitingUnitsOutside);
        long waitAfter = after.Machines.Sum(machine => machine.WaitingUnitsOutside);
        bool wrongItem = after.Machines.Any(machine => machine.WrongItemAtFront);
        // Mede a estabilidade da fila em unidades (não em volumes), pois volumes iniciais empilhados
        // podem ser substituídos em regime permanente por sobras menores com o mesmo total de unidades.
        if (before.Truncated || after.Truncated || wrongItem || waitAfter > waitBefore + waitTolerance)
        {
            if (hasSidePickups)
            {
                var beforeWaitByMachine = before.Machines.ToDictionary(m => m.MachineId, m => m.WaitingUnitsOutside, StringComparer.OrdinalIgnoreCase);
                var topWait = after.Machines
                    .Where(m => m.WaitingUnitsOutside > 0)
                    .OrderByDescending(m => m.WaitingUnitsOutside - beforeWaitByMachine.GetValueOrDefault(m.MachineId))
                    .ThenByDescending(m => m.WaitingUnitsOutside)
                    .Take(6)
                    .Select(m => $"{m.MachineId}:{beforeWaitByMachine.GetValueOrDefault(m.MachineId)}->{m.WaitingUnitsOutside}");
                var rateByItem = after.Deliveries
                    .GroupBy(d => d.ItemId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => $"{g.Key}={g.Sum(d => d.Units) / System.Math.Max(1e-6, after.Seconds):0.##}/s");
                OptimizationRunContext.Log($"SIDE_PICKUP_VERIFY_FAIL timeline beforeTrunc={before.Truncated} afterTrunc={after.Truncated} wrong={wrongItem} waitBefore={waitBefore} waitAfter={waitAfter} cap={waitBefore + waitTolerance} top=[{string.Join(", ", topWait)}] rates=[{string.Join(", ", rateByItem)}]");
            }
            return null;
        }

        var minimumPorts = requestedMachines.SelectMany(machine => machine.GetExternalPorts()
                .Where(port => port.Definition.Direction != PortDirection.Input)
                .Select(port => (port.Key, machine.InstanceId)))
            .ToLookup(entry => entry.Key, entry => entry.InstanceId);
        var sellers = layout.Space.FixedAnchors.Where(anchor => anchor.Kind == FixedAnchorKind.SellZone)
            .SelectMany(anchor => anchor.GetExternalPorts()).Select(port => port.Key).ToHashSet();
        var suppliers = layout.Space.FixedAnchors.Where(anchor => anchor.Kind == FixedAnchorKind.InputSource)
            .SelectMany(anchor => anchor.GetExternalPorts()).Select(port => port.Key).ToHashSet();

        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sales = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var imports = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var delivery in after.Deliveries)
        {
            if (delivery.Units <= 0 || !layout.Routes.TryGetValue(delivery.RouteId, out var route)) continue;
            if (delivery.ProducedByRecipe) active.UnionWith(minimumPorts[route.SourcePort.Key]);

            // Um item cadastrado como embalagem é vendido por volume. Uma pilha variável vende suas unidades.
            double quantity = catalog.Items.GetValueOrDefault(route.ItemId)?.Package is null
                ? delivery.Units : delivery.Volumes;
            if (delivery.ProducedByRecipe && sellers.Contains(route.TargetPort.Key))
                sales[route.ItemId] = sales.GetValueOrDefault(route.ItemId) + quantity / after.Seconds;
            if (suppliers.Contains(route.SourcePort.Key))
                imports[route.ItemId] = imports.GetValueOrDefault(route.ItemId) + quantity / after.Seconds;
        }
        var activeByType = requestedMachines.Where(machine => active.Contains(machine.InstanceId))
            .GroupBy(machine => machine.Definition.Id)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        if (sales.Count == 0 || minimums.Any(rule => activeByType.GetValueOrDefault(rule.MachineId) < rule.Count))
            return null;
        var confirmed = activeByType.Select(entry => new ActiveMachineMinimum(entry.Key, entry.Value)).ToArray();

        var throughput = SolveFixedMachineThroughputLp(catalog, request, counts, layout.Space, sales, imports);
        if (!throughput.Success || throughput.NetProfitPerSecond <= Eps) return null;
        var (_, machineCost) = ComputePurchaseBreakdown(catalog, request, placedCounts);
        double infrastructureCost = ComputeInfrastructureCost(catalog, request, layout, routing);
        if (request.CashBudget is { } budget && machineCost + infrastructureCost > budget + Eps) return null;

        var instances = machines.SelectMany(machine => machine.AssignedRecipeIds.Select(recipe => (recipe, machine)))
            .GroupBy(entry => entry.recipe, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<MachineInstance>)group.Select(entry => entry.machine).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var plan = BuildProductionPlanFromThroughput(catalog, counts, throughput, placedCounts);
        var placement = new PlacementResult(layout, instances, [], 0, 0, 0, moduleTileCount: moduleCopies);
        var routes = new RoutingResult(0, 0, layout.Routes.Values.ToArray(), []);
        if (minimums.Count > 0)
            OptimizationRunContext.Log($"MINIMUM_VERIFIED [{string.Join(", ", confirmed.Select(entry => $"{entry.MachineId}={entry.Count}"))}] profit={throughput.NetProfitPerSecond * 60:0.##}/min");
        else
            OptimizationRunContext.Log($"SIDE_PICKUP_BUS_VERIFIED machines={machines.Length} profit={throughput.NetProfitPerSecond * 60:0.##}/min");
        return new EvaluatedCandidate(new FullOptimizationReport(plan, placement, routes, validation), throughput.SoldRates,
            throughput.MachineUtilization, throughput.NetProfitPerSecond, moduleCopies, infrastructureCost, machineCost, confirmed);
    }
}


