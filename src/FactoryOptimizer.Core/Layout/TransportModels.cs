using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

public enum TransportSegmentKind
{
    BeltOrPipe       = 0,
    Turn             = 1,
    RampOrLiftUp     = 2,
    RampOrLiftDown   = 3,
    FreefallDrop     = 4,
    SplitterOrMerger = 5,
    BallisticArc     = 6,
    TeleportJump     = 7,
    MachineBypass    = 8
}

public readonly record struct TransportCell(
    GridCoord3D Cell,
    Direction3D IncomingDirection,
    Direction3D OutgoingDirection,
    FlowChannel Channel,
    TransportSegmentKind Kind,
    string? PieceId = null,
    string? CustomChannelId = null,
    GridCoord3D? PieceOrigin = null,
    int? PieceObjectCount = null,
    Direction3D? PieceHeading = null,
    int? OutputIndex = null,
    GridCoord3D? PieceEntryCell = null,
    Direction3D? PieceEntryDirection = null,
    string? MachineEntryPortId = null,
    string? MachineExitPortId = null,
    int? UnitsPerVolume = null,
    bool IsSidePickup = false,
    string? FilteredItemId = null)
{
    public string EffectiveChannelId => string.IsNullOrWhiteSpace(CustomChannelId)
        ? Channel.ToString().ToLowerInvariant()
        : TagSet.NormalizeId(CustomChannelId);
}

public sealed class TransportRoute
{
    public string NetId { get; }
    public string ItemId { get; }
    public PackageContents? Package { get; }
    public FlowChannel Channel { get; }
    public string? CustomChannelId { get; }
    public string ChannelId => CustomChannelId ?? Channel.ToString().ToLowerInvariant();
    public double RequiredRatePerSecond { get; }
    public int SourceUnitsPerVolume => Package?.Quantity ?? 1;
    public int ArrivalUnitsPerVolume => Cells.Count == 0 ? SourceUnitsPerVolume : Cells[^1].UnitsPerVolume ?? SourceUnitsPerVolume;
    public double UnitsPerSecond => RequiredRatePerSecond * SourceUnitsPerVolume;
    public double VolumeRate(TransportCell cell) => UnitsPerSecond / (cell.UnitsPerVolume ?? SourceUnitsPerVolume);
    public double ArrivalVolumeRate => UnitsPerSecond / ArrivalUnitsPerVolume;
    public WorldPort SourcePort { get; }
    public WorldPort TargetPort { get; }
    public IReadOnlyList<TransportCell> Cells { get; }
    public double TotalCost { get; }
    public bool IsDirectCoupling { get; }
    public bool IsSidePickup => Cells.Count > 0 && Cells[0].IsSidePickup;
    public bool IsWirelessLink => Cells.Count == 0 && !IsDirectCoupling;
    public int PlacedObjectCount { get; }

    public int TurnCount { get; }
    public int VerticalSteps { get; }
    public int FreefallDrops { get; }
    public int JunctionCount { get; }
    public int TeleportCount { get; }

    public TransportRoute(
        string netId,
        string itemId,
        FlowChannel channel,
        double requiredRatePerSecond,
        WorldPort sourcePort,
        WorldPort targetPort,
        IReadOnlyList<TransportCell> cells,
        double totalCost,
        bool isDirectCoupling = false,
        string? customChannelId = null,
        int? placedObjectCount = null,
        PackageContents? package = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(netId);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(cells);

        NetId = netId.Trim();
        ItemId = TagSet.NormalizeId(itemId);
        Package = package;
        Channel = channel;
        CustomChannelId = string.IsNullOrWhiteSpace(customChannelId) ? null : TagSet.NormalizeId(customChannelId);
        RequiredRatePerSecond = requiredRatePerSecond;
        SourcePort = sourcePort;
        TargetPort = targetPort;
        Cells = cells;
        TotalCost = totalCost;
        IsDirectCoupling = isDirectCoupling;
        PlacedObjectCount = placedObjectCount.HasValue ? System.Math.Max(0, placedObjectCount.Value) : (cells.All(c => c.PieceObjectCount.HasValue)
            ? CountRegisteredObjects(cells)
            : isDirectCoupling ? 0 : cells.Count);

        int turns = 0, verticals = 0, drops = 0, junctions = 0, teleports = 0;
        foreach (var cell in cells)
        {
            if (cell.Kind == TransportSegmentKind.Turn) turns++;
            else if (cell.Kind is TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown) verticals++;
            else if (cell.Kind == TransportSegmentKind.FreefallDrop) drops++;
            else if (cell.Kind == TransportSegmentKind.SplitterOrMerger) junctions++;
            else if (cell.Kind == TransportSegmentKind.TeleportJump) teleports++;
        }

        TurnCount = turns;
        VerticalSteps = verticals;
        FreefallDrops = drops;
        JunctionCount = junctions;
        TeleportCount = teleports / 2;
    }

    public static int CountRegisteredObjects(IEnumerable<TransportCell> cells) =>
        cells.Where(c => c.PieceId is not null && c.PieceOrigin.HasValue)
            .DistinctBy(c => (c.PieceId, c.PieceOrigin, c.PieceHeading))
            .Sum(c => c.PieceObjectCount.GetValueOrDefault());

    public double EstimateInTransitItems(double beltSpeedCellsPerSecond)
    {
        if (IsDirectCoupling || Cells.Count == 0 || beltSpeedCellsPerSecond <= 1e-6)
            return 0.0;

        return Cells.Where(cell => cell.Kind != TransportSegmentKind.TeleportJump).Sum(VolumeRate) / beltSpeedCellsPerSecond;
    }
}
