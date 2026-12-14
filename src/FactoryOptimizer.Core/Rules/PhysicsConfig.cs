namespace FactoryOptimizer.Core.Rules;

/// <summary>
/// Configuração calibrável de física, limites globais (Object Cap / Dropped Item Cap) e regras de transporte.
/// </summary>
public sealed record PhysicsConfig(
    bool EnableBallisticArcs = true,
    double BallisticLaunchSpeed = 4.4,
    double BallisticLaunchAngleDegrees = 0.0,
    double BallisticArcCostMultiplier = 0.65,
    double MaxBeltRatePerSecond = double.PositiveInfinity,
    int? MaxTotalObjects = null,
    int? MaxDroppedItems = null,
    double BeltSpeedCellsPerSecond = 4.0,
    bool AllowMixedItemsOnLine = false,
    bool AllowBackboardFreefall = true,
    double ObjectCapPenaltyWeight = 0.25,
    double InTransitItemPenaltyWeight = 0.04,
    bool AllowDirectCoupling = true,
    int MaxBallisticDropCells = 10,
    IReadOnlyList<FactoryRule>? FactoryRules = null)
{
    public static readonly PhysicsConfig Default = new();
}
