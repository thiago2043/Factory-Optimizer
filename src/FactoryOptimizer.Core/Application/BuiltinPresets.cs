using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Application;

public sealed record FactoryPreset(
    string Id,
    string DisplayName,
    FactoryCatalog Catalog,
    GameRuleset DefaultRuleset,
    BoundingBox3D DefaultBuildArea,
    string DefaultTargetItemId,
    double DefaultTargetRate,
    BuildSpace? DefaultBuildSpace = null,
    IReadOnlyList<TransportPieceDef>? DefaultTransportPieces = null,
    double DefaultMaxBeltRate = double.PositiveInfinity,
    PhysicsConfig? DefaultPhysics = null)
{
    public BuildSpace EffectiveBuildSpace => DefaultBuildSpace ?? BuildSpace.FromBox(DefaultBuildArea);
}

public static class BuiltinPresets
{
    public static IReadOnlyList<FactoryPreset> GetAll() => new[]
    {
        Create2DGearFactory(),
        Create3DRefineryLoop(),
        CreateFactorySimulatorCopper()
    };

    public static FactoryPreset Create2DGearFactory()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(TransportPieceDef.CreateStraightBelt("esteira-do-exemplo", "Esteira do exemplo", FlowChannel.Solid, 1, allowsTurns: true));
        catalog.RegisterTransportPiece(TransportPieceDef.CreateJunctionPiece("juncao-do-exemplo", "Junção do exemplo", FlowChannel.Solid));
        catalog.RegisterItem(new ItemDef("Iron Ore", "Minério de Ferro", FlowChannel.Solid, unitValue: 1));
        catalog.RegisterItem(new ItemDef("Iron Plate", "Placa de Ferro", FlowChannel.Solid, unitValue: 4));
        catalog.RegisterItem(new ItemDef("Gear", "Engrenagem", FlowChannel.Solid, unitValue: 12));

