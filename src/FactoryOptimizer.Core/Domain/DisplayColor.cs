namespace FactoryOptimizer.Core.Domain;

internal static class DisplayColor
{
    public static string? Normalize(string? colorHex)
    {
        if (string.IsNullOrWhiteSpace(colorHex)) return null;
        var hex = colorHex.Trim().TrimStart('#');
        if (hex.Length != 6 || !hex.All(Uri.IsHexDigit))
            throw new ArgumentException("Use uma cor no formato #RRGGBB.", nameof(colorHex));
        return "#" + hex.ToUpperInvariant();
    }
}
