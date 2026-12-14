namespace FactoryOptimizer.Core.Geometry;

/// <summary>
/// Value Object imutÃ¡vel que representa uma coordenada inteira ou dimensÃ£o em grade 2D/3D.
/// Por ser 'readonly record struct', nÃ£o gera alocaÃ§Ã£o no Heap (zero pressÃ£o no Garbage Collector no celular).
/// </summary>
public readonly record struct GridCoord3D(int X, int Y, int Z)
{
    public static readonly GridCoord3D Zero = new(0, 0, 0);
    public static readonly GridCoord3D One  = new(1, 1, 1);

    /// <summary>Move a coordenada uma cÃ©lula na direÃ§Ã£o informada.</summary>
    public GridCoord3D Step(Direction3D direction, int distance = 1)
    {
        var delta = direction.ToUnitVector();
        return new GridCoord3D(
            X + delta.X * distance,
            Y + delta.Y * distance,
            Z + delta.Z * distance
        );
    }

    /// <summary>DistÃ¢ncia de Manhattan em 3D (heurÃ­stica admissÃ­vel padrÃ£o para o roteador A*).</summary>
    public int ManhattanDistanceTo(GridCoord3D other) =>
        Math.Abs(X - other.X) + Math.Abs(Y - other.Y) + Math.Abs(Z - other.Z);

    public static GridCoord3D operator +(GridCoord3D a, GridCoord3D b) =>
        new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static GridCoord3D operator -(GridCoord3D a, GridCoord3D b) =>
        new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public override string ToString() => $"({X}, {Y}, {Z})";
}