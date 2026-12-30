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
        var geom = LinearDeckChainPlacer.TryAnalyze(catalog, probePlan, buildSpace, ruleset, rOpt, allowedRecipes);
        if (geom is null || geom.ExtractorRecipeIds.Count == 0)
        {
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

        if (request.MaxTotalMachines is { } maxTotal)
        {
            while (maxExt >= 1)
            {
                int ch = System.Math.Max(1, (int)System.Math.Ceiling(maxExt * geom.ExtractorUnitRatePerSecond / geom.EffectiveChainRatePerSecond - 1e-6));
                if (maxExt + ch * stagePairs.Length <= maxTotal) break;
                maxExt--;
            }
        }

        if (request.MaxTotalPower is { } maxPower)
        {
            double extPow = extPair.Machine.PowerUsage + extPair.Recipe.ExtraPower;
            double chainPow = stagePairs.Sum(sp => sp!.Machine.PowerUsage + sp.Recipe.ExtraPower);
            while (maxExt >= 1)
            {
                int ch = System.Math.Max(1, (int)System.Math.Ceiling(maxExt * geom.ExtractorUnitRatePerSecond / geom.EffectiveChainRatePerSecond - 1e-6));
                if (maxExt * extPow + ch * chainPow <= maxPower + Eps) break;
                maxExt--;
            }
        }

        if (maxExt < 1) return null;

        int chainsNeeded = System.Math.Max(1, (int)System.Math.Ceiling(
            maxExt * geom.ExtractorUnitRatePerSecond / geom.EffectiveChainRatePerSecond - 1e-6));
        Dictionary<RecipeMachinePair, int> MakeCounts(int ext, int chains)
        {
            var dict = new Dictionary<RecipeMachinePair, int> { [extPair] = ext };
            foreach (var sp in stagePairs)
                dict[sp!] = dict.GetValueOrDefault(sp!) + chains;
            return dict;
        }

        // Respeita orçamento de compra reduzindo extratoras se necessário.
        while (maxExt >= 1 && !IsWithinInventoryAndBudget(catalog, request, MakeCounts(maxExt, chainsNeeded)))
        {
            maxExt--;
            chainsNeeded = System.Math.Max(1, (int)System.Math.Ceiling(
                maxExt * geom.ExtractorUnitRatePerSecond / geom.EffectiveChainRatePerSecond - 1e-6));
        }
        if (maxExt < 1) return null;

        var layeredPlacement = WithOpenCorridors(pOpt) with { Physics = effectivePhysics };
        var layeredRouting = rOpt with { AllowIntermediateRoutingLayers = true };
        var runCtrl = OptimizationRunContext.Current;
        using var layeredWork = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;

        var trialCounts = MakeCounts(maxExt, chainsNeeded);
        var tp = SolveFixedMachineThroughputLp(catalog, request, trialCounts, buildSpace);
        if (!tp.Success || tp.NetProfitPerSecond <= incumbentProfitPerSecond + Eps)
            return null;

        OptimizationRunContext.Log($"LAYERED_TRY focus={request.FocusItemId ?? "(livre)"} ext={maxExt} chains={chainsNeeded} stack={geom.UsesPreStacking} est=${tp.NetProfitPerSecond * 60:N1}/min");
        var built = LinearDeckChainPlacer.TryBuild(
            catalog, probePlan, buildSpace, ruleset, layeredPlacement, layeredRouting, _routingSolver,
            maxExt, chainsNeeded, geom);
        if (built is null) return null;

        evaluatedCount++;
        var val = _validationPipeline.Validate(built.Layout, layeredRouting.TransportPieces, catalog);
        if (!val.IsValid)
        {
            OptimizationRunContext.Log($"LAYERED_REJECT validation errors={val.Errors.Count} [{string.Join("; ", val.Errors.Take(5).Select(e => $"{e.Code}:{e.Message}"))}]");
            return null;
        }
        var verified = EvaluateMachineMinimum(catalog, request, pairs, built.Layout,
            layeredRouting, request.MinimumActiveMachines, moduleCopies: 1);
        if (verified is not null && verified.NetProfitPerSecond > incumbentProfitPerSecond + Eps)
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
            OptimizationRunContext.Log($"LAYERED_REJECT profit={verified.NetProfitPerSecond * 60:0.##}/min <= {incumbentProfitPerSecond * 60:0.##}/min");
        }
        return null;
    }
}
