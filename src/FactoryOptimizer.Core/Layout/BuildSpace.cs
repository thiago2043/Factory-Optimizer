using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

public enum FixedAnchorKind
{
    SellZone    = 0,
    InputSource = 1,
    Obstacle    = 2
}

/// <summary>Define se a posição e o tamanho de uma âncora (ex.: SellZone) são fixos ou otimizados automaticamente.</summary>
public enum AnchorPlacementMode
{
    Fixed                 = 0,
    AutoPlaceFixedSize    = 1,
    AutoPlaceVariableSize = 2
}

/// <summary>
/// Plataforma / piso estrutural fino na altura FloorY.
/// Dá suporte estrutural para máquinas colocadas em Y = FloorY sem bloquear o andar Y - 1 abaixo.
/// </summary>
public sealed class PlatformFloor
{
    public string Id { get; }
    public int FloorY { get; }
    public int MinX { get; }
    public int MinZ { get; }
    public int SizeX { get; }
    public int SizeZ { get; }
    public int ObjectCount { get; }
    public IReadOnlyDictionary<string, double> BuildCost { get; }

    public int MaxXExclusive => MinX + SizeX;
    public int MaxZExclusive => MinZ + SizeZ;

    public PlatformFloor(
        string id,
        int floorY,
        int minX,
        int minZ,
        int sizeX,
        int sizeZ,
        int objectCount = 1,
        IReadOnlyDictionary<string, double>? buildCost = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (floorY <= 0)
            throw new ArgumentOutOfRangeException(nameof(floorY), "Plataformas elevadas devem ficar em FloorY >= 1.");
        if (sizeX <= 0 || sizeZ <= 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX), "Dimensões X e Z da plataforma devem ser positivas.");
        if (objectCount < 0)
            throw new ArgumentOutOfRangeException(nameof(objectCount), "Contagem de objetos não pode ser negativa.");

        Id = TagSet.NormalizeId(id);
        FloorY = floorY;
        MinX = minX;
        MinZ = minZ;
        SizeX = sizeX;
        SizeZ = sizeZ;
        ObjectCount = objectCount;

        var costDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (buildCost is not null)
        {
            foreach (var (k, v) in buildCost)
            {
                if (v > 0 && double.IsFinite(v))
                    costDict[TagSet.NormalizeId(k)] = v;
            }
        }
        BuildCost = costDict;
    }

    public bool SupportsCell(GridCoord3D cell) =>
        cell.Y == FloorY && cell.X >= MinX && cell.X < MaxXExclusive && cell.Z >= MinZ && cell.Z < MaxZExclusive;
}

/// <summary>
/// Estrutura de entrada/saída/obstáculo da plot (ex.: Sell Zone, Fonte Fixa, Pilar).
/// Suporta posicionamento fixo, posicionamento automático com tamanho fixo e posicionamento + tamanho variável.
/// </summary>
public sealed class FixedAnchor : IPlaceable
{
    public string InstanceId { get; }
    public string DisplayName { get; }
    public TagSet Tags { get; }
    public FixedAnchorKind Kind { get; }
    public GridCoord3D Origin { get; }
    public GridCoord3D UnrotatedSize { get; }
    public int RotationQuarterTurns { get; }
    public IReadOnlyList<PortDef> Ports { get; }

    public AnchorPlacementMode PlacementMode { get; }
    public GridCoord3D MinSize { get; }
    public GridCoord3D MaxSize { get; }
    public bool AutoGenerateEdgePorts { get; }
    public bool UseManualPorts { get; }
    internal GridCoord3D ManualPortMinSize { get; }
    public Direction3D AutoPortFace { get; }
    public FlowChannel AutoPortChannel { get; }
    public string? AutoPortCustomChannelId { get; }
    public double AutoPortMaxRate { get; }
    public bool AutoPortCapturesAirborne { get; }
    public int AutoPortCaptureHeight { get; }
    public bool AutoPortAcceptsMultipleItems { get; }
    public double PurchasePrice { get; }

    public bool IsAutoPlaced => PlacementMode != AnchorPlacementMode.Fixed;

    public BoundingBox3D Bounds =>
        new(Origin, GridTransform.RotateSizeY(UnrotatedSize, RotationQuarterTurns));

