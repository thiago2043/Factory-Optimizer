using FactoryOptimizer.Core.Domain;

namespace FactoryOptimizer.Core.Solvers.Production;

/// <summary>Status final do planejamento de produÃ§Ã£o.</summary>
public enum ProductionSolveStatus
{
    Optimal               = 0,
    Infeasible            = 1,
    Unbounded             = 2,
    InvalidInput          = 3,
    IterationLimitReached = 4
}

/// <summary>
/// Value Object que parametriza a funÃ§Ã£o objetivo linear da fÃ¡brica.
/// Todos os critÃ©rios sÃ£o combinados em uma minimizaÃ§Ã£o Ãºnica:
/// Z = w_mach*MÃ¡quinas + w_area*Ãrea + w_power*Energia + w_rawCost*CustoMP + w_rawQty*QtdMP + w_surplus*Sobra - w_rev*ReceitaExtra
/// </summary>
public sealed record ProductionObjective(
    string Name,
    double MachineWeight        = 1.0,
    double FootprintAreaWeight  = 0.0,
    double PowerWeight          = 0.0,
    double RawCostWeight        = 0.0,
    double RawQuantityWeight    = 1e-5,
    double SurplusPenaltyWeight = 1e-6,
    double RevenueWeight        = 0.0)
{
    /// <summary>Minimiza o total de mÃ¡quinas (desempatando por menos matÃ©rias-primas e sobra).</summary>
    public static ProductionObjective MinimizeMachines() => new(
        Name: "Menos MÃ¡quinas",
        MachineWeight: 1.0,
        FootprintAreaWeight: 1e-4,
        RawQuantityWeight: 1e-5,
        SurplusPenaltyWeight: 1e-6);

    /// <summary>Minimiza a Ã¡rea ocupada no chÃ£o (ideal para plots apertadas).</summary>
    public static ProductionObjective MinimizeFootprint() => new(
        Name: "Menor Ãrea (Compacto)",
        MachineWeight: 1e-3,
        FootprintAreaWeight: 1.0,
        RawQuantityWeight: 1e-5,
        SurplusPenaltyWeight: 1e-6);

    /// <summary>Minimiza o consumo total de energia da fÃ¡brica.</summary>
    public static ProductionObjective MinimizePower() => new(
        Name: "Menor Energia",
        MachineWeight: 1e-3,
        PowerWeight: 1.0,
        RawQuantityWeight: 1e-5,
        SurplusPenaltyWeight: 1e-6);

    /// <summary>Minimiza o custo monetÃ¡rio de matÃ©rias-primas consumidas.</summary>
    public static ProductionObjective MinimizeRawCost() => new(
        Name: "Menor Custo de MatÃ©ria-Prima",
        MachineWeight: 1e-4,
        RawCostWeight: 1.0,
        RawQuantityWeight: 1e-5,
        SurplusPenaltyWeight: 1e-6);

    /// <summary>
    /// Maximiza o lucro lÃ­quido/s (Receita de vendas - Custo de MP - Custo de energia).
    /// Requer limites de mÃ¡quinas, recursos ou Ã¡rea para ser limitado (bounded).
    /// </summary>
    public static ProductionObjective MaximizeProfit(double energyCostPerUnit = 0.0) => new(
        Name: "Maior Lucro/s",
        MachineWeight: 1e-5,
        PowerWeight: energyCostPerUnit,
        RawCostWeight: 1.0,
        RawQuantityWeight: 1e-6,
        SurplusPenaltyWeight: 0.0,
        RevenueWeight: 1.0);
}

/// <summary>
/// RequisiÃ§Ã£o encapsulada para o solver de produÃ§Ã£o.
/// </summary>
public sealed record ProductionRequest
{
    public IReadOnlyDictionary<string, double> TargetRates { get; }
    public double GlobalSpeedBonus { get; }
    public ProductionObjective Objective { get; }
    public IReadOnlyDictionary<string, double> RawSupplyLimits { get; }
    public IReadOnlyDictionary<string, double> RawSupplyCosts { get; }
    public IReadOnlyDictionary<string, double> MachineLimits { get; }
    public double? MaxTotalPower { get; }
    public double? MaxFootprintArea { get; }
    public double? MaxTotalMachines { get; }
    public TagFilter RecipeFilter { get; init; }
    public TagFilter MachineFilter { get; }
    public bool AllowSurplus { get; }
    public bool AllowExternalImportForAllItems { get; }

    public ProductionRequest(
        IReadOnlyDictionary<string, double>? targetRates = null,
        ProductionObjective? objective = null,
        double globalSpeedBonus = 1.0,
        IReadOnlyDictionary<string, double>? rawSupplyLimits = null,
        IReadOnlyDictionary<string, double>? rawSupplyCosts = null,
        IReadOnlyDictionary<string, double>? machineLimits = null,
        double? maxTotalPower = null,
        double? maxFootprintArea = null,
        double? maxTotalMachines = null,
        TagFilter? recipeFilter = null,
        TagFilter? machineFilter = null,
        bool allowSurplus = true,
        bool allowExternalImportForAllItems = false)
    {
        if (globalSpeedBonus <= 0 || !double.IsFinite(globalSpeedBonus))
            throw new ArgumentOutOfRangeException(nameof(globalSpeedBonus), "BÃ´nus de velocidade deve ser positivo.");

        TargetRates = NormalizeNonNegativeMap(targetRates);
        Objective = objective ?? ProductionObjective.MinimizeMachines();
        GlobalSpeedBonus = globalSpeedBonus;
        RawSupplyLimits = NormalizeNonNegativeMap(rawSupplyLimits);
        RawSupplyCosts = NormalizeNonNegativeMap(rawSupplyCosts);
        MachineLimits = NormalizeNonNegativeMap(machineLimits);
        MaxTotalPower = maxTotalPower;
        MaxFootprintArea = maxFootprintArea;
        MaxTotalMachines = maxTotalMachines;
        RecipeFilter = recipeFilter ?? TagFilter.AllowAll;
        MachineFilter = machineFilter ?? TagFilter.AllowAll;
        AllowSurplus = allowSurplus;
        AllowExternalImportForAllItems = allowExternalImportForAllItems;
    }

