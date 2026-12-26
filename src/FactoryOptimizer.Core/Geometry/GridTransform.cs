namespace FactoryOptimizer.Core.Geometry;

/// <summary>
/// Centraliza a matemática de rotação discreta (múltiplos de 90° em torno do eixo Y).
/// Garante que máquinas e módulos compostos usem exatamente a mesma regra espacial (princípio DRY).
/// </summary>
public static class GridTransform
{
    /// <summary>Normaliza qualquer número de giros de 90° (positivo ou negativo) para o intervalo [0..3].</summary>
    public static int NormalizeQuarterTurns(int quarterTurns) =>
        ((quarterTurns % 4) + 4) % 4;

    /// <summary>Calcula as dimensões (Largura X, Altura Y, Profundidade Z) após rotacionar no eixo Y.</summary>
    public static GridCoord3D RotateSizeY(GridCoord3D size, int quarterTurns)
    {
        int turns = NormalizeQuarterTurns(quarterTurns);
        return (turns % 2 == 1)
            ? new GridCoord3D(size.Z, size.Y, size.X)
            : size;
    }

    /// <summary>
    /// Rotaciona uma coordenada local (dentro de uma caixa de tamanho 'boxSize') em torno do eixo Y.
    /// Mantém todas as células resultantes no quadrante positivo [0 .. newSize - 1].
    /// </summary>
    public static GridCoord3D RotateLocalCoordY(GridCoord3D localCoord, GridCoord3D boxSize, int quarterTurns)
    {
        int turns = NormalizeQuarterTurns(quarterTurns);
        var current = localCoord;
        var currentSize = boxSize;

        for (int i = 0; i < turns; i++)
        {
            // Rotação de 90° no sentido horário olhando de +Y para baixo:
            // Novo X vem do eixo Z invertido; Novo Z vem do eixo X antigo.
            current = new GridCoord3D((currentSize.Z - 1) - current.Z, current.Y, current.X);
            currentSize = new GridCoord3D(currentSize.Z, currentSize.Y, currentSize.X);
        }

        return current;
    }
}