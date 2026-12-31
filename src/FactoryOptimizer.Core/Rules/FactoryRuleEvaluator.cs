using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Rules;

public static class FactoryRuleEvaluator
{
    internal sealed class DropSightRules(int? original, IReadOnlyList<FactoryRule> rules)
    {
        // A busca pode alcançar qualquer receptor. O limite exato só é conhecido no pouso.
        public int? SearchHeight => ForReceiver("", null) is int fallback
            ? System.Math.Max(fallback, rules.Max(rule => rule.DropSightHeight!.Value)) : null;

        public int? SearchHeightWithBonus(int maxBonus) =>
            SearchHeight is int s ? s + System.Math.Max(0, maxBonus) : null;

        public int? ForReceiver(string? id, TagSet? tags) => ForReceiver(id, tags, 0);

        public int? ForReceiver(string? id, TagSet? tags, int dropReceiveBonus)
        {
            foreach (var rule in rules)
            {
                bool isWildcard = string.IsNullOrWhiteSpace(rule.NeighborId) || rule.NeighborId == "*";
                if (isWildcard)
                    return rule.DropSightHeight + dropReceiveBonus;
                // Exceção específica de par remetente->receptor já define o limite exato sem somar o bônus genérico da face.
                if (!string.IsNullOrEmpty(id) && Matches(rule.NeighborId, id, tags))
                    return rule.DropSightHeight;
            }
            return original is int baseHeight ? baseHeight + dropReceiveBonus : null;
        }
    }

