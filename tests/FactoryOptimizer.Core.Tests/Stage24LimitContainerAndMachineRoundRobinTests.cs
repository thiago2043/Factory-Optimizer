using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage24LimitContainerAndMachineRoundRobinTests
{
    private static TransportPieceDef MakeLimitContainer2x2x2()
    {
        var out0 = new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1);
        var out1 = new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1);
        return new TransportPieceDef(
            "limit-container", "Limit Container", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            out0.Cell, TransportShape.Parse("2x2x2"),
            maxRatePerSecond: 1.33, routingCost: 1.0,
            connections: new TransportConnections([], [out0, out1], OutputDistribution.RoundRobin, AllExternalInputs: true),
            stackSize: 1,
            bufferCapacity: 1,
            takeUnitsPerVolume: 1);
    }

    [Fact]
    public void LimitContainerTransport_PersistsAndValidates_AndTakesOneFromStackWithRoundRobin()
    {
        var limit = MakeLimitContainer2x2x2();
        Assert.Equal(1, limit.BufferCapacity);
        Assert.Equal(1, limit.TakeUnitsPerVolume);
        Assert.Throws<ArgumentException>(() => new TransportPieceDef(
            "bad-limit", "Bad", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), TransportShape.Parse("1x1x1"), bufferCapacity: 0, takeUnitsPerVolume: 1));

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        catalog.RegisterTransportPiece(limit);

        var srcDef = new MachineDef("src", new GridCoord3D(1, 2, 2), ports:
        [
            new PortDef("out-a", new GridCoord3D(0, 1, 0), Direction3D.East, PortDirection.Output),
            new PortDef("out-b", new GridCoord3D(0, 1, 1), Direction3D.East, PortDirection.Output)
        ]);
        var dstDef = new MachineDef("sink", new GridCoord3D(1, 2, 1), ports:
        [
            new PortDef("in-w", new GridCoord3D(0, 1, 0), Direction3D.West, PortDirection.Input)
        ]);
        catalog.RegisterMachine(srcDef);
        catalog.RegisterMachine(dstDef);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 8, 12)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);

        var src = new MachineInstance("src-1", srcDef, new GridCoord3D(1, 0, 2));
        var dst1 = new MachineInstance("dst-1", dstDef, new GridCoord3D(4, 0, 2));
        var dst2 = new MachineInstance("dst-2", dstDef, new GridCoord3D(4, 0, 3));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst1);
        layout.AddPlaceable(dst2);

        var srcPorts = src.GetExternalPorts();
        var net1 = new RouteNetRequest("net-1", "ore", FlowChannel.Solid, 0.5,
            srcPorts.First(p => p.Definition.Id == "out-a"), dst1.GetExternalPorts()[0]);
        var net2 = new RouteNetRequest("net-2", "ore", FlowChannel.Solid, 0.5,
            srcPorts.First(p => p.Definition.Id == "out-b"), dst2.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var res = router.RouteAll(layout, [net1, net2], new RoutingOptions
        {
            TransportPieces = [limit],
            AllowDirectCoupling = false
        });

        Assert.True(res.AllRouted, string.Join("; ", res.FailedNetIds));
        // Simula pilhas de 5 chegando pelas duas rotas no mesmo Limit Container
        foreach (var r in res.Routes)
        {
            layout.SetRoute(new TransportRoute(
                r.NetId, r.ItemId, r.Channel, r.RequiredRatePerSecond,
                r.SourcePort, r.TargetPort, r.Cells, r.TotalCost,
                isDirectCoupling: false, customChannelId: r.CustomChannelId,
                package: new PackageContents("ore", 5)));
        }

        var val = LayoutValidationPipeline.CreateDefault().Validate(layout, [limit], catalog);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => e.Message)));
        Assert.Contains(val.Issues, i => i.Code == "STACK_WITHDRAWAL_DYNAMIC");

        var sim = TransportTimeline.Run(layout, catalog, seconds: 10);
        var d1 = sim.Deliveries.Single(d => d.RouteId == "net-1");
        var d2 = sim.Deliveries.Single(d => d.RouteId == "net-2");
        // Cada pilha de 5 tem 1 unidade retirada para o buffer (liberada em RoundRobin) e 4 passando direto
        Assert.True(d1.Units > 0 && d2.Units > 0);
        Assert.True(d1.Volumes > 4 && d2.Volumes > 4);

        var repo = new JsonProjectRepository();
        var loaded = repo.Deserialize(repo.Serialize(new ProjectDocument("LimitTest", catalog, rules, space, layout, layout.Physics)));
        var restored = loaded.Catalog.TransportPieces["limit-container"];
        Assert.Equal(1, restored.BufferCapacity);
        Assert.Equal(1, restored.TakeUnitsPerVolume);
        Assert.Equal(OutputDistribution.RoundRobin, restored.Connections!.Distribution);
    }

    [Fact]
    public void Machine_RoundRobinOutputs_PersistsInJson_AndAllowsSecondaryOutputWithoutPriorityError()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        var belt = TransportPieceDef.CreateStraightBelt("belt-1", "Belt 1", FlowChannel.Solid, 1);
        catalog.RegisterTransportPiece(belt);

        var rrMachine = new MachineDef("rr-box", new GridCoord3D(2, 1, 2),
            ports:
            [
                new PortDef("out-1", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output),
                new PortDef("out-2", new GridCoord3D(1, 0, 1), Direction3D.East, PortDirection.Output)
            ],
            outputPriority: ["out-1", "out-2"],
            outputDistribution: OutputDistribution.RoundRobin);
        var receiverDef = new MachineDef("sink", GridCoord3D.One,
            ports: [new PortDef("in-w", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)]);
        catalog.RegisterMachine(rrMachine);
        catalog.RegisterMachine(receiverDef);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 6, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);

        var prod = new MachineInstance("prod-1", rrMachine, new GridCoord3D(1, 0, 2));
        var recvOnOut1 = new MachineInstance("sink-1", receiverDef, new GridCoord3D(3, 0, 2));
        var recvOnOut2 = new MachineInstance("sink-2", receiverDef, new GridCoord3D(5, 0, 3));
        layout.AddPlaceable(prod);
        layout.AddPlaceable(recvOnOut1);
        layout.AddPlaceable(recvOnOut2);

        var out2Port = prod.GetExternalPorts().Single(p => p.Definition.Id == "out-2");
        var net = new RouteNetRequest("net-rr", "ore", FlowChannel.Solid, 1.0, out2Port, recvOnOut2.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var res = router.RouteAll(layout, [net], new RoutingOptions { TransportPieces = [belt], AllowDirectCoupling = true });
        Assert.True(res.AllRouted, string.Join("; ", res.FailedNetIds));
        foreach (var r in res.Routes) layout.SetRoute(r);

        var val = LayoutValidationPipeline.CreateDefault().Validate(layout, [belt], catalog);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => e.Message)));

        var repo = new JsonProjectRepository();
        var loaded = repo.Deserialize(repo.Serialize(new ProjectDocument("MachineRR", catalog, rules, space, layout, layout.Physics)));
        Assert.Equal(OutputDistribution.RoundRobin, loaded.Catalog.Machines["rr-box"].OutputDistribution);
    }
}