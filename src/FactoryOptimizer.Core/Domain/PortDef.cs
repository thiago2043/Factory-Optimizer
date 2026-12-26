using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Porta física em coordenadas locais de uma máquina ou âncora.
/// Suporta canais customizados, captura aérea e portas multi-item (ex.: Sell Zone / Dual Assembler / Sushi Belt).
/// </summary>
public sealed class PortDef
{
    public string Id { get; }
    public GridCoord3D LocalOffset { get; }
    public Direction3D Face { get; }
    public PortDirection Direction { get; }
    public FlowChannel Channel { get; }
    public string? CustomChannelId { get; }
    public string ChannelId => CustomChannelId ?? Channel.ToString().ToLowerInvariant();
    public double MaxRatePerSecond { get; }
    public bool Required { get; }
    public TagFilter ItemFilter { get; }
    public bool CapturesAirborne { get; }
    public int CaptureHeight { get; }
    public bool AcceptsMultipleItems { get; }
    public bool IsBeltInput { get; }
    public int? MaxDropSightHeight { get; }

    public PortDef(
        string id,
        GridCoord3D localOffset,
        Direction3D face,
        PortDirection direction,
        FlowChannel channel = FlowChannel.Solid,
        double maxRatePerSecond = double.PositiveInfinity,
        bool required = false,
        TagFilter? itemFilter = null,
        bool capturesAirborne = false,
        int captureHeight = 0,
        string? customChannelId = null,
        bool acceptsMultipleItems = false,
        int? maxDropSightHeight = null,
        bool isBeltInput = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (maxRatePerSecond <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRatePerSecond), "A vazão máxima da porta deve ser positiva.");
        if (captureHeight < 0)
            throw new ArgumentOutOfRangeException(nameof(captureHeight), "A altura de captura aérea não pode ser negativa.");

        Id = TagSet.NormalizeId(id);
        LocalOffset = localOffset;
        Face = face;
        Direction = direction;
        Channel = channel;
        CustomChannelId = string.IsNullOrWhiteSpace(customChannelId) ? null : TagSet.NormalizeId(customChannelId);
        MaxRatePerSecond = maxRatePerSecond;
        Required = required;
        ItemFilter = itemFilter ?? TagFilter.AllowAll;
        CapturesAirborne = capturesAirborne;
        CaptureHeight = capturesAirborne ? captureHeight : 0;
        if (maxDropSightHeight is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxDropSightHeight), "A altura máxima de visão de queda não pode ser negativa.");
        AcceptsMultipleItems = acceptsMultipleItems;
        IsBeltInput = direction != PortDirection.Output && isBeltInput;
        MaxDropSightHeight = direction == PortDirection.Input ? null : maxDropSightHeight;
    }

    public bool CanConnectTo(PortDef other)
    {
        if (!string.Equals(ChannelId, other.ChannelId, StringComparison.OrdinalIgnoreCase))
            return false;

        return (Direction, other.Direction) switch
        {
            (PortDirection.Output, PortDirection.Input) => true,
            (PortDirection.Input, PortDirection.Output) => true,
            (PortDirection.Bidirectional, _) => true,
            (_, PortDirection.Bidirectional) => true,
            _ => false
        };
    }

    public bool AllowsItem(PortDirection direction, string channelId, string itemId, TagSet tags) =>
        (Direction == direction || Direction == PortDirection.Bidirectional)
        && string.Equals(ChannelId, channelId, StringComparison.OrdinalIgnoreCase)
        && ItemFilter.Allows(itemId, tags);

    public PortDef WithLocalOffset(GridCoord3D offset) => LocalOffset == offset ? this :
        new PortDef(Id, offset, Face, Direction, Channel, MaxRatePerSecond, Required, ItemFilter,
            CapturesAirborne, CaptureHeight, CustomChannelId, AcceptsMultipleItems, MaxDropSightHeight, IsBeltInput);

    public PortDef WithBeltInput(bool enabled) => IsBeltInput == enabled || Direction == PortDirection.Output ? this :
        new PortDef(Id, LocalOffset, Face, Direction, Channel, MaxRatePerSecond, Required, ItemFilter,
            CapturesAirborne, CaptureHeight, CustomChannelId, AcceptsMultipleItems, MaxDropSightHeight, enabled);

    public PortDef WithMaxDropSightHeight(int? maxDropSightHeight) =>
        MaxDropSightHeight == (Direction == PortDirection.Input ? null : maxDropSightHeight) ? this :
        new PortDef(Id, LocalOffset, Face, Direction, Channel, MaxRatePerSecond, Required, ItemFilter,
            CapturesAirborne, CaptureHeight, CustomChannelId, AcceptsMultipleItems, maxDropSightHeight, IsBeltInput);

    public WorldPort ToWorldPort(GridCoord3D origin, GridCoord3D unrotatedSize, int rotationQuarterTurns)
    {
        var rotatedOffset = GridTransform.RotateLocalCoordY(LocalOffset, unrotatedSize, rotationQuarterTurns);
        var rotatedFace = Face.RotateClockwiseY(rotationQuarterTurns);
        return new WorldPort(this, origin + rotatedOffset, rotatedFace);
    }
}

public readonly record struct WorldPort(PortDef Definition, GridCoord3D WorldCell, Direction3D WorldFace)
{
    public (GridCoord3D Cell, Direction3D Face, string Id) Key => (WorldCell, WorldFace, Definition.Id);
    public GridCoord3D ExternalNeighborCell => WorldCell.Step(WorldFace);

    public bool IsDirectlyConnectedTo(WorldPort other) =>
        ExternalNeighborCell == other.WorldCell
        && WorldFace.Opposite() == other.WorldFace
        && Definition.CanConnectTo(other.Definition);
}