    internal static DropSightRules? GetDropSightRules(FactoryLayout layout, string subjectId, Direction3D heading,
        int? original, TagSet? tags = null)
    {
        if (layout.Physics.FactoryRules is not { Count: > 0 } rules) return null;
        List<FactoryRule>? matching = null;
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (rule.Effect == FactoryRuleEffect.SetDropSightHeight && rule.DropSightHeight is >= 0 &&
                Matches(rule.SubjectId, subjectId, tags) && MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset))
                (matching ??= []).Add(rule);
        }
        return matching is null ? null : new DropSightRules(original, matching);
    }

    internal static DropSightRules? GetDropSightRules(FactoryLayout layout, WorldPort source)
    {
        if (layout.Physics.FactoryRules?.Any(r => r.Effect == FactoryRuleEffect.SetDropSightHeight) != true)
            return null;
        var (id, tags) = ElementAt(layout, source.WorldCell);
        return id is null ? null : GetDropSightRules(layout, id, source.WorldFace, source.Definition.MaxDropSightHeight, tags);
    }

    internal static (string? Id, TagSet? Tags) ElementAt(FactoryLayout layout, GridCoord3D cell)
    {
        var owners = layout.GetPlaceableIdsAt(cell);
        if (owners.Count > 0)
        {
            var owner = layout.Placeables[owners[0]];
            return (SubjectId(owner), SubjectTags(owner));
        }
        var anchor = layout.Space.FindAnchorAt(cell);
        return (anchor?.InstanceId, anchor?.Tags);
    }

    public static FactoryRule? FindViolation(
        FactoryLayout layout, FactoryRuleEffect effect, string subjectId, GridCoord3D origin,
        Direction3D heading, Func<GridCoord3D, IEnumerable<string>>? transportAt = null, bool evaluatingCandidate = false,
        TagSet? subjectTags = null, GridCoord3D? subjectUnrotatedSize = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieces = null)
    {
        foreach (var rule in layout.Physics.FactoryRules ?? Array.Empty<FactoryRule>())
        {
            if (rule.Effect != effect || !Matches(rule.SubjectId, subjectId, subjectTags) || !MatchesHeading(rule, heading))
                continue;

            if (rule.Condition != FactoryRuleCondition.RelativeElement)
            {
                if (MatchesGrid(rule.Condition, layout.Ruleset)) return rule;
                continue;
            }

            // Na busca, a ausência pode mudar quando o roteador acrescentar as próximas peças.
            if (evaluatingCandidate && !rule.WhenPresent) continue;

            var offset = ResolveRelativeOffset(rule.RelativeCell, heading, subjectUnrotatedSize);
            var cell = origin + offset;
            bool neighborPresent = ElementsAt(layout, cell)
                .Any(el => Matches(rule.NeighborId, el.Id, el.Tags))
                || (transportAt?.Invoke(cell) ?? Array.Empty<string>())
                    .Any(id => Matches(rule.NeighborId, id, pieces?.GetValueOrDefault(id)?.Tags));
            if (neighborPresent == rule.WhenPresent)
                return rule;
        }
        return null;
    }

    public static bool IgnoresGlobalOutputPriority(FactoryLayout? layout, string subjectId, Direction3D heading, TagSet? subjectTags = null)
    {
        if (layout?.Physics.FactoryRules is not { Count: > 0 } rules) return false;
        var winning = rules.LastOrDefault(rule =>
            (rule.Effect is FactoryRuleEffect.IgnoreGlobalOutputPriority or FactoryRuleEffect.PreferLeftOutput or FactoryRuleEffect.PreferRightOutput) &&
            MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset) && Matches(rule.SubjectId, subjectId, subjectTags));
        return winning?.Effect == FactoryRuleEffect.IgnoreGlobalOutputPriority;
    }

    public static bool ReversesOutputPriority(FactoryLayout? layout, string subjectId, Direction3D heading, TagSet? subjectTags = null)
    {
        if (layout?.Physics.FactoryRules is not { Count: > 0 } rules) return false;
        var winning = rules.LastOrDefault(rule =>
            (rule.Effect is FactoryRuleEffect.ReverseOutputPriority or FactoryRuleEffect.IgnoreGlobalOutputPriority) &&
            MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset) && Matches(rule.SubjectId, subjectId, subjectTags));
        return winning?.Effect == FactoryRuleEffect.ReverseOutputPriority;
    }

    // Uma saída pode apontar para o lado oposto ao eixo local da peça, como numa rampa de descida.
    internal static IEnumerable<T> OrderByOutputSide<T>(FactoryLayout? layout, string subjectId, TagSet? tags,
        IEnumerable<T> order, Func<T, Direction3D> worldFace, Func<T, GridCoord3D> worldCell)
    {
        if (layout?.Physics.FactoryRules is not { Count: > 0 } rules ||
            !rules.Any(r => r.Effect is FactoryRuleEffect.PreferLeftOutput or FactoryRuleEffect.PreferRightOutput))
            return order;

        // Reordene apenas saídas paralelas. As demais conservam seu lugar na lista de prioridades.
        var ports = order.ToArray();
        foreach (var group in Enumerable.Range(0, ports.Length).GroupBy(i => worldFace(ports[i])))
        {
            var face = group.Key;
            if (face.IsVertical() || group.Count() < 2) continue;
            var rule = rules.LastOrDefault(r =>
                (r.Effect is FactoryRuleEffect.PreferLeftOutput or FactoryRuleEffect.PreferRightOutput or FactoryRuleEffect.IgnoreGlobalOutputPriority) &&
                MatchesHeading(r, face) && MatchesGrid(r.Condition, layout.Ruleset) && Matches(r.SubjectId, subjectId, tags));
            if (rule is null || rule.Effect == FactoryRuleEffect.IgnoreGlobalOutputPriority) continue;
            var side = face.RotateClockwiseY(rule.Effect == FactoryRuleEffect.PreferRightOutput ? 1 : -1).ToUnitVector();
            var sorted = group.Select(i => ports[i]).OrderByDescending(port =>
            {
                var cell = worldCell(port);
                return (long)cell.X * side.X + (long)cell.Z * side.Z;
            }).ToArray();
            int next = 0;
            foreach (int i in group) ports[i] = sorted[next++];
        }
        return ports;
    }

    public static bool RequiresBeltInput(FactoryLayout layout, string subjectId, Direction3D heading, TagSet? tags = null) =>
        layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.RequireBeltInput &&
            Matches(rule.SubjectId, subjectId, tags) && MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset)) == true;

    public static bool RequiresStraightSidePickup(FactoryLayout layout, string subjectId, Direction3D heading, TagSet? tags = null) =>
        layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.RequireStraightSidePickup &&
            Matches(rule.SubjectId, subjectId, tags) && MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset)) == true;

    public static bool RequiresAdjacentInput(FactoryLayout? layout, string subjectId, Direction3D heading, TagSet? subjectTags = null) =>
        layout?.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.RequireAdjacentInput &&
            Matches(rule.SubjectId, subjectId, subjectTags) && MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset)) == true;

    public static bool RequiresAdjacentInput(FactoryLayout? layout, IPlaceable element)
    {
        if (layout is null) return false;
        var tags = SubjectTags(element);
        var heading = Direction3D.East.RotateClockwiseY(element.RotationQuarterTurns);
        return RequiresAdjacentInput(layout, SubjectId(element), heading, tags);
    }

    public static bool SourceRequiresAdjacentInput(FactoryLayout? layout, WorldPort source) =>
        SourceRequires(layout, source, FactoryRuleEffect.RequireAdjacentInput);

    public static bool SourceRequiresBeltInput(FactoryLayout? layout, WorldPort source) =>
        SourceRequires(layout, source, FactoryRuleEffect.RequireBeltInput);

    private static bool SourceRequires(FactoryLayout? layout, WorldPort source, FactoryRuleEffect effect)
    {
        if (layout?.Physics.FactoryRules is not { Count: > 0 }) return false;
        if (!layout.Physics.FactoryRules.Any(r => r.Effect == effect)) return false;
        bool Applies(IPlaceable element) => effect == FactoryRuleEffect.RequireAdjacentInput
            ? RequiresAdjacentInput(layout, element)
            : RequiresBeltInput(layout, SubjectId(element), Direction3D.East.RotateClockwiseY(element.RotationQuarterTurns),
                SubjectTags(element));

        foreach (var id in layout.GetPlaceableIdsAt(source.WorldCell))
        {
            var element = layout.Placeables[id];
            if (element.GetExternalPorts().Any(p => p.Key == source.Key) && Applies(element))
                return true;
        }

        if (layout.Space.FindAnchorAt(source.WorldCell) is { } anchor &&
            anchor.GetExternalPorts().Any(p => p.Key == source.Key) && Applies(anchor))
            return true;

        return false;
    }

    public static TagFilter RecipeFilter(FactoryCatalog catalog, TagFilter filter, GameRuleset ruleset, PhysicsConfig? physics)
    {
        var disables = physics?.FactoryRules?.Where(rule => rule.Effect == FactoryRuleEffect.DisableRecipe &&
            MatchesGrid(rule.Condition, ruleset)).ToArray();
        if (disables is not { Length: > 0 }) return filter;
        var blocked = catalog.Recipes.Values
            .Where(recipe => disables.Any(rule => Matches(rule.SubjectId, recipe.Id, recipe.Tags)))
            .Select(recipe => recipe.Id);
        return new TagFilter(filter.Whitelist, filter.Blacklist.Concat(blocked));
    }

    public static bool IsRecipeDisabled(string recipeId, GameRuleset ruleset, PhysicsConfig physics, TagSet? recipeTags = null) =>
        physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.DisableRecipe
            && MatchesGrid(rule.Condition, ruleset) && Matches(rule.SubjectId, recipeId, recipeTags)) == true;

    public static string SubjectId(IPlaceable element) =>
        element is MachineInstance machine ? machine.Definition.Id : element.InstanceId;

    internal static TagSet? SubjectTags(IPlaceable element) => element switch
    {
        MachineInstance machine => machine.Definition.Tags,
        FixedAnchor anchor => anchor.Tags,
        _ => null
    };

    private static GridCoord3D ResolveRelativeOffset(GridCoord3D relativeCell, Direction3D heading, GridCoord3D? unrotatedSize)
    {
        if (unrotatedSize is { } sz && (sz.X > 1 || sz.Y > 1 || sz.Z > 1))
        {
            int turns = GridTransform.NormalizeQuarterTurns((int)heading - (int)Direction3D.East);
            return GridTransform.RotateLocalCoordY(relativeCell, sz, turns);
        }
        return TransportPieceDef.OrientOffset(relativeCell, heading);
    }

    private static bool MatchesHeading(FactoryRule rule, Direction3D heading) =>
        rule.Headings is not { Count: > 0 } || rule.Headings.Contains(heading);

    private static bool MatchesGrid(FactoryRuleCondition condition, GameRuleset ruleset) => condition switch
    {
        FactoryRuleCondition.Always => true,
        FactoryRuleCondition.Grid2D => !ruleset.Is3D,
        FactoryRuleCondition.Grid3D => ruleset.Is3D,
        _ => false
    };

    private static IEnumerable<(string Id, TagSet? Tags)> ElementsAt(FactoryLayout layout, GridCoord3D cell)
    {
        foreach (string instanceId in layout.GetPlaceableIdsAt(cell))
        {
            var placeable = layout.Placeables[instanceId];
            yield return (SubjectId(placeable), SubjectTags(placeable));
        }
        if (layout.Space.FindAnchorAt(cell) is { } anchor)
            yield return (anchor.InstanceId, anchor.Tags);
        foreach (var platform in layout.Space.Platforms)
            if (platform.SupportsCell(cell))
                yield return (platform.Id, null);
    }

    private static bool Matches(string reference, string id, TagSet? tags = null)
    {
        if (reference == "*") return true;
        return TagSet.MatchesReference(id, tags ?? TagSet.Empty, reference);
    }
}
