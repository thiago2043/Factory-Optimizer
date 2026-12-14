using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage30DropSightSixtyMinersAndPostValRepairTests
{
    private static TransportPieceDef CreateContainer(string id, int stackSize, int bufferCapacity, int takeUnits)
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= 2; x++)
        for (int y = 0; y <= 1; y++)
        for (int z = 0; z <= 1; z++)
            cells.Add(new GridCoord3D(x, y, z));

        var conn = new TransportConnections(
            InputFaces: [Direction3D.West, Direction3D.North, Direction3D.South, Direction3D.Up],
            Outputs:
            [
                new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1),
                new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1)
            ],
            Distribution: OutputDistribution.RoundRobin,
            InputPorts: null,
            AllExternalInputs: false);

        return new TransportPieceDef(
            id: id, displayName: id, channel: FlowChannel.Solid, segmentKind: TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: new GridCoord3D(2, 1, 0), sweptLocalCells: cells,
            maxRatePerSecond: 1.33, routingCost: 1.0, connections: conn,
            stackSize: stackSize, bufferCapacity: bufferCapacity, takeUnitsPerVolume: takeUnits);
    }

    private static TransportPieceDef CreateBelt(string id, int length)
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= length; x++)
        for (int z = 0; z <= 1; z++)
            cells.Add(new GridCoord3D(x, 0, z));

        var conn = new TransportConnections(
            InputFaces: [],
            Outputs:
            [
                new TransportPort(new GridCoord3D(length, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
                new TransportPort(new GridCoord3D(length, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
            ],
            Distribution: OutputDistribution.FirstCompatible,
            InputPorts: null,
            AllExternalInputs: true);

        return new TransportPieceDef(
            id: id, displayName: id, channel: FlowChannel.Solid, segmentKind: TransportSegmentKind.BeltOrPipe,
            exitLocalOffset: new GridCoord3D(length, 0, 0), sweptLocalCells: cells,
            maxRatePerSecond: 4.0, routingCost: 1.0, connections: conn);
    }

    [Fact]
    public void DropSightOneMines_WithWideBeltsAndContainers_Staggers60MinesWithBeltCorridors()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("copper ore", "copper ore", unitValue: 45));
        catalog.RegisterItem(new ItemDef("copper ingot", "copper ingot", unitValue: 85));
        catalog.RegisterItem(new ItemDef("copper wire", "copper wire", unitValue: 225));

        catalog.RegisterTransportPiece(CreateBelt("esteira 2x1", 1));
        catalog.RegisterTransportPiece(CreateBelt("esteira 2x3", 3));
        catalog.RegisterTransportPiece(CreateContainer("limit container", 1, 1, 1));
        catalog.RegisterTransportPiece(CreateContainer("stack container", 5, 100, 0));

        var mineDef = new MachineDef("copper mine advanced", new GridCoord3D(5, 5, 5), speedMultiplier: 2,
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);
        var procPorts = new[]
        {
            new PortDef("out-1", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true, maxDropSightHeight: 9),
            new PortDef("out-2", new GridCoord3D(4, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true, maxDropSightHeight: 9),
            new PortDef("in-w0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
            new PortDef("in-w1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
            new PortDef("in-top0", new GridCoord3D(0, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
            new PortDef("in-top1", new GridCoord3D(1, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
            new PortDef("in-top2", new GridCoord3D(2, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
            new PortDef("in-top3", new GridCoord3D(3, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true)
        };
        var furnaceDef = new MachineDef("furnace", new GridCoord3D(5, 2, 3), speedMultiplier: 1,
            ports: procPorts, outputPriority: ["out-2", "out-1"]);
        var extruderDef = new MachineDef("extruder", new GridCoord3D(5, 2, 6), speedMultiplier: 1,
            ports: procPorts, outputPriority: ["out-2", "out-1"]);

        catalog.RegisterMachine(mineDef);
        catalog.RegisterMachine(furnaceDef);
        catalog.RegisterMachine(extruderDef);

        catalog.RegisterRecipe(new RecipeDef("copper ore", 10.0, "copper mine advanced", null,
            new Dictionary<string, double> { ["copper ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper ingot craft", 0.05, "furnace",
            new Dictionary<string, double> { ["copper ore"] = 1 },
            new Dictionary<string, double> { ["copper ingot"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper wire craft", 0.05, "extruder",
            new Dictionary<string, double> { ["copper ingot"] = 1 },
            new Dictionary<string, double> { ["copper wire"] = 1 }));

        var sz = new GridCoord3D(3, 1, 3);
        var szPorts = FixedAnchor.CreateEdgePorts(sz, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, idPrefix: "up")
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.West, PortDirection.Input, idPrefix: "w"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.East, PortDirection.Input, idPrefix: "e"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.North, PortDirection.Input, idPrefix: "n"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.South, PortDirection.Input, idPrefix: "s"))
            .ToList();
        var sellZone = new FixedAnchor("sellzone", "sellzone", FixedAnchorKind.SellZone, new GridCoord3D(1, 0, 10), sz, szPorts,
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
            autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))], fixedAnchors: [sellZone]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false);

        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["copper wire"] = 12.0 }));
        Assert.True(plan.IsMathematicallyOptimal);

        var placement = new TopologicalPackingPlacer().Place(catalog, plan, space, rules, new PlacementOptions { UseRepeatableModules = true });
        Assert.True(placement.AllPlaced);

        var mines = placement.Layout.Placeables.Values.OfType<MachineInstance>().Where(m => m.Definition.Id == "copper mine advanced").ToList();
        Assert.Equal(60, mines.Count);

        // Todas as 60 mineradoras devem ter espaco de 2 celulas livre na frente da porta de saida para encostar esteira 2x3
        foreach (var mine in mines)
        {
            var outPort = mine.GetExternalPorts().Single();
            var c1 = outPort.ExternalNeighborCell;
            var c2 = outPort.WorldCell.Step(outPort.WorldFace, 2);
            Assert.True(space.Contains(c1) && !placement.Layout.IsCellOccupiedByPlaceable(c1));
            Assert.True(space.Contains(c2) && !placement.Layout.IsCellOccupiedByPlaceable(c2));
        }
    }
}