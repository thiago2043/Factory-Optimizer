using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Tests;

public class DomainAndRulesTests
{
    [Fact]
    public void TagFilter_AppliesWhitelistAndBlacklistWithAtPrefix()
    {
        var madeiraComum = new ItemDef("Madeira", tags: new[] { "madeira", "@combustivel" });
        var madeiraRara  = new ItemDef("Madeira Rara", tags: new[] { "@madeira", "@proibido" });

        var filter = new TagFilter(
            whitelist: new[] { "@madeira" },
            blacklist: new[] { "@proibido" }
        );

        Assert.True(filter.Allows(madeiraComum.Id, madeiraComum.Tags));
        Assert.False(filter.Allows(madeiraRara.Id, madeiraRara.Tags));
    }

    [Fact]
    public void Catalog_ResolvesRecipesUsingMachineTags()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Iron Ore"));
        catalog.RegisterItem(new ItemDef("Iron Plate"));

        var t1Cutter = new MachineDef("T1 Cutter", new GridCoord3D(3, 1, 1), tags: new[] { "@cutter" }, isPassThrough: true);
        catalog.RegisterMachine(t1Cutter);

        var recipe = new RecipeDef(
            id: "Cut Iron",
            durationSeconds: 2.0,
            machineReference: "@cutter",
            inputs: new Dictionary<string, double> { ["iron ore"] = 1 },
            outputs: new Dictionary<string, double> { ["iron plate"] = 1 }
        );
        catalog.RegisterRecipe(recipe);

        var compatible = catalog.FindCompatibleMachines(recipe);
        Assert.Single(compatible);
        Assert.Equal("t1 cutter", compatible[0].Id);
    }

    [Fact]
    public void PolymorphicRulesets_Enforce2DVs3DElevation()
    {
        var machineDef = new MachineDef("Assembler", new GridCoord3D(2, 1, 2));
        var elevated = new MachineInstance("asm-1", machineDef, new GridCoord3D(0, 2, 0));
        var buildArea = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 10, 10));

        GameRuleset rules2D = new Grid2DRuleset("Factorio-like");
        GameRuleset rules3D = new Voxel3DRuleset("Factory Simulator", maxHeightY: 10, supportsFreefall: true);

        Assert.False(rules2D.ValidatePlacement(elevated, buildArea).IsValid);
        Assert.True(rules3D.ValidatePlacement(elevated, buildArea).IsValid);
    }

    [Fact]
    public void CompositeModule_HidesInternallyConnectedPortsAndRotatesExternalOnes()
    {
        var producerDef = new MachineDef(
            "Miner",
            new GridCoord3D(1, 1, 1),
            ports: new[] { new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output) }
        );

        var smelterDef = new MachineDef(
            "Smelter",
            new GridCoord3D(1, 1, 1),
            ports: new[]
            {
                new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
                new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
            }
        );

        // Miner em (0,0,0) conecta diretamente no Smelter em (1,0,0)
        var miner = new MachineInstance("m1", producerDef, new GridCoord3D(0, 0, 0));
        var smelter = new MachineInstance("s1", smelterDef, new GridCoord3D(1, 0, 0));

        // MÃ³dulo posicionado em (5,0,5) e girado 90Â° horÃ¡rio
        var module = new FactoryModule("mod-ferro", new IPlaceable[] { miner, smelter }, new GridCoord3D(5, 0, 5), rotationQuarterTurns: 1);
        var externalPorts = module.GetExternalPorts();

        // A saÃ­da do Miner e a entrada do Smelter se anulam internamente; sÃ³ sobra a saÃ­da final do Smelter
        Assert.Single(externalPorts);
        Assert.Equal(Direction3D.South, externalPorts[0].WorldFace);
        Assert.Equal(new GridCoord3D(5, 0, 6), externalPorts[0].WorldCell);
    }
}