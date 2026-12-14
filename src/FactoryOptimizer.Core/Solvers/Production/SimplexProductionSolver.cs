using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Solvers.Math;

namespace FactoryOptimizer.Core.Solvers.Production;

/// <summary>
/// Resolve a cadeia de produÃ§Ã£o globalmente via ProgramaÃ§Ã£o Linear.
/// Trata nativamente receitas alternativas, subprodutos reaproveitados, loops de reciclagem,
/// limites de mÃ¡quinas/recursos/energia e referÃªncias por tags '@'.
/// </summary>
public sealed class SimplexProductionSolver : IProductionSolver
{
    private const double ActivityEps = 1e-7;

    private readonly ILinearProgramSolver _lpSolver;

    private sealed record RecipeMachineVar(int VarIndex, RecipeDef Recipe, MachineDef Machine, double CyclesPerSecPerMachine);
    private sealed record TagBridgeVar(int VarIndex, string ConcreteItemId, string TagToken, bool IsInputBridge);

    /// <summary>InjeÃ§Ã£o de dependÃªncia: permite plugar qualquer solver LP que implemente ILinearProgramSolver.</summary>
    public SimplexProductionSolver(ILinearProgramSolver? lpSolver = null)
    {
        _lpSolver = lpSolver ?? new TwoPhaseSimplexSolver();
    }

    public ProductionPlan Solve(FactoryCatalog catalog, ProductionRequest request)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(request);

        bool hasPositiveTargets = request.TargetRates.Values.Any(v => v > ActivityEps);
        bool isProfitMode = request.Objective.RevenueWeight > 0.0;
        var unknownTargets = request.TargetRates.Where(target => target.Value > ActivityEps &&
            !catalog.Items.ContainsKey(target.Key) &&
            (!TagSet.IsReferenceSelector(target.Key) || catalog.FindItemsMatchingReference(target.Key).Count == 0)).Select(target => target.Key).ToArray();
        if (unknownTargets.Length > 0)
            return ProductionPlan.Failed(ProductionSolveStatus.InvalidInput,
                $"Cadastre os itens ou marcadores da meta: {string.Join(", ", unknownTargets)}.");

        if (!hasPositiveTargets && !isProfitMode)
        {
            return ProductionPlan.Failed(
                ProductionSolveStatus.InvalidInput,
                "Informe ao menos uma meta de produÃ§Ã£o positiva ou use um objetivo de lucro com limites.");
        }

        var lp = new LinearProgram(OptimizationSense.Minimize);
        var obj = request.Objective;

