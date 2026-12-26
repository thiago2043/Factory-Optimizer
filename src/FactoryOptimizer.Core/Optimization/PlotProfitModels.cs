using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Optimization;

/// <summary>
/// Requisição para o modo "Encher a Plot / Máximo Lucro/min" considerando inventário, orçamento e espaço real.
/// </summary>
public sealed record PlotProfitRequest
{
    public IReadOnlyDictionary<string, int> MachineInventory { get; }
    public double? CashBudget { get; }
    public bool InventoryOnly { get; }
    public double EnergyCostPerUnit { get; }
    public double? MaxTotalPower { get; }
    public int? MaxTotalMachines { get; }
    public int MaxModuleCopiesToSearch { get; }
    public double PlotFillFactor { get; }
    public string? FocusItemId { get; }
    public IReadOnlyDictionary<string, double> RawSupplyLimits { get; }
    public IReadOnlyDictionary<string, double> RawSupplyCosts { get; }
    public TagFilter RecipeFilter { get; }
    public TagFilter MachineFilter { get; }
    public IReadOnlyList<ActiveMachineMinimum> MinimumActiveMachines { get; init; } = [];

    public PlotProfitRequest(
        IReadOnlyDictionary<string, int>? machineInventory = null,
        double? cashBudget = null,
        bool inventoryOnly = false,
        double energyCostPerUnit = 0.0,
        double? maxTotalPower = null,
        int? maxTotalMachines = null,
        int maxModuleCopiesToSearch = 32,
        double plotFillFactor = 0.80,
        string? focusItemId = null,
        IReadOnlyDictionary<string, double>? rawSupplyLimits = null,
        IReadOnlyDictionary<string, double>? rawSupplyCosts = null,
        TagFilter? recipeFilter = null,
        TagFilter? machineFilter = null)
    {
        if (cashBudget is < 0 || (cashBudget.HasValue && !double.IsFinite(cashBudget.Value)))
            throw new ArgumentOutOfRangeException(nameof(cashBudget), "Orçamento não pode ser negativo.");
        if (energyCostPerUnit < 0 || !double.IsFinite(energyCostPerUnit))
            throw new ArgumentOutOfRangeException(nameof(energyCostPerUnit), "Custo de energia não pode ser negativo.");

        var inv = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (machineInventory is not null)
        {
            foreach (var (rawKey, qty) in machineInventory)
            {
                var key = TagSet.NormalizeId(rawKey);
                if (!string.IsNullOrEmpty(key) && qty > 0)
                    inv[key] = inv.GetValueOrDefault(key) + qty;
            }
        }

        MachineInventory = inv;
        InventoryOnly = inventoryOnly;
        CashBudget = inventoryOnly ? 0.0 : cashBudget;
        EnergyCostPerUnit = energyCostPerUnit;
        MaxTotalPower = maxTotalPower;
        MaxTotalMachines = maxTotalMachines;
        MaxModuleCopiesToSearch = System.Math.Clamp(maxModuleCopiesToSearch, 1, 200);
        PlotFillFactor = System.Math.Clamp(plotFillFactor, 0.15, 1.0);
        FocusItemId = string.IsNullOrWhiteSpace(focusItemId) ? null : TagSet.NormalizeId(focusItemId);
        RawSupplyLimits = NormalizeDoubleMap(rawSupplyLimits);
        RawSupplyCosts = NormalizeDoubleMap(rawSupplyCosts);
        RecipeFilter = recipeFilter ?? TagFilter.AllowAll;
        MachineFilter = machineFilter ?? TagFilter.AllowAll;
    }

    internal PlotProfitRequest WithFocus(string itemId) => new(
        MachineInventory, CashBudget, InventoryOnly, EnergyCostPerUnit, MaxTotalPower, MaxTotalMachines,
        MaxModuleCopiesToSearch, PlotFillFactor, itemId, RawSupplyLimits, RawSupplyCosts, RecipeFilter, MachineFilter)
        { MinimumActiveMachines = MinimumActiveMachines };

    private static IReadOnlyDictionary<string, double> NormalizeDoubleMap(IReadOnlyDictionary<string, double>? source)
    {
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return dict;
        foreach (var (k, v) in source)
        {
            var key = TagSet.NormalizeId(k);
            if (!string.IsNullOrEmpty(key) && v >= 0 && double.IsFinite(v))
                dict[key] = v;
        }
        return dict;
    }
}

