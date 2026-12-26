namespace FactoryOptimizer.Core.Geometry;

/// <summary>
/// Representa as seis direções cardeais de uma grade 3D.
/// Convenção de eixos (idêntica à Godot 4 e Unity, evitando conversões):
/// X+ = Leste (East), Y+ = Cima/Andar (Up), Z+ = Sul (South), Z- = Norte (North).
/// </summary>
public enum Direction3D
{
    North = 0, // ( 0,  0, -1)
    East  = 1, // (+1,  0,  0)
    South = 2, // ( 0,  0, +1)
    West  = 3, // (-1,  0,  0)
    Up    = 4, // ( 0, +1,  0)
    Down  = 5  // ( 0, -1,  0)
}

/// <summary>
/// Métodos de extensão coesos para operar direções sem espalhar switch-cases pelo projeto.
/// </summary>
public static class Direction3DExtensions
{
    /// <summary>Retorna a direção exatamente oposta (útil para validar encaixe entre duas portas).</summary>
    public static Direction3D Opposite(this Direction3D direction) => direction switch
    {
        Direction3D.North => Direction3D.South,
        Direction3D.South => Direction3D.North,
        Direction3D.East  => Direction3D.West,
        Direction3D.West  => Direction3D.East,
        Direction3D.Up    => Direction3D.Down,
        Direction3D.Down  => Direction3D.Up,
        _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Direção inválida.")
    };

    /// <summary>Converte a direção em um vetor unitário inteiro na grade.</summary>
    public static GridCoord3D ToUnitVector(this Direction3D direction) => direction switch
    {
        Direction3D.North => new GridCoord3D( 0,  0, -1),
        Direction3D.East  => new GridCoord3D( 1,  0,  0),
        Direction3D.South => new GridCoord3D( 0,  0,  1),
        Direction3D.West  => new GridCoord3D(-1,  0,  0),
        Direction3D.Up    => new GridCoord3D( 0,  1,  0),
        Direction3D.Down  => new GridCoord3D( 0, -1,  0),
        _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Direção inválida.")
    };

    /// <summary>Indica se a direção é vertical (eixo Y).</summary>
    public static bool IsVertical(this Direction3D direction) =>
        direction is Direction3D.Up or Direction3D.Down;

    /// <summary>
    /// Rotaciona a direção no sentido horário em torno do eixo vertical Y (olhando de cima para baixo).
    /// Direções verticais (Up/Down) permanecem inalteradas.
    /// </summary>
    public static Direction3D RotateClockwiseY(this Direction3D direction, int quarterTurns)
    {
        if (direction.IsVertical())
            return direction;

        int turns = GridTransform.NormalizeQuarterTurns(quarterTurns);
        // Como North=0, East=1, South=2, West=3, somar 'turns' módulo 4 equivale à rotação horária.
        return (Direction3D)(((int)direction + turns) % 4);
    }
}