        catalog.RegisterMachine(new MachineDef("Miner", new GridCoord3D(2, 1, 2), "Mineradora", 1.0, powerUsage: 3, purchasePrice: 100, ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("Smelter", new GridCoord3D(2, 1, 2), "Fornalha", 1.0, powerUsage: 5, purchasePrice: 200, ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("Assembler", new GridCoord3D(3, 1, 2), "Montadora", 1.0, powerUsage: 10, purchasePrice: 500, ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        }));

        catalog.RegisterRecipe(new RecipeDef("mine-iron", 1.0, "miner", null,
            new Dictionary<string, double> { ["iron ore"] = 2 }, "Extrair Ferro"));
        catalog.RegisterRecipe(new RecipeDef("smelt-plate", 1.0, "smelter",
            new Dictionary<string, double> { ["iron ore"] = 2 },
            new Dictionary<string, double> { ["iron plate"] = 2 }, "Fundir Placa"));
        catalog.RegisterRecipe(new RecipeDef("craft-gear", 1.0, "assembler",
            new Dictionary<string, double> { ["iron plate"] = 2 },
            new Dictionary<string, double> { ["gear"] = 1 }, "Montar Engrenagem"));
        catalog.RegisterRecipe(new RecipeDef("stamp-gear-direct", 1.0, "assembler",
            new Dictionary<string, double> { ["iron ore"] = 4 },
            new Dictionary<string, double> { ["gear"] = 1 }, "Estampar Direto (Rápido)"));

        return new FactoryPreset(
            Id: "demo_2d_gears",
            DisplayName: "2D Clássico · Cadeia de Engrenagens",
            Catalog: catalog,
            DefaultRuleset: new Grid2DRuleset("Grade 2D (Factorio-like)"),
            DefaultBuildArea: new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(18, 1, 12)),
            DefaultTargetItemId: "gear",
            DefaultTargetRate: 2.0);
    }

    public static FactoryPreset Create3DRefineryLoop()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(TransportPieceDef.CreateStraightBelt("tubo-do-exemplo", "Tubo do exemplo", FlowChannel.Fluid, 1, allowsTurns: true));
        foreach (int step in new[] { 1, -1 })
        {
            var offset = new GridCoord3D(0, step, 0);
            catalog.RegisterTransportPiece(new TransportPieceDef($"tubo-vertical-{step}", "Tubo vertical", FlowChannel.Fluid,
                step > 0 ? TransportSegmentKind.RampOrLiftUp : TransportSegmentKind.RampOrLiftDown, offset, new[] { offset }, allowsTurns: true));
        }
        catalog.RegisterTransportPiece(TransportPieceDef.CreateJunctionPiece("juncao-de-tubo", "Junção de tubo", FlowChannel.Fluid, allowsVerticalConnections: true));
        catalog.RegisterItem(new ItemDef("Crude Oil", "Petróleo Bruto", FlowChannel.Fluid, unitValue: 2, isRawResource: true));
        catalog.RegisterItem(new ItemDef("Fuel", "Combustível", FlowChannel.Fluid, unitValue: 15));
        catalog.RegisterItem(new ItemDef("Residue", "Resíduo Pesado", FlowChannel.Fluid, unitValue: 0));

        catalog.RegisterMachine(new MachineDef("Refinery", new GridCoord3D(3, 2, 2), "Refinaria", 1.0, powerUsage: 20, purchasePrice: 1500, ports: new[]
        {
            new PortDef("oil-in",   new GridCoord3D(0, 0, 0), Direction3D.West,  PortDirection.Input,  FlowChannel.Fluid, required: true),
            new PortDef("fuel-out", new GridCoord3D(2, 0, 0), Direction3D.East,  PortDirection.Output, FlowChannel.Fluid),
            new PortDef("res-out",  new GridCoord3D(1, 0, 1), Direction3D.South, PortDirection.Output, FlowChannel.Fluid)
        }));
        catalog.RegisterMachine(new MachineDef("Cracker", new GridCoord3D(2, 2, 2), "Craqueador Reciclador", 1.0, powerUsage: 15, purchasePrice: 1000, ports: new[]
        {
            new PortDef("res-in",   new GridCoord3D(0, 0, 0), Direction3D.West,  PortDirection.Input,  FlowChannel.Fluid, required: true),
            new PortDef("oil-out",  new GridCoord3D(1, 0, 0), Direction3D.East,  PortDirection.Output, FlowChannel.Fluid),
            new PortDef("fuel-out", new GridCoord3D(0, 0, 1), Direction3D.South, PortDirection.Output, FlowChannel.Fluid)
        }));

        catalog.RegisterRecipe(new RecipeDef("refine-oil", 1.0, "refinery",
            new Dictionary<string, double> { ["crude oil"] = 2 },
            new Dictionary<string, double> { ["fuel"] = 1, ["residue"] = 1 }, "Refinar Petróleo"));
        catalog.RegisterRecipe(new RecipeDef("crack-residue", 1.0, "cracker",
            new Dictionary<string, double> { ["residue"] = 2 },
            new Dictionary<string, double> { ["crude oil"] = 1, ["fuel"] = 1 }, "Reciclar Resíduo"));

        var supply = new FixedAnchor("oil-supply", "Fonte de petróleo", FixedAnchorKind.InputSource, new GridCoord3D(0, 0, 6), GridCoord3D.One,
            [new PortDef("oil-out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Fluid)]);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(14, 6, 12))], fixedAnchors: [supply]);
        return new FactoryPreset(
            Id: "demo_3d_refinery",
            DisplayName: "3D Fluidos · Refinaria c/ Loop de Reciclagem",
            Catalog: catalog,
            DefaultRuleset: new Voxel3DRuleset("3D Voxel (Satisfactory-like)", maxHeightY: 6, supportsFreefall: false),
            DefaultBuildArea: space.OverallBounds,
            DefaultTargetItemId: "fuel",
            DefaultTargetRate: 3.0,
            DefaultBuildSpace: space);
    }

    public static FactoryPreset CreateFactorySimulatorCopper()
    {
        const double looseRate = 4;
        const double packedRate = 3.2;
        const string ore = "copper ore";
        const string ingot = "copper ingot";
        const string wire = "copper wire";
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef(ore, "Minério de cobre", unitValue: 45));
        catalog.RegisterItem(new ItemDef(ingot, "Lingote de cobre", unitValue: 85));
        catalog.RegisterItem(new ItemDef(wire, "Fio de cobre", unitValue: 225));

        // As dimensões das máquinas são de referência. Os ciclos T1 reproduzem a vazão observada da linha, sem estimar folga.
        var input = new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, acceptsMultipleItems: true);
        var output = new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true);
        void Machine(string name, double cost, bool extracts = false) =>
            catalog.RegisterMachine(new MachineDef(name, new GridCoord3D(2, 1, 2), purchasePrice: cost, ports: extracts ? [output] : [input, output]));
        Machine("Copper Mine", 3000, extracts: true);
        Machine("Advanced Copper Mine", 13500, extracts: true);
        Machine("T1 Furnace", 4500);
        Machine("T1 Extruder", 12000);

        void Recipe(string name, string machine, double time, string? consumes, double inputCount, string produces, double outputCount = 1) =>
            catalog.RegisterRecipe(new RecipeDef(name, time, machine,
                consumes is null ? null : new Dictionary<string, double> { [consumes] = inputCount },
                new Dictionary<string, double> { [produces] = outputCount }));
        Recipe("Extrair cobre", "Copper Mine", 10, null, 0, ore);
        Recipe("Extrair cobre (avançada)", "Advanced Copper Mine", 5, null, 0, ore);
        Recipe("Fundir cobre", "T1 Furnace", 0.25, ore, 1, ingot);
        Recipe("Extrudar cobre", "T1 Extruder", 0.25, ingot, 1, wire);

        var shape = TransportShape.Parse("3x1x2");
        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef("straight conveyor", "Straight Conveyor (3×1×2)",
            FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, right.Cell, shape, looseRate,
            buildCost: new Dictionary<string, double> { ["money"] = 100 },
            connections: new TransportConnections([], [right, left], AllExternalInputs: true),
            maxPackedRatePerSecond: packedRate));
        var stackExit = new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef("stack container", "Stack Container",
            FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, stackExit.Cell, TransportShape.Parse("2x1x2"), 6.6 / 5,
            buildCost: new Dictionary<string, double> { ["money"] = 3_000_000 },
            connections: new TransportConnections([], [stackExit],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)]),
            stackSize: 5));

        var sell = new FixedAnchor("sell-zone", "Sell Zone", FixedAnchorKind.SellZone, new GridCoord3D(16, 0, 5), GridCoord3D.One, [input]);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(18, 3, 12))], fixedAnchors: [sell]);
        return new FactoryPreset("factory_simulator_copper", "Factory Simulator · Cobre (referência)", catalog,
            new Voxel3DRuleset("Grade de referência", maxHeightY: 3), space.OverallBounds, wire, 0.1,
            DefaultBuildSpace: space,
            DefaultPhysics: new PhysicsConfig(EnableBallisticArcs: false, MaxBeltRatePerSecond: looseRate, AllowMixedItemsOnLine: true));
    }
}
