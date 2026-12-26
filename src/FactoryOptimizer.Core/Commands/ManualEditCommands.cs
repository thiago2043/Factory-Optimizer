using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Commands;

/// <summary>Comando Undo/Redo para insercao manual de uma maquina na plot.</summary>
public sealed class AddPlaceableCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly IPlaceable _entity;

    public string Description => $"Adicionar '{_entity.InstanceId}' em {_entity.Origin}";

    public AddPlaceableCommand(FactoryLayout layout, IPlaceable entity)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
    }

    public void Execute()
    {
        if (!_layout.Placeables.ContainsKey(_entity.InstanceId))
            _layout.AddPlaceable(_entity);
    }

    public void Undo()
    {
        _layout.RemovePlaceable(_entity.InstanceId);
    }
}

/// <summary>Comando Undo/Redo para remocao manual de uma maquina da plot.</summary>
public sealed class RemovePlaceableCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly IPlaceable _entity;

    public string Description => $"Remover '{_entity.InstanceId}'";

    public RemovePlaceableCommand(FactoryLayout layout, IPlaceable entity)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
    }

    public void Execute()
    {
        _layout.RemovePlaceable(_entity.InstanceId);
    }

    public void Undo()
    {
        if (!_layout.Placeables.ContainsKey(_entity.InstanceId))
            _layout.AddPlaceable(_entity);
    }
}
/// <summary>Comando Undo/Redo para insercao, movimento, rotacao ou remocao de pecas/rotas de transporte.</summary>
public sealed class ReplaceRoutesCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly IReadOnlyList<TransportRoute> _before;
    private readonly IReadOnlyList<TransportRoute> _after;

    public string Description { get; }

    public ReplaceRoutesCommand(
        FactoryLayout layout,
        IReadOnlyList<TransportRoute> before,
        IReadOnlyList<TransportRoute> after,
        string description)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _before = before ?? throw new ArgumentNullException(nameof(before));
        _after = after ?? throw new ArgumentNullException(nameof(after));
        Description = description;
    }

    public void Execute()
    {
        foreach (var oldRoute in _before)
            _layout.RemoveRoute(oldRoute.NetId);
        foreach (var newRoute in _after)
            _layout.SetRoute(newRoute);
    }

    public void Undo()
    {
        foreach (var newRoute in _after)
            _layout.RemoveRoute(newRoute.NetId);
        foreach (var oldRoute in _before)
            _layout.SetRoute(oldRoute);
    }
}

public sealed class ReplaceAnchorSpaceCommand(FactoryLayout layout, BuildSpace next, string description) : ICommand
{
    private readonly BuildSpace _previous = layout.Space;
    public string Description => description;

    public void Execute() => layout.UpdateSpace(next);

    public void Undo() => layout.UpdateSpace(_previous);
}
