using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class Stage10VoxelPassThroughBallisticsTests
{
    [Fact]
    public void VoxelMaskedArchMachine_AllowsBeltToRouteDirectlyUnderHollowTunnel()
    {
        // Corredor 9x3x3: Arco 3x3x3 ocupa X=3..5 fechando toda a largura Z=0..2,
        // mas possui túnel oco no meio (X=4, Y=0..1) permitindo passar esteira em Y=0!
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(9, 3, 3)));
        var layout = new FactoryLayout(space, new Voxel3DRuleset("Arch Tunnel Test", maxHeightY: 3));

        // Arco rotacionado 90° -> pilares em Z=0 e Z=2, túnel oco atravessando em Z=1 de Oeste para Leste!
        var archMask = MachineDef.CreateArchVoxelMask(new GridCoord3D(3, 3, 3), tunnelHeightY: 2);
        var archDef = new MachineDef("Arch Bridge", new GridCoord3D(3, 3, 3), occupiedLocalVoxels: archMask);

        var srcDef = new MachineDef("Src", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        });
        var dstDef = new MachineDef("Dst", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid)
        });

        var arch = new MachineInstance("arch-1", archDef, new GridCoord3D(3, 0, 0), rotationQuarterTurns: 1);
        var src  = new MachineInstance("src-1",  srcDef,  new GridCoord3D(0, 0, 1));
        var dst  = new MachineInstance("dst-1",  dstDef,  new GridCoord3D(8, 0, 1));

        layout.AddPlaceable(arch);
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        // Confirma que o túnel central em (4,0,1) está livre no índice espacial
        Assert.False(layout.IsCellOccupiedByPlaceable(new GridCoord3D(4, 0, 1)));
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(4, 2, 1))); // Ponte acima é sólida

        var net = new RouteNetRequest("tunnel-net", "ore", FlowChannel.Solid, 5.0,
            src.GetExternalPorts()[0], dst.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions { TransportPieces = new[] { TestTransportPieces.Belt() } });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        // Comprova que a rota passou exatamente por dentro do túnel oco em Y=0!
        Assert.Contains(result.Routes[0].Cells, c => c.Cell == new GridCoord3D(4, 0, 1));

        layout.SetRoute(result.Routes[0]);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void PassThroughValidatorAcceptsTurnsAndStillChecksPortRoles()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 2, 6)));
        var pipeline = LayoutValidationPipeline.CreateDefault();

        var validDef = new MachineDef("Valid Cutter", new GridCoord3D(3, 1, 1), ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
            new PortDef("out", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output)
        }, passThrough: new PassThroughSpec("in", "out", new[] { new GridCoord3D(1, 0, 0) }));

        var validLayout = new FactoryLayout(space, new Grid2DRuleset());
        validLayout.AddPlaceable(new MachineInstance("c-ok", validDef, new GridCoord3D(2, 0, 2)));
        Assert.True(pipeline.Validate(validLayout).IsValid);

        var cornerPorts = new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West,  PortDirection.Input),
            new PortDef("out", new GridCoord3D(1, 0, 1), Direction3D.South, PortDirection.Output)
        };
        var corner = new MachineDef("Corner Cutter", new GridCoord3D(2, 1, 2), ports: cornerPorts,
            passThrough: new PassThroughSpec("in", "out"));
        validLayout.AddPlaceable(new MachineInstance("corner", corner, new GridCoord3D(6, 0, 2)));
        Assert.True(pipeline.Validate(validLayout).IsValid);

        var badDef = new MachineDef("Bad Cutter", new GridCoord3D(2, 1, 2), ports: cornerPorts,
            passThrough: new PassThroughSpec("out", "in"));
        var badLayout = new FactoryLayout(space, new Grid2DRuleset());
        badLayout.AddPlaceable(new MachineInstance("c-bad", badDef, new GridCoord3D(2, 0, 2)));
        var badReport = pipeline.Validate(badLayout);

        Assert.False(badReport.IsValid);
        Assert.Contains(badReport.Errors, e => e.Code == "PASSTHROUGH_MISSING_PORT");
    }

    [Fact]
    public void OldProjectsWithMandatoryAlignmentCanReopenACurvedProcessor()
    {
        var catalog = new FactoryCatalog();
        var machine = new MachineDef("corner", new GridCoord3D(2, 1, 2), ports:
        [
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
            new PortDef("out", new GridCoord3D(1, 0, 1), Direction3D.South, PortDirection.Output)
        ], passThrough: new PassThroughSpec("in", "out", [new GridCoord3D(0, 0, 1)]));
        catalog.RegisterMachine(machine);
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(6, 1, 6)), new Grid2DRuleset());
        layout.AddPlaceable(new MachineInstance("processor", machine, new GridCoord3D(1, 0, 1)));
        var repository = new JsonProjectRepository();
        var oldDocument = System.Text.Json.Nodes.JsonNode.Parse(repository.Serialize(
            new ProjectDocument("Travessia antiga", catalog, layout.Ruleset, layout.Space, layout, layout.Physics)))!;
        oldDocument["machines"]![0]!["passThrough"]!["requiresAlignedFlow"] = true;

        var restored = repository.Deserialize(oldDocument.ToJsonString());
        Assert.Equal(new GridCoord3D(0, 0, 1), Assert.Single(restored.Catalog.Machines["corner"].PassThrough!.ProcessLocalVoxels));
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(restored.Layout!).IsValid);
    }

    [Fact]
    public void BallisticTrajectoryAndRouter_LaunchesItemOverWallIntoAirCaptureContainer()
    {
        // Lançamento de Y=3 saltando por cima de uma parede em X=3 (Y=0..1) até um Catcher aéreo em X=6, Y=0!
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(9, 5, 5)));
        var rules = new Voxel3DRuleset("Ballistic Test", maxHeightY: 5, supportsFreefall: true, gravity: 9.81);
        var layout = new FactoryLayout(space, rules);

        var launcherDef = new MachineDef("Launcher", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0)
        });
        var catcherDef = new MachineDef("Air Catcher", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, capturesAirborne: true, captureHeight: 1)
        });
        var wallDef = new MachineDef("Barrier", new GridCoord3D(1, 2, 5));

        var launcher = new MachineInstance("launch-1", launcherDef, new GridCoord3D(0, 3, 2));
        var wall     = new MachineInstance("wall-1",   wallDef,     new GridCoord3D(3, 0, 0));
        var catcher  = new MachineInstance("catch-1",  catcherDef,  new GridCoord3D(6, 0, 2));

        layout.AddPlaceable(launcher);
        layout.AddPlaceable(wall);
        layout.AddPlaceable(catcher);

        var net = new RouteNetRequest("jump-net", "crystal", FlowChannel.Solid, 5.0,
            launcher.GetExternalPorts()[0], catcher.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions
        {
            EnableBallisticArcs = true,
            BallisticLaunchSpeed = 4.4,
            TransportPieces = new[] { TestTransportPieces.Belt() }
        });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        Assert.Contains(result.Routes[0].Cells, c => c.Kind == TransportSegmentKind.BallisticArc);

        layout.SetRoute(result.Routes[0]);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void Stage10ShowcasePreset_OptimizesAndRoundTripsWithRepository()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage10Showcase();
        session.LoadPreset(preset);

        var report = session.ComputeOptimizationSnapshot(
            preset.DefaultTargetItemId,
            preset.DefaultTargetRate,
            ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid);
        Assert.Equal(3, report.Layout!.Placeables.Count);

        // Valida que máscara voxel, Pass-Through e Captura Aérea sobrevivem ao Salvar/Carregar
        var repo = new JsonProjectRepository();
        string json = repo.Serialize(new ProjectDocument(session.ActiveProfileName, session.Catalog, session.Ruleset, session.BuildArea, session.ActiveLayout));
        var loaded = repo.Deserialize(json);

        var arch = loaded.Catalog.Machines["arch refiner"];
        var cutter = loaded.Catalog.Machines["t1 pass-through cutter"];

        Assert.True(arch.HasCustomVoxelMask);
        Assert.NotNull(cutter.PassThrough);
        Assert.True(cutter.PassThrough!.Enabled);
    }
}
