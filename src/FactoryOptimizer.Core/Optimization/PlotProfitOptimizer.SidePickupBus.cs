using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    /// <summary>
    /// Testa automaticamente o barramento duplo 3D com retiradas laterais para uma cadeia LP elegível
    /// (tanto em modo livre quanto focado, sem exigir preenchimento manual de máquinas mínimas).
    /// Retorna apenas um candidato fisicamente válido e comprovado em regime estacionário que supere o incumbent.
    /// </summary>
    private EvaluatedCandidate? TryEvaluateSidePickupBus(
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
        if (InResidualPass.Value || rOpt.TransportPieces is not { Count: > 0 } pieces ||
            !pieces.Any(p => p.TakeUnitsPerVolume > 0))
            return null;

        // 1. Constrói um plano de referência leve a partir da solução contínua (sem LP extra)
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
        if (probeAllocs.Count == 0) return null;

        var emptyRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targetRates = soldItems.ToDictionary(id => id, _ => 1.0, StringComparer.OrdinalIgnoreCase);
        var probeFlows = ProductionFlows.Build(probeAllocs, emptyRates, targetRates, emptyRates, Eps, null, catalog);
        var probePlan = new ProductionPlan(
            ProductionSolveStatus.Optimal, "Sonda de topologia de barramento", 0, probeAllocs,
            exactByMachine, roundedByMachine, emptyRates, emptyRates, probeFlows, 0, 0, 0,
            targetRates: targetRates);

        var allowedRecipes = pairs.Select(p => p.RecipeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var geomCandidates = buildSpace.AllowedRegions.Count > 1
            ? SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes)
            : (SidePickupBusPlacer.TryAnalyzeGeometry(catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes) is { } singleGeom
                ? new[] { singleGeom }
                : Array.Empty<SidePickupBusGeometry>());
        if (geomCandidates.Count == 0) return null;

        EvaluatedCandidate? bestVerified = null;
        double currentBest = incumbentProfitPerSecond;
        foreach (var geom in geomCandidates)
        {
            var cand = TryEvaluateSingleGeometry(
                catalog, request, pairs, continuousCounts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                allowedRecipes, geom, currentBest, ref evaluatedCount);
            if (cand is not null && cand.NetProfitPerSecond > currentBest + Eps)
            {
                bestVerified = cand;
                currentBest = cand.NetProfitPerSecond;
            }
        }
        return bestVerified;
    }

    private EvaluatedCandidate? TryEvaluateSingleGeometry(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        Dictionary<int, double> continuousCounts,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        HashSet<string> allowedRecipes,
        SidePickupBusGeometry geom,
        double incumbentProfitPerSecond,
        ref int evaluatedCount)
    {
        var contByPair = new Dictionary<RecipeMachinePair, double>();
        foreach (var (idx, cont) in continuousCounts)
        {
            if (cont <= Eps) continue;
            contByPair[pairs[idx]] = cont;
        }

        // 2. Mapeia os pares contínuos ativos para cada papel do barramento duplo
        var consumerPairs = contByPair.Keys
            .Where(p => string.Equals(p.RecipeId, geom.ConsumerPrimaryRecipeId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.RecipeId, geom.ConsumerMirrorRecipeId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => string.Equals(p.RecipeId, geom.ConsumerPrimaryRecipeId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var final0Pair = contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, geom.Chain0FinalRecipeId, StringComparison.OrdinalIgnoreCase));
        var final1Pair = contByPair.Keys.FirstOrDefault(p =>
            string.Equals(p.RecipeId, geom.Chain1FinalRecipeId, StringComparison.OrdinalIgnoreCase));
        var pre1Pair = geom.Chain1PreRecipeId is null
            ? null
            : contByPair.Keys.FirstOrDefault(p =>
                string.Equals(p.RecipeId, geom.Chain1PreRecipeId, StringComparison.OrdinalIgnoreCase));
        var ext0IdSet = geom.Chain0ExtractorRecipeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ext1IdSet = geom.Chain1ExtractorRecipeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ext0Pairs = contByPair.Keys.Where(p => ext0IdSet.Contains(p.RecipeId)).ToArray();
        var ext1Pairs = contByPair.Keys.Where(p => ext1IdSet.Contains(p.RecipeId)).ToArray();

        if (consumerPairs.Length == 0 || final0Pair is null || final1Pair is null ||
            ext0Pairs.Length == 0 || ext1Pairs.Length == 0)
            return null;

        double cCons = consumerPairs.Sum(p => contByPair[p]);
        double cExt0 = ext0Pairs.Sum(p => contByPair[p]);
        double cExt1 = ext1Pairs.Sum(p => contByPair[p]);
        double cFinal0 = contByPair[final0Pair];
        double cFinal1 = contByPair[final1Pair];
        double cPre1 = pre1Pair is null ? 0.0 : contByPair[pre1Pair];

        int fixedPerChain = System.Math.Max(1, geom.RequiredFixedPerChain);
        int fixedCount = fixedPerChain * (2 + (pre1Pair is not null ? 1 : 0));
        if (request.MaxTotalMachines is { } maxTotalLimit &&
            maxTotalLimit < fixedCount + geom.MinConsumers + ext0Pairs.Length + ext1Pairs.Length)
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

        // 3. Calcula o maior fator de escala contínuo respeitando geometria, vazão do tronco e limites físicos
        double scale = 1.0;
        scale = System.Math.Min(scale, geom.MaxTotalExt / (cExt0 + cExt1));
        scale = System.Math.Min(scale, geom.MaxExtPerChain / cExt0);
        scale = System.Math.Min(scale, geom.MaxExtPerChain / cExt1);
        scale = System.Math.Min(scale, geom.MaxConsumers / cCons);
        scale = System.Math.Min(scale, fixedPerChain / cFinal0);
        scale = System.Math.Min(scale, fixedPerChain / cFinal1);
        if (pre1Pair is not null && cPre1 > Eps)
            scale = System.Math.Min(scale, fixedPerChain / cPre1);

        double flow0PerUnit = final0Pair.CyclesPerSec * final0Pair.Recipe.Outputs.Values.DefaultIfEmpty(0).Max();
        double flow1PerUnit = final1Pair.CyclesPerSec * final1Pair.Recipe.Outputs.Values.DefaultIfEmpty(0).Max();
        if (geom.MaxTrunkItemRatePerSecond > Eps)
        {
            if (cFinal0 * flow0PerUnit > Eps)
                scale = System.Math.Min(scale, geom.MaxTrunkItemRatePerSecond / (cFinal0 * flow0PerUnit));
            if (cFinal1 * flow1PerUnit > Eps)
                scale = System.Math.Min(scale, geom.MaxTrunkItemRatePerSecond / (cFinal1 * flow1PerUnit));
        }

        if (request.MaxTotalPower is { } maxPower)
        {
            double totalContPower = contByPair.Sum(kv => kv.Value * (kv.Key.Machine.PowerUsage + kv.Key.Recipe.ExtraPower));
            if (totalContPower > maxPower + Eps)
                scale = System.Math.Min(scale, maxPower / totalContPower);
        }

        if (request.MaxTotalMachines is { } maxTotalForScale)
        {
            double availForExt = maxTotalForScale - fixedCount - geom.MinConsumers;
            if (availForExt < ext0Pairs.Length + ext1Pairs.Length) return null;
            scale = System.Math.Min(scale, availForExt / (cExt0 + cExt1));
        }

        var fixedByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddFixedMachine(RecipeMachinePair p) =>
            fixedByMachine[p.MachineId] = fixedByMachine.GetValueOrDefault(p.MachineId) + fixedPerChain;
        AddFixedMachine(final0Pair);
        AddFixedMachine(final1Pair);
        if (pre1Pair is not null) AddFixedMachine(pre1Pair);
        foreach (var (mId, needed) in fixedByMachine)
            if (needed > GetHardCap(mId)) return null;

        int maxConsAllowed = System.Math.Min(
            geom.MaxConsumers,
            GetHardCap(geom.ConsumerMachineId) - fixedByMachine.GetValueOrDefault(geom.ConsumerMachineId));
        if (maxConsAllowed < geom.MinConsumers) return null;

        var contByMachine = contByPair
            .GroupBy(kv => kv.Key.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Value), StringComparer.OrdinalIgnoreCase);
        foreach (var (mId, contSum) in contByMachine)
        {
            int cap = GetHardCap(mId);
            if (cap == int.MaxValue || contSum <= Eps) continue;
            scale = System.Math.Min(scale, cap / contSum);
        }

        // 4. Constrói as contagens inteiras respeitando todos os tetos geométricos e de catálogo
        var counts = new Dictionary<RecipeMachinePair, int>
        {
            [final0Pair] = fixedPerChain,
            [final1Pair] = fixedPerChain
        };
        if (pre1Pair is not null) counts[pre1Pair] = fixedPerChain;

        var placedByMachine = new Dictionary<string, int>(fixedByMachine, StringComparer.OrdinalIgnoreCase);
        int sumExt0 = 0, sumExt1 = 0;

        bool TryAssignExtractors(RecipeMachinePair[] extPairs, bool isChain0)
        {
            foreach (var p in extPairs)
            {
                int chainSum = isChain0 ? sumExt0 : sumExt1;
                int remainChain = geom.MaxExtPerChain - chainSum;
                int remainTotal = geom.MaxTotalExt - (sumExt0 + sumExt1);
                int remainMachine = GetHardCap(p.MachineId) - placedByMachine.GetValueOrDefault(p.MachineId);
                int maxHere = System.Math.Min(remainChain, System.Math.Min(remainTotal, remainMachine));
                if (maxHere < 1) return false;

                int qty = System.Math.Clamp((int)System.Math.Floor(contByPair[p] * scale + 1e-6), 1, maxHere);
                counts[p] = qty;
                placedByMachine[p.MachineId] = placedByMachine.GetValueOrDefault(p.MachineId) + qty;
                if (isChain0) sumExt0 += qty;
                else sumExt1 += qty;
            }
            return true;
        }

        if (!TryAssignExtractors(ext0Pairs, isChain0: true) ||
            !TryAssignExtractors(ext1Pairs, isChain0: false))
            return null;

        if (request.MaxTotalMachines is { } maxTotalAfterExt)
            maxConsAllowed = System.Math.Min(maxConsAllowed, maxTotalAfterExt - fixedCount - (sumExt0 + sumExt1));
        if (maxConsAllowed < geom.MinConsumers) return null;

        double extScale = ext0Pairs.Concat(ext1Pairs)
            .Select(p => counts[p] / contByPair[p])
            .DefaultIfEmpty(0.0)
            .Min();
        int consCount = System.Math.Clamp((int)System.Math.Ceiling(cCons * extScale - 1e-6), geom.MinConsumers, maxConsAllowed);
        if (string.Equals(geom.Strategy, "dense_l", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(geom.Strategy, "unified_l", StringComparison.OrdinalIgnoreCase))
            consCount = geom.MaxConsumers; // Mantém distribuição fixa do barramento compacto em L.
        else if (string.Equals(geom.Strategy, "multi_tile", StringComparison.OrdinalIgnoreCase) && geom.ZoneCount >= 2)
        {
            int rem = consCount % geom.ZoneCount;
            if (rem != 0 && consCount + (geom.ZoneCount - rem) <= maxConsAllowed)
                consCount += geom.ZoneCount - rem; // Permite clonagem exata entre tiles idênticos.
        }
        counts[consumerPairs[0]] = consCount;

        // 5. Ajuste guloso de extratores gargalo quando há folga geométrica/orçamentária
        // (ex.: plots limitadas pelas consumidoras onde Floor subalimentaria levemente uma linha).
        var baseTp = SolveFixedMachineThroughputLp(catalog, request, counts, buildSpace);
        if (baseTp.Success)
        {
            var allExt = ext0Pairs.Select(p => (Pair: p, IsChain0: true))
                .Concat(ext1Pairs.Select(p => (Pair: p, IsChain0: false)))
                .ToArray();
            double ChainExtRate(bool isChain0) => (isChain0 ? ext0Pairs : ext1Pairs)
                .Sum(p => counts[p] * p.CyclesPerSec * p.Recipe.Outputs.Values.DefaultIfEmpty(0).Max());

            while (sumExt0 + sumExt1 < geom.MaxTotalExt)
            {
                bool improved = false;
                var candidates = allExt
                    .Where(e =>
                        (e.IsChain0 ? sumExt0 : sumExt1) < geom.MaxExtPerChain &&
                        placedByMachine.GetValueOrDefault(e.Pair.MachineId) < GetHardCap(e.Pair.MachineId) &&
                        (!request.MaxTotalMachines.HasValue || counts.Values.Sum() < request.MaxTotalMachines.Value) &&
                        (geom.MaxTrunkItemRatePerSecond <= Eps ||
                         ChainExtRate(e.IsChain0) + e.Pair.CyclesPerSec * e.Pair.Recipe.Outputs.Values.DefaultIfEmpty(0).Max()
                             <= geom.MaxTrunkItemRatePerSecond + Eps))
                    .OrderBy(e => counts[e.Pair] / contByPair[e.Pair])
                    .ToArray();

                foreach (var cand in candidates)
                {
                    var probe = new Dictionary<RecipeMachinePair, int>(counts)
                    {
                        [cand.Pair] = counts[cand.Pair] + 1
                    };
                    if (!IsWithinInventoryAndBudget(catalog, request, probe)) continue;
                    var probeTp = SolveFixedMachineThroughputLp(catalog, request, probe, buildSpace);
                    if (probeTp.Success && probeTp.NetProfitPerSecond > baseTp.NetProfitPerSecond + Eps)
                    {
                        counts[cand.Pair]++;
                        placedByMachine[cand.Pair.MachineId] = placedByMachine.GetValueOrDefault(cand.Pair.MachineId) + 1;
                        if (cand.IsChain0) sumExt0++;
                        else sumExt1++;
                        baseTp = probeTp;
                        improved = true;
                        break;
                    }
                }
                if (!improved) break;
            }
        }

        // Redução proporcional sob orçamento apertado (preservando os mínimos estruturais do barramento).
        if (request.CashBudget.HasValue && !IsWithinInventoryAndBudget(catalog, request, counts))
        {
            while (!IsWithinInventoryAndBudget(catalog, request, counts))
            {
                if (counts[consumerPairs[0]] > geom.MinConsumers)
                {
                    counts[consumerPairs[0]]--;
                    continue;
                }
                var reducible = ext0Pairs.Concat(ext1Pairs)
                    .Where(p => counts[p] > 1)
                    .OrderByDescending(p => counts[p] / contByPair[p])
                    .ThenByDescending(p => p.Machine.EstimateUnitMoneyCost(catalog))
                    .FirstOrDefault();
                if (reducible is null) return null;
                counts[reducible]--;
            }
        }
        if (!IsWithinInventoryAndBudget(catalog, request, counts))
            return null;

        // 6. Avalia com consCount ideal; se houver excedente (MinConsumers + 1) e falhar, tenta uma vez com MinConsumers.
        var consAttempts = counts[consumerPairs[0]] > geom.MinConsumers
            ? new[] { counts[consumerPairs[0]], geom.MinConsumers }
            : new[] { counts[consumerPairs[0]] };

        var busPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var busRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var runCtrl = OptimizationRunContext.Current;
        using var busWork = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;

        foreach (int attemptCons in consAttempts)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            var trialCounts = new Dictionary<RecipeMachinePair, int>(counts)
            {
                [consumerPairs[0]] = attemptCons
            };
            var tp = SolveFixedMachineThroughputLp(catalog, request, trialCounts, buildSpace);
            if (!tp.Success || tp.NetProfitPerSecond <= incumbentProfitPerSecond + Eps)
                continue;

            var plan = BuildProductionPlanFromThroughput(catalog, trialCounts, tp);
            var busPlan = buildSpace.AllowedRegions.Count > 1
                ? SidePickupBusPlacer.TryBuildMultiRegion(catalog, plan, buildSpace, ruleset,
                    busPlacement, busRouting, geom.Strategy, allowedRecipes)
                : SidePickupBusPlacer.TryBuild(catalog, plan, buildSpace, ruleset,
                    busPlacement, busRouting, allowedRecipes);
            if (busPlan is null || !busPlan.Placement.AllPlaced)
                continue;

            evaluatedCount++;
            OptimizationRunContext.Log($"BUS_TRY strategy={geom.Strategy} focus={request.FocusItemId ?? "(livre)"} machines={trialCounts.Values.Sum()} est=${tp.NetProfitPerSecond * 60:N1}/min");
            var routed = FlowPortMatcher.TryRouteThroughSidePickups(
                catalog, busPlan.EffectivePlan, busPlan.Placement, busRouting, _routingSolver, busPlan);
            if (routed is null) continue;

            var verified = EvaluateMachineMinimum(catalog, request, pairs, routed,
                busRouting, request.MinimumActiveMachines, moduleCopies: 1);
            if (verified is not null && verified.NetProfitPerSecond > incumbentProfitPerSecond + Eps)
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS_VERIFIED strategy={geom.Strategy} machines={trialCounts.Values.Sum()} profit={verified.NetProfitPerSecond * 60:0.##}/min");
                return verified;
            }
        }

        return null;
    }
}
