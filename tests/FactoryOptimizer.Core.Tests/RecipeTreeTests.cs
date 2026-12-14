using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class RecipeTreeTests
{
    [Fact]
    public async Task TreeUsesSelectedTagItemsAndDoesNotChangeTheLayout()
    {
        var session = new FactorySession();
        session.CreateNewProject();
        var layout = session.ActiveLayout;
        session.Catalog.RegisterItem(new ItemDef("Oak", unitValue: 2, tags: ["wood"], isRawResource: true));
        session.Catalog.RegisterItem(new ItemDef("Yew", unitValue: 50, tags: ["wood"], isRawResource: true));
        session.Catalog.RegisterItem(new ItemDef("Plank", tags: ["planks"]));
        session.Catalog.RegisterMachine(new MachineDef("Cutter", GridCoord3D.One, speedMultiplier: 2));
        session.Catalog.RegisterRecipe(new RecipeDef("Saw wood", 2, "cutter",
            new Dictionary<string, double> { ["@wood"] = 3 }, new Dictionary<string, double> { ["@planks"] = 2 }));

        var tree = await session.ComputeRecipeTreeAsync(
            new Dictionary<string, double> { ["plank"] = 4 }, ProductionObjective.MinimizeRawCost());
        var nodes = Flatten(tree).ToArray();
        Assert.Contains(nodes, node => node.Text == "2 × Cutter");
        Assert.Contains(nodes, node => node.Text.StartsWith("Oak · 6 un./s"));
        Assert.DoesNotContain(nodes, node => node.IsWarning || node.Text.Contains("Yew"));
        Assert.Same(layout, session.ActiveLayout);
        Assert.Null(session.LastReport);

        session.ApplyOptimizationReport(session.ComputeOptimizationSnapshot("plank", 4, ProductionObjective.MinimizeRawCost()));
        Assert.Contains(session.DescribeOptimization(), node =>
            node.IsWarning && node.Text == "Confira as ligações dos marcadores (@)");
    }

    [Fact]
    public async Task TreeDistinguishesMissingRecipeAndIncompatibleMachineWhileKeepingIngredientRates()
    {
        var session = new FactorySession();
        session.CreateNewProject();
        session.Catalog.RegisterItem(new ItemDef("Motor"));
        session.Catalog.RegisterItem(new ItemDef("Coil"));
        session.Catalog.RegisterItem(new ItemDef("Copper", isRawResource: true));
        session.Catalog.RegisterItem(new ItemDef("Bearing"));
        session.Catalog.RegisterMachine(new MachineDef("Assembler", GridCoord3D.One));
        session.Catalog.RegisterRecipe(new RecipeDef("Build motor", 1, "assembler",
            new Dictionary<string, double> { ["coil"] = 2, ["bearing"] = 1 },
            new Dictionary<string, double> { ["motor"] = 1 }));
        session.Catalog.RegisterRecipe(new RecipeDef("Wind coil", 2, "winder",
            new Dictionary<string, double> { ["copper"] = 3 },
            new Dictionary<string, double> { ["coil"] = 2 }));

        var tree = await session.ComputeRecipeTreeAsync(
            new Dictionary<string, double> { ["motor"] = 4 }, ProductionObjective.MinimizeMachines());
        var nodes = Flatten(tree).ToArray();
        Assert.Contains(nodes, node => node.IsWarning && node.Text == "Bearing · 4 un./s · falta receita");
        Assert.Contains(nodes, node => node.IsWarning && node.Text == "Falta máquina compatível · winder");
        Assert.Contains(nodes, node => node.Text == "Copper · 12 un./s · matéria-prima");
        Assert.DoesNotContain(nodes, node => node.IsWarning && node.Text.Contains("Copper"));
    }

    [Fact]
    public async Task FailedCircularPlanStillShowsItsDependencies()
    {
        var session = new FactorySession();
        session.CreateNewProject();
        session.Catalog.RegisterItem(new ItemDef("A"));
        session.Catalog.RegisterItem(new ItemDef("B"));
        session.Catalog.RegisterMachine(new MachineDef("Processor", GridCoord3D.One));
        session.Catalog.RegisterRecipe(new RecipeDef("A to B", 1, "processor",
            new Dictionary<string, double> { ["a"] = 1 }, new Dictionary<string, double> { ["b"] = 1 }));
        session.Catalog.RegisterRecipe(new RecipeDef("B to A", 1, "processor",
            new Dictionary<string, double> { ["b"] = 1 }, new Dictionary<string, double> { ["a"] = 1 }));

        var targets = new Dictionary<string, double> { ["a"] = 1 };
        var objective = ProductionObjective.MinimizeMachines();
        var planned = await session.ComputeRecipeTreeAsync(targets, objective);
        session.ApplyOptimizationReport(session.ComputeOptimizationSnapshot(targets, objective));
        Assert.Contains(Flatten(planned), node => node.Text == "A · 1 un./s · dependência circular");
        Assert.Contains(Flatten(session.DescribeOptimization()), node => node.Text == "A · 1 un./s · dependência circular");
    }

    [Fact]
    public void ResultShowsPlacedMachinesAndActualConnections()
    {
        var session = new FactorySession();
        session.CreateNewProject(is3D: false);
        session.Catalog.RegisterItem(new ItemDef("Ore"));
        session.Catalog.RegisterItem(new ItemDef("Ingot"));
        session.Catalog.RegisterMachine(new MachineDef("Mine", GridCoord3D.One, ports:
            [new PortDef("output", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid)]));
        session.Catalog.RegisterMachine(new MachineDef("Furnace", GridCoord3D.One, ports:
            [new PortDef("input", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid)]));
        session.Catalog.RegisterRecipe(new RecipeDef("Extract", 1, "mine", null,
            new Dictionary<string, double> { ["ore"] = 2 }));
        session.Catalog.RegisterRecipe(new RecipeDef("Melt", 1, "furnace",
            new Dictionary<string, double> { ["ore"] = 2 }, new Dictionary<string, double> { ["ingot"] = 1 }));
        session.ConfigurePhysics(PhysicsConfig.Default with { AllowDirectCoupling = true });

        var report = session.ComputeOptimizationSnapshot("ingot", 1, ProductionObjective.MinimizeMachines());
        Assert.True(report.IsFullyValid);
        session.ApplyOptimizationReport(report);
        var map = Assert.Single(session.DescribeOptimization(), node => node.Text == "Fábrica no mapa");
        Assert.Contains(Flatten([map]), node => node.Text == "1 × Furnace");
        Assert.Contains(Flatten([map]), node => node.Text == "Ore · 2 un./s" &&
            node.Detail!.Contains("Conexão direta"));
    }

    private static IEnumerable<RecipeTreeNode> Flatten(IEnumerable<RecipeTreeNode> nodes) =>
        nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children ?? [])));
}
