using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class Stage40InternalInputsAndRulesTests
{
    private static FactoryRule Fall(string receiver, int height) =>
        new("@miner", GridCoord3D.Zero, receiver, false, FactoryRuleEffect.SetDropSightHeight,
            FactoryRuleCondition.Always, DropSightHeight: height);

    private static FactoryLayout Plot(params FactoryRule[] rules) => new(
        new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(3, 5, 1)),
        new Voxel3DRuleset("3D", maxHeightY: 5, supportsFreefall: true, requireGroundOrSupport: false),
        new PhysicsConfig(EnableBallisticArcs: false, FactoryRules: rules));

    private static WorldPort Place(FactoryLayout layout, string id, GridCoord3D origin, MachineDef def)
    {
        var machine = new MachineInstance(id, def, origin);
        layout.AddPlaceable(machine);
        return machine.GetExternalPorts().Single();
    }

    private static MachineDef Miner() => new("miner", GridCoord3D.One, tags: ["@miner"], ports:
        [new PortDef("ore", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);

    private static MachineDef Sink() => new("sink", GridCoord3D.One, ports:
        [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)]);

    [Theory]
    [InlineData("subida", 2, 1, Direction3D.Up, true, true, true)]
    [InlineData("descida", 2, 1, Direction3D.Up, true, true, true)]
    [InlineData("descida", 2, 2, Direction3D.Up, true, true, true)]
    [InlineData("subida", 3, 1, Direction3D.Up, true, true, false)]
    [InlineData("subida", 2, 1, Direction3D.North, true, true, false)]
    [InlineData("subida", 2, 1, Direction3D.Up, false, true, false)]
    [InlineData("descida", 2, 1, Direction3D.Up, true, false, false)]
    public void DropCountsToCoveredFaceAndOnlyUsesMatchingException(string id, int height, int roof,
        Direction3D face, bool hasTag, bool exceptionLast, bool expected)
    {
        var general = Fall("*", 1);
        var exception = Fall("@rampa", 2);
        var layout = exceptionLast ? Plot(general, exception) : Plot(exception, general);
        var from = Place(layout, "source", new GridCoord3D(0, height, 0), Miner());
        var to = Place(layout, "target", new GridCoord3D(2, 0, 0), Sink());
        var inlet = new GridCoord3D(1, 0, 0);
        var ramp = new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            inlet, Enumerable.Range(0, roof + 1).Select(y => inlet.Step(Direction3D.Up, y)),
            connections: new TransportConnections([], [new TransportPort(inlet, Direction3D.East)],
                InputPorts: [new TransportPort(inlet, face)]),
            allowedHeadings: [Direction3D.East], tags: hasTag ? ["@rampa"] : []);
        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, [new RouteNetRequest("ore", "ore", FlowChannel.Solid, 1, from, to)],
            new RoutingOptions { TransportPieces = [ramp], EnableBallisticArcs = false, MaxNegotiationIterations = 2 });
        Assert.Equal(expected, result.CongestionResolved);
        if (!expected) return;

        var route = Assert.Single(result.Routes);
        Assert.All(route.Cells.Where(cell => cell.PieceId == id), cell =>
        {
            Assert.Equal(inlet, cell.PieceEntryCell);
            Assert.Equal(Direction3D.Down, cell.PieceEntryDirection);
        });
        Assert.DoesNotContain(route.Cells, c => c.PieceId is null && c.Cell.Y <= roof);
        layout.SetRoute(route);

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterMachine(Miner());
        catalog.RegisterMachine(Sink());
        catalog.RegisterTransportPiece(ramp);
        var repository = new JsonProjectRepository();
        var reopened = repository.Deserialize(repository.Serialize(
            new ProjectDocument("Rampas", catalog, layout.Ruleset, layout.Space, layout, layout.Physics)));
        Assert.Contains("@rampa", reopened.Catalog.TransportPieces[id].Tags.Values);
        var validator = LayoutValidationPipeline.CreateDefault();
        Assert.DoesNotContain(validator.Validate(reopened.Layout!, [ramp], reopened.Catalog).Errors,
            e => e.Code == "OUTPUT_DROP_SIGHT_EXCEEDED");
        Assert.True(Assert.Single(TransportTimeline.Run(reopened.Layout!, reopened.Catalog).Deliveries).Units > 0);

        var lessSight = Plot(exception, general);
        foreach (var element in layout.Placeables.Values) lessSight.AddPlaceable(element);
        lessSight.SetRoute(route);
        Assert.Contains(validator.Validate(lessSight, [ramp], catalog).Errors, e => e.Code == "OUTPUT_DROP_SIGHT_EXCEEDED");
        Assert.Equal(0, Assert.Single(TransportTimeline.Run(lessSight, catalog).Deliveries).Units);
    }

    [Theory]
    [InlineData(Direction3D.Up, true)]
    [InlineData(Direction3D.West, false)]
    public void DropsThroughReceiverBodyOnlyIntoItsUpwardFace(Direction3D face, bool expected)
    {
        var layout = Plot(Fall("*", 1), Fall("@receiver", 2));
        var from = Place(layout, "source", new GridCoord3D(0, 2, 0), Miner());
        var to = Place(layout, "machine", new GridCoord3D(1, 0, 0), new MachineDef("receiver", new GridCoord3D(1, 3, 1),
            tags: ["@receiver"], ports: [new PortDef("in", GridCoord3D.Zero, face, PortDirection.Input)]));
        var result = new PathFinder3DRouter().RouteAll(layout, [new RouteNetRequest("ore", "ore", FlowChannel.Solid, 1, from, to)],
            new RoutingOptions { EnableBallisticArcs = false, MaxNegotiationIterations = 2 });
        Assert.Equal(expected, result.CongestionResolved);
        if (expected)
        {
            Assert.True(Assert.Single(result.Routes).IsDirectCoupling);
            Assert.Equal(GridCoord3D.Zero.Step(Direction3D.East), to.WorldCell);
        }
    }

    [Fact]
    public void SpatialRuleMatchesTagsOnBothTransportPieces()
    {
        var rule = new FactoryRule("@sender", GridCoord3D.One with { X = 0, Y = 0 }, "@neighbor", true,
            FactoryRuleEffect.BlockTransfer, FactoryRuleCondition.RelativeElement);
        var layout = Plot(rule);
        var sender = new TransportPieceDef("sender", "Emissor", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, [GridCoord3D.Zero], tags: ["@sender"]);
        var neighbor = new TransportPieceDef("receiver", "Vizinho", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, [GridCoord3D.Zero], tags: ["@neighbor"]);
        var pieces = new[] { sender, neighbor }.ToDictionary(p => p.Id);
        var other = new TransportCell(new GridCoord3D(0, 0, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            neighbor.SegmentKind, neighbor.Id);
        Assert.True(TransportTopology.IsTransferBlocked(layout, sender.Id, GridCoord3D.Zero, Direction3D.East,
            cell => cell == other.Cell ? [other] : [], pieces: pieces));
    }
}