    public FixedAnchor(
        string instanceId,
        string displayName,
        FixedAnchorKind kind,
        GridCoord3D origin,
        GridCoord3D size,
        IEnumerable<PortDef>? ports = null,
        int rotationQuarterTurns = 0,
        AnchorPlacementMode placementMode = AnchorPlacementMode.Fixed,
        GridCoord3D? minSize = null,
        GridCoord3D? maxSize = null,
        bool? autoGenerateEdgePorts = null,
        Direction3D? autoPortFace = null,
        FlowChannel? autoPortChannel = null,
        string? autoPortCustomChannelId = null,
        double? autoPortMaxRate = null,
        bool? autoPortCapturesAirborne = null,
        int? autoPortCaptureHeight = null,
        bool? autoPortAcceptsMultipleItems = null,
        double purchasePrice = 0,
        bool useManualPorts = false,
        IEnumerable<string>? tags = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Dimensões da âncora devem ser positivas.");
        if (purchasePrice < 0 || !double.IsFinite(purchasePrice))
            throw new ArgumentOutOfRangeException(nameof(purchasePrice), "O preço da âncora deve ser finito e não negativo.");

        InstanceId = instanceId.Trim();
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? instanceId.Trim() : displayName.Trim();
        Tags = tags is null ? TagSet.Empty : new TagSet(tags);
        Kind = kind;
        Origin = origin;
        UnrotatedSize = size;
        RotationQuarterTurns = GridTransform.NormalizeQuarterTurns(rotationQuarterTurns);
        PlacementMode = placementMode;
        PurchasePrice = purchasePrice;

        var rawMin = minSize ?? (placementMode == AnchorPlacementMode.AutoPlaceVariableSize ? GridCoord3D.One : size);
        var rawMax = maxSize ?? size;
        MinSize = new GridCoord3D(
            System.Math.Max(1, rawMin.X),
            System.Math.Max(1, rawMin.Y),
            System.Math.Max(1, rawMin.Z));
        MaxSize = new GridCoord3D(
            System.Math.Max(MinSize.X, rawMax.X),
            System.Math.Max(MinSize.Y, rawMax.Y),
            System.Math.Max(MinSize.Z, rawMax.Z));

        var localBounds = new BoundingBox3D(GridCoord3D.Zero, size);
        var portList = (ports ?? Array.Empty<PortDef>()).ToList();
        UseManualPorts = useManualPorts;
        var manualMinimum = GridCoord3D.One;
        foreach (var port in portList)
        {
            if (!localBounds.Contains(port.LocalOffset))
                throw new ArgumentException($"Porta '{port.Id}' em {port.LocalOffset} está fora da âncora '{InstanceId}'.");
            if (!UseManualPorts) continue;
            var face = new TransportPort(port.LocalOffset, port.Face);
            if (face.CellOnBoxFace(size) != face.Cell)
                throw new ArgumentException($"Porta '{port.Id}' precisa estar em uma face externa da âncora.");
            var needed = face.CellOnBoxFace(GridCoord3D.One) + GridCoord3D.One;
            manualMinimum = new GridCoord3D(System.Math.Max(manualMinimum.X, needed.X),
                System.Math.Max(manualMinimum.Y, needed.Y), System.Math.Max(manualMinimum.Z, needed.Z));
        }
        ManualPortMinSize = manualMinimum;
        if (UseManualPorts && placementMode == AnchorPlacementMode.AutoPlaceVariableSize &&
            (MaxSize.X < manualMinimum.X || MaxSize.Y < manualMinimum.Y || MaxSize.Z < manualMinimum.Z))
            throw new ArgumentException($"As faces escolhidas precisam de um tamanho máximo de pelo menos {manualMinimum}.");
        Ports = portList;

        var firstPort = portList.Count > 0 ? portList[0] : null;
        AutoGenerateEdgePorts = autoGenerateEdgePorts ?? (portList.Count != 1);
        AutoPortFace = autoPortFace ?? (firstPort?.Face ?? Direction3D.North);
        AutoPortChannel = autoPortChannel ?? (firstPort?.Channel ?? FlowChannel.Solid);
        AutoPortCustomChannelId = string.IsNullOrWhiteSpace(autoPortCustomChannelId)
            ? firstPort?.CustomChannelId
            : TagSet.NormalizeId(autoPortCustomChannelId);
        AutoPortMaxRate = autoPortMaxRate ?? (firstPort?.MaxRatePerSecond ?? double.PositiveInfinity);
        AutoPortCapturesAirborne = autoPortCapturesAirborne ?? (firstPort?.CapturesAirborne ?? false);
        AutoPortCaptureHeight = autoPortCaptureHeight ?? (firstPort?.CaptureHeight ?? (AutoPortCapturesAirborne ? 2 : 0));
        AutoPortAcceptsMultipleItems = autoPortAcceptsMultipleItems ?? (firstPort?.AcceptsMultipleItems ?? (kind == FixedAnchorKind.SellZone));
    }

