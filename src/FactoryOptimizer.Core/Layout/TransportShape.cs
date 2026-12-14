using System.Globalization;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

public static class TransportShape
{
    // A mesma geometria alimenta a prévia e o A*. Limita o volume de texto expandido antes de alocar células.
    private const int MaxCells = 50_000;

    public static List<GridCoord3D> Parse(string text)
    {
        var cells = new List<GridCoord3D>();
        if (TryBoxDimensions(text, out var size))
        {
            var (x, y, z) = (size.X, size.Y, size.Z);
            if (x <= 0 || y <= 0 || z <= 0 || x > MaxCells || y > MaxCells || z > MaxCells || (long)x * y * z > MaxCells)
                throw new FormatException($"Use dimensões positivas com até {MaxCells:N0} células.");
            for (int dx = 1; dx <= x; dx++)
                for (int dy = 0; dy < y; dy++)
                    for (int dz = 0; dz < z; dz++)
                        cells.Add(new GridCoord3D(dx, dy, dz));
            return cells;
        }

        foreach (var token in text.Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryCoordinate(token, out var cell))
                throw new FormatException($"Geometria inválida em '{token}'. Use XxYxZ ou coordenadas x,y,z.");
            cells.Add(cell);
        }
        return cells;
    }

    public static bool TryBoxDimensions(string text, out GridCoord3D dimensions) =>
        TryCoordinate(text.Trim().ToLowerInvariant().Replace('×', 'x').Replace('x', ','), out dimensions)
        && (text.Contains('x', StringComparison.OrdinalIgnoreCase) || text.Contains('×'));

    public static string Format(IReadOnlyList<GridCoord3D> cells)
    {
        if (cells.Count > 0 && cells.Min(c => c.X) == 1 && cells.Min(c => c.Y) == 0 && cells.Min(c => c.Z) == 0)
        {
            int x = cells.Max(c => c.X);
            long y = cells.Max(c => c.Y) + 1L;
            long z = cells.Max(c => c.Z) + 1L;
            if (x <= MaxCells && y <= MaxCells && z <= MaxCells && x * y * z == cells.Count)
                return $"{x}x{y}x{z}";
        }
        return string.Join("; ", cells.Select(c => $"{c.X},{c.Y},{c.Z}"));
    }

    public static bool TryCoordinate(string text, out GridCoord3D cell)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int z))
        {
            cell = new GridCoord3D(x, y, z);
            return true;
        }
        cell = GridCoord3D.Zero;
        return false;
    }
}
