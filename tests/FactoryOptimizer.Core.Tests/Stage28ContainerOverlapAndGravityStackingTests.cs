using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage28ContainerOverlapAndGravityStackingTests
{
    private static TransportPieceDef CreateContainer(string id, int stackSize, int bufferCapacity, int takeUnits)
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= 2; x++)
        for (int y = 0; y <= 1; y++)
        for (int z = 0; z <= 1; z++)
            cells.Add(new GridCoord3D(x, y, z));

        var conn = new TransportConnections(
            InputFaces: [],
            Outputs:
            [
                new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1),
                new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1)
            ],
            Distribution: OutputDistribution.RoundRobin,
            InputPorts: null,
            AllExternalInputs: true);

        return new TransportPieceDef(
            id: id, displayName: id, channel: FlowChannel.Solid, segmentKind: TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: new GridCoord3D(2, 1, 0), sweptLocalCells: cells,
            maxRatePerSecond: 1.33, routingCost: 1.0, connections: conn,
            stackSize: stackSize, bufferCapacity: bufferCapacity, takeUnitsPerVolume: takeUnits);
    }

    private static TransportPieceDef CreateBelt2x1()
    {
        var conn = new TransportConnections(
            InputFaces: [],
            Outputs:
            [
                new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
                new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
            ],
            Distribution: OutputDistribution.FirstCompatible,
            InputPorts: null,
            AllExternalInputs: true);

        return new TransportPieceDef(
            id: "esteira 2x1", displayName: "esteira 2x1", channel: FlowChannel.Solid,
            segmentKind: TransportSegmentKind.BeltOrPipe, exitLocalOffset: new GridCoord3D(1, 0, 0),
            sweptLocalCells: [new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1)],
            maxRatePerSecond: 4.0, routingCost: 1.0, connections: conn);
    }

    [Fact]
    public void SingleRoute_WithLimitAndStackContainers_NeverSelfOverlapsPhysicalCells()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(14, 6, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 2),
            ports: [new PortDef("out-1", new GridCoord3D(0, 0, 0), Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dst", new GridCoord3D(1, 4, 2),
            ports: [new PortDef("in-1", new GridCoord3D(0, 3, 0), Direction3D.West, PortDirection.Input)]);

        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 0, 4));
        var dst = new MachineInstance("dst#1", dstDef, new GridCoord3D(10, 0, 4));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var limit = CreateContainer("limit container", stackSize: 1, bufferCapacity: 1, takeUnits: 1);
        var stack = CreateContainer("stack container", stackSize: 5, bufferCapacity: 100, takeUnits: 0);
        var belt = CreateBelt2x1();

        var net = new RouteNetRequest(
            "net-climb", "copper ore", FlowChannel.Solid, 0.5,
            src.GetExternalPorts().Single(), dst.GetExternalPorts().Single());

        var result = new PathFinder3DRouter().RouteAll(layout, [net],
            new RoutingOptions { TransportPieces = [belt, limit, stack] });

        Assert.Empty(result.FailedNetIds);
        var route = Assert.Single(result.Routes);

        // Nenhuma celula pode ser ocupada por duas pecas fisicas diferentes na mesma rota
        var distinctByCell = route.Cells
            .Where(c => c.PieceId is not null)
            .GroupBy(c => c.Cell)
            .Select(g => g.Select(c => (c.PieceId, c.PieceOrigin, c.PieceHeading)).Distinct().Count())
            .ToArray();
        Assert.All(distinctByCell, count => Assert.Equal(1, count));
    }

    [Fact]
    public void GravityStacking_WithBufferContainersInCatalog_KeepsProcessorsBelowUpperFloorMines()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("copper ore", "copper ore", unitValue: 45));
        catalog.RegisterItem(new ItemDef("copper ingot", "copper ingot", unitValue: 85));
        catalog.RegisterTransportPiece(CreateBelt2x1());
        catalog.RegisterTransportPiece(CreateContainer("limit container", 1, 1, 1));
        catalog.RegisterTransportPiece(CreateContainer("stack container", 5, 100, 0));

        var mineDef = new MachineDef("copper mine advanced", new GridCoord3D(5, 5, 5), speedMultiplier: 2,
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);
        var furnaceDef = new MachineDef("furnace", new GridCoord3D(5, 2, 3), speedMultiplier: 1,
            ports:
            [
                new PortDef("in-1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input),
                new PortDef("in-top", new GridCoord3D(0, 1, 1), Direction3D.Up, PortDirection.Input),
                new PortDef("out-1", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output)
            ]);
        catalog.RegisterMachine(mineDef);
        catalog.RegisterMachine(furnaceDef);

        catalog.RegisterRecipe(new RecipeDef("copper ore", 10.0, "copper mine advanced",
            null, new Dictionary<string, double> { ["copper ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper ingot craft", 0.01, "furnace",
            new Dictionary<string, double> { ["copper ore"] = 1 },
            new Dictionary<string, double> { ["copper ingot"] = 1 }));

        var solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["copper ingot"] = 6.0 }));
        Assert.True(plan.IsMathematicallyOptimal);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false);

        var placement = new TopologicalPackingPlacer().Place(catalog, plan, space, rules,
            new PlacementOptions { UseRepeatableModules = true });

        Assert.True(placement.AllPlaced);
        var furnace = placement.Layout.Placeables.Values.OfType<MachineInstance>().Single(m => m.Definition.Id == "furnace");
        var mines = placement.Layout.Placeables.Values.OfType<MachineInstance>().Where(m => m.Definition.Id == "copper mine advanced").ToList();

        Assert.Equal(30, mines.Count);
        Assert.Equal(0, furnace.Origin.Y);
        Assert.All(mines, m => Assert.True(m.Origin.Y >= furnace.Bounds.MaxExclusive.Y));
    }
}