using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    private sealed record SourceOutlet(MachineInstance Machine, TransportRoute Route, TransportCell[] Prefix,
        TransportCell[] Drop);

    private EvaluatedCandidate? TryAddElevatedSources(FactoryCatalog catalog, PlotProfitRequest request,
        RoutingOptions options, List<RecipeMachinePair> pairs, EvaluatedCandidate candidate, ref int evaluatedCount)
    {
        var unit = candidate.Report.Layout!;
        var production = candidate.Report.Production;
        if (!unit.Ruleset.SupportsFreefall || production.RawMaterialRates.Count > 0 || production.SurplusRates.Count > 0 ||
            unit.Routes.Values.Any(r => r.SourceUnitsPerVolume != 1 || r.Cells.Any(c => c.Kind == TransportSegmentKind.MachineBypass)))
            return null;

        var pairsByAllocation = pairs.ToDictionary(p => (p.RecipeId, p.MachineId));
        var counts = production.Allocations.ToDictionary(a => pairsByAllocation[(a.RecipeId, a.MachineId)], a => a.RoundedMachines);
        var sources = production.Allocations.Where(a => catalog.Recipes[a.RecipeId].IsExtractionRecipe).ToArray();
        if (sources.Length == 0 || sources.Any(a => a.OutputRates.Count != 1 ||
            System.Math.Abs(a.ExactMachines - a.RoundedMachines) > Eps) ||
            sources.Select(a => a.OutputRates.Keys.Single()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Length)
            return null;

        var extracted = sources.Select(a => a.OutputRates.Keys.Single()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (extracted.Any(TagSet.IsReferenceSelector) ||
            production.Allocations.Any(a => !catalog.Recipes[a.RecipeId].IsExtractionRecipe &&
                a.OutputRates.Keys.Any(extracted.Contains)))
            return null;

        var allMachines = unit.Placeables.Values.OfType<MachineInstance>().ToArray();
        var sourceOutlets = new SourceOutlet[sources.Length][];
        var sourceVariants = new RecipeMachinePair[sources.Length][];
        for (int i = 0; i < sources.Length; i++)
        {
            var allocation = sources[i];
            var pair = pairsByAllocation[(allocation.RecipeId, allocation.MachineId)];
            sourceVariants[i] = pairs.Where(p => p.RecipeId == pair.RecipeId && p.Machine.Size == pair.Machine.Size).ToArray();
            var outlets = new List<SourceOutlet>();
            foreach (var machine in allMachines.Where(m => m.Definition.Id == pair.MachineId && m.AssignedRecipeId == pair.RecipeId))
            {
                var keys = machine.GetExternalPorts().Select(p => p.Key).ToHashSet();
                var routes = unit.Routes.Values.Where(r => keys.Contains(r.SourcePort.Key)).ToArray();
                if (routes.Length != 1 || !pair.Recipe.Outputs.ContainsKey(routes[0].ItemId)) continue;
                var route = routes[0];
                var prefix = route.Cells.TakeWhile(c => c.Kind != TransportSegmentKind.FreefallDrop).ToArray();
                var drop = route.Cells.Skip(prefix.Length).ToArray();
                if (prefix.Length == 0 || drop.Length == 0 || prefix.Any(c =>
                    c.Kind != TransportSegmentKind.BeltOrPipe || c.Cell.Y != route.SourcePort.WorldCell.Y) ||
                    drop.Any(c => c.Kind != TransportSegmentKind.FreefallDrop ||
                        c.Cell.X != drop[0].Cell.X || c.Cell.Z != drop[0].Cell.Z))
                    continue;
                outlets.Add(new SourceOutlet(machine, route, prefix, drop));
            }
            if (outlets.Count == 0) return null;
            sourceOutlets[i] = outlets.ToArray();
        }

        foreach (var variant in sourceVariants[0].OrderByDescending(p => p.CyclesPerSec))
        {
            double scale = 1.0 + variant.CyclesPerSec / sources[0].CyclesPerSecond;
            var added = sourceVariants.Select((choices, i) => choices.FirstOrDefault(p =>
                System.Math.Abs(p.CyclesPerSec / sources[i].CyclesPerSecond - (scale - 1)) <= Eps)).ToArray();
            if (added.Any(p => p is null)) continue;

            var proposed = new Dictionary<RecipeMachinePair, int>(counts);
            foreach (var pair in added)
                proposed[pair!] = proposed.GetValueOrDefault(pair!) + 1;
            if (!IsWithinInventoryAndBudget(catalog, request, proposed)) continue;

            var throughput = SolveFixedMachineThroughputLp(catalog, request, proposed, unit.Space);
            if (!throughput.Success || throughput.RawRates.Count > 0 || throughput.SurplusRates.Count > 0 ||
                throughput.NetProfitPerSecond <= candidate.NetProfitPerSecond + Eps ||
                throughput.SoldRates.Count != candidate.SoldRates.Count ||
                candidate.SoldRates.Any(p => System.Math.Abs(throughput.SoldRates.GetValueOrDefault(p.Key) - p.Value * scale) > Eps))
                continue;

            var plan = BuildProductionPlanFromThroughput(proposed, throughput);
            if (plan.Allocations.GroupBy(a => a.RecipeId).Any(g => System.Math.Abs(g.Sum(a => a.CyclesPerSecond) -
                scale * production.Allocations.Where(a => a.RecipeId == g.Key).Sum(a => a.CyclesPerSecond)) > Eps) ||
                proposed.Any(p => p.Key.Recipe.IsExtractionRecipe &&
                    System.Math.Abs(throughput.ActiveMachines.GetValueOrDefault(p.Key) - p.Value) > Eps))
                continue;

            // shortcut: reutiliza apenas quedas retas e testa até 16 posições; outras geometrias precisam de novo roteamento.
            for (int attempt = 0; attempt < 16; attempt++)
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                int choice = attempt;
                var picked = new SourceOutlet[sources.Length];
                for (int i = 0; i < sources.Length; i++)
                {
                    picked[i] = sourceOutlets[i][choice % sourceOutlets[i].Length];
                    choice /= sourceOutlets[i].Length;
                }
                if (choice != 0) break;

                var layout = new FactoryLayout(unit.Space, unit.Ruleset, unit.Physics);
                foreach (var machine in allMachines) layout.AddPlaceable(machine);
                bool routed = true;
                for (int i = 0; i < sources.Length; i++)
                {
                    var outlet = picked[i];
                    var pair = added[i]!;
                    var shift = new GridCoord3D(0, outlet.Machine.Bounds.Size.Y, 0);
                    var source = new MachineInstance(outlet.Machine.InstanceId + "-acima", pair.Machine,
                        outlet.Machine.Origin + shift, outlet.Machine.RotationQuarterTurns, pair.RecipeId);
                    var from = source.GetExternalPorts().FirstOrDefault(p => p.Definition.Id == outlet.Route.SourcePort.Definition.Id);
                    if (from.Definition is null || from.WorldCell != outlet.Route.SourcePort.WorldCell + shift ||
                        from.WorldFace != outlet.Route.SourcePort.WorldFace || !unit.Space.Contains(source.Bounds))
                    {
                        routed = false;
                        break;
                    }
                    layout.AddPlaceable(source);

                    var cells = outlet.Prefix.Select(c => c with
                        { Cell = c.Cell + shift, PieceOrigin = c.PieceOrigin + shift, PieceEntryCell = c.PieceEntryCell + shift })
                        .Concat(Enumerable.Range(1, shift.Y).Reverse().Select(y => outlet.Drop[0] with
                            { Cell = outlet.Drop[0].Cell.Step(Direction3D.Up, y) }))
                        .Concat(outlet.Drop).ToArray();
                    double rate = pair.CyclesPerSec * pair.Recipe.Outputs[outlet.Route.ItemId];
                    layout.SetRoute(new TransportRoute(outlet.Route.NetId + "-acima", outlet.Route.ItemId, outlet.Route.Channel,
                        rate, from, outlet.Route.TargetPort, cells, outlet.Route.TotalCost, customChannelId: outlet.Route.CustomChannelId));
                }
                if (!routed) continue;

                foreach (var route in unit.Routes.Values)
                    layout.SetRoute(extracted.Contains(route.ItemId) ? route : new TransportRoute(route.NetId, route.ItemId,
                        route.Channel, route.RequiredRatePerSecond * scale, route.SourcePort, route.TargetPort, route.Cells,
                        route.TotalCost, route.IsDirectCoupling, route.CustomChannelId, route.PlacedObjectCount, route.Package));

                evaluatedCount++;
                var validation = _validationPipeline.Validate(layout, options.TransportPieces, catalog);
                if (!validation.IsValid)
                {
                    OptimizationRunContext.Log($"ELEVATED_SOURCES_INVALID {string.Join(", ", validation.Errors.Take(3).Select(e => e.Code))}");
                    continue;
                }
                const double warmupSeconds = 120;
                const double sampleSeconds = 480;
                var warmup = TransportTimeline.Run(layout, catalog, seconds: warmupSeconds);
                var simulation = TransportTimeline.Run(layout, catalog, seconds: warmupSeconds + sampleSeconds);
                var sales = layout.Routes.Values.Where(r => layout.Space.FixedAnchors.Any(a =>
                    a.Kind == FixedAnchorKind.SellZone && a.Bounds.Contains(r.TargetPort.WorldCell))).ToArray();
                var initial = warmup.Deliveries.ToDictionary(d => d.RouteId, d => d.Units);
                var delivered = simulation.Deliveries.ToDictionary(d => d.RouteId, d => d.Units);
                int initialWaiting = warmup.Machines.Sum(m => m.WaitingOutside);
                int finalWaiting = simulation.Machines.Sum(m => m.WaitingOutside);
                if (sales.Length == 0 || warmup.Truncated || simulation.Truncated || simulation.Machines.Any(m => m.WrongItemAtFront) ||
                    finalWaiting > initialWaiting + 1 ||
                    sales.Any(r => delivered.GetValueOrDefault(r.NetId) - initial.GetValueOrDefault(r.NetId) <
                        r.RequiredRatePerSecond * sampleSeconds - 1))
                {
                    OptimizationRunContext.Log($"ELEVATED_SOURCES_FLOW_REJECTED waiting={initialWaiting}->{finalWaiting} " +
                        $"sales=[{string.Join(", ", sales.Select(r => $"{r.ItemId}:{(delivered.GetValueOrDefault(r.NetId) - initial.GetValueOrDefault(r.NetId)) / sampleSeconds:0.###}/{r.RequiredRatePerSecond:0.###}"))}]");
                    continue;
                }

                var (_, machinesCost) = ComputePurchaseBreakdown(catalog, request, plan.RoundedMachinesByType);
                double infrastructure = ComputeInfrastructureCost(catalog, request, layout, options);
                if (request.CashBudget is { } budget && machinesCost + infrastructure > budget + Eps) continue;

                var instances = layout.Placeables.Values.OfType<MachineInstance>()
                    .SelectMany(m => m.AssignedRecipeIds.Select(id => (Id: id, Machine: m)))
                    .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<MachineInstance>)g.Select(p => p.Machine).ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                var placement = new PlacementResult(layout, instances, [], 0.0, 0.0, 0);
                var routing = new RoutingResult(0, 0, layout.Routes.Values.ToArray(), [], candidate.Report.Routing!.JunctionCells);
                var report = new FullOptimizationReport(plan, placement, routing, validation);
                OptimizationRunContext.Log($"ELEVATED_SOURCES scale={scale:0.###} profit=${plan.NetProfitPerSecond * 60:N1}/min");
                return new EvaluatedCandidate(report, throughput.SoldRates, throughput.MachineUtilization,
                    plan.NetProfitPerSecond, candidate.ModuleCopies, infrastructure, machinesCost);
            }
        }
        return null;
    }
}
