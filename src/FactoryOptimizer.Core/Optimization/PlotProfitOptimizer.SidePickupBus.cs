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
    /// Testa automaticamente o barramento duplo 3D com retiradas laterais para uma cadeia LP elegível
    /// (tanto em modo livre quanto focado, sem exigir preenchimento manual de máquinas mínimas).
    /// Devolve candidatos competitivos após validar a geometria e medir a produção em regime estacionário.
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
        var geomCandidates = SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(
            catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes).ToList();
        if (buildSpace.AllowedRegions.Count == 1)
        {
            foreach (bool compact in new[] { false, true })
                if (SidePickupBusPlacer.TryAnalyzeGeometry(catalog, probePlan, buildSpace, ruleset, rOpt,
                        allowedRecipes, compactCorridor: compact) is { } geometry)
                    geomCandidates.Add(geometry);
        }
        if (geomCandidates.Count == 0) return null;

        EvaluatedCandidate? bestVerified = null;
        System.Diagnostics.Stopwatch? postVerifiedSw = null;
        double currentBest = incumbentProfitPerSecond;
        foreach (var geom in geomCandidates)
        {
            if (bestVerified is not null &&
                geom.Strategy is "multi_tile" or "compact_tiles" &&
                postVerifiedSw is not null && postVerifiedSw.ElapsedMilliseconds >= 15_000)
                break;
            var cand = TryEvaluateSingleGeometry(
                catalog, request, pairs, continuousCounts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                allowedRecipes, geom, currentBest, ref evaluatedCount, ref postVerifiedSw);
            if (cand is not null && cand.IsBetterThan(bestVerified))
            {
                bestVerified = cand;
                currentBest = cand.NetProfitPerSecond;
                postVerifiedSw ??= System.Diagnostics.Stopwatch.StartNew();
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
        ref int evaluatedCount,
        ref System.Diagnostics.Stopwatch? postVerifiedSw)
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
        var pre0Ids = geom.Chain0PreRecipeIds ?? (geom.Chain0PreRecipeId is null ? [] : [geom.Chain0PreRecipeId]);
        var pre1Ids = geom.Chain1PreRecipeIds ?? (geom.Chain1PreRecipeId is null ? [] : [geom.Chain1PreRecipeId]);
        var pre0Pairs = pre0Ids
            .Select(rid => contByPair.Keys.FirstOrDefault(p => string.Equals(p.RecipeId, rid, StringComparison.OrdinalIgnoreCase)))
            .Where(p => p is not null)
            .Select(p => p!)
            .ToArray();
        var pre1Pairs = pre1Ids
            .Select(rid => contByPair.Keys.FirstOrDefault(p => string.Equals(p.RecipeId, rid, StringComparison.OrdinalIgnoreCase)))
            .Where(p => p is not null)
            .Select(p => p!)
            .ToArray();
        if (pre0Pairs.Length != pre0Ids.Count || pre1Pairs.Length != pre1Ids.Count)
            return null;
        var ext0IdSet = geom.Chain0ExtractorRecipeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ext1IdSet = geom.Chain1ExtractorRecipeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ext0Pairs = contByPair.Keys.Where(p => ext0IdSet.Contains(p.RecipeId)).ToArray();
        var ext1Pairs = contByPair.Keys.Where(p => ext1IdSet.Contains(p.RecipeId)).ToArray();
        var postPair = geom.PostConsumerRecipeId is null
            ? null
            : contByPair.Keys.FirstOrDefault(p =>
                string.Equals(p.RecipeId, geom.PostConsumerRecipeId, StringComparison.OrdinalIgnoreCase));
        if (geom.PostConsumerRecipeId is not null && (postPair is null || geom.MaxPostConsumers < 1))
            return null;

        if (consumerPairs.Length == 0 || final0Pair is null || final1Pair is null ||
            ext0Pairs.Length == 0 || ext1Pairs.Length == 0)
            return null;

        double cCons = consumerPairs.Sum(p => contByPair[p]);
        double cPost = postPair is null ? 0.0 : contByPair[postPair];
        double cExt0 = ext0Pairs.Sum(p => contByPair[p]);
        double cExt1 = ext1Pairs.Sum(p => contByPair[p]);
        double cFinal0 = contByPair[final0Pair];
        double cFinal1 = contByPair[final1Pair];
        int fixedPerChain = System.Math.Max(1, geom.RequiredFixedPerChain);
        int fixedCount = fixedPerChain * (2 + pre0Pairs.Length + pre1Pairs.Length);
        if (request.MaxTotalMachines is { } maxTotalLimit &&
            maxTotalLimit < fixedCount + geom.MinConsumers + geom.MinPostConsumers + ext0Pairs.Length + ext1Pairs.Length)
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
        if (postPair is not null && cPost > Eps)
            scale = System.Math.Min(scale, geom.MaxPostConsumers / cPost);
        scale = System.Math.Min(scale, fixedPerChain / cFinal0);
        scale = System.Math.Min(scale, fixedPerChain / cFinal1);
        foreach (var prePair in pre0Pairs.Concat(pre1Pairs))
        {
            double cPre = contByPair[prePair];
            if (cPre > Eps)
                scale = System.Math.Min(scale, fixedPerChain / cPre);
        }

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
            double availForExt = maxTotalForScale - fixedCount - geom.MinConsumers - geom.MinPostConsumers;
            if (availForExt < ext0Pairs.Length + ext1Pairs.Length) return null;
            scale = System.Math.Min(scale, availForExt / (cExt0 + cExt1));
        }

        var fixedByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddFixedMachine(RecipeMachinePair p) =>
            fixedByMachine[p.MachineId] = fixedByMachine.GetValueOrDefault(p.MachineId) + fixedPerChain;
        AddFixedMachine(final0Pair);
        AddFixedMachine(final1Pair);
        foreach (var prePair in pre0Pairs.Concat(pre1Pairs)) AddFixedMachine(prePair);
        foreach (var (mId, needed) in fixedByMachine)
            if (needed > GetHardCap(mId)) return null;

        int maxConsAllowed = System.Math.Min(
            geom.MaxConsumers,
            GetHardCap(geom.ConsumerMachineId) - fixedByMachine.GetValueOrDefault(geom.ConsumerMachineId));
        if (maxConsAllowed < geom.MinConsumers) return null;

        int maxPostAllowed = 0;
        if (postPair is not null && geom.PostConsumerMachineId is not null)
        {
            int postAlreadyFixed = fixedByMachine.GetValueOrDefault(geom.PostConsumerMachineId);
            int postSameAsCons = string.Equals(geom.PostConsumerMachineId, geom.ConsumerMachineId, StringComparison.OrdinalIgnoreCase)
                ? geom.MinConsumers : 0;
            maxPostAllowed = System.Math.Min(
                geom.MaxPostConsumers,
                GetHardCap(geom.PostConsumerMachineId) - postAlreadyFixed - postSameAsCons);
            if (maxPostAllowed < geom.MinPostConsumers) return null;
        }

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
        foreach (var prePair in pre0Pairs.Concat(pre1Pairs))
            counts[prePair] = counts.GetValueOrDefault(prePair) + fixedPerChain;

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
            maxConsAllowed = System.Math.Min(maxConsAllowed, maxTotalAfterExt - fixedCount - (sumExt0 + sumExt1) - geom.MinPostConsumers);
        if (maxConsAllowed < geom.MinConsumers) return null;

        double extScale = ext0Pairs.Concat(ext1Pairs)
            .Select(p => counts[p] / contByPair[p])
            .DefaultIfEmpty(0.0)
            .Min();
        int consCount = System.Math.Clamp((int)System.Math.Ceiling(cCons * extScale - 1e-6), geom.MinConsumers, maxConsAllowed);
        if (string.Equals(geom.Strategy, "dense_l", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(geom.Strategy, "unified_l", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(geom.Strategy, "central_l", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(geom.Strategy, "central_l_post", StringComparison.OrdinalIgnoreCase))
            consCount = geom.MaxConsumers; // Mantém distribuição fixa do barramento compacto em L.
        else if (string.Equals(geom.Strategy, "multi_tile", StringComparison.OrdinalIgnoreCase) && geom.ZoneCount >= 2)
        {
            int rem = consCount % geom.ZoneCount;
            if (rem != 0 && consCount + (geom.ZoneCount - rem) <= maxConsAllowed)
                consCount += geom.ZoneCount - rem; // Permite clonagem exata entre tiles idênticos.
        }
        counts[consumerPairs[0]] = consCount;

        if (postPair is not null)
        {
            if (request.MaxTotalMachines is { } maxTotalForPost)
                maxPostAllowed = System.Math.Min(maxPostAllowed, maxTotalForPost - fixedCount - (sumExt0 + sumExt1) - consCount);
            if (maxPostAllowed < geom.MinPostConsumers) return null;
            int postCount = string.Equals(geom.Strategy, "central_l_post", StringComparison.OrdinalIgnoreCase)
                ? geom.MaxPostConsumers
                : System.Math.Clamp((int)System.Math.Ceiling(cPost * extScale - 1e-6), geom.MinPostConsumers, maxPostAllowed);
            counts[postPair] = postCount;
        }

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
                if (postPair is not null && counts[postPair] > geom.MinPostConsumers)
                {
                    counts[postPair]--;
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

        // Poda imediata quando a geometria do barramento não comporta alguma máquina mínima exigida.
        if (request.MinimumActiveMachines.Count > 0)
        {
            int MaxPossibleForMachine(string mId)
            {
                int cap = fixedByMachine.GetValueOrDefault(mId);
                if (string.Equals(mId, geom.ConsumerMachineId, StringComparison.OrdinalIgnoreCase))
                    cap += maxConsAllowed;
                if (geom.PostConsumerMachineId is not null &&
                    string.Equals(mId, geom.PostConsumerMachineId, StringComparison.OrdinalIgnoreCase))
                    cap += maxPostAllowed;
                bool inExt0 = ext0Pairs.Any(p => string.Equals(p.MachineId, mId, StringComparison.OrdinalIgnoreCase));
                bool inExt1 = ext1Pairs.Any(p => string.Equals(p.MachineId, mId, StringComparison.OrdinalIgnoreCase));
                if (inExt0 && inExt1) cap += geom.MaxTotalExt;
                else if (inExt0 || inExt1) cap += geom.MaxExtPerChain;
                return System.Math.Min(cap, GetHardCap(mId));
            }

            if (request.MinimumActiveMachines.Any(rule => rule.Count > MaxPossibleForMachine(rule.MachineId)))
                return null;
        }

        // 6. Avalia com consCount ideal; se houver excedente (MinConsumers + 1) e falhar, tenta uma vez com MinConsumers.
        var consAttempts = counts[consumerPairs[0]] > geom.MinConsumers
            ? new[] { counts[consumerPairs[0]], geom.MinConsumers }
            : new[] { counts[consumerPairs[0]] };

        var busPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var busRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var runCtrl = OptimizationRunContext.Current;
        using var busWork = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;
        bool compact = geom.Strategy == "compact_corridor";
        bool tiled = geom.Strategy is "multi_tile" or "compact_tiles";
        var pairsByAllocation = pairs.ToDictionary(pair => (pair.MachineId, pair.RecipeId));
        var expansionTrials = new HashSet<Dictionary<RecipeMachinePair, int>>();
        var countTrials = consAttempts.Select(count => new Dictionary<RecipeMachinePair, int>(counts)
        {
            [consumerPairs[0]] = count
        }).ToList();

        if (compact || tiled)
        {
            // A fileira extra de minas usa a mesma faixa em que os troncos descem.
            // Teste também as baías regulares, que deixam essa passagem livre.
            int regularBayCapacity = geom.MaxTotalExt - geom.MaxExtPerChain;
            var regularCounts = new Dictionary<RecipeMachinePair, int>(countTrials[0]);
            LimitToRegularBays(ext0Pairs);
            LimitToRegularBays(ext1Pairs);
            if (tiled) regularCounts[consumerPairs[0]] = geom.MinConsumers;
            if (regularCounts.Values.Sum() < countTrials[0].Values.Sum())
            {
                if (tiled)
                {
                    // Depois das baías regulares, prioriza a capacidade total e depois as expansões laterais parciais.
                    var fullTrials = countTrials.ToList();
                    countTrials = [regularCounts];
                    var seenShapes = new HashSet<(int Total, int Consumers)>
                    {
                        (regularCounts.Values.Sum(), regularCounts[consumerPairs[0]])
                    };

                    void TryAddExpansion(Dictionary<RecipeMachinePair, int> candidate)
                    {
                        var shape = (candidate.Values.Sum(), candidate[consumerPairs[0]]);
                        if (shape.Item1 > regularCounts.Values.Sum() && seenShapes.Add(shape))
                        {
                            countTrials.Add(candidate);
                            expansionTrials.Add(candidate);
                        }
                    }

                    foreach (var fullTrial in fullTrials)
                        TryAddExpansion(fullTrial);

                    foreach (double share in new[] { 0.50, 0.20 })
                    {
                        var expanded = new Dictionary<RecipeMachinePair, int>(regularCounts);
                        foreach (var pair in ext0Pairs.Concat(ext1Pairs))
                        {
                            int extra = counts[pair] - regularCounts[pair];
                            int step = (int)System.Math.Ceiling(extra * share / geom.ZoneCount) * geom.ZoneCount;
                            expanded[pair] += System.Math.Min(extra, step);
                        }
                        TryAddExpansion(expanded);
                    }
                }
                else
                {
                    countTrials.Insert(0, regularCounts);
                }
            }

            void LimitToRegularBays(RecipeMachinePair[] chain)
            {
                int excess = chain.Sum(pair => regularCounts[pair]) - regularBayCapacity;
                foreach (var pair in chain.OrderByDescending(pair => regularCounts[pair]))
                {
                    if (excess <= 0) break;
                    int remove = System.Math.Min(excess, regularCounts[pair] - 1);
                    regularCounts[pair] -= remove;
                    excess -= remove;
                }
            }
        }

        EvaluatedCandidate? bestCompact = null;
        int economyProbesDone = 0;
        foreach (var trialCounts in countTrials)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            bool refineVerified = tiled && bestCompact is not null;
            if (refineVerified && postVerifiedSw is not null && postVerifiedSw.ElapsedMilliseconds >= 15_000) break;
            bool economyProbe = incumbentProfitPerSecond > Eps &&
                (tiled || geom.Strategy is "single" or "compact_corridor");
            if (refineVerified && !expansionTrials.Contains(trialCounts)) break;
            if (economyProbe && economyProbesDone >= 2) break;
            if (request.MinimumActiveMachines.Any(rule =>
                    trialCounts.Where(kv => string.Equals(kv.Key.MachineId, rule.MachineId, StringComparison.OrdinalIgnoreCase))
                        .Sum(kv => kv.Value) < rule.Count))
                continue;
            double floor = bestCompact?.NetProfitPerSecond ?? incumbentProfitPerSecond;
            var tp = SolveFixedMachineThroughputLp(catalog, request, trialCounts, buildSpace);
            // O LP e a simulação podem diferir por arredondamento mesmo para a mesma produção.
            double profitTolerance = System.Math.Max(Eps, System.Math.Abs(floor) * 1e-10);
            if (!tp.Success || tp.NetProfitPerSecond < floor - Eps ||
                ((refineVerified || economyProbe) && tp.NetProfitPerSecond <= floor + profitTolerance))
                continue;

            var plan = BuildProductionPlanFromThroughput(catalog, trialCounts, tp);
            var busPlan = geom.SectorBounds is not null || buildSpace.AllowedRegions.Count > 1
                ? SidePickupBusPlacer.TryBuildMultiRegion(catalog, plan, buildSpace, ruleset,
                    busPlacement, busRouting, geom, allowedRecipes, PlanSector)
                : SidePickupBusPlacer.TryBuild(catalog, plan, buildSpace, ruleset,
                    busPlacement, busRouting, allowedRecipes, compactCorridor: compact);
            if (busPlan is null || !busPlan.Placement.AllPlaced)
            {
                OptimizationRunContext.Log($"BUS_PLACEMENT_REJECT strategy={geom.Strategy} sectors={geom.ZoneCount} machines={trialCounts.Values.Sum()}");
                continue;
            }

            if (economyProbe) economyProbesDone++;
            evaluatedCount++;
            OptimizationRunContext.Log($"BUS_TRY strategy={geom.Strategy} sectors={geom.ZoneCount} focus={request.FocusItemId ?? "(livre)"} machines={trialCounts.Values.Sum()} est=${tp.NetProfitPerSecond * 60:N1}/min");
            // Esta sondagem só melhora um resultado já válido. Deixe a negociação longa para a busca sem incumbente.
            var trialRouting = refineVerified || economyProbe ? busRouting with
            {
                MaxNodeExpansionsPerNet = System.Math.Min(20_000, busRouting.MaxNodeExpansionsPerNet),
                MaxNegotiationIterations = System.Math.Min(2, busRouting.MaxNegotiationIterations)
            } : busRouting;
            var routed = FlowPortMatcher.TryRouteThroughSidePickups(
                catalog, busPlan.EffectivePlan, busPlan.Placement, trialRouting, _routingSolver, busPlan);
            if (routed is null) continue;

            var verified = EvaluateMachineMinimum(catalog, request, pairs, routed,
                busRouting, request.MinimumActiveMachines, moduleCopies: 1);
            bool routedValid = verified is not null ||
                _validationPipeline.Validate(routed, busRouting.TransportPieces, catalog).IsValid;
            if (verified is null && routedValid && !refineVerified &&
                (!economyProbe || tp.NetProfitPerSecond > floor * 1.01))
            {
                // Antes de remover extratores, tenta reforçar buffers famintos que possam estar travando a fila.
                var preReinforced = TryReinforceLayout(routed, ref evaluatedCount);
                if (preReinforced is not null && preReinforced.NetProfitPerSecond >= floor - Eps)
                    verified = preReinforced;
                else
                    verified = TryBalanceCompactSupply(routed, trialCounts, floor, ref evaluatedCount);
            }
            if (verified is not null && verified.NetProfitPerSecond < tp.NetProfitPerSecond - Eps)
            {
                var reinforced = TryReinforceBusBottlenecks(verified, ref evaluatedCount);
                if (reinforced is not null && reinforced.IsBetterThan(verified))
                    verified = reinforced;
            }
            if (compact)
            {
                var sharing = TryShareCompactPickups(verified?.Report.Layout ?? routed, ref evaluatedCount);
                if (sharing?.IsBetterThan(verified) == true) verified = sharing;
            }

            if (verified is not null && verified.NetProfitPerSecond >= floor - Eps && verified.IsBetterThan(bestCompact))
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS_VERIFIED strategy={geom.Strategy} machines={verified.Report.Layout!.Placeables.Count} profit={verified.NetProfitPerSecond * 60:0.##}/min");
                if (!compact && !tiled) return verified;
                bestCompact = verified;
                postVerifiedSw ??= System.Diagnostics.Stopwatch.StartNew();
            }
        }

        return bestCompact;

        ProductionPlan? PlanSector(BuildSpace space, IReadOnlyList<RecipeAllocation> allocations)
        {
            var sectorCounts = allocations
                .GroupBy(allocation => pairsByAllocation[(allocation.MachineId, allocation.RecipeId)])
                .ToDictionary(group => group.Key, group => group.Sum(allocation => allocation.RoundedMachines));
            var throughput = SolveFixedMachineThroughputLp(catalog, request, sectorCounts, space);
            return throughput.Success ? BuildProductionPlanFromThroughput(catalog, sectorCounts, throughput) : null;
        }

        EvaluatedCandidate? TryReinforceBusBottlenecks(EvaluatedCandidate current, ref int trials)
        {
            if (current.Report.Layout is not { } srcLayout) return null;
            var consUtil = current.MachineUtilization
                .Where(kv => string.Equals(kv.Key, geom.ConsumerMachineId, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Value)
                .DefaultIfEmpty(1.0)
                .Average();
            if (consUtil >= 0.98) return null;

            var rechecked = TryReinforceLayout(srcLayout, ref trials);
            if (rechecked is not null && rechecked.NetProfitPerSecond > current.NetProfitPerSecond + Eps)
                OptimizationRunContext.Log($"SIDE_PICKUP_REINFORCED profit={current.NetProfitPerSecond * 60:0.##}->{rechecked.NetProfitPerSecond * 60:0.##}/min");
            return rechecked;
        }

        EvaluatedCandidate? TryReinforceLayout(FactoryLayout srcLayout, ref int trials)
        {
            double slowest = srcLayout.Placeables.Values.OfType<MachineInstance>()
                .SelectMany(m => m.AssignedRecipeIds.Select(r => 1.0 / catalog.Recipes[r].CyclesPerSecond(m.Definition, 1)))
                .DefaultIfEmpty(1.0).Max();
            var (_, after) = TransportTimeline.MeasureProduction(srcLayout, catalog, slowest);

            var trial = new FactoryLayout(srcLayout.Space, srcLayout.Ruleset, srcLayout.Physics);
            foreach (var p in srcLayout.Placeables.Values) trial.AddPlaceable(p);
            foreach (var r in srcLayout.Routes.Values) trial.SetRoute(r);

            var registered = busRouting.TransportPieces ?? [];
            int added = SidePickupPlanner.TryReinforceBottlenecks(trial, catalog, registered, after);
            if (added <= 0) return null;

            trials++;
            return EvaluateMachineMinimum(catalog, request, pairs, trial, busRouting,
                request.MinimumActiveMachines, moduleCopies: 1);
        }

        EvaluatedCandidate? TryShareCompactPickups(FactoryLayout routed, ref int trials)
        {
            var dedicated = routed.Routes.Values.Where(r => r.IsSidePickup).ToArray();
            if (dedicated.Length == 0) return null;

            var trial = new FactoryLayout(routed.Space, routed.Ruleset, routed.Physics);
            foreach (var machine in routed.Placeables.Values) trial.AddPlaceable(machine);
            foreach (var route in routed.Routes.Values.Where(r => !r.IsSidePickup)) trial.SetRoute(route);

            var registered = busRouting.TransportPieces ?? [];
            SidePickupPlanner.Connect(trial, catalog, registered, shareOutputs: true);
            if (dedicated.Any(r => !trial.Routes.ContainsKey(r.NetId))) return null;
            var shared = trial.Routes.Values.Where(r => r.IsSidePickup);
            if (CountTaps(shared) >= CountTaps(dedicated)) return null;

            // Dividir um Limit economiza uma peça, mas cada saída recebe apenas parte das retiradas.
            // Compare o circuito inteiro em funcionamento antes de aceitar a troca.
            trials++;
            return EvaluateMachineMinimum(catalog, request, pairs, trial, busRouting,
                request.MinimumActiveMachines, moduleCopies: 1);

            static int CountTaps(IEnumerable<TransportRoute> routes) => routes.Select(r =>
                (r.Cells[0].PieceId, r.Cells[0].PieceOrigin, r.Cells[0].PieceHeading)).Distinct().Count();
        }

        EvaluatedCandidate? TryBalanceCompactSupply(FactoryLayout routed, Dictionary<RecipeMachinePair, int> trialCounts,
            double incumbent, ref int trials)
        {
            // A cauda de um tronco pode receber mais sobras do que o buffer consegue guardar.
            // Reduzir a coleta deixa espaço livre e testa o fluxo real sem trocar a geometria das retiradas.
            var rawTargets = routed.Routes.Values.Where(route => !route.IsSidePickup)
                .ToLookup(route => route.SourcePort.Key, route => route.TargetPort.Key);
            var extractors0 = OrderedExtractors(ext0Pairs);
            var extractors1 = OrderedExtractors(ext1Pairs);
            EvaluatedCandidate? best = null;
            int available = System.Math.Min(extractors0.Length, extractors1.Length);
            if (available < 2) return null;
            // Sem trocar o circuito, só vale testar uma faixa de carga perto do candidato original.
            int sectors = System.Math.Max(1, geom.ZoneCount);
            var attempts = new[] { sectors, 2 * sectors, available / 8, available / 5, available / 4 }
                .Where(amount => amount > 0 && amount < available).Distinct().Order().ToArray();
            foreach (int amount in attempts)
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                var remainingCounts = new Dictionary<RecipeMachinePair, int>(trialCounts);
                var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var removedPorts = new HashSet<(GridCoord3D, Direction3D, string)>();
                Omit(extractors0.Take(amount), ext0Pairs);
                Omit(extractors1.Take(amount), ext1Pairs);
                var upper = SolveFixedMachineThroughputLp(catalog, request, remainingCounts, buildSpace);
                double minProfit = best?.NetProfitPerSecond ?? incumbent;
                if (!upper.Success || upper.NetProfitPerSecond < minProfit - Eps) break;

                var trial = new FactoryLayout(routed.Space, routed.Ruleset, routed.Physics);
                foreach (var machine in routed.Placeables.Values.Where(m => !removed.Contains(m.InstanceId)))
                    trial.AddPlaceable(machine);
                foreach (var route in routed.Routes.Values.Where(r => !removedPorts.Contains(r.SourcePort.Key)))
                    trial.SetRoute(route);

                trials++;
                var measured = EvaluateMachineMinimum(catalog, request, pairs, trial, busRouting,
                    request.MinimumActiveMachines, moduleCopies: 1);
                if (measured is not null && measured.NetProfitPerSecond >= minProfit - Eps && measured.IsBetterThan(best))
                {
                    best = measured;
                    OptimizationRunContext.Log($"SIDE_PICKUP_BALANCED removed={removed.Count} profit={measured.NetProfitPerSecond * 60:0.##}/min");
                }

                void Omit(IEnumerable<MachineInstance> machines, RecipeMachinePair[] chain)
                {
                    foreach (var machine in machines)
                    {
                        var pair = chain.First(p => p.RecipeId == machine.AssignedRecipeId && p.MachineId == machine.Definition.Id);
                        remainingCounts[pair]--;
                        removed.Add(machine.InstanceId);
                        foreach (var port in machine.GetExternalPorts()) removedPorts.Add(port.Key);
                    }
                }
            }
            return best;

            MachineInstance[] OrderedExtractors(RecipeMachinePair[] chain) =>
                routed.Placeables.Values.OfType<MachineInstance>()
                    .Where(m => m.AssignedRecipeIds.Count == 1 &&
                        chain.Any(p => p.RecipeId == m.AssignedRecipeIds[0] && p.MachineId == m.Definition.Id))
                    // Reduza a alimentação dos processadores em conjunto, evitando esvaziar um setor por vez.
                    .GroupBy(m => m.GetExternalPorts().SelectMany(port => rawTargets[port.Key]).FirstOrDefault())
                    .SelectMany(group => group.OrderBy(m => m.Origin.Y).ThenByDescending(m => m.Origin.Z)
                        .ThenBy(m => m.Origin.X).Select((machine, index) => (machine, index)))
                    .OrderBy(entry => entry.index)
                    .Select(entry => entry.machine)
                    .ToArray();
        }
    }

    /// <summary>
    /// Testa automaticamente um barramento 3D em cascata com duas etapas de consumidores de 2 buffers
    /// (<c>C1 -&gt; C2 -&gt; SellZone</c>) e três cadeias lineares rápidas independentes.
    /// </summary>
    private EvaluatedCandidate? TryEvaluateCascadedDualBus(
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
        if (probeAllocs.Count < 5) return null;

        var emptyRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targetRates = soldItems.ToDictionary(id => id, _ => 1.0, StringComparer.OrdinalIgnoreCase);
        var probeFlows = ProductionFlows.Build(probeAllocs, emptyRates, targetRates, emptyRates, Eps, null, catalog);
        var probePlan = new ProductionPlan(
            ProductionSolveStatus.Optimal, "Sonda de barramento duplo em cascata", 0, probeAllocs,
            exactByMachine, roundedByMachine, emptyRates, emptyRates, probeFlows, 0, 0, 0,
            targetRates: targetRates);

        var allowedRecipes = pairs.Select(p => p.RecipeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unifiedAligned = TryEvaluateUnifiedCascadedDualAlignedBus(
            catalog, request, pairs, contByPair, probePlan, buildSpace, ruleset,
            pOpt, rOpt, effectivePhysics, allowedRecipes, incumbentProfitPerSecond, ref evaluatedCount);
        if (unifiedAligned is not null)
            return unifiedAligned;

        var unified = TryEvaluateUnifiedCascadedDualBus(
            catalog, request, pairs, contByPair, probePlan, buildSpace, ruleset,
            pOpt, rOpt, effectivePhysics, allowedRecipes, incumbentProfitPerSecond, ref evaluatedCount);
        if (unified is not null)
            return unified;

        var geom = SidePickupBusPlacer.TryAnalyzeCascadedDual(
            catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes);
        if (geom is null) return null;

        RecipeMachinePair? FindPair(string rid) =>
            contByPair.Keys.FirstOrDefault(p => string.Equals(p.RecipeId, rid, StringComparison.OrdinalIgnoreCase));

        var c1Pair = FindPair(geom.C1PrimaryRecipeId) ?? FindPair(geom.C1MirrorRecipeId);
        var c2Pair = FindPair(geom.C2PrimaryRecipeId) ?? FindPair(geom.C2MirrorRecipeId);
        var f0Pair = FindPair(geom.Chain0FinalRecipeId);
        var f1Pair = FindPair(geom.Chain1FinalRecipeId);
        var f2Pair = FindPair(geom.Chain2FinalRecipeId);
        var prePairs = geom.Chain0PreRecipeIds.Concat(geom.Chain1PreRecipeIds).Concat(geom.Chain2PreRecipeIds)
            .Select(FindPair).ToArray();
        var ext0Pairs = geom.Chain0ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
        var ext1Pairs = geom.Chain1ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
        var ext2Pairs = geom.Chain2ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
        if (c1Pair is null || c2Pair is null || f0Pair is null || f1Pair is null || f2Pair is null ||
            prePairs.Any(p => p is null) || ext0Pairs.Length == 0 || ext1Pairs.Length == 0 || ext2Pairs.Length == 0)
            return null;

        int sectors = geom.Sectors;
        int consCount = geom.TotalConsumerPairs;
        var counts = new Dictionary<RecipeMachinePair, int>
        {
            [c1Pair] = consCount,
            [c2Pair] = consCount,
            [f0Pair] = sectors,
            [f1Pair] = sectors,
            [f2Pair] = sectors
        };
        foreach (var pp in prePairs)
            counts[pp!] = counts.GetValueOrDefault(pp!) + sectors;

        // Calcula o menor número de extratoras por cadeia suficiente para saturar as consumidoras C2 dos setores.
        bool uniformSectors = sectors > 1 && geom.SectorBounds.All(b => b.Size == geom.SectorBounds[0].Size);
        double c2RatePerPair = c2Pair.CyclesPerSec * c2Pair.Recipe.Inputs.Values.First();
        double totalC2Demand = consCount * c2RatePerPair;
        int NeededExt(RecipeMachinePair[] extPairs, int maxCap)
        {
            double unitRate = extPairs[0].CyclesPerSec * extPairs[0].Recipe.Outputs.Values.Max();
            if (uniformSectors)
            {
                int perSector = (int)System.Math.Ceiling((consCount / (double)sectors) * c2RatePerPair / unitRate - 1e-6);
                int minUniform = System.Math.Max(extPairs.Length, sectors);
                return System.Math.Clamp(perSector * sectors, minUniform, maxCap);
            }
            return System.Math.Clamp((int)System.Math.Ceiling(totalC2Demand / unitRate - 1e-6), extPairs.Length, maxCap);
        }

        int ext0Total = NeededExt(ext0Pairs, geom.MaxExtPerDeck1Chain);
        int ext1Total = NeededExt(ext1Pairs, System.Math.Max(1, geom.MaxExtDeck2Combined / 2));
        int ext2Total = NeededExt(ext2Pairs, System.Math.Max(1, geom.MaxExtDeck2Combined - ext1Total));

        // Se a demanda exceder a capacidade física de um deck, equilibra para baixo mantendo as 3 cadeias proporcionais.
        int step = uniformSectors ? sectors : 1;
        while (ext1Total + ext2Total > geom.MaxExtDeck2Combined && (ext1Total > step || ext2Total > step))
        {
            if (ext1Total >= ext2Total && ext1Total > step) ext1Total -= step;
            else if (ext2Total > step) ext2Total -= step;
            else break;
        }
        while (ext1Total + ext2Total > geom.MaxExtDeck2Combined && (ext1Total > 1 || ext2Total > 1))
        {
            if (ext1Total >= ext2Total && ext1Total > 1) ext1Total--;
            else if (ext2Total > 1) ext2Total--;
        }

        void AssignChainExt(RecipeMachinePair[] extPairs, int total)
        {
            int per = total / extPairs.Length;
            int rem = total % extPairs.Length;
            for (int i = 0; i < extPairs.Length; i++)
                counts[extPairs[i]] = System.Math.Max(1, per + (i < rem ? 1 : 0));
        }
        AssignChainExt(ext0Pairs, ext0Total);
        AssignChainExt(ext1Pairs, ext1Total);
        AssignChainExt(ext2Pairs, ext2Total);

        if (!IsWithinInventoryAndBudget(catalog, request, counts))
            return null;

        var tp = SolveFixedMachineThroughputLp(catalog, request, counts, buildSpace);
        if (!tp.Success || tp.NetProfitPerSecond <= incumbentProfitPerSecond + Eps)
            return null;

        var plan = BuildProductionPlanFromThroughput(catalog, counts, tp);
        var busPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var busRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var pairsByAllocation = pairs.ToDictionary(pair => (pair.MachineId, pair.RecipeId));

        ProductionPlan? PlanSector(BuildSpace space, IReadOnlyList<RecipeAllocation> allocations)
        {
            var sectorCounts = allocations
                .GroupBy(allocation => pairsByAllocation[(allocation.MachineId, allocation.RecipeId)])
                .ToDictionary(group => group.Key, group => group.Sum(allocation => allocation.RoundedMachines));
            var sectorTp = SolveFixedMachineThroughputLp(catalog, request, sectorCounts, space);
            return sectorTp.Success ? BuildProductionPlanFromThroughput(catalog, sectorCounts, sectorTp) : null;
        }

        var busPlan = SidePickupBusPlacer.TryBuildCascadedDual(
            catalog, plan, buildSpace, ruleset, busPlacement, busRouting, geom, allowedRecipes, PlanSector);
        if (busPlan is null || !busPlan.Placement.AllPlaced)
        {
            OptimizationRunContext.Log($"BUS_PLACEMENT_REJECT strategy=cascaded_dual sectors={sectors} machines={counts.Values.Sum()}");
            return null;
        }

        evaluatedCount++;
        OptimizationRunContext.Log($"BUS_TRY strategy=cascaded_dual sectors={sectors} focus={request.FocusItemId ?? "(livre)"} machines={counts.Values.Sum()} est=${tp.NetProfitPerSecond * 60:N1}/min");
        var routed = FlowPortMatcher.TryRouteThroughSidePickups(
            catalog, busPlan.EffectivePlan, busPlan.Placement, busRouting, _routingSolver, busPlan);
        if (routed is null)
        {
            OptimizationRunContext.Log($"BUS_ROUTE_FAIL strategy=cascaded_dual sectors={sectors} machines={counts.Values.Sum()}");
            return null;
        }

        var verified = EvaluateMachineMinimum(catalog, request, pairs, routed,
            busRouting, request.MinimumActiveMachines, moduleCopies: 1);
        if (verified is not null && verified.NetProfitPerSecond > incumbentProfitPerSecond + Eps)
        {
            OptimizationRunContext.Log($"SIDE_PICKUP_BUS_VERIFIED strategy=cascaded_dual machines={verified.Report.Layout!.Placeables.Count} profit={verified.NetProfitPerSecond * 60:0.##}/min");
            return verified;
        }
        return null;
    }

    /// <summary>
    /// Tenta primeiro o barramento 3D em cascata unificado rotacionado em 90° e alinhado às baías
    /// (<c>cascaded_dual_unified_aligned</c>). Caso o fluxo temporal exija folga na cauda,
    /// reforça gargalos laterais e recua até 2 extratoras por cadeia antes de cair no modo horizontal.
    /// </summary>
    private EvaluatedCandidate? TryEvaluateUnifiedCascadedDualAlignedBus(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        Dictionary<RecipeMachinePair, double> contByPair,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        HashSet<string> allowedRecipes,
        double incumbentProfitPerSecond,
        ref int evaluatedCount)
    {
        var geom = SidePickupBusPlacer.TryAnalyzeUnifiedCascadedDualAligned(
            catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes);
        if (geom is null) return null;

        RecipeMachinePair? FindPair(string rid) =>
            contByPair.Keys.FirstOrDefault(p => string.Equals(p.RecipeId, rid, StringComparison.OrdinalIgnoreCase));

        var c1Pair = FindPair(geom.C1PrimaryRecipeId) ?? FindPair(geom.C1MirrorRecipeId);
        var c2Pair = FindPair(geom.C2PrimaryRecipeId) ?? FindPair(geom.C2MirrorRecipeId);
        var f0Pair = FindPair(geom.Chain0FinalRecipeId);
        var f1Pair = FindPair(geom.Chain1FinalRecipeId);
        var f2Pair = FindPair(geom.Chain2FinalRecipeId);
        var pre2Pairs = geom.Chain2PreRecipeIds.Select(FindPair).ToArray();
        var ext0Pairs = geom.Chain0ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
        var ext1Pairs = geom.Chain1ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
        var ext2Pairs = geom.Chain2ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
        if (c1Pair is null || c2Pair is null || f0Pair is null || f1Pair is null || f2Pair is null ||
            pre2Pairs.Any(p => p is null) || ext0Pairs.Length == 0 || ext1Pairs.Length == 0 || ext2Pairs.Length == 0)
            return null;

        int totalPairs = geom.TotalConsumerPairs;
        double c2RatePerPair = c2Pair.CyclesPerSec * c2Pair.Recipe.Inputs.Values.First();
        double extUnitRate = ext0Pairs.Concat(ext1Pairs).Concat(ext2Pairs)
            .Min(ep => ep.CyclesPerSec * ep.Recipe.Outputs.Values.Max());
        int maxNoSurplusExt = (int)System.Math.Floor(totalPairs * c2RatePerPair / extUnitRate + 1e-6);
        int maxExt = System.Math.Min(maxNoSurplusExt, geom.MaxExtPerChain);
        if (maxExt < 1) return null;

        var busPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var busRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var registered = busRouting.TransportPieces ?? [];

        EvaluatedCandidate? TryReinforceOnce(FactoryLayout srcLayout, ref int trials)
        {
            double slowest = srcLayout.Placeables.Values.OfType<MachineInstance>()
                .SelectMany(m => m.AssignedRecipeIds.Select(r => 1.0 / catalog.Recipes[r].CyclesPerSecond(m.Definition, 1)))
                .DefaultIfEmpty(1.0).Max();
            var (_, after) = TransportTimeline.MeasureProduction(srcLayout, catalog, slowest);

            var trial = new FactoryLayout(srcLayout.Space, srcLayout.Ruleset, srcLayout.Physics);
            foreach (var pl in srcLayout.Placeables.Values) trial.AddPlaceable(pl);
            foreach (var rt in srcLayout.Routes.Values) trial.SetRoute(rt);

            int added = SidePickupPlanner.TryReinforceBottlenecks(trial, catalog, registered, after);
            if (added <= 0) return null;

            trials++;
            return EvaluateMachineMinimum(catalog, request, pairs, trial, busRouting,
                request.MinimumActiveMachines, moduleCopies: 1);
        }

        for (int step = 0; step <= 2; step++)
        {
            int extPerChain = maxExt - step;
            if (extPerChain < 1) break;

            var counts = new Dictionary<RecipeMachinePair, int>
            {
                [c1Pair] = totalPairs,
                [c2Pair] = totalPairs,
                [f0Pair] = 1,
                [f1Pair] = 1,
                [f2Pair] = 1
            };
            foreach (var pp in pre2Pairs)
                counts[pp!] = counts.GetValueOrDefault(pp!) + 1;

            void AssignBalanced(RecipeMachinePair[] extPairs, int total)
            {
                int per = total / extPairs.Length;
                int rem = total % extPairs.Length;
                for (int i = 0; i < extPairs.Length; i++)
                    counts[extPairs[i]] = System.Math.Max(1, per + (i < rem ? 1 : 0));
            }
            AssignBalanced(ext0Pairs, extPerChain);
            AssignBalanced(ext1Pairs, extPerChain);
            AssignBalanced(ext2Pairs, extPerChain);

            if (!IsWithinInventoryAndBudget(catalog, request, counts))
                continue;

            var tp = SolveFixedMachineThroughputLp(catalog, request, counts, buildSpace);
            if (!tp.Success || tp.NetProfitPerSecond <= incumbentProfitPerSecond + Eps)
                continue;

            var plan = BuildProductionPlanFromThroughput(catalog, counts, tp);
            var busPlan = SidePickupBusPlacer.TryBuildUnifiedCascadedDualAligned(
                catalog, plan, buildSpace, ruleset, busPlacement, busRouting, allowedRecipes);
            if (busPlan is null || !busPlan.Placement.AllPlaced)
            {
                OptimizationRunContext.Log($"BUS_PLACEMENT_REJECT strategy=cascaded_dual_unified_aligned machines={counts.Values.Sum()}");
                continue;
            }

            evaluatedCount++;
            OptimizationRunContext.Log($"BUS_TRY strategy=cascaded_dual_unified_aligned focus={request.FocusItemId ?? "(livre)"} machines={counts.Values.Sum()} est=${tp.NetProfitPerSecond * 60:N1}/min");
            var routed = FlowPortMatcher.TryRouteThroughSidePickups(
                catalog, busPlan.EffectivePlan, busPlan.Placement, busRouting, _routingSolver, busPlan);
            if (routed is null)
            {
                OptimizationRunContext.Log($"BUS_ROUTE_FAIL strategy=cascaded_dual_unified_aligned machines={counts.Values.Sum()}");
                continue;
            }

            var verified = EvaluateMachineMinimum(catalog, request, pairs, routed,
                busRouting, request.MinimumActiveMachines, moduleCopies: 1);
            bool routedValid = verified is not null ||
                _validationPipeline.Validate(routed, registered, catalog).IsValid;
            if (routedValid && (verified is null || verified.NetProfitPerSecond < tp.NetProfitPerSecond - Eps))
            {
                var reinforced = TryReinforceOnce(verified?.Report.Layout ?? routed, ref evaluatedCount);
                if (reinforced is not null && reinforced.IsBetterThan(verified))
                {
                    OptimizationRunContext.Log($"SIDE_PICKUP_REINFORCED strategy=cascaded_dual_unified_aligned profit={(verified?.NetProfitPerSecond ?? 0) * 60:0.##}->{reinforced.NetProfitPerSecond * 60:0.##}/min");
                    verified = reinforced;
                }
            }

            if (verified is not null && verified.NetProfitPerSecond > incumbentProfitPerSecond + Eps)
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS_VERIFIED strategy=cascaded_dual_unified_aligned machines={verified.Report.Layout!.Placeables.Count} profit={verified.NetProfitPerSecond * 60:0.##}/min");
                return verified;
            }
        }
        return null;
    }

    /// <summary>
    /// Tenta primeiro o barramento 3D em cascata unificado (<c>cascaded_dual_unified</c>), com
    /// corredor central de dupla face, <c>SellZone</c> compartilhada e 1 único conjunto de processadores.
    /// Se a capacidade máxima exata falhar na simulação temporal, recua 1 linha no Deck 2 Norte.
    /// </summary>
    private EvaluatedCandidate? TryEvaluateUnifiedCascadedDualBus(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        Dictionary<RecipeMachinePair, double> contByPair,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        HashSet<string> allowedRecipes,
        double incumbentProfitPerSecond,
        ref int evaluatedCount)
    {
        var baseGeom = SidePickupBusPlacer.TryAnalyzeUnifiedCascadedDual(
            catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes);
        if (baseGeom is null) return null;

        RecipeMachinePair? FindPair(string rid) =>
            contByPair.Keys.FirstOrDefault(p => string.Equals(p.RecipeId, rid, StringComparison.OrdinalIgnoreCase));

        var attempts = new List<UnifiedCascadedDualGeometry> { baseGeom };
        if (baseGeom.D2NorthRows > 2)
        {
            var fallback = SidePickupBusPlacer.TryAnalyzeUnifiedCascadedDual(
                catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes,
                d2NorthRowsOverride: baseGeom.D2NorthRows - 1);
            if (fallback is not null && fallback.MaxExtPerChain < baseGeom.MaxExtPerChain)
                attempts.Add(fallback);
        }

        var busPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var busRouting = rOpt with { AllowIntermediateRoutingLayers = true };

        foreach (var geom in attempts)
        {
            var c1Pair = FindPair(geom.C1PrimaryRecipeId) ?? FindPair(geom.C1MirrorRecipeId);
            var c2Pair = FindPair(geom.C2PrimaryRecipeId) ?? FindPair(geom.C2MirrorRecipeId);
            var f0Pair = FindPair(geom.Chain0FinalRecipeId);
            var f1Pair = FindPair(geom.Chain1FinalRecipeId);
            var f2Pair = FindPair(geom.Chain2FinalRecipeId);
            var pre2Pairs = geom.Chain2PreRecipeIds.Select(FindPair).ToArray();
            var ext0Pairs = geom.Chain0ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
            var ext1Pairs = geom.Chain1ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
            var ext2Pairs = geom.Chain2ExtractorRecipeIds.Select(FindPair).Where(p => p is not null).Select(p => p!).ToArray();
            if (c1Pair is null || c2Pair is null || f0Pair is null || f1Pair is null || f2Pair is null ||
                pre2Pairs.Any(p => p is null) || ext0Pairs.Length == 0 || ext1Pairs.Length == 0 || ext2Pairs.Length == 0)
                return null;

            int totalPairs = geom.TotalConsumerPairs;
            double c2RatePerPair = c2Pair.CyclesPerSec * c2Pair.Recipe.Inputs.Values.First();
            double extUnitRate = ext0Pairs.Concat(ext1Pairs).Concat(ext2Pairs)
                .Min(ep => ep.CyclesPerSec * ep.Recipe.Outputs.Values.Max());
            int maxNoSurplusExt = (int)System.Math.Floor(totalPairs * c2RatePerPair / extUnitRate + 1e-6);
            int extPerChain = System.Math.Min(maxNoSurplusExt, geom.MaxExtPerChain);
            if (extPerChain < 1) continue;

            var counts = new Dictionary<RecipeMachinePair, int>
            {
                [c1Pair] = totalPairs,
                [c2Pair] = totalPairs,
                [f0Pair] = 1,
                [f1Pair] = 1,
                [f2Pair] = 1
            };
            foreach (var pp in pre2Pairs)
                counts[pp!] = counts.GetValueOrDefault(pp!) + 1;

            void AssignBalanced(RecipeMachinePair[] extPairs, int total)
            {
                int per = total / extPairs.Length;
                int rem = total % extPairs.Length;
                for (int i = 0; i < extPairs.Length; i++)
                    counts[extPairs[i]] = System.Math.Max(1, per + (i < rem ? 1 : 0));
            }
            AssignBalanced(ext0Pairs, extPerChain);
            AssignBalanced(ext1Pairs, extPerChain);
            AssignBalanced(ext2Pairs, extPerChain);

            if (!IsWithinInventoryAndBudget(catalog, request, counts))
                continue;

            var tp = SolveFixedMachineThroughputLp(catalog, request, counts, buildSpace);
            if (!tp.Success || tp.NetProfitPerSecond <= incumbentProfitPerSecond + Eps)
                continue;

            var plan = BuildProductionPlanFromThroughput(catalog, counts, tp);
            var busPlan = SidePickupBusPlacer.TryBuildUnifiedCascadedDual(
                catalog, plan, buildSpace, ruleset, busPlacement, busRouting, geom, allowedRecipes);
            if (busPlan is null || !busPlan.Placement.AllPlaced)
            {
                OptimizationRunContext.Log($"BUS_PLACEMENT_REJECT strategy=cascaded_dual_unified machines={counts.Values.Sum()}");
                continue;
            }

            evaluatedCount++;
            OptimizationRunContext.Log($"BUS_TRY strategy=cascaded_dual_unified focus={request.FocusItemId ?? "(livre)"} machines={counts.Values.Sum()} est=${tp.NetProfitPerSecond * 60:N1}/min");
            var routed = FlowPortMatcher.TryRouteThroughSidePickups(
                catalog, busPlan.EffectivePlan, busPlan.Placement, busRouting, _routingSolver, busPlan);
            if (routed is null)
            {
                OptimizationRunContext.Log($"BUS_ROUTE_FAIL strategy=cascaded_dual_unified machines={counts.Values.Sum()}");
                continue;
            }

            var verified = EvaluateMachineMinimum(catalog, request, pairs, routed,
                busRouting, request.MinimumActiveMachines, moduleCopies: 1);
            if (verified is not null && verified.NetProfitPerSecond > incumbentProfitPerSecond + Eps)
            {
                OptimizationRunContext.Log($"SIDE_PICKUP_BUS_VERIFIED strategy=cascaded_dual_unified machines={verified.Report.Layout!.Placeables.Count} profit={verified.NetProfitPerSecond * 60:0.##}/min");
                return verified;
            }
        }
        return null;
    }
}
