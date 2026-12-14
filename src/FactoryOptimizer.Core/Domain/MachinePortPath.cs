namespace FactoryOptimizer.Core.Domain;

public sealed record MachineStoredItem(string ItemId, int Quantity);
public sealed record MachineBuffer(string Id, int Capacity, IReadOnlyList<MachineStoredItem>? InitialItems = null,
    string? ReleasePortId = null);

/// <summary>O destino de uma porta física de entrada. Uma passagem direta pode apontar para uma saída.</summary>
public sealed record MachinePortPath(string InputPortId, string? BufferId = null, string? OutputPortId = null,
    bool UseOutputPriority = false, int TakeUnitsPerVolume = 0);

public sealed record RecipePosition(string BufferId, string ItemId, int Quantity = 1);
