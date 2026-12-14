using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

/// <summary>
/// Definição declarativa de uma peça física de transporte:
/// esteiras curtas/longas, rampas multi-célula, elevadores, túneis, queda livre,
/// Teleporters pareados e peças de junção (Splitters, Mergers, Filter Splitters e Limit Containers).
/// </summary>
public sealed class TransportPieceDef
{
    private readonly HashSet<GridCoord3D> _occupiedCells;
    public string Id { get; }
    public string DisplayName { get; }
    public string? ColorHex { get; }
    public IReadOnlyDictionary<PaintTarget, string> Paint { get; }
    public int StackSize { get; }
    public int BufferCapacity { get; }
    public int TakeUnitsPerVolume { get; }
    public FlowChannel Channel { get; }
    public string? CustomChannelId { get; }
    public string ChannelId => CustomChannelId ?? Channel.ToString().ToLowerInvariant();
    public TransportSegmentKind SegmentKind { get; }
    public GridCoord3D ExitLocalOffset { get; }
    public IReadOnlyList<GridCoord3D> SweptLocalCells { get; }
    public double MaxRatePerSecond { get; }
    public double? MaxPackedRatePerSecond { get; }
    public double? MaxMixedRatePerSecond { get; }
    public double RoutingCost { get; }
    public int ObjectCount { get; }
    public IReadOnlyDictionary<string, double> BuildCost { get; }

    public bool IsSplitter { get; }
    public bool IsMerger { get; }
    public bool IsFilter { get; }
    public bool IsTeleporter { get; }
    public double? OutputRateCap { get; }
    public bool AllowsTurns { get; }
    public TransportConnections? Connections { get; }
    public IReadOnlySet<TransportPort> LocalInputPorts { get; } = new HashSet<TransportPort>();
    public IReadOnlyList<Direction3D> AllowedHeadings { get; }

    public bool IsPurelyVertical => Connections is null && !IsTeleporter && ExitLocalOffset.X == 0 && ExitLocalOffset.Z == 0 && ExitLocalOffset.Y != 0;
    public bool IsJunctionOnly => (IsSplitter || IsMerger || IsFilter) && !IsTeleporter;
    public bool IsSingleCellJunction => Connections is null && IsJunctionOnly && SweptLocalCells.Count == 1 && ExitLocalOffset == new GridCoord3D(1, 0, 0);
    internal bool IsFlatHorizontal => ExitLocalOffset.Y == 0
        && SegmentKind is not (TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown)
        && (Connections is null || (Connections.Outputs.All(o => o.Cell.Y == 0 && !o.Face.IsVertical()) && SweptLocalCells.All(c => c.Y == 0)));

