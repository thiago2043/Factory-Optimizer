using System.Text.Json.Serialization;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

public enum OutputDistribution { FirstCompatible, RoundRobin }

public readonly record struct TransportPort(
    GridCoord3D Cell,
    Direction3D Face,
    int? MaxDropSightHeight = null,
    GridCoord3D? ExitOffset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxHorizontalSight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int DropReceiveBonus = 0)
{
    // Cell é a face física. Só a emissão se desloca, sem ocupar espaço no mapa.
    [JsonIgnore]
    public GridCoord3D ExitCell => Cell + (ExitOffset ?? GridCoord3D.Zero);

    public bool IsExternalTo(IReadOnlySet<GridCoord3D> cells) =>
        cells.Contains(Cell) && !cells.Contains(Cell.Step(Face));

    public GridCoord3D CellOnBoxFace(GridCoord3D size) => Face switch
    {
        Direction3D.West => Cell with { X = 0 },
        Direction3D.East => Cell with { X = size.X - 1 },
        Direction3D.Down => Cell with { Y = 0 },
        Direction3D.Up => Cell with { Y = size.Y - 1 },
        Direction3D.North => Cell with { Z = 0 },
        _ => Cell with { Z = size.Z - 1 }
    };
}

/// <summary>Faces e saídas antes da rotação da peça. Leste corresponde ao X positivo local.</summary>
public sealed record TransportConnections(
    IReadOnlyList<Direction3D> InputFaces,
    IReadOnlyList<TransportPort> Outputs,
    OutputDistribution Distribution = OutputDistribution.FirstCompatible,
    IReadOnlyList<TransportPort>? InputPorts = null,
    bool AllExternalInputs = false,
    IReadOnlyList<TransportPort>? BeltInputs = null)
{
    public IReadOnlySet<TransportPort> ResolveInputs(IReadOnlySet<GridCoord3D> cells)
    {
        var entries = new HashSet<TransportPort>(InputPorts ?? []);
        var declaredKeys = (InputPorts ?? []).Select(p => (p.Cell, p.Face)).ToHashSet();
        var faces = AllExternalInputs ? Enum.GetValues<Direction3D>() : InputFaces;
        var excluded = AllExternalInputs
            ? Outputs.Select(port => (port.Cell, port.Face)).ToHashSet()
            : new HashSet<(GridCoord3D, Direction3D)>();
        foreach (var cell in cells)
        foreach (var face in faces)
        {
            // "Todas" exclui saídas do atalho. Uma entrada declarada na mesma face permite os dois sentidos
            // e preserva propriedades extras (alcance horizontal e bônus de queda) já informadas em InputPorts.
            if (!excluded.Contains((cell, face)) && !declaredKeys.Contains((cell, face)) && !cells.Contains(cell.Step(face)))
                entries.Add(new TransportPort(cell, face));
        }
        return entries;
    }
}

