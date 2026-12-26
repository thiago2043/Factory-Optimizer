using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Math;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage36OptimizerAndEditingTests
{
    [Theory]
    [InlineData("@metal")]
    [InlineData("iron / gold")]
    public void SelectorTargetRoutesTheConcreteProduct(string target)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("iron", tags: ["@metal"]));
        catalog.RegisterItem(new ItemDef("gold", tags: ["@metal"]));
        catalog.RegisterMachine(new MachineDef("miner", GridCoord3D.One,
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]));
        catalog.RegisterRecipe(new RecipeDef("extract", 1, "miner", null,
            new Dictionary<string, double> { ["iron"] = 1 }));

        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { [target] = 1 },
                rawSupplyLimits: new Dictionary<string, double> { ["gold"] = 0 }));

        Assert.True(plan.IsMathematicallyOptimal, plan.Message);
        var flow = Assert.Single(plan.FlowRequirements);
        Assert.Equal("iron", flow.ItemId);
        Assert.Equal("extract", flow.SourceId);
        Assert.StartsWith("TARGET:", flow.TargetId);
        Assert.Equal(1, flow.RatePerSecond);
    }

    [Fact]
    public void SharedLooseFluidRoutesCannotExceedPieceCapacity()
    {
        var session = new FactorySession();
        session.CreateNewProject();
        var layout = new FactoryLayout(session.BuildSpace, session.Ruleset);
        var pipe = TransportPieceDef.CreateStraightBelt("pipe", "Tubo", FlowChannel.Fluid, 1, 2);
        var source = new WorldPort(new PortDef("out", GridCoord3D.Zero, Direction3D.East,
            PortDirection.Output, FlowChannel.Fluid), GridCoord3D.Zero, Direction3D.East);
        var target = new WorldPort(new PortDef("in", GridCoord3D.Zero, Direction3D.West,
            PortDirection.Input, FlowChannel.Fluid), new GridCoord3D(2, 0, 0), Direction3D.West);
        var cell = new GridCoord3D(1, 0, 0);
        var segments = new[] { new TransportCell(cell, Direction3D.East, Direction3D.East, FlowChannel.Fluid,
            TransportSegmentKind.BeltOrPipe, pipe.Id, PieceOrigin: GridCoord3D.Zero, PieceHeading: Direction3D.East) };
        layout.SetRoute(new TransportRoute("water-a", "water", FlowChannel.Fluid, 1.5, source, target, segments, 1));
        layout.SetRoute(new TransportRoute("water-b", "water", FlowChannel.Fluid, 1.5, source, target, segments, 1));

        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout, [pipe]).Errors,
            issue => issue.Code == "TRANSPORT_CAPACITY");
    }

    [Fact]
    public void WirelessChannelRoutesBetweenCompatibleNonAdjacentPorts()
    {
        var session = new FactorySession();
        session.CreateNewProject(is3D: false);
        var catalog = session.Catalog;
        catalog.RegisterChannel(new ChannelDef("wireless-energy", isWireless: true));
        catalog.RegisterItem(new ItemDef("energy", customChannelId: "wireless-energy"));
        var source = new MachineDef("generator", GridCoord3D.One,
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, customChannelId: "wireless-energy")]);
        var receiver = new MachineDef("receiver", GridCoord3D.One,
            ports: [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, customChannelId: "wireless-energy")]);
        catalog.RegisterMachine(source);
        catalog.RegisterMachine(receiver);
        var layout = new FactoryLayout(session.BuildSpace, session.Ruleset, session.Physics);
        var generator = new MachineInstance("generator-1", source, GridCoord3D.Zero);
        var consumer = new MachineInstance("receiver-1", receiver, new GridCoord3D(6, 0, 0));
        layout.AddPlaceable(generator);
        layout.AddPlaceable(consumer);
        var net = new RouteNetRequest("power", "energy", FlowChannel.Solid, 2, generator.GetExternalPorts()[0],
            consumer.GetExternalPorts()[0], CustomChannelId: "wireless-energy");
        var options = session.BuildDefaultRoutingOptions() with { AllowDirectCoupling = false };

        var result = new PathFinder3DRouter().RouteAll(layout, [net], options);
        var link = Assert.Single(result.Routes);
        Assert.True(link.IsWirelessLink);
        layout.SetRoute(link);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout, [], catalog).IsValid);
        Assert.Equal(0, layout.OccupiedRouteCells);

        layout.Physics = session.Physics with
        {
            FactoryRules = [new FactoryRule("generator", GridCoord3D.Zero, "*", true,
                FactoryRuleEffect.BlockTransfer, FactoryRuleCondition.Always)]
        };
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout, [], catalog).Errors,
            error => error.Code == "FACTORY_TRANSFER_RULE");
        Assert.Contains(net.NetId, new PathFinder3DRouter().RouteAll(layout, [net], options).FailedNetIds);
        layout.Physics = session.Physics;

        catalog.RegisterChannel(new ChannelDef("wireless-energy"));
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout, [], catalog).Errors,
            error => error.Code == "TRANSPORT_NOT_REGISTERED");
    }

    [Theory]
    [InlineData(1e-12)]
    [InlineData(1e15)]
    public void SimplexScalesExtremeButEquivalentCapacityRows(double scale)
    {
        var program = new LinearProgram(OptimizationSense.Maximize);
        int variable = program.AddVariable("sales", 1e15);
        program.AddConstraint("capacity", new Dictionary<int, double> { [variable] = scale },
            ConstraintSense.LessOrEqual, 4 * scale);

        var result = new TwoPhaseSimplexSolver().Solve(program);

        Assert.Equal(SimplexStatus.Optimal, result.Status);
        Assert.Equal(4, result.VariableValues[variable], 6);
        Assert.Equal(4e15, result.ObjectiveValue);
    }

    [Fact]
    public void MachineMovesRejectCollisionAndAnchorMovesCanBeUndone()
    {
        var session = new FactorySession();
        session.CreateNewProject(is3D: false);
        session.UpsertMachine(new MachineDef("machine", GridCoord3D.One));
        Assert.True(session.TryPlaceManualMachine("machine", new GridCoord3D(2, 0, 2)));
        Assert.True(session.TryPlaceManualMachine("machine", new GridCoord3D(3, 0, 2)));
        Assert.False(session.TryMoveSelected(new GridCoord3D(-1, 0, 0)));
        Assert.Equal(new GridCoord3D(3, 0, 2), session.ActiveLayout!.Placeables[session.SelectedEntityId!].Origin);

        var anchor = new FixedAnchor("sale", "Venda", FixedAnchorKind.SellZone, new GridCoord3D(6, 0, 2), GridCoord3D.One);
        session.UpsertFixedAnchor(anchor);
        Assert.True(session.TryMoveAnchor(anchor.InstanceId, new GridCoord3D(1, 0, 0)));
        Assert.Equal(new GridCoord3D(7, 0, 2), Assert.Single(session.BuildSpace.FixedAnchors).Origin);
        Assert.True(session.Undo());
        Assert.Equal(anchor.Origin, Assert.Single(session.BuildSpace.FixedAnchors).Origin);
        Assert.True(session.Redo());
        Assert.Equal(new GridCoord3D(7, 0, 2), Assert.Single(session.ActiveLayout.Space.FixedAnchors).Origin);
    }

    [Fact]
    public void DeletingAReferencedItemPreservesTheCatalog()
    {
        var session = new FactorySession();
        session.CreateNewProject();
        session.UpsertItem(new ItemDef("ore"));
        session.UpsertRecipe(new RecipeDef("process", 1, "machine",
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["plate"] = 1 }));

        Assert.False(session.DeleteItem("ore"));
        Assert.Contains("ore", session.Catalog.Items.Keys);
        Assert.True(session.DeleteRecipe("process"));
        Assert.True(session.DeleteItem("ore"));
    }

    [Fact]
    public void ProjectRejectsAnUnknownFutureVersion()
    {
        var repository = new JsonProjectRepository();
        Assert.Throws<InvalidDataException>(() => repository.Deserialize("""{"schemaVersion":99}"""));
    }
}