        // Os fluxos do LP são ciclos/s. Uma receita rápida ainda tem atividade mesmo se usar uma fração minúscula de máquina.
        var recipeVars = new List<RecipeMachineVar>();
        var producedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allItemTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var itemId in catalog.Items.Keys) allItemTokens.Add(itemId);
        foreach (var itemId in request.TargetRates.Keys) allItemTokens.Add(itemId);
        foreach (var itemId in request.RawSupplyLimits.Keys) allItemTokens.Add(itemId);

        foreach (var recipe in catalog.Recipes.Values)
        {
            if (!request.RecipeFilter.Allows(recipe.Id, recipe.Tags))
                continue;

            var compatibleMachines = catalog.FindCompatibleMachines(recipe)
                .Where(m => request.MachineFilter.Allows(m.Id, m.Tags))
                .ToList();

            foreach (var machine in compatibleMachines)
            {
                double cyclesPerSec = TransportCapacityEstimator.EstimateEffectiveMaxCyclesPerSecond(catalog, recipe, machine, request.GlobalSpeedBonus);
                double footprint = machine.Size.X * (double)machine.Size.Z;
                double powerPerMachine = machine.PowerUsage + recipe.ExtraPower;

                double costCoef =
                    obj.MachineWeight * 1.0 +
                    obj.FootprintAreaWeight * footprint +
                    obj.PowerWeight * powerPerMachine;

                int varIdx = lp.AddVariable($"cycles[{recipe.Id}@{machine.Id}]", costCoef / cyclesPerSec);
                recipeVars.Add(new RecipeMachineVar(varIdx, recipe, machine, cyclesPerSec));

                foreach (var inp in recipe.Inputs.Keys) allItemTokens.Add(inp);
                foreach (var outp in recipe.Outputs.Keys)
                {
                    allItemTokens.Add(outp);
                    producedTokens.Add(outp);
                }
            }
        }

        // 2. Pontes lineares para tags '@' (evita explosÃ£o combinatÃ³ria em receitas genÃ©ricas)
        //    - Se uma receita consome '@madeira', cada item concreto com '@madeira' ganha uma ponte: item -> @madeira
        //    - Se uma receita produz '@placa', cada item concreto com '@placa' ganha uma ponte: @placa -> item
        var tagBridges = new List<TagBridgeVar>();
        var concreteItemsProducedByTag = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in allItemTokens.Where(TagSet.IsReferenceSelector).ToList())
        {
            var matchingItems = catalog.FindItemsMatchingReference(token);
            bool usedAsInput = recipeVars.Any(v => v.Recipe.Inputs.ContainsKey(token));
            bool usedAsOutput = producedTokens.Contains(token);

            foreach (var item in matchingItems)
            {
                if (usedAsInput)
                {
                    int bridgeIdx = lp.AddVariable($"tag_in[{item.Id}->{token}]", 0.0);
                    tagBridges.Add(new TagBridgeVar(bridgeIdx, item.Id, token, IsInputBridge: true));
                }

                if (usedAsOutput)
                {
                    int bridgeIdx = lp.AddVariable($"tag_out[{token}->{item.Id}]", 0.0);
                    tagBridges.Add(new TagBridgeVar(bridgeIdx, item.Id, token, IsInputBridge: false));
                    concreteItemsProducedByTag.Add(item.Id);
                }
            }
        }

        // 3. VariÃ¡veis de fornecimento externo (matÃ©rias-primas) e excedentes (sobra / venda)
        var rawVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var surplusVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in allItemTokens.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            bool isTag = TagSet.IsReferenceSelector(token);
            double unitValue = catalog.Items.TryGetValue(token, out var itemDef) ? itemDef.EstimateTotalMoneyValue(catalog) : 0.0;
            double rawUnitCost = request.RawSupplyCosts.TryGetValue(token, out var explicitCost)
                ? explicitCost
                : unitValue;

            bool isExplicitRaw = itemDef is { IsRawResource: true };
            bool hasProducer = producedTokens.Contains(token) || concreteItemsProducedByTag.Contains(token);
            bool canImportExternally = !isTag && (
                !hasProducer
                || isExplicitRaw
                || request.RawSupplyLimits.ContainsKey(token)
                || request.AllowExternalImportForAllItems);

            if (canImportExternally)
            {
                double rawObjCoef = obj.RawCostWeight * rawUnitCost + obj.RawQuantityWeight;
                rawVars[token] = lp.AddVariable($"raw[{token}]", rawObjCoef);
            }

            if (request.AllowSurplus && !isTag)
            {
                // Se RevenueWeight > 0, excedentes podem ser vendidos (sinal negativo na minimizaÃ§Ã£o)
                double surplusObjCoef = obj.SurplusPenaltyWeight - (obj.RevenueWeight * unitValue);
                surplusVars[token] = lp.AddVariable($"surplus[{token}]", surplusObjCoef);
            }
        }

        // 4. RestriÃ§Ãµes de conservaÃ§Ã£o de massa por item/tag:
        //    sum(prod - cons) * m_v + bridge_in/out + raw_i - surplus_i == target_i
        foreach (var token in allItemTokens.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            var rowCoefs = new Dictionary<int, double>();

            foreach (var rv in recipeVars)
            {
                double netPerCycle = 0.0;
                if (rv.Recipe.Outputs.TryGetValue(token, out var outQty)) netPerCycle += outQty;
                if (rv.Recipe.Inputs.TryGetValue(token, out var inQty)) netPerCycle -= inQty;

                if (System.Math.Abs(netPerCycle) > 1e-15)
                {
                    rowCoefs[rv.VarIndex] = netPerCycle;
                }
            }

            foreach (var bridge in tagBridges)
            {
                if (bridge.IsInputBridge)
                {
                    // item -> @tag: consome 1 do item concreto, fornece 1 para a @tag
                    if (string.Equals(token, bridge.ConcreteItemId, StringComparison.OrdinalIgnoreCase))
                        rowCoefs[bridge.VarIndex] = rowCoefs.GetValueOrDefault(bridge.VarIndex) - 1.0;
                    else if (string.Equals(token, bridge.TagToken, StringComparison.OrdinalIgnoreCase))
                        rowCoefs[bridge.VarIndex] = rowCoefs.GetValueOrDefault(bridge.VarIndex) + 1.0;
                }
                else
                {
                    // @tag -> item: consome 1 da @tag, fornece 1 para o item concreto
                    if (string.Equals(token, bridge.TagToken, StringComparison.OrdinalIgnoreCase))
                        rowCoefs[bridge.VarIndex] = rowCoefs.GetValueOrDefault(bridge.VarIndex) - 1.0;
                    else if (string.Equals(token, bridge.ConcreteItemId, StringComparison.OrdinalIgnoreCase))
                        rowCoefs[bridge.VarIndex] = rowCoefs.GetValueOrDefault(bridge.VarIndex) + 1.0;
                }
            }

            if (rawVars.TryGetValue(token, out var rawIdx))
                rowCoefs[rawIdx] = 1.0;

            if (surplusVars.TryGetValue(token, out var surplusIdx))
                rowCoefs[surplusIdx] = -1.0;

            double targetDemand = request.TargetRates.GetValueOrDefault(token, 0.0);

            if (rowCoefs.Count > 0 || targetDemand > 0.0)
            {
                lp.AddConstraint($"bal[{token}]", rowCoefs, ConstraintSense.Equal, targetDemand);
            }
        }

        // 5. Limites de fornecimento de matÃ©rias-primas
        foreach (var (itemId, limit) in request.RawSupplyLimits)
        {
            if (rawVars.TryGetValue(itemId, out var rawIdx))
            {
                lp.AddConstraint(
                    $"raw_cap[{itemId}]",
                    new Dictionary<int, double> { [rawIdx] = 1.0 },
                    ConstraintSense.LessOrEqual,
                    limit);
            }
        }

        // 6. Limites por tipo de mÃ¡quina
        foreach (var (machineId, maxCount) in request.MachineLimits)
        {
            var coefs = new Dictionary<int, double>();
            foreach (var rv in recipeVars.Where(v => string.Equals(v.Machine.Id, machineId, StringComparison.OrdinalIgnoreCase)))
                coefs[rv.VarIndex] = 1 / rv.CyclesPerSecPerMachine;

            if (coefs.Count > 0)
                lp.AddConstraint($"mach_cap[{machineId}]", coefs, ConstraintSense.LessOrEqual, maxCount);
        }

        // 7. Limite global de mÃ¡quinas, energia e Ã¡rea
        if (request.MaxTotalMachines.HasValue && recipeVars.Count > 0)
        {
            var coefs = recipeVars.ToDictionary(v => v.VarIndex, v => 1.0 / v.CyclesPerSecPerMachine);
            lp.AddConstraint("max_total_machines", coefs, ConstraintSense.LessOrEqual, request.MaxTotalMachines.Value);
        }

        if (request.MaxTotalPower.HasValue && recipeVars.Count > 0)
        {
            var coefs = new Dictionary<int, double>();
            foreach (var rv in recipeVars)
            {
                double power = rv.Machine.PowerUsage + rv.Recipe.ExtraPower;
                if (power > 0.0) coefs[rv.VarIndex] = power / rv.CyclesPerSecPerMachine;
            }
            if (coefs.Count > 0)
                lp.AddConstraint("max_total_power", coefs, ConstraintSense.LessOrEqual, request.MaxTotalPower.Value);
        }

        if (request.MaxFootprintArea.HasValue && recipeVars.Count > 0)
        {
            var coefs = recipeVars.ToDictionary(v => v.VarIndex, v => (v.Machine.Size.X * (double)v.Machine.Size.Z) / v.CyclesPerSecPerMachine);
            lp.AddConstraint("max_footprint_area", coefs, ConstraintSense.LessOrEqual, request.MaxFootprintArea.Value);
        }

        // 8. Executa o solver Simplex de Duas Fases
        var result = _lpSolver.Solve(lp);

        if (result.Status == SimplexStatus.Infeasible)
        {
            return ProductionPlan.Failed(
                ProductionSolveStatus.Infeasible,
                "InviÃ¡vel: nÃ£o existe combinaÃ§Ã£o de receitas que atenda Ã s metas dentro dos limites configurados.",
                result.Iterations);
        }

        if (result.Status == SimplexStatus.Unbounded)
        {
            return ProductionPlan.Failed(
                ProductionSolveStatus.Unbounded,
                "Ilimitado: o objetivo pode crescer indefinidamente. Defina limites de mÃ¡quinas, recursos ou Ã¡rea.",
                result.Iterations);
        }

        if (result.Status != SimplexStatus.Optimal)
        {
            return ProductionPlan.Failed(
                ProductionSolveStatus.IterationLimitReached,
                "Limite de iteraÃ§Ãµes do solver atingido antes da convergÃªncia.",
                result.Iterations);
        }

        // 9. ReconstrÃ³i o plano estruturado de produÃ§Ã£o a partir da soluÃ§Ã£o Ã³tima
        return BuildPlanFromSolution(catalog, request, recipeVars, rawVars, surplusVars, tagBridges, result);
    }

    private static ProductionPlan BuildPlanFromSolution(
        FactoryCatalog catalog,
        ProductionRequest request,
        List<RecipeMachineVar> recipeVars,
        Dictionary<string, int> rawVars,
        Dictionary<string, int> surplusVars,
        List<TagBridgeVar> tagBridges,
        SimplexResult result)
    {
        var allocations = new List<RecipeAllocation>();
        var exactByMachine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var roundedByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        double totalPower = 0.0;
        double totalArea = 0.0;

        foreach (var rv in recipeVars)
        {
            double totalCyclesPerSec = result.VariableValues[rv.VarIndex];
            double exactMachines = totalCyclesPerSec / rv.CyclesPerSecPerMachine;
            if (totalCyclesPerSec <= ActivityEps && exactMachines <= ActivityEps)
                continue;

            int roundedMachines = System.Math.Max(1, (int)System.Math.Ceiling(exactMachines - 1e-9));
            double power = exactMachines * (rv.Machine.PowerUsage + rv.Recipe.ExtraPower);
            double area = exactMachines * (rv.Machine.Size.X * (double)rv.Machine.Size.Z);

            var inputs = rv.Recipe.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * totalCyclesPerSec, StringComparer.OrdinalIgnoreCase);
            var outputs = rv.Recipe.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * totalCyclesPerSec, StringComparer.OrdinalIgnoreCase);

            allocations.Add(new RecipeAllocation(
                rv.Recipe.Id,
                rv.Machine.Id,
                exactMachines,
                roundedMachines,
                totalCyclesPerSec,
                power,
                area,
                inputs,
                outputs));

            exactByMachine[rv.Machine.Id] = exactByMachine.GetValueOrDefault(rv.Machine.Id) + exactMachines;
            totalPower += power;
            totalArea += area;
        }

        foreach (var (machineId, exactTotal) in exactByMachine)
            roundedByMachine[machineId] = System.Math.Max(1, (int)System.Math.Ceiling(exactTotal - 1e-9));

        var rawRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (itemId, varIdx) in rawVars)
        {
            double rate = result.VariableValues[varIdx];
            if (rate > ActivityEps)
                rawRates[itemId] = rate;
        }

        var surplusRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (itemId, varIdx) in surplusVars)
        {
            double rate = result.VariableValues[varIdx];
            if (rate > ActivityEps)
                surplusRates[itemId] = rate;
        }

        // Calcula lucro lÃ­quido/s real (Receita de metas + excedentes vendidos - custo de MP - custo de energia)
        double revenue = 0.0;
        foreach (var (itemId, rate) in request.TargetRates)
        {
            if (catalog.Items.TryGetValue(itemId, out var item))
                revenue += item.EstimateTotalMoneyValue(catalog) * rate;
        }
        if (request.Objective.RevenueWeight > 0.0)
        {
            foreach (var (itemId, rate) in surplusRates)
            {
                if (catalog.Items.TryGetValue(itemId, out var item))
                    revenue += item.EstimateTotalMoneyValue(catalog) * rate;
            }
        }

        double rawCost = 0.0;
        foreach (var (itemId, rate) in rawRates)
        {
            double unitCost = request.RawSupplyCosts.TryGetValue(itemId, out var explicitCost)
                ? explicitCost
                : (catalog.Items.TryGetValue(itemId, out var item) ? item.EstimateTotalMoneyValue(catalog) : 0.0);
            rawCost += unitCost * rate;
        }

        double powerCost = totalPower * (request.Objective.RevenueWeight > 0.0 ? request.Objective.PowerWeight : 0.0);
        double netProfit = revenue - rawCost - powerCost;

        // Monta grafo de fluxo lÃ³gico (produtor -> consumidor) para alimentar Posicionador e Roteador
        var flows = ProductionFlows.Build(allocations, rawRates, request.TargetRates, surplusRates, ActivityEps);
        var transfers = tagBridges.Where(bridge => result.VariableValues[bridge.VarIndex] > ActivityEps)
            .Select(bridge => new ResolvedTagTransfer(bridge.ConcreteItemId, bridge.TagToken, bridge.IsInputBridge,
                result.VariableValues[bridge.VarIndex])).ToArray();

        return new ProductionPlan(
            status: ProductionSolveStatus.Optimal,
            message: $"Ã“timo global provado pelo Simplex em {result.Iterations} iteraÃ§Ã£o(Ãµes) ({request.Objective.Name}).",
            simplexIterations: result.Iterations,
            allocations: allocations,
            exactMachinesByType: exactByMachine,
            roundedMachinesByType: roundedByMachine,
            rawMaterialRates: rawRates,
            surplusRates: surplusRates,
            flowRequirements: flows,
            totalPower: totalPower,
            totalFootprintArea: totalArea,
            netProfitPerSecond: netProfit,
            dependencyFlows: transfers.Length == 0 ? flows :
                ProductionFlows.Build(allocations, rawRates, request.TargetRates, surplusRates, ActivityEps, transfers),
            targetRates: request.TargetRates);
    }

}
