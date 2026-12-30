using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

public sealed record RouteNetRequest(
    string NetId,
    string ItemId,
    FlowChannel Channel,
    double RequiredRatePerSecond,
    WorldPort SourcePort,
    WorldPort TargetPort,
    string? CustomChannelId = null,
    TagSet? ItemTags = null,
    PackageContents? Package = null,
    IReadOnlyList<WorldPort>? SourcePortOptions = null,
    IReadOnlyList<WorldPort>? TargetPortOptions = null,
    bool PreferPackedDelivery = false)
{
    internal int MinimumArrivalUnitsPerVolume { get; init; } = 1;
    public int SourceUnitsPerVolume => Package?.Quantity ?? 1;
    public double VolumeRate(int unitsPerVolume) => RequiredRatePerSecond * SourceUnitsPerVolume / unitsPerVolume;
    public string EffectiveChannelId => string.IsNullOrWhiteSpace(CustomChannelId)
        ? Channel.ToString().ToLowerInvariant()
        : TagSet.NormalizeId(CustomChannelId);
}

public sealed record RoutingOptions
{
    public int MaxNegotiationIterations { get; init; } = 40;
    public int MaxNodeExpansionsPerNet { get; init; } = 45_000;
    public bool AllowIntermediateRoutingLayers { get; init; }

    public double StepCost { get; init; } = 1.0;
    public double TurnPenalty { get; init; } = 0.6;
    public double VerticalStepPenalty { get; init; } = 2.5;
    public double FreefallStepCost { get; init; } = 0.4;
    public double LayerDirectionBias { get; init; } = 0.15;

    public double BaseCongestionPenalty { get; init; } = 2.0;
    public double CongestionGrowthFactor { get; init; } = 1.5;
    public double HistoryPenaltyStep { get; init; } = 3.0;

    public bool AllowSameItemSharing { get; init; } = true;
    public bool AllowMixedItemsOnLine { get; init; } = false;
    public double SameItemSharingDiscount { get; init; } = 0.25;
    public double MaxChannelRatePerCell { get; init; } = double.PositiveInfinity;
    public IReadOnlyList<TransportPieceDef>? TransportPieces { get; init; }
    public IReadOnlyDictionary<string, ChannelDef>? ChannelCatalog { get; init; }
    public bool AllowDirectCoupling { get; init; } = true;

    // Projetos antigos armazenam este teto para esteiras. Os outros canais usam a vazão das próprias peças.
    public double GetChannelRateCap(string channelId) =>
        string.Equals(channelId, "solid", StringComparison.OrdinalIgnoreCase)
            ? MaxChannelRatePerCell : double.PositiveInfinity;

    public bool EnableBallisticArcs { get; init; } = true;
    public bool AllowBackboardFreefall { get; init; } = true;
    public double BallisticLaunchSpeed { get; init; } = 4.4;
    public double BallisticLaunchAngleDegrees { get; init; } = 0.0;
    public double BallisticArcCostMultiplier { get; init; } = 0.65;
    public int MaxBallisticDropCells { get; init; } = 10;

    public double BeltSpeedCellsPerSecond { get; init; } = 4.0;
    public double ObjectCapPenaltyWeight { get; init; } = 0.25;
    public double InTransitItemPenaltyWeight { get; init; } = 0.04;

    /// <summary>
    /// IDs de máquinas cuja travessia interna (MachineBypass) está proibida nesta rodada de roteamento,
    /// mantendo suas portas visíveis para checagens de prioridade e colisão.
    /// </summary>
    public IReadOnlySet<string>? ForbiddenBypassMachineIds { get; init; }

    /// <summary>
    /// Células reservadas para rotas de transporte futuras ou já comprometidas, consideradas na checagem
    /// de prioridade FirstCompatible para impedir desvios em saídas secundárias.
    /// </summary>
    public IReadOnlySet<GridCoord3D>? ReservedFutureTransportCells { get; init; }

    // A tentativa de reparo conserva as quedas e procura uma conexão física nos vãos horizontais.
    internal bool AllowHorizontalAirGaps { get; init; } = true;

    /// <summary>
    /// Desativa o aborto precoce por tempo/conflitos moderados na negociação (útil em zonas isoladas
    /// onde 1 iteração adicional já resolve os conflitos residuais do passo 1).
    /// </summary>
    public bool DisableNegotiationFastFail { get; init; }

    public static RoutingOptions FromPhysics(PhysicsConfig physics) => new()
    {
        AllowDirectCoupling = physics.AllowDirectCoupling,
        MaxChannelRatePerCell = physics.MaxBeltRatePerSecond,
        AllowMixedItemsOnLine = physics.AllowMixedItemsOnLine,
        EnableBallisticArcs = physics.EnableBallisticArcs,
        AllowBackboardFreefall = physics.AllowBackboardFreefall,
        BallisticLaunchSpeed = physics.BallisticLaunchSpeed,
        BallisticLaunchAngleDegrees = physics.BallisticLaunchAngleDegrees,
        BallisticArcCostMultiplier = physics.BallisticArcCostMultiplier,
        MaxBallisticDropCells = physics.MaxBallisticDropCells,
        BeltSpeedCellsPerSecond = physics.BeltSpeedCellsPerSecond,
        ObjectCapPenaltyWeight = physics.ObjectCapPenaltyWeight,
        InTransitItemPenaltyWeight = physics.InTransitItemPenaltyWeight
    };
}

public sealed class RoutingResult
{
    public bool AllRouted => FailedNetIds.Count == 0;
    public bool CongestionResolved => RemainingConflicts == 0 && AllRouted;
    public int NegotiationIterations { get; }
    public int RemainingConflicts { get; }
    public IReadOnlyList<TransportRoute> Routes { get; }
    public IReadOnlyList<string> FailedNetIds { get; }
    public IReadOnlyCollection<GridCoord3D> JunctionCells { get; }
    public int TotalPlacedTransportObjects => Routes.Sum(r => r.PlacedObjectCount);

    public RoutingResult(
        int negotiationIterations,
        int remainingConflicts,
        IReadOnlyList<TransportRoute> routes,
        IReadOnlyList<string> failedNetIds,
        IReadOnlyCollection<GridCoord3D>? junctionCells = null)
    {
        NegotiationIterations = negotiationIterations;
        RemainingConflicts = remainingConflicts;
        Routes = routes;
        FailedNetIds = failedNetIds;
        JunctionCells = junctionCells ?? Array.Empty<GridCoord3D>();
    }
}
