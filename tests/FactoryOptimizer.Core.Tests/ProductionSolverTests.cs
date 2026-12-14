using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class ProductionSolverTests
{
    [Fact]
    public void SimpleProductionChain_ComputesExactAndRoundedMachines()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Iron Ore", unitValue: 1));
        catalog.RegisterItem(new ItemDef("Iron Plate", unitValue: 5));
        catalog.RegisterItem(new ItemDef("Gear", unitValue: 12));

        catalog.RegisterMachine(new MachineDef("Smelter", new GridCoord3D(2, 1, 2), speedMultiplier: 1.0, powerUsage: 4));
        catalog.RegisterMachine(new MachineDef("Assembler", new GridCoord3D(3, 1, 3), speedMultiplier: 1.0, powerUsage: 10));

        // 1 Ore -> 1 Plate em 2s (0.5 plate/s por smelter)
        catalog.RegisterRecipe(new RecipeDef("Smelt Plate", 2.0, "smelter",
            inputs: new Dictionary<string, double> { ["iron ore"] = 1 },
            outputs: new Dictionary<string, double> { ["iron plate"] = 1 }));

        // 2 Plates -> 1 Gear em 1s (1 gear/s por assembler)
        catalog.RegisterRecipe(new RecipeDef("Make Gear", 1.0, "assembler",
            inputs: new Dictionary<string, double> { ["iron plate"] = 2 },
            outputs: new Dictionary<string, double> { ["gear"] = 1 }));

        IProductionSolver solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["gear"] = 1.5 }));

        Assert.True(plan.IsMathematicallyOptimal);
        Assert.Equal(1.5, plan.ExactMachinesByType["assembler"], precision: 6);
        Assert.Equal(2, plan.RoundedMachinesByType["assembler"]);
        Assert.Equal(6.0, plan.ExactMachinesByType["smelter"], precision: 6);
        Assert.Equal(3.0, plan.RawMaterialRates["iron ore"], precision: 6);
        Assert.Empty(plan.SurplusRates);
    }

    [Fact]
    public void AlternativeRecipes_SwitchesGloballyBasedOnObjective()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Ore", unitValue: 10));
        catalog.RegisterItem(new ItemDef("Widget", unitValue: 50));

        // MÃ¡quina A: pequena e rÃ¡pida, mas a receita desperdiÃ§a minÃ©rio
        catalog.RegisterMachine(new MachineDef("Fast Press", new GridCoord3D(1, 1, 1), speedMultiplier: 1.0));
        // MÃ¡quina B: maior e mais lenta, mas economiza metade do minÃ©rio
        catalog.RegisterMachine(new MachineDef("Precision Mill", new GridCoord3D(4, 1, 4), speedMultiplier: 1.0));

        // Receita rÃ¡pida: 4 Ore -> 2 Widget em 1s (1 mÃ¡quina faz 2/s, consome 4 ore/s)
        catalog.RegisterRecipe(new RecipeDef("Widget Fast", 1.0, "fast press",
            inputs: new Dictionary<string, double> { ["ore"] = 4 },
            outputs: new Dictionary<string, double> { ["widget"] = 2 }));

        // Receita econÃ´mica: 1 Ore -> 1 Widget em 2s (precisa 4 mÃ¡quinas para 2/s, mas consome sÃ³ 2 ore/s)
        catalog.RegisterRecipe(new RecipeDef("Widget Eco", 2.0, "precision mill",
            inputs: new Dictionary<string, double> { ["ore"] = 1 },
            outputs: new Dictionary<string, double> { ["widget"] = 1 }));

        IProductionSolver solver = new SimplexProductionSolver();

        // Objetivo 1: menos mÃ¡quinas -> escolhe Widget Fast (1 mÃ¡quina)
        var minMachines = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["widget"] = 2.0 },
            objective: ProductionObjective.MinimizeMachines()));

        Assert.True(minMachines.IsMathematicallyOptimal);
        Assert.Equal(1.0, minMachines.TotalExactMachines, precision: 6);
        Assert.Equal(4.0, minMachines.RawMaterialRates["ore"], precision: 6);

        // Objetivo 2: menor custo de matÃ©ria-prima -> escolhe Widget Eco (2 ore/s)
        var minRaw = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["widget"] = 2.0 },
            objective: ProductionObjective.MinimizeRawCost()));

        Assert.True(minRaw.IsMathematicallyOptimal);
        Assert.Equal(4.0, minRaw.TotalExactMachines, precision: 6);
        Assert.Equal(2.0, minRaw.RawMaterialRates["ore"], precision: 6);
    }

    [Fact]
    public void ByproductReuseAndRecyclingLoop_SolvesExactEquilibriumWithoutRecursion()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Crude Oil", unitValue: 1, isRawResource: true));
        catalog.RegisterItem(new ItemDef("Fuel", unitValue: 10));
        catalog.RegisterItem(new ItemDef("Residue", unitValue: 0));

        catalog.RegisterMachine(new MachineDef("Refinery", new GridCoord3D(3, 2, 3), speedMultiplier: 1.0));
        catalog.RegisterMachine(new MachineDef("Cracker", new GridCoord3D(2, 2, 2), speedMultiplier: 1.0));

        // Refinaria: 2 Crude -> 1 Fuel + 1 Residue (em 1s)
        catalog.RegisterRecipe(new RecipeDef("Refine Oil", 1.0, "refinery",
            inputs: new Dictionary<string, double> { ["crude oil"] = 2 },
            outputs: new Dictionary<string, double> { ["fuel"] = 1, ["residue"] = 1 }));

        // Cracker (loop de reciclagem!): 2 Residue -> 1 Crude Oil + 1 Fuel (em 1s)
        // Com 2 Refinarias (4 Crude -> 2 Fuel + 2 Residue) + 1 Cracker (2 Residue -> 1 Crude + 1 Fuel):
        // Resultado lÃ­quido: 3 Crude -> 3 Fuel (1 Crude por Fuel, em vez de 2 Crude por Fuel!)
        catalog.RegisterRecipe(new RecipeDef("Crack Residue", 1.0, "cracker",
            inputs: new Dictionary<string, double> { ["residue"] = 2 },
            outputs: new Dictionary<string, double> { ["crude oil"] = 1, ["fuel"] = 1 }));

        IProductionSolver solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["fuel"] = 3.0 },
            objective: ProductionObjective.MinimizeRawCost()));

        Assert.True(plan.IsMathematicallyOptimal);
        // Prova que o loop de reciclagem cortou o consumo de Ã³leo pela metade (de 6/s para 3/s) e zerou resÃ­duo
        Assert.Equal(3.0, plan.RawMaterialRates["crude oil"], precision: 6);
        Assert.Equal(2.0, plan.ExactMachinesByType["refinery"], precision: 6);
        Assert.Equal(1.0, plan.ExactMachinesByType["cracker"], precision: 6);
        Assert.Empty(plan.SurplusRates);
    }

    [Fact]
    public void TagBasedRecipes_SelectCheapestWoodAndFastestCutterAutomatically()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Oak Log", unitValue: 2, tags: new[] { "@wood" }));
        catalog.RegisterItem(new ItemDef("Rare Log", unitValue: 50, tags: new[] { "@wood" }));
        catalog.RegisterItem(new ItemDef("Plank", unitValue: 10));

        catalog.RegisterMachine(new MachineDef("T1 Cutter", new GridCoord3D(2, 1, 1), speedMultiplier: 1.0, tags: new[] { "@cutter" }));
        catalog.RegisterMachine(new MachineDef("T2 Cutter", new GridCoord3D(2, 1, 1), speedMultiplier: 4.0, tags: new[] { "@cutter" }));

        catalog.RegisterRecipe(new RecipeDef("Cut Planks", 2.0, "@cutter",
            inputs: new Dictionary<string, double> { ["@wood"] = 1 },
            outputs: new Dictionary<string, double> { ["plank"] = 2 }));

        IProductionSolver solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["plank"] = 4.0 },
            objective: ProductionObjective.MinimizeRawCost()));

        Assert.True(plan.IsMathematicallyOptimal);
        // Deve escolher Oak Log (mais barato) e T2 Cutter (precisa apenas 1 mÃ¡quina para 4/s)
        Assert.True(plan.RawMaterialRates.ContainsKey("oak log"));
        Assert.False(plan.RawMaterialRates.ContainsKey("rare log"));
        Assert.Equal(2.0, plan.RawMaterialRates["oak log"], precision: 6);
        Assert.Equal(1.0, plan.ExactMachinesByType["t2 cutter"], precision: 6);
    }

    [Fact]
    public void MaximizeProfit_RespectsResourceAndMachineLimits()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Ore", unitValue: 1));
        catalog.RegisterItem(new ItemDef("Basic Product", unitValue: 5));
        catalog.RegisterItem(new ItemDef("Luxury Product", unitValue: 20));

        catalog.RegisterMachine(new MachineDef("Assembler", new GridCoord3D(2, 1, 2), speedMultiplier: 1.0));

        // Produto bÃ¡sico: 1 Ore -> 1 Basic (lucro +4 por ciclo)
        catalog.RegisterRecipe(new RecipeDef("Make Basic", 1.0, "assembler",
            inputs: new Dictionary<string, double> { ["ore"] = 1 },
            outputs: new Dictionary<string, double> { ["basic product"] = 1 }));

        // Produto luxo: 2 Ore -> 1 Luxury (lucro +18 por ciclo = +9 por Ore!)
        catalog.RegisterRecipe(new RecipeDef("Make Luxury", 1.0, "assembler",
            inputs: new Dictionary<string, double> { ["ore"] = 2 },
            outputs: new Dictionary<string, double> { ["luxury product"] = 1 }));

        IProductionSolver solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(
            objective: ProductionObjective.MaximizeProfit(),
            rawSupplyLimits: new Dictionary<string, double> { ["ore"] = 10.0 },
            machineLimits: new Dictionary<string, double> { ["assembler"] = 4.0 }));

        Assert.True(plan.IsMathematicallyOptimal);
        // Com 4 mÃ¡quinas e 10 Ore/s: 4 mÃ¡quinas em Luxury consomem 8 Ore/s -> produzem 4 Luxury/s (lucro = 4*20 - 8*1 = 72/s)
        // E o solver ainda decide se vende os 2 Ore restantes (unitValue=1, rawCost=1 -> neutro)
        Assert.Equal(4.0, plan.ExactMachinesByType["assembler"], precision: 6);
        Assert.Equal(72.0, plan.NetProfitPerSecond, precision: 6);
    }

    [Fact]
    public void ImpossibleConstraints_ReturnsInfeasibleCleanly()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Ore"));
        catalog.RegisterItem(new ItemDef("Plate"));
        catalog.RegisterMachine(new MachineDef("Smelter", new GridCoord3D(2, 1, 2), speedMultiplier: 1.0));
        catalog.RegisterRecipe(new RecipeDef("Smelt", 1.0, "smelter",
            inputs: new Dictionary<string, double> { ["ore"] = 1 },
            outputs: new Dictionary<string, double> { ["plate"] = 1 }));

        IProductionSolver solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["plate"] = 10.0 },
            machineLimits: new Dictionary<string, double> { ["smelter"] = 3.0 }));

        Assert.Equal(ProductionSolveStatus.Infeasible, plan.Status);
        Assert.False(plan.IsMathematicallyOptimal);
    }
    [Fact]
    public void ClosedCycleWithoutRawResource_ReturnsInfeasible()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("A"));
        catalog.RegisterItem(new ItemDef("B"));
        catalog.RegisterMachine(new MachineDef("LoopMachine", GridCoord3D.One));

        catalog.RegisterRecipe(new RecipeDef("AtoB", 1.0, "loopmachine",
            new Dictionary<string, double> { ["a"] = 2 },
            new Dictionary<string, double> { ["b"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("BtoA", 1.0, "loopmachine",
            new Dictionary<string, double> { ["b"] = 2 },
            new Dictionary<string, double> { ["a"] = 1 }));

        IProductionSolver solver = new SimplexProductionSolver();
        var plan = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["b"] = 1.0 }));

        Assert.Equal(ProductionSolveStatus.Infeasible, plan.Status);
    }
}