using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage29RoundRobinRouterGuardTests
{
    private static TransportPieceDef CreateStackContainer()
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
            id: "stack container", displayName: "stack container", channel: FlowChannel.Solid,
            segmentKind: TransportSegmentKind.BeltOrPipe, exitLocalOffset: new GridCoord3D(2, 1, 0),
            sweptLocalCells: cells, maxRatePerSecond: 1.33, routingCost: 1.0, connections: conn,
            stackSize: 5, bufferCapacity: 100);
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
    public void FlatRoute_WithStackContainerInCatalog_UsesBeltAndAvoidsValRoundRobin()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 4, 8)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 4, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dst", new GridCoord3D(1, 2, 1),
            ports:
            [
                new PortDef("in-0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
                new PortDef("in-1", new GridCoord3D(0, 1, 0), Direction3D.West, PortDirection.Input)
            ]);

        var src  = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 0, 2));
        var dstA = new MachineInstance("dst#1", dstDef, new GridCoord3D(7, 0, 2));
        var dstB = new MachineInstance("dst#2", dstDef, new GridCoord3D(7, 0, 3));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dstA);
        layout.AddPlaceable(dstB);

        var belt = CreateBelt2x1();
        var stack = CreateStackContainer();
        var dstPorts = dstA.GetExternalPorts().ToArray();

        var net = new RouteNetRequest(
            "net-ore", "copper ore", FlowChannel.Solid, 1.8,
            src.GetExternalPorts().Single(),
            dstPorts[0],
            TargetPortOptions: dstPorts);

        var result = new PathFinder3DRouter().RouteAll(layout, [net],
            new RoutingOptions { TransportPieces = [stack, belt] });

        Assert.Empty(result.FailedNetIds);
        var route = Assert.Single(result.Routes);
        Assert.DoesNotContain(route.Cells, c => c.PieceId == "stack container");
    }
}