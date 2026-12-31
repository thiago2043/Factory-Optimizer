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
    private readonly Dictionary<(GridCoord3D Cell, Direction3D Face), TransportPort> _inputPortByKey = new();
    private readonly HashSet<(GridCoord3D Cell, Direction3D Face)> _beltInputKeys = new();
    private readonly HashSet<GridCoord3D> _declaredPortCells = new();
    public string Id { get; }
    public string DisplayName { get; }
    public TagSet Tags { get; }
    public string? ColorHex { get; }
    public IReadOnlyDictionary<PaintTarget, string> Paint { get; }
    public int StackSize { get; }
    public int BufferCapacity { get; }
    public int TakeUnitsPerVolume { get; }
    public int FilterRetentionUnits { get; }
    public int EffectiveFilterRetentionUnits => FilterRetentionUnits > 0 ? FilterRetentionUnits : (IsFilter && BufferCapacity > 0 ? 1 : 0);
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
    public IReadOnlySet<TransportPort> BeltInputs { get; } = new HashSet<TransportPort>();
    internal int MaxDropReceiveBonus { get; }
    internal int MaxInputHorizontalSight { get; } = 1;
    internal int MaxOutputHorizontalSight { get; } = 1;
    internal int MaxInputVerticalSight { get; } = 1;
    public IReadOnlyList<Direction3D> AllowedHeadings { get; }

    public bool IsPurelyVertical => Connections is null && !IsTeleporter && ExitLocalOffset.X == 0 && ExitLocalOffset.Z == 0 && ExitLocalOffset.Y != 0;
    public bool IsJunctionOnly => (IsSplitter || IsMerger || IsFilter) && !IsTeleporter;
    public bool IsSingleCellJunction => Connections is null && IsJunctionOnly && SweptLocalCells.Count == 1 && ExitLocalOffset == new GridCoord3D(1, 0, 0);
    internal bool IsFlatHorizontal => ExitLocalOffset.Y == 0
        && SegmentKind is not (TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown)
        && (Connections is null || (Connections.Outputs.All(o => o.ExitCell.Y == 0 && !o.Face.IsVertical()) && SweptLocalCells.All(c => c.Y == 0)));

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
        int takeUnitsPerVolume = 0,
        IEnumerable<string>? tags = null,
        int filterRetentionUnits = 0)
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
        if (filterRetentionUnits < 0)
            throw new ArgumentOutOfRangeException(nameof(filterRetentionUnits), "A retenção do filtro não pode ser negativa.");
        FilterRetentionUnits = filterRetentionUnits;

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
            if (connections.Outputs.Any(p => p.MaxDropSightHeight is < 0 || p.MaxHorizontalSight is < 1 || p.MaxVerticalSight is < 1 || p.DropReceiveBonus < 0 || _occupiedCells.Contains(p.ExitCell.Step(p.Face))) ||
                connections.Outputs.Select(p => (p.ExitCell, p.Face)).Distinct().Count() != connections.Outputs.Count)
                throw new ArgumentException("Confira a altura de queda, o alcance horizontal/vertical e as saídas deslocadas. Elas devem ser distintas e apontar para fora da peça.", nameof(connections));
            if (connections.InputPorts?.Any(port => !_occupiedCells.Contains(port.Cell) || port.ExitOffset is not null || port.MaxHorizontalSight is < 1 || port.MaxVerticalSight is < 1 || port.DropReceiveBonus < 0) == true)
                throw new ArgumentException("Cada entrada com coordenadas deve estar em uma célula da hitbox e ter alcance/bônus válidos.", nameof(connections));
            if (connections.RoundRobinSequence is { } rrSeq && (rrSeq.Count == 0 || rrSeq.Any(i => i < 0 || i >= connections.Outputs.Count)))
                throw new ArgumentException("A sequência de RoundRobin precisa ter ao menos um índice válido de saída.", nameof(connections));
            if (connections.RoundRobinStartupSequence is { } rrStart && rrStart.Any(i => i < 0 || i >= connections.Outputs.Count))
                throw new ArgumentException("A sequência inicial de RoundRobin contém índice de saída inválido.", nameof(connections));
            if (connections.InputInterferenceRules is { } intRules && intRules.Any(r =>
                r.MinDistinctSingleEntrySources < 1 || r.BlockedInputIndex < 0 ||
                (connections.InputPorts is not null && r.BlockedInputIndex >= connections.InputPorts.Count)))
                throw new ArgumentException("As regras de interferência de entrada possuem índice ou limite inválido.", nameof(connections));

            exitLocalOffset = connections.Outputs[0].ExitCell;
            Connections = connections with
            {
                InputFaces = connections.InputFaces.Distinct().ToArray(),
                Outputs = connections.Outputs.ToArray(),
                InputPorts = connections.InputPorts?.Distinct().ToArray(),
                BeltInputs = connections.BeltInputs?.Distinct().ToArray(),
                RoundRobinSequence = connections.RoundRobinSequence?.ToArray(),
                RoundRobinStartupSequence = connections.RoundRobinStartupSequence?.ToArray(),
                InputInterferenceRules = connections.InputInterferenceRules?.ToArray()
            };
            LocalInputPorts = Connections.ResolveInputs(_occupiedCells);
            foreach (var inputPort in LocalInputPorts)
            {
                var key = (inputPort.Cell, inputPort.Face);
                // Caso haja entradas repetidas na mesma face (ex.: com e sem metadados), prefere a que tem alcance/bônus maior.
                if (!_inputPortByKey.TryGetValue(key, out var existing) ||
                    (inputPort.MaxHorizontalSight ?? 1) > (existing.MaxHorizontalSight ?? 1) ||
                    (inputPort.MaxVerticalSight ?? 1) > (existing.MaxVerticalSight ?? 1) ||
                    inputPort.DropReceiveBonus > existing.DropReceiveBonus)
                {
                    _inputPortByKey[key] = inputPort;
                }
                _declaredPortCells.Add(inputPort.Cell);
            }
            foreach (var outPort in Connections.Outputs)
                _declaredPortCells.Add(outPort.Cell);

            var normalizedBelts = new HashSet<TransportPort>();
            foreach (var beltPort in Connections.BeltInputs ?? [])
            {
                var key = (beltPort.Cell, beltPort.Face);
                if (!_inputPortByKey.TryGetValue(key, out var matched))
                    throw new ArgumentException("Marque como esteira somente faces de entrada da peça.", nameof(connections));
                _beltInputKeys.Add(key);
                normalizedBelts.Add(matched);
            }
            BeltInputs = normalizedBelts;
            if (LocalInputPorts.Count == 0)
                throw new ArgumentException("Cadastre pelo menos uma entrada em uma face externa da peça.", nameof(connections));

            MaxDropReceiveBonus = _inputPortByKey.Values.Select(p => p.DropReceiveBonus).DefaultIfEmpty(0).Max();
            MaxInputHorizontalSight = _inputPortByKey.Values.Select(p => p.MaxHorizontalSight ?? 1).DefaultIfEmpty(1).Max();
            MaxOutputHorizontalSight = Connections.Outputs.Select(p => p.MaxHorizontalSight ?? 1).DefaultIfEmpty(1).Max();
            MaxInputVerticalSight = _inputPortByKey.Values.Select(p => p.MaxVerticalSight ?? 1).DefaultIfEmpty(1).Max();
        }
        AllowedHeadings = allowedHeadings?.Distinct().ToArray() ?? Array.Empty<Direction3D>();
        if (AllowedHeadings.Any(direction => direction.IsVertical()))
            throw new ArgumentException("A orientação da peça no mapa deve ser horizontal.", nameof(allowedHeadings));

        Id = TagSet.NormalizeId(id);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? id.Trim() : displayName.Trim();
        Tags = tags is null ? TagSet.Empty : new TagSet(tags);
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

    public bool AcceptsInputAt(GridCoord3D origin, Direction3D heading, GridCoord3D cell, Direction3D face, bool requireBelt = false)
        => InputDepthAt(origin, heading, cell, face, requireBelt).HasValue;

    internal int? InputDepthAt(GridCoord3D origin, Direction3D heading, GridCoord3D cell, Direction3D face, bool requireBelt = false) =>
        TryFindInputPort(origin, heading, cell, face, requireBelt, out int depth, out _) ? depth : null;

    internal bool TryFindInputPort(GridCoord3D origin, Direction3D heading, GridCoord3D cell, Direction3D face,
        bool requireBelt, out int depth, out TransportPort matchedPort)
    {
        depth = 0;
        matchedPort = default;
        if (Connections is null || (requireBelt && _beltInputKeys.Count == 0)) return false;
        var inverse = Direction3D.East.RotateClockwiseY((int)Direction3D.East - (int)heading);
        var local = OrientOffset(cell - origin, inverse);
        var localFace = OrientFace(face, inverse);
        for (int d = 0; _occupiedCells.Contains(local); d++, local = local.Step(localFace.Opposite()))
        {
            var key = (local, localFace);
            if (_inputPortByKey.TryGetValue(key, out var candidate) && (!requireBelt || _beltInputKeys.Contains(key)))
            {
                depth = d;
                matchedPort = candidate;
                return true;
            }
        }
        return false;
    }

    internal bool IsBeltInputPort(TransportPort port) => _beltInputKeys.Contains((port.Cell, port.Face));

    internal bool TryFindDeclaredInputIndex(GridCoord3D origin, Direction3D heading, GridCoord3D cell, Direction3D face,
        out int inputIndex, out TransportPort matchedPort)
    {
        inputIndex = -1;
        matchedPort = default;
        if (Connections?.InputPorts is not { Count: > 0 } declared) return false;
        var inverse = Direction3D.East.RotateClockwiseY((int)Direction3D.East - (int)heading);
        var local = OrientOffset(cell - origin, inverse);
        var localFace = OrientFace(face, inverse);
        for (int i = 0; i < declared.Count; i++)
        {
            var p = declared[i];
            if (p.Cell == local && p.Face == localFace)
            {
                inputIndex = i;
                matchedPort = p;
                return true;
            }
        }
        return false;
    }

    internal bool HasDeclaredPortAtLocal(GridCoord3D localCell) => _declaredPortCells.Contains(localCell);

    public TransportPort? GetUsedOutput(TransportCell segment)
    {
        if (Connections is null || segment.OutputIndex is not { } index || index < 0 || index >= Connections.Outputs.Count ||
            segment.PieceOrigin is not { } origin || segment.PieceHeading is not { } heading)
            return null;

        var port = Connections.Outputs[index];
        var cell = origin + OrientOffset(port.Cell, heading);
        return cell == segment.Cell ? new TransportPort(origin + OrientOffset(port.ExitCell, heading), OrientFace(port.Face, heading)) : null;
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