    /// <summary>Cria uma cópia desta âncora em nova posição/tamanho/rotação preservando suas regras de auto-otimização.</summary>
    public FixedAnchor WithPlacement(
        GridCoord3D newOrigin,
        GridCoord3D? newSize = null,
        int? newRotationQuarterTurns = null,
        IEnumerable<PortDef>? newPorts = null)
    {
        var effectiveSize = newSize ?? UnrotatedSize;
        var effectivePorts = newPorts ?? (effectiveSize == UnrotatedSize ? Ports : BuildAutoPortsForSize(effectiveSize, AutoPortFace));

        return new FixedAnchor(
            InstanceId,
            DisplayName,
            Kind,
            newOrigin,
            effectiveSize,
            effectivePorts,
            newRotationQuarterTurns ?? RotationQuarterTurns,
            PlacementMode,
            MinSize,
            MaxSize,
            AutoGenerateEdgePorts,
            AutoPortFace,
            AutoPortChannel,
            AutoPortCustomChannelId,
            AutoPortMaxRate,
            AutoPortCapturesAirborne,
            AutoPortCaptureHeight,
            AutoPortAcceptsMultipleItems,
            PurchasePrice,
            UseManualPorts, Tags.Values);
    }

    public FixedAnchor WithIdentityAndPlacement(
        string newInstanceId,
        string newDisplayName,
        GridCoord3D newOrigin,
        GridCoord3D? newSize = null,
        int? newRotationQuarterTurns = null,
        IEnumerable<PortDef>? newPorts = null)
    {
        var effectiveSize = newSize ?? UnrotatedSize;
        var effectivePorts = newPorts ?? (effectiveSize == UnrotatedSize ? Ports : BuildAutoPortsForSize(effectiveSize, AutoPortFace));

        return new FixedAnchor(
            newInstanceId,
            newDisplayName,
            Kind,
            newOrigin,
            effectiveSize,
            effectivePorts,
            newRotationQuarterTurns ?? RotationQuarterTurns,
            PlacementMode,
            MinSize,
            MaxSize,
            AutoGenerateEdgePorts,
            AutoPortFace,
            AutoPortChannel,
            AutoPortCustomChannelId,
            AutoPortMaxRate,
            AutoPortCapturesAirborne,
            AutoPortCaptureHeight,
            AutoPortAcceptsMultipleItems,
            PurchasePrice,
            UseManualPorts, Tags.Values);
    }

    public List<PortDef> BuildAutoPortsForSize(GridCoord3D size, Direction3D face)
    {
        if (Kind == FixedAnchorKind.Obstacle)
            return new List<PortDef>();
        if (UseManualPorts)
        {
            // Só o eixo normal muda de posição quando a zona cresce ou encolhe.
            return Ports.Select(port => port.WithLocalOffset(new TransportPort(port.LocalOffset, port.Face).CellOnBoxFace(size))).ToList();
        }

        var dir = Kind == FixedAnchorKind.SellZone ? PortDirection.Input : PortDirection.Output;
        string prefix = Kind == FixedAnchorKind.SellZone ? "sell" : "src";

        if (AutoGenerateEdgePorts)
        {
            return CreateEdgePorts(
                size, face, dir, AutoPortChannel, AutoPortMaxRate,
                AutoPortCapturesAirborne, AutoPortCaptureHeight,
                AutoPortAcceptsMultipleItems, AutoPortCustomChannelId, prefix);
        }

        var offset = face switch
        {
            Direction3D.North => new GridCoord3D(size.X / 2, 0, 0),
            Direction3D.South => new GridCoord3D(size.X / 2, 0, size.Z - 1),
            Direction3D.West  => new GridCoord3D(0, 0, size.Z / 2),
            Direction3D.East  => new GridCoord3D(size.X - 1, 0, size.Z / 2),
            Direction3D.Up    => new GridCoord3D(size.X / 2, size.Y - 1, size.Z / 2),
            _                 => new GridCoord3D(size.X / 2, 0, size.Z / 2)
        };

        return new List<PortDef>
        {
            new($"{prefix}-1", offset, face, dir, AutoPortChannel, AutoPortMaxRate,
                capturesAirborne: AutoPortCapturesAirborne,
                captureHeight: AutoPortCaptureHeight,
                customChannelId: AutoPortCustomChannelId,
                acceptsMultipleItems: AutoPortAcceptsMultipleItems)
        };
    }

