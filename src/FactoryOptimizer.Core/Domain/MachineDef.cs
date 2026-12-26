using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Molde (Template) imutável e 100% genérico de uma máquina.
/// Inclui limites por plot (MaxCountPerPlot), contagem de objetos (ObjectCount)
/// e compartilhamento multi-receita em travessia (SupportsMultiRecipePassThrough).
/// </summary>
public sealed class MachineDef
{
    private readonly List<GridCoord3D>? _occupiedLocalVoxels;

    public string Id { get; }
    public string DisplayName { get; }
    public string? ColorHex { get; }
    public IReadOnlyDictionary<PaintTarget, string> Paint { get; }
    public GridCoord3D Size { get; }
    public double SpeedMultiplier { get; }
    public double PowerUsage => OperatingCosts.GetValueOrDefault("power", 0.0);
    public double PurchasePrice { get; }
    public IReadOnlyDictionary<string, double> OperatingCosts { get; }
    public IReadOnlyDictionary<string, double> BuildCost { get; }

    public bool IsPassThrough { get; }
    public bool SupportsMultiRecipePassThrough { get; }
    public PassThroughSpec? PassThrough { get; }
    public bool RequiresFloorSupport { get; }
    public int? MaxCountPerPlot { get; }
    public int ObjectCount { get; }

    public IReadOnlyList<PortDef> Ports { get; }
    public IReadOnlyDictionary<string, MachineBuffer> Buffers { get; }
    public IReadOnlyDictionary<string, MachinePortPath> InputPaths { get; }
    public IReadOnlyList<string> OutputPriority { get; }
    public OutputDistribution OutputDistribution { get; }
    public TagSet Tags { get; }
    public TagFilter AllowedRecipes { get; }

    public bool HasCustomVoxelMask => _occupiedLocalVoxels is not null;
    public IReadOnlyList<GridCoord3D>? OccupiedLocalVoxels => _occupiedLocalVoxels;

