using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage23MultiOutputStackerTests
{
    private static TransportPieceDef MakeStackContainer2x2x2()
    {
        var out0 = new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1);
        var out1 = new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1);
        return new TransportPieceDef(
            "stack-container", "Stack Container", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            out0.Cell, TransportShape.Parse("2x2x2"),
            maxRatePerSecond: 1.33, routingCost: 1.0,
            connections: new TransportConnections([], [out0, out1], OutputDistribution.RoundRobin, AllExternalInputs: true),
            stackSize: 5);
    }

    [Fact]
    public void MultiOutputRoundRobinStacker_AllowsCreation_AndPersistsInJson()
    {
        var stacker = MakeStackContainer2x2x2();
        Assert.Equal(5, stacker.StackSize);
        Assert.Equal(2, stacker.Connections!.Outputs.Count);
        Assert.Equal(OutputDistribution.RoundRobin, stacker.Connections.Distribution);

        // Sem saidas explicitas ou teleporte continua invalido para empilhador
        Assert.Throws<ArgumentException>(() => new TransportPieceDef(
            "bad-stacker", "Bad", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), TransportShape.Parse("1x1x1"), stackSize: 5));

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        catalog.RegisterTransportPiece(stacker);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 8, 12)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);

        var repo = new JsonProjectRepository();
        var loaded = repo.Deserialize(repo.Serialize(new ProjectDocument("Stack2Out", catalog, rules, space, layout, layout.Physics)));
        var restored = loaded.Catalog.TransportPieces["stack-container"];

        Assert.Equal(5, restored.StackSize);
        Assert.Equal(OutputDistribution.RoundRobin, restored.Connections!.Distribution);
        Assert.Equal(2, restored.Connections.Outputs.Count);
        Assert.Equal(1, restored.Connections.Outputs[0].MaxDropSightHeight);
        Assert.Equal(1, restored.Connections.Outputs[1].MaxDropSightHeight);
    }

    [Fact]
    public void MultiOutputRoundRobinStacker_RoutesValidatesAndAlternatesStacksInTimeline()
    {
        var stacker = MakeStackContainer2x2x2();
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        catalog.RegisterTransportPiece(stacker);

        var srcDef = new MachineDef("miner-bank", new GridCoord3D(1, 2, 2), ports:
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
        var net1 = new RouteNetRequest("net-1", "ore", FlowChannel.Solid, 2.0,
            srcPorts.First(p => p.Definition.Id == "out-a"), dst1.GetExternalPorts()[0]);
        var net2 = new RouteNetRequest("net-2", "ore", FlowChannel.Solid, 2.0,
            srcPorts.First(p => p.Definition.Id == "out-b"), dst2.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, [net1, net2], new RoutingOptions
        {
            TransportPieces = [stacker],
            AllowDirectCoupling = false
        });

        Assert.True(result.AllRouted, string.Join("; ", result.FailedNetIds));
        foreach (var r in result.Routes) layout.SetRoute(r);

        var val = LayoutValidationPipeline.CreateDefault().Validate(layout, [stacker], catalog);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => e.Message)));

        // Ambas as rotas compartilham a mesma instancia fisica do Stack Container usando saidas 0 e 1
        var r1Seg = layout.Routes["net-1"].Cells.First(c => c.PieceId == "stack-container");
        var r2Seg = layout.Routes["net-2"].Cells.First(c => c.PieceId == "stack-container");
        Assert.Equal(r1Seg.PieceOrigin, r2Seg.PieceOrigin);
        Assert.NotEqual(r1Seg.OutputIndex, r2Seg.OutputIndex);

        // Simulacao alterna pilhas de 5 entre as duas saidas
        var sim = TransportTimeline.Run(layout, catalog, seconds: 20);
        var d1 = sim.Deliveries.Single(d => d.RouteId == "net-1");
        var d2 = sim.Deliveries.Single(d => d.RouteId == "net-2");
        Assert.True(d1.Volumes > 0 && d2.Volumes > 0);
        Assert.Equal(d1.Volumes * 5L, d1.Units);
        Assert.Equal(d2.Volumes * 5L, d2.Units);
        Assert.InRange(System.Math.Abs(d1.Volumes - d2.Volumes), 0, 1);
    }
}