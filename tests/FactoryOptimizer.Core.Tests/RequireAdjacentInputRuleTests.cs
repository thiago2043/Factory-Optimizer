using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class RequireAdjacentInputRuleTests
{
    private static PhysicsConfig MinerRulePhysics() => new(
        AllowBackboardFreefall: true,
        EnableBallisticArcs: true,
        AllowDirectCoupling: true,
        FactoryRules:
        [
            new FactoryRule("@miner", GridCoord3D.Zero, "", false,
                FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
        ]);

    [Fact]
    public void ElevatedMinerWithRule_CannotDropDirectlyIntoAir_MustConnectBeltFirstThenCanDrop()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 6, 8)));
        var rules = new Voxel3DRuleset("3D Freefall", maxHeightY: 6, supportsFreefall: true);
        var layout = new FactoryLayout(space, rules, MinerRulePhysics());

        var minerDef = new MachineDef("Copper Mine", new GridCoord3D(2, 2, 2), tags: ["@miner"], ports:
            [new PortDef("out-1", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var furnaceDef = new MachineDef("Furnace", new GridCoord3D(2, 1, 2), ports:
            [new PortDef("in-1", new GridCoord3D(0, 0, 0), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2)]);

        var miner = new MachineInstance("mine-1", minerDef, new GridCoord3D(1, 3, 2));
        var furnace = new MachineInstance("furnace-1", furnaceDef, new GridCoord3D(6, 0, 2));
        layout.AddPlaceable(miner);
        layout.AddPlaceable(furnace);

        var net = new RouteNetRequest("ore-flow", "copper ore", FlowChannel.Solid, 1.0,
            miner.GetExternalPorts()[0], furnace.GetExternalPorts()[0]);
        var router = new PathFinder3DRouter();

        // Sem peça física cadastrada, a mineradora NÃO pode despejar em queda livre direto da saída
        var noBelt = router.RouteAll(layout, [net], new RoutingOptions
        {
            AllowBackboardFreefall = true,
            EnableBallisticArcs = true,
            TransportPieces = Array.Empty<TransportPieceDef>()
        });
        Assert.False(noBelt.CongestionResolved);
        Assert.Empty(noBelt.Routes);

        // Com uma esteira cadastrada (mesmo multi-célula 3x1x2), a esteira encosta na saída da mineradora e depois cai normalmente
        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        var belt2x3 = new TransportPieceDef("esteira 2x3", "esteira 2x3",
            FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, right.Cell, TransportShape.Parse("3x1x2"),
            maxRatePerSecond: 4.0, connections: new TransportConnections([], [right, left], AllExternalInputs: true));

        var withBelt = router.RouteAll(layout, [net], new RoutingOptions
        {
            AllowBackboardFreefall = true,
            EnableBallisticArcs = true,
            TransportPieces = [belt2x3]
        });
        Assert.True(withBelt.CongestionResolved);
        var route = Assert.Single(withBelt.Routes);
        Assert.Equal("esteira 2x3", route.Cells[0].PieceId);
        Assert.NotEqual(TransportSegmentKind.FreefallDrop, route.Cells[0].Kind);
        Assert.Contains(route.Cells, c => c.Kind == TransportSegmentKind.FreefallDrop);

        layout.SetRoute(route);
        var val = LayoutValidationPipeline.CreateDefault().Validate(layout, [belt2x3]);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => $"{e.Code}:{e.Message}")));
    }

    [Fact]
    public void MinerWithRule_AllowsDirectCouplingToMachineOrSellZone()
    {
        var sell = new FixedAnchor("sell-1", "Sell Zone", FixedAnchorKind.SellZone,
            new GridCoord3D(3, 0, 2), GridCoord3D.One,
            [new PortDef("sell-in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)]);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 4, 6))], fixedAnchors: [sell]);
        var layout = new FactoryLayout(space, new Voxel3DRuleset("3D", 4, supportsFreefall: true), MinerRulePhysics());

        var minerDef = new MachineDef("Copper Mine", new GridCoord3D(2, 2, 2), tags: ["@miner"], ports:
            [new PortDef("out-1", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var miner = new MachineInstance("mine-1", minerDef, new GridCoord3D(1, 0, 2));
        layout.AddPlaceable(miner);

        var net = new RouteNetRequest("direct-sell", "copper ore", FlowChannel.Solid, 1.0,
            miner.GetExternalPorts()[0], sell.GetExternalPorts()[0]);
        var res = new PathFinder3DRouter().RouteAll(layout, [net], new RoutingOptions { AllowDirectCoupling = true });

        Assert.True(res.CongestionResolved);
        var route = Assert.Single(res.Routes);
        Assert.True(route.IsDirectCoupling);
        layout.SetRoute(route);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void Validator_FlagsDirectFreefallFromMinerWhenRuleIsActive()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 5, 6)));
        var layout = new FactoryLayout(space, new Voxel3DRuleset("3D", 5, supportsFreefall: true), MinerRulePhysics());

        var minerDef = new MachineDef("Copper Mine", GridCoord3D.One, tags: ["@miner"], ports:
            [new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var targetDef = new MachineDef("Furnace", GridCoord3D.One, ports:
            [new PortDef("in-1", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)]);
        var miner = new MachineInstance("mine-1", minerDef, new GridCoord3D(1, 3, 2));
        var target = new MachineInstance("furnace-1", targetDef, new GridCoord3D(3, 0, 2));
        layout.AddPlaceable(miner);
        layout.AddPlaceable(target);

        var badCells = new[]
        {
            new TransportCell(new GridCoord3D(2, 3, 2), Direction3D.East, Direction3D.Down, FlowChannel.Solid, TransportSegmentKind.FreefallDrop),
            new TransportCell(new GridCoord3D(2, 2, 2), Direction3D.Down, Direction3D.Down, FlowChannel.Solid, TransportSegmentKind.FreefallDrop),
            new TransportCell(new GridCoord3D(2, 1, 2), Direction3D.Down, Direction3D.Down, FlowChannel.Solid, TransportSegmentKind.FreefallDrop),
            new TransportCell(new GridCoord3D(2, 0, 2), Direction3D.Down, Direction3D.East, FlowChannel.Solid, TransportSegmentKind.FreefallDrop)
        };
        layout.SetRoute(new TransportRoute("illegal-drop", "copper ore", FlowChannel.Solid, 1.0,
            miner.GetExternalPorts()[0], target.GetExternalPorts()[0], badCells, 1.0));

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "SOURCE_REQUIRES_ADJACENT_INPUT");
    }

    [Fact]
    public void MultiCellRelativeRule_RotatesAccuratelyAroundFiveByFiveMachine()
    {
        var rules = new[]
        {
            new FactoryRule("@miner", new GridCoord3D(5, 0, 2), "blocker", true, FactoryRuleEffect.ForbidPlacement)
        };
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 6, 20)),
            new Voxel3DRuleset("3D", 6), new PhysicsConfig(FactoryRules: rules));

        var minerDef = new MachineDef("Copper Mine", new GridCoord3D(5, 5, 5), tags: ["@miner"]);
        var blockerDef = new MachineDef("blocker", GridCoord3D.One);

        // Mineradora 5x5x5 em (5,0,5) rotacionada 180deg (West): célula relativa (5,0,2) vira (-1,0,2) -> mundo (4,0,7)
        layout.AddPlaceable(new MachineInstance("m1", minerDef, new GridCoord3D(5, 0, 5), rotationQuarterTurns: 2));
        layout.AddPlaceable(new MachineInstance("b1", blockerDef, new GridCoord3D(4, 0, 7)));

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.Contains(report.Errors, e => e.Code == "FACTORY_PLACEMENT_RULE");
    }

    [Fact]
    public void Repository_RoundTripsRequireAdjacentInputRule()
    {
        var catalog = new FactoryCatalog();
        var physics = MinerRulePhysics();
        var repo = new JsonProjectRepository();
        var json = repo.Serialize(new ProjectDocument("Miners", catalog, new Voxel3DRuleset(),
            new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 6, 10)), physics: physics));
        var restored = repo.Deserialize(json);

        var rule = Assert.Single(restored.Physics.FactoryRules!);
        Assert.Equal("@miner", rule.SubjectId);
        Assert.Equal(FactoryRuleEffect.RequireAdjacentInput, rule.Effect);
        Assert.Equal(FactoryRuleCondition.Always, rule.Condition);
    }
}