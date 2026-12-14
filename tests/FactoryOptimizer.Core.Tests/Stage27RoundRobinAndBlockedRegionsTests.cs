using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage27RoundRobinAndBlockedRegionsTests
{
    private static TransportPieceDef CreateTwoWideRoundRobinLift()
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
            id: "limit container",
            displayName: "limit container",
            channel: FlowChannel.Solid,
            segmentKind: TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: new GridCoord3D(2, 1, 0),
            sweptLocalCells: cells,
            maxRatePerSecond: 1.33,
            routingCost: 1.0,
            connections: conn,
            bufferCapacity: 1,
            takeUnitsPerVolume: 1);
    }

    private static TransportPieceDef CreateTwoWideBelt()
    {
        var cells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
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
            id: "esteira 2x1",
            displayName: "esteira 2x1",
            channel: FlowChannel.Solid,
            segmentKind: TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: new GridCoord3D(1, 0, 0),
            sweptLocalCells: cells,
            maxRatePerSecond: 4.0,
            routingCost: 1.0,
            connections: conn);
    }

    [Fact]
    public void RoundRobinContainer_IntoSameMachine_DoesNotFailValRoundRobin()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 6, 2)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 2),
            ports: [new PortDef("out-1", new GridCoord3D(0, 0, 0), Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dst", new GridCoord3D(1, 2, 2),
            ports:
            [
                new PortDef("in-1", new GridCoord3D(0, 1, 0), Direction3D.West, PortDirection.Input),
                new PortDef("in-2", new GridCoord3D(0, 1, 1), Direction3D.West, PortDirection.Input)
            ]);

        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 0, 0));
        var dst = new MachineInstance("dst#1", dstDef, new GridCoord3D(4, 0, 0));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var lift = CreateTwoWideRoundRobinLift();
        var belt = CreateTwoWideBelt();
        var router = new PathFinder3DRouter();
        var dstPorts = dst.GetExternalPorts().ToArray();
        var net = new RouteNetRequest(
            "net-1", "copper ore", FlowChannel.Solid, 0.5,
            src.GetExternalPorts().Single(),
            dstPorts[0],
            TargetPortOptions: dstPorts);

        var result = router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [lift, belt] });
        Assert.Empty(result.FailedNetIds);
        Assert.Single(result.Routes);
    }

    [Fact]
    public void RoundRobinContainer_IntoTwoDistinctMachinesWithSingleRoute_StillRejectsUnbalancedSplit()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 6, 2)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dst", new GridCoord3D(1, 2, 1),
            ports: [new PortDef("in-1", new GridCoord3D(0, 1, 0), Direction3D.West, PortDirection.Input)]);

        var src  = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 0, 0));
        var dstA = new MachineInstance("dst#1", dstDef, new GridCoord3D(4, 0, 0));
        var dstB = new MachineInstance("dst#2", dstDef, new GridCoord3D(4, 0, 1));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dstA);
        layout.AddPlaceable(dstB);

        var lift = CreateTwoWideRoundRobinLift();
        var router = new PathFinder3DRouter();
        var net = new RouteNetRequest(
            "net-only-a", "copper ore", FlowChannel.Solid, 0.5,
            src.GetExternalPorts().Single(),
            dstA.GetExternalPorts().Single());

        var result = router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [lift] });
        Assert.Contains("net-only-a", result.FailedNetIds);
    }

    [Fact]
    public void BlockedRegions_PreventsDuplicates_RemovesAllCopies_AndClears()
    {
        var session = new FactorySession();
        session.CreateNewProject("BlockTest", is3D: true, cloneCurrentCatalog: false);

        var boxA = new BoundingBox3D(new GridCoord3D(10, 0, 0), new GridCoord3D(5, 5, 5));
        var boxB = new BoundingBox3D(new GridCoord3D(0, 0, 10), new GridCoord3D(5, 5, 5));

        session.AddBlockedRegion(boxA);
        session.AddBlockedRegion(boxA);
        Assert.Single(session.BuildSpace.BlockedRegions);

        session.AddBlockedRegion(boxB);
        Assert.Equal(2, session.BuildSpace.BlockedRegions.Count);

        Assert.True(session.RemoveBlockedRegionAt(0));
        Assert.Single(session.BuildSpace.BlockedRegions);
        Assert.Equal(boxB, session.BuildSpace.BlockedRegions[0]);

        Assert.True(session.ClearBlockedRegions());
        Assert.Empty(session.BuildSpace.BlockedRegions);
    }
}