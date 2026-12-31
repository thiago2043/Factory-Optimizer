using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    /// <summary>
    /// Testa automaticamente o empacotamento em camadas para cadeias lineares 3D
    /// (<c>Extratoras em decks -&gt; P1 -&gt; ... -&gt; Pk -&gt; SellZone</c>), usando empilhadores
    /// pré-processador quando o catálogo preserva pilhas nas receitas intermediárias.
    /// Só aceita layouts validados em <see cref="LayoutValidationPipeline"/> e <see cref="TransportTimeline"/>.
    /// </summary>
    private EvaluatedCandidate? TryEvaluateLayeredLinearChain(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        Dictionary<int, double> continuousCounts,
        string[] soldItems,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        double incumbentProfitPerSecond,
        ref int evaluatedCount)
    {
        if (InResidualPass.Value || !ruleset.Is3D || !ruleset.SupportsFreefall ||
            ruleset is Voxel3DRuleset { RequireGroundOrSupport: true })
            return null;

        var probeAllocs = new List<RecipeAllocation>();
        var exactByMachine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var roundedByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var contByPair = new Dictionary<RecipeMachinePair, double>();

        foreach (var (idx, cont) in continuousCounts)
        {
            if (cont <= Eps) continue;
            var pair = pairs[idx];
            contByPair[pair] = cont;
            int rounded = System.Math.Max(1, (int)System.Math.Ceiling(cont - 1e-6));
            double cycles = cont * pair.CyclesPerSec;
            var inputs = pair.Recipe.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            var outputs = pair.Recipe.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            probeAllocs.Add(new RecipeAllocation(pair.RecipeId, pair.MachineId, cont, rounded, cycles, 0, 0, inputs, outputs));
            exactByMachine[pair.MachineId] = exactByMachine.GetValueOrDefault(pair.MachineId) + cont;
            roundedByMachine[pair.MachineId] = roundedByMachine.GetValueOrDefault(pair.MachineId) + rounded;
        }
        if (probeAllocs.Count < 2) return null;

        var emptyRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targetRates = soldItems.ToDictionary(id => id, _ => 1.0, StringComparer.OrdinalIgnoreCase);
        var probeFlows = ProductionFlows.Build(probeAllocs, emptyRates, targetRates, emptyRates, Eps, null, catalog);
        var probePlan = new ProductionPlan(
            ProductionSolveStatus.Optimal, "Sonda de cadeia linear em camadas", 0, probeAllocs,
            exactByMachine, roundedByMachine, emptyRates, emptyRates, probeFlows, 0, 0, 0,
            targetRates: targetRates);

        var allowedRecipes = pairs.Select(p => p.RecipeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var geom = LinearDeckChainPlacer.TryAnalyze(catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes, effectivePhysics);
        if (geom is null || geom.ExtractorRecipeIds.Count == 0)
        {
            var fanoutWinner = TryEvaluateLinearFanoutChain(
                catalog, request, pairs, probePlan, contByPair, buildSpace, ruleset, pOpt, rOpt,
                effectivePhysics, allowedRecipes, incumbentProfitPerSecond, ref evaluatedCount);
            if (fanoutWinner is not null)
                return fanoutWinner;

            OptimizationRunContext.Log($"LAYERED_SKIP analyze_null focus={request.FocusItemId ?? "(livre)"}");
            return null;
        }

        var extPair = contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, geom.ExtractorRecipeIds[0], StringComparison.OrdinalIgnoreCase));
        if (extPair is null) return null;

        var stagePairs = geom.Stages.Select(s => contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, s.Alloc.RecipeId, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (stagePairs.Any(p => p is null)) return null;

        int GetHardCap(string machineId)
        {
            int cap = int.MaxValue;
            if (catalog.Machines.TryGetValue(machineId, out var md) && md.MaxCountPerPlot.HasValue)
                cap = System.Math.Min(cap, md.MaxCountPerPlot.Value);
            if (request.InventoryOnly)
                cap = System.Math.Min(cap, request.MachineInventory.GetValueOrDefault(machineId, 0));
            return cap;
        }

        // Calcula o maior número de extratoras respeitando deck, inventário, orçamento, limite total e energia.
        int maxExt = System.Math.Min(geom.MaxExtractors, GetHardCap(extPair.MachineId));
        foreach (var sp in stagePairs)
        {
            int cap = GetHardCap(sp!.MachineId);
            if (cap == int.MaxValue) continue;
            double allowed = System.Math.Floor(cap * geom.EffectiveChainRatePerSecond / geom.ExtractorUnitRatePerSecond + 1e-6);
            if (allowed < maxExt) maxExt = (int)allowed;
        }

        Dictionary<RecipeMachinePair, int> MakeCounts(int ext, int chains)
        {
            var dict = new Dictionary<RecipeMachinePair, int> { [extPair] = ext };
            foreach (var sp in stagePairs)
                dict[sp!] = dict.GetValueOrDefault(sp!) + chains;
            return dict;
        }

        int chainsNeeded = ChainsFor(geom, maxExt);
        while (maxExt >= 1 && !Fits(MakeCounts(maxExt, chainsNeeded)))
        {
            maxExt--;
            chainsNeeded = ChainsFor(geom, maxExt);
        }
        if (maxExt < 1) return null;

        var layeredPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var layeredRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var runCtrl = OptimizationRunContext.Current;
        using var layeredWork = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;

        EvaluatedCandidate? sectorWinner = null;
        if (pOpt.UseRepeatableModules && buildSpace.FixedAnchors.All(anchor => anchor.IsAutoPlaced))
        {
            var regions = SidePickupBusPlacer.DecomposeIntoDisjointBoxes(buildSpace);
            if (regions.Count == 1 && chainsNeeded > 1)
            {
                var region = regions[0];
                regions = (region.Size.X >= 48 && region.Size.Z >= 48 && chainsNeeded >= 4
                    ? SidePickupBusPlacer.SplitRegion2D(region, 2, 2)
                    : SidePickupBusPlacer.SplitRegion(region, alongX: region.Size.X >= region.Size.Z)).ToList();
            }

            if (regions.Count > 1)
            {
                var layout = new FactoryLayout(buildSpace.WithoutAutoPlacedAnchors(), ruleset, effectivePhysics);
                var reusable = new Dictionary<(GridCoord3D SectorSize, int Extractors, int Chains), FactoryLayout?>();
                int extractors = 0;
                int chains = 0;
                int copies = 0;
                foreach (var region in regions.OrderByDescending(region => region.Volume))
                {
                    OptimizationRunContext.ThrowIfCancellationRequested();
                    if (extractors == maxExt || copies == request.MaxModuleCopiesToSearch) break;
                    var sector = new BuildSpace([region], buildSpace.BlockedRegions.Where(region.Intersects),
                        buildSpace.FixedAnchors, buildSpace.Platforms);
                    var local = LinearDeckChainPlacer.TryAnalyze(catalog, probePlan, sector, ruleset, layeredRouting,
                        allowedRecipes, effectivePhysics);
                    if (local is null) continue;

                    int available = System.Math.Min(local.MaxExtractors, maxExt - extractors);
                    while (available > 0 && !Fits(MakeCounts(extractors + available, chains + ChainsFor(local, available))))
                        available--;

                    // O encaixe da fileira lateral pode falhar no roteamento. Preserve as baías regulares nesse caso.
                    foreach (int count in new[] { available, System.Math.Min(available, local.RegularExtractorCapacity) }
                        .Distinct().Where(count => count > 0))
                    {
                        int localChains = ChainsFor(local, count);
                        var key = (region.Size, count, localChains);
                        bool canReuse = sector.BlockedRegions.Count == 0;
                        if (!canReuse || !reusable.TryGetValue(key, out var unit))
                        {
                            evaluatedCount++;
                            OptimizationRunContext.Log($"LAYERED_SECTOR origin={region.Min} size={region.Size} ext={count} chains={localChains}");
                            unit = LinearDeckChainPlacer.TryBuild(catalog, probePlan, sector, ruleset, layeredPlacement,
                                layeredRouting, _routingSolver, count, localChains, local)?.Layout;
                            if (canReuse) reusable.Add(key, unit);
                        }
                        if (unit is null) continue;

                        // Preserve a orientação das peças copiadas. Teste as prioridades também na fronteira dos setores.
                        var combined = AddTranslatedModule(unit, layout, region.Min - unit.Space.OverallBounds.Min, copies + 1);
                        if (!_validationPipeline.Validate(combined, layeredRouting.TransportPieces, catalog).IsValid) continue;

                        if (request.CashBudget is { } budget)
                        {
                            var placedCounts = combined.Placeables.Values.OfType<MachineInstance>()
                                .GroupBy(machine => machine.Definition.Id, StringComparer.OrdinalIgnoreCase)
                                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
                            var (_, machineCost) = ComputePurchaseBreakdown(catalog, request, placedCounts);
                            if (machineCost + ComputeInfrastructureCost(catalog, request, combined, layeredRouting) > budget + Eps)
                                continue;
                        }

                        layout = combined;
                        extractors += count;
                        chains += localChains;
                        copies++;
                        break;
                    }
                }

                if (copies > 0)
                {
                    sectorWinner = EvaluateMachineMinimum(catalog, request, pairs, layout, layeredRouting,
                        request.MinimumActiveMachines, moduleCopies: copies);
                    if (sectorWinner is not null)
                        OptimizationRunContext.Log($"LAYERED_SECTORS_VERIFIED sectors={copies} ext={extractors} profit={sectorWinner.NetProfitPerSecond * 60:0.##}/min");
                }
            }
        }

        int ChainsFor(LayeredChainGeometry geometry, int count) =>
            System.Math.Max(1, (int)System.Math.Ceiling(
                count * geometry.ExtractorUnitRatePerSecond / geometry.EffectiveChainRatePerSecond - 1e-6));

        bool Fits(Dictionary<RecipeMachinePair, int> counts) => IsWithinInventoryAndBudget(catalog, request, counts) &&
            (!request.MaxTotalPower.HasValue || counts.Sum(entry =>
                entry.Value * (entry.Key.Machine.PowerUsage + entry.Key.Recipe.ExtraPower)) <= request.MaxTotalPower.Value + Eps);

        double floor = System.Math.Max(incumbentProfitPerSecond, sectorWinner?.NetProfitPerSecond ?? 0);
        foreach (int count in new[] { maxExt, System.Math.Min(maxExt, geom.RegularExtractorCapacity) }
            .Distinct().Where(count => count > 0))
        {
            int trialChains = ChainsFor(geom, count);
            var trialCounts = MakeCounts(count, trialChains);
            var tp = SolveFixedMachineThroughputLp(catalog, request, trialCounts, buildSpace);
            if (!tp.Success || tp.NetProfitPerSecond <= floor + System.Math.Max(Eps, floor * 1e-10))
                continue;

            OptimizationRunContext.Log($"LAYERED_TRY focus={request.FocusItemId ?? "(livre)"} ext={count} chains={trialChains} stack={geom.UsesPreStacking} est=${tp.NetProfitPerSecond * 60:N1}/min");
            var built = LinearDeckChainPlacer.TryBuild(catalog, probePlan, buildSpace, ruleset, layeredPlacement,
                layeredRouting, _routingSolver, count, trialChains, geom);
            if (built is null) continue;

            evaluatedCount++;
            var val = _validationPipeline.Validate(built.Layout, layeredRouting.TransportPieces, catalog);
            if (!val.IsValid)
            {
                OptimizationRunContext.Log($"LAYERED_REJECT validation errors={val.Errors.Count} [{string.Join("; ", val.Errors.Take(5).Select(e => $"{e.Code}:{e.Message}"))}]");
                continue;
            }
            var verified = EvaluateMachineMinimum(catalog, request, pairs, built.Layout,
                layeredRouting, request.MinimumActiveMachines, moduleCopies: 1);
            if (verified is not null && verified.NetProfitPerSecond > floor + Eps)
            {
                OptimizationRunContext.Log($"LAYERED_VERIFIED machines={built.Layout.Placeables.Count} profit={verified.NetProfitPerSecond * 60:0.##}/min");
                return verified;
            }

            if (verified is null)
            {
                double slow = built.Layout.Placeables.Values.OfType<MachineInstance>()
                    .SelectMany(m => m.AssignedRecipeIds.Select(r => 1.0 / catalog.Recipes[r].CyclesPerSecond(m.Definition, 1)))
                    .DefaultIfEmpty(1).Max();
                var (b, a) = TransportTimeline.MeasureProduction(built.Layout, catalog, slow);
                OptimizationRunContext.Log($"LAYERED_REJECT timeline beforeTrunc={b.Truncated} afterTrunc={a.Truncated} wrong={a.Machines.Any(m => m.WrongItemAtFront)} wait={b.Machines.Sum(m => m.WaitingUnitsOutside)}->{a.Machines.Sum(m => m.WaitingUnitsOutside)} machines={built.Layout.Placeables.Count} routes={built.Layout.Routes.Count}");
            }
            else
            {
                OptimizationRunContext.Log($"LAYERED_REJECT profit={verified.NetProfitPerSecond * 60:0.##}/min <= {floor * 60:0.##}/min");
            }
        }
        return sectorWinner ?? TryEvaluateLinearFanoutChain(
            catalog, request, pairs, probePlan, contByPair, buildSpace, ruleset, pOpt, rOpt,
            effectivePhysics, allowedRecipes, incumbentProfitPerSecond, ref evaluatedCount);
    }

    /// <summary>
    /// Testa automaticamente cadeias lineares com estágios rápidos preservadores de pilha seguidos
    /// por um banco de consumidoras lentas de 1 entrada alimentadas por retiradas laterais em tronco único.
    /// Reutiliza decomposição multi-setor com cache e validação integral na timeline estacionária.
    /// </summary>
    private EvaluatedCandidate? TryEvaluateLinearFanoutChain(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        ProductionPlan probePlan,
        Dictionary<RecipeMachinePair, double> contByPair,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        IReadOnlySet<string> allowedRecipes,
        double incumbentProfitPerSecond,
        ref int evaluatedCount)
    {
        if (rOpt.TransportPieces?.Any(p => p.TakeUnitsPerVolume > 0) != true)
            return null;

        var rawChain = LinearDeckChainPlacer.TryExtractLinearChain(catalog, probePlan, allowedRecipes);
        if (rawChain is null || rawChain.Value.Stages.Count < 2)
            return null;

        var consAlloc = rawChain.Value.Stages[^1].Alloc;
        var lpConsPair = contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, consAlloc.RecipeId, StringComparison.OrdinalIgnoreCase));
        if (lpConsPair is null)
            return null;

        // Testa também a variante elegível mais rápida da receita consumidora (ex.: quando o LP escolheu
        // uma versão mais lenta por menor custo unitário, limitando a vazão por área ocupada).
        var consVariants = new List<RecipeMachinePair>();
        var fastestCons = pairs
            .Where(p => string.Equals(p.RecipeId, consAlloc.RecipeId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.CyclesPerSec)
            .FirstOrDefault();
        if (fastestCons is not null)
            consVariants.Add(fastestCons);
        if (consVariants.All(v => !string.Equals(v.MachineId, lpConsPair.MachineId, StringComparison.OrdinalIgnoreCase)))
            consVariants.Add(lpConsPair);

        EvaluatedCandidate? bestVariant = null;
        double currentFloor = incumbentProfitPerSecond;
        foreach (var candidateCons in consVariants)
        {
            var variantPlan = string.Equals(candidateCons.MachineId, consAlloc.MachineId, StringComparison.OrdinalIgnoreCase)
                ? probePlan
                : SubstituteConsumerMachine(catalog, probePlan, consAlloc.RecipeId, candidateCons);

            var winner = TryEvaluateLinearFanoutChainVariant(
                catalog, request, pairs, variantPlan, contByPair, candidateCons, buildSpace, ruleset, pOpt, rOpt,
                effectivePhysics, allowedRecipes, currentFloor, ref evaluatedCount);
            if (winner is not null && winner.IsBetterThan(bestVariant))
            {
                bestVariant = winner;
                currentFloor = System.Math.Max(currentFloor, winner.NetProfitPerSecond);
            }
        }
        return bestVariant;
    }

    private static ProductionPlan SubstituteConsumerMachine(
        FactoryCatalog catalog,
        ProductionPlan basePlan,
        string recipeId,
        RecipeMachinePair replacement)
    {
        var allocs = new List<RecipeAllocation>(basePlan.Allocations.Count);
        var exactByMachine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var roundedByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var a in basePlan.Allocations)
        {
            var next = a;
            if (string.Equals(a.RecipeId, recipeId, StringComparison.OrdinalIgnoreCase))
            {
                double cycles = a.ExactMachines * replacement.CyclesPerSec;
                var inputs = replacement.Recipe.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
                var outputs = replacement.Recipe.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
                next = new RecipeAllocation(a.RecipeId, replacement.MachineId, a.ExactMachines, a.RoundedMachines, cycles, 0, 0, inputs, outputs);
            }
            allocs.Add(next);
            exactByMachine[next.MachineId] = exactByMachine.GetValueOrDefault(next.MachineId) + next.ExactMachines;
            roundedByMachine[next.MachineId] = roundedByMachine.GetValueOrDefault(next.MachineId) + next.RoundedMachines;
        }

        var empty = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targets = basePlan.TargetRates is { Count: > 0 }
            ? new Dictionary<string, double>(basePlan.TargetRates, StringComparer.OrdinalIgnoreCase)
            : empty;
        var flows = ProductionFlows.Build(allocs, empty, targets, empty, Eps, null, catalog);
        return new ProductionPlan(ProductionSolveStatus.Optimal, basePlan.Message, 0, allocs,
            exactByMachine, roundedByMachine, empty, empty, flows, 0, 0, 0, targetRates: targets);
    }

    private EvaluatedCandidate? TryEvaluateLinearFanoutChainVariant(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        ProductionPlan probePlan,
        Dictionary<RecipeMachinePair, double> contByPair,
        RecipeMachinePair consPair,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        IReadOnlySet<string> allowedRecipes,
        double incumbentProfitPerSecond,
        ref int evaluatedCount)
    {
        var regions = SidePickupBusPlacer.DecomposeIntoDisjointBoxes(buildSpace);
        var probeSpace = regions.Count == 1
            ? buildSpace
            : new BuildSpace([regions[0]], buildSpace.BlockedRegions.Where(regions[0].Intersects),
                buildSpace.FixedAnchors, buildSpace.Platforms);

        var geom = LinearFanoutBusPlacer.TryAnalyze(catalog, probePlan, probeSpace, ruleset, rOpt, allowedRecipes, effectivePhysics);
        if (geom is null || geom.ExtractorRecipeIds.Count == 0)
            return null;

        var extPair = contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, geom.ExtractorRecipeIds[0], StringComparison.OrdinalIgnoreCase));
        var fastPairs = geom.FastStages.Select(s => contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, s.Alloc.RecipeId, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (extPair is null || fastPairs.Any(p => p is null))
            return null;

        int GetHardCap(string machineId)
        {
            int cap = int.MaxValue;
            if (catalog.Machines.TryGetValue(machineId, out var md) && md.MaxCountPerPlot.HasValue)
                cap = System.Math.Min(cap, md.MaxCountPerPlot.Value);
            if (request.InventoryOnly)
                cap = System.Math.Min(cap, request.MachineInventory.GetValueOrDefault(machineId, 0));
            return cap;
        }

        int ConsFor(LinearFanoutGeometry g, int extCount) =>
            System.Math.Clamp(
                (int)System.Math.Ceiling(extCount * g.ExtractorUnitRatePerSecond / g.ConsumerRawRatePerSecond - 1e-6),
                1, g.MaxConsumers);

        int ExtFor(LinearFanoutGeometry g, int consCount) =>
            System.Math.Clamp(
                (int)System.Math.Floor(consCount * g.ConsumerRawRatePerSecond / g.ExtractorUnitRatePerSecond + 1e-6),
                1, g.MaxExtractors);

        Dictionary<RecipeMachinePair, int> MakeCounts(int ext, int cons, int fastSets)
        {
            var dict = new Dictionary<RecipeMachinePair, int>
            {
                [extPair] = ext,
                [consPair] = cons
            };
            foreach (var fp in fastPairs)
                dict[fp!] = dict.GetValueOrDefault(fp!) + fastSets;
            return dict;
        }

        bool Fits(Dictionary<RecipeMachinePair, int> counts) => IsWithinInventoryAndBudget(catalog, request, counts) &&
            (!request.MaxTotalPower.HasValue || counts.Sum(entry =>
                entry.Value * (entry.Key.Machine.PowerUsage + entry.Key.Recipe.ExtraPower)) <= request.MaxTotalPower.Value + Eps);

        int maxConsHard = GetHardCap(consPair.MachineId);
        int maxExtHard = GetHardCap(extPair.MachineId);
        foreach (var fp in fastPairs)
        {
            int cap = GetHardCap(fp!.MachineId);
            if (cap == int.MaxValue) continue;
            double allowed = System.Math.Floor(cap * geom.UpstreamRatePerSecond / geom.ExtractorUnitRatePerSecond + 1e-6);
            if (allowed < maxExtHard) maxExtHard = (int)allowed;
        }

        static int[] BuildFanoutExtCandidates(int maxExt, int regExt)
        {
            int clampedReg = System.Math.Min(maxExt, regExt);
            return new[]
            {
                maxExt,
                maxExt - 1,
                maxExt - 2,
                maxExt - 3,
                clampedReg,
                clampedReg - 1,
                clampedReg - 2
            }
            .Distinct()
            .Where(c => c > 0)
            .Take(6)
            .ToArray();
        }

        static bool HasFlatTimeline(FactoryLayout unitLayout, FactoryCatalog cat, int stackSize, out long waitBefore, out long waitAfter, out bool beforeTrunc, out bool afterTrunc, out bool wrongItem)
        {
            double slowestCycle = unitLayout.Placeables.Values.OfType<MachineInstance>()
                .SelectMany(m => m.AssignedRecipeIds.Select(r => 1.0 / cat.Recipes[r].CyclesPerSecond(m.Definition, 1)))
                .DefaultIfEmpty(1).Max();
            var (before, after) = TransportTimeline.MeasureProduction(unitLayout, cat, slowestCycle);
            beforeTrunc = before.Truncated;
            afterTrunc = after.Truncated;
            wrongItem = after.Machines.Any(m => m.WrongItemAtFront);
            waitBefore = before.Machines.Sum(m => m.WaitingUnitsOutside);
            waitAfter = after.Machines.Sum(m => m.WaitingUnitsOutside);
            return !beforeTrunc && !afterTrunc && !wrongItem &&
                   waitAfter <= waitBefore + System.Math.Max(2, stackSize);
        }

        var fanoutPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var fanoutRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var runCtrl = OptimizationRunContext.Current;
        using var fanoutWork = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;

        EvaluatedCandidate? sectorWinner = null;
        if (regions.Count > 1 && pOpt.UseRepeatableModules && buildSpace.FixedAnchors.All(anchor => anchor.IsAutoPlaced))
        {
            var layout = new FactoryLayout(buildSpace.WithoutAutoPlacedAnchors(), ruleset, effectivePhysics);
            var reusable = new Dictionary<(GridCoord3D SectorSize, int Extractors, int Consumers), FactoryLayout?>();
            int totalExt = 0;
            int totalCons = 0;
            int copies = 0;
            foreach (var region in regions.OrderByDescending(r => r.Volume))
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                if (totalExt >= maxExtHard || totalCons >= maxConsHard || copies >= request.MaxModuleCopiesToSearch)
                    break;

                var sector = new BuildSpace([region], buildSpace.BlockedRegions.Where(region.Intersects),
                    buildSpace.FixedAnchors, buildSpace.Platforms);
                var local = LinearFanoutBusPlacer.TryAnalyze(catalog, probePlan, sector, ruleset, fanoutRouting,
                    allowedRecipes, effectivePhysics);
                if (local is null) continue;

                int localMaxExt = System.Math.Min(local.MaxExtractors, maxExtHard - totalExt);
                int localMaxCons = System.Math.Min(local.MaxConsumers, maxConsHard - totalCons);
                localMaxExt = System.Math.Min(localMaxExt, ExtFor(local, localMaxCons));
                if (localMaxExt < 1) continue;

                // Tenta até 6 contagens (capacidade cheia, recuos de folga e baías regulares).
                bool skipAboveReg = false;
                foreach (int tryExt in BuildFanoutExtCandidates(localMaxExt, local.RegularExtractorCapacity))
                {
                    if (skipAboveReg && tryExt > local.RegularExtractorCapacity) continue;

                    int localExt = tryExt;
                    int baseCons = System.Math.Min(localMaxCons, ConsFor(local, localExt));
                    while (localExt >= 1 && !Fits(MakeCounts(totalExt + localExt, totalCons + baseCons, copies + 1)))
                    {
                        localExt--;
                        if (localExt >= 1) baseCons = System.Math.Min(localMaxCons, ConsFor(local, localExt));
                    }
                    if (localExt < 1 || baseCons < 1) continue;

                    // Abaixo do máximo físico, testa +1 consumidora para dar folga à rajada na cauda sem custo extra de área.
                    int localCons = tryExt < localMaxExt && baseCons < localMaxCons &&
                                    Fits(MakeCounts(totalExt + localExt, totalCons + baseCons + 1, copies + 1))
                        ? baseCons + 1
                        : baseCons;

                    var key = (region.Size, localExt, localCons);
                    bool canReuse = sector.BlockedRegions.Count == 0;
                    if (!canReuse || !reusable.TryGetValue(key, out var unit))
                    {
                        evaluatedCount++;
                        OptimizationRunContext.Log($"FANOUT_SECTOR origin={region.Min} size={region.Size} consM={consPair.MachineId} ext={localExt} cons={localCons} twoFloors={local.TwoFloors}");
                        var builtObj = LinearFanoutBusPlacer.TryBuild(catalog, probePlan, sector, ruleset, fanoutPlacement,
                            fanoutRouting, _routingSolver, localExt, localCons, local);
                        if (builtObj is null && tryExt > local.RegularExtractorCapacity)
                            skipAboveReg = true;

                        var builtUnit = builtObj?.Layout;
                        // Valida a unidade isolada com timeline estacionária plana antes de armazenar em cache e replicar.
                        if (builtUnit is not null)
                        {
                            int stack = local.UsesPreStacking ? local.StackSize : 1;
                            if (!HasFlatTimeline(builtUnit, catalog, stack, out long wb, out long wa, out bool bt, out bool at, out bool wrong))
                            {
                                OptimizationRunContext.Log($"FANOUT_SECTOR_REJECT timeline ext={localExt} cons={localCons} beforeTrunc={bt} afterTrunc={at} wrong={wrong} wait={wb}->{wa}");
                                builtUnit = null;
                            }
                            else if (EvaluateMachineMinimum(catalog, request, pairs, builtUnit, fanoutRouting, [], moduleCopies: 1) is null)
                            {
                                builtUnit = null;
                            }
                        }
                        unit = builtUnit;
                        if (canReuse) reusable.Add(key, unit);
                    }
                    if (unit is null) continue;

                    var combined = AddTranslatedModule(unit, layout, region.Min - unit.Space.OverallBounds.Min, copies + 1);
                    if (!_validationPipeline.Validate(combined, fanoutRouting.TransportPieces, catalog).IsValid) continue;

                    if (request.CashBudget is { } budget)
                    {
                        var placedCounts = combined.Placeables.Values.OfType<MachineInstance>()
                            .GroupBy(machine => machine.Definition.Id, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
                        var (_, machineCost) = ComputePurchaseBreakdown(catalog, request, placedCounts);
                        if (machineCost + ComputeInfrastructureCost(catalog, request, combined, fanoutRouting) > budget + Eps)
                            continue;
                    }

                    layout = combined;
                    totalExt += localExt;
                    totalCons += localCons;
                    copies++;
                    break;
                }
            }

            if (copies > 0)
            {
                sectorWinner = EvaluateMachineMinimum(catalog, request, pairs, layout, fanoutRouting,
                    request.MinimumActiveMachines, moduleCopies: copies);
                if (sectorWinner is not null)
                    OptimizationRunContext.Log($"FANOUT_SECTORS_VERIFIED sectors={copies} consM={consPair.MachineId} ext={totalExt} cons={totalCons} profit={sectorWinner.NetProfitPerSecond * 60:0.##}/min");
            }
            return sectorWinner;
        }

        if (regions.Count != 1)
            return null;

        double floor = incumbentProfitPerSecond;
        int maxExtGlobal = System.Math.Min(geom.MaxExtractors, maxExtHard);
        int maxConsGlobal = System.Math.Min(geom.MaxConsumers, maxConsHard);
        maxExtGlobal = System.Math.Min(maxExtGlobal, ExtFor(geom, maxConsGlobal));

        bool skipGlobalAboveReg = false;
        foreach (int tryExt in BuildFanoutExtCandidates(maxExtGlobal, geom.RegularExtractorCapacity))
        {
            if (skipGlobalAboveReg && tryExt > geom.RegularExtractorCapacity) continue;

            int curExt = tryExt;
            int baseCons = System.Math.Min(maxConsGlobal, ConsFor(geom, curExt));
            while (curExt >= 1 && !Fits(MakeCounts(curExt, baseCons, 1)))
            {
                curExt--;
                if (curExt >= 1) baseCons = System.Math.Min(maxConsGlobal, ConsFor(geom, curExt));
            }
            if (curExt < 1 || baseCons < 1) continue;

            int globalCons = tryExt < maxExtGlobal && baseCons < maxConsGlobal &&
                             Fits(MakeCounts(curExt, baseCons + 1, 1))
                ? baseCons + 1
                : baseCons;

            var trialCounts = MakeCounts(curExt, globalCons, 1);
            var tp = SolveFixedMachineThroughputLp(catalog, request, trialCounts, buildSpace);
            if (!tp.Success || tp.NetProfitPerSecond <= floor + System.Math.Max(Eps, floor * 1e-10))
                continue;

            OptimizationRunContext.Log($"FANOUT_TRY focus={request.FocusItemId ?? "(livre)"} consM={consPair.MachineId} ext={curExt} cons={globalCons} twoFloors={geom.TwoFloors} stack={geom.UsesPreStacking} est=${tp.NetProfitPerSecond * 60:N1}/min");
            var built = LinearFanoutBusPlacer.TryBuild(catalog, probePlan, buildSpace, ruleset, fanoutPlacement,
                fanoutRouting, _routingSolver, curExt, globalCons, geom);
            if (built is null)
            {
                if (tryExt > geom.RegularExtractorCapacity)
                    skipGlobalAboveReg = true;
                continue;
            }

            evaluatedCount++;
            var val = _validationPipeline.Validate(built.Layout, fanoutRouting.TransportPieces, catalog);
            if (!val.IsValid)
            {
                OptimizationRunContext.Log($"FANOUT_REJECT validation errors={val.Errors.Count} [{string.Join("; ", val.Errors.Take(5).Select(e => $"{e.Code}:{e.Message}"))}]");
                continue;
            }

            int stack = geom.UsesPreStacking ? geom.StackSize : 1;
            if (!HasFlatTimeline(built.Layout, catalog, stack, out long wb, out long wa, out bool bt, out bool at, out bool wrong))
            {
                OptimizationRunContext.Log($"FANOUT_REJECT timeline ext={curExt} cons={globalCons} beforeTrunc={bt} afterTrunc={at} wrong={wrong} wait={wb}->{wa} machines={built.Layout.Placeables.Count} routes={built.Layout.Routes.Count}");
                continue;
            }

            var verified = EvaluateMachineMinimum(catalog, request, pairs, built.Layout,
                fanoutRouting, request.MinimumActiveMachines, moduleCopies: 1);
            if (verified is not null && verified.NetProfitPerSecond > floor + Eps)
            {
                OptimizationRunContext.Log($"FANOUT_VERIFIED machines={built.Layout.Placeables.Count} profit={verified.NetProfitPerSecond * 60:0.##}/min");
                return verified;
            }
            if (verified is null)
            {
                OptimizationRunContext.Log($"FANOUT_REJECT verify_null ext={curExt} cons={globalCons} wait={wb}->{wa} machines={built.Layout.Placeables.Count} routes={built.Layout.Routes.Count}");
            }
        }

        return null;
    }
}
