using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class Stage9BuildSpaceAndTransportTests
{
    [Fact]
    public void CompoundLShapedBuildSpace_RejectsVoidCornerAndObstacles()
    {
        var space = new BuildSpace(
            allowedRegions: new[]
            {
                new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(10, 4, 6)),
                new BoundingBox3D(new GridCoord3D(0, 0, 6), new GridCoord3D(5, 4, 6))
            },
            blockedRegions: new[]
            {
                new BoundingBox3D(new GridCoord3D(2, 0, 2), new GridCoord3D(1, 4, 1))
            });

        Assert.True(space.Contains(new GridCoord3D(0, 0, 0)));
        Assert.True(space.Contains(new GridCoord3D(4, 0, 10)));
        Assert.False(space.Contains(new GridCoord3D(8, 0, 10)));
        Assert.False(space.Contains(new GridCoord3D(2, 1, 2)));
    }

    [Fact]
    public void BeltThroughputCap_SplitsOverloadedFlowIntoParallelLanes()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 1, 8)));
        var layout = new FactoryLayout(space, new Grid2DRuleset("2D Cap Test"));

        var outDef = new MachineDef("Out", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, true)
        });
        var inDef = new MachineDef("In", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, true)
        });

        var s1 = new MachineInstance("s1", outDef, new GridCoord3D(1, 0, 2));
        var s2 = new MachineInstance("s2", outDef, new GridCoord3D(1, 0, 4));
        var t1 = new MachineInstance("t1", inDef,  new GridCoord3D(9, 0, 2));
        var t2 = new MachineInstance("t2", inDef,  new GridCoord3D(9, 0, 4));

        layout.AddPlaceable(s1);
        layout.AddPlaceable(s2);
        layout.AddPlaceable(t1);
        layout.AddPlaceable(t2);

        var nets = new[]
        {
            new RouteNetRequest("lane-1", "bar", FlowChannel.Solid, 15.0, s1.GetExternalPorts()[0], t1.GetExternalPorts()[0]),
            new RouteNetRequest("lane-2", "bar", FlowChannel.Solid, 15.0, s2.GetExternalPorts()[0], t2.GetExternalPorts()[0])
        };

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, nets, new RoutingOptions
        {
            MaxChannelRatePerCell = 20.0,
            AllowSameItemSharing = true,
            TransportPieces = new[] { TestTransportPieces.Belt(20) }
        });

        Assert.True(result.CongestionResolved);
        Assert.Equal(0, result.RemainingConflicts);
        Assert.Empty(result.JunctionCells);
    }

    [Fact]
    public void RealMultiCellRampPiece_ClimbsFloorIn3DWithoutElevators()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 4, 5)));
        var layout = new FactoryLayout(space, new Voxel3DRuleset("Ramp Test", maxHeightY: 4, supportsFreefall: true));

        var srcDef = new MachineDef("Src", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0)
        });
        var dstDef = new MachineDef("Dst", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0)
        });

        var src = new MachineInstance("src-1", srcDef, new GridCoord3D(0, 0, 2));
        var dst = new MachineInstance("dst-1", dstDef, new GridCoord3D(8, 1, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var pieces = TransportPieceFixtures.CreateFactorySimulatorDefaults(beltCapPerSecond: 20.0, allowElevator: false);
        var net = new RouteNetRequest("climb-net", "ore", FlowChannel.Solid, 10.0,
            src.GetExternalPorts()[0], dst.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions
        {
            MaxChannelRatePerCell = 20.0,
            TransportPieces = pieces
        });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        Assert.Contains(result.Routes[0].Cells, c => c.PieceId == "ramp_up_2x2");

        layout.SetRoute(result.Routes[0]);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void FactorySimulatorLPlotPreset_RoutesParallelBeltsIntoFixedSellZone()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateFactorySimulatorLPlot();
        session.LoadPreset(preset);

        var report = session.ComputeOptimizationSnapshot(
            preset.DefaultTargetItemId,
            preset.DefaultTargetRate,
            ProductionObjective.MinimizeMachines());

        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid);
        Assert.Equal(4, report.Layout!.Placeables.Count);
        Assert.Equal(4, report.Routing!.Routes.Count);
        Assert.Equal(2, report.Routing.Routes.Count(r => r.TargetPort.WorldCell.Z == 12));
    }
}