    private static IReadOnlyDictionary<string, double> NormalizeNonNegativeMap(IReadOnlyDictionary<string, double>? source)
    {
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return dict;

        foreach (var (rawKey, val) in source)
        {
            if (val < 0 || !double.IsFinite(val))
                throw new ArgumentOutOfRangeException(nameof(source), $"Valor invÃ¡lido para '{rawKey}': {val}.");
            dict[TagSet.NormalizeId(rawKey)] = val;
        }
        return dict;
    }
}

/// <summary>AlocaÃ§Ã£o Ã³tima calculada para um par (Receita, MÃ¡quina).</summary>
public sealed record RecipeAllocation(
    string RecipeId,
    string MachineId,
    double ExactMachines,
    int RoundedMachines,
    double CyclesPerSecond,
    double PowerUsage,
    double ExactFootprintArea,
    IReadOnlyDictionary<string, double> InputRates,
    IReadOnlyDictionary<string, double> OutputRates);

/// <summary>
/// Aresta lÃ³gica de fluxo de material (quem produz -> quem consome).
/// Alimenta diretamente as prÃ³ximas camadas (Agrupamento de MÃ³dulos, Posicionamento e Roteamento 3D).
/// </summary>
public sealed record ItemFlowRequirement(
    string ItemId,
    string SourceId,
    string TargetId,
    double RatePerSecond);

/// <summary>Plano completo de produÃ§Ã£o com certificado de otimalidade do LP.</summary>
public sealed class ProductionPlan
{
    public ProductionSolveStatus Status { get; }
    public string Message { get; }
    public bool IsMathematicallyOptimal => Status == ProductionSolveStatus.Optimal;
    public int SimplexIterations { get; }

    public IReadOnlyList<RecipeAllocation> Allocations { get; }
    public IReadOnlyDictionary<string, double> ExactMachinesByType { get; }
    public IReadOnlyDictionary<string, int> RoundedMachinesByType { get; }
    public IReadOnlyDictionary<string, double> RawMaterialRates { get; }
    public IReadOnlyDictionary<string, double> SurplusRates { get; }
    public IReadOnlyList<ItemFlowRequirement> FlowRequirements { get; }
    public IReadOnlyList<ItemFlowRequirement> DependencyFlows { get; }
    public IReadOnlyDictionary<string, double> TargetRates { get; }

    public double TotalExactMachines { get; }
    public int TotalRoundedMachines { get; }
    public double TotalPower { get; }
    public double TotalFootprintArea { get; }
    public double NetProfitPerSecond { get; }

    public ProductionPlan(
        ProductionSolveStatus status,
        string message,
        int simplexIterations = 0,
        IReadOnlyList<RecipeAllocation>? allocations = null,
        IReadOnlyDictionary<string, double>? exactMachinesByType = null,
        IReadOnlyDictionary<string, int>? roundedMachinesByType = null,
        IReadOnlyDictionary<string, double>? rawMaterialRates = null,
        IReadOnlyDictionary<string, double>? surplusRates = null,
        IReadOnlyList<ItemFlowRequirement>? flowRequirements = null,
        double totalPower = 0.0,
        double totalFootprintArea = 0.0,
        double netProfitPerSecond = 0.0,
        IReadOnlyList<ItemFlowRequirement>? dependencyFlows = null,
        IReadOnlyDictionary<string, double>? targetRates = null)
    {
        Status = status;
        Message = message;
        SimplexIterations = simplexIterations;
        Allocations = allocations ?? Array.Empty<RecipeAllocation>();
        ExactMachinesByType = exactMachinesByType ?? new Dictionary<string, double>();
        RoundedMachinesByType = roundedMachinesByType ?? new Dictionary<string, int>();
        RawMaterialRates = rawMaterialRates ?? new Dictionary<string, double>();
        SurplusRates = surplusRates ?? new Dictionary<string, double>();
        FlowRequirements = flowRequirements ?? Array.Empty<ItemFlowRequirement>();
        DependencyFlows = dependencyFlows ?? FlowRequirements;
        TargetRates = targetRates ?? new Dictionary<string, double>();

        TotalExactMachines = ExactMachinesByType.Values.Sum();
        TotalRoundedMachines = RoundedMachinesByType.Values.Sum();
        TotalPower = totalPower;
        TotalFootprintArea = totalFootprintArea;
        NetProfitPerSecond = netProfitPerSecond;
    }

    public static ProductionPlan Failed(ProductionSolveStatus status, string message, int iterations = 0) =>
        new(status, message, iterations);
}
