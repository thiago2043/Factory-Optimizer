using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class Stage39BeltInputsAndOffsetTests
{
    private static readonly GridCoord3D End = new(1, 0, 0);
    private static readonly PhysicsConfig Physics = new(EnableBallisticArcs: false, FactoryRules:
        [new FactoryRule("box", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always)]);

    private static FactoryLayout Map() => new(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(5, 4, 5)),
        new Voxel3DRuleset("3D", maxHeightY: 4, supportsFreefall: true, requireGroundOrSupport: false), Physics);

    private static WorldPort Place(FactoryLayout layout, string id, GridCoord3D cell, Direction3D face,
        PortDirection direction, bool belt = false)
    {
        var machine = new MachineDef(id, GridCoord3D.One, ports:
            [new PortDef("port", GridCoord3D.Zero, face, direction, isBeltInput: belt)]);
        var instance = new MachineInstance(id, machine, cell);
        layout.AddPlaceable(instance);
        return instance.GetExternalPorts().Single();
    }

    private static TransportPieceDef Box() => new("box", "Caixa", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
        End, [End], connections: new TransportConnections([Direction3D.West],
            [new TransportPort(End, Direction3D.East, 1)], OutputDistribution.RoundRobin), allowedHeadings: [Direction3D.East]);

    private static RoutingResult Route(FactoryLayout layout, WorldPort from, WorldPort to, params TransportPieceDef[] pieces) =>
        new PathFinder3DRouter().RouteAll(layout, [new RouteNetRequest("line", "ore", FlowChannel.Solid, 1, from, to)],
            new RoutingOptions { TransportPieces = pieces, MaxNegotiationIterations = 2, EnableBallisticArcs = false });

    [Theory]
    [InlineData(Direction3D.East)]
    [InlineData(Direction3D.South)]
    [InlineData(Direction3D.West)]
    [InlineData(Direction3D.North)]
    public void EmissionCanCrossWallWithoutAddingOccupiedCells(Direction3D heading)
    {
        var layout = Map();
        var origin = new GridCoord3D(2, 0, 2);
        var from = Place(layout, "src", origin, heading, PortDirection.Output);
        var baseCell = origin.Step(heading);
        var exit = baseCell.Step(Direction3D.Up);
        layout.AddPlaceable(new MachineInstance("wall", new MachineDef("wall", GridCoord3D.One), exit));
        var to = Place(layout, "dst", exit.Step(heading), heading.Opposite(), PortDirection.Input);
        var ramp = new TransportPieceDef("ramp", "Rampa", FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            End, [End], connections: new TransportConnections([Direction3D.West],
                [new TransportPort(End, Direction3D.East, 1, new GridCoord3D(0, 1, 0))]), allowedHeadings: [heading]);
        var result = Route(layout, from, to, ramp);
        Assert.True(result.CongestionResolved);
        var route = Assert.Single(result.Routes);
        var segment = Assert.Single(route.Cells);
        Assert.Equal(baseCell, segment.Cell);
        Assert.Equal(exit, ramp.GetUsedOutput(segment)!.Value.Cell);
        layout.SetRoute(route);
        Assert.Empty(layout.GetRouteIdsAt(exit));
        Assert.DoesNotContain(LayoutValidationPipeline.CreateDefault().Validate(layout, [ramp]).Errors,
            issue => issue.Code == "OFFSET_EXIT_DISCONNECTED");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void ShiftedExitDoesNotKeepDeliveringToOldReceiver(bool shift, int expected)
    {
        var layout = Map();
        var from = Place(layout, "src", GridCoord3D.Zero, Direction3D.East, PortDirection.Output);
        var to = Place(layout, "old", new GridCoord3D(2, 0, 0), Direction3D.West, PortDirection.Input);
        var ramp = new TransportPieceDef("ramp", "Rampa", FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            End, [End], connections: new TransportConnections([Direction3D.West],
                [new TransportPort(End, Direction3D.East)]), allowedHeadings: [Direction3D.East]);
        layout.SetRoute(Assert.Single(Route(layout, from, to, ramp).Routes));
        Place(layout, "new", new GridCoord3D(2, 1, 0), Direction3D.West, PortDirection.Input);
        var current = shift ? new TransportPieceDef("ramp", "Rampa", FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            End, [End], connections: new TransportConnections([Direction3D.West],
                [new TransportPort(End, Direction3D.East, ExitOffset: new GridCoord3D(0, 1, 0))]), allowedHeadings: [Direction3D.East]) : ramp;
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(current);
        catalog.RegisterItem(new ItemDef("ore"));
        var errors = LayoutValidationPipeline.CreateDefault().Validate(layout, [current], catalog).Errors;
        Assert.Equal(shift, errors.Any(e => e.Code == "OFFSET_EXIT_DISCONNECTED"));
        Assert.Equal(expected, Assert.Single(TransportTimeline.Run(layout, catalog, seconds: 1.5).Deliveries).Units);
    }

    [Fact]
    public void OrdinaryFaceDoesNotCapturePreferredDischargeThatRequiresBelt()
    {
        var layout = Map();
        var from = Place(layout, "src", new GridCoord3D(1, 1, 0), Direction3D.Down, PortDirection.Output);
        var target = Place(layout, "dst", new GridCoord3D(3, 0, 1), Direction3D.West, PortDirection.Input);
        var second = new GridCoord3D(1, 0, 1);
        var box = new TransportPieceDef("box", "Caixa", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            End, [End, second], connections: new TransportConnections([Direction3D.Up],
                [new TransportPort(End, Direction3D.East), new TransportPort(second, Direction3D.East)]),
            allowedHeadings: [Direction3D.East]);
        var next = new TransportPieceDef("feed", "Alimentador", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            second, [End, second], connections: new TransportConnections([Direction3D.West],
                [new TransportPort(second, Direction3D.East)],
                BeltInputs: [new TransportPort(second, Direction3D.West)]), allowedHeadings: [Direction3D.East]);
        var result = Route(layout, from, target, box, next);
        Assert.True(result.CongestionResolved);
        Assert.All(Assert.Single(result.Routes).Cells.Where(c => c.PieceId == "box"), c => Assert.Equal(1, c.OutputIndex));
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(0, false, false)]
    [InlineData(1, true, true)]
    [InlineData(1, false, false)]
    [InlineData(2, true, false)]
    public void ContainerRequiresMarkedMachineFaceAndRespectsDropSight(int drop, bool belt, bool succeeds)
    {
        var layout = Map();
        var from = Place(layout, "src", new GridCoord3D(0, 2, 0), Direction3D.East, PortDirection.Output);
        var to = Place(layout, "dst", new GridCoord3D(2, 2 - drop, 0),
            drop == 0 ? Direction3D.West : Direction3D.Up, PortDirection.Input, belt);
        var result = Route(layout, from, to, Box());
        Assert.Equal(succeeds, result.CongestionResolved);
        if (!succeeds) return;
        layout.SetRoute(Assert.Single(result.Routes));
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterTransportPiece(Box());
        Assert.True(Assert.Single(TransportTimeline.Run(layout, catalog).Deliveries).Units > 0);
        layout.RemovePlaceable("dst");
        Place(layout, "dst", to.WorldCell, to.WorldFace, PortDirection.Input);
        var report = LayoutValidationPipeline.CreateDefault().Validate(layout, [Box()], catalog);
        Assert.Contains(report.Errors, issue => issue.Code == "BELT_INPUT_REQUIRED");
        Assert.Equal(0, Assert.Single(TransportTimeline.Run(layout, catalog).Deliveries).Units);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void SidePickupMayDropOneBlockOnlyOntoMarkedMachineTop(bool marked, int expected)
    {
        var layout = Map();
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("part"));
        var line = TransportPieceDef.CreateStraightBelt("line", "Linha", FlowChannel.Solid, 1, 4);
        catalog.RegisterTransportPiece(line);
        var box = new TransportPieceDef("box", "Retirada", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            End, [End], connections: new TransportConnections([Direction3D.West],
                [new TransportPort(End, Direction3D.East, 1)]), bufferCapacity: 1, takeUnitsPerVolume: 1);
        catalog.RegisterTransportPiece(box);
        var machine = new MachineDef("press", GridCoord3D.One,
            ports: [new PortDef("in", GridCoord3D.Zero, Direction3D.Up, PortDirection.Input, isBeltInput: marked)],
            buffers: [new MachineBuffer("slot", 1)], inputPaths: [new MachinePortPath("in", BufferId: "slot")]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, "press", new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["part"] = 1 }, inputPositions: [new RecipePosition("slot", "ore")]));
        layout.AddPlaceable(new MachineInstance("press", machine, new GridCoord3D(1, 0, 2), assignedRecipeId: "make"));
        var source = Place(layout, "src", new GridCoord3D(0, 1, 0), Direction3D.East, PortDirection.Output);
        var target = Place(layout, "dst", new GridCoord3D(2, 1, 0), Direction3D.West, PortDirection.Input);
        layout.SetRoute(new TransportRoute("main", "ore", FlowChannel.Solid, 1, source, target,
            [new TransportCell(new GridCoord3D(1, 1, 0), Direction3D.East, Direction3D.East, FlowChannel.Solid,
                line.SegmentKind, line.Id, PieceOrigin: source.WorldCell, PieceHeading: Direction3D.East)], 1));
        Assert.Equal(expected, SidePickupPlanner.Connect(layout, catalog, catalog.TransportPieces.Values));
        if (marked)
        {
            var pickup = Assert.Single(layout.Routes.Values, r => r.IsSidePickup);
            Assert.True(SidePickupPlanner.IsConnected(layout, pickup, catalog.TransportPieces));
            Assert.True(TransportTimeline.Run(layout, catalog).Deliveries.Single(d => d.RouteId == pickup.NetId).Units > 0);
        }
    }

    [Theory]
    [InlineData(Direction3D.West, true)]
    [InlineData(Direction3D.Up, false)]
    public void BeltFlagBelongsToTheFaceAndSurvivesSaving(Direction3D markedFace, bool accepted)
    {
        var layout = Map();
        var ramp = new TransportPieceDef("ramp", "Rampa", FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            End, [End], connections: new TransportConnections([Direction3D.West, Direction3D.Up],
                [new TransportPort(End, Direction3D.East, 1, new GridCoord3D(0, 1, 0))],
                BeltInputs: [new TransportPort(End, markedFace)]), allowedHeadings: [Direction3D.East]);
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(ramp);
        catalog.RegisterTransportPiece(Box());
        catalog.RegisterMachine(new MachineDef("machine", GridCoord3D.One, ports:
            [new PortDef("belt", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, isBeltInput: true)]));
        var repo = new JsonProjectRepository();
        var doc = repo.Deserialize(repo.Serialize(new ProjectDocument("test", catalog, layout.Ruleset, layout.Space, layout, Physics)));
        var saved = doc.Catalog.TransportPieces["ramp"];
        Assert.True(doc.Catalog.Machines["machine"].Ports.Single().IsBeltInput);
        Assert.Equal(new GridCoord3D(1, 1, 0), saved.Connections!.Outputs[0].ExitCell);
        Assert.Equal(accepted, saved.AcceptsInputAt(GridCoord3D.Zero, Direction3D.South,
            new GridCoord3D(0, 0, 1), Direction3D.North, requireBelt: true));
        var from = Place(layout, "src", GridCoord3D.Zero, Direction3D.East, PortDirection.Output);
        var to = Place(layout, "dst", new GridCoord3D(3, 1, 0), Direction3D.West, PortDirection.Input);
        // Impede a alternativa de usar duas rampas e cair de uma para a outra.
        layout.AddPlaceable(new MachineInstance("wall", new MachineDef("wall", GridCoord3D.One), new GridCoord3D(2, 1, 0)));
        var routing = Route(layout, from, to, Box(), saved);
        Assert.Equal(accepted, routing.CongestionResolved);
        if (accepted) Assert.Equal("box", Assert.Single(routing.Routes).Cells[0].PieceId);
    }
}
