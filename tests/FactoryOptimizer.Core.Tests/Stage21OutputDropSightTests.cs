using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage21OutputDropSightTests
{
    [Fact]
    public void MachineOutputPriority_RespectsMaxDropSightHeight_AndObstacleOcclusion()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 10, 12)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);

        var producerDef = new MachineDef("splitter-box", new GridCoord3D(2, 1, 2),
            ports:
            [
                new PortDef("out-1", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, maxDropSightHeight: 2),
                new PortDef("out-2", new GridCoord3D(1, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 2)
            ],
            outputPriority: ["out-1", "out-2"]);
        var producer = new MachineInstance("prod-1", producerDef, new GridCoord3D(2, 4, 2));
        layout.AddPlaceable(producer);

        var receiverDef = new MachineDef("hopper", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("in-up", GridCoord3D.Zero, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2)]);

        var tooLowUnderOut1 = new MachineInstance("recv-far", receiverDef, new GridCoord3D(4, 1, 2));
        var inRangeUnderOut2 = new MachineInstance("recv-2", receiverDef, new GridCoord3D(4, 2, 3));
        layout.AddPlaceable(tooLowUnderOut1);
        layout.AddPlaceable(inRangeUnderOut2);

        var orderedOuts = TransportTopology.OrderMachineOutputs(layout, producer, producer.GetExternalPorts()).ToArray();
        var dummyNet = new RouteNetRequest("n1", "wood", FlowChannel.Solid, 1.0, orderedOuts[0], inRangeUnderOut2.GetExternalPorts()[0]);

        var first = TransportTopology.FirstConnectedOutput(layout, orderedOuts, dummyNet, [], _ => []);
        Assert.NotNull(first);
        Assert.Equal("out-2", first.Value.Definition.Id);

        var inRangeUnderOut1 = new MachineInstance("recv-1", receiverDef, new GridCoord3D(4, 2, 2));
        layout.AddPlaceable(inRangeUnderOut1);
        var prioritized = TransportTopology.FirstConnectedOutput(layout, orderedOuts, dummyNet, [], _ => []);
        Assert.NotNull(prioritized);
        Assert.Equal("out-1", prioritized.Value.Definition.Id);

        var blockerDef = new MachineDef("wall", GridCoord3D.One, ports: []);
        layout.AddPlaceable(new MachineInstance("wall-1", blockerDef, new GridCoord3D(4, 3, 2)));
        var occluded = TransportTopology.FirstConnectedOutput(layout, orderedOuts, dummyNet, [], _ => []);
        Assert.NotNull(occluded);
        Assert.Equal("out-2", occluded.Value.Definition.Id);
    }

    [Fact]
    public void Router_EnforcesMaxDropSightHeight_OnMachineOutputFreefall()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 8, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false);

        var receiverDef = new MachineDef("bin", GridCoord3D.One,
            ports: [new PortDef("in-up", GridCoord3D.Zero, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2)]);

        RoutingResult RunCase(int? sightLimit, int receiverY)
        {
            var layout = new FactoryLayout(space, rules);
            var srcDef = new MachineDef("miner", GridCoord3D.One,
                ports: [new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, maxDropSightHeight: sightLimit)]);
            var src = new MachineInstance("src-1", srcDef, new GridCoord3D(2, 3, 2));
            var dst = new MachineInstance("dst-1", receiverDef, new GridCoord3D(3, receiverY, 2));
            layout.AddPlaceable(src);
            layout.AddPlaceable(dst);

            var net = new RouteNetRequest("net-1", "ore", FlowChannel.Solid, 1.0, src.GetExternalPorts()[0], dst.GetExternalPorts()[0]);
            var router = new PathFinder3DRouter();
            var res = router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [], AllowDirectCoupling = true });
            foreach (var r in res.Routes) layout.SetRoute(r);
            if (res.AllRouted)
            {
                var val = LayoutValidationPipeline.CreateDefault().Validate(layout, []);
                Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => e.Message)));
            }
            return res;
        }

        Assert.False(RunCase(0, receiverY: 2).AllRouted);
        Assert.True(RunCase(1, receiverY: 2).AllRouted);
        Assert.False(RunCase(1, receiverY: 1).AllRouted);
        Assert.True(RunCase(2, receiverY: 1).AllRouted);
    }

    [Fact]
    public void TransportOutput_FirstCompatible_RespectsMaxDropSightHeight()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 8, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);

        var out0 = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East, MaxDropSightHeight: 1);
        var out1 = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East, MaxDropSightHeight: 1);
        var belt = new TransportPieceDef("belt", "Belt", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            out0.Cell, TransportShape.Parse("3x1x2"),
            connections: new TransportConnections([], [out0, out1], OutputDistribution.FirstCompatible, AllExternalInputs: true));

        var receiverDef = new MachineDef("bin", GridCoord3D.One,
            ports: [new PortDef("in-up", GridCoord3D.Zero, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2)]);
        var tooLow = new MachineInstance("bin-low", receiverDef, new GridCoord3D(5, 1, 2));
        var inRange = new MachineInstance("bin-ok", receiverDef, new GridCoord3D(5, 2, 3));
        layout.AddPlaceable(tooLow);
        layout.AddPlaceable(inRange);

        var dummySrc = new WorldPort(new PortDef("s", GridCoord3D.Zero, Direction3D.East, PortDirection.Output), new GridCoord3D(0, 3, 2), Direction3D.East);
        var net = new RouteNetRequest("n1", "ore", FlowChannel.Solid, 1.0, dummySrc, inRange.GetExternalPorts()[0]);

        var connected1 = TransportTopology.ConnectedOutputs(layout, belt, new GridCoord3D(1, 3, 2), Direction3D.East, net, [belt], _ => []).ToArray();
        Assert.Equal([1], connected1);

        layout.AddPlaceable(new MachineInstance("bin-top", receiverDef, new GridCoord3D(5, 2, 2)));
        var connected2 = TransportTopology.ConnectedOutputs(layout, belt, new GridCoord3D(1, 3, 2), Direction3D.East, net, [belt], _ => []).ToArray();
        Assert.Equal([0, 1], connected2);
    }

    [Fact]
    public void ProjectRepository_RoundTrip_PreservesMaxDropSightHeight()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("wood", "Wood"));
        catalog.RegisterMachine(new MachineDef("m1", GridCoord3D.One, ports:
        [
            new PortDef("in-1", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, maxDropSightHeight: 5),
            new PortDef("out-0", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, maxDropSightHeight: 0),
            new PortDef("out-2", GridCoord3D.Zero, Direction3D.South, PortDirection.Output, maxDropSightHeight: 2),
            new PortDef("out-unlim", GridCoord3D.Zero, Direction3D.North, PortDirection.Output)
        ]));
        catalog.RegisterTransportPiece(new TransportPieceDef("b1", "Belt", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 0, 0), TransportShape.Parse("2x1x1"),
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.East, MaxDropSightHeight: 3)],
                OutputDistribution.FirstCompatible, AllExternalInputs: true)));

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 10, 10)));
        var rules = new Voxel3DRuleset("3D", 10, true, false);
        var layout = new FactoryLayout(space, rules);
        var doc = new ProjectDocument("DropSightTest", catalog, rules, space, layout, layout.Physics);

        var repository = new JsonProjectRepository();
        string json = repository.Serialize(doc);
        var loaded = repository.Deserialize(json);

        var m = loaded.Catalog.Machines["m1"];
        Assert.Null(m.Ports.First(p => p.Id == "in-1").MaxDropSightHeight);
        Assert.Equal(0, m.Ports.First(p => p.Id == "out-0").MaxDropSightHeight);
        Assert.Equal(2, m.Ports.First(p => p.Id == "out-2").MaxDropSightHeight);
        Assert.Null(m.Ports.First(p => p.Id == "out-unlim").MaxDropSightHeight);

        var tp = loaded.Catalog.TransportPieces["b1"];
        Assert.Equal(3, tp.Connections!.Outputs[0].MaxDropSightHeight);
    }
}