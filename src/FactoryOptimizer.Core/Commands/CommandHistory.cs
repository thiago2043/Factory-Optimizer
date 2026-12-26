namespace FactoryOptimizer.Core.Commands;

/// <summary>Contrato do Padrão Command para ações reversíveis no editor 2D/3D.</summary>
public interface ICommand
{
    string Description { get; }
    void Execute();
    void Undo();
}

/// <summary>
/// Gerenciador de histórico Undo/Redo em memória O(1).
/// Em vez de serializar/clonar toda a fábrica a cada clique, guarda apenas o delta reversível.
/// </summary>
public sealed class CommandHistory
{
    public const int DefaultMaxCapacity = 100_000;

    private readonly LinkedList<ICommand> _undoStack = new();
    private readonly Stack<ICommand> _redoStack = new();
    private readonly int _maxCapacity;

    public int MaxCapacity => _maxCapacity;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;

    public CommandHistory(int maxCapacity = DefaultMaxCapacity)
    {
        if (maxCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCapacity), "Capacidade do histórico deve ser positiva.");
        _maxCapacity = maxCapacity;
    }

    public void Execute(ICommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        command.Execute();

        _undoStack.AddLast(command);
        while (_undoStack.Count > _maxCapacity)
            _undoStack.RemoveFirst();

        _redoStack.Clear();
    }

    public bool Undo()
    {
        if (_undoStack.Last is null)
            return false;

        var command = _undoStack.Last.Value;
        command.Undo();
        _undoStack.RemoveLast();
        _redoStack.Push(command);
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0)
            return false;

        var command = _redoStack.Peek();
        command.Execute();
        _redoStack.Pop();
        _undoStack.AddLast(command);
        return true;
    }

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
    }
}
