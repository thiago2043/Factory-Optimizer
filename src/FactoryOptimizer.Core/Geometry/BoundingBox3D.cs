namespace FactoryOptimizer.Core.Geometry;

/// <summary>
/// Value Object imutÃ¡vel que representa um volume alinhado aos eixos (AABB inteiro).
/// O intervalo ocupado Ã© [Min, MaxExclusive), ou seja, Min incluso e MaxExclusive excluso.
/// </summary>
public readonly record struct BoundingBox3D
{
    public GridCoord3D Min { get; }
    public GridCoord3D Size { get; }

    /// <summary>Limite superior exclusivo da caixa (Min + Size).</summary>
    public GridCoord3D MaxExclusive => Min + Size;

    /// <summary>Ãrea da projeÃ§Ã£o no chÃ£o (plano XZ).</summary>
    public long FootprintArea => (long)Size.X * Size.Z;

    /// <summary>Volume total em cÃ©lulas (voxels).</summary>
    public long Volume => (long)Size.X * Size.Y * Size.Z;

    public BoundingBox3D(GridCoord3D min, GridCoord3D size)
    {
        if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "As dimensÃµes de uma BoundingBox3D devem ser positivas.");

        Min = min;
        Size = size;
    }

    /// <summary>Verifica se uma cÃ©lula pertence a este volume.</summary>
    public bool Contains(GridCoord3D cell)
    {
        var max = MaxExclusive;
        return cell.X >= Min.X && cell.X < max.X
            && cell.Y >= Min.Y && cell.Y < max.Y
            && cell.Z >= Min.Z && cell.Z < max.Z;
    }

    /// <summary>Verifica se outra caixa cabe integralmente dentro desta.</summary>
    public bool Contains(BoundingBox3D other)
    {
        var max = MaxExclusive;
        var otherMax = other.MaxExclusive;
        return other.Min.X >= Min.X && otherMax.X <= max.X
            && other.Min.Y >= Min.Y && otherMax.Y <= max.Y
            && other.Min.Z >= Min.Z && otherMax.Z <= max.Z;
    }

    /// <summary>
    /// Verifica sobreposiÃ§Ã£o volumÃ©trica real.
    /// Caixas apenas encostadas face-a-face NÃƒO colidem (permite acoplamento direto entre mÃ¡quinas).
    /// </summary>
    public bool Intersects(BoundingBox3D other)
    {
        var max = MaxExclusive;
        var otherMax = other.MaxExclusive;
        return Min.X < otherMax.X && max.X > other.Min.X
            && Min.Y < otherMax.Y && max.Y > other.Min.Y
            && Min.Z < otherMax.Z && max.Z > other.Min.Z;
    }

    /// <summary>Retorna uma nova caixa deslocada pelo vetor informado.</summary>
    public BoundingBox3D Translated(GridCoord3D offset) => new(Min + offset, Size);

    /// <summary>Retorna a menor caixa que envolve simultaneamente esta caixa e outra.</summary>
    public BoundingBox3D Union(BoundingBox3D other)
    {
        int minX = Math.Min(Min.X, other.Min.X);
        int minY = Math.Min(Min.Y, other.Min.Y);
        int minZ = Math.Min(Min.Z, other.Min.Z);

        var maxA = MaxExclusive;
        var maxB = other.MaxExclusive;
        int maxX = Math.Max(maxA.X, maxB.X);
        int maxY = Math.Max(maxA.Y, maxB.Y);
        int maxZ = Math.Max(maxA.Z, maxB.Z);

        return new BoundingBox3D(
            new GridCoord3D(minX, minY, minZ),
            new GridCoord3D(maxX - minX, maxY - minY, maxZ - minZ)
        );
    }
}