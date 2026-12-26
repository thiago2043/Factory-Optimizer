using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Solvers.Routing;

internal sealed class MachineBufferState
{
    private enum Readiness { Waiting, Ready, WrongItem }
    private readonly record struct Stock(string ItemId, long UnitsPerVolume, int Volumes);

    private sealed class Position(MachineBuffer definition)
    {
        public MachineBuffer Definition { get; } = definition;
        public LinkedList<Stock> Stored { get; } = new((definition.InitialItems ?? [])
            .Select(item => new Stock(item.ItemId, 1, item.Quantity)));
        public Queue<(string ItemId, long Units, Action Accepted)> WaitingOutside { get; } = new();
        public int Count { get; set; } = (definition.InitialItems ?? []).Sum(item => item.Quantity);

        public void Store(string itemId, long units)
        {
            if (Stored.Last?.Value is { } last && last.ItemId == itemId && last.UnitsPerVolume == units)
                Stored.Last.Value = last with { Volumes = last.Volumes + 1 };
            else
                Stored.AddLast(new Stock(itemId, units, 1));
            Count++;
        }

        public void Fill()
        {
            while (Count < Definition.Capacity && WaitingOutside.TryDequeue(out var next))
            {
                Store(next.ItemId, next.Units);
                next.Accepted();
            }
        }

        public void Consume(long quantity)
        {
            while (quantity > 0)
            {
                var first = Stored.First!;
                var stock = first.Value;
                int wholeVolumes = (int)System.Math.Min(stock.Volumes, quantity / stock.UnitsPerVolume);
                if (wholeVolumes > 0)
                {
                    Count -= wholeVolumes;
                    quantity -= wholeVolumes * stock.UnitsPerVolume;
                    if (wholeVolumes == stock.Volumes) Stored.RemoveFirst();
                    else first.Value = stock with { Volumes = stock.Volumes - wholeVolumes };
                    continue;
                }
                if (stock.Volumes == 1) first.Value = stock with { UnitsPerVolume = stock.UnitsPerVolume - quantity };
                else
                {
                    first.Value = stock with { Volumes = stock.Volumes - 1 };
                    Stored.AddFirst(new Stock(stock.ItemId, stock.UnitsPerVolume - quantity, 1));
                }
                break;
            }
        }
    }

    private readonly FactoryCatalog _catalog;
    private readonly Dictionary<string, Position> _positions;
    private readonly RecipeDef[] _recipes;
    private readonly Dictionary<string, long> _heldOutput = new();

    public MachineInstance Machine { get; }
    public bool Running { get; private set; }
    public int PendingOutside => _positions.Values.Sum(position => position.WaitingOutside.Count);
    public long PendingUnitsOutside => _positions.Values.Sum(position => position.WaitingOutside.Sum(item => item.Units));
    public string Contents => string.Join(" · ", _positions.Values.Select(position => $"{position.Definition.Id} " +
        (position.Count == 0 ? "vazia" : string.Join(", ", position.Stored.Select(item =>
            item.UnitsPerVolume == 1 ? $"{item.ItemId} ×{item.Volumes}" : $"{item.ItemId} ×{item.UnitsPerVolume} ({item.Volumes} vol.)"))))
        .Concat(_heldOutput.Select(entry => $"saída retida {entry.Key} ×{entry.Value}")));
    public bool BlockedByWrongItem => _recipes.Length > 0 &&
        _recipes.All(recipe => recipe.InputPositions.Any(input => Check(input) == Readiness.WrongItem));

    public MachineBufferState(MachineInstance machine, FactoryCatalog catalog)
    {
        Machine = machine;
        _catalog = catalog;
        var assigned = machine.AssignedRecipeIds;
        _recipes = catalog.Recipes.Values.Where(recipe => recipe.InputPositions.Count > 0 &&
            recipe.CanRunIn(machine.Definition) && (assigned.Count == 0 || assigned.Contains(recipe.Id))).ToArray();
        _positions = machine.Definition.Buffers.Values.ToDictionary(buffer => buffer.Id, buffer => new Position(buffer));
    }

    public void Receive(string bufferId, string itemId, long units, Action accepted)
    {
        var position = _positions[bufferId];
        position.WaitingOutside.Enqueue((itemId, units, accepted));
        position.Fill();
    }

    public bool ExpectsItem(string bufferId, string itemId)
    {
        var tags = _catalog.Items.GetValueOrDefault(itemId)?.Tags ?? TagSet.Empty;
        return _recipes.Any(recipe => recipe.InputPositions.Any(input => input.BufferId == bufferId &&
            TagSet.MatchesReference(itemId, tags, input.ItemId)));
    }

    public bool TryStore(string bufferId, string itemId, long units)
    {
        var position = _positions[bufferId];
        if (position.Count >= position.Definition.Capacity) return false;
        position.Store(itemId, units);
        return true;
    }

    public bool TryRelease(string bufferId, Func<string, long, bool> dispatch)
    {
        var position = _positions[bufferId];
        if (position.Stored.First?.Value is not { } first || !dispatch(first.ItemId, first.UnitsPerVolume)) return false;
        position.Consume(first.UnitsPerVolume);
        position.Fill();
        return true;
    }

    public (RecipeDef Recipe, long Cycles)? TryStart()
    {
        if (Running || _heldOutput.Count > 0) return null;
        var recipe = _recipes.FirstOrDefault(recipe => recipe.InputPositions.All(input => Check(input) == Readiness.Ready));
        if (recipe is null) return null;

        // A máquina consome apenas quando todas as cabeças das filas atendem à mesma receita.
        long cycles = recipe.PreserveStacks ? recipe.InputPositions.Min(input =>
            System.Math.Max(1, _positions[input.BufferId].Stored.First!.Value.UnitsPerVolume / input.Quantity)) : 1;
        foreach (var input in recipe.InputPositions) _positions[input.BufferId].Consume(input.Quantity * cycles);
        foreach (var position in _positions.Values) position.Fill();
        Running = true;
        return (recipe, cycles);
    }

    public void Finish() => Running = false;

    public void HoldOutput(string itemId, long count) => _heldOutput[itemId] = count;

    public bool ControlsOutput(string itemId, string portId)
    {
        var tags = _catalog.Items.GetValueOrDefault(itemId)?.Tags ?? TagSet.Empty;
        return _recipes.Any(recipe => recipe.Outputs.Keys.Any(item => TagSet.MatchesReference(itemId, tags, item)) &&
            (recipe.GetOutputPort(itemId, tags) is not { } required || portId == required));
    }

    private Readiness Check(RecipePosition input)
    {
        long remaining = input.Quantity;
        foreach (var item in _positions[input.BufferId].Stored)
        {
            var tags = _catalog.Items.GetValueOrDefault(item.ItemId)?.Tags ?? TagSet.Empty;
            if (!TagSet.MatchesReference(item.ItemId, tags, input.ItemId)) return Readiness.WrongItem;
            if (item.UnitsPerVolume > (remaining - 1) / item.Volumes) return Readiness.Ready;
            remaining -= item.UnitsPerVolume * item.Volumes;
        }
        return Readiness.Waiting;
    }
}
