using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Tests;

// Cenários históricos usados para verificar recursos que já não aparecem na lista de modelos.
internal static class PresetFixtures
{
    public static FactoryPreset CreateFactorySimulatorLPlot()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Titanium Ore", "Minério de Titânio", FlowChannel.Solid, unitValue: 5));
        catalog.RegisterItem(new ItemDef("Titanium Bar", "Barra de Titânio", FlowChannel.Solid, unitValue: 25));

        catalog.RegisterMachine(new MachineDef("T10 Drill", new GridCoord3D(2, 1, 2), "Broca T10", 1.0, powerUsage: 10, purchasePrice: 500, ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, maxRatePerSecond: 20.0, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("T10 Smelter", new GridCoord3D(2, 1, 2), "Fornalha T10", 1.0, powerUsage: 18, purchasePrice: 1200, ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, maxRatePerSecond: 20.0, required: true),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, maxRatePerSecond: 20.0, required: true)
        }));

        catalog.RegisterRecipe(new RecipeDef("drill-titanium", 1.0, "t10 drill", null,
            new Dictionary<string, double> { ["titanium ore"] = 20 }, "Extrair Titânio (20/s)"));
        catalog.RegisterRecipe(new RecipeDef("smelt-titanium", 1.0, "t10 smelter",
            new Dictionary<string, double> { ["titanium ore"] = 20 },
            new Dictionary<string, double> { ["titanium bar"] = 20 }, "Fundir Titânio (20/s)"));

        var sellZone = new FixedAnchor(
            instanceId: "sell-zone-1",
            displayName: "Sell Zone",
            kind: FixedAnchorKind.SellZone,
            origin: new GridCoord3D(1, 0, 12),
            size: new GridCoord3D(4, 1, 2),
            ports: new[]
            {
                new PortDef("sell-in-1", new GridCoord3D(1, 0, 0), Direction3D.North, PortDirection.Input, FlowChannel.Solid, maxRatePerSecond: 20.0),
                new PortDef("sell-in-2", new GridCoord3D(3, 0, 0), Direction3D.North, PortDirection.Input, FlowChannel.Solid, maxRatePerSecond: 20.0)
            });

        var space = new BuildSpace(
            allowedRegions: new[]
            {
                new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(14, 6, 8)),
                new BoundingBox3D(new GridCoord3D(0, 0, 8), new GridCoord3D(8, 6, 6))
            },
            fixedAnchors: new[] { sellZone });

        return new FactoryPreset(
            Id: "demo_fs_lplot",
            DisplayName: "3D Factory Sim · Plot em L + Sell Zone (Cap 20/s)",
            Catalog: catalog,
            DefaultRuleset: new Voxel3DRuleset("Factory Simulator 3D", maxHeightY: 6, supportsFreefall: true),
            DefaultBuildArea: space.OverallBounds,
            DefaultTargetItemId: "titanium bar",
            DefaultTargetRate: 35.0,
            DefaultBuildSpace: space,
            DefaultTransportPieces: TransportPieceFixtures.CreateFactorySimulatorDefaults(20.0),
            DefaultMaxBeltRate: 20.0);
    }
    /// <summary>
    /// Preset 5 (Etapa 10): Arco Voxel com túnel vazado + Cutter Pass-Through + Sell Zone com Captura Aérea Balística.
    /// </summary>
    public static FactoryPreset CreateStage10Showcase()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Raw Prism", "Prisma Bruto", FlowChannel.Solid, unitValue: 4));
        catalog.RegisterItem(new ItemDef("Cut Prism", "Prisma Cortado", FlowChannel.Solid, unitValue: 12));
        catalog.RegisterItem(new ItemDef("Core Matrix", "Matriz Núcleo", FlowChannel.Solid, unitValue: 40));

        catalog.RegisterMachine(new MachineDef("Sky Drill", new GridCoord3D(2, 1, 2), "Broca Elevada", 1.0, powerUsage: 8, purchasePrice: 400, ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
        }));

        // Cutter Pass-Through real: entrada Oeste -> zona de corte (1,0,0) -> saída Leste alinhada
        catalog.RegisterMachine(new MachineDef(
            "T1 Pass-Through Cutter",
            new GridCoord3D(3, 1, 1),
            "Cutter Pass-Through",
            speedMultiplier: 1.0,
            powerUsage: 6,
            purchasePrice: 600,
            ports: new[]
            {
                new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0, required: true),
                new PortDef("out", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            },
            tags: new[] { "@cutter" },
            passThrough: new PassThroughSpec("in", "out", new[] { new GridCoord3D(1, 0, 0) })));

        // Máquina em Arco (3x3x3) com túnel vazado de altura 2 no meio (esteiras passam por baixo!)
        var archMask = MachineDef.CreateArchVoxelMask(new GridCoord3D(3, 3, 3), tunnelHeightY: 2);
        catalog.RegisterMachine(new MachineDef(
            "Arch Refiner",
            new GridCoord3D(3, 3, 3),
            "Refinador Arco (Túnel)",
            speedMultiplier: 1.0,
            powerUsage: 15,
            purchasePrice: 1500,
            ports: new[]
            {
                new PortDef("in",  new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0, required: true),
                new PortDef("out", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            },
            occupiedLocalVoxels: archMask));

        catalog.RegisterRecipe(new RecipeDef("drill-prism", 1.0, "sky drill", null,
            new Dictionary<string, double> { ["raw prism"] = 2 }, "Extrair Prisma"));
        catalog.RegisterRecipe(new RecipeDef("cut-prism", 1.0, "@cutter",
            new Dictionary<string, double> { ["raw prism"] = 2 },
            new Dictionary<string, double> { ["cut prism"] = 2 }, "Cortar em Passagem"));
        catalog.RegisterRecipe(new RecipeDef("refine-matrix", 1.0, "arch refiner",
            new Dictionary<string, double> { ["cut prism"] = 2 },
            new Dictionary<string, double> { ["core matrix"] = 1 }, "Refinar no Arco"));

        var airCatcher = new FixedAnchor(
            instanceId: "air-sell-catcher",
            displayName: "Sell Catcher Aéreo",
            kind: FixedAnchorKind.SellZone,
            origin: new GridCoord3D(13, 0, 4),
            size: new GridCoord3D(2, 1, 2),
            ports: new[]
            {
                new PortDef("catch-in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, capturesAirborne: true, captureHeight: 2)
            });

        var space = new BuildSpace(
            allowedRegions: new[] { new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 6, 10)) },
            fixedAnchors: new[] { airCatcher });

        return new FactoryPreset(
            Id: "demo_stage10_showcase",
            DisplayName: "3D Etapa 10 · Arco Voxel + Pass-Through + Balística",
            Catalog: catalog,
            DefaultRuleset: new Voxel3DRuleset("Factory Simulator Balístico", maxHeightY: 6, supportsFreefall: true, gravity: 9.81),
            DefaultBuildArea: space.OverallBounds,
            DefaultTargetItemId: "core matrix",
            DefaultTargetRate: 1.0,
            DefaultBuildSpace: space,
            DefaultTransportPieces: TransportPieceFixtures.CreateFactorySimulatorDefaults(20.0),
            DefaultMaxBeltRate: 20.0);
    }
    /// <summary>
    /// Preset 6 (Etapa 14): Sushi Belt (esteira mista até 20/s) + Esteiras 1x4 (Object Cap) + Max/Plot + Pass-Through Compartilhado.
    /// </summary>
    public static FactoryPreset CreateStage14RealLimitsPreset()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Copper Ore", "Minério de Cobre", FlowChannel.Solid, unitValue: 2));
        catalog.RegisterItem(new ItemDef("Copper Bar", "Barra de Cobre", FlowChannel.Solid, unitValue: 10));
        catalog.RegisterItem(new ItemDef("Gold Ore", "Minério de Ouro", FlowChannel.Solid, unitValue: 4));
        catalog.RegisterItem(new ItemDef("Gold Bar", "Barra de Ouro", FlowChannel.Solid, unitValue: 20));

        catalog.RegisterMachine(new MachineDef("Copper Drill", new GridCoord3D(2, 1, 2), "Broca Cobre (Máx 4)", 1.0,
            purchasePrice: 300, maxCountPerPlot: 4, ports: new[]
            {
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            }));

        catalog.RegisterMachine(new MachineDef("Gold Drill", new GridCoord3D(2, 1, 2), "Broca Ouro (Máx 2)", 1.0,
            purchasePrice: 600, maxCountPerPlot: 2, ports: new[]
            {
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            }));

        // Fornalha Pass-Through Compartilhada: processa Cobre + Ouro juntos até 20/s na mesma máquina física!
        catalog.RegisterMachine(new MachineDef(
            "Shared Smelter",
            new GridCoord3D(3, 1, 1),
            "Fornalha Pass-Through Mista",
            speedMultiplier: 1.0,
            purchasePrice: 800,
            supportsMultiRecipePassThrough: true,
            passThrough: new PassThroughSpec("in", "out", new[] { new GridCoord3D(1, 0, 0) }),
            ports: new[]
            {
                new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0, required: true, acceptsMultipleItems: true),
                new PortDef("out", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true, acceptsMultipleItems: true)
            }));

        catalog.RegisterRecipe(new RecipeDef("drill-copper", 1.0, "copper drill", null,
            new Dictionary<string, double> { ["copper ore"] = 8 }, "Extrair Cobre (8/s)"));
        catalog.RegisterRecipe(new RecipeDef("drill-gold", 1.0, "gold drill", null,
            new Dictionary<string, double> { ["gold ore"] = 6 }, "Extrair Ouro (6/s)"));
        catalog.RegisterRecipe(new RecipeDef("smelt-copper", 1.0, "shared smelter",
            new Dictionary<string, double> { ["copper ore"] = 16 },
            new Dictionary<string, double> { ["copper bar"] = 16 }, "Fundir Cobre"));
        catalog.RegisterRecipe(new RecipeDef("smelt-gold", 1.0, "shared smelter",
            new Dictionary<string, double> { ["gold ore"] = 16 },
            new Dictionary<string, double> { ["gold bar"] = 16 }, "Fundir Ouro"));

        var sellZone = new FixedAnchor(
            instanceId: "sushi-sell-zone",
            displayName: "Sell Zone Mista",
            kind: FixedAnchorKind.SellZone,
            origin: new GridCoord3D(15, 0, 4),
            size: new GridCoord3D(2, 1, 2),
            ports: new[]
            {
                new PortDef("sell-in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true)
            });

        var space = new BuildSpace(
            allowedRegions: new[] { new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(18, 6, 10)) },
            fixedAnchors: new[] { sellZone });

        var physics = new PhysicsConfig(
            EnableBallisticArcs: true,
            MaxBeltRatePerSecond: 20.0,
            MaxTotalObjects: 40,
            MaxDroppedItems: 120,
            BeltSpeedCellsPerSecond: 4.0,
            AllowMixedItemsOnLine: true,
            AllowBackboardFreefall: true);

        return new FactoryPreset(
            Id: "demo_stage14_sushi_caps",
            DisplayName: "3D Etapa 14 · Sushi Belt + Esteiras 1x4 + Object Cap",
            Catalog: catalog,
            DefaultRuleset: new Voxel3DRuleset("Factory Sim Limites Reais", maxHeightY: 6, supportsFreefall: true),
            DefaultBuildArea: space.OverallBounds,
            DefaultTargetItemId: "gold bar",
            DefaultTargetRate: 6.0,
            DefaultBuildSpace: space,
            DefaultTransportPieces: TransportPieceFixtures.CreateFactorySimulatorDefaults(20.0, includeLongBelts: true),
            DefaultMaxBeltRate: 20.0,
            DefaultPhysics: physics);
    }
    /// <summary>
    /// Preset 7 (Etapa 15): Plataforma estrutural 3D (2º andar), Sell Zone com portas em toda a borda e Teleporters pareados.
    /// </summary>
    public static FactoryPreset CreateStage15PlatformsAndTeleportersPreset()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Quantum Ore", "Minério Quântico", FlowChannel.Solid, unitValue: 5));
        catalog.RegisterItem(new ItemDef("Quantum Ingot", "Lingote Quântico", FlowChannel.Solid, unitValue: 18));
        catalog.RegisterItem(new ItemDef("Quantum Core", "Núcleo Quântico", FlowChannel.Solid, unitValue: 55));

        catalog.RegisterMachine(new MachineDef("Q-Drill", new GridCoord3D(2, 1, 2), "Broca Quântica", 1.0,
            purchasePrice: 400, ports: new[]
            {
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            }));

        catalog.RegisterMachine(new MachineDef("Q-Smelter", new GridCoord3D(2, 1, 2), "Fornalha Quântica", 1.0,
            purchasePrice: 700, ports: new[]
            {
                new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0, required: true),
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            }));

        catalog.RegisterMachine(new MachineDef("Q-Assembler", new GridCoord3D(3, 1, 2), "Montadora Quântica", 1.0,
            purchasePrice: 1100, ports: new[]
            {
                new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0, required: true),
                new PortDef("out", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0)
            }));

        catalog.RegisterRecipe(new RecipeDef("mine-q", 1.0, "q-drill", null,
            new Dictionary<string, double> { ["quantum ore"] = 10 }, "Extrair Quântico"));
        catalog.RegisterRecipe(new RecipeDef("smelt-q", 1.0, "q-smelter",
            new Dictionary<string, double> { ["quantum ore"] = 10 },
            new Dictionary<string, double> { ["quantum ingot"] = 10 }, "Fundir Quântico"));
        catalog.RegisterRecipe(new RecipeDef("craft-q", 1.0, "q-assembler",
            new Dictionary<string, double> { ["quantum ingot"] = 10 },
            new Dictionary<string, double> { ["quantum core"] = 5 }, "Montar Núcleo"));

        var sellSize = new GridCoord3D(4, 1, 2);
        var sellZone = new FixedAnchor(
            instanceId: "edge-sell-zone",
            displayName: "Sell Zone Borda (4p)",
            kind: FixedAnchorKind.SellZone,
            origin: new GridCoord3D(11, 0, 8),
            size: sellSize,
            ports: FixedAnchor.CreateEdgePorts(sellSize, Direction3D.North, PortDirection.Input, FlowChannel.Solid, maxRatePerSecond: 20.0, acceptsMultipleItems: true, idPrefix: "sell"));

        var upperDeck = new PlatformFloor(
            id: "deck-y2",
            floorY: 2,
            minX: 2,
            minZ: 1,
            sizeX: 10,
            sizeZ: 6,
            objectCount: 2,
            buildCost: new Dictionary<string, double> { ["money"] = 300 });

        var space = new BuildSpace(
            allowedRegions: new[] { new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 6, 10)) },
            fixedAnchors: new[] { sellZone },
            platforms: new[] { upperDeck });

        var physics = new PhysicsConfig(
            EnableBallisticArcs: true,
            MaxBeltRatePerSecond: 20.0,
            MaxTotalObjects: 80,
            MaxDroppedItems: 200,
            BeltSpeedCellsPerSecond: 4.0,
            AllowMixedItemsOnLine: true,
            AllowBackboardFreefall: true);

        return new FactoryPreset(
            Id: "demo_stage15_platforms_teleporters",
            DisplayName: "3D Etapa 15 · Plataforma 2º Andar + Teleporters + Borda Sell",
            Catalog: catalog,
            DefaultRuleset: new Voxel3DRuleset("Factory Sim Plataformas 3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: true),
            DefaultBuildArea: space.OverallBounds,
            DefaultTargetItemId: "quantum core",
            DefaultTargetRate: 5.0,
            DefaultBuildSpace: space,
            DefaultTransportPieces: TransportPieceFixtures.CreateFactorySimulatorDefaults(20.0, allowElevator: false, includeLongBelts: true, includeTeleporter: true),
            DefaultMaxBeltRate: 20.0,
            DefaultPhysics: physics);
    }
    /// <summary>
    /// Preset 8 (Etapa 18): SellZone Auto-Posicionável com Tamanho Variável (1x1x1 até 6x1x2).
    /// Mude a taxa (ex.: 15/s -> 55/s) para ver a SellZone crescer e se reposicionar sozinha junto às máquinas!
    /// </summary>
    public static FactoryPreset CreateStage18AutoSellZonePreset()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("Cobalt Ore", "Minério de Cobalto", FlowChannel.Solid, unitValue: 4));
        catalog.RegisterItem(new ItemDef("Cobalt Bar", "Barra de Cobalto", FlowChannel.Solid, unitValue: 22));

        catalog.RegisterMachine(new MachineDef("Cobalt Drill", new GridCoord3D(2, 1, 2), "Broca Cobalto", 1.0,
            purchasePrice: 400, ports: new[]
            {
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            }));

        catalog.RegisterMachine(new MachineDef("Cobalt Smelter", new GridCoord3D(2, 1, 2), "Fornalha Cobalto", 1.0,
            purchasePrice: 900, ports: new[]
            {
                new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, 20.0, required: true),
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
            }));

        catalog.RegisterRecipe(new RecipeDef("drill-cobalt", 1.0, "cobalt drill", null,
            new Dictionary<string, double> { ["cobalt ore"] = 20 }, "Extrair Cobalto (20/s)"));
        catalog.RegisterRecipe(new RecipeDef("smelt-cobalt", 1.0, "cobalt smelter",
            new Dictionary<string, double> { ["cobalt ore"] = 20 },
            new Dictionary<string, double> { ["cobalt bar"] = 20 }, "Fundir Cobalto (20/s)"));

        var autoSell = new FixedAnchor(
            instanceId: "auto-sell-zone",
            displayName: "Auto SellZone",
            kind: FixedAnchorKind.SellZone,
            origin: GridCoord3D.Zero,
            size: new GridCoord3D(2, 1, 1),
            ports: FixedAnchor.CreateEdgePorts(new GridCoord3D(2, 1, 1), Direction3D.North, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true, idPrefix: "sell"),
            placementMode: AnchorPlacementMode.AutoPlaceVariableSize,
            minSize: new GridCoord3D(1, 1, 1),
            maxSize: new GridCoord3D(6, 1, 2),
            autoGenerateEdgePorts: true,
            autoPortFace: Direction3D.North,
            autoPortChannel: FlowChannel.Solid,
            autoPortMaxRate: 20.0,
            autoPortAcceptsMultipleItems: true);

        var space = new BuildSpace(
            allowedRegions: new[] { new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(18, 6, 12)) },
            fixedAnchors: new[] { autoSell });

        var physics = new PhysicsConfig(
            EnableBallisticArcs: true,
            MaxBeltRatePerSecond: 20.0,
            BeltSpeedCellsPerSecond: 4.0,
            AllowMixedItemsOnLine: true,
            AllowBackboardFreefall: true);

        return new FactoryPreset(
            Id: "demo_stage18_auto_sellzone",
            DisplayName: "3D Etapa 18 · Auto-SellZone (Posição & Tam. Variável)",
            Catalog: catalog,
            DefaultRuleset: new Voxel3DRuleset("Factory Sim Auto-SellZone", maxHeightY: 6, supportsFreefall: true),
            DefaultBuildArea: space.OverallBounds,
            DefaultTargetItemId: "cobalt bar",
            DefaultTargetRate: 55.0,
            DefaultBuildSpace: space,
            DefaultTransportPieces: TransportPieceFixtures.CreateFactorySimulatorDefaults(20.0, includeLongBelts: true),
            DefaultMaxBeltRate: 20.0,
            DefaultPhysics: physics);
    }
}

