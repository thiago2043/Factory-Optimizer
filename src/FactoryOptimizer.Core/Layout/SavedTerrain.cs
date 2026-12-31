using System.Text.RegularExpressions;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

/// <summary>
/// Terreno reutilizável com regiões permitidas, bloqueios, plataformas e âncoras opcionais.
/// Mantém os terrenos salvos independentes de qualquer fábrica ou catálogo específico.
/// </summary>
public sealed partial class SavedTerrain
{
    public string Name { get; }
    public BuildSpace Space { get; }
    public bool IncludeAnchors { get; }

    public SavedTerrain(string name, BuildSpace space, bool includeAnchors = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(space);

        Name = name.Trim();
        IncludeAnchors = includeAnchors;
        Space = new BuildSpace(
            space.AllowedRegions,
            space.BlockedRegions,
            includeAnchors ? space.FixedAnchors : [],
            space.Platforms);
    }

    /// <summary>Captura o terreno atual. Cópias geradas automaticamente de âncoras são recolhidas em modelos únicos.</summary>
    public static SavedTerrain CaptureFrom(string name, BuildSpace source, bool includeAnchors = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        var fallbackOrigin = source.AllowedRegions[0].Min;
        var anchors = includeAnchors
            ? CollapseAutoPlacedAnchorCopies(source.FixedAnchors, fallbackOrigin)
            : [];
        var snapshot = new BuildSpace(
            source.AllowedRegions,
            source.BlockedRegions,
            anchors,
            source.Platforms);
        return new SavedTerrain(name, snapshot, includeAnchors);
    }

    /// <summary>
    /// Aplica a geometria deste terreno sobre o projeto atual.
    /// Quando o terreno não inclui âncoras, preserva as âncoras manuais e recolhe cópias automáticas do projeto.
    /// </summary>
    public BuildSpace ApplyTo(BuildSpace currentSpace)
    {
        ArgumentNullException.ThrowIfNull(currentSpace);
        var fallbackOrigin = Space.AllowedRegions[0].Min;
        var anchors = IncludeAnchors
            ? Space.FixedAnchors
            : CollapseAutoPlacedAnchorCopies(currentSpace.FixedAnchors, fallbackOrigin);
        return new BuildSpace(
            Space.AllowedRegions,
            Space.BlockedRegions,
            anchors,
            Space.Platforms);
    }

    /// <summary>Resumo compacto para exibição em listas e seletores da interface.</summary>
    public string DescribeSummary()
    {
        var size = Space.OverallBounds.Size;
        string summary = Space.AllowedRegions.Count == 1
            ? $"{size.X}×{size.Y}×{size.Z}"
            : $"{Space.AllowedRegions.Count} reg. ({size.X}×{size.Y}×{size.Z})";

        if (Space.BlockedRegions.Count > 0)
            summary += $" · {Space.BlockedRegions.Count} bloq.";
        if (Space.Platforms.Count > 0)
            summary += $" · {Space.Platforms.Count} plat.";
        if (IncludeAnchors && Space.FixedAnchors.Count > 0)
            summary += $" · {Space.FixedAnchors.Count} ânc.";

        return summary;
    }

    /// <summary>Compara regiões, bloqueios, plataformas e, quando aplicável, as assinaturas recolhidas das âncoras.</summary>
    public bool MatchesGeometry(BuildSpace other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (!Space.AllowedRegions.SequenceEqual(other.AllowedRegions))
            return false;
        if (!Space.BlockedRegions.SequenceEqual(other.BlockedRegions))
            return false;
        if (Space.Platforms.Count != other.Platforms.Count)
            return false;

        for (int i = 0; i < Space.Platforms.Count; i++)
        {
            var a = Space.Platforms[i];
            var b = other.Platforms[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase) ||
                a.FloorY != b.FloorY ||
                a.MinX != b.MinX ||
                a.MinZ != b.MinZ ||
                a.SizeX != b.SizeX ||
                a.SizeZ != b.SizeZ ||
                a.ObjectCount != b.ObjectCount)
            {
                return false;
            }
        }

        if (!IncludeAnchors)
            return true;

        var expected = CollapseAutoPlacedAnchorCopies(Space.FixedAnchors, Space.AllowedRegions[0].Min);
        var actual = CollapseAutoPlacedAnchorCopies(other.FixedAnchors, other.AllowedRegions[0].Min);
        if (expected.Count != actual.Count)
            return false;

        for (int i = 0; i < expected.Count; i++)
        {
            var a = expected[i];
            var b = actual[i];
            if (!string.Equals(a.InstanceId, b.InstanceId, StringComparison.OrdinalIgnoreCase) ||
                a.Kind != b.Kind ||
                a.Origin != b.Origin ||
                a.UnrotatedSize != b.UnrotatedSize ||
                a.PlacementMode != b.PlacementMode)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Preserva âncoras manuais e reduz cópias automáticas (#auto..., -modulo-N) para um modelo único
    /// posicionado em fallbackOrigin sem rotação.
    /// </summary>
    internal static IReadOnlyList<FixedAnchor> CollapseAutoPlacedAnchorCopies(
        IReadOnlyList<FixedAnchor> anchors,
        GridCoord3D fallbackOrigin)
    {
        if (anchors.Count == 0)
            return [];

        var result = new List<FixedAnchor>(anchors.Count);
        var seenAuto = new HashSet<(string BaseId, FixedAnchorKind Kind, GridCoord3D Size, AnchorPlacementMode Mode)>();

        foreach (var anchor in anchors)
        {
            if (!anchor.IsAutoPlaced)
            {
                result.Add(anchor);
                continue;
            }

            string baseId = AutoSuffixRegex().Replace(anchor.InstanceId, string.Empty).Trim();
            if (string.IsNullOrEmpty(baseId))
                baseId = anchor.InstanceId;

            string baseDisplayName = DisplayCopyRegex().Replace(anchor.DisplayName, string.Empty).Trim();
            if (string.IsNullOrEmpty(baseDisplayName))
                baseDisplayName = baseId;

            var key = (baseId.ToLowerInvariant(), anchor.Kind, anchor.UnrotatedSize, anchor.PlacementMode);
            if (!seenAuto.Add(key))
                continue;

            result.Add(anchor.WithIdentityAndPlacement(
                baseId,
                baseDisplayName,
                fallbackOrigin,
                newRotationQuarterTurns: 0));
        }

        return result;
    }

    [GeneratedRegex(@"(-modulo-\d+)?(#auto.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AutoSuffixRegex();

    [GeneratedRegex(@"\s+#\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex DisplayCopyRegex();
}
