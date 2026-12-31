using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Rules;

public enum FactoryRuleEffect
{
    BlockTransfer, ForbidPlacement, DisableRecipe, ReverseOutputPriority, RequireAdjacentInput,
    PreferLeftOutput, PreferRightOutput, RequireBeltInput, SetDropSightHeight, RequireStraightSidePickup,
    IgnoreGlobalOutputPriority
}
public enum FactoryRuleCondition { RelativeElement, Always, Grid2D, Grid3D }

/// <summary>Combina alvo, condição e efeito. A referência "*" abrange todos os elementos e "@tag" seleciona por tag.</summary>
public sealed record FactoryRule(
    string SubjectId, GridCoord3D RelativeCell, string NeighborId, bool WhenPresent, FactoryRuleEffect Effect,
    FactoryRuleCondition Condition = FactoryRuleCondition.RelativeElement, IReadOnlyList<Direction3D>? Headings = null,
    int? DropSightHeight = null);
