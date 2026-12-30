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

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testes genéricos das evoluções do otimizador: empacotamento multi-deck reutilizável,
/// cadeias lineares em camadas com empilhamento pré-processador, barramentos 2+2 estágios,
/// consumidoras não-quadradas e reforço guiado por timeline.
/// </summary>
public sealed class Stage45GenericLayeredAndBusTests
{
    [Fact]
    public void ExtractorDeckPacker_PacksFullCanopyOnSingleAndLShapeSpaces()
    {
        var extDef = new MachineDef("ext", new GridCoord3D(5, 5, 5), ports:
        [
            new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)
        ]);
        var belt = CreateBelt("belt2x1", 1, 2);

        // Plot única 30x14x30: 2 baías duplas (24) + 1 faixa perimetral escalonada (6) = 30/deck × 2 = 60.
        var single = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30)));
        var singlePlan = ExtractorDeckPacker.Pack(single, extDef, belt, deck1Y: 4, deckCount: 2,
            allowDropOne: true, perimeterDeck1Y: 3);
        Assert.Equal(60, singlePlan.TotalCapacity);
        AssertNoOverlap(singlePlan, extDef);

        // Plot em L composta por 3 blocos 30x14x30: 3 × 60 = 180.
        var lShape = new BuildSpace(
        [
            new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(30, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(0, 0, 30), new GridCoord3D(30, 14, 30))
        ]);
        var lPlan = ExtractorDeckPacker.Pack(lShape, extDef, belt, deck1Y: 4, deckCount: 2,
            allowDropOne: true, perimeterDeck1Y: 3);
        Assert.Equal(180, lPlan.TotalCapacity);
        AssertNoOverlap(lPlan, extDef);

        static void AssertNoOverlap(ExtractorCanopyPlan plan, MachineDef def)
        {
            var cells = new HashSet<GridCoord3D>();
            foreach (var slot in plan.Groups.SelectMany(g => g.Slots))
            {
                var size = GridTransform.RotateSizeY(def.Size, slot.Rotation);
                for (int y = slot.Origin.Y; y < slot.Origin.Y + size.Y; y++)
                    for (int z = slot.Origin.Z; z < slot.Origin.Z + size.Z; z++)
                        for (int x = slot.Origin.X; x < slot.Origin.X + size.X; x++)
                            Assert.True(cells.Add(new GridCoord3D(x, y, z)), $"Sobreposição em ({x},{y},{z}).");
            }
        }
    }

    [Theory]
    [InlineData(1, false, 60, 720.0)]
    [InlineData(3, false, 180, 2160.0)]
    [InlineData(2, true, 120, 2880.0)]
    [Trait("Category", "Integration")]
    public void LayeredOptimizerUsesTheAvailableSectorsAndRecipeYield(int sectorCount, bool customRecipe,
        int expectedExtractors, double expectedPerMinute)
    {
        string data = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json"));
        string product = customRecipe ? "tira laminada" : "copper wire";
        if (customRecipe)
            data = data.Replace("\"copper wire\"", "\"tira laminada\"", StringComparison.Ordinal)
                .Replace("\"copper ore\"", "\"minerio cinza\"", StringComparison.Ordinal)
                .Replace("\"copper ingot\"", "\"lingote cinza\"", StringComparison.Ordinal);
        var project = new JsonProjectRepository().Deserialize(data);
        var catalog = project.Catalog;
        if (customRecipe)
        {
            var original = catalog.Recipes["copper wire craft"];
            catalog.RemoveRecipe(original.Id);
            catalog.RegisterRecipe(new RecipeDef("laminacao da tira", original.DurationSeconds, original.MachineReference,
                original.Inputs, new Dictionary<string, double> { [product] = 2 }, inputPositions: original.InputPositions,
                outputPorts: original.OutputPorts, preserveStacks: original.PreserveStacks));

            // Uma peça menor de outro canal não pode virar o coletor da cadeia sólida.
            var tubeCell = new GridCoord3D(1, 0, 0);
            catalog.RegisterTransportPiece(new TransportPieceDef("tubo unitario", "Tubo", FlowChannel.Fluid,
                TransportSegmentKind.BeltOrPipe, tubeCell, [tubeCell], 99,
                connections: new TransportConnections([], [new(tubeCell, Direction3D.East)],
                    InputPorts: [new(tubeCell, Direction3D.West)], BeltInputs: [new(tubeCell, Direction3D.West)])));
        }
        var regions = customRecipe
            ? new[] { new BoundingBox3D(GridCoord3D.Zero, new(30, 14, 30)), new BoundingBox3D(new(30, 0, 0), new(31, 14, 30)) }
            : project.BuildSpace.AllowedRegions.Take(sectorCount).ToArray();
        BoundingBox3D[] blocked = customRecipe ? [new(new(60, 0, 29), new(1, 14, 1))] : [];
        var space = new BuildSpace(regions, blocked, project.BuildSpace.FixedAnchors);
        var pieces = catalog.TransportPieces.Values.ToArray();
        var routing = RoutingOptions.FromPhysics(project.Physics) with { TransportPieces = pieces };
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(catalog, new PlotProfitRequest(focusItemId: product),
            space, project.Ruleset, new PlacementOptions { UseRepeatableModules = true },
            routing, project.Physics);

        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);
        var layout = report.Layout!;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        Assert.Equal(expectedExtractors, machines.Count(m => m.Definition.Id == "copper mine advanced"));
        Assert.Equal(sectorCount, machines.Count(m => m.Definition.Id == "furnace"));
        Assert.Equal(sectorCount, machines.Count(m => m.Definition.Id == "extruder"));
        Assert.Equal(sectorCount, layout.Space.FixedAnchors.Count(a => a.Kind == FixedAnchorKind.SellZone));
        foreach (var region in regions)
            Assert.Contains(machines, machine => machine.Definition.Id == "furnace" && region.Contains(machine.Bounds));

        var (before, after) = TransportTimeline.MeasureProduction(layout, catalog, slowestCycle: 5);
        Assert.False(before.Truncated || after.Truncated);
        Assert.Equal(before.Machines.Sum(machine => machine.WaitingUnitsOutside),
            after.Machines.Sum(machine => machine.WaitingUnitsOutside));
        var sales = layout.Space.FixedAnchors.SelectMany(anchor => anchor.GetExternalPorts()).Select(port => port.Key).ToHashSet();
        double units = after.Deliveries.Where(delivery => delivery.ItemId == product &&
            sales.Contains(layout.Routes[delivery.RouteId].TargetPort.Key)).Sum(delivery => delivery.Units);
        Assert.Equal(expectedPerMinute, units * 60 / after.Seconds, precision: 1);
    }

    [Theory]
    [InlineData(false, 30, 1080.0)]
    [InlineData(true, 24, 864.0)]
    [Trait("Category", "Integration")]
    public void LayeredOptimizerUsesPerimeterWhenTallExtractorsCanBeRouted(bool blockedPerimeter, int extractorsPerSector,
        double expectedPerMinute)
    {
        var project = new JsonProjectRepository().LoadFromFile(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json"));
        var catalog = project.Catalog;
        const string product = "pressurized superwood";
        var routing = RoutingOptions.FromPhysics(project.Physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray()
        };
        var space = project.BuildSpace;
        if (blockedPerimeter)
        {
            // Bloqueia o retorno sob cada coletor lateral, em ambos os eixos, sem ocupar as baías duplas.
            var blocks = space.AllowedRegions.SelectMany(region => new[]
            {
                new BoundingBox3D(region.Min + new GridCoord3D(23, 0, 0), new GridCoord3D(2, 1, 30)),
                new BoundingBox3D(region.Min + new GridCoord3D(0, 0, 23), new GridCoord3D(30, 1, 2))
            });
            space = new BuildSpace(space.AllowedRegions, blocks, space.FixedAnchors);
        }
        var request = new PlotProfitRequest(focusItemId: product, maxTotalMachines: blockedPerimeter ? 78 : null);
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(catalog, request, space, project.Ruleset,
            new PlacementOptions { UseRepeatableModules = true }, routing, project.Physics);
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);

        var layout = report.Layout!;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        foreach (var region in project.BuildSpace.AllowedRegions)
        {
            var local = machines.Where(machine => region.Contains(machine.Bounds)).ToArray();
            Assert.Equal(extractorsPerSector, local.Count(machine => machine.Definition.Id == "superwood tree farm advanced"));
            Assert.Single(local.Where(machine => machine.Definition.Id == "press"));
            Assert.Single(local.Where(machine => machine.Definition.Id == "cutter"));
        }

        // 2.700 colunas permitem no máximo 108 fazendas maciças de 25 células de base.
        if (!blockedPerimeter) Assert.Equal(382_320_000, report.LpUpperBoundProfitPerMinute, precision: 0);
        Assert.Equal(expectedPerMinute * catalog.Items[product].UnitValue, report.ActualNetProfitPerMinute, precision: 0);
        var buyers = layout.Space.FixedAnchors.Where(anchor => anchor.Kind == FixedAnchorKind.SellZone)
            .SelectMany(anchor => anchor.GetExternalPorts()).Select(port => port.Key).ToHashSet();
        var (before, after) = TransportTimeline.MeasureProduction(layout, catalog, slowestCycle: 5);
        Assert.False(before.Truncated || after.Truncated);
        Assert.Equal(0, after.Machines.Sum(machine => machine.WaitingUnitsOutside));
        double sold = after.Deliveries.Where(delivery => delivery.ItemId == product &&
            buyers.Contains(layout.Routes[delivery.RouteId].TargetPort.Key)).Sum(delivery => delivery.Units);
        Assert.Equal(expectedPerMinute, sold * 60 / after.Seconds, precision: 1);
    }

    [Fact]
    public void SidePickupBusPlacer_TwoStagePlusTwoStageChain_BuildsValidSteadyStateFactory()
    {
        var (catalog, plan, ruleset, physics, space) = CreateSyntheticBusScenario(
            consumerSize: new GridCoord3D(6, 4, 6), twoStageChain0: true);
        var pieces = catalog.TransportPieces.Values.ToArray();
        var rOpt = RoutingOptions.FromPhysics(physics) with { TransportPieces = pieces, AllowIntermediateRoutingLayers = true };
        var pOpt = new PlacementOptions { Physics = physics, UseRepeatableModules = false };

        var geom = SidePickupBusPlacer.TryAnalyzeGeometry(catalog, plan, space, ruleset, rOpt);
        Assert.True(geom is not null, $"geom null: allow={space.AllowedRegions.Count} sells={space.FixedAnchors.Count(a => a.IsAutoPlaced)} allocs={string.Join(",", plan.Allocations.Select(a => $"{a.RecipeId}:{a.RoundedMachines}"))} flows={plan.FlowRequirements.Count} pieces={pieces.Length}");
        Assert.NotNull(geom!.Chain0PreRecipeId);
        Assert.NotNull(geom.Chain1PreRecipeId);

        var busPlan = SidePickupBusPlacer.TryBuild(catalog, plan, space, ruleset, pOpt, rOpt);
        Assert.NotNull(busPlan);
        Assert.True(busPlan!.Placement.AllPlaced);
        Assert.Contains(busPlan.Placement.Layout.Placeables.Values.OfType<MachineInstance>(),
            m => m.AssignedRecipeIds.Contains(geom.Chain0PreRecipeId!));
        Assert.Contains(busPlan.Placement.Layout.Placeables.Values.OfType<MachineInstance>(),
            m => m.AssignedRecipeIds.Contains(geom.Chain1PreRecipeId!));

        using var run = new OptimizationRunControl();
        using var scope = OptimizationRunContext.Enter(run);
        var routed = FlowPortMatcher.TryRouteThroughSidePickups(
            catalog, busPlan.EffectivePlan, busPlan.Placement, rOpt, new PathFinder3DRouter(), busPlan);
        Assert.True(routed is not null, run.BuildLogText());
        var validation = LayoutValidationPipeline.CreateDefault().Validate(routed!, pieces, catalog);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));

        var (before, after) = TransportTimeline.MeasureProduction(routed!, catalog, 3.75);
        Assert.False(before.Truncated || after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
    }

    [Fact]
    public void SidePickupBusPlacer_NonSquareConsumer_BuildsValidLayout()
    {
        var (catalog, plan, ruleset, physics, space) = CreateSyntheticBusScenario(
            consumerSize: new GridCoord3D(6, 4, 4), twoStageChain0: false);
        var pieces = catalog.TransportPieces.Values.ToArray();
        var rOpt = RoutingOptions.FromPhysics(physics) with { TransportPieces = pieces, AllowIntermediateRoutingLayers = true };
        var pOpt = new PlacementOptions { Physics = physics, UseRepeatableModules = false };

        var geom = SidePickupBusPlacer.TryAnalyzeGeometry(catalog, plan, space, ruleset, rOpt);
        Assert.True(geom is not null, $"geom null: allow={space.AllowedRegions.Count} sells={space.FixedAnchors.Count(a => a.IsAutoPlaced)} allocs={string.Join(",", plan.Allocations.Select(a => $"{a.RecipeId}:{a.RoundedMachines}"))} flows={plan.FlowRequirements.Count} pieces={pieces.Length}");
        var busPlan = SidePickupBusPlacer.TryBuild(catalog, plan, space, ruleset, pOpt, rOpt);
        Assert.NotNull(busPlan);
        Assert.True(busPlan!.Placement.AllPlaced);
    }

    [Fact]
    public void SidePickupPlanner_TryReinforceBottlenecks_AddsSecondPickupToStarvedBuffer()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("a"));
        catalog.RegisterItem(new ItemDef("b"));
        catalog.RegisterItem(new ItemDef("out"));

        var belt = TransportPieceDef.CreateStraightBelt("belt", "Esteira", FlowChannel.Solid, 1, 4);
        catalog.RegisterTransportPiece(belt);
        var zero = GridCoord3D.Zero;
        var tap = new TransportPieceDef("tap", "Limit", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, zero, [zero], maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(zero, Direction3D.South)],
                InputPorts: [new(zero, Direction3D.North)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1);
        catalog.RegisterTransportPiece(tap);

        // Consumidora com 2 portas distintas para o mesmo buffer 'slotA', permitindo segundo Limit adjacente.
        var machine = new MachineDef("asm", new GridCoord3D(3, 1, 1), ports:
        [
            new PortDef("inA1", new GridCoord3D(0, 0, 0), Direction3D.North, PortDirection.Input),
            new PortDef("inA2", new GridCoord3D(1, 0, 0), Direction3D.North, PortDirection.Input),
            new PortDef("inB", new GridCoord3D(2, 0, 0), Direction3D.North, PortDirection.Input),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.South, PortDirection.Output)
        ],
        buffers: [new MachineBuffer("slotA", 2), new MachineBuffer("slotB", 2)],
        inputPaths:
        [
            new MachinePortPath("inA1", BufferId: "slotA"),
            new MachinePortPath("inA2", BufferId: "slotA"),
            new MachinePortPath("inB", BufferId: "slotB")
        ]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, machine.Id,
            new Dictionary<string, double> { ["a"] = 2, ["b"] = 1 },
            new Dictionary<string, double> { ["out"] = 1 },
            inputPositions: [new RecipePosition("slotA", "a", 2), new RecipePosition("slotB", "b", 1)]));

        var layout = new FactoryLayout(new BoundingBox3D(zero, new GridCoord3D(6, 1, 5)), new Grid2DRuleset());
        var placed = new MachineInstance("asm-1", machine, new GridCoord3D(1, 0, 2), assignedRecipeId: "make");
        layout.AddPlaceable(placed);

        var trunkA = Enumerable.Range(0, 5).Select(x => new TransportCell(new GridCoord3D(x, 0, 0),
            Direction3D.East, Direction3D.East, FlowChannel.Solid, belt.SegmentKind, belt.Id,
            PieceOrigin: new GridCoord3D(x, 0, 0), PieceHeading: Direction3D.East)).ToArray();
        layout.SetRoute(new TransportRoute("trunk-a", "a", FlowChannel.Solid, 2,
            new WorldPort(new PortDef("srcA", zero, Direction3D.East, PortDirection.Output), new GridCoord3D(0, 0, 0), Direction3D.East),
            new WorldPort(new PortDef("endA", zero, Direction3D.West, PortDirection.Input), new GridCoord3D(5, 0, 0), Direction3D.West),
            trunkA, 5));

        var portA1 = placed.GetExternalPorts().Single(p => string.Equals(p.Definition.Id, "inA1", StringComparison.OrdinalIgnoreCase));
        layout.SetRoute(new TransportRoute("pickup-asm-1-slotA", "a", FlowChannel.Solid, 1,
            layout.Routes["trunk-a"].SourcePort, portA1,
            [new TransportCell(new GridCoord3D(1, 0, 1), Direction3D.South, Direction3D.South, FlowChannel.Solid,
                tap.SegmentKind, tap.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.South,
                OutputIndex: 0, PieceEntryCell: new GridCoord3D(1, 0, 1), PieceEntryDirection: Direction3D.South, IsSidePickup: true)],
            1));

        // Relatório temporal simulando buffer slotA faminto (entregou 10 unid. em 60s vs 120 esperadas) e sem fila externa.
        var report = new TransportTimelineResult(60, false, false, 0, 0,
            [new TransportDelivery("pickup-asm-1-slotA", "a", 10, 10)],
            [new MachineBufferReading("asm-1", false, 0, "") { WaitingUnitsOutside = 0 }]);

        int added = SidePickupPlanner.TryReinforceBottlenecks(layout, catalog, catalog.TransportPieces.Values, report);
        Assert.Equal(1, added);
        Assert.Contains(layout.Routes.Keys, k => k.Contains("-reforco", StringComparison.Ordinal));
    }

    [Fact]
    public void SidePickupPlanner_TryReinforceBottlenecks_AvoidsFirstCompatibleRelayPriorityViolation()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("a"));
        catalog.RegisterItem(new ItemDef("b"));
        catalog.RegisterItem(new ItemDef("out"));

        var belt2x1 = CreateBelt("belt2x1", 1, 2);
        var zero = GridCoord3D.Zero;
        var tap = new TransportPieceDef("tap", "Limit", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, zero, [zero], maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(zero, Direction3D.East, MaxDropSightHeight: 2)],
                InputPorts: [new(zero, Direction3D.West)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1);
        catalog.RegisterTransportPiece(belt2x1);
        catalog.RegisterTransportPiece(tap);

        // Máquina com duas portas superiores adjacentes para slotA (inA1 já alimentada e inA2 livre).
        var machine = new MachineDef("asm", new GridCoord3D(4, 1, 2), ports:
        [
            new PortDef("inA1", new GridCoord3D(0, 0, 0), Direction3D.Up, PortDirection.Input, isBeltInput: true),
            new PortDef("inA2", new GridCoord3D(1, 0, 0), Direction3D.Up, PortDirection.Input, isBeltInput: true),
            new PortDef("inB", new GridCoord3D(2, 0, 0), Direction3D.North, PortDirection.Input, isBeltInput: true),
            new PortDef("out", new GridCoord3D(1, 0, 1), Direction3D.South, PortDirection.Output)
        ],
        buffers: [new MachineBuffer("slotA", 2), new MachineBuffer("slotB", 2)],
        inputPaths:
        [
            new MachinePortPath("inA1", BufferId: "slotA"),
            new MachinePortPath("inA2", BufferId: "slotA"),
            new MachinePortPath("inB", BufferId: "slotB")
        ]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, machine.Id,
            new Dictionary<string, double> { ["a"] = 2, ["b"] = 1 },
            new Dictionary<string, double> { ["out"] = 1 },
            inputPositions: [new RecipePosition("slotA", "a", 2), new RecipePosition("slotB", "b", 1)]));

        var ruleset = new Voxel3DRuleset(supportsFreefall: true, requireGroundOrSupport: false);
        var physics = PhysicsConfig.Default with
        {
            FactoryRules =
            [
                new FactoryRule("*", zero, "*", true, FactoryRuleEffect.PreferLeftOutput,
                    FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
                new FactoryRule("*", zero, "*", true, FactoryRuleEffect.PreferRightOutput,
                    FactoryRuleCondition.Always, [Direction3D.East, Direction3D.South])
            ]
        };
        var layout = new FactoryLayout(new BoundingBox3D(zero, new GridCoord3D(8, 4, 7)), ruleset, physics);
        var placed = new MachineInstance("asm-1", machine, new GridCoord3D(2, 0, 3), assignedRecipeId: "make");
        layout.AddPlaceable(placed);

        // Tronco 2x1 em Y=2, Z=0..1 fluindo para Leste (saída prioritária à direita = Z=1).
        var trunkCells = new List<TransportCell>();
        for (int x = 0; x < 7; x++)
        {
            var orig = new GridCoord3D(x, 2, 0);
            trunkCells.Add(new TransportCell(new GridCoord3D(x, 2, 0), Direction3D.East, Direction3D.East,
                FlowChannel.Solid, belt2x1.SegmentKind, belt2x1.Id,
                PieceOrigin: orig, PieceHeading: Direction3D.East, OutputIndex: 1,
                PieceEntryCell: new GridCoord3D(x - 1, 2, 1), PieceEntryDirection: Direction3D.East));
            trunkCells.Add(new TransportCell(new GridCoord3D(x, 2, 1), Direction3D.East, Direction3D.East,
                FlowChannel.Solid, belt2x1.SegmentKind, belt2x1.Id,
                PieceOrigin: orig, PieceHeading: Direction3D.East, OutputIndex: 1,
                PieceEntryCell: new GridCoord3D(x - 1, 2, 1), PieceEntryDirection: Direction3D.East));
        }
        var srcPort = new WorldPort(new PortDef("srcA", zero, Direction3D.East, PortDirection.Output), new GridCoord3D(-1, 2, 1), Direction3D.East);
        var endPort = new WorldPort(new PortDef("endA", zero, Direction3D.West, PortDirection.Input), new GridCoord3D(7, 2, 1), Direction3D.West);
        layout.SetRoute(new TransportRoute("trunk-a", "a", FlowChannel.Solid, 2, srcPort, endPort, trunkCells, 7));

        // Retirada já existente em (2,2,2) alimentando inA1 (2,0,3) a partir de (2,2,1).
        var portA1 = placed.GetExternalPorts().Single(p => string.Equals(p.Definition.Id, "inA1", StringComparison.OrdinalIgnoreCase));
        layout.SetRoute(new TransportRoute("pickup-asm-1-slotA", "a", FlowChannel.Solid, 1, srcPort, portA1,
            [new TransportCell(new GridCoord3D(2, 2, 2), Direction3D.South, Direction3D.South, FlowChannel.Solid,
                tap.SegmentKind, tap.Id, PieceOrigin: new GridCoord3D(2, 2, 2), PieceHeading: Direction3D.South,
                OutputIndex: 0, PieceEntryCell: new GridCoord3D(2, 2, 2), PieceEntryDirection: Direction3D.South, IsSidePickup: true)],
            1));

        // Simula slotA faminto sem fila externa: qualquer reforço usando relé belt2x1 não pode violar prioridade de saída.
        var report = new TransportTimelineResult(60, false, false, 0, 0,
            [new TransportDelivery("pickup-asm-1-slotA", "a", 10, 10)],
            [new MachineBufferReading("asm-1", false, 0, "") { WaitingUnitsOutside = 0 }]);

        SidePickupPlanner.TryReinforceBottlenecks(layout, catalog, catalog.TransportPieces.Values, report);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog);
        Assert.DoesNotContain(validation.Errors, e => e.Code == "TRANSPORT_OUTPUT_PRIORITY");
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));
    }

    private static (FactoryCatalog Catalog, ProductionPlan Plan, Voxel3DRuleset Ruleset, PhysicsConfig Physics, BuildSpace Space)
        CreateSyntheticBusScenario(GridCoord3D consumerSize, bool twoStageChain0)
    {
        var catalog = new FactoryCatalog();
        foreach (var id in new[] { "raw0", "pre0", "int0", "raw1", "pre1", "int1", "final" })
            catalog.RegisterItem(new ItemDef(id, isRawResource: id.StartsWith("raw", StringComparison.Ordinal)));

        var belt1 = CreateBelt("b1", 1, 2);
        var belt3 = CreateBelt("b3", 3, 2);
        var rampUp = CreateAscRamp("ru", 3, 2);
        var rampDown = CreateDescRamp("rd", 3, 2);
        var tap = CreateTap("tap", 2, 2);
        catalog.RegisterTransportPiece(belt1);
        catalog.RegisterTransportPiece(belt3);
        catalog.RegisterTransportPiece(rampUp);
        catalog.RegisterTransportPiece(rampDown);
        catalog.RegisterTransportPiece(tap);

        // Extratores 5x5x5 com saída East em Y=0.
        var extDef = new MachineDef("ext", new GridCoord3D(5, 5, 5), ports:
        [
            new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output, maxDropSightHeight: 2)
        ]);
        catalog.RegisterMachine(extDef);

        // Processadores 5x2x3 (pre) e 5x2x4 (final) com entradas BeltInput em todas as faces externas (como no catálogo T3).
        static PortDef[] AllProcInputs(int sx, int sz, PortDef[] outs)
        {
            var list = new List<PortDef>();
            for (int x = 0; x < sx; x++)
                for (int z = 0; z < sz; z++)
                {
                    if (x == 0) list.Add(new PortDef($"in-w-{z}", new GridCoord3D(x, 0, z), Direction3D.West, PortDirection.Input, isBeltInput: true));
                    if (x == sx - 1) list.Add(new PortDef($"in-e-{z}", new GridCoord3D(x, 0, z), Direction3D.East, PortDirection.Input, isBeltInput: true));
                    if (z == 0) list.Add(new PortDef($"in-n-{x}", new GridCoord3D(x, 0, z), Direction3D.North, PortDirection.Input, isBeltInput: true));
                    if (z == sz - 1) list.Add(new PortDef($"in-s-{x}", new GridCoord3D(x, 0, z), Direction3D.South, PortDirection.Input, isBeltInput: true));
                    list.Add(new PortDef($"in-u-{x}-{z}", new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, isBeltInput: true));
                }
            return list.Concat(outs).ToArray();
        }
        var procPre = new MachineDef("proc_pre", new GridCoord3D(5, 2, 3),
            ports: AllProcInputs(5, 3, [new PortDef("out0", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 9)]),
            outputPriority: ["out0"]);
        var procFin0 = new MachineDef("proc_fin0", new GridCoord3D(5, 2, 4),
            ports: AllProcInputs(5, 4, [new PortDef("out0", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 9)]),
            outputPriority: ["out0"]);
        var procFin1 = new MachineDef("proc_fin1", new GridCoord3D(5, 2, 4),
            ports: AllProcInputs(5, 4, [new PortDef("out0", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 9)]),
            outputPriority: ["out0"]);
        catalog.RegisterMachine(procPre);
        catalog.RegisterMachine(procFin0);
        catalog.RegisterMachine(procFin1);

        // Consumidora parametrizada (quadrada 6x4x6 ou retangular 6x4x4) com entradas nas faces laterais/superiores.
        int w = consumerSize.X;
        int z = consumerSize.Z;
        var consPorts = new List<PortDef>
        {
            new("out", new GridCoord3D(w - 1, 0, z / 2), Direction3D.East, PortDirection.Output)
        };
        var consPaths = new List<MachinePortPath>();
        int pid = 0;
        void AddConsPort(GridCoord3D cell, Direction3D face, string buf)
        {
            string id = $"in-{++pid}";
            consPorts.Add(new PortDef(id, cell, face, PortDirection.Input, isBeltInput: true));
            consPaths.Add(new MachinePortPath(id, BufferId: buf));
        }
        for (int pz = 0; pz < z; pz++)
        {
            string buf = pz < z / 2 ? "s0" : "s1";
            AddConsPort(new GridCoord3D(0, 0, pz), Direction3D.West, buf);
            if (pz == 0 || pz == z - 1)
            {
                var sideFace = pz == 0 ? Direction3D.North : Direction3D.South;
                AddConsPort(new GridCoord3D(0, 0, pz), sideFace, buf);
                AddConsPort(new GridCoord3D(1, 0, pz), sideFace, buf);
            }
            AddConsPort(new GridCoord3D(0, 0, pz), Direction3D.Up, buf);
            AddConsPort(new GridCoord3D(1, 0, pz), Direction3D.Up, buf);
        }
        var consDef = new MachineDef("cons", consumerSize, ports: consPorts,
            buffers: [new MachineBuffer("s0", 2), new MachineBuffer("s1", 2)], inputPaths: consPaths);
        catalog.RegisterMachine(consDef);

        catalog.RegisterRecipe(new RecipeDef("r_raw0", 4, extDef.Id, new Dictionary<string, double>(),
            new Dictionary<string, double> { ["raw0"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_raw1", 4, extDef.Id, new Dictionary<string, double>(),
            new Dictionary<string, double> { ["raw1"] = 1 }));
        if (twoStageChain0)
        {
            catalog.RegisterRecipe(new RecipeDef("r_pre0", 0.1, procPre.Id,
                new Dictionary<string, double> { ["raw0"] = 1 }, new Dictionary<string, double> { ["pre0"] = 1 }));
            catalog.RegisterRecipe(new RecipeDef("r_fin0", 0.1, procFin0.Id,
                new Dictionary<string, double> { ["pre0"] = 1 }, new Dictionary<string, double> { ["int0"] = 1 }));
        }
        else
        {
            catalog.RegisterRecipe(new RecipeDef("r_fin0", 0.1, procFin0.Id,
                new Dictionary<string, double> { ["raw0"] = 1 }, new Dictionary<string, double> { ["int0"] = 1 }));
        }
        catalog.RegisterRecipe(new RecipeDef("r_pre1", 0.1, procPre.Id,
            new Dictionary<string, double> { ["raw1"] = 1 }, new Dictionary<string, double> { ["pre1"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_fin1", 0.1, procFin1.Id,
            new Dictionary<string, double> { ["pre1"] = 1 }, new Dictionary<string, double> { ["int1"] = 1 }));

        catalog.RegisterRecipe(new RecipeDef("r_a", 4, consDef.Id,
            new Dictionary<string, double> { ["int0"] = 1, ["int1"] = 1 }, new Dictionary<string, double> { ["final"] = 1 },
            inputPositions: [new RecipePosition("s0", "int0"), new RecipePosition("s1", "int1")]));
        catalog.RegisterRecipe(new RecipeDef("r_b", 4, consDef.Id,
            new Dictionary<string, double> { ["int0"] = 1, ["int1"] = 1 }, new Dictionary<string, double> { ["final"] = 1 },
            inputPositions: [new RecipePosition("s0", "int1"), new RecipePosition("s1", "int0")]));

        int consCount = (30 / z) * 2;
        double demand = consCount / 4.0;
        var allocs = new List<RecipeAllocation>
        {
            MakeAlloc("r_a", consDef.Id, consCount, demand, new() { ["int0"] = demand, ["int1"] = demand }, new() { ["final"] = demand }),
            MakeAlloc("r_fin0", procFin0.Id, 1, demand, new() { [twoStageChain0 ? "pre0" : "raw0"] = demand }, new() { ["int0"] = demand }),
            MakeAlloc("r_fin1", procFin1.Id, 1, demand, new() { ["pre1"] = demand }, new() { ["int1"] = demand }),
            MakeAlloc("r_pre1", procPre.Id, 1, demand, new() { ["raw1"] = demand }, new() { ["pre1"] = demand }),
            MakeAlloc("r_raw0", extDef.Id, consCount, demand, new(), new() { ["raw0"] = demand }),
            MakeAlloc("r_raw1", extDef.Id, consCount, demand, new(), new() { ["raw1"] = demand })
        };
        if (twoStageChain0)
            allocs.Add(MakeAlloc("r_pre0", procPre.Id, 1, demand, new() { ["raw0"] = demand }, new() { ["pre0"] = demand }));

        var empty = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["final"] = 1 };
        var flows = ProductionFlows.Build(allocs, empty, targets, empty, 1e-9, null, catalog);
        var plan = new ProductionPlan(ProductionSolveStatus.Optimal, "synth", 0, allocs, empty,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), empty, empty, flows, 0, 0, 0, targetRates: targets);

        var sellPorts = new List<PortDef>();
        for (int sx = 0; sx < 3; sx++)
            for (int sz = 0; sz < 3; sz++)
            {
                if (sz == 0) sellPorts.Add(new PortDef($"sn{sx}", new GridCoord3D(sx, 0, sz), Direction3D.North, PortDirection.Input));
                if (sz == 2) sellPorts.Add(new PortDef($"ss{sx}", new GridCoord3D(sx, 0, sz), Direction3D.South, PortDirection.Input));
            }
        var sell = new FixedAnchor("sell", "SellZone", FixedAnchorKind.SellZone, new GridCoord3D(0, 0, 0),
            new GridCoord3D(3, 1, 3), sellPorts, placementMode: AnchorPlacementMode.AutoPlaceFixedSize);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))], fixedAnchors: [sell]);
        var ruleset = new Voxel3DRuleset(supportsFreefall: true, requireGroundOrSupport: false);
        var physics = PhysicsConfig.Default with
        {
            FactoryRules =
            [
                new FactoryRule("*", GridCoord3D.Zero, "*", true, FactoryRuleEffect.PreferLeftOutput,
                    FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
                new FactoryRule("*", GridCoord3D.Zero, "*", true, FactoryRuleEffect.PreferRightOutput,
                    FactoryRuleCondition.Always, [Direction3D.East, Direction3D.South])
            ]
        };
        return (catalog, plan, ruleset, physics, space);

        static RecipeAllocation MakeAlloc(string rId, string mId, int count, double cyc,
            Dictionary<string, double> inp, Dictionary<string, double> outp) =>
            new(rId, mId, count, count, cyc, 0, 0, inp, outp);
    }

    private static TransportPieceDef CreateBelt(string id, int len, int width)
    {
        var cells = new List<GridCoord3D>();
        var ins = new List<TransportPort>();
        var outs = new List<TransportPort>();
        for (int x = 0; x < len; x++)
            for (int z = 0; z < width; z++)
            {
                var c = new GridCoord3D(x, 0, z);
                cells.Add(c);
                ins.Add(new TransportPort(c, Direction3D.Up));
                if (x == 0) ins.Add(new TransportPort(c, Direction3D.West));
                if (z == 0) ins.Add(new TransportPort(c, Direction3D.North));
                if (z == width - 1) ins.Add(new TransportPort(c, Direction3D.South));
                if (x == len - 1) outs.Add(new TransportPort(c, Direction3D.East, MaxDropSightHeight: 9));
            }
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], outs, InputPorts: ins, BeltInputs: ins),
            bufferCapacity: len);
    }

    private static TransportPieceDef CreateAscRamp(string id, int len, int width)
    {
        var cells = new List<GridCoord3D>();
        var ins = new List<TransportPort>();
        var outs = new List<TransportPort>();
        for (int x = 0; x < len; x++)
            for (int y = 0; y < 3; y++)
                for (int z = 0; z < width; z++)
                {
                    var c = new GridCoord3D(x, y, z);
                    cells.Add(c);
                    if (y == 0 && x == 0) ins.Add(new TransportPort(c, Direction3D.West));
                    if (y == x) ins.Add(new TransportPort(c, Direction3D.Up));
                    if (y == 2 && x == len - 1) outs.Add(new TransportPort(c, Direction3D.East, MaxDropSightHeight: 9));
                }
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            GridCoord3D.Zero, cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], outs, InputPorts: ins, BeltInputs: ins),
            bufferCapacity: len);
    }

    private static TransportPieceDef CreateDescRamp(string id, int len, int width)
    {
        var cells = new List<GridCoord3D>();
        var ins = new List<TransportPort>();
        var outs = new List<TransportPort>();
        for (int x = 0; x < len; x++)
            for (int y = 0; y < 3; y++)
                for (int z = 0; z < width; z++)
                {
                    var c = new GridCoord3D(x, y, z);
                    cells.Add(c);
                    if (y == 2 && x == 0) ins.Add(new TransportPort(c, Direction3D.West));
                    if (y == 2 - x) ins.Add(new TransportPort(c, Direction3D.Up));
                    if (y == 0 && x == len - 1) outs.Add(new TransportPort(c, Direction3D.East, MaxDropSightHeight: 9));
                }
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.RampOrLiftDown,
            GridCoord3D.Zero, cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], outs, InputPorts: ins, BeltInputs: ins),
            bufferCapacity: len);
    }

    private static TransportPieceDef CreateTap(string id, int len, int width)
    {
        var cells = new List<GridCoord3D>();
        var ins = new List<TransportPort>();
        var outs = new List<TransportPort>();
        for (int x = 0; x < len; x++)
            for (int z = 0; z < width; z++)
            {
                cells.Add(new GridCoord3D(x, 0, z));
                if (x == 0) ins.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.West));
                if (x == len - 1) outs.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.East));
            }
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], outs, Distribution: OutputDistribution.RoundRobin, InputPorts: ins),
            bufferCapacity: 1, takeUnitsPerVolume: 1);
    }
}
