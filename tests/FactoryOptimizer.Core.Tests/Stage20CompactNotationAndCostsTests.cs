using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Tests;

public class Stage20CompactNotationAndCostsTests
{
    [Theory]
    [InlineData("25", 25.0)]
    [InlineData("$1500", 1500.0)]
    [InlineData("1,5", 1.5)]
    [InlineData("1.5K", 1_500.0)]
    [InlineData("2.5m", 2_500_000.0)]
    [InlineData("3 B", 3_000_000_000.0)]
    [InlineData("1.25T", 1.25e12)]
    [InlineData("4Qa", 4e15)]
    [InlineData("2.5Qi", 2.5e18)]
    [InlineData("7Sx", 7e21)]
    [InlineData("1.5Dc", 1.5e33)]
    [InlineData("2Vg", 2e63)]
    [InlineData("1Ce", 1e303)]
    [InlineData("1e6", 1_000_000.0)]
    [InlineData("2.5E+12", 2.5e12)]
    [InlineData("5e-2", 0.05)]
    public void CompactNumberParser_ParsesStandardScientificAndAbbreviated(string input, double expected)
    {
        Assert.True(CompactNumberParser.TryParse(input, out double parsed), $"Falhou ao ler '{input}'");
        double tol = Math.Max(1e-9, Math.Abs(expected) * 1e-12);
        Assert.InRange(parsed, expected - tol, expected + tol);
    }

    [Theory]
    [InlineData("-10")]
    [InlineData("abc")]
    [InlineData("1e309")]
    [InlineData("10Zzz")]
    public void CompactNumberParser_RejectsInvalidOrOverflowInputs(string input)
    {
        Assert.False(CompactNumberParser.TryParse(input, out _));
    }

    [Fact]
    public void ParseCostExpression_SupportsMoneyResourcesScientificAndAbbreviated()
    {
        var (money1, res1) = CompactNumberParser.ParseCostExpression("1.5M");
        Assert.Equal(1_500_000.0, money1, 6);
        Assert.Empty(res1);

        var (money2, res2) = CompactNumberParser.ParseCostExpression("2.5e6, iron plate: 1.5K, gem: 4Qa");
        Assert.Equal(2_500_000.0, money2, 6);
        Assert.Equal(1_500.0, res2["iron plate"], 6);
        Assert.Equal(4e15, res2["gem"], 6);

        var (money3, res3) = CompactNumberParser.ParseCostExpression("money: 500K, cash: 500K, token: 20");
        Assert.Equal(1_000_000.0, money3, 6);
        Assert.Equal(20.0, res3["token"], 6);
    }

