using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage37MinimumProductionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MinimumRequiresBothMachinesToDeliverRecipeOutputs(bool connectSecondInput)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", isRawResource: true));
        catalog.RegisterItem(new ItemDef("product", unitValue: 10));
        var machine = new MachineDef("assembler", GridCoord3D.One, ports:
        [
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
        ]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, machine.Id,
            new Dictionary<string, double> { ["ore"] = 1 }, new Dictionary<string, double> { ["product"] = 1 }));
        var rules = new Grid2DRuleset();
        var plot = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(3, 1, 2));
        var sourcePort = new PortDef("send", GridCoord3D.Zero, Direction3D.East, PortDirection.Output);
        var salePort = new PortDef("sell", GridCoord3D.Zero, Direction3D.West, PortDirection.Input);
        var sources = Enumerable.Range(0, 2).Select(row => new FixedAnchor($"source-{row}", "Source",
            FixedAnchorKind.InputSource, new GridCoord3D(0, 0, row), GridCoord3D.One, [sourcePort])).ToArray();
        var stores = Enumerable.Range(0, 2).Select(row => new FixedAnchor($"sell-{row}", "Sale",
            FixedAnchorKind.SellZone, new GridCoord3D(2, 0, row), GridCoord3D.One, [salePort])).ToArray();
        var space = new BuildSpace([plot], fixedAnchors: sources.Concat(stores));
        var physics = PhysicsConfig.Default with { AllowDirectCoupling = true };
        var layout = new FactoryLayout(space, rules, physics);
        for (int row = 0; row < 2; row++)
        {
            var placed = new MachineInstance($"assembler-{row}", machine, new GridCoord3D(1, 0, row), assignedRecipeId: "make");
            layout.AddPlaceable(placed);
            var ports = placed.GetExternalPorts();
            if (row == 0 || connectSecondInput)
                layout.SetRoute(new TransportRoute($"raw-{row}", "ore", FlowChannel.Solid, 1,
                    sources[row].GetExternalPorts().Single(), ports[0], [], 0, isDirectCoupling: true));
            layout.SetRoute(new TransportRoute($"product-{row}", "product", FlowChannel.Solid, 1,
                ports[1], stores[row].GetExternalPorts().Single(), [], 0, isDirectCoupling: true));
        }

        var minimum = new ActiveMachineMinimum("assembler", 2);
        var repository = new JsonProjectRepository();
        var project = repository.Deserialize(repository.Serialize(new ProjectDocument("Minimum", catalog, rules, space, layout, physics)
        {
            MinimumActiveMachines = [minimum]
        }));
        Assert.Equal(minimum, Assert.Single(project.MinimumActiveMachines));

        var optimizer = new PlotProfitOptimizer(routingSolver: new RejectNewRoutes());
        var report = optimizer.OptimizeForMaxProfit(project.Catalog,
            new PlotProfitRequest(focusItemId: "product") { MinimumActiveMachines = project.MinimumActiveMachines },
            project.BuildSpace, project.Ruleset, new PlacementOptions { UseRepeatableModules = false },
            physicsConfig: project.Physics, existingLayout: project.Layout);
        Assert.Equal(connectSecondInput, report.IsFeasible);
        if (connectSecondInput)
        {
            Assert.Equal(minimum, Assert.Single(report.VerifiedActiveMachines));
            Assert.Equal(2, report.SoldItemsPerSecond["product"], 6);
        }
        else Assert.Null(report.Layout);
    }

    private sealed class RejectNewRoutes : IRoutingSolver
    {
        public RoutingResult RouteAll(FactoryLayout layout, IReadOnlyList<RouteNetRequest> nets, RoutingOptions? options = null) =>
            new(0, 0, [], nets.Select(net => net.NetId).ToArray());
    }
}
