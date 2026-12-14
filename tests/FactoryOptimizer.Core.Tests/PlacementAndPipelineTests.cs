using FactoryOptimizer.Core.Commands;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class PlacementAndPipelineTests
{
    [Fact]
    public void FullOptimizationPipeline_GeneratesValidRouted2DFactory_EndToEnd()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Iron Ore"));
        catalog.RegisterItem(new ItemDef("Iron Plate"));
        catalog.RegisterItem(new ItemDef("Gear"));

        catalog.RegisterMachine(new MachineDef("Miner", new GridCoord3D(2, 1, 2), speedMultiplier: 1.0, ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("Smelter", new GridCoord3D(2, 1, 2), speedMultiplier: 1.0, ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("Assembler", new GridCoord3D(2, 1, 2), speedMultiplier: 1.0, ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        }));

        // Cadeia limpa 1:1:1 -> 1 Miner -> 1 Smelter -> 1 Assembler
        catalog.RegisterRecipe(new RecipeDef("Mine Ore", 1.0, "miner", null, new Dictionary<string, double> { ["iron ore"] = 2 }));
        catalog.RegisterRecipe(new RecipeDef("Smelt Plate", 1.0, "smelter",
            new Dictionary<string, double> { ["iron ore"] = 2 },
            new Dictionary<string, double> { ["iron plate"] = 2 }));
        catalog.RegisterRecipe(new RecipeDef("Craft Gear", 1.0, "assembler",
            new Dictionary<string, double> { ["iron plate"] = 2 },
            new Dictionary<string, double> { ["gear"] = 1 }));

        var pipeline = new FactoryOptimizationPipeline();
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 1, 10));

        var report = pipeline.Optimize(
            catalog,
            new ProductionRequest(new Dictionary<string, double> { ["gear"] = 1.0 }),
            area,
            new Grid2DRuleset("Factorio 2D"));

        Assert.True(report.IsFullyValid);
        Assert.Equal(3, report.Layout!.Placeables.Count);
        Assert.Equal(2, report.Routing!.Routes.Count);
        Assert.True(report.Placement!.FinalCost <= report.Placement.InitialCost + 1e-9);
    }

    [Fact]
    public void FullOptimizationPipeline_StacksVerticallyInTight3DPlot_WithFreefall()
    {
        // Área 5x6x5: apenas 1 máquina 3x1x3 cabe por andar (3+3=6 > 5), forçando empilhamento 3D!
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Ore"));
        catalog.RegisterItem(new ItemDef("Ingot"));
        foreach (var piece in TransportPieceFixtures.CreateFactorySimulatorDefaults(allowElevator: true))
            catalog.RegisterTransportPiece(piece);

        var minerDef = new MachineDef("Big Miner", new GridCoord3D(3, 1, 3), speedMultiplier: 1.0, ports: new[]
        {
            new PortDef("out", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        });
        var smelterDef = new MachineDef("Big Smelter", new GridCoord3D(3, 1, 3), speedMultiplier: 1.0, ports: new[]
        {
            new PortDef("in", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input, FlowChannel.Solid, required: true)
        });

        catalog.RegisterMachine(minerDef);
        catalog.RegisterMachine(smelterDef);

        catalog.RegisterRecipe(new RecipeDef("Extract", 1.0, "big miner", null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("Refine", 1.0, "big smelter",
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["ingot"] = 1 }));

        var pipeline = new FactoryOptimizationPipeline();
        var tight3DArea = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(5, 6, 5));
        var rules3D = new Voxel3DRuleset("Factory Simulator", maxHeightY: 6, supportsFreefall: true);

        var report = pipeline.Optimize(
            catalog,
            new ProductionRequest(new Dictionary<string, double> { ["ingot"] = 1.0 }),
            tight3DArea,
            rules3D);

        Assert.True(report.IsFullyValid);
        Assert.Equal(2, report.Layout!.Placeables.Count);
        // Comprova que uma máquina foi colocada acima da outra no eixo Y
        var distinctHeights = report.Layout.Placeables.Values.Select(p => p.Origin.Y).Distinct().Count();
        Assert.Equal(2, distinctHeights);
        Assert.Single(report.Routing!.Routes);
    }

    [Fact]
    public void CommandHistory_UndoAndRedo_KeepSpatialIndexConsistent()
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 10)), new Grid2DRuleset());
        var history = new CommandHistory();
        var machineDef = new MachineDef("Cutter", new GridCoord3D(3, 1, 1));
        var cutter = new MachineInstance("cutter-1", machineDef, new GridCoord3D(1, 0, 1));

        // 1. Posiciona em (1,0,1) ocupando x=1,2,3
        history.Execute(new PlaceEntityCommand(layout, cutter));
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(3, 0, 1)));

        // 2. Move para (4,0,2) ocupando x=4,5,6 em z=2
        history.Execute(new MoveEntityCommand(layout, cutter, new GridCoord3D(4, 0, 2)));
        Assert.False(layout.IsCellOccupiedByPlaceable(new GridCoord3D(1, 0, 1)));
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(6, 0, 2)));

        // 3. Rotaciona 90° -> tamanho vira 1x1x3 ocupando z=2,3,4 em x=4
        history.Execute(new RotateEntityCommand(layout, cutter, 1));
        Assert.False(layout.IsCellOccupiedByPlaceable(new GridCoord3D(6, 0, 2)));
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(4, 0, 4)));

        // Undo da rotação -> volta a ocupar x=6,z=2
        Assert.True(history.Undo());
        Assert.False(layout.IsCellOccupiedByPlaceable(new GridCoord3D(4, 0, 4)));
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(6, 0, 2)));

        // Undo do movimento -> volta para (1,0,1)
        Assert.True(history.Undo());
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(1, 0, 1)));

        // Redo do movimento -> retorna para (4,0,2)
        Assert.True(history.Redo());
        Assert.True(layout.IsCellOccupiedByPlaceable(new GridCoord3D(6, 0, 2)));
    }

}
