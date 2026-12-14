using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class Stage13ChannelsPlotPhysicsPersistenceTests
{
    [Fact]
    public void CustomChannels_EnforceIsolationAndRouteCustomTransportPiece()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterChannel(new ChannelDef("torque", "Torque Rotativo", "#FF8800", supportsGravity: false));
        catalog.RegisterChannel(new ChannelDef("heat",   "Calor Térmico",   "#FF2244", supportsGravity: false));

        var torqueOut = new PortDef("t-out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Energy, customChannelId: "torque");
        var torqueIn  = new PortDef("t-in",  GridCoord3D.Zero, Direction3D.West, PortDirection.Input,  FlowChannel.Energy, customChannelId: "torque");
        var heatIn    = new PortDef("h-in",  GridCoord3D.Zero, Direction3D.West, PortDirection.Input,  FlowChannel.Energy, customChannelId: "heat");

        Assert.True(torqueOut.CanConnectTo(torqueIn));
        Assert.False(torqueOut.CanConnectTo(heatIn)); // Mesmo enum base, canais customizados distintos -> bloqueado!

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 5)));
        var layout = new FactoryLayout(space, new Grid2DRuleset("Custom Channel Test"));

        var src = new MachineInstance("motor-1", new MachineDef("Motor", GridCoord3D.One, ports: new[] { torqueOut }), new GridCoord3D(1, 0, 2));
        var dst = new MachineInstance("press-1", new MachineDef("Press", GridCoord3D.One, ports: new[] { torqueIn }),  new GridCoord3D(6, 0, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var shaft = new TransportPieceDef(
            "shaft_1x1", "Eixo Mecânico", FlowChannel.Energy, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) },
            maxRatePerSecond: 256.0, routingCost: 1.0, customChannelId: "torque");

        var net = new RouteNetRequest("shaft-net", "rpm", FlowChannel.Energy, 64.0,
            src.GetExternalPorts()[0], dst.GetExternalPorts()[0], CustomChannelId: "torque");

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions
        {
            TransportPieces = new[] { shaft },
            ChannelCatalog = catalog.Channels
        });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        Assert.Equal("torque", result.Routes[0].ChannelId);
        Assert.Contains(result.Routes[0].Cells, c => c.PieceId == "shaft_1x1");

        layout.SetRoute(result.Routes[0]);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void SessionBuildSpaceEditor_EditsRegionsObstaclesAndFixedAnchors()
    {
        var session = new FactorySession();
        session.CreateNewProject("Plot Editor Test", is3D: true);

        session.AddAllowedRegion(new BoundingBox3D(new GridCoord3D(16, 0, 0), new GridCoord3D(6, 8, 6)));
        Assert.Equal(2, session.BuildSpace.AllowedRegions.Count);
        Assert.True(session.BuildSpace.Contains(new GridCoord3D(20, 0, 3)));

        session.AddBlockedRegion(new BoundingBox3D(new GridCoord3D(4, 0, 4), new GridCoord3D(2, 8, 2)));
        Assert.False(session.BuildSpace.Contains(new GridCoord3D(4, 1, 4)));

        var sell = new FixedAnchor("sell-2", "Sell 2", FixedAnchorKind.SellZone, new GridCoord3D(18, 0, 2), new GridCoord3D(2, 1, 2));
        session.UpsertFixedAnchor(sell);
        Assert.Single(session.BuildSpace.FixedAnchors);

        Assert.True(session.RemoveFixedAnchor("sell-2"));
        Assert.Empty(session.BuildSpace.FixedAnchors);
        Assert.True(session.RemoveBlockedRegionAt(0));
        Assert.True(session.RemoveAllowedRegionAt(1));
        Assert.False(session.RemoveAllowedRegionAt(0)); // Não permite remover a última região!
    }

    [Fact]
    public void ManualPlacementAndRemoval_WorkCleanlyWithUndoAndRedo()
    {
        var session = new FactorySession();
        session.LoadPreset(BuiltinPresets.Create2DGearFactory());

        Assert.True(session.TryPlaceManualMachine("miner", new GridCoord3D(2, 0, 2)));
        Assert.Single(session.ActiveLayout!.Placeables);
        Assert.NotNull(session.SelectedEntityId);

        Assert.True(session.TryMoveSelected(new GridCoord3D(1, 0, 0)));
        Assert.Equal(new GridCoord3D(3, 0, 2), session.ActiveLayout.Placeables.Values.First().Origin);

        Assert.True(session.TryRemoveSelected());
        Assert.Empty(session.ActiveLayout.Placeables);

        // Undo restaura máquina removida -> volta posição -> desfaz inserção
        Assert.True(session.Undo());
        Assert.Single(session.ActiveLayout.Placeables);
        Assert.True(session.Undo());
        Assert.Equal(new GridCoord3D(2, 0, 2), session.ActiveLayout.Placeables.Values.First().Origin);
        Assert.True(session.Undo());
        Assert.Empty(session.ActiveLayout.Placeables);

        // Redo reinseriu a máquina
        Assert.True(session.Redo());
        Assert.Single(session.ActiveLayout.Placeables);
    }

    [Fact]
    public void FullProjectSaveAndLoadV3_PreservesChannelsPhysicsBuildSpaceAndRoutes()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateFactorySimulatorLPlot();
        session.LoadPreset(preset);

        session.UpsertChannel(new ChannelDef("slurry", "Pasta Mineral", "#AA44FF", supportsGravity: false));
        session.AddBlockedRegion(new BoundingBox3D(new GridCoord3D(12, 0, 6), new GridCoord3D(1, 6, 1)));
        session.ConfigurePhysics(
            new PhysicsConfig(true, 6.2, 15.0, 0.55, 20.0),
            new Voxel3DRuleset("FS Calibrado", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false, gravity: 12.0));

        var report = session.ComputeOptimizationSnapshot(
            preset.DefaultTargetItemId,
            preset.DefaultTargetRate,
            ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);
        Assert.True(report.IsFullyValid);
        Assert.True(session.ActiveLayout!.Routes.Count >= 4);

        string tempFile = Path.Combine(Path.GetTempPath(), $"fopt_v3_{Guid.NewGuid():N}.fopt.json");
        try
        {
            session.SaveProjectToFile(tempFile);

            var restored = new FactorySession();
            restored.LoadProjectFromFile(tempFile);

            Assert.True(restored.Catalog.Channels.ContainsKey("slurry"));
            Assert.Equal(12.0, restored.Ruleset.Gravity, precision: 4);
            Assert.Equal(6.2, restored.Physics.BallisticLaunchSpeed, precision: 4);
            Assert.Equal(15.0, restored.Physics.BallisticLaunchAngleDegrees, precision: 4);
            Assert.Equal(20.0, restored.Physics.MaxBeltRatePerSecond, precision: 4);
            Assert.Equal(2, restored.BuildSpace.AllowedRegions.Count);
            Assert.Single(restored.BuildSpace.BlockedRegions);
            Assert.Single(restored.BuildSpace.FixedAnchors);
            Assert.Equal(session.ActiveLayout.Placeables.Count, restored.ActiveLayout!.Placeables.Count);
            Assert.Equal(session.ActiveLayout.Routes.Count, restored.ActiveLayout.Routes.Count);
            Assert.True(restored.LatestValidation!.IsValid);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}