    public TransportPieceDef(
        string id,
        string displayName,
        FlowChannel channel,
        TransportSegmentKind segmentKind,
        GridCoord3D exitLocalOffset,
        IEnumerable<GridCoord3D> sweptLocalCells,
        double maxRatePerSecond = double.PositiveInfinity,
        double routingCost = 1.0,
        IReadOnlyDictionary<string, double>? buildCost = null,
        string? customChannelId = null,
        int objectCount = 1,
        bool isSplitter = false,
        bool isMerger = false,
        bool isFilter = false,
        bool isTeleporter = false,
        double? outputRateCap = null,
        bool allowsTurns = false,
        TransportConnections? connections = null,
        IEnumerable<Direction3D>? allowedHeadings = null,
        double? maxPackedRatePerSecond = null,
        double? maxMixedRatePerSecond = null,
        string? colorHex = null,
        int stackSize = 1,
        IEnumerable<VoxelPaint>? paint = null,
        int bufferCapacity = 0,
        int takeUnitsPerVolume = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(sweptLocalCells);
        if (maxRatePerSecond <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRatePerSecond), "A vazão máxima da peça deve ser positiva.");
        if (routingCost <= 0 || !double.IsFinite(routingCost))
            throw new ArgumentOutOfRangeException(nameof(routingCost), "O custo da peça deve ser positivo e finito.");
        if (objectCount < 0)
            throw new ArgumentOutOfRangeException(nameof(objectCount), "Contagem de objetos não pode ser negativa.");
        if (outputRateCap is <= 0)
            throw new ArgumentOutOfRangeException(nameof(outputRateCap), "Limite de vazão de saída deve ser positivo.");
        if (maxPackedRatePerSecond is { } packed && (packed <= 0 || !double.IsFinite(packed)))
            throw new ArgumentOutOfRangeException(nameof(maxPackedRatePerSecond), "Informe uma vazão de pilhas positiva e finita.");
        if (maxMixedRatePerSecond is { } mixed && (mixed <= 0 || !double.IsFinite(mixed)))
            throw new ArgumentOutOfRangeException(nameof(maxMixedRatePerSecond), "Informe uma vazão mista positiva e finita.");
        if (stackSize < 1 || (stackSize > 1 && (connections is null || connections.Outputs.Count == 0 || isTeleporter)))
            throw new ArgumentException("O empilhador precisa de ao menos uma saída por célula e face e de um tamanho de pilha positivo.", nameof(stackSize));
StackSize = stackSize;
        if (bufferCapacity < 0)
            throw new ArgumentOutOfRangeException(nameof(bufferCapacity), "A capacidade do buffer não pode ser negativa.");
        if (takeUnitsPerVolume < 0)
            throw new ArgumentOutOfRangeException(nameof(takeUnitsPerVolume), "A quantidade retirada por volume não pode ser negativa.");
        if (takeUnitsPerVolume > 0 && bufferCapacity == 0)
            throw new ArgumentException("Para retirar unidades da esteira/pilha, informe uma capacidade de buffer maior que zero.", nameof(takeUnitsPerVolume));
        if (bufferCapacity > 0 && isTeleporter)
            throw new ArgumentException("Teleporte não suporta buffer interno.", nameof(bufferCapacity));
        BufferCapacity = bufferCapacity;
        TakeUnitsPerVolume = takeUnitsPerVolume;

        var cells = sweptLocalCells.Distinct().ToList();
        if (cells.Count == 0)
            throw new ArgumentException("A peça de transporte precisa ocupar pelo menos 1 célula.", nameof(sweptLocalCells));

        if (connections is null)
        {
            cells.Remove(exitLocalOffset);
            cells.Add(exitLocalOffset);
        }
        _occupiedCells = cells.ToHashSet();
        Paint = VoxelPaint.Collect(paint, _occupiedCells.Contains);
        if (connections is not null)
        {
            if (isTeleporter)
                throw new ArgumentException("Teleporte usa a configuração própria, sem portas por célula.", nameof(connections));
            if (connections.Outputs.Count == 0 ||
                connections.Outputs.Select(port => (port.Cell, port.Face)).Distinct().Count() != connections.Outputs.Count ||
                connections.Outputs.Any(port => !port.IsExternalTo(_occupiedCells)))
                throw new ArgumentException("Cadastre saídas sem repetição em faces externas da peça.", nameof(connections));
            if (connections.InputPorts?.Any(port => !port.IsExternalTo(_occupiedCells)) == true)
                throw new ArgumentException("Cada entrada com coordenadas deve apontar para uma face externa da peça.", nameof(connections));

            exitLocalOffset = connections.Outputs[0].Cell;
            Connections = connections with
            {
                InputFaces = connections.InputFaces.Distinct().ToArray(),
                Outputs = connections.Outputs.ToArray(),
                InputPorts = connections.InputPorts?.Distinct().ToArray()
            };
            LocalInputPorts = Connections.ResolveInputs(_occupiedCells);
            if (LocalInputPorts.Count == 0)
                throw new ArgumentException("Cadastre pelo menos uma entrada em uma face externa da peça.", nameof(connections));
        }
        AllowedHeadings = allowedHeadings?.Distinct().ToArray() ?? Array.Empty<Direction3D>();
        if (AllowedHeadings.Any(direction => direction.IsVertical()))
            throw new ArgumentException("A orientação da peça no mapa deve ser horizontal.", nameof(allowedHeadings));

