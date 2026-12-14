using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public static class FlowPortMatcher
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
            var cycles = EstimateCycles(result.Routes);
            if (!cycles.Any(pair => pair.Value > usedCycles.GetValueOrDefault(pair.Key, 1))) break;
            var (refinedNets, refinedNotes) = BuildRouteNets(catalog, plan, instancesByRecipe, layout.Space,
                options.MaxChannelRatePerCell, layout, cycles, includeSurplus);
            var refined = router.RouteAll(layout, refinedNets, options);
            var confirmed = EstimateCycles(refined.Routes);
            if (refined.FailedNetIds.Count > result.FailedNetIds.Count || refined.RemainingConflicts > result.RemainingConflicts ||
                refinedNotes.Count > notes.Count || cycles.Any(pair => confirmed.GetValueOrDefault(pair.Key, 1) < pair.Value))
                break;
            result = refined;
            notes = refinedNotes;
            usedCycles = cycles;
        }
        return (result, notes);

        Dictionary<string, int> EstimateCycles(IReadOnlyList<TransportRoute> routes)
        {
            var byTarget = routes.ToLookup(route => (route.TargetPort.WorldCell, route.TargetPort.WorldFace, route.TargetPort.Definition.Id));
            var estimates = new Dictionary<string, int>();
            foreach (var recipe in grouped)
            {
                var ingredient = recipe.Inputs.Single();
                int cycles = instancesByRecipe[recipe.Id].Select(machine => machine.GetExternalPorts()
                    .SelectMany(port => byTarget[(port.WorldCell, port.WorldFace, port.Definition.Id)])
                    .Where(route => TagSet.MatchesReference(route.ItemId, catalog.Items.GetValueOrDefault(route.ItemId)?.Tags ?? TagSet.Empty, ingredient.Key))
                    .Select(route => ArrivesIntact(route) ? route.ArrivalUnitsPerVolume / (int)ingredient.Value : 1)
                    .DefaultIfEmpty(1).Min()).DefaultIfEmpty(1).Min();
                if (cycles > 1) estimates.Add(recipe.Id, cycles);
            }
            return estimates;
        }

        bool ArrivesIntact(TransportRoute route) =>
            (route.Package is null || route.Package.ItemId == route.ItemId) &&
            !route.Cells.Any(cell => cell.Kind == TransportSegmentKind.MachineBypass &&
                cell.PieceId is { } id && cell.MachineEntryPortId is { } input &&
                layout.Placeables.GetValueOrDefault(id) is MachineInstance machine &&
                machine.Definition.InputPaths.GetValueOrDefault(input)?.TakeUnitsPerVolume > 0);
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
                    TargetPortOptions: targetOptions));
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

            if (sourcePriorities is not null && outputPortId is null && machine.Definition.OutputPriority.Count > 0)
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
}