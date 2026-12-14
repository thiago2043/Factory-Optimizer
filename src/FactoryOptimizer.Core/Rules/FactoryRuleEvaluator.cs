using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Rules;

public static class FactoryRuleEvaluator
{
    public static FactoryRule? FindViolation(
        FactoryLayout layout, FactoryRuleEffect effect, string subjectId, GridCoord3D origin,
        Direction3D heading, Func<GridCoord3D, IEnumerable<string>>? transportAt = null, bool evaluatingCandidate = false,
        TagSet? subjectTags = null, GridCoord3D? subjectUnrotatedSize = null)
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
                    .Any(id => Matches(rule.NeighborId, id));
            if (neighborPresent == rule.WhenPresent)
                return rule;
        }
        return null;
    }

    public static bool ReversesOutputPriority(FactoryLayout? layout, string subjectId, Direction3D heading, TagSet? subjectTags = null) =>
        layout?.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.ReverseOutputPriority &&
            Matches(rule.SubjectId, subjectId, subjectTags) && MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset)) == true;

    public static bool RequiresAdjacentInput(FactoryLayout? layout, string subjectId, Direction3D heading, TagSet? subjectTags = null) =>
        layout?.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.RequireAdjacentInput &&
            Matches(rule.SubjectId, subjectId, subjectTags) && MatchesHeading(rule, heading) && MatchesGrid(rule.Condition, layout.Ruleset)) == true;

    public static bool RequiresAdjacentInput(FactoryLayout? layout, IPlaceable element)
    {
        if (layout is null) return false;
        var tags = element is MachineInstance mi ? mi.Definition.Tags : null;
        var heading = Direction3D.East.RotateClockwiseY(element.RotationQuarterTurns);
        return RequiresAdjacentInput(layout, SubjectId(element), heading, tags);
    }

    public static bool SourceRequiresAdjacentInput(FactoryLayout? layout, WorldPort source)
    {
        if (layout?.Physics.FactoryRules is not { Count: > 0 }) return false;
        if (!layout.Physics.FactoryRules.Any(r => r.Effect == FactoryRuleEffect.RequireAdjacentInput)) return false;

        foreach (var id in layout.GetPlaceableIdsAt(source.WorldCell))
        {
            var element = layout.Placeables[id];
            if (element.GetExternalPorts().Any(p => p.Key == source.Key) && RequiresAdjacentInput(layout, element))
                return true;
        }

        if (layout.Space.FindAnchorAt(source.WorldCell) is { } anchor &&
            anchor.GetExternalPorts().Any(p => p.Key == source.Key) && RequiresAdjacentInput(layout, anchor))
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
            yield return (SubjectId(placeable), placeable is MachineInstance mi ? mi.Definition.Tags : null);
        }
        if (layout.Space.FindAnchorAt(cell) is { } anchor)
            yield return (anchor.InstanceId, null);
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