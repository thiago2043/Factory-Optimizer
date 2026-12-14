using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Commands;

/// <summary>Helper interno para aplicar translação/rotação a qualquer entidade concreta suportada.</summary>
internal static class PlaceableMutationHelper
{
    public static void Move(IPlaceable entity, GridCoord3D newOrigin)
    {
        switch (entity)
        {
            case MachineInstance m: m.MoveTo(newOrigin); break;
            case FactoryModule mod: mod.MoveTo(newOrigin); break;
            default: throw new NotSupportedException($"Tipo '{entity.GetType().Name}' não suporta movimentação.");
        }
    }

    public static void Rotate(IPlaceable entity, int deltaQuarterTurns)
    {
        switch (entity)
        {
            case MachineInstance m: m.Rotate(deltaQuarterTurns); break;
            case FactoryModule mod: mod.Rotate(deltaQuarterTurns); break;
            default: throw new NotSupportedException($"Tipo '{entity.GetType().Name}' não suporta rotação.");
        }
    }
}

/// <summary>Comando reversível para adicionar uma máquina ou módulo ao layout.</summary>
public sealed class PlaceEntityCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly IPlaceable _entity;

    public string Description => $"Posicionar '{_entity.InstanceId}' em {_entity.Origin}";

    public PlaceEntityCommand(FactoryLayout layout, IPlaceable entity)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
    }

    public void Execute() => _layout.AddPlaceable(_entity);
    public void Undo() => _layout.RemovePlaceable(_entity.InstanceId);
}

/// <summary>Comando reversível para remover uma entidade do layout.</summary>
public sealed class RemoveEntityCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly string _entityId;
    private IPlaceable? _removedEntity;

    public string Description => $"Remover '{_entityId}'";

    public RemoveEntityCommand(FactoryLayout layout, string entityId)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        _entityId = entityId;
    }

    public void Execute()
    {
        if (_layout.Placeables.TryGetValue(_entityId, out var existing))
        {
            _removedEntity = existing;
            _layout.RemovePlaceable(_entityId);
        }
    }

    public void Undo()
    {
        if (_removedEntity is not null)
            _layout.AddPlaceable(_removedEntity);
    }
}

/// <summary>Comando reversível para mover uma entidade e sincronizar o índice espacial O(1).</summary>
public sealed class MoveEntityCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly IPlaceable _entity;
    private readonly GridCoord3D _oldOrigin;
    private readonly GridCoord3D _newOrigin;

    public string Description => $"Mover '{_entity.InstanceId}' para {_newOrigin}";

    public MoveEntityCommand(FactoryLayout layout, IPlaceable entity, GridCoord3D newOrigin)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
        _oldOrigin = entity.Origin;
        _newOrigin = newOrigin;
    }

    public void Execute()
    {
        PlaceableMutationHelper.Move(_entity, _newOrigin);
        _layout.RefreshPlaceableIndex(_entity.InstanceId);
    }

    public void Undo()
    {
        PlaceableMutationHelper.Move(_entity, _oldOrigin);
        _layout.RefreshPlaceableIndex(_entity.InstanceId);
    }
}

/// <summary>Comando reversível para girar uma entidade em múltiplos de 90° no eixo Y.</summary>
public sealed class RotateEntityCommand : ICommand
{
    private readonly FactoryLayout _layout;
    private readonly IPlaceable _entity;
    private readonly int _deltaQuarterTurns;

    public string Description => $"Girar '{_entity.InstanceId}' ({_deltaQuarterTurns * 90}°)";

    public RotateEntityCommand(FactoryLayout layout, IPlaceable entity, int deltaQuarterTurns = 1)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
        _deltaQuarterTurns = GridTransform.NormalizeQuarterTurns(deltaQuarterTurns);
    }

    public void Execute()
    {
        PlaceableMutationHelper.Rotate(_entity, _deltaQuarterTurns);
        _layout.RefreshPlaceableIndex(_entity.InstanceId);
    }

    public void Undo()
    {
        PlaceableMutationHelper.Rotate(_entity, -_deltaQuarterTurns);
        _layout.RefreshPlaceableIndex(_entity.InstanceId);
    }
}