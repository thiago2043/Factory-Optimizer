using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class SpatialAndRoutingTests
{
    [Fact]
    public void SpatialIndexAndCollisionValidator_DetectAndClearOverlapIncrementally()
    {
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 10));
        var layout = new FactoryLayout(area, new Grid2DRuleset());
        var machineDef = new MachineDef("Assembler", new GridCoord3D(2, 1, 2));

        var m1 = new MachineInstance("m1", machineDef, new GridCoord3D(2, 0, 2));
        var m2 = new MachineInstance("m2", machineDef, new GridCoord3D(3, 0, 2)); // Colide em x=3

        layout.AddPlaceable(m1);
        layout.AddPlaceable(m2);

        var pipeline = LayoutValidationPipeline.CreateDefault();
        var invalidReport = pipeline.Validate(layout);

        Assert.False(invalidReport.IsValid);
        Assert.Contains(invalidReport.Errors, e => e.Code == "PLACEABLE_COLLISION");

        // Move m2 para posição livre e atualiza apenas o índice incremental
        m2.MoveTo(new GridCoord3D(4, 0, 2));
        layout.RefreshPlaceableIndex(m2.InstanceId);

        var validReport = pipeline.Validate(layout);
        Assert.True(validReport.IsValid);
    }

    [Fact]
    public void SupportAndGravityValidator_FlagsFloatingMachineUntilSupported()
    {
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 6, 10));
        var rules = new Voxel3DRuleset("Suporte Obrigatório", maxHeightY: 6, requireGroundOrSupport: true);
        var layout = new FactoryLayout(area, rules);

        var blockDef = new MachineDef("Smelter", new GridCoord3D(2, 1, 2), requiresFloorSupport: true);
        var floating = new MachineInstance("top", blockDef, new GridCoord3D(2, 1, 2));
        layout.AddPlaceable(floating);

        var pipeline = LayoutValidationPipeline.CreateDefault();
        var reportFloating = pipeline.Validate(layout);
        Assert.False(reportFloating.IsValid);
        Assert.Contains(reportFloating.Errors, e => e.Code == "MISSING_SUPPORT");

        // Adiciona suporte diretamente embaixo (Y = 0)
        var baseMachine = new MachineInstance("base", blockDef, new GridCoord3D(2, 0, 2));
        layout.AddPlaceable(baseMachine);

        var reportSupported = pipeline.Validate(layout);
        Assert.True(reportSupported.IsValid);
    }

    [Fact]
    public void PortAndChannelValidator_DetectsFluidPortConnectedToSolidPort()
    {
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 10));
        var layout = new FactoryLayout(area, new Grid2DRuleset());

        var pumpDef = new MachineDef("Pump", new GridCoord3D(1, 1, 1), ports: new[]
        {
            new PortDef("fluid-out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Fluid)
        });
        var smelterDef = new MachineDef("Smelter", new GridCoord3D(1, 1, 1), ports: new[]
        {
            new PortDef("solid-in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid)
        });

        layout.AddPlaceable(new MachineInstance("p1", pumpDef, new GridCoord3D(0, 0, 0)));
        layout.AddPlaceable(new MachineInstance("s1", smelterDef, new GridCoord3D(1, 0, 0)));

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "DIRECT_CHANNEL_MISMATCH");
    }

    [Fact]
    public void PathFinder3DRouter_RoutesAroundObstacleIn2D_WithZeroCollisions()
    {
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 5));
        var layout = new FactoryLayout(area, new Grid2DRuleset());

        var srcDef = new MachineDef("Miner", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        });
        var dstDef = new MachineDef("Smelter", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, required: true)
        });
        var wallDef = new MachineDef("Wall", new GridCoord3D(1, 1, 3));

        var src = new MachineInstance("miner-1", srcDef, new GridCoord3D(0, 0, 2));
        var dst = new MachineInstance("smelter-1", dstDef, new GridCoord3D(6, 0, 2));
        var wall = new MachineInstance("wall-1", wallDef, new GridCoord3D(3, 0, 1)); // Bloqueia z=1,2,3 na coluna x=3

        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);
        layout.AddPlaceable(wall);

        var net = new RouteNetRequest("net-ore", "iron ore", FlowChannel.Solid, 1.0,
            src.GetExternalPorts()[0], dst.GetExternalPorts()[0]);

        IRoutingSolver router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions { TransportPieces = new[] { TestTransportPieces.Belt() } });

        Assert.True(result.AllRouted);
        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);

        layout.SetRoute(result.Routes[0]);
        var report = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.True(report.IsValid);
        Assert.Empty(report.Warnings); // A porta obrigatória agora está conectada
    }

    [Fact]
    public void PathFinder3DRouter_ResolvesCrossingNetsIn3D_ByBridgingVertically()
    {
        // Área 10x4x7: Net 1 cruza de X=0 até X=9 em Z=3 (barreira completa no piso Y=0).
        // Net 2 precisa cruzar de Z=0 até Z=6 em X=4, sendo forçada a passar por cima (Y >= 1).
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 4, 7));
        var layout = new FactoryLayout(area, new Voxel3DRuleset("3D Crossing Test", maxHeightY: 4));

        var eastOut = new MachineDef("OutE", GridCoord3D.One, ports: new[] { new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output) });
        var westIn  = new MachineDef("InW",  GridCoord3D.One, ports: new[] { new PortDef("in",  GridCoord3D.Zero, Direction3D.West, PortDirection.Input) });
        var southOut = new MachineDef("OutS", GridCoord3D.One, ports: new[] { new PortDef("out", GridCoord3D.Zero, Direction3D.South, PortDirection.Output) });
        var northIn  = new MachineDef("InN",  GridCoord3D.One, ports: new[] { new PortDef("in",  GridCoord3D.Zero, Direction3D.North, PortDirection.Input) });

        var a1 = new MachineInstance("a1", eastOut,  new GridCoord3D(0, 0, 3));
        var b1 = new MachineInstance("b1", westIn,   new GridCoord3D(9, 0, 3));
        var a2 = new MachineInstance("a2", southOut, new GridCoord3D(4, 0, 0));
        var b2 = new MachineInstance("b2", northIn,  new GridCoord3D(4, 0, 6));

        layout.AddPlaceable(a1);
        layout.AddPlaceable(b1);
        layout.AddPlaceable(a2);
        layout.AddPlaceable(b2);

        var nets = new[]
        {
            new RouteNetRequest("net-horizontal", "iron plate", FlowChannel.Solid, 2.0, a1.GetExternalPorts()[0], b1.GetExternalPorts()[0]),
            new RouteNetRequest("net-vertical",   "copper wire", FlowChannel.Solid, 2.0, a2.GetExternalPorts()[0], b2.GetExternalPorts()[0])
        };

        IRoutingSolver router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, nets, new RoutingOptions { TransportPieces = TransportPieceFixtures.CreateFactorySimulatorDefaults() });

        Assert.True(result.AllRouted);
        Assert.True(result.CongestionResolved);
        Assert.Equal(0, result.RemainingConflicts);

        foreach (var route in result.Routes)
            layout.SetRoute(route);

        // Pelo menos uma das rotas obrigatoriamente usou um andar elevado (Y > 0) para evitar colisão
        Assert.Contains(result.Routes, r => r.Cells.Any(c => c.Cell.Y > 0));

        var validation = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.True(validation.IsValid);
    }

    [Fact]
    public void PathFinder3DRouter_UsesFreefallDrops_WhenRulesetSupportsFreefall()
    {
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(6, 5, 5));
        var rules = new Voxel3DRuleset("Factory Simulator Freefall", maxHeightY: 5, supportsFreefall: true);
        var layout = new FactoryLayout(area, rules);

        var topDef = new MachineDef("Dropper", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        });
        var bottomDef = new MachineDef("Catcher", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid)
        });

        var top = new MachineInstance("top-1", topDef, new GridCoord3D(1, 3, 2));
        var bottom = new MachineInstance("bot-1", bottomDef, new GridCoord3D(3, 0, 2));

        layout.AddPlaceable(top);
        layout.AddPlaceable(bottom);

        var net = new RouteNetRequest("net-drop", "ore", FlowChannel.Solid, 1.0,
            top.GetExternalPorts()[0], bottom.GetExternalPorts()[0]);

        IRoutingSolver router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions
        {
            TransportPieces = new[] { TestTransportPieces.Belt(), TestTransportPieces.Drop(3) }
        });

        Assert.True(result.AllRouted);
        Assert.Single(result.Routes);
        Assert.True(result.Routes[0].FreefallDrops >= 3);

        layout.SetRoute(result.Routes[0]);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }
}
