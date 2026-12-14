using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Solvers.Placement;

public interface IPlacementSolver
{
    PlacementResult Place(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BoundingBox3D buildArea,
        GameRuleset ruleset,
        PlacementOptions? options = null);

    PlacementResult Place(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions? options = null) =>
        Place(catalog, plan, buildSpace.OverallBounds, ruleset, options);
}