using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage26MultiTagAndMultiIdRecipeTests
{
    [Fact]
    public void MachineReference_SupportsMultipleIdsTagsAndAndComposition()
    {
        var mineBasic = new MachineDef("diamond mine basic", GridCoord3D.One, speedMultiplier: 1, tags: ["@miner", "@basic"]);
        var mineAdv   = new MachineDef("diamond mine advanced", GridCoord3D.One, speedMultiplier: 2, tags: ["@miner", "@advanced"]);
        var otherMine = new MachineDef("copper mine basic", GridCoord3D.One, speedMultiplier: 1, tags: ["@miner", "@basic"]);

        var byMultiId = new RecipeDef("diamond", 10.0, "diamond mine basic, diamond mine advanced",
            inputs: null, outputs: new Dictionary<string, double> { ["diamond"] = 1 });

        Assert.Equal("diamond mine basic, diamond mine advanced", byMultiId.MachineReference);
        Assert.True(byMultiId.CanRunIn(mineBasic));
        Assert.True(byMultiId.CanRunIn(mineAdv));
        Assert.False(byMultiId.CanRunIn(otherMine));

        var byAndTag = new RecipeDef("adv-only", 5.0, "@miner & @advanced",
            inputs: null, outputs: new Dictionary<string, double> { ["diamond"] = 1 });
        Assert.False(byAndTag.CanRunIn(mineBasic));
        Assert.True(byAndTag.CanRunIn(mineAdv));
        Assert.False(byAndTag.CanRunIn(otherMine));

        var byMixed = new RecipeDef("mixed", 5.0, "@advanced, copper mine basic",
            inputs: null, outputs: new Dictionary<string, double> { ["diamond"] = 1 });
        Assert.False(byMixed.CanRunIn(mineBasic));
        Assert.True(byMixed.CanRunIn(mineAdv));
        Assert.True(byMixed.CanRunIn(otherMine));
    }

    [Fact]
    public void RecipeInput_SupportsMultipleTagsOrIds_InSimplexAndProfitOptimizer()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("wood", "wood", unitValue: 10, tags: ["@t1_wood"]));
        catalog.RegisterItem(new ItemDef("superwood", "superwood", unitValue: 20, tags: ["@t3_wood"]));
        catalog.RegisterItem(new ItemDef("charcoal", "charcoal", unitValue: 100));

        var farmA = new MachineDef("farm a", GridCoord3D.One, speedMultiplier: 1,
            ports: [new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var farmB = new MachineDef("farm b", GridCoord3D.One, speedMultiplier: 2,
            ports: [new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var kiln = new MachineDef("kiln", GridCoord3D.One, speedMultiplier: 1,
            ports:
            [
                new PortDef("in-1", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
                new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
            ],
            buffers: [new MachineBuffer("slot1", 1)],
            inputPaths: [new MachinePortPath("in-1", BufferId: "slot1")]);
        catalog.RegisterMachine(farmA);
        catalog.RegisterMachine(farmB);
        catalog.RegisterMachine(kiln);

        catalog.RegisterRecipe(new RecipeDef("cut wood", 2.0, "farm a, farm b",
            inputs: null, outputs: new Dictionary<string, double> { ["wood"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("cut superwood", 1.0, "farm b",
            inputs: null, outputs: new Dictionary<string, double> { ["superwood"] = 1 }));

        var burn = new RecipeDef("burn charcoal", 1.0, "kiln",
            inputs: new Dictionary<string, double> { ["@t1_wood | @t3_wood"] = 1 },
            outputs: new Dictionary<string, double> { ["charcoal"] = 1 },
            inputPositions: [new RecipePosition("slot1", "@t1_wood, @t3_wood", 1)]);
        Assert.True(burn.Inputs.ContainsKey("@t1_wood / @t3_wood"));
        Assert.Equal("@t1_wood / @t3_wood", burn.InputPositions[0].ItemId);
        catalog.RegisterRecipe(burn);

        var solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["charcoal"] = 2.0 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);
        Assert.True(plan.IsMathematicallyOptimal);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 6, 12)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var belt = TransportPieceDef.CreateStraightBelt("belt-1", "Belt", FlowChannel.Solid, 1);
        catalog.RegisterTransportPiece(belt);

        var session = new FactorySession();
        session.CreateNewProject("MultiRef", is3D: true, cloneCurrentCatalog: false);
        foreach (var it in catalog.Items.Values) session.UpsertItem(it);
        foreach (var m in catalog.Machines.Values) session.UpsertMachine(m);
        foreach (var r in catalog.Recipes.Values) session.UpsertRecipe(r);

        Assert.False(session.Catalog.Items.ContainsKey("@t1_wood / @t3_wood"));

        var farmARenamed = new MachineDef("farm alpha", GridCoord3D.One, speedMultiplier: 1, ports: farmA.Ports);
        session.UpsertMachine(farmARenamed, previousId: "farm a");
        Assert.Equal("farm alpha, farm b", session.Catalog.Recipes["cut wood"].MachineReference);

        var repo = new JsonProjectRepository();
        var doc = new ProjectDocument("MultiRef", session.Catalog, rules, space, new FactoryLayout(space, rules), PhysicsConfig.Default);
        var loaded = repo.Deserialize(repo.Serialize(doc));
        Assert.Equal("farm alpha, farm b", loaded.Catalog.Recipes["cut wood"].MachineReference);
        Assert.True(loaded.Catalog.Recipes["burn charcoal"].Inputs.ContainsKey("@t1_wood / @t3_wood"));
    }

    [Fact]
    public void RecipeInput_AndTags_MatchesOnlyItemsWithAllRequiredTags()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("iron plate", "iron plate", tags: ["@t1", "@plate"]));
        catalog.RegisterItem(new ItemDef("titanium plate", "titanium plate", tags: ["@t3", "@plate"]));
        catalog.RegisterItem(new ItemDef("titanium ore", "titanium ore", tags: ["@t3", "@ore"]));

        var matches = catalog.FindItemsMatchingReference("@t3 & @plate");
        Assert.Single(matches);
        Assert.Equal("titanium plate", matches[0].Id);
    }
}