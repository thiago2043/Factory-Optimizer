using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Tests;

public class RegisteredTransportTests
{
    [Fact]
    public void EmptyWrongChannelAndInsufficientCapacityCannotSupplyMissingTransport()
    {
        var (layout, net) = StraightConnection(6);
        var router = new PathFinder3DRouter();
        var wrongChannel = TransportPieceDef.CreateStraightBelt("pipe", "Tubo", FlowChannel.Fluid, 1);
        var lowCapacity = TestTransportPieces.Belt(2);
        foreach (var pieces in new[] { Array.Empty<TransportPieceDef>(), new[] { wrongChannel }, new[] { lowCapacity } })
        {
            var result = router.RouteAll(layout, new[] { net }, new RoutingOptions { TransportPieces = pieces });
            Assert.Empty(result.Routes);
            Assert.Equal(new[] { net.NetId }, result.FailedNetIds);
        }
    }

    [Fact]
    public void FirstAndOnlyMultiCellPieceKeepsItsRegisteredGeometryAndObjectCount()
    {
        var (layout, net) = StraightConnection(4);
        var piece = TransportPieceDef.CreateStraightBelt("three-cells", "Esteira longa", FlowChannel.Solid, 3, objectCount: 2);
        var options = new RoutingOptions { TransportPieces = new[] { piece } };
        var result = new PathFinder3DRouter().RouteAll(layout, new[] { net }, options);
        var route = Assert.Single(result.Routes);
        Assert.True(result.CongestionResolved);
        Assert.Equal(3, route.Cells.Count);
        Assert.All(route.Cells, cell => Assert.Equal(piece.Id, cell.PieceId));
        Assert.Equal(2, route.PlacedObjectCount);
        layout.SetRoute(route);
        Assert.Equal(4, layout.ComputeTotalPlacedObjects());
    }

    [Fact]
    public void SolidRateCapDoesNotLimitAFluidChannel()
    {
        var (layout, net) = StraightConnection(4, FlowChannel.Fluid);
        var pipe = TransportPieceDef.CreateStraightBelt("pipe", "Tubo", FlowChannel.Fluid, 1, 8.0);
        var options = new RoutingOptions { TransportPieces = new[] { pipe }, MaxChannelRatePerCell = 1 };
        Assert.True(new PathFinder3DRouter().RouteAll(layout, new[] { net }, options).CongestionResolved);
    }

