using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Domain;

public readonly record struct PaintTarget(GridCoord3D Cell, Direction3D? Face = null, int? U = null, int? V = null)
{
    public const int PixelsPerFace = 8;

    internal bool IsValid =>
        (Face is null || Enum.IsDefined(Face.Value)) &&
        (U is null && V is null || Face is not null && U is >= 0 and < PixelsPerFace && V is >= 0 and < PixelsPerFace);
}

public sealed record VoxelPaint(PaintTarget Target, string ColorHex)
{
    internal static IReadOnlyDictionary<PaintTarget, string> Collect(IEnumerable<VoxelPaint>? paints, Func<GridCoord3D, bool> contains)
    {
        var result = new Dictionary<PaintTarget, string>();
        foreach (var paint in paints ?? [])
        {
            if (!paint.Target.IsValid || !contains(paint.Target.Cell))
                throw new ArgumentException("A pintura precisa apontar para um cubo, uma face ou um pixel válido.", nameof(paints));
            string color = DisplayColor.Normalize(paint.ColorHex) ?? throw new ArgumentException("Informe a cor da pintura.", nameof(paints));
            if (!result.TryAdd(paint.Target, color))
                throw new ArgumentException("Há mais de uma cor para a mesma região da peça.", nameof(paints));
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<PaintTarget, string>(result);
    }
}