    public MachineDef(
        string id,
        GridCoord3D size,
        string? displayName = null,
        double speedMultiplier = 1.0,
        double powerUsage = 0.0,
        IEnumerable<PortDef>? ports = null,
        IReadOnlyDictionary<string, double>? buildCost = null,
        IEnumerable<string>? tags = null,
        TagFilter? allowedRecipes = null,
        bool isPassThrough = false,
        bool requiresFloorSupport = true,
        IEnumerable<GridCoord3D>? occupiedLocalVoxels = null,
        PassThroughSpec? passThrough = null,
        double purchasePrice = 0.0,
        IReadOnlyDictionary<string, double>? operatingCosts = null,
        int? maxCountPerPlot = null,
        bool supportsMultiRecipePassThrough = false,
        int objectCount = 1,
        IEnumerable<MachineBuffer>? buffers = null,
        IEnumerable<MachinePortPath>? inputPaths = null,
        IEnumerable<string>? outputPriority = null,
        string? colorHex = null,
        IEnumerable<VoxelPaint>? paint = null,
        OutputDistribution outputDistribution = OutputDistribution.FirstCompatible)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Dimensões da máquina devem ser positivas.");
        if (speedMultiplier <= 0 || !double.IsFinite(speedMultiplier))
            throw new ArgumentOutOfRangeException(nameof(speedMultiplier), "Velocidade da máquina deve ser maior que zero.");
        if (powerUsage < 0 || !double.IsFinite(powerUsage))
            throw new ArgumentOutOfRangeException(nameof(powerUsage), "Consumo de energia não pode ser negativo.");
        if (purchasePrice < 0 || !double.IsFinite(purchasePrice))
            throw new ArgumentOutOfRangeException(nameof(purchasePrice), "Preço de compra não pode ser negativo.");
        if (maxCountPerPlot is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCountPerPlot), "Limite por plot deve ser maior que zero.");
        if (objectCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(objectCount), "Contagem de objetos deve ser positiva.");

        Id = TagSet.NormalizeId(id);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? id.Trim() : displayName.Trim();
        ColorHex = DisplayColor.Normalize(colorHex);
        Size = size;
        SpeedMultiplier = speedMultiplier;
        PurchasePrice = purchasePrice;
        PassThrough = passThrough;
        SupportsMultiRecipePassThrough = supportsMultiRecipePassThrough;
        IsPassThrough = isPassThrough || supportsMultiRecipePassThrough || (passThrough is { Enabled: true });
        RequiresFloorSupport = requiresFloorSupport;
        MaxCountPerPlot = maxCountPerPlot;
        ObjectCount = objectCount;
        Tags = new TagSet(tags);
        AllowedRecipes = allowedRecipes ?? TagFilter.AllowAll;

        var opDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (operatingCosts is not null)
        {
            foreach (var (k, v) in operatingCosts)
            {
                if (v < 0 || !double.IsFinite(v))
                    throw new ArgumentOutOfRangeException(nameof(operatingCosts), $"Gasto operacional inválido para '{k}'.");
                if (v > 0) opDict[TagSet.NormalizeId(k)] = v;
            }
        }
        if (powerUsage > 0 && !opDict.ContainsKey("power"))
            opDict["power"] = powerUsage;
        OperatingCosts = opDict;

        var localBounds = new BoundingBox3D(GridCoord3D.Zero, size);
        HashSet<GridCoord3D>? voxelSet = null;

        if (occupiedLocalVoxels is not null)
        {
            var unique = occupiedLocalVoxels.Distinct().ToList();
            if (unique.Count == 0)
                throw new ArgumentException($"Máscara de voxels da máquina '{Id}' não pode ser vazia.");

            foreach (var v in unique)
            {
                if (!localBounds.Contains(v))
                    throw new ArgumentException($"Voxel local {v} fora do volume {size} da máquina '{Id}'.");
            }

            if (unique.Count < localBounds.Volume)
            {
                _occupiedLocalVoxels = unique;
                voxelSet = new HashSet<GridCoord3D>(unique);
            }
        }

        var portList = (ports ?? Array.Empty<PortDef>()).ToList();
        var portIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in portList)
        {
            if (!portIds.Add(port.Id))
                throw new ArgumentException($"A máquina '{Id}' tem mais de uma porta com o ID '{port.Id}'.");
            if (!localBounds.Contains(port.LocalOffset))
                throw new ArgumentException($"A porta '{port.Id}' em {port.LocalOffset} está fora do volume {size} da máquina '{Id}'.");
            if (voxelSet is not null && !voxelSet.Contains(port.LocalOffset))
                throw new ArgumentException($"A porta '{port.Id}' em {port.LocalOffset} aponta para um voxel vazio da máquina '{Id}'.");
        }
        Ports = portList;
        Paint = VoxelPaint.Collect(paint, cell => localBounds.Contains(cell) && (voxelSet is null || voxelSet.Contains(cell)));
        OutputPriority = (outputPriority ?? []).Select(TagSet.NormalizeId).ToArray();
        OutputDistribution = outputDistribution;
        if (OutputPriority.Distinct().Count() != OutputPriority.Count ||
            OutputPriority.Any(id => portList.Count(port => port.Id == id && port.Direction != PortDirection.Input) != 1))
            throw new ArgumentException("A ordem de prioridade deve usar portas de saída válidas, sem repetir IDs.", nameof(outputPriority));
        Buffers = (buffers ?? []).Select(buffer =>
        {
            var items = (buffer.InitialItems ?? []).Select(item => new MachineStoredItem(TagSet.NormalizeId(item.ItemId), item.Quantity)).ToArray();
            if (buffer.Capacity < 1 || items.Any(item => item.ItemId.Length == 0 || item.Quantity < 1) ||
                items.Sum(item => (long)item.Quantity) > buffer.Capacity)
                throw new ArgumentException($"Conteúdo inicial ou capacidade inválida na posição '{buffer.Id}'.", nameof(buffers));
            ArgumentException.ThrowIfNullOrWhiteSpace(buffer.Id);
            string? output = string.IsNullOrWhiteSpace(buffer.ReleasePortId) ? null : TagSet.NormalizeId(buffer.ReleasePortId);
            if (output is not null && portList.Count(port => port.Id == output && port.Direction != PortDirection.Input) != 1)
                throw new ArgumentException($"Escolha uma porta de saída válida para esvaziar '{buffer.Id}'.", nameof(buffers));
            return new MachineBuffer(TagSet.NormalizeId(buffer.Id), buffer.Capacity, items, output);
        }).ToDictionary(buffer => buffer.Id, StringComparer.OrdinalIgnoreCase);
        InputPaths = (inputPaths ?? []).Select(path =>
        {
            string inputId = TagSet.NormalizeId(path.InputPortId);
            string? bufferId = string.IsNullOrWhiteSpace(path.BufferId) ? null : TagSet.NormalizeId(path.BufferId);
            string? outputId = string.IsNullOrWhiteSpace(path.OutputPortId) ? null : TagSet.NormalizeId(path.OutputPortId);
            var inputs = portList.Where(port => port.Id == inputId && port.Direction != PortDirection.Output).ToArray();
            int destinations = (bufferId is null ? 0 : 1) + (outputId is null ? 0 : 1) + (path.UseOutputPriority ? 1 : 0);
            if (inputs.Length != 1 || path.TakeUnitsPerVolume < 0 ||
                (path.TakeUnitsPerVolume > 0 ? destinations != 2 || bufferId is null : destinations != 1) ||
                (bufferId is not null && !Buffers.ContainsKey(bufferId)) ||
                (outputId is not null && portList.Count(port => port.Id == outputId &&
                    port.Direction != PortDirection.Input && port.ChannelId == inputs[0].ChannelId) != 1) ||
                (path.UseOutputPriority && !portList.Any(port => OutputPriority.Contains(port.Id) &&
                    port.Direction != PortDirection.Input && port.ChannelId == inputs[0].ChannelId)))
                throw new ArgumentException($"Destino inválido para a porta de entrada '{inputId}'.", nameof(inputPaths));
            return new MachinePortPath(inputId, bufferId, outputId, path.UseOutputPriority, path.TakeUnitsPerVolume);
        }).ToDictionary(path => path.InputPortId, StringComparer.OrdinalIgnoreCase);

        if (passThrough is { Enabled: true })
        {
            foreach (var pv in passThrough.ProcessLocalVoxels)
            {
                if (!localBounds.Contains(pv) || (voxelSet is not null && !voxelSet.Contains(pv)))
                    throw new ArgumentException($"Zona de processamento {pv} do Pass-Through está fora dos voxels sólidos de '{Id}'.");
            }
        }

        var costDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (buildCost is not null)
        {
            foreach (var (itemKey, qty) in buildCost)
            {
                if (qty < 0 || !double.IsFinite(qty))
                    throw new ArgumentOutOfRangeException(nameof(buildCost), $"Custo inválido para '{itemKey}'.");
                if (qty > 0) costDict[TagSet.NormalizeId(itemKey)] = qty;
            }
        }
        BuildCost = costDict;
    }

    public bool IsBypassInput(string portId) =>
        InputPaths.GetValueOrDefault(portId) is { } path && (path.OutputPortId is not null || path.UseOutputPriority);

    public GridCoord3D GetRotatedSize(int rotationQuarterTurns) =>
        GridTransform.RotateSizeY(Size, rotationQuarterTurns);

    public double EstimateUnitMoneyCost(FactoryCatalog catalog)
    {
        double total = PurchasePrice;
        foreach (var (key, qty) in BuildCost)
        {
            if (key is "money" or "dinheiro" or "cash" or "$")
                total += qty;
            else if (catalog.Items.TryGetValue(key, out var item))
                total += qty * item.EstimateTotalMoneyValue(catalog);
        }
        return total;
    }

    public IEnumerable<GridCoord3D> EnumerateLocalVoxels()
    {
        if (_occupiedLocalVoxels is not null)
        {
            foreach (var v in _occupiedLocalVoxels) yield return v;
            yield break;
        }

        for (int y = 0; y < Size.Y; y++)
            for (int z = 0; z < Size.Z; z++)
                for (int x = 0; x < Size.X; x++)
                    yield return new GridCoord3D(x, y, z);
    }

    public static IReadOnlyList<GridCoord3D> CreateArchVoxelMask(GridCoord3D size, int tunnelHeightY = 1)
    {
        if (size.X < 3 || size.Y < tunnelHeightY + 1)
            throw new ArgumentException("Um arco requer X >= 3 e Y > tunnelHeightY.");

        var voxels = new List<GridCoord3D>();
        for (int y = 0; y < size.Y; y++)
            for (int z = 0; z < size.Z; z++)
                for (int x = 0; x < size.X; x++)
                {
                    bool inHollowTunnel = x > 0 && x < size.X - 1 && y < tunnelHeightY;
                    if (!inHollowTunnel)
                        voxels.Add(new GridCoord3D(x, y, z));
                }
        return voxels;
    }
}