    public static List<PortDef> CreateEdgePorts(
        GridCoord3D size,
        Direction3D face,
        PortDirection direction,
        FlowChannel channel = FlowChannel.Solid,
        double maxRatePerSecond = double.PositiveInfinity,
        bool capturesAirborne = false,
        int captureHeight = 0,
        bool acceptsMultipleItems = true,
        string? customChannelId = null,
        string idPrefix = "edge")
    {
        var ports = new List<PortDef>();
        int idx = 1;

        void AddAt(int x, int y, int z)
        {
            ports.Add(new PortDef(
                id: $"{idPrefix}-{idx++}",
                localOffset: new GridCoord3D(x, y, z),
                face: face,
                direction: direction,
                channel: channel,
                maxRatePerSecond: maxRatePerSecond,
                required: false,
                capturesAirborne: capturesAirborne,
                captureHeight: captureHeight,
                customChannelId: customChannelId,
                acceptsMultipleItems: acceptsMultipleItems));
        }

        switch (face)
        {
            case Direction3D.North:
                for (int x = 0; x < size.X; x++) AddAt(x, 0, 0);
                break;
            case Direction3D.South:
                for (int x = 0; x < size.X; x++) AddAt(x, 0, size.Z - 1);
                break;
            case Direction3D.West:
                for (int z = 0; z < size.Z; z++) AddAt(0, 0, z);
                break;
            case Direction3D.East:
                for (int z = 0; z < size.Z; z++) AddAt(size.X - 1, 0, z);
                break;
            case Direction3D.Up:
                for (int z = 0; z < size.Z; z++)
                    for (int x = 0; x < size.X; x++)
                        AddAt(x, size.Y - 1, z);
                break;
            case Direction3D.Down:
                for (int z = 0; z < size.Z; z++)
                    for (int x = 0; x < size.X; x++)
                        AddAt(x, 0, z);
                break;
        }

        return ports;
    }

    public IReadOnlyList<WorldPort> GetExternalPorts()
    {
        var result = new List<WorldPort>(Ports.Count);
        foreach (var port in Ports)
            result.Add(port.ToWorldPort(Origin, UnrotatedSize, RotationQuarterTurns));
        return result;
    }
}

/// <summary>
/// Espaço de construção composto: regiões permitidas, bloqueios, âncoras (fixas ou auto-otimizáveis) e plataformas 3D.
/// </summary>
public sealed class BuildSpace
{
    private readonly List<BoundingBox3D> _allowedRegions;
    private readonly List<BoundingBox3D> _blockedRegions;
    private readonly HashSet<GridCoord3D> _blockedCells = [];
    private readonly List<BoundingBox3D> _blockedVolumes = [];
    private readonly List<FixedAnchor> _fixedAnchors;
    private readonly List<PlatformFloor> _platforms;

    public IReadOnlyList<BoundingBox3D> AllowedRegions => _allowedRegions;
    public IReadOnlyList<BoundingBox3D> BlockedRegions => _blockedRegions;
    public IReadOnlyList<FixedAnchor> FixedAnchors => _fixedAnchors;
    public IReadOnlyList<PlatformFloor> Platforms => _platforms;
    public BoundingBox3D OverallBounds { get; }

    public bool HasAutoPlacedAnchors => _fixedAnchors.Any(a => a.IsAutoPlaced);

    public BuildSpace(
        IEnumerable<BoundingBox3D> allowedRegions,
        IEnumerable<BoundingBox3D>? blockedRegions = null,
        IEnumerable<FixedAnchor>? fixedAnchors = null,
        IEnumerable<PlatformFloor>? platforms = null)
    {
        ArgumentNullException.ThrowIfNull(allowedRegions);
        _allowedRegions = allowedRegions.ToList();
        if (_allowedRegions.Count == 0)
            throw new ArgumentException("BuildSpace precisa ter ao menos uma região permitida.", nameof(allowedRegions));

        _blockedRegions = (blockedRegions ?? Array.Empty<BoundingBox3D>()).ToList();
        // O roteador reserva células de outros trajetos como bloqueios de um voxel.
        foreach (var block in _blockedRegions)
        {
            if (block.Size == GridCoord3D.One) _blockedCells.Add(block.Min);
            else _blockedVolumes.Add(block);
        }
        _fixedAnchors = (fixedAnchors ?? Array.Empty<FixedAnchor>()).ToList();
        _platforms = (platforms ?? Array.Empty<PlatformFloor>()).ToList();

        var union = _allowedRegions[0];
        for (int i = 1; i < _allowedRegions.Count; i++)
            union = union.Union(_allowedRegions[i]);
        OverallBounds = union;
    }

