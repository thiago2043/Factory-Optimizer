using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Aggregate Root do catálogo de um jogo/perfil: Canais, Itens, Máquinas, Receitas e Peças de Transporte.
/// </summary>
public sealed class FactoryCatalog
{
    private readonly Dictionary<string, ChannelDef> _channels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ItemDef> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MachineDef> _machines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RecipeDef> _recipes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TransportPieceDef> _transportPieces = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, ChannelDef> Channels => _channels;
    public IReadOnlyDictionary<string, ItemDef> Items => _items;
    public IReadOnlyDictionary<string, MachineDef> Machines => _machines;
    public IReadOnlyDictionary<string, RecipeDef> Recipes => _recipes;
    public IReadOnlyDictionary<string, TransportPieceDef> TransportPieces => _transportPieces;

    public FactoryCatalog()
    {
        EnsureBuiltInChannels();
    }

    public FactoryCatalog Clone()
    {
        var copy = new FactoryCatalog();
        foreach (var value in _channels.Values) copy.RegisterChannel(value);
        foreach (var value in _items.Values) copy.RegisterItem(value);
        foreach (var value in _machines.Values) copy.RegisterMachine(value);
        foreach (var value in _recipes.Values) copy.RegisterRecipe(value);
        foreach (var value in _transportPieces.Values) copy.RegisterTransportPiece(value);
        return copy;
    }

    public void EnsureBuiltInChannels()
    {
        foreach (var ch in ChannelDef.CreateBuiltIns())
            if (!_channels.ContainsKey(ch.Id))
                _channels[ch.Id] = ch;
    }

    public void RegisterChannel(ChannelDef channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channels[channel.Id] = channel;
    }

    public bool RemoveChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return false;
        var norm = TagSet.NormalizeId(channelId);
        if (_channels.TryGetValue(norm, out var existing) && existing.IsBuiltIn)
            return false;
        return _channels.Remove(norm);
    }

    public bool TryGetChannel(string channelId, out ChannelDef channel) =>
        _channels.TryGetValue(TagSet.NormalizeId(channelId), out channel!);

    public void RegisterItem(ItemDef item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _items[item.Id] = item;
    }

    public bool RemoveItem(string itemId) =>
        !string.IsNullOrWhiteSpace(itemId) && _items.Remove(TagSet.NormalizeId(itemId));

    public void RegisterMachine(MachineDef machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        _machines[machine.Id] = machine;
    }

    public bool RemoveMachine(string machineId) =>
        !string.IsNullOrWhiteSpace(machineId) && _machines.Remove(TagSet.NormalizeId(machineId));

    public void RegisterRecipe(RecipeDef recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        _recipes[recipe.Id] = recipe;
    }

    public bool RemoveRecipe(string recipeId) =>
        !string.IsNullOrWhiteSpace(recipeId) && _recipes.Remove(TagSet.NormalizeId(recipeId));

    public void RegisterTransportPiece(TransportPieceDef piece)
    {
        ArgumentNullException.ThrowIfNull(piece);
        _transportPieces[piece.Id] = piece;
    }

    public bool RemoveTransportPiece(string pieceId) =>
        !string.IsNullOrWhiteSpace(pieceId) && _transportPieces.Remove(TagSet.NormalizeId(pieceId));

    public void ClearTransportPieces() => _transportPieces.Clear();

    public void Clear()
    {
        _items.Clear();
        _machines.Clear();
        _recipes.Clear();
        _transportPieces.Clear();
        _channels.Clear();
        EnsureBuiltInChannels();
    }

    public IReadOnlyList<ItemDef> FindItemsByTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return Array.Empty<ItemDef>();
        if (TagSet.IsReferenceSelector(tag))
            return FindItemsMatchingReference(tag);
        var normalized = TagSet.NormalizeTag(tag);
        return _items.Values.Where(item => item.Tags.Contains(normalized)).ToList();
    }

    public IReadOnlyList<ItemDef> FindItemsMatchingReference(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return Array.Empty<ItemDef>();
        return _items.Values
            .Where(item => TagSet.MatchesReference(item.Id, item.Tags, reference))
            .ToList();
    }

    public IReadOnlyList<MachineDef> FindCompatibleMachines(RecipeDef recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return _machines.Values.Where(machine => recipe.CanRunIn(machine) &&
            recipe.OutputPorts.All(output =>
            {
                var port = machine.Ports.First(candidate => candidate.Id == output.Value);
                if (TagSet.IsReferenceSelector(output.Key))
                {
                    var matches = FindItemsMatchingReference(output.Key);
                    return matches.Count == 0 || matches.Any(item => AllowsOutput(port, item));
                }
                return !_items.TryGetValue(output.Key, out var product) || AllowsOutput(port, product);
            })).ToList();
    }

    private static bool AllowsOutput(PortDef port, ItemDef item) =>
        port.AllowsItem(PortDirection.Output, item.ChannelId, item.Id, item.Tags);

    public IReadOnlyList<RecipeDef> FindRecipesProducing(string itemId)
    {
        var cleanId = TagSet.NormalizeId(itemId);
        var itemTags = _items.TryGetValue(cleanId, out var item) ? item.Tags : TagSet.Empty;

        return _recipes.Values
            .Where(recipe => recipe.Outputs.Keys.Any(outKey => TagSet.MatchesReference(cleanId, itemTags, outKey)))
            .ToList();
    }
}
