using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class MachineOutputPriorityTests
{
    [Theory]
    [InlineData(false, false, "second")]
    [InlineData(true, false, null)]
    [InlineData(true, true, "second")]
    public void BypassKeepsItsFirstCompatibleOutputEvenIfTheReceiverIsSaturated(
        bool hasFirstReceiver, bool rejectsOre, string? expected)
    {
        var machine = CreateProducer();
        var layout = CreateLayout();
        layout.AddPlaceable(machine);
        if (hasFirstReceiver) layout.AddPlaceable(CreateReceiver("first-receiver", 0, rejectsOre, maxRate: 0.25));
        var second = CreateReceiver("second-receiver", 1);
        layout.AddPlaceable(second);
        var source = new PortDef("supply", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
            .ToWorldPort(new GridCoord3D(1, 0, 0), GridCoord3D.One, 0);

        var result = new PathFinder3DRouter().RouteAll(layout,
            [new RouteNetRequest("bypass", "ore", FlowChannel.Solid, 1, source, second.GetExternalPorts().Single())]);

        Assert.Equal(expected is not null, result.CongestionResolved);
        if (expected is not null)
            Assert.Equal(expected, Assert.Single(Assert.Single(result.Routes).Cells).MachineExitPortId);
    }

    [Fact]
    public void AddingACompatibleReceiverInvalidatesTheOldBypassAndSelectsTheFirstOutput()
    {
        var layout = CreateLayout();
        layout.AddPlaceable(CreateProducer());
        var second = CreateReceiver("second-receiver", 1);
        layout.AddPlaceable(second);
        var source = new PortDef("supply", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
            .ToWorldPort(new GridCoord3D(1, 0, 0), GridCoord3D.One, 0);
        var net = new RouteNetRequest("bypass", "ore", FlowChannel.Solid, 1, source, second.GetExternalPorts().Single());
        var router = new PathFinder3DRouter();
        var oldRoute = Assert.Single(router.RouteAll(layout, [net]).Routes);
        layout.SetRoute(oldRoute);

        var first = CreateReceiver("first-receiver", 0);
        layout.AddPlaceable(first);
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout, []).Errors, issue => issue.Code == "MACHINE_OUTPUT_PRIORITY");
        var result = router.RouteAll(layout, [net with { TargetPort = first.GetExternalPorts().Single() }]);
        Assert.True(result.CongestionResolved);
        Assert.Equal("first", Assert.Single(Assert.Single(result.Routes).Cells).MachineExitPortId);
    }

    [Theory]
    [InlineData(0, "first")]
    [InlineData(2, "second")]
    public void FactoryRuleReordersProductionAndBypassOnTheSameRotatedMachine(int rotation, string preferredId)
    {
        var physics = new PhysicsConfig(FactoryRules:
            [new FactoryRule("producer", GridCoord3D.Zero, "", false, FactoryRuleEffect.ReverseOutputPriority,
                FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West])]);
        CheckMachineRouting(rotation, preferredId, physics);
    }

    [Theory]
    [InlineData(0, "second")]
    [InlineData(1, "second")]
    [InlineData(2, "first")]
    [InlineData(3, "first")]
    public void RotatedMachineAndBypassRespectSideRegardlessOfRegistrationOrder(int rotation, string preferredId)
    {
        CheckMachineRouting(rotation, preferredId, ConfiguredTransportTests.DirectionalPriority);
        CheckMachineRouting(rotation, preferredId, ConfiguredTransportTests.DirectionalPriority, reverseOrder: true);
    }

    private static void CheckMachineRouting(int rotation, string preferredId, PhysicsConfig physics, bool reverseOrder = false)
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 8)), new Grid2DRuleset(), physics);
        var machine = new MachineInstance("oriented", CreateProducer(reverseOrder).Definition, new GridCoord3D(4, 0, 4), rotation, "extract");
        layout.AddPlaceable(machine);
        var ports = machine.GetExternalPorts();
        var input = ports.Single(port => port.Definition.Id == "in");
        var supply = new PortDef("supply", GridCoord3D.Zero, input.WorldFace.Opposite(), PortDirection.Output)
            .ToWorldPort(input.ExternalNeighborCell, GridCoord3D.One, 0);
        var outputs = ports.Where(port => port.Definition.Direction == PortDirection.Output).ToArray();
        var receivers = outputs.Select(port =>
        {
            var receiver = new MachineDef("receiver", GridCoord3D.One, ports:
                [new PortDef("in", GridCoord3D.Zero, port.WorldFace.Opposite(), PortDirection.Input)]);
            return new MachineInstance($"load-{port.Definition.Id}", receiver, port.ExternalNeighborCell, assignedRecipeId: "process");
        }).ToArray();
        foreach (var receiver in receivers) layout.AddPlaceable(receiver);
        var target = receivers.Single(receiver => receiver.InstanceId == $"load-{preferredId}").GetExternalPorts().Single();
        var router = new PathFinder3DRouter();
        var bypass = router.RouteAll(layout, [new RouteNetRequest("bypass", "ore", FlowChannel.Solid, 1, supply, target)]);
        Assert.True(bypass.CongestionResolved);
        Assert.Equal(preferredId, Assert.Single(Assert.Single(bypass.Routes).Cells).MachineExitPortId);

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        catalog.RegisterMachine(machine.Definition);
        catalog.RegisterMachine(receivers[0].Definition);
        catalog.RegisterRecipe(new RecipeDef("extract", 1, machine.Definition.Id, null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("process", 1, "receiver",
            new Dictionary<string, double> { ["ore"] = 1 }, new Dictionary<string, double> { ["product"] = 1 }));
        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 1 }));
        var (nets, notes) = FlowPortMatcher.BuildRouteNets(catalog, plan, new Dictionary<string, IReadOnlyList<MachineInstance>>
        {
            ["extract"] = [machine], ["process"] = [receivers.Single(receiver => receiver.InstanceId == $"load-{preferredId}")]
        }, layout: layout);
        Assert.Empty(notes);
        Assert.Equal(preferredId, Assert.Single(nets).SourcePortOptions![0].Definition.Id);
        var production = router.RouteAll(layout, nets);
        Assert.True(production.CongestionResolved);
        Assert.Equal(preferredId, Assert.Single(production.Routes).SourcePort.Definition.Id);
    }

    [Theory]
    [InlineData(false, false, "second", false)]
    [InlineData(true, false, null, false)]
    [InlineData(true, true, "second", false)]
    [InlineData(true, false, "second", true)]
    public void ProductionUsesOnePriorityGroupAndRecipeCanSelectAFixedOutput(
        bool hasFirstReceiver, bool rejectsOre, string? expected, bool fixedRecipeOutput)
    {
        var machine = CreateProducer();
        var second = CreateReceiver("second-receiver", 1, recipeId: "process");
        var layout = CreateLayout();
        layout.AddPlaceable(machine);
        layout.AddPlaceable(second);
        if (hasFirstReceiver) layout.AddPlaceable(CreateReceiver("first-receiver", 0, rejectsOre, maxRate: 0.25));

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        catalog.RegisterMachine(machine.Definition);
        catalog.RegisterMachine(second.Definition);
        catalog.RegisterRecipe(new RecipeDef("extract", 1, machine.Definition.Id, null, new Dictionary<string, double> { ["ore"] = 1 },
            outputPorts: fixedRecipeOutput ? new Dictionary<string, string> { ["ore"] = "second" } : null));
        catalog.RegisterRecipe(new RecipeDef("process", 1, second.Definition.Id,
            new Dictionary<string, double> { ["ore"] = 1 }, new Dictionary<string, double> { ["product"] = 1 }));
        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 1 }));
        Assert.True(plan.IsMathematicallyOptimal);

        var (nets, notes) = FlowPortMatcher.BuildRouteNets(catalog, plan, new Dictionary<string, IReadOnlyList<MachineInstance>>
        {
            ["extract"] = [machine], ["process"] = [second]
        }, layout: layout);
        Assert.Empty(notes);
        var net = Assert.Single(nets);
        if (fixedRecipeOutput) Assert.Null(net.SourcePortOptions);
        else Assert.Equal(new[] { "first", "second" }, net.SourcePortOptions!.Select(port => port.Definition.Id));

        var result = new PathFinder3DRouter().RouteAll(layout, nets);
        Assert.Equal(expected is not null, result.CongestionResolved);
        if (expected is not null)
        {
            var route = Assert.Single(result.Routes);
            Assert.Equal(expected, route.SourcePort.Definition.Id);
            layout.SetRoute(route);
            Assert.DoesNotContain(LayoutValidationPipeline.CreateDefault().Validate(layout, [], catalog).Errors,
                issue => issue.Code == "MACHINE_OUTPUT_PRIORITY");
        }
    }

    [Fact]
    public void ProjectRoundTripPreservesPriorityAndBothCatalogColors()
    {
        var machine = CreateProducer();
        var layout = CreateLayout();
        var catalog = new FactoryCatalog();
        catalog.RegisterMachine(machine.Definition);
        catalog.RegisterTransportPiece(new TransportPieceDef("belt", "Esteira", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(1, 0, 0), [new GridCoord3D(1, 0, 0)], colorHex: "0cdab9"));
        catalog.RegisterTransportPiece(TransportPieceDef.CreateStraightBelt("default", "Automática", FlowChannel.Solid, 1));
        var repository = new JsonProjectRepository();

        var restored = repository.Deserialize(repository.Serialize(new ProjectDocument("Cores", catalog, layout.Ruleset, layout.Space)));

        var restoredMachine = restored.Catalog.Machines[machine.Definition.Id];
        Assert.Equal(new[] { "first", "second" }, restoredMachine.OutputPriority);
        Assert.True(restoredMachine.InputPaths["in"].UseOutputPriority);
        Assert.Equal("#A01020", restoredMachine.ColorHex);
        Assert.Equal("#0CDAB9", restored.Catalog.TransportPieces["belt"].ColorHex);
        Assert.Null(restored.Catalog.TransportPieces["default"].ColorHex);
    }

    private static FactoryLayout CreateLayout() =>
        new(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(6, 1, 2)), new Grid2DRuleset());

    private static MachineInstance CreateProducer(bool reverseOrder = false)
    {
        var definition = new MachineDef("producer", new GridCoord3D(1, 1, 2), ports:
        [
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
            new PortDef("second", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output),
            new PortDef("first", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
        ], inputPaths: [new MachinePortPath("in", UseOutputPriority: true)],
            outputPriority: reverseOrder ? ["second", "first"] : ["first", "second"], colorHex: "#a01020");
        return new MachineInstance("producer-1", definition, new GridCoord3D(2, 0, 0), assignedRecipeId: "extract");
    }

    private static MachineInstance CreateReceiver(string id, int z, bool rejectsOre = false, double maxRate = 2, string? recipeId = null)
    {
        var filter = rejectsOre ? new TagFilter(["wood"], null) : null;
        var definition = new MachineDef(id, GridCoord3D.One, ports:
            [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, itemFilter: filter, maxRatePerSecond: maxRate)]);
        return new MachineInstance(id, definition, new GridCoord3D(3, 0, z), assignedRecipeId: recipeId);
    }
}
