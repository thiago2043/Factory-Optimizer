using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Optimization;

public sealed class FullOptimizationReport
{
    public ProductionPlan Production { get; }
    public PlacementResult? Placement { get; }
    public RoutingResult? Routing { get; }
    public LayoutValidationReport? Validation { get; }
    public IReadOnlyList<string> UnpairedFlowNotes { get; }
    internal IReadOnlyDictionary<string, double>? AttemptedTargets { get; init; }

    public FactoryLayout? Layout => Placement?.Layout;

    public bool IsFullyValid =>
        Production.IsMathematicallyOptimal
        && Placement is { AllPlaced: true }
        && Routing is { CongestionResolved: true }
        && Validation is { IsValid: true }
        && UnpairedFlowNotes.Count == 0;

    public FullOptimizationReport(
        ProductionPlan production,
        PlacementResult? placement = null,
        RoutingResult? routing = null,
        LayoutValidationReport? validation = null,
        IReadOnlyList<string>? unpairedFlowNotes = null)
    {
        Production = production;
        Placement = placement;
        Routing = routing;
        Validation = validation;
        UnpairedFlowNotes = unpairedFlowNotes ?? Array.Empty<string>();
    }
}

public sealed class FactoryOptimizationPipeline
{
    private readonly IProductionSolver _productionSolver;
    private readonly IPlacementSolver _placementSolver;
    private readonly IRoutingSolver _routingSolver;
    private readonly LayoutValidationPipeline _validationPipeline;

    public FactoryOptimizationPipeline(
        IProductionSolver? productionSolver = null,
        IPlacementSolver? placementSolver = null,
        IRoutingSolver? routingSolver = null,
        LayoutValidationPipeline? validationPipeline = null)
    {
        _productionSolver = productionSolver ?? new SimplexProductionSolver();
        _placementSolver = placementSolver ?? new TopologicalPackingPlacer();
        _routingSolver = routingSolver ?? new PathFinder3DRouter();
        _validationPipeline = validationPipeline ?? LayoutValidationPipeline.CreateDefault();
    }

    internal ProductionPlan SolveProduction(FactoryCatalog catalog, ProductionRequest request) =>
        _productionSolver.Solve(catalog, request);

    public FullOptimizationReport Optimize(
        FactoryCatalog catalog,
        ProductionRequest productionRequest,
        BoundingBox3D buildArea,
        GameRuleset ruleset,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null,
        PhysicsConfig? physicsConfig = null) =>
        Optimize(catalog, productionRequest, BuildSpace.FromBox(buildArea), ruleset, placementOptions, routingOptions, physicsConfig);