    public static BuildSpace FromBox(BoundingBox3D box) => new(new[] { box });

    public BuildSpace WithAddedRegion(BoundingBox3D region) =>
        new(_allowedRegions.Append(region), _blockedRegions, _fixedAnchors, _platforms);

    public BuildSpace WithBlockedRegion(BoundingBox3D blocked) =>
        new(_allowedRegions, _blockedRegions.Append(blocked), _fixedAnchors, _platforms);

    public BuildSpace WithAnchor(FixedAnchor anchor) =>
        new(_allowedRegions, _blockedRegions, _fixedAnchors.Append(anchor), _platforms);

    public BuildSpace WithReplacedAnchors(IEnumerable<FixedAnchor> anchors) =>
        new(_allowedRegions, _blockedRegions, anchors, _platforms);

    public BuildSpace WithoutAutoPlacedAnchors() =>
        new(_allowedRegions, _blockedRegions, _fixedAnchors.Where(a => !a.IsAutoPlaced), _platforms);

    public BuildSpace WithPlatform(PlatformFloor platform) =>
        new(_allowedRegions, _blockedRegions, _fixedAnchors, _platforms.Append(platform));

    public bool HasPlatformSupportAt(GridCoord3D cell)
    {
        for (int i = 0; i < _platforms.Count; i++)
            if (_platforms[i].SupportsCell(cell)) return true;
        return false;
    }

    public bool Contains(GridCoord3D cell)
    {
        if (!OverallBounds.Contains(cell))
            return false;

        bool insideAllowed = false;
        for (int i = 0; i < _allowedRegions.Count; i++)
        {
            if (_allowedRegions[i].Contains(cell))
            {
                insideAllowed = true;
                break;
            }
        }
        if (!insideAllowed) return false;

        if (_blockedCells.Contains(cell)) return false;
        foreach (var block in _blockedVolumes)
            if (block.Contains(cell)) return false;

        return true;
    }

    public bool Contains(BoundingBox3D box)
    {
        if (!OverallBounds.Contains(box))
            return false;

        if (_allowedRegions.Count == 1 && _blockedRegions.Count == 0)
            return _allowedRegions[0].Contains(box);

        if (_blockedVolumes.Any(block => block.Intersects(box)) || IntersectsBlockedCell(box)) return false;

        for (int i = 0; i < _allowedRegions.Count; i++)
            if (_allowedRegions[i].Contains(box)) return true;

        var max = box.MaxExclusive;
        for (int y = box.Min.Y; y < max.Y; y++)
            for (int z = box.Min.Z; z < max.Z; z++)
                for (int x = box.Min.X; x < max.X; x++)
                    if (!Contains(new GridCoord3D(x, y, z)))
                        return false;
        return true;
    }

    private bool IntersectsBlockedCell(BoundingBox3D box)
    {
        if (_blockedCells.Count == 0) return false;
        var size = box.Size;
        if ((double)size.X * size.Y * size.Z >= _blockedCells.Count)
            return _blockedCells.Any(box.Contains);
        var max = box.MaxExclusive;
        for (int y = box.Min.Y; y < max.Y; y++)
            for (int z = box.Min.Z; z < max.Z; z++)
                for (int x = box.Min.X; x < max.X; x++)
                    if (_blockedCells.Contains(new GridCoord3D(x, y, z))) return true;
        return false;
    }

    public bool IsCellOccupiedByAnchor(GridCoord3D cell)
    {
        for (int i = 0; i < _fixedAnchors.Count; i++)
            if (_fixedAnchors[i].Bounds.Contains(cell)) return true;
        return false;
    }

    public bool IsCellOccupiedByFixedAnchorOnly(GridCoord3D cell)
    {
        for (int i = 0; i < _fixedAnchors.Count; i++)
            if (!_fixedAnchors[i].IsAutoPlaced && _fixedAnchors[i].Bounds.Contains(cell)) return true;
        return false;
    }

    public bool IntersectsAnyAnchor(BoundingBox3D box)
    {
        for (int i = 0; i < _fixedAnchors.Count; i++)
            if (_fixedAnchors[i].Bounds.Intersects(box)) return true;
        return false;
    }

    public FixedAnchor? FindAnchorAt(GridCoord3D cell)
    {
        for (int i = 0; i < _fixedAnchors.Count; i++)
            if (_fixedAnchors[i].Bounds.Contains(cell)) return _fixedAnchors[i];
        return null;
    }
}
