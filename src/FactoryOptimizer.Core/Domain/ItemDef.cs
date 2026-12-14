namespace FactoryOptimizer.Core.Domain;

public sealed record PackageContents(string ItemId, int Quantity);

/// <summary>Definição imutável de um item ou fluido/recurso do catálogo.</summary>
public sealed class ItemDef
{
    public string Id { get; }
    public string DisplayName { get; }
    public FlowChannel Channel { get; }
    public string? CustomChannelId { get; }
    public string ChannelId => CustomChannelId ?? Channel.ToString().ToLowerInvariant();
    public double UnitValue { get; }
    public IReadOnlyDictionary<string, double> ResourceValues { get; }
    public TagSet Tags { get; }
    public bool IsRawResource { get; }
    public PackageContents? Package { get; }

    public ItemDef(
        string id,
        string? displayName = null,
        FlowChannel channel = FlowChannel.Solid,
        double unitValue = 0.0,
        IEnumerable<string>? tags = null,
        bool isRawResource = false,
        string? customChannelId = null,
        PackageContents? package = null,
        IReadOnlyDictionary<string, double>? resourceValues = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (unitValue < 0 || !double.IsFinite(unitValue))
            throw new ArgumentOutOfRangeException(nameof(unitValue), "O valor unitário não pode ser negativo.");

        Id = TagSet.NormalizeId(id);
        if (package is not null)
        {
            var contentId = TagSet.NormalizeId(package.ItemId);
            if (string.IsNullOrWhiteSpace(contentId) || contentId == Id || package.Quantity < 2)
                throw new ArgumentException("A embalagem precisa conter duas ou mais unidades de outro item.", nameof(package));
            Package = new PackageContents(contentId, package.Quantity);
        }
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? id.Trim() : displayName.Trim();
        Channel = channel;
        CustomChannelId = string.IsNullOrWhiteSpace(customChannelId) ? null : TagSet.NormalizeId(customChannelId);
        UnitValue = unitValue;

        var resDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (resourceValues is not null)
        {
            foreach (var (k, v) in resourceValues)
            {
                if (v < 0 || !double.IsFinite(v))
                    throw new ArgumentOutOfRangeException(nameof(resourceValues), $"Valor inválido para '{k}'.");
                if (v > 0)
                    resDict[TagSet.NormalizeId(k)] = resDict.GetValueOrDefault(TagSet.NormalizeId(k)) + v;
            }
        }
        ResourceValues = resDict;

        Tags = new TagSet(tags);
        IsRawResource = isRawResource;
    }

    public double EstimateTotalMoneyValue(FactoryCatalog catalog) =>
        EstimateTotalMoneyValueInternal(catalog, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private double EstimateTotalMoneyValueInternal(FactoryCatalog catalog, HashSet<string> visited)
    {
        if (!visited.Add(Id))
            return 0.0;

        double total = UnitValue;
        if (ResourceValues.Count == 0)
        {
            visited.Remove(Id);
            return total;
        }

        foreach (var (key, qty) in ResourceValues)
        {
            if (CompactNumberParser.IsMoneyKey(key))
                total += qty;
            else if (catalog.Items.TryGetValue(key, out var refItem))
                total += qty * refItem.EstimateTotalMoneyValueInternal(catalog, visited);
        }

        visited.Remove(Id);
        return total;
    }
}