        Id = TagSet.NormalizeId(id);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? id.Trim() : displayName.Trim();
        ColorHex = DisplayColor.Normalize(colorHex);
        Channel = channel;
        CustomChannelId = string.IsNullOrWhiteSpace(customChannelId) ? null : TagSet.NormalizeId(customChannelId);
        SegmentKind = isTeleporter ? TransportSegmentKind.TeleportJump : segmentKind;
        ExitLocalOffset = exitLocalOffset;
        SweptLocalCells = cells;
        MaxRatePerSecond = outputRateCap.HasValue ? System.Math.Min(maxRatePerSecond, outputRateCap.Value) : maxRatePerSecond;
        MaxPackedRatePerSecond = maxPackedRatePerSecond;
        MaxMixedRatePerSecond = maxMixedRatePerSecond;
        RoutingCost = routingCost;
        ObjectCount = objectCount;
        IsSplitter = isSplitter;
        IsMerger = isMerger;
        IsFilter = isFilter;
        IsTeleporter = isTeleporter;
        OutputRateCap = outputRateCap;
        AllowsTurns = allowsTurns && cells.Count == 1;

        var costDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (buildCost is not null)
        {
            foreach (var (k, v) in buildCost)
            {
                if (v < 0 || !double.IsFinite(v))
                    throw new ArgumentOutOfRangeException(nameof(buildCost), $"Custo inválido para '{k}'.");
                if (v > 0) costDict[TagSet.NormalizeId(k)] = v;
            }
        }
        BuildCost = costDict;
    }

    public double EstimateUnitMoneyCost(FactoryCatalog catalog)
    {
        double total = 0.0;
        foreach (var (key, qty) in BuildCost)
        {
            if (CompactNumberParser.IsMoneyKey(key))
                total += qty;
            else if (catalog.Items.TryGetValue(key, out var item))
                total += qty * item.EstimateTotalMoneyValue(catalog);
        }
        return total;
    }

    public List<GridCoord3D> ProjectSweptCells(GridCoord3D originCell, Direction3D horizontalHeading)
    {
        var result = new List<GridCoord3D>(SweptLocalCells.Count);
        if (IsPurelyVertical)
        {
            foreach (var local in SweptLocalCells) result.Add(originCell + local);
            return result;
        }

        foreach (var local in SweptLocalCells)
            result.Add(originCell + OrientOffset(local, horizontalHeading));
        return result;
    }

    public static GridCoord3D OrientOffset(GridCoord3D local, Direction3D heading)
    {
        var forward = heading.ToUnitVector();
        var right = heading.RotateClockwiseY(1).ToUnitVector();
        return new GridCoord3D(forward.X * local.X + right.X * local.Z, local.Y, forward.Z * local.X + right.Z * local.Z);
    }

    public static Direction3D OrientFace(Direction3D face, Direction3D heading) =>
        face.RotateClockwiseY((int)heading - (int)Direction3D.East);

    public bool AcceptsInputAt(GridCoord3D origin, Direction3D heading, GridCoord3D cell, Direction3D face)
    {
        var inverse = Direction3D.East.RotateClockwiseY((int)Direction3D.East - (int)heading);
        return LocalInputPorts.Contains(new TransportPort(OrientOffset(cell - origin, inverse), OrientFace(face, inverse)));
    }

    public TransportPort? GetUsedOutput(TransportCell segment)
    {
        if (Connections is null || segment.OutputIndex is not { } index || index < 0 || index >= Connections.Outputs.Count ||
            segment.PieceOrigin is not { } origin || segment.PieceHeading is not { } heading)
            return null;

        var port = Connections.Outputs[index];
        var cell = origin + OrientOffset(port.Cell, heading);
        return cell == segment.Cell ? new TransportPort(cell, OrientFace(port.Face, heading)) : null;
    }

    public bool OccupiesLocalCell(GridCoord3D cell) => _occupiedCells.Contains(cell);

    public bool SupportsRates(double loose, double packed)
    {
        const double eps = 1e-9;
        // Os limites observados para pilhas e para a mistura são independentes da vazão total.
        return loose + packed <= MaxRatePerSecond + eps &&
            packed <= (MaxPackedRatePerSecond ?? double.PositiveInfinity) + eps &&
            (loose <= eps || packed <= eps || loose + packed <= (MaxMixedRatePerSecond ?? double.PositiveInfinity) + eps);
    }

    public static TransportPieceDef CreateStraightBelt(
        string id,
        string displayName,
        FlowChannel channel,
        int lengthCells,
        double maxRatePerSecond = double.PositiveInfinity,
        double routingCost = 0.0,
        int objectCount = 1,
        IReadOnlyDictionary<string, double>? buildCost = null,
        string? customChannelId = null,
        bool allowsTurns = false)
    {
        if (lengthCells < 1)
            throw new ArgumentOutOfRangeException(nameof(lengthCells), "Comprimento da esteira deve ser >= 1.");

        var cells = Enumerable.Range(1, lengthCells).Select(dx => new GridCoord3D(dx, 0, 0)).ToList();
        double cost = routingCost > 0 ? routingCost : (lengthCells == 1 ? 1.0 : lengthCells * 0.90);

        return new TransportPieceDef(
            id, displayName, channel, TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: new GridCoord3D(lengthCells, 0, 0),
            sweptLocalCells: cells,
            maxRatePerSecond: maxRatePerSecond,
            routingCost: cost,
            buildCost: buildCost,
            customChannelId: customChannelId,
            objectCount: objectCount,
            allowsTurns: allowsTurns);
    }

    public static TransportPieceDef CreateTunnelBridge(
        string id,
        string displayName,
        FlowChannel channel,
        int jumpForwardSteps,
        double maxRatePerSecond = double.PositiveInfinity,
        double routingCost = 3.5,
        IReadOnlyDictionary<string, double>? buildCost = null,
        string? customChannelId = null,
        int objectCount = 2)
    {
        if (jumpForwardSteps < 2)
            throw new ArgumentOutOfRangeException(nameof(jumpForwardSteps), "Um túnel/ponte precisa pular ao menos 1 célula (steps >= 2).");

        var exit = new GridCoord3D(jumpForwardSteps, 0, 0);
        return new TransportPieceDef(
            id, displayName, channel, TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: exit,
            sweptLocalCells: new[] { exit },
            maxRatePerSecond: maxRatePerSecond,
            routingCost: routingCost,
            buildCost: buildCost,
            customChannelId: customChannelId,
            objectCount: objectCount);
    }

    public static TransportPieceDef CreateTeleporter(
        string id,
        string displayName,
        FlowChannel channel,
        double maxRatePerSecond = double.PositiveInfinity,
        double routingCost = 8.5,
        IReadOnlyDictionary<string, double>? buildCost = null,
        string? customChannelId = null,
        int objectCount = 2)
    {
        return new TransportPieceDef(
            id, displayName, channel, TransportSegmentKind.TeleportJump,
            exitLocalOffset: new GridCoord3D(1, 0, 0),
            sweptLocalCells: new[] { new GridCoord3D(1, 0, 0) },
            maxRatePerSecond: maxRatePerSecond,
            routingCost: routingCost,
            buildCost: buildCost,
            customChannelId: customChannelId,
            objectCount: objectCount,
            isTeleporter: true);
    }

    public static TransportPieceDef CreateJunctionPiece(
        string id,
        string displayName,
        FlowChannel channel,
        bool isSplitter = true,
        bool isMerger = true,
        bool isFilter = false,
        double maxRatePerSecond = double.PositiveInfinity,
        double? outputRateCap = null,
        IReadOnlyDictionary<string, double>? buildCost = null,
        string? customChannelId = null,
        int objectCount = 1,
        bool allowsVerticalConnections = false)
    {
        return new TransportPieceDef(
            id, displayName, channel, TransportSegmentKind.SplitterOrMerger,
            exitLocalOffset: new GridCoord3D(1, 0, 0),
            sweptLocalCells: new[] { new GridCoord3D(1, 0, 0) },
            maxRatePerSecond: maxRatePerSecond,
            routingCost: 1.5,
            buildCost: buildCost,
            customChannelId: customChannelId,
            objectCount: objectCount,
            isSplitter: isSplitter,
            isMerger: isMerger,
            isFilter: isFilter,
            isTeleporter: false,
            outputRateCap: outputRateCap,
            allowsTurns: allowsVerticalConnections);
    }
}
