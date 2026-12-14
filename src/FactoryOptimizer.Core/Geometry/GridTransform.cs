namespace FactoryOptimizer.Core.Geometry;

/// <summary>
/// Centraliza a matemÃ¡tica de rotaÃ§Ã£o discreta (mÃºltiplos de 90Â° em torno do eixo Y).
/// Garante que mÃ¡quinas e mÃ³dulos compostos usem exatamente a mesma regra espacial (princÃ­pio DRY).
/// </summary>
public static class GridTransform
{
    /// <summary>Normaliza qualquer nÃºmero de giros de 90Â° (positivo ou negativo) para o intervalo [0..3].</summary>
    public static int NormalizeQuarterTurns(int quarterTurns) =>
        ((quarterTurns % 4) + 4) % 4;

    /// <summary>Calcula as dimensÃµes (Largura X, Altura Y, Profundidade Z) apÃ³s rotacionar no eixo Y.</summary>
    public static GridCoord3D RotateSizeY(GridCoord3D size, int quarterTurns)
    {
        int turns = NormalizeQuarterTurns(quarterTurns);
        return (turns % 2 == 1)
            ? new GridCoord3D(size.Z, size.Y, size.X)
            : size;
    }

    /// <summary>
    /// Rotaciona uma coordenada local (dentro de uma caixa de tamanho 'boxSize') em torno do eixo Y.
    /// MantÃ©m todas as cÃ©lulas resultantes no quadrante positivo [0 .. newSize - 1].
    /// </summary>
    public static GridCoord3D RotateLocalCoordY(GridCoord3D localCoord, GridCoord3D boxSize, int quarterTurns)
    {
        int turns = NormalizeQuarterTurns(quarterTurns);
        var current = localCoord;
        var currentSize = boxSize;

        for (int i = 0; i < turns; i++)
        {
            // RotaÃ§Ã£o de 90Â° no sentido horÃ¡rio olhando de +Y para baixo:
            // Novo X vem do eixo Z invertido; Novo Z vem do eixo X antigo.
            current = new GridCoord3D((currentSize.Z - 1) - current.Z, current.Y, current.X);
            currentSize = new GridCoord3D(currentSize.Z, currentSize.Y, currentSize.X);
        }

        return current;
    }
}