internal static class TransportPieceFixtures
{
    public static IReadOnlyList<TransportPieceDef> CreateFactorySimulatorDefaults(
        double beltCapPerSecond = 20.0,
        bool allowElevator = false,
        bool includeLongBelts = true,
        bool includeTeleporter = false)
    {
        var list = new List<TransportPieceDef>
        {
            TransportPieceDef.CreateStraightBelt("short_conveyor", "Short Conveyor (1x1)", FlowChannel.Solid, 1, beltCapPerSecond, 1.0, objectCount: 1, allowsTurns: true)
        };

        if (includeLongBelts)
        {
            list.Add(TransportPieceDef.CreateStraightBelt("long_conveyor_2", "Medium Conveyor (1x2)", FlowChannel.Solid, 2, beltCapPerSecond, 1.85, objectCount: 1));
            list.Add(TransportPieceDef.CreateStraightBelt("long_conveyor_4", "Long Conveyor (1x4)", FlowChannel.Solid, 4, beltCapPerSecond, 3.45, objectCount: 1));
        }

        list.AddRange(new[]
        {
            new TransportPieceDef("ramp_up_2x2", "Ramp Conveyor Up (2x2)", FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
                exitLocalOffset: new GridCoord3D(2, 1, 0),
                sweptLocalCells: new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 1, 0), new GridCoord3D(2, 1, 0) },
                maxRatePerSecond: beltCapPerSecond, routingCost: 3.4, objectCount: 1),

            new TransportPieceDef("ramp_down_2x2", "Ramp Conveyor Down (2x2)", FlowChannel.Solid, TransportSegmentKind.RampOrLiftDown,
                exitLocalOffset: new GridCoord3D(2, -1, 0),
                sweptLocalCells: new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, -1, 0), new GridCoord3D(2, -1, 0) },
                maxRatePerSecond: beltCapPerSecond, routingCost: 3.0, objectCount: 1),

            new TransportPieceDef("freefall_drop", "Freefall Drop", FlowChannel.Solid, TransportSegmentKind.FreefallDrop,
                exitLocalOffset: new GridCoord3D(0, -1, 0),
                sweptLocalCells: new[] { new GridCoord3D(0, -1, 0) },
                maxRatePerSecond: beltCapPerSecond, routingCost: 0.45, objectCount: 0),

            new TransportPieceDef("backboard_drop", "Anteparo de queda", FlowChannel.Solid, TransportSegmentKind.FreefallDrop,
                new GridCoord3D(0, -1, 0), new[] { new GridCoord3D(0, -1, 0) },
                maxRatePerSecond: beltCapPerSecond, routingCost: 0.7, objectCount: 1),

            TransportPieceDef.CreateJunctionPiece("splitter_merger", "Splitter / Merger", FlowChannel.Solid,
                isSplitter: true, isMerger: true, isFilter: false, maxRatePerSecond: beltCapPerSecond,
                buildCost: new Dictionary<string, double> { ["money"] = 120 }),

            TransportPieceDef.CreateJunctionPiece("filter_splitter", "Filter Splitter", FlowChannel.Solid,
                isSplitter: true, isMerger: false, isFilter: true, maxRatePerSecond: beltCapPerSecond,
                buildCost: new Dictionary<string, double> { ["money"] = 250 }),

            new TransportPieceDef("pipe_horiz", "Fluid Pipe", FlowChannel.Fluid, TransportSegmentKind.BeltOrPipe,
                new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) }, maxRatePerSecond: 125.0, routingCost: 1.0, objectCount: 1, allowsTurns: true),
            new TransportPieceDef("pipe_up", "Fluid Pipe Up", FlowChannel.Fluid, TransportSegmentKind.RampOrLiftUp,
                new GridCoord3D(0, 1, 0), new[] { new GridCoord3D(0, 1, 0) }, maxRatePerSecond: 125.0, routingCost: 2.2, objectCount: 1),
            new TransportPieceDef("pipe_down", "Fluid Pipe Down", FlowChannel.Fluid, TransportSegmentKind.RampOrLiftDown,
                new GridCoord3D(0, -1, 0), new[] { new GridCoord3D(0, -1, 0) }, maxRatePerSecond: 125.0, routingCost: 2.0, objectCount: 1),

            new TransportPieceDef("gas_duct", "Gas Duct", FlowChannel.Gas, TransportSegmentKind.BeltOrPipe,
                new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) }, maxRatePerSecond: 125.0, routingCost: 1.0, objectCount: 1),
            new TransportPieceDef("power_cable", "Power Cable", FlowChannel.Energy, TransportSegmentKind.BeltOrPipe,
                new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) }, maxRatePerSecond: 1000.0, routingCost: 0.8, objectCount: 1)
        });

        if (allowElevator)
        {
            list.Add(new TransportPieceDef(
                "elevator_up", "Elevator Container", FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
                new GridCoord3D(0, 1, 0), new[] { new GridCoord3D(0, 1, 0) },
                maxRatePerSecond: beltCapPerSecond, routingCost: 4.5, objectCount: 1));
        }

        if (includeTeleporter)
        {
            list.Add(TransportPieceDef.CreateTeleporter(
                "teleporter_pair", "Teleporter (Par)", FlowChannel.Solid,
                maxRatePerSecond: beltCapPerSecond, routingCost: 9.0,
                buildCost: new Dictionary<string, double> { ["money"] = 1500 }, objectCount: 2));
        }

        return list;
    }
}
