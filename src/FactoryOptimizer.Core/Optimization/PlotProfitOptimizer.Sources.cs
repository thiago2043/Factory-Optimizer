using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    private sealed record SourceOutlet(MachineInstance Machine, TransportRoute Route, TransportCell[] Prefix,
        TransportCell[] Drop, GridCoord3D Shift);

    /// <summary>
    /// Eleva iterativamente extratores adicionais diretamente acima dos extratores já roteados do módulo
    /// (reaproveitando os mesmos poços verticais de queda livre) até saturar a capacidade das processadoras
    /// ou o teto da plot, mantendo equilíbrio exato de vazão e validação de simulação.
    /// </summary>
    private EvaluatedCandidate? TryAddElevatedSources(FactoryCatalog catalog, PlotProfitRequest request,
        RoutingOptions options, List<RecipeMachinePair> pairs, EvaluatedCandidate candidate, ref int evaluatedCount)
    {
        var current = candidate;
        const int maxElevationSteps = 12;
        for (int step = 1; step <= maxElevationSteps; step++)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            var next = TryAddElevatedSourcesStep(catalog, request, options, pairs, current, step, ref evaluatedCount);
            if (next is null) break;
            current = next;
        }
        return ReferenceEquals(current, candidate) ? null : current;
    }

    private EvaluatedCandidate? TryAddElevatedSourcesStep(FactoryCatalog catalog, PlotProfitRequest request,
        RoutingOptions options, List<RecipeMachinePair> pairs, EvaluatedCandidate candidate, int step, ref int evaluatedCount)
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
        var occupiedPlaceables = unit.EnumeratePlaceableOccupancy().Select(kv => kv.Key).ToHashSet();
        foreach (var anc in unit.Space.FixedAnchors.Cast<IPlaceable>())
            occupiedPlaceables.UnionWith(anc.GetOccupiedWorldVoxels());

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
                var afterPrefix = route.Cells.Skip(prefix.Length).ToArray();
                var dropOnly = afterPrefix.TakeWhile(c => c.Kind == TransportSegmentKind.FreefallDrop).ToArray();
                var tail = afterPrefix.Skip(dropOnly.Length).ToArray();
                if (prefix.Length == 0 || dropOnly.Length == 0 ||
                    prefix.Any(c => c.Kind != TransportSegmentKind.BeltOrPipe || c.Cell.Y != route.SourcePort.WorldCell.Y) ||
                    dropOnly.Any(c => c.Cell.X != dropOnly[0].Cell.X || c.Cell.Z != dropOnly[0].Cell.Z) ||
                    tail.Any(c => c.Kind is TransportSegmentKind.MachineBypass or TransportSegmentKind.TeleportJump || c.Cell.Y >= route.SourcePort.WorldCell.Y))
                    continue;
                var drop = afterPrefix;

                // Encontra o menor andar livre múltiplo da altura da mineradora acima desta instância.
                int sy = machine.Bounds.Size.Y;
                for (int dy = sy; machine.Origin.Y + dy + sy <= unit.Space.OverallBounds.MaxExclusive.Y; dy += sy)
                {
                    var shift = new GridCoord3D(0, dy, 0);
                    var shiftedBounds = new BoundingBox3D(machine.Origin + shift, machine.Bounds.Size);
                    if (!unit.Space.Contains(shiftedBounds)) break;
                    bool blocked = false;
                    for (int vx = shiftedBounds.Min.X; vx < shiftedBounds.MaxExclusive.X && !blocked; vx++)
                        for (int vy = shiftedBounds.Min.Y; vy < shiftedBounds.MaxExclusive.Y && !blocked; vy++)
                            for (int vz = shiftedBounds.Min.Z; vz < shiftedBounds.MaxExclusive.Z && !blocked; vz++)
                                if (occupiedPlaceables.Contains(new GridCoord3D(vx, vy, vz)))
                                    blocked = true;
                    if (!blocked)
                    {
                        foreach (var pc in prefix)
                        {
                            var sc = pc.Cell + shift;
                            if (!unit.Space.Contains(sc) || occupiedPlaceables.Contains(sc)) { blocked = true; break; }
                        }
                    }
                    if (!blocked)
                    {
                        outlets.Add(new SourceOutlet(machine, route, prefix, drop, shift));
                        break;
                    }
                }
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
                throughput.SoldRates.Count != candidate.SoldRates.Count)
                continue;

            // Permite também o último passo de elevação que satura 100% os consumidores downstream
            // (ex.: 5->6 minas para 2 montadoras com teto 5,333; ou 10->11 minas para 4 montadoras com teto 10,667),
            // escalando as rotas downstream pela razão real de ganho (actualScale <= scale).
            double actualScale = candidate.NetProfitPerSecond > Eps
                ? throughput.NetProfitPerSecond / candidate.NetProfitPerSecond
                : 0.0;
            bool saturatesDownstream = actualScale < scale - 1e-4;
            if (actualScale <= 1.0 + 1e-5 || actualScale > scale + 1e-4 ||
                candidate.SoldRates.Any(p => System.Math.Abs(throughput.SoldRates.GetValueOrDefault(p.Key) - p.Value * actualScale) > Eps))
                continue;

            var plan = BuildProductionPlanFromThroughput(catalog, proposed, throughput);
            if (plan.Allocations.GroupBy(a => a.RecipeId).Any(g => System.Math.Abs(g.Sum(a => a.CyclesPerSecond) -
                actualScale * production.Allocations.Where(a => a.RecipeId == g.Key).Sum(a => a.CyclesPerSecond)) > Eps))
                continue;
            if (!saturatesDownstream && proposed.Any(p => p.Key.Recipe.IsExtractionRecipe &&
                    System.Math.Abs(throughput.ActiveMachines.GetValueOrDefault(p.Key) - p.Value) > Eps))
                continue;

            // shortcut: reutiliza apenas quedas retas e testa até 16 combinações livres; outras geometrias precisam de novo roteamento.
            string suffix = $"-acima-{step}";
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
                    var shift = outlet.Shift;
                    string newMachineId = outlet.Machine.InstanceId + suffix;
                    while (layout.Placeables.ContainsKey(newMachineId)) newMachineId += "x";
                    var source = new MachineInstance(newMachineId, pair.Machine,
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
                    double activeFactor = proposed[pair] > 0
                        ? System.Math.Min(1.0, throughput.ActiveMachines.GetValueOrDefault(pair) / proposed[pair])
                        : 1.0;
                    double rate = pair.CyclesPerSec * pair.Recipe.Outputs[outlet.Route.ItemId] * activeFactor;
                    string newNetId = outlet.Route.NetId + suffix;
                    while (unit.Routes.ContainsKey(newNetId) || layout.Routes.ContainsKey(newNetId)) newNetId += "x";
                    layout.SetRoute(new TransportRoute(newNetId, outlet.Route.ItemId, outlet.Route.Channel,
                        rate, from, outlet.Route.TargetPort, cells, outlet.Route.TotalCost, customChannelId: outlet.Route.CustomChannelId));
                }
                if (!routed) continue;

                foreach (var route in unit.Routes.Values)
                {
                    if (extracted.Contains(route.ItemId))
                    {
                        // Quando o último degrau satura downstream, reduz proporcionalmente a taxa efetiva de cada extrator
                        double extRate = saturatesDownstream ? route.RequiredRatePerSecond * (actualScale / scale) : route.RequiredRatePerSecond;
                        layout.SetRoute(saturatesDownstream
                            ? new TransportRoute(route.NetId, route.ItemId, route.Channel, extRate, route.SourcePort, route.TargetPort,
                                route.Cells, route.TotalCost, route.IsDirectCoupling, route.CustomChannelId, route.PlacedObjectCount, route.Package)
                            : route);
                    }
                    else
                    {
                        layout.SetRoute(new TransportRoute(route.NetId, route.ItemId,
                            route.Channel, route.RequiredRatePerSecond * actualScale, route.SourcePort, route.TargetPort, route.Cells,
                            route.TotalCost, route.IsDirectCoupling, route.CustomChannelId, route.PlacedObjectCount, route.Package));
                    }
                }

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
                    (!saturatesDownstream && finalWaiting > initialWaiting + 1) ||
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
