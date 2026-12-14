using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage25CatalogRenameCascadeTests
{
    [Fact]
    public void RenameItem_UpdatesId_FreesOldId_AndCascadesToRecipesMachinesAndRoutes()
    {
        var session = new FactorySession();
        session.CreateNewProject("RenameTest", is3D: true, cloneCurrentCatalog: false);

        session.UpsertItem(new ItemDef("copper ore", "copper ore", unitValue: 10));
        session.UpsertItem(new ItemDef("copper plate", "copper plate", unitValue: 20));
        session.UpsertMachine(new MachineDef("smelter", GridCoord3D.One,
            ports:
            [
                new PortDef("in-1", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, itemFilter: new TagFilter(["copper ore"], null)),
                new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
            ],
            buffers: [new MachineBuffer("b1", 2, [new MachineStoredItem("copper ore", 1)])],
            buildCost: new Dictionary<string, double> { ["copper ore"] = 5 }));
        session.UpsertRecipe(new RecipeDef("smelt", 2.0, "smelter",
            inputs: new Dictionary<string, double> { ["copper ore"] = 1 },
            outputs: new Dictionary<string, double> { ["copper plate"] = 1 },
            inputPositions: [new RecipePosition("b1", "copper ore", 1)],
            outputPorts: new Dictionary<string, string> { ["copper plate"] = "out-1" }));

        // Renomeia "copper ore" -> "titanium ore"
        session.UpsertItem(new ItemDef("titanium ore", "titanium ore", unitValue: 50), previousId: "copper ore");

        Assert.False(session.Catalog.Items.ContainsKey("copper ore"));
        Assert.True(session.Catalog.Items.ContainsKey("titanium ore"));

        var recipe = session.Catalog.Recipes["smelt"];
        Assert.True(recipe.Inputs.ContainsKey("titanium ore"));
        Assert.Equal("titanium ore", recipe.InputPositions[0].ItemId);

        var machine = session.Catalog.Machines["smelter"];
        Assert.Contains("titanium ore", machine.Ports[0].ItemFilter.Whitelist);
        Assert.Equal("titanium ore", machine.Buffers["b1"].InitialItems![0].ItemId);
        Assert.True(machine.BuildCost.ContainsKey("titanium ore"));

        // ID antigo fica livre para ser reutilizado
        session.UpsertItem(new ItemDef("copper ore", "copper ore", unitValue: 15));
        Assert.True(session.Catalog.Items.ContainsKey("copper ore"));

        // Renomear para nome ja existente deve falhar
        Assert.Throws<ArgumentException>(() =>
            session.UpsertItem(new ItemDef("copper plate", "copper plate"), previousId: "titanium ore"));
    }

    [Fact]
    public void RenameMachineRecipeAndTransport_UpdatesReferencesAndLayout()
    {
        var session = new FactorySession();
        session.CreateNewProject("RenameEntities", is3D: true, cloneCurrentCatalog: false);

        session.UpsertItem(new ItemDef("ore", "ore"));
        session.UpsertItem(new ItemDef("ingot", "ingot"));
        var belt = TransportPieceDef.CreateStraightBelt("belt-old", "Belt Old", FlowChannel.Solid, 1);
        session.UpsertTransportPiece(belt);
        var furnace = new MachineDef("furnace-old", GridCoord3D.One,
            ports:
            [
                new PortDef("in-1", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
                new PortDef("out-1", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
            ],
            allowedRecipes: new TagFilter(["rec-old"], null));
        session.UpsertMachine(furnace);
        session.UpsertRecipe(new RecipeDef("rec-old", 2.0, "furnace-old",
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["ingot"] = 1 }));

        Assert.True(session.TryPlaceManualMachine("furnace-old", new GridCoord3D(2, 0, 2), assignedRecipeId: "rec-old"));
        Assert.True(session.TryPlaceManualTransport("belt-old", new GridCoord3D(3, 0, 2), Direction3D.East));

        // Renomeia maquina
        var furnaceNew = new MachineDef("furnace-new", GridCoord3D.One,
            ports: furnace.Ports, allowedRecipes: furnace.AllowedRecipes);
        session.UpsertMachine(furnaceNew, previousId: "furnace-old");
        Assert.False(session.Catalog.Machines.ContainsKey("furnace-old"));
        Assert.Equal("furnace-new", session.Catalog.Recipes["rec-old"].MachineReference);
        Assert.Equal("furnace-new", session.ActiveLayout!.Placeables.Values.OfType<MachineInstance>().Single().Definition.Id);

        // Renomeia receita
        var recOld = session.Catalog.Recipes["rec-old"];
        session.UpsertRecipe(new RecipeDef("rec-new", recOld.DurationSeconds, recOld.MachineReference,
            recOld.Inputs, recOld.Outputs, "rec-new"), previousId: "rec-old");
        Assert.False(session.Catalog.Recipes.ContainsKey("rec-old"));
        Assert.Contains("rec-new", session.Catalog.Machines["furnace-new"].AllowedRecipes.Whitelist);
        Assert.Equal("rec-new", session.ActiveLayout.Placeables.Values.OfType<MachineInstance>().Single().AssignedRecipeId);

        // Renomeia transporte
        var beltNew = TransportPieceDef.CreateStraightBelt("belt-new", "Belt New", FlowChannel.Solid, 1);
        session.UpsertTransportPiece(beltNew, previousId: "belt-old");
        Assert.False(session.Catalog.TransportPieces.ContainsKey("belt-old"));
        Assert.Equal("belt-new", session.ActiveLayout.Routes.Values.Single().Cells[0].PieceId);
    }
}