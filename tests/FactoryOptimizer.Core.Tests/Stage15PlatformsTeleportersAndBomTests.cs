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

public class Stage15PlatformsTeleportersAndBomTests
{
    [Fact]
    public void PlatformFloor_SupportsElevatedMachinesUnderGravity_WhileKeepingGroundUnderneathFree()
    {
        var platform = new PlatformFloor("deck-y2", floorY: 2, minX: 2, minZ: 1, sizeX: 6, sizeZ: 4, objectCount: 2);
        var space = new BuildSpace(
            allowedRegions: new[] { new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 5, 6)) },
            platforms: new[] { platform });

        var rules = new Voxel3DRuleset("Suporte Obrigatorio", maxHeightY: 5, requireGroundOrSupport: true);
        var layout = new FactoryLayout(space, rules);

        var machineDef = new MachineDef("Assembler", new GridCoord3D(2, 1, 2));
        var srcDef = new MachineDef("Src", GridCoord3D.One, ports: new[] { new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output) });
        var dstDef = new MachineDef("Dst", GridCoord3D.One, ports: new[] { new PortDef("in",  GridCoord3D.Zero, Direction3D.West, PortDirection.Input) });

        layout.AddPlaceable(new MachineInstance("upper-asm", machineDef, new GridCoord3D(4, 2, 2)));
        var src = new MachineInstance("src", srcDef, new GridCoord3D(0, 0, 2));
        var dst = new MachineInstance("dst", dstDef, new GridCoord3D(10, 0, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var router = new PathFinder3DRouter();
        var routeRes = router.RouteAll(layout, new[] { new RouteNetRequest("under", "ore", FlowChannel.Solid, 5.0, src.GetExternalPorts()[0], dst.GetExternalPorts()[0]) },
            new RoutingOptions { TransportPieces = new[] { TestTransportPieces.Belt() } });
        Assert.True(routeRes.CongestionResolved);
        layout.SetRoute(routeRes.Routes[0]);

        var validator = LayoutValidationPipeline.CreateDefault();
        Assert.True(validator.Validate(layout).IsValid);

        layout.AddPlaceable(new MachineInstance("floating-asm", machineDef, new GridCoord3D(9, 2, 2)));
        var badVal = validator.Validate(layout);
        Assert.False(badVal.IsValid);
        Assert.Contains(badVal.Errors, e => e.Code == "MISSING_SUPPORT");
    }

    [Fact]
    public void PairedTeleporterPiece_JumpsAcrossSolidWallAndFloorsWithTwoObjects()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 4, 5)));
        var layout = new FactoryLayout(space, new Voxel3DRuleset("Teleport Test", maxHeightY: 4));

        var srcDef = new MachineDef("Src", GridCoord3D.One, ports: new[] { new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0) });
        var dstDef = new MachineDef("Dst", GridCoord3D.One, ports: new[] { new PortDef("in",  GridCoord3D.Zero, Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0) });
        var wallDef = new MachineDef("Total Barrier", new GridCoord3D(2, 4, 5));

        var src = new MachineInstance("src-1", srcDef, new GridCoord3D(1, 0, 2));
        var wall = new MachineInstance("wall-1", wallDef, new GridCoord3D(5, 0, 0));
        var dst = new MachineInstance("dst-1", dstDef, new GridCoord3D(10, 2, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(wall);
        layout.AddPlaceable(dst);

        var pieces = new[]
        {
            TransportPieceDef.CreateStraightBelt("belt", "Belt", FlowChannel.Solid, 1, 20.0, 1.0),
            TransportPieceDef.CreateTeleporter("tele_pair", "Teleporter Par", FlowChannel.Solid, 20.0, routingCost: 7.5, objectCount: 2)
        };

        var net = new RouteNetRequest("portal-net", "core", FlowChannel.Solid, 15.0, src.GetExternalPorts()[0], dst.GetExternalPorts()[0]);
        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions { TransportPieces = pieces });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);

        var route = result.Routes[0];
        Assert.Equal(2, route.Cells.Count);
        Assert.All(route.Cells, c => Assert.Equal(TransportSegmentKind.TeleportJump, c.Kind));
        Assert.Equal(2, route.PlacedObjectCount);
        Assert.Equal(1, route.TeleportCount);
        Assert.Equal(0.0, route.EstimateInTransitItems(4.0), precision: 6);

        layout.SetRoute(route);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void FixedAnchorCreateEdgePorts_GeneratesMultiItemPortsAlongEntireFace()
    {
        var size = new GridCoord3D(4, 1, 2);
        var ports = FixedAnchor.CreateEdgePorts(size, Direction3D.North, PortDirection.Input, FlowChannel.Solid, maxRatePerSecond: 20.0, acceptsMultipleItems: true);

        Assert.Equal(4, ports.Count);
        Assert.All(ports, p =>
        {
            Assert.Equal(Direction3D.North, p.Face);
            Assert.True(p.AcceptsMultipleItems);
            Assert.Equal(0, p.LocalOffset.Z);
        });
    }

    [Fact]
    public void Stage15Preset_OptimizesComputesTransportBomAndRoundTripsV5()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage15PlatformsAndTeleportersPreset();
        session.LoadPreset(preset);

        var report = session.ComputeOptimizationSnapshot(
            preset.DefaultTargetItemId,
            preset.DefaultTargetRate,
            ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid);
        Assert.Single(session.BuildSpace.Platforms);
        Assert.Equal(4, session.BuildSpace.FixedAnchors[0].Ports.Count);

        var bom = TransportBillOfMaterials.Compute(session.ActiveLayout!, session.Catalog);
        Assert.Equal(1, bom.PlatformCount);
        Assert.NotEmpty(bom.Pieces);

        var repo = new JsonProjectRepository();
        string json = repo.Serialize(new ProjectDocument(session.ActiveProfileName, session.Catalog, session.Ruleset, session.BuildSpace, session.ActiveLayout, session.Physics));
        var loaded = repo.Deserialize(json);

        Assert.Single(loaded.BuildSpace.Platforms);
        Assert.Equal(2, loaded.BuildSpace.Platforms[0].FloorY);
        Assert.True(loaded.Catalog.TransportPieces["teleporter_pair"].IsTeleporter);
        Assert.True(loaded.Catalog.TransportPieces["filter_splitter"].IsFilter);
        Assert.Equal(session.ActiveLayout!.Routes.Count, loaded.Layout!.Routes.Count);
    }
}
