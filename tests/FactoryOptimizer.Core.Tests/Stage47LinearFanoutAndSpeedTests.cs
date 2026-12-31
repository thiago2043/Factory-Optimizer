using System.Diagnostics;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;
using Xunit.Abstractions;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testes genéricos das otimizações de desempenho (AnchorAutoPlacer e aborto rápido no roteador)
/// e do posicionador genérico de cadeias lineares com retiradas laterais (LinearFanoutBusPlacer).
/// </summary>
public sealed class Stage47LinearFanoutAndSpeedTests(ITestOutputHelper output)
{
    [Fact]
    public void AnchorAutoPlacer_Dense165MachineLayout_CompletesFastAndValid()
    {
        var rawDef = new MachineDef("ext_densa", new GridCoord3D(5, 5, 5), ports:
        [
            new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)
        ]);
        var procDef = new MachineDef("proc_denso", new GridCoord3D(5, 3, 4), ports:
        [
            new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, isBeltInput: true),
            new PortDef("out", new GridCoord3D(4, 0, 0), Direction3D.East, PortDirection.Output)
        ]);
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("bruto", "Bruto", FlowChannel.Solid, isRawResource: true));
        catalog.RegisterItem(new ItemDef("produto", "Produto", FlowChannel.Solid, unitValue: 100));
        catalog.RegisterMachine(rawDef);
        catalog.RegisterMachine(procDef);
        catalog.RegisterRecipe(new RecipeDef("r_ext", 5, "ext_densa", new Dictionary<string, double>(), new Dictionary<string, double> { ["bruto"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_proc", 1, "proc_denso", new Dictionary<string, double> { ["bruto"] = 1 }, new Dictionary<string, double> { ["produto"] = 1 }));
        catalog.RegisterTransportPiece(new TransportPieceDef("belt2x1", "Belt 2x1", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(1, 0, 0),
            [new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1)], 4,
            connections: new TransportConnections(
                [],
                [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)],
                BeltInputs: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)])));

        var sellTemplate = new FixedAnchor(
            "sell_auto", "Sell", FixedAnchorKind.SellZone,
            GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            ports: Enumerable.Range(0, 3).SelectMany(z => Enumerable.Range(0, 3).Select(x =>
                new PortDef($"s-{x}-{z}", new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input))).ToList(),
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize,
            autoPortFace: Direction3D.Up,
            useManualPorts: true);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(60, 14, 60))], [], [sellTemplate]);
        var ruleset = new Voxel3DRuleset(requireGroundOrSupport: false);
        var physics = new PhysicsConfig { AllowDirectCoupling = true, MaxBeltRatePerSecond = 4 };
        var layout = new FactoryLayout(space.WithoutAutoPlacedAnchors(), ruleset, physics);

        var exts = new List<MachineInstance>();
        var procs = new List<MachineInstance>();
        int idx = 0;
        for (int z = 0; z < 50 && procs.Count < 65; z += 5)
        {
            for (int x = 0; x < 50 && procs.Count < 65; x += 7)
            {
                idx++;
                var inst = new MachineInstance($"p#{idx}", procDef, new GridCoord3D(x, 0, z), 0, "r_proc");
                layout.AddPlaceable(inst);
                procs.Add(inst);
            }
        }
        for (int y = 4; y <= 9; y += 5)
        {
            for (int z = 0; z < 50 && exts.Count < 100; z += 6)
            {
                for (int x = 0; x < 55 && exts.Count < 100; x += 6)
                {
                    idx++;
                    var inst = new MachineInstance($"e#{idx}", rawDef, new GridCoord3D(x, y, z), 0, "r_ext");
                    layout.AddPlaceable(inst);
                    exts.Add(inst);
                }
            }
        }
        Assert.Equal(165, exts.Count + procs.Count);

        var instancesByRecipe = new Dictionary<string, IReadOnlyList<MachineInstance>>(StringComparer.OrdinalIgnoreCase)
        {
            ["r_ext"] = exts,
            ["r_proc"] = procs
        };
        var allocs = new[]
        {
            new RecipeAllocation("r_ext", "ext_densa", exts.Count, exts.Count, exts.Count * 0.2, 0, 0,
                new Dictionary<string, double>(), new Dictionary<string, double> { ["bruto"] = exts.Count * 0.2 }),
            new RecipeAllocation("r_proc", "proc_denso", procs.Count, procs.Count, procs.Count, 0, 0,
                new Dictionary<string, double> { ["bruto"] = procs.Count }, new Dictionary<string, double> { ["produto"] = procs.Count })
        };
        var empty = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["produto"] = procs.Count };
        var plan = new ProductionPlan(ProductionSolveStatus.Optimal, "Denso", 0, allocs,
            new Dictionary<string, double> { ["ext_densa"] = exts.Count, ["proc_denso"] = procs.Count },
            new Dictionary<string, int> { ["ext_densa"] = exts.Count, ["proc_denso"] = procs.Count },
            empty, empty, ProductionFlows.Build(allocs, empty, targets, empty, 1e-7, null, catalog),
            0, 0, 0, targetRates: targets);

        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };
        var sw = Stopwatch.StartNew();
        var updatedSpace = AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, layout, space, instancesByRecipe, routing);
        sw.Stop();

        output.WriteLine($"AnchorAutoPlacer 165m: {sw.ElapsedMilliseconds}ms, sells={updatedSpace.FixedAnchors.Count}");
        Assert.True(sw.ElapsedMilliseconds < 3_000, $"AnchorAutoPlacer demorou {sw.ElapsedMilliseconds}ms (>= 3000ms).");
        foreach (var anchor in updatedSpace.FixedAnchors)
        {
            var b = anchor.Bounds;
            for (int y = b.Min.Y; y < b.MaxExclusive.Y; y++)
                for (int z = b.Min.Z; z < b.MaxExclusive.Z; z++)
                    for (int x = b.Min.X; x < b.MaxExclusive.X; x++)
                        Assert.False(layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, y, z)),
                            $"Âncora {anchor.InstanceId} colidiu em ({x},{y},{z}).");
        }
    }

    [Theory]
    [InlineData(2, true, -7, -11)]
    [InlineData(3, false, 0, 0)]
    [Trait("Category", "Integration")]
    public void LinearFanoutBus_CustomRenamedTwoAndThreeStageChains_ZeroHardcodeAndSteadyState(
        int fastStageCount, bool nonUnitYield, int originX, int originZ)
    {
        string raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json"));
        raw = raw
            .Replace("\"resinite ore\"", "\"minerio_alfa\"", StringComparison.Ordinal)
            .Replace("\"resinite ingot\"", "\"lingote_alfa\"", StringComparison.Ordinal)
            .Replace("\"resinite wire\"", "\"fio_alfa\"", StringComparison.Ordinal)
            .Replace("\"resinite fibers\"", "\"fibra_alfa\"", StringComparison.Ordinal)
            .Replace("\"resinite plate\"", "\"chapa_alfa\"", StringComparison.Ordinal)
            .Replace("\"resinite gear\"", "\"peca_lenta_z\"", StringComparison.Ordinal)
            .Replace("\"resinite mesh\"", "\"malha_lenta_z\"", StringComparison.Ordinal);
        var project = new JsonProjectRepository().Deserialize(raw);
        var catalog = project.Catalog;

        string targetProduct = fastStageCount == 2 ? "peca_lenta_z" : "malha_lenta_z";
        if (nonUnitYield && fastStageCount == 2)
        {
            var plateRec = catalog.Recipes["resinite plate craft"];
            catalog.RemoveRecipe(plateRec.Id);
            catalog.RegisterRecipe(new RecipeDef("prensa_dobro_alfa", plateRec.DurationSeconds, plateRec.MachineReference,
                plateRec.Inputs, new Dictionary<string, double> { ["chapa_alfa"] = 2 },
                inputPositions: plateRec.InputPositions, outputPorts: plateRec.OutputPorts,
                preserveStacks: plateRec.PreserveStacks));
        }

        var shiftedRegion = new BoundingBox3D(new GridCoord3D(originX, 0, originZ), new GridCoord3D(30, 14, 30));
        var space = new BuildSpace([shiftedRegion], [], project.BuildSpace.FixedAnchors);
        var routing = RoutingOptions.FromPhysics(project.Physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };
        var sw = Stopwatch.StartNew();
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(
            catalog, new PlotProfitRequest(focusItemId: targetProduct),
            space, project.Ruleset, new PlacementOptions { UseRepeatableModules = true },
            routing, project.Physics);
        sw.Stop();

        output.WriteLine($"Custom fanout stages={fastStageCount} yield2={nonUnitYield} origin=({originX},{originZ}): {sw.ElapsedMilliseconds}ms, profit=${report.ActualNetProfitPerMinute:N0}/min, msg={report.Message}");
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);
        Assert.True(report.Layout!.Routes.Values.Any(r => r.IsSidePickup), "Esperava retiradas laterais no layout gerado.");

        var (before, after) = TransportTimeline.MeasureProduction(report.Layout, catalog, slowestCycle: 6.25);
        Assert.False(before.Truncated || after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        Assert.True(after.Machines.Sum(m => m.WaitingUnitsOutside) <= before.Machines.Sum(m => m.WaitingUnitsOutside) + 2,
            $"Fila crescente: {before.Machines.Sum(m => m.WaitingUnitsOutside)} -> {after.Machines.Sum(m => m.WaitingUnitsOutside)}");
    }

    [Theory]
    [InlineData("resinite gear")]
    [InlineData("titanium gear")]
    [InlineData("superwood table")]
    [InlineData("basic circuit")]
    [InlineData("resinite mesh")]
    [Trait("Category", "Integration")]
    public void LinearFanoutBus_RealT3LCatalog_AllFiveLinearAssemblerProducts(string product)
    {
        var project = new JsonProjectRepository().Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json")));
        var catalog = project.Catalog;
        var routing = RoutingOptions.FromPhysics(project.Physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };

        var sw = Stopwatch.StartNew();
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(
            catalog, new PlotProfitRequest(focusItemId: product),
            project.BuildSpace, project.Ruleset, new PlacementOptions { UseRepeatableModules = true },
            routing, project.Physics);
        sw.Stop();

        output.WriteLine($"T3-L {product}: {sw.ElapsedMilliseconds}ms, profit=${report.ActualNetProfitPerMinute:N0}/min, machines={report.Layout?.Placeables.Count}, msg={report.Message}");
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);
        Assert.True(report.Layout!.Routes.Values.Any(r => r.IsSidePickup), $"Esperava retiradas laterais para {product}.");

        var (before, after) = TransportTimeline.MeasureProduction(report.Layout, catalog, slowestCycle: 6.25);
        Assert.False(before.Truncated || after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        Assert.True(after.Machines.Sum(m => m.WaitingUnitsOutside) <= before.Machines.Sum(m => m.WaitingUnitsOutside) + 2,
            $"Fila crescente em {product}: {before.Machines.Sum(m => m.WaitingUnitsOutside)} -> {after.Machines.Sum(m => m.WaitingUnitsOutside)}");
    }
}