    [Fact]
    public void ItemDef_MachineDef_And_TransportPieceDef_EstimateNestedResourceValuesSafely()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("gem", "Gema", unitValue: 1_000.0));
        catalog.RegisterItem(new ItemDef("relic", "Reliquia", unitValue: 500.0,
            resourceValues: new Dictionary<string, double> { ["gem"] = 2.0 }));

        Assert.Equal(2_500.0, catalog.Items["relic"].EstimateTotalMoneyValue(catalog), 6);

        var machine = new MachineDef("mega miner", GridCoord3D.One,
            purchasePrice: 2.5e12,
            buildCost: new Dictionary<string, double> { ["relic"] = 4.0 });
        Assert.Equal(2.5e12 + 10_000.0, machine.EstimateUnitMoneyCost(catalog), 2);

        var belt = new TransportPieceDef(
            "mega belt", "Mega Esteira", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) },
            buildCost: new Dictionary<string, double> { ["money"] = 3e9, ["relic"] = 2.0 });
        Assert.Equal(3e9 + 5_000.0, belt.EstimateUnitMoneyCost(catalog), 2);

        // Ciclo proposital entre itens nao deve causar StackOverflow
        catalog.RegisterItem(new ItemDef("loop-a", "A", unitValue: 10.0,
            resourceValues: new Dictionary<string, double> { ["loop-b"] = 1.0 }));
        catalog.RegisterItem(new ItemDef("loop-b", "B", unitValue: 20.0,
            resourceValues: new Dictionary<string, double> { ["loop-a"] = 1.0 }));
        Assert.Equal(30.0, catalog.Items["loop-a"].EstimateTotalMoneyValue(catalog), 6);
    }

    [Fact]
    public void AnchorAutoPlacer_ReplicatesSellZoneWhenCheaperThanLongBelts()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("wire", "Fio", FlowChannel.Solid, unitValue: 200));
        catalog.RegisterMachine(new MachineDef("maker", new GridCoord3D(2, 1, 2), ports:
        [
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        ]));
        catalog.RegisterRecipe(new RecipeDef("make_wire", 1.0, "maker",
            inputs: new Dictionary<string, double>(),
            outputs: new Dictionary<string, double> { ["wire"] = 2.0 }));
        catalog.RegisterTransportPiece(new TransportPieceDef(
            "belt", "Esteira", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) },
            buildCost: new Dictionary<string, double> { ["money"] = 100.0 }));

        var sellTemplate = new FixedAnchor(
            "sell-1", "Sell Zone", FixedAnchorKind.SellZone,
            GridCoord3D.Zero, new GridCoord3D(2, 1, 2),
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize,
            autoGenerateEdgePorts: true,
            purchasePrice: 50.0);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(24, 4, 24))], fixedAnchors: [sellTemplate]);
        var layout = new FactoryLayout(space, new Voxel3DRuleset());
        var m1 = new MachineInstance("make_wire#1", catalog.Machines["maker"], new GridCoord3D(2, 0, 2), 0, "make_wire");
        var m2 = new MachineInstance("make_wire#2", catalog.Machines["maker"], new GridCoord3D(2, 0, 20), 0, "make_wire");
        layout.AddPlaceable(m1);
        layout.AddPlaceable(m2);

        var plan = new ProductionPlan(
            ProductionSolveStatus.Optimal,
            "ok",
            1,
            new[]
            {
                new RecipeAllocation(
                    "make_wire", "maker", 2.0, 2, 2.0, 0.0, 8.0,
                    new Dictionary<string, double>(),
                    new Dictionary<string, double> { ["wire"] = 4.0 })
            },
            new Dictionary<string, double> { ["maker"] = 2.0 },
            new Dictionary<string, int> { ["maker"] = 2 },
            new Dictionary<string, double>(),
            new Dictionary<string, double>(),
            new[] { new ItemFlowRequirement("wire", "make_wire", "TARGET:wire", 4.0) },
            0.0,
            0.0);

        var instances = new Dictionary<string, IReadOnlyList<MachineInstance>> { ["make_wire"] = [m1, m2] };
        var resultSpace = AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, layout, space, instances);
        int sellCount = resultSpace.FixedAnchors.Count(a => a.Kind == FixedAnchorKind.SellZone);
        Assert.Equal(2, sellCount);

        // Re-executar sobre o espaco resultante nao deve duplicar copias #auto em cascata
        var rerunSpace = AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, layout, resultSpace, instances);
        Assert.Equal(2, rerunSpace.FixedAnchors.Count(a => a.Kind == FixedAnchorKind.SellZone));
    }

    [Fact]
    public void VerticalFreefall_DoesNotEnterLateralSellZonePortOneBlockBeside()
    {
        var minerDef = new MachineDef("miner", new GridCoord3D(2, 2, 2), ports:
        [
            new PortDef("out-1", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)
        ]);

        // SellZone em (5,0,2)..(8,1,5) apenas com porta lateral Leste (vizinho externo em X=8)
        var sellLateralOnly = new FixedAnchor(
            "sell-lat", "Sell Zone Lateral", FixedAnchorKind.SellZone,
            new GridCoord3D(5, 0, 2), new GridCoord3D(3, 1, 3),
            ports: [new PortDef("sell-east", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Input, capturesAirborne: true, captureHeight: 2)]);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 8, 8))], fixedAnchors: [sellLateralOnly]);
        var layout = new FactoryLayout(space, new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false));
        var miner = new MachineInstance("m1", minerDef, new GridCoord3D(6, 5, 2)); // saida em (7,5,2) East -> cai em X=8, Z=2 (1 bloco ao lado da SellZone)
        layout.AddPlaceable(miner);

        var router = new PathFinder3DRouter();
        var net = new RouteNetRequest("drop-beside", "ore", FlowChannel.Solid, 1.0,
            miner.GetExternalPorts()[0], sellLateralOnly.GetExternalPorts()[0]);

        var res = router.RouteAll(layout, [net], new RoutingOptions
        {
            AllowBackboardFreefall = true,
            EnableBallisticArcs = false,
            TransportPieces = Array.Empty<TransportPieceDef>()
        });

        // Queda livre 1 bloco ao lado NAO pode ser sugada pela face lateral
        Assert.False(res.CongestionResolved);
        Assert.Empty(res.Routes);

        // Ja com porta voltada para cima (Up) diretamente abaixo da queda em X=8, deve funcionar
        var sellTop = new FixedAnchor(
            "sell-top", "Sell Zone Top", FixedAnchorKind.SellZone,
            new GridCoord3D(8, 0, 2), new GridCoord3D(1, 1, 1),
            ports: [new PortDef("sell-up", new GridCoord3D(0, 0, 0), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2)]);
        var spaceTop = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 8, 8))], fixedAnchors: [sellTop]);
        var layoutTop = new FactoryLayout(spaceTop, new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false));
        layoutTop.AddPlaceable(miner);

        var netTop = new RouteNetRequest("drop-top", "ore", FlowChannel.Solid, 1.0,
            miner.GetExternalPorts()[0], sellTop.GetExternalPorts()[0]);
        var resTop = router.RouteAll(layoutTop, [netTop], new RoutingOptions
        {
            AllowBackboardFreefall = true,
            EnableBallisticArcs = false,
            TransportPieces = Array.Empty<TransportPieceDef>()
        });
        Assert.True(resTop.CongestionResolved);
        Assert.Single(resTop.Routes);
    }

    [Fact]
    public void PlotProfitOptimizer_FixedBudget_FindsPressurizedWoodChainInsteadOfRawCopperOre()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("copper ore", "Copper Ore", unitValue: 45));
        catalog.RegisterItem(new ItemDef("copper ingot", "Copper Ingot", unitValue: 85));
        catalog.RegisterItem(new ItemDef("copper wire", "Copper Wire", unitValue: 225));
        catalog.RegisterItem(new ItemDef("wood", "Wood", unitValue: 10));
        catalog.RegisterItem(new ItemDef("wood boards", "Wood Boards", unitValue: 25));
        catalog.RegisterItem(new ItemDef("pressurized wood", "Pressurized Wood", unitValue: 65));

        static PortDef[] BuildAllAroundProcessorPorts(int sx, int sy, int sz)
        {
            var ports = new List<PortDef>
            {
                new("out-1", new GridCoord3D(sx - 1, 0, System.Math.Min(1, sz - 1)), Direction3D.East, PortDirection.Output),
                new("out-2", new GridCoord3D(sx - 1, 0, 0), Direction3D.East, PortDirection.Output)
            };
            int idx = 1;
            for (int x = 0; x < sx; x++)
            {
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(x, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: true));
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(x, 0, sz - 1), Direction3D.South, PortDirection.Input, acceptsMultipleItems: true));
                for (int z = 0; z < sz; z++)
                    ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(x, sy - 1, z), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            }
            for (int z = 0; z < sz; z++)
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, acceptsMultipleItems: true));
            return ports.ToArray();
        }

        catalog.RegisterMachine(new MachineDef("copper mine basic", new GridCoord3D(5, 5, 5), purchasePrice: 3000, tags: ["@miner"],
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterMachine(new MachineDef("tree farm basic", new GridCoord3D(5, 7, 5), purchasePrice: 1750, tags: ["@miner"],
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterMachine(new MachineDef("furnace", new GridCoord3D(5, 2, 3), purchasePrice: 4500, ports: BuildAllAroundProcessorPorts(5, 2, 3)));
        catalog.RegisterMachine(new MachineDef("extruder", new GridCoord3D(5, 2, 6), purchasePrice: 12000, ports: BuildAllAroundProcessorPorts(5, 2, 6)));
        catalog.RegisterMachine(new MachineDef("cutter", new GridCoord3D(5, 2, 2),
            buildCost: new Dictionary<string, double> { ["money"] = 120 }, ports: BuildAllAroundProcessorPorts(5, 2, 2)));
        catalog.RegisterMachine(new MachineDef("press", new GridCoord3D(5, 2, 4), purchasePrice: 1470, ports: BuildAllAroundProcessorPorts(5, 2, 4)));

        catalog.RegisterRecipe(new RecipeDef("copper basic", 10.0, "copper mine basic",
            new Dictionary<string, double>(), new Dictionary<string, double> { ["copper ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper ingot craft", 0.01, "furnace",
            new Dictionary<string, double> { ["copper ore"] = 1 }, new Dictionary<string, double> { ["copper ingot"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper wire craft", 0.01, "extruder",
            new Dictionary<string, double> { ["copper ingot"] = 1 }, new Dictionary<string, double> { ["copper wire"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("wood basic", 10.0, "tree farm basic",
            new Dictionary<string, double>(), new Dictionary<string, double> { ["wood"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("wood boards craft", 0.01, "cutter",
            new Dictionary<string, double> { ["wood"] = 1 }, new Dictionary<string, double> { ["wood boards"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("pressurized wood craft", 0.01, "press",
            new Dictionary<string, double> { ["wood boards"] = 1 }, new Dictionary<string, double> { ["pressurized wood"] = 1 }));

        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef(
            "esteira 2x3", "esteira 2x3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            right.Cell, TransportShape.Parse("3x1x2"),
            buildCost: new Dictionary<string, double> { ["money"] = 100 },
            connections: new TransportConnections([], [right, left], AllExternalInputs: true)));

        var sellPorts = new List<PortDef>();
        int sp = 1;
        for (int x = 0; x < 3; x++)
        {
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, 0), Direction3D.North, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, 2), Direction3D.South, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            for (int z = 0; z < 3; z++)
                sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
        }
        for (int z = 0; z < 3; z++)
        {
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(2, 0, z), Direction3D.East, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
        }

        var sell = new FixedAnchor("sell-zone", "Sell Zone", FixedAnchorKind.SellZone,
            GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            ports: sellPorts,
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize,
            autoGenerateEdgePorts: true,
            useManualPorts: true);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))], fixedAnchors: [sell]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false);
        var physics = PhysicsConfig.Default with
        {
            AllowMixedItemsOnLine = true,
            AllowBackboardFreefall = true,
            EnableBallisticArcs = true,
            AllowDirectCoupling = true,
            FactoryRules =
            [
                new FactoryRule("@miner", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
            ]
        };

        var optimizer = new PlotProfitOptimizer();
        var report = optimizer.OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(cashBudget: 17_550),
            space,
            rules,
            physicsConfig: physics);

        Assert.True(report.IsFeasible, report.Message + " | TRACE:\n" + string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace));
        Assert.True(report.ActualNetProfitPerSecond >= 50.0,
            $"Esperado >= $50/s (cadeia pressurized wood), mas obteve ${report.ActualNetProfitPerSecond:F2}/s | spent=${report.TotalMoneySpent:F0} (infra=${report.InfrastructureMoneySpent:F0}) | TRACE:\n"
            + string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace));
        Assert.True(report.TotalMoneySpent <= 17_550.0 + 1e-6);
        Assert.True(report.InfrastructureMoneySpent <= 500.0 + 1e-6,
            $"Esperado <= 5 esteiras ($500), mas gastou ${report.InfrastructureMoneySpent:F0} em infra.");
    }

    [Fact]
    public void AutoSellZone_DirectCouplesToMultiPortProcessorWithSameFaceBypassInputs()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("rock", "Rock", unitValue: 10));
        catalog.RegisterItem(new ItemDef("stone slab", "Stone Slab", unitValue: 25));

        // Espelha o cutter do t1.fopt.json: 2 saidas East + entradas de bypass na mesma face East + OutputPriority
        var cutterPorts = new List<PortDef>
        {
            new("out-1", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output),
            new("out-2", new GridCoord3D(4, 0, 0), Direction3D.East, PortDirection.Output),
            new("in-w0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
            new("in-w1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input),
            new("in-e0", new GridCoord3D(4, 0, 0), Direction3D.East, PortDirection.Input),
            new("in-e1", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Input)
        };
        var cutterDef = new MachineDef("cutter", new GridCoord3D(5, 2, 2),
            ports: cutterPorts,
            buildCost: new Dictionary<string, double> { ["money"] = 120 },
            outputPriority: ["out-2", "out-1"],
            inputPaths: [new MachinePortPath("in-e0", null, null, true), new MachinePortPath("in-e1", null, null, true)]);

        catalog.RegisterMachine(new MachineDef("stone mine basic", new GridCoord3D(5, 5, 5), purchasePrice: 2000, tags: ["@miner"],
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterMachine(cutterDef);
        catalog.RegisterRecipe(new RecipeDef("rock basic", 10.0, "stone mine basic",
            new Dictionary<string, double>(), new Dictionary<string, double> { ["rock"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("stone slab craft", 0.01, "cutter",
            new Dictionary<string, double> { ["rock"] = 1 }, new Dictionary<string, double> { ["stone slab"] = 1 }));

        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef(
            "esteira 2x3", "esteira 2x3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            right.Cell, TransportShape.Parse("3x1x2"),
            buildCost: new Dictionary<string, double> { ["money"] = 100 },
            connections: new TransportConnections([], [right, left], AllExternalInputs: true)));

        var sellPorts = new List<PortDef>();
        int sp = 1;
        for (int x = 0; x < 3; x++)
        {
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, 0), Direction3D.North, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, 2), Direction3D.South, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            for (int z = 0; z < 3; z++)
                sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
        }
        for (int z = 0; z < 3; z++)
        {
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(2, 0, z), Direction3D.East, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
        }

        var sell = new FixedAnchor("sell-zone", "Sell Zone", FixedAnchorKind.SellZone,
            GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            ports: sellPorts, placementMode: AnchorPlacementMode.AutoPlaceFixedSize,
            autoGenerateEdgePorts: true, useManualPorts: true);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))], fixedAnchors: [sell]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false);
        var physics = PhysicsConfig.Default with
        {
            AllowMixedItemsOnLine = true,
            AllowBackboardFreefall = true,
            AllowDirectCoupling = true,
            FactoryRules =
            [
                new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.ReverseOutputPriority, FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
                new FactoryRule("@miner", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
            ]
        };

        var pipeline = new FactoryOptimizationPipeline();
        var rep = pipeline.Optimize(catalog, new ProductionRequest(new Dictionary<string, double> { ["stone slab"] = 0.1 }),
            space, rules, physicsConfig: physics);

        Assert.True(rep.IsFullyValid,
            $"AllPlaced={rep.Placement?.AllPlaced} AllRouted={rep.Routing?.AllRouted} Failed=[{string.Join(",", rep.Routing?.FailedNetIds ?? [])}] " +
            $"Val=[{string.Join("; ", rep.Validation?.Errors.Select(e => e.Message) ?? [])}] " +
            $"Diag=[{string.Join(" | ", PathFinder3DRouter.LastNetDiagnostics.Select(kv => $"{kv.Key}=>{kv.Value}"))}] " +
            $"Machines=[{string.Join("; ", rep.Layout?.Placeables.Values.OfType<MachineInstance>().Select(m => $"{m.Definition.Id}@{m.Origin}rot{m.RotationQuarterTurns}") ?? [])}] " +
            $"Anchors=[{string.Join("; ", rep.Layout?.Space.FixedAnchors.Select(a => $"{a.InstanceId}@{a.Origin}rot{a.RotationQuarterTurns}") ?? [])}]");
        var sellRoute = Assert.Single(rep.Layout!.Routes.Values.Where(r => r.ItemId == "stone slab"));
        Assert.True(sellRoute.IsDirectCoupling, "A saida do cutter deve acoplar diretamente na SellZone sem gastar esteira.");
    }

    [Fact]
    public void PlotProfitOptimizer_FullT1Catalog_Reaches52PerSecPressurizedWood()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("copper ore", "Copper Ore", unitValue: 45));
        catalog.RegisterItem(new ItemDef("copper ingot", "Copper Ingot", unitValue: 85));
        catalog.RegisterItem(new ItemDef("copper plate", "Copper Plate", unitValue: 100));
        catalog.RegisterItem(new ItemDef("copper wire", "Copper Wire", unitValue: 225));
        catalog.RegisterItem(new ItemDef("rock", "Rock", unitValue: 10));
        catalog.RegisterItem(new ItemDef("stone slab", "Stone Slab", unitValue: 20));
        catalog.RegisterItem(new ItemDef("stone tiles", "Stone Tiles", unitValue: 35));
        catalog.RegisterItem(new ItemDef("wood", "Wood", unitValue: 10));
        catalog.RegisterItem(new ItemDef("wood boards", "Wood Boards", unitValue: 25));
        catalog.RegisterItem(new ItemDef("pressurized wood", "Pressurized Wood", unitValue: 65));

        static (PortDef[] Ports, MachinePortPath[] Paths) BuildT1ProcessorIo(int sx, int sy, int sz)
        {
            var ports = new List<PortDef>
            {
                new("out-1", new GridCoord3D(sx - 1, 0, System.Math.Min(1, sz - 1)), Direction3D.East, PortDirection.Output),
                new("out-2", new GridCoord3D(sx - 1, 0, 0), Direction3D.East, PortDirection.Output)
            };
            var paths = new List<MachinePortPath>();
            int idx = 1;
            for (int x = 0; x < sx; x++)
            {
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(x, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: true));
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(x, 0, sz - 1), Direction3D.South, PortDirection.Input, acceptsMultipleItems: true));
                for (int z = 0; z < sz; z++)
                    ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(x, sy - 1, z), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            }
            for (int z = 0; z < sz; z++)
            {
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, acceptsMultipleItems: true));
                string eastId = $"in-{idx++}";
                ports.Add(new PortDef(eastId, new GridCoord3D(sx - 1, 0, z), Direction3D.East, PortDirection.Input, acceptsMultipleItems: true));
                paths.Add(new MachinePortPath(eastId, null, null, true));
            }
            return (ports.ToArray(), paths.ToArray());
        }

        catalog.RegisterMachine(new MachineDef("copper mine basic", new GridCoord3D(5, 5, 5), purchasePrice: 3000, tags: ["@miner"],
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterMachine(new MachineDef("stone mine basic", new GridCoord3D(5, 5, 5), purchasePrice: 2000, tags: ["@miner"],
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterMachine(new MachineDef("tree farm basic", new GridCoord3D(5, 7, 5), purchasePrice: 1750, tags: ["@miner"],
            ports: [new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)]));

        var (fPorts, fPaths) = BuildT1ProcessorIo(5, 2, 3);
        var (ePorts, ePaths) = BuildT1ProcessorIo(5, 2, 6);
        var (cPorts, cPaths) = BuildT1ProcessorIo(5, 2, 2);
// Espelha exatamente o press do t1.fopt.json: SEM portas North/South (somente West, Up, Down e bypass East)
        static (PortDef[] Ports, MachinePortPath[] Paths) BuildT1PressIo()
        {
            var ports = new List<PortDef>
            {
                new("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true),
                new("out-2", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true)
            };
            var paths = new List<MachinePortPath>();
            int idx = 1;
            foreach (var (y, z) in new[] { (1, 2), (1, 1), (0, 1), (0, 2) })
            {
                string id = $"in-{idx++}";
                ports.Add(new PortDef(id, new GridCoord3D(4, y, z), Direction3D.East, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
                paths.Add(new MachinePortPath(id, null, null, true));
            }
            for (int x = 0; x < 5; x++)
            {
                for (int z = 1; z <= 2; z++)
                {
                    string upId = $"in-{idx++}";
                    ports.Add(new PortDef(upId, new GridCoord3D(x, 1, z), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
                    if (x >= 3) paths.Add(new MachinePortPath(upId, null, null, true));
                    string dnId = $"in-{idx++}";
                    ports.Add(new PortDef(dnId, new GridCoord3D(x, 0, z), Direction3D.Down, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
                    if (x >= 3) paths.Add(new MachinePortPath(dnId, null, null, true));
                }
            }
            foreach (var (y, z) in new[] { (0, 1), (0, 2), (1, 2), (1, 1) })
                ports.Add(new PortDef($"in-{idx++}", new GridCoord3D(0, y, z), Direction3D.West, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            return (ports.ToArray(), paths.ToArray());
        }
        var (pPorts, pPaths) = BuildT1PressIo();

        catalog.RegisterMachine(new MachineDef("furnace", new GridCoord3D(5, 2, 3), purchasePrice: 4500, ports: fPorts, inputPaths: fPaths, outputPriority: ["out-2", "out-1"]));
        catalog.RegisterMachine(new MachineDef("extruder", new GridCoord3D(5, 2, 6), purchasePrice: 12000, ports: ePorts, inputPaths: ePaths, outputPriority: ["out-2", "out-1"]));
        catalog.RegisterMachine(new MachineDef("cutter", new GridCoord3D(5, 2, 2), buildCost: new Dictionary<string, double> { ["money"] = 120 }, ports: cPorts, inputPaths: cPaths, outputPriority: ["out-2", "out-1"]));
        catalog.RegisterMachine(new MachineDef("press", new GridCoord3D(5, 2, 4), purchasePrice: 1470, ports: pPorts, inputPaths: pPaths, outputPriority: ["out-2", "out-1"]));

        catalog.RegisterRecipe(new RecipeDef("copper basic", 10.0, "copper mine basic", new Dictionary<string, double>(), new Dictionary<string, double> { ["copper ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper ingot craft", 0.01, "furnace", new Dictionary<string, double> { ["copper ore"] = 1 }, new Dictionary<string, double> { ["copper ingot"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper plate craft", 0.01, "press", new Dictionary<string, double> { ["copper ingot"] = 1 }, new Dictionary<string, double> { ["copper plate"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper wire craft", 0.01, "extruder", new Dictionary<string, double> { ["copper ingot"] = 1 }, new Dictionary<string, double> { ["copper wire"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("rock basic", 10.0, "stone mine basic", new Dictionary<string, double>(), new Dictionary<string, double> { ["rock"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("stone slab craft", 0.01, "cutter", new Dictionary<string, double> { ["rock"] = 1 }, new Dictionary<string, double> { ["stone slab"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("stone tiles craft", 0.01, "cutter", new Dictionary<string, double> { ["stone slab"] = 1 }, new Dictionary<string, double> { ["stone tiles"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("wood basic", 10.0, "tree farm basic", new Dictionary<string, double>(), new Dictionary<string, double> { ["wood"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("wood boards craft", 0.01, "cutter", new Dictionary<string, double> { ["wood"] = 1 }, new Dictionary<string, double> { ["wood boards"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("pressurized wood craft", 0.01, "press", new Dictionary<string, double> { ["wood boards"] = 1 }, new Dictionary<string, double> { ["pressurized wood"] = 1 }));

        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef(
            "esteira 2x3", "esteira 2x3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            right.Cell, TransportShape.Parse("3x1x2"),
            buildCost: new Dictionary<string, double> { ["money"] = 100 },
            connections: new TransportConnections([], [right, left], AllExternalInputs: true)));

        var sellPorts = new List<PortDef>();
        int sp = 1;
        for (int x = 0; x < 3; x++)
        {
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, 0), Direction3D.North, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, 2), Direction3D.South, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            for (int z = 0; z < 3; z++)
                sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
        }
        for (int z = 0; z < 3; z++)
        {
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
            sellPorts.Add(new PortDef($"sell-{sp++}", new GridCoord3D(2, 0, z), Direction3D.East, PortDirection.Input, capturesAirborne: true, captureHeight: 2, acceptsMultipleItems: true));
        }

        var sell = new FixedAnchor("sell-zone", "Sell Zone", FixedAnchorKind.SellZone,
            GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            ports: sellPorts, placementMode: AnchorPlacementMode.AutoPlaceFixedSize,
            autoGenerateEdgePorts: true, useManualPorts: true);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))], fixedAnchors: [sell]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false);
        var physics = PhysicsConfig.Default with
        {
            AllowMixedItemsOnLine = true,
            AllowBackboardFreefall = true,
            EnableBallisticArcs = true,
            AllowDirectCoupling = true,
            FactoryRules =
            [
                new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.ReverseOutputPriority, FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
                new FactoryRule("@miner", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
            ]
        };

        var optimizer = new PlotProfitOptimizer();
        var report = optimizer.OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(cashBudget: 17_550),
            space,
            rules,
            physicsConfig: physics);

        Assert.True(report.IsFeasible, report.Message);
        Assert.True(report.ActualNetProfitPerSecond >= 51.9,
            $"Esperado >= $52/s (pressurized wood), mas obteve ${report.ActualNetProfitPerSecond:F2}/s | spent=${report.TotalMoneySpent:F0} (infra=${report.InfrastructureMoneySpent:F0}) | TRACE:\n"
            + string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace));
        Assert.True(report.TotalMoneySpent <= 17_550.0 + 1e-6);
        Assert.True(report.InfrastructureMoneySpent <= 500.0 + 1e-6,
            $"Esperado <= 5 esteiras ($500), mas gastou ${report.InfrastructureMoneySpent:F0} em infra.");
    }
}