    [Fact]
    public void StraightPiecesCannotTurnUnlessTheCatalogProvidesACorner()
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(6, 1, 6)), new Grid2DRuleset());
        var source = PlacePort(layout, "source", new GridCoord3D(0, 0, 2), Direction3D.East, PortDirection.Output);
        var sink = PlacePort(layout, "sink", new GridCoord3D(2, 0, 4), Direction3D.North, PortDirection.Input);
        var nets = new[] { new RouteNetRequest("net", "item", FlowChannel.Solid, 1, source, sink) };
        var straight = TestTransportPieces.Belt(allowsTurns: false);
        var options = new RoutingOptions { TransportPieces = new[] { straight } };
        var router = new PathFinder3DRouter();
        Assert.False(router.RouteAll(layout, nets, options).CongestionResolved);

        var forward = new GridCoord3D(1, 0, 0);
        var corner = new TransportPieceDef("corner", "Curva", FlowChannel.Solid, TransportSegmentKind.Turn, forward, new[] { forward });
        var result = router.RouteAll(layout, nets, options with { TransportPieces = new[] { straight, corner } });
        Assert.True(result.CongestionResolved);
        Assert.Contains(Assert.Single(result.Routes).Cells, cell => cell.PieceId == corner.Id && cell.Kind == TransportSegmentKind.Turn);
    }

    [Fact]
    public void ABranchRequiresItsOwnRegisteredAndSizedSplitter()
    {
        var (layout, first) = StraightConnection(7);
        var sink = PlacePort(layout, "branch", new GridCoord3D(6, 0, 4), Direction3D.West, PortDirection.Input);
        var nets = new[] { first, first with { NetId = "branch-net", TargetPort = sink } };
        var router = new PathFinder3DRouter();
        var belt = TestTransportPieces.Belt();
        var options = new RoutingOptions { TransportPieces = new[] { belt }, MaxNegotiationIterations = 5 };
        Assert.False(router.RouteAll(layout, nets, options).CongestionResolved);

        var undersized = TransportPieceDef.CreateJunctionPiece("small", "Divisor pequeno", FlowChannel.Solid, isMerger: false, maxRatePerSecond: 5);
        Assert.False(router.RouteAll(layout, nets, options with { TransportPieces = new[] { belt, undersized } }).CongestionResolved);

        var distantExit = new GridCoord3D(2, 0, 0);
        var incompatibleShape = new TransportPieceDef("offset-junction", "Junção deslocada", FlowChannel.Solid,
            TransportSegmentKind.SplitterOrMerger, distantExit, new[] { distantExit }, isSplitter: true);
        Assert.False(router.RouteAll(layout, nets, options with { TransportPieces = new[] { belt, incompatibleShape } }).CongestionResolved);

        var splitter = TransportPieceDef.CreateJunctionPiece("large", "Divisor suficiente", FlowChannel.Solid, isMerger: false, maxRatePerSecond: 12);
        var result = router.RouteAll(layout, nets, options with { TransportPieces = new[] { belt, splitter } });
        Assert.True(result.CongestionResolved);
        var junction = Assert.Single(result.JunctionCells);
        foreach (var route in result.Routes)
        {
            Assert.Contains(route.Cells, cell => cell.Cell == junction && cell.PieceId == splitter.Id);
            layout.SetRoute(route);
        }
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(belt);
        catalog.RegisterTransportPiece(splitter);
        var bom = TransportBillOfMaterials.Compute(layout, catalog);
        Assert.Equal(1, Assert.Single(bom.Pieces.Where(p => p.PieceId == splitter.Id)).Quantity);
    }

    [Fact]
    public void GeometryAndBeltRateEditsKeepCustomTransportAndCalibratedPhysics()
    {
        var session = new FactorySession();
        session.CreateNewProject("Personalizado");
        var custom = TestTransportPieces.Belt(7.25);
        session.UpsertTransportPiece(custom);
        session.ConfigurePhysics(session.Physics with { MaxBallisticDropCells = 21, BallisticLaunchSpeed = 0.08 },
            new Voxel3DRuleset("Calibrado", 8, supportsFreefall: true, requireGroundOrSupport: true, gravity: 4.25));

        session.ConfigureBeltRate(12.75);
        session.ResizePrimaryPlot(2, 1, 3);

        Assert.Same(custom, Assert.Single(session.Catalog.TransportPieces.Values));
        var rules = Assert.IsType<Voxel3DRuleset>(session.Ruleset);
        Assert.True(rules.SupportsFreefall);
        Assert.True(rules.RequireGroundOrSupport);
        Assert.Equal(4.25, rules.Gravity);
        Assert.Equal(new GridCoord3D(2, 1, 3), session.BuildArea.Size);

        var repository = new JsonProjectRepository();
        var reopened = repository.Deserialize(repository.Serialize(new ProjectDocument(
            session.ActiveProfileName, session.Catalog, session.Ruleset, session.BuildSpace, session.ActiveLayout, session.Physics)));
        Assert.False(reopened.Physics.AllowDirectCoupling);
        Assert.Equal(21, reopened.Physics.MaxBallisticDropCells);
        Assert.Equal(0.08, reopened.Physics.BallisticLaunchSpeed);
        Assert.True(reopened.Catalog.TransportPieces[custom.Id].AllowsTurns);
    }

    [Fact]
    public void UnpairedTransportDoesNotReplaceTheCurrentLayout()
    {
        var session = new FactorySession();
        var demo = BuiltinPresets.Create2DGearFactory();
        session.LoadPreset(demo);
        var valid = session.ComputeOptimizationSnapshot(demo.DefaultTargetItemId, demo.DefaultTargetRate, ProductionObjective.MinimizeMachines());
        Assert.True(valid.IsFullyValid);
        session.ApplyOptimizationReport(valid);
        var previousLayout = session.ActiveLayout;

        var failed = new FullOptimizationReport(valid.Production, valid.Placement, valid.Routing, valid.Validation,
            new[] { "Porta incompatível" });
        session.ApplyOptimizationReport(failed);
        Assert.False(failed.IsFullyValid);
        Assert.Same(previousLayout, session.ActiveLayout);
        Assert.Same(failed, session.LastReport);
        Assert.True(session.HasUnsavedChanges);
    }

    private static (FactoryLayout Layout, RouteNetRequest Net) StraightConnection(int distance, FlowChannel channel = FlowChannel.Solid)
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 7)), new Grid2DRuleset());
        var source = PlacePort(layout, "source", new GridCoord3D(0, 0, 2), Direction3D.East, PortDirection.Output, channel);
        var sink = PlacePort(layout, "sink", new GridCoord3D(distance, 0, 2), Direction3D.West, PortDirection.Input, channel);
        return (layout, new RouteNetRequest("net", "item", channel, 6, source, sink));
    }

    private static WorldPort PlacePort(FactoryLayout layout, string name, GridCoord3D origin, Direction3D face,
        PortDirection direction, FlowChannel channel = FlowChannel.Solid)
    {
        var definition = new MachineDef(name, GridCoord3D.One, ports: new[] { new PortDef("port", GridCoord3D.Zero, face, direction, channel) });
        var instance = new MachineInstance(name, definition, origin);
        layout.AddPlaceable(instance);
        return instance.GetExternalPorts().Single();
    }
}
