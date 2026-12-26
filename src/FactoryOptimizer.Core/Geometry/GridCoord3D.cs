namespace FactoryOptimizer.Core.Geometry;

/// <summary>
/// Value Object imutável que representa uma coordenada inteira ou dimensão em grade 2D/3D.
/// Por ser 'readonly record struct', não gera alocação no Heap (zero pressão no Garbage Collector no celular).
/// </summary>
public readonly record struct GridCoord3D(int X, int Y, int Z)
{
    public static readonly GridCoord3D Zero = new(0, 0, 0);
    public static readonly GridCoord3D One  = new(1, 1, 1);

    /// <summary>Move a coordenada uma célula na direção informada.</summary>
    public GridCoord3D Step(Direction3D direction, int distance = 1)
    {
        var delta = direction.ToUnitVector();
        return new GridCoord3D(
            X + delta.X * distance,
            Y + delta.Y * distance,
            Z + delta.Z * distance
        );
    }

    /// <summary>Distância de Manhattan em 3D (heurística admissível padrão para o roteador A*).</summary>
    public int ManhattanDistanceTo(GridCoord3D other) =>
        Math.Abs(X - other.X) + Math.Abs(Y - other.Y) + Math.Abs(Z - other.Z);

    public static GridCoord3D operator +(GridCoord3D a, GridCoord3D b) =>
        new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static GridCoord3D operator -(GridCoord3D a, GridCoord3D b) =>
        new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public override string ToString() => $"({X}, {Y}, {Z})";
}