/// <summary>Resumo de uso de inventário e compra necessária para um tipo de máquina.</summary>
public sealed record MachinePurchaseEntry(
    string MachineId,
    int TotalNeeded,
    int UsedFromInventory,
    int ToBuy,
    double UnitPrice,
    double TotalBuyCost);

/// <summary>Recomendação prática de próximo upgrade com estimativa de retorno financeiro.</summary>
public sealed record UpgradeRecommendation(
    string Title,
    string Reason,
    double EstimatedCost,
    double EstimatedGainPerMinute,
    double PaybackMinutes);

/// <summary>Relatório econômico e físico completo do modo "Encher a Plot / Máximo Lucro/min".</summary>
public sealed class PlotProfitReport
{
    public bool IsFeasible { get; }
    public string Message { get; }
    public FullOptimizationReport? OptimizationReport { get; }
    public FactoryLayout? Layout => OptimizationReport?.Layout;
    public IReadOnlyList<ActiveMachineMinimum> VerifiedActiveMachines { get; init; } = [];

    public double LpUpperBoundProfitPerMinute { get; }
    public double ActualNetProfitPerSecond { get; }
    public double ActualNetProfitPerMinute => ActualNetProfitPerSecond * 60.0;
    public double OptimalityGapPercent { get; }

    public int ModuleCopiesPlaced { get; }
    public int EvaluatedPhysicalCandidates { get; }
    public double SpaceUtilizationPercent { get; }

    public double TotalMoneySpent { get; }
    public double InfrastructureMoneySpent { get; }
    public double? RemainingBudget { get; }
    public double PaybackMinutes { get; }

    public IReadOnlyDictionary<string, double> SoldItemsPerSecond { get; }
    public IReadOnlyList<MachinePurchaseEntry> MachineBreakdown { get; }
    public IReadOnlyList<UpgradeRecommendation> UpgradeRecommendations { get; }

    public PlotProfitReport(
        bool isFeasible,
        string message,
        FullOptimizationReport? optimizationReport = null,
        double lpUpperBoundProfitPerMinute = 0.0,
        double actualNetProfitPerSecond = 0.0,
        int moduleCopiesPlaced = 0,
        int evaluatedPhysicalCandidates = 0,
        double spaceUtilizationPercent = 0.0,
        double totalMoneySpent = 0.0,
        double? remainingBudget = null,
        double paybackMinutes = 0.0,
        IReadOnlyDictionary<string, double>? soldItemsPerSecond = null,
        IReadOnlyList<MachinePurchaseEntry>? machineBreakdown = null,
        IReadOnlyList<UpgradeRecommendation>? upgradeRecommendations = null,
        double infrastructureMoneySpent = 0.0)
    {
        IsFeasible = isFeasible;
        Message = message;
        OptimizationReport = optimizationReport;
        LpUpperBoundProfitPerMinute = lpUpperBoundProfitPerMinute;
        ActualNetProfitPerSecond = actualNetProfitPerSecond;

        double actualPerMin = actualNetProfitPerSecond * 60.0;
        OptimalityGapPercent = lpUpperBoundProfitPerMinute > 1e-6
            ? System.Math.Max(0.0, (lpUpperBoundProfitPerMinute - actualPerMin) / lpUpperBoundProfitPerMinute * 100.0)
            : 0.0;

        ModuleCopiesPlaced = moduleCopiesPlaced;
        EvaluatedPhysicalCandidates = evaluatedPhysicalCandidates;
        SpaceUtilizationPercent = spaceUtilizationPercent;
        TotalMoneySpent = totalMoneySpent;
        InfrastructureMoneySpent = infrastructureMoneySpent;
        RemainingBudget = remainingBudget;
        PaybackMinutes = paybackMinutes;
        SoldItemsPerSecond = soldItemsPerSecond ?? new Dictionary<string, double>();
        MachineBreakdown = machineBreakdown ?? Array.Empty<MachinePurchaseEntry>();
        UpgradeRecommendations = upgradeRecommendations ?? Array.Empty<UpgradeRecommendation>();
    }
}