    public FullOptimizationReport Optimize(
        FactoryCatalog catalog,
        ProductionRequest productionRequest,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null,
        PhysicsConfig? physicsConfig = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(productionRequest);
        ArgumentNullException.ThrowIfNull(buildSpace);
        ArgumentNullException.ThrowIfNull(ruleset);

        var recipeFilter = FactoryRuleEvaluator.RecipeFilter(catalog, productionRequest.RecipeFilter, ruleset, physicsConfig);
        var productionPlan = SolveProduction(catalog, productionRequest with { RecipeFilter = recipeFilter });
        if (!productionPlan.IsMathematicallyOptimal)
            return new FullOptimizationReport(productionPlan) { AttemptedTargets = productionRequest.TargetRates };

        // Remove temporariamente âncoras auto-posicionáveis para não ocuparem espaço obsoleto durante o empacotamento
        var machinePlacementSpace = buildSpace.HasAutoPlacedAnchors
            ? buildSpace.WithoutAutoPlacedAnchors()
            : buildSpace;

        var effectivePhysics = physicsConfig ?? (routingOptions is null
            ? PhysicsConfig.Default
            : new PhysicsConfig(
                EnableBallisticArcs: routingOptions.EnableBallisticArcs,
                BallisticLaunchSpeed: routingOptions.BallisticLaunchSpeed,
                BallisticLaunchAngleDegrees: routingOptions.BallisticLaunchAngleDegrees,
                BallisticArcCostMultiplier: routingOptions.BallisticArcCostMultiplier,
                MaxBallisticDropCells: routingOptions.MaxBallisticDropCells,
                MaxBeltRatePerSecond: routingOptions.MaxChannelRatePerCell,
                BeltSpeedCellsPerSecond: routingOptions.BeltSpeedCellsPerSecond,
                AllowMixedItemsOnLine: routingOptions.AllowMixedItemsOnLine,
                AllowBackboardFreefall: routingOptions.AllowBackboardFreefall,
                AllowDirectCoupling: routingOptions.AllowDirectCoupling,
                ObjectCapPenaltyWeight: routingOptions.ObjectCapPenaltyWeight,
                InTransitItemPenaltyWeight: routingOptions.InTransitItemPenaltyWeight));

        var placementRules = (placementOptions ?? new PlacementOptions()) with
        {
            AllowDirectCoupling = routingOptions?.AllowDirectCoupling ?? effectivePhysics.AllowDirectCoupling,
            Physics = effectivePhysics
        };
        var placementResult = _placementSolver.Place(catalog, productionPlan, machinePlacementSpace, ruleset, placementRules);
        placementResult.Layout.Physics = effectivePhysics;

        // Otimiza posição, rotação e (se variável) tamanho de SellZones / InputSources automáticas
        var finalSpace = buildSpace.HasAutoPlacedAnchors
            ? AnchorAutoPlacer.PlaceAutoAnchors(
                catalog, productionPlan, placementResult.Layout, buildSpace,
                placementResult.InstancesByRecipe, routingOptions)
            : buildSpace;

        placementResult.Layout.UpdateSpace(finalSpace);

        var options = routingOptions ?? RoutingOptions.FromPhysics(placementResult.Layout.Physics);
        options = options with
        {
            TransportPieces = options.TransportPieces ?? catalog.TransportPieces.Values.ToList(),
            ChannelCatalog = options.ChannelCatalog ?? catalog.Channels
        };
        var (routingResult, unpairedNotes) = FlowPortMatcher.RouteProduction(
            catalog, productionPlan, placementResult.InstancesByRecipe, placementResult.Layout, options, _routingSolver);

        if ((!routingResult.CongestionResolved || routingResult.FailedNetIds.Count > 0)
            && buildSpace.HasAutoPlacedAnchors
            && buildSpace.FixedAnchors.Any(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
        {
            int currentAutoSells = finalSpace.FixedAnchors.Count(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone);
            if (currentAutoSells < 8)
            {
                var retrySpace = AnchorAutoPlacer.PlaceAutoAnchors(
                    catalog, productionPlan, placementResult.Layout, buildSpace,
                    placementResult.InstancesByRecipe, options, minSellZoneCount: currentAutoSells + 1);
                int retryAutoSells = retrySpace.FixedAnchors.Count(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone);
                if (retryAutoSells > currentAutoSells)
                {
                    placementResult.Layout.UpdateSpace(retrySpace);
                    var (retryRouting, retryNotes) = FlowPortMatcher.RouteProduction(
                        catalog, productionPlan, placementResult.InstancesByRecipe, placementResult.Layout, options, _routingSolver);
                    bool retryBetter =
                        (retryRouting.CongestionResolved && retryRouting.FailedNetIds.Count == 0)
                        || (retryRouting.FailedNetIds.Count < routingResult.FailedNetIds.Count)
                        || (retryRouting.FailedNetIds.Count == routingResult.FailedNetIds.Count && retryRouting.RemainingConflicts < routingResult.RemainingConflicts);
                    if (retryBetter)
                    {
                        finalSpace = retrySpace;
                        routingResult = retryRouting;
                        unpairedNotes = retryNotes;
                    }
                    else
                    {
                        placementResult.Layout.UpdateSpace(finalSpace);
                    }
                }
            }
        }

        if (placementResult.AllPlaced && (unpairedNotes.Count > 0 || !routingResult.CongestionResolved || routingResult.FailedNetIds.Count > 0))
        {
            var repaired = PlacementConflictRepairer.TryRepair(
                catalog, productionPlan, buildSpace, finalSpace, placementResult, routingResult, unpairedNotes,
                options, _routingSolver, _validationPipeline,
                includeSurplus: true, abortOnUnpairedNotes: false);
            if (repaired.Improved)
            {
                placementResult = repaired.Placement;
                routingResult = repaired.Routing;
                unpairedNotes = repaired.Notes;
                finalSpace = repaired.FinalSpace;
            }
        }

        foreach (var route in routingResult.Routes)
            placementResult.Layout.SetRoute(route);

        var validationReport = _validationPipeline.Validate(placementResult.Layout, options.TransportPieces, catalog);

        return new FullOptimizationReport(
            productionPlan,
            placementResult,
            routingResult,
            validationReport,
            unpairedNotes);
    }
}
