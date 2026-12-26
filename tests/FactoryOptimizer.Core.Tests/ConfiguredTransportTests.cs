using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class ConfiguredTransportTests
{
    internal static PhysicsConfig DirectionalPriority => new(FactoryRules:
    [
        new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferLeftOutput,
            FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
        new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferRightOutput,
            FactoryRuleCondition.Always, [Direction3D.East, Direction3D.South])
    ]);

    [Fact]
    public void BoxNotationDefinesSixCellsAndAcceptsThePreviousCoordinateFormat()
    {
        var size = TransportShape.Parse("3 × 1 x 2");
        var individual = TransportShape.Parse("1,0,0;1,0,1;2,0,0;2,0,1;3,0,0;3,0,1");
        Assert.Equal(individual, size);
        Assert.Equal("3x1x2", TransportShape.Format(size));
        Assert.Throws<FormatException>(() => TransportShape.Parse("3x0x2"));
        Assert.Throws<FormatException>(() => TransportShape.Parse("1,0,0;2,0"));
    }

    [Fact]
    public void SelectedOrientationRotatesTheExitAndPermittedInputFaceTogether()
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 5)), new Grid2DRuleset());
        var from = Place(layout, "source", new GridCoord3D(1, 0, 4), PortDirection.Output, facing: Direction3D.North);
        var target = Place(layout, "target", new GridCoord3D(1, 0, 0), PortDirection.Input, facing: Direction3D.South);
        var net = new RouteNetRequest("net", "ore", FlowChannel.Solid, 1, from, target);
        var east = Belt(OutputDistribution.FirstCompatible);
        var north = new TransportPieceDef("north", "Esteira ao norte", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            east.ExitLocalOffset, east.SweptLocalCells, connections: east.Connections, allowedHeadings: [Direction3D.North]);
        var router = new PathFinder3DRouter();
        Assert.False(router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [east] }).CongestionResolved);
        var route = Assert.Single(router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [north] }).Routes);
        Assert.Equal(Direction3D.North, route.Cells[^1].OutgoingDirection);
        Assert.Equal(new GridCoord3D(1, 0, 1), route.Cells[^1].Cell);
    }

    [Fact]
    public void AConfiguredPieceAcceptsASideInputOutsideItsFootprint()
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(5, 1, 3)), new Grid2DRuleset());
        var from = Place(layout, "source", new GridCoord3D(2, 0, 2), PortDirection.Output, facing: Direction3D.North);
        var target = Place(layout, "target", new GridCoord3D(4, 0, 0), PortDirection.Input);
        var net = new RouteNetRequest("net", "ore", FlowChannel.Solid, 1, from, target);
        var backOnly = Belt(OutputDistribution.FirstCompatible);
        var sides = new TransportPieceDef("sides", "Esteira lateral", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            backOnly.ExitLocalOffset, backOnly.SweptLocalCells,
            connections: backOnly.Connections! with { InputFaces = Enum.GetValues<Direction3D>() },
            allowedHeadings: [Direction3D.East]);
        var router = new PathFinder3DRouter();
        Assert.False(router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [backOnly] }).CongestionResolved);
        var route = Assert.Single(router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [sides] }).Routes);
        Assert.Equal(new GridCoord3D(2, 0, 1), route.Cells[^1].PieceEntryCell);
        Assert.Equal(Direction3D.East, route.Cells[^1].OutgoingDirection);
    }

    [Theory]
    [InlineData(Direction3D.East)]
    [InlineData(Direction3D.North)]
    public void OnlyTheRegisteredCellAndFaceAcceptInputAfterRotation(Direction3D heading)
    {
        var shape = TransportShape.Parse("3x1x2");
        var entry = new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West);
        var exit = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        var piece = new TransportPieceDef("belt", "Esteira", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            exit.Cell, shape, connections: new TransportConnections([], [exit], InputPorts: [entry]),
            allowedHeadings: [heading]);
        var origin = new GridCoord3D(2, 0, 4);
        var expectedExit = new TransportPort(origin + TransportPieceDef.OrientOffset(exit.Cell, heading), heading);

        TransportRoute? RouteFrom(GridCoord3D localCell, Direction3D localFace)
        {
            var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(7, 1, 7)), new Grid2DRuleset());
            var face = TransportPieceDef.OrientFace(localFace, heading);
            var sourceCell = origin + TransportPieceDef.OrientOffset(localCell, heading);
            var source = Place(layout, "source", sourceCell.Step(face), PortDirection.Output, facing: face.Opposite());
            var target = Place(layout, "target", expectedExit.Cell.Step(heading), PortDirection.Input, facing: heading.Opposite());
            return new PathFinder3DRouter().RouteAll(layout, [new RouteNetRequest("net", "ore", FlowChannel.Solid, 1, source, target)],
                new RoutingOptions { TransportPieces = [piece] }).Routes.SingleOrDefault();
        }

        var correct = Assert.IsType<TransportRoute>(RouteFrom(entry.Cell, entry.Face));
        Assert.Equal(6, correct.Cells.Count);
        Assert.Equal(expectedExit, Assert.Single(correct.Cells.Select(piece.GetUsedOutput).OfType<TransportPort>()));
        Assert.Null(RouteFrom(new GridCoord3D(1, 0, 0), entry.Face));
        Assert.Null(RouteFrom(entry.Cell, Direction3D.South));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PriorityRequiresARegisteredInputOnTheAdjacentCell(bool acceptsPriority)
    {
        var layout = new FactoryLayout(new BoundingBox3D(new GridCoord3D(0, 0, -2), new GridCoord3D(6, 1, 4)), new Grid2DRuleset());
        var source = Place(layout, "source", GridCoord3D.Zero, PortDirection.Output);
        var fallback = Place(layout, "fallback", new GridCoord3D(4, 0, 1), PortDirection.Input);
        var neighborSource = Place(layout, "neighbor source", new GridCoord3D(4, 0, -2), PortDirection.Output, facing: Direction3D.South);
        var neighborTarget = Place(layout, "neighbor target", new GridCoord3D(5, 0, -1), PortDirection.Input);
        var exit = new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East);
        var neighbor = new TransportPieceDef("neighbor", "Peça vizinha", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            exit.Cell, TransportShape.Parse("1x1x2"), connections: new TransportConnections([Direction3D.North], [exit],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, acceptsPriority ? 1 : 0), Direction3D.West)]),
            allowedHeadings: [Direction3D.East]);
        var result = new PathFinder3DRouter().RouteAll(layout,
            [new RouteNetRequest("main", "ore", FlowChannel.Solid, 1, source, fallback),
             new RouteNetRequest("neighbor", "ore", FlowChannel.Solid, 8, neighborSource, neighborTarget)],
            new RoutingOptions { TransportPieces = [Belt(OutputDistribution.FirstCompatible), neighbor] });

        Assert.Contains(result.Routes, route => route.NetId == "neighbor");
        Assert.Equal(!acceptsPriority, result.CongestionResolved);
        if (!acceptsPriority)
            Assert.All(result.Routes.Single(route => route.NetId == "main").Cells, cell => Assert.Equal(1, cell.OutputIndex));
    }

    [Fact]
    public void AllExternalFacesCanExcludeTheTwoOutputsOfAThreeByOneByTwoBelt()
    {
        var belt = Belt(OutputDistribution.FirstCompatible);
        var connections = belt.Connections! with
        {
            InputFaces = [],
            AllExternalInputs = true
        };
        var entries = connections.ResolveInputs(belt.SweptLocalCells.ToHashSet());
        Assert.Equal(20, entries.Count);
        Assert.DoesNotContain(connections.Outputs[0], entries);
        Assert.DoesNotContain(connections.Outputs[1], entries);
        Assert.Contains(new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.South), entries);
        Assert.Contains(new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.Up), entries);
        Assert.DoesNotContain(new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.East), entries);
    }

    [Fact]
    public void ACompatiblePriorityOutputRemainsPreferredWhenItCannotAcceptThePlannedRate()
    {
        var (layout, source) = Prepare();
        var primary = Place(layout, "primary", new GridCoord3D(4, 0, 0), PortDirection.Input, rate: .5);
        var secondary = Place(layout, "secondary", new GridCoord3D(4, 0, 1), PortDirection.Input);
        var router = new PathFinder3DRouter();
        var piece = Belt(OutputDistribution.FirstCompatible);
        var options = new RoutingOptions { TransportPieces = [piece] };
        var toSecondary = new RouteNetRequest("secondary-route", "ore", FlowChannel.Solid, 1, source, secondary);
        Assert.False(router.RouteAll(layout, [toSecondary], options).CongestionResolved);

        var toPrimary = toSecondary with { NetId = "primary-route", TargetPort = primary, RequiredRatePerSecond = .5 };
        var preferred = Assert.Single(router.RouteAll(layout, [toPrimary], options).Routes);
        Assert.All(preferred.Cells, cell => Assert.Equal(0, cell.OutputIndex));

        layout.RemovePlaceable("primary");
        var fallback = router.RouteAll(layout, [toSecondary], options);
        Assert.True(fallback.CongestionResolved);
        Assert.All(Assert.Single(fallback.Routes).Cells, cell => Assert.Equal(1, cell.OutputIndex));
    }

    [Theory]
    [InlineData(Direction3D.East, 0)]
    [InlineData(Direction3D.South, 0)]
    [InlineData(Direction3D.North, 1)]
    [InlineData(Direction3D.West, 1)]
    public void AbsoluteHeadingChangesWhichConnectedBeltExitHasPriority(Direction3D heading, int preferredIndex)
    {
        var physics = new PhysicsConfig(FactoryRules:
            [new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.ReverseOutputPriority,
                FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West])]);
        CheckBeltRouting(heading, preferredIndex, physics);
    }

    [Theory]
    [InlineData(Direction3D.South, Direction3D.West)]
    [InlineData(Direction3D.North, Direction3D.West)]
    [InlineData(Direction3D.East, Direction3D.South)]
    [InlineData(Direction3D.West, Direction3D.South)]
    public void RotatedBeltPrefersTheCorrectMapSideEvenAtCapacity(Direction3D heading, Direction3D side)
    {
        var (layout, _) = Prepare(DirectionalPriority);
        var belt = Belt(OutputDistribution.FirstCompatible);
        var (origin, cells) = FactorySession.ComputeAnchoredTransportCells(belt, GridCoord3D.Zero, heading);
        var manual = FactorySession.BuildManualTransportRoute("manual-transport:belt#1", "ore", belt, origin, heading, cells, layout);
        var exits = belt.Connections!.Outputs.Select(p => origin + TransportPieceDef.OrientOffset(p.Cell, heading)).ToArray();
        int preferred = exits[0].Step(side) == exits[1] ? 1 : 0;
        Assert.Equal(exits[1 - preferred].Step(side), exits[preferred]);
        Assert.Equal(exits[preferred].Step(heading), manual.TargetPort.WorldCell);
        CheckBeltRouting(heading, preferred, DirectionalPriority);
    }

    private static void CheckBeltRouting(Direction3D heading, int preferredIndex, PhysicsConfig physics)
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 10)), new Grid2DRuleset(), physics);
        var localInput = new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West);
        var basePiece = Belt(OutputDistribution.FirstCompatible, [localInput]);
        var piece = new TransportPieceDef(basePiece.Id, basePiece.DisplayName, basePiece.Channel, basePiece.SegmentKind,
            basePiece.ExitLocalOffset, basePiece.SweptLocalCells, connections: basePiece.Connections, allowedHeadings: [heading]);
        var origin = new GridCoord3D(5, 0, 5);
        GridCoord3D At(TransportPort port) => origin + TransportPieceDef.OrientOffset(port.Cell, heading);
        var source = Place(layout, "container", At(localInput).Step(heading.Opposite()), PortDirection.Output, facing: heading);
        var outputs = piece.Connections!.Outputs.Select((port, index) => Place(layout, $"receiver-{index}", At(port).Step(heading),
            PortDirection.Input, rate: index == preferredIndex ? 0.5 : 10, facing: heading.Opposite())).ToArray();
        var router = new PathFinder3DRouter();
        var options = new RoutingOptions { TransportPieces = [piece] };
        var preferred = new RouteNetRequest("preferred", "ore", FlowChannel.Solid, 0.5, source, outputs[preferredIndex]);
        var result = router.RouteAll(layout, [preferred], options);
        Assert.True(result.CongestionResolved);
        Assert.All(Assert.Single(result.Routes).Cells, cell => Assert.Equal(preferredIndex, cell.OutputIndex));
        var tryingToSpill = preferred with { TargetPort = outputs[1 - preferredIndex], RequiredRatePerSecond = 1 };
        Assert.False(router.RouteAll(layout, [tryingToSpill], options).CongestionResolved);
        layout.RemovePlaceable($"receiver-{preferredIndex}");
        var fallback = router.RouteAll(layout, [tryingToSpill], options);
        Assert.True(fallback.CongestionResolved);
        Assert.All(Assert.Single(fallback.Routes).Cells, cell => Assert.Equal(1 - preferredIndex, cell.OutputIndex));
    }

    [Fact]
    public void SavedSecondaryRouteStopsDeliveringWhenPreferredReceiverAppears()
    {
        var (layout, source) = Prepare(DirectionalPriority);
        var secondary = Place(layout, "secondary", new GridCoord3D(4, 0, 0), PortDirection.Input);
        var belt = Belt(OutputDistribution.FirstCompatible);
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterTransportPiece(belt);
        var route = new RouteNetRequest("old-line", "ore", FlowChannel.Solid, 1, source, secondary);
        var result = new PathFinder3DRouter().RouteAll(layout, [route], new RoutingOptions { TransportPieces = [belt] });
        layout.SetRoute(Assert.Single(result.Routes));
        Assert.True(Assert.Single(TransportTimeline.Run(layout, catalog).Deliveries).Units > 0);

        Place(layout, "priority", new GridCoord3D(4, 0, 1), PortDirection.Input, rate: .5);
        var report = LayoutValidationPipeline.CreateDefault().Validate(layout, [belt], catalog);
        var exit = new GridCoord3D(3, 0, 1);
        Assert.Contains(report.Errors, e => e.Code == "TRANSPORT_OUTPUT_PRIORITY" && e.EntityId == route.NetId && e.Location == exit);
        var arrows = layout.Routes[route.NetId].Cells.Select(cell => belt.GetUsedOutput(report.ResolveExit(route.NetId, cell)));
        Assert.Equal(exit, Assert.Single(arrows.OfType<TransportPort>()).Cell);
        Assert.All(layout.Routes[route.NetId].Cells, cell => Assert.Equal(0, cell.OutputIndex));
        Assert.Equal(0, Assert.Single(TransportTimeline.Run(layout, catalog).Deliveries).Units);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void CornerCanRejoinTheSameLineOneBeltLaterWithoutMovingPieces(bool directional, int delivered)
    {
        var physics = (directional ? DirectionalPriority : new PhysicsConfig()) with { BeltSpeedCellsPerSecond = 1 };
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(5, 1, 3)), new Grid2DRuleset(), physics);
        var source = Place(layout, "source", GridCoord3D.Zero, PortDirection.Output);
        var target = Place(layout, "receiver", new GridCoord3D(4, 0, 2), PortDirection.Input, facing: Direction3D.North);
        var wide = Belt(OutputDistribution.FirstCompatible);
        var corner = new TransportPieceDef("corner", "Curva", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), TransportShape.Parse("1x1x1"), connections: new TransportConnections([],
                [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East)], AllExternalInputs: true));
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterTransportPiece(wide);
        catalog.RegisterTransportPiece(corner);
        var cells = wide.ProjectSweptCells(GridCoord3D.Zero, Direction3D.East).Select(c =>
            new TransportCell(c, Direction3D.East, Direction3D.East, FlowChannel.Solid, wide.SegmentKind, wide.Id,
                PieceOrigin: GridCoord3D.Zero, PieceHeading: Direction3D.East, OutputIndex: 0)).ToList();
        for (int z = 0; z <= 1; z++)
            cells.Add(new TransportCell(new GridCoord3D(4, 0, z), z == 0 ? Direction3D.East : Direction3D.South,
                Direction3D.South, FlowChannel.Solid, corner.SegmentKind, corner.Id, PieceOrigin: new GridCoord3D(4, 0, z - 1),
                PieceHeading: Direction3D.South, OutputIndex: 0));
        layout.SetRoute(new TransportRoute("line", "ore", FlowChannel.Solid, 1, source, target, cells, 0));
        // Primeiro item em t=1. A curva passa por uma ou duas células após a peça de seis células.
        Assert.Equal(delivered, Assert.Single(TransportTimeline.Run(layout, catalog, seconds: 8.5).Deliveries).Units);
        Assert.Equal(8, layout.Routes["line"].Cells.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundRobinAssignsEqualRatesToBothConnectedOutputsOfOnePhysicalPiece(bool withSideRules)
    {
        var (layout, source) = Prepare(withSideRules ? DirectionalPriority : null);
        var first = Place(layout, "first", new GridCoord3D(4, 0, 0), PortDirection.Input);
        var second = Place(layout, "second", new GridCoord3D(4, 0, 1), PortDirection.Input);
        var piece = Belt(OutputDistribution.RoundRobin);
        Assert.Equal(new[] { 0, 1 }, TransportTopology.OrderTransportOutputs(layout, piece, Direction3D.East));
        var opts = new RoutingOptions { TransportPieces = [piece] };
        var nets = new[]
        {
            new RouteNetRequest("first", "ore", FlowChannel.Solid, 1, source, first),
            new RouteNetRequest("second", "ore", FlowChannel.Solid, 1, source, second)
        };
        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, nets, opts);
        Assert.True(result.CongestionResolved);
        foreach (var route in result.Routes) layout.SetRoute(route);
        Assert.Equal(1, TransportRoute.CountRegisteredObjects(result.Routes.SelectMany(route => route.Cells)));

        Assert.False(router.RouteAll(layout, [nets[0]], opts).CongestionResolved);
    }

    [Fact]
    public void ArbitraryCatalogIdsCanTriggerTransferAndPlacementRules()
    {
        var piece = Belt(OutputDistribution.FirstCompatible);
        var rules = new[]
        {
            new FactoryRule(piece.Id, new GridCoord3D(0, 0, 1), "signal post", true, FactoryRuleEffect.BlockTransfer),
            new FactoryRule("source", new GridCoord3D(0, 0, 1), "signal post", true, FactoryRuleEffect.ForbidPlacement)
        };
        var (layout, source) = Prepare(new PhysicsConfig(FactoryRules: rules));
        var target = Place(layout, "target", new GridCoord3D(4, 0, 0), PortDirection.Input);
        var nets = new[] { new RouteNetRequest("flow", "ore", FlowChannel.Solid, 1, source, target) };
        var router = new PathFinder3DRouter();
        var opts = new RoutingOptions { TransportPieces = [piece] };
        var open = router.RouteAll(layout, nets, opts);
        Assert.True(open.CongestionResolved);
        layout.SetRoute(Assert.Single(open.Routes));
        layout.AddPlaceable(new MachineInstance("post", new MachineDef("signal post", GridCoord3D.One), new GridCoord3D(0, 0, 1)));
        layout.Physics = layout.Physics with { FactoryRules = [rules[0] with { Headings = [Direction3D.West] }] };
        Assert.True(router.RouteAll(layout, nets, opts).CongestionResolved);
        layout.Physics = layout.Physics with { FactoryRules = rules };
        Assert.False(router.RouteAll(layout, nets, opts).CongestionResolved);
        var issues = LayoutValidationPipeline.CreateDefault().Validate(layout).Errors;
        Assert.Contains(issues, issue => issue.Code == "FACTORY_PLACEMENT_RULE");
        Assert.Contains(issues, issue => issue.Code == "FACTORY_TRANSFER_RULE");
    }

    [Fact]
    public void JsonPreservesDirectionsOrderedOutputsAndRules()
    {
        var catalog = new FactoryCatalog();
        var piece = Belt(OutputDistribution.RoundRobin, [new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)]);
        catalog.RegisterTransportPiece(piece);
        var (layout, _) = Prepare(new PhysicsConfig(FactoryRules:
            [new FactoryRule(piece.Id, new GridCoord3D(0, 1, -1), "*", false, FactoryRuleEffect.ForbidPlacement)]));
        var repository = new JsonProjectRepository();
        var reopened = repository.Deserialize(repository.Serialize(
            new ProjectDocument("Genérico", catalog, layout.Ruleset, layout.Space, layout, layout.Physics)));
        var restored = reopened.Catalog.TransportPieces[piece.Id];
        Assert.Equal(piece.AllowedHeadings, restored.AllowedHeadings);
        Assert.Equal(piece.Connections!.Outputs, restored.Connections!.Outputs);
        Assert.Equal(piece.Connections.InputPorts, restored.Connections.InputPorts);
        Assert.Equal(piece.Connections.Distribution, restored.Connections.Distribution);
        Assert.Equal(layout.Physics.FactoryRules, reopened.Physics.FactoryRules);
    }

    [Fact]
    public void ProductionRuleCanDisableARecipeOnlyOnOneGridType()
    {
        var preset = BuiltinPresets.Create2DGearFactory();
        var pipeline = new FactoryOptimizationPipeline();
        var request = new ProductionRequest(new Dictionary<string, double> { ["gear"] = 2 });
        var baseline = pipeline.Optimize(preset.Catalog, request, preset.DefaultBuildArea, preset.DefaultRuleset);
        var usedGearRecipe = baseline.Production.Allocations.First(allocation => allocation.OutputRates.ContainsKey("gear")).RecipeId;
        var physics = new PhysicsConfig(FactoryRules:
            [new FactoryRule(usedGearRecipe, GridCoord3D.Zero, "", true, FactoryRuleEffect.DisableRecipe, FactoryRuleCondition.Grid2D)]);
        var constrained = pipeline.Optimize(preset.Catalog, request, preset.DefaultBuildArea, preset.DefaultRuleset, physicsConfig: physics);
        Assert.True(constrained.Production.IsMathematicallyOptimal);
        Assert.DoesNotContain(constrained.Production.Allocations, allocation => allocation.RecipeId == usedGearRecipe);
        var filter = FactoryRuleEvaluator.RecipeFilter(preset.Catalog, TagFilter.AllowAll, new Voxel3DRuleset(), physics);
        Assert.True(filter.Allows(usedGearRecipe, TagSet.Empty));
    }

    private static TransportPieceDef Belt(OutputDistribution policy, IReadOnlyList<TransportPort>? inputs = null)
    {
        var first = new GridCoord3D(3, 0, 0);
        return new TransportPieceDef("example belt", "Esteira de exemplo", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            first, TransportShape.Parse("3x1x2"), connections: new TransportConnections(inputs is null ? [Direction3D.West] : [],
                [new TransportPort(first, Direction3D.East), new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East)], policy, inputs),
            allowedHeadings: [Direction3D.East]);
    }

    private static (FactoryLayout Layout, WorldPort Source) Prepare(PhysicsConfig? physics = null)
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(5, 1, 2)), new Grid2DRuleset(), physics);
        return (layout, Place(layout, "source", GridCoord3D.Zero, PortDirection.Output));
    }

    private static WorldPort Place(FactoryLayout layout, string id, GridCoord3D cell, PortDirection direction, double rate = 10, Direction3D? facing = null)
    {
        var face = facing ?? (direction == PortDirection.Output ? Direction3D.East : Direction3D.West);
        var definition = new MachineDef(id, GridCoord3D.One,
            ports: [new PortDef("port", GridCoord3D.Zero, face, direction, maxRatePerSecond: rate)]);
        var instance = new MachineInstance(id, definition, cell);
        layout.AddPlaceable(instance);
        return instance.GetExternalPorts().Single();
    }
}
