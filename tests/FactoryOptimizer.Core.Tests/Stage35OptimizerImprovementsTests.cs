using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testes das melhorias do otimizador introduzidas para cenários densos (ex.: T3 30x14x30):
/// árvores de divisão RoundRobin balanceadas, partição de consumidores em potências da aridade
/// e deduplicação de âncoras auto-geradas. Todos os cenários usam catálogos sintéticos
/// (sem nomes de jogo) para garantir que o Core continue agnóstico.
/// </summary>
public sealed class Stage35OptimizerImprovementsTests
{
    // ---------------------------------------------------------------------
    // RoundRobinFanoutGuide — matemática pura das árvores de divisão
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(2, 2, 1)]
    [InlineData(4, 2, 2)]
    [InlineData(8, 2, 3)]
    [InlineData(9, 3, 2)]
    [InlineData(6, 2, 0)]  // 6 não é potência de 2: nenhuma árvore exata
    [InlineData(1, 2, 0)]  // 1 consumidor não precisa de divisor
    [InlineData(4, 1, 0)]  // aridade inválida
    public void TryGetExactTreeDepth_ReturnsDepthOnlyForExactPowers(int targetCount, int arity, int expected)
    {
        Assert.Equal(expected, RoundRobinFanoutGuide.TryGetExactTreeDepth(targetCount, arity));
    }

    [Fact]
    public void PartitionConsumers_ElevenAcrossFourProducers_UsesBalancedPowersOfTwo()
    {
        var groups = RoundRobinFanoutGuide.PartitionConsumersIntoPowerOfArityGroups(4, 11, 2);

        Assert.NotNull(groups);
        Assert.Equal(new[] { 4, 4, 2, 1 }, groups);
    }

    [Fact]
    public void PartitionConsumers_ElevenAcrossThreeProducers_FindsExactPartition()
    {
        var groups = RoundRobinFanoutGuide.PartitionConsumersIntoPowerOfArityGroups(3, 11, 2);

        Assert.NotNull(groups);
        Assert.Equal(new[] { 8, 2, 1 }, groups);
    }

    [Fact]
    public void PartitionConsumers_ReturnsNullWhenNoExactPartitionExists()
    {
        // 2 produtores com grupos limitados a 4 nunca cobrem 11 consumidores (máx. 4 + 4 = 8).
        Assert.Null(RoundRobinFanoutGuide.PartitionConsumersIntoPowerOfArityGroups(2, 11, 2, maxGroupSize: 4));
        // Menos consumidores que produtores também é inválido (cada produtor precisa de >= 1).
        Assert.Null(RoundRobinFanoutGuide.PartitionConsumersIntoPowerOfArityGroups(5, 3, 2));
    }

    [Theory]
    [InlineData(11, 2, 8, 3)] // 8 + 2 + 1
    [InlineData(11, 2, 4, 4)] // 4 + 4 + 2 + 1
    [InlineData(8, 2, 8, 1)]
    [InlineData(1, 2, 8, 1)]
    public void ComputeMinimumPowerGroups_MatchesGreedyPowerDecomposition(int consumers, int arity, int maxGroup, int expected)
    {
        Assert.Equal(expected, RoundRobinFanoutGuide.ComputeMinimumPowerGroups(consumers, arity, maxGroup));
    }

    [Fact]
    public void BuildGroupPlans_AssignsUniqueBranchDigits_AndSharedPrefixesForNeighbors()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(24, 4, 24)));
        var layout = new FactoryLayout(space, new Voxel3DRuleset("3D", maxHeightY: 4, supportsFreefall: true, requireGroundOrSupport: false));
        var (src, sinks) = AddFanoutMachines(layout, sinkCount: 4);

        var nets = BuildFanoutNets(src, sinks, totalRate: 1.0);
        var plans = RoundRobinFanoutGuide.BuildGroupPlans("g", nets, arity: 2, requiredDepth: 2, totalRate: 1.0);

        Assert.Equal(4, plans.Count);
        // Cada folha recebe uma assinatura de ramos distinta (00, 01, 10, 11).
        Assert.Equal(4, plans.Values.Select(p => string.Join(",", p.BranchDigits)).Distinct().Count());
        // Taxa por nível: 1.0 na raiz, 0.5 no segundo nível.
        Assert.All(plans.Values, p => Assert.Equal(0.5, p.BranchTotalRateAt(1), 6));

        // As duas folhas espacialmente mais próximas compartilham o primeiro divisor.
        var ordered = plans.Values.OrderBy(p => p.NetIndexInGroup).ToArray();
        Assert.Equal(1, ordered[0].CommonPrefixDepth(ordered[1]));
        Assert.Equal(0, ordered[0].CommonPrefixDepth(ordered[2]));
    }

    // ---------------------------------------------------------------------
    // Roteamento 1 → 4 com contêiner RoundRobin de 2 saídas e esteira de largura 2
    // ---------------------------------------------------------------------

    [Fact]
    public void Router_OneToFourFanout_BuildsBalancedRoundRobinTree_AndPassesValidation()
    {
        var limit = MakeLimitContainer2x2x2();
        var belt = MakeBelt2x1();

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        catalog.RegisterTransportPiece(limit);
        catalog.RegisterTransportPiece(belt);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(28, 6, 24)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));
        var (src, sinks) = AddFanoutMachines(layout, sinkCount: 4);
        catalog.RegisterMachine(src.Definition);
        catalog.RegisterMachine(sinks[0].Definition);

        var nets = BuildFanoutNets(src, sinks, totalRate: 1.0);
        var result = new PathFinder3DRouter().RouteAll(layout, nets,
            new RoutingOptions { TransportPieces = [limit, belt], AllowDirectCoupling = false });

        Assert.True(result.AllRouted, "Falhas: " + string.Join("; ", result.FailedNetIds.Select(id =>
            $"{id}=>{PathFinder3DRouter.LastNetDiagnostics.GetValueOrDefault(id, "?")}")));
        Assert.Equal(0, result.RemainingConflicts);

        foreach (var r in result.Routes)
            layout.SetRoute(r);

        // A validação estrutural rejeita (VAL_ROUND_ROBIN) qualquer divisão desbalanceada,
        // inclusive ramos que voltam a se fundir depois de um divisor.
        var val = LayoutValidationPipeline.CreateDefault().Validate(layout, [limit, belt], catalog);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => $"{e.Code}:{e.Message}")));

        // Uma árvore 1 → 2 → 4 exige no mínimo 3 divisores de 2 saídas.
        int splitterCount = result.Routes
            .SelectMany(r => r.Cells)
            .Where(c => c.PieceId == limit.Id && c.PieceOrigin.HasValue)
            .Select(c => c.PieceOrigin!.Value)
            .Distinct()
            .Count();
        Assert.True(splitterCount >= 3, $"Esperado >= 3 divisores na árvore 1->4, obtido {splitterCount}.");

        // Ramos que saíram de saídas distintas de um mesmo divisor RoundRobin nunca podem
        // voltar a se fundir na mesma esteira FirstCompatible A JUSANTE daquele divisor.
        var splitterOutByNet = new Dictionary<(GridCoord3D Origin, string NetId), (int OutIndex, int CellIndex)>();
        var routeById = result.Routes.ToDictionary(r => r.NetId, StringComparer.OrdinalIgnoreCase);
        foreach (var route in result.Routes)
        {
            for (int ci = 0; ci < route.Cells.Count; ci++)
            {
                var cell = route.Cells[ci];
                if (cell.PieceId == limit.Id && cell.PieceOrigin.HasValue && cell.OutputIndex.HasValue &&
                    !splitterOutByNet.ContainsKey((cell.PieceOrigin.Value, route.NetId)))
                    splitterOutByNet[(cell.PieceOrigin.Value, route.NetId)] = (cell.OutputIndex.Value, ci);
            }
        }
        var routesByBeltCell = result.Routes
            .SelectMany(r => r.Cells.Select((c, ci) => (Cell: c, Index: ci, NetId: r.NetId))
                .Where(x => x.Cell.PieceId == belt.Id))
            .GroupBy(x => x.Cell.Cell);
        foreach (var group in routesByBeltCell)
        {
            var entries = group.ToArray();
            for (int i = 0; i < entries.Length; i++)
            for (int j = i + 1; j < entries.Length; j++)
            {
                if (entries[i].NetId == entries[j].NetId) continue;
                bool divergedBefore = splitterOutByNet
                    .Where(kv => kv.Key.NetId == entries[i].NetId && kv.Value.CellIndex < entries[i].Index)
                    .Any(kv => splitterOutByNet.TryGetValue((kv.Key.Origin, entries[j].NetId), out var other) &&
                              other.CellIndex < entries[j].Index &&
                              other.OutIndex != kv.Value.OutIndex);
                Assert.False(divergedBefore,
                    $"Ramos divergentes {entries[i].NetId} e {entries[j].NetId} voltaram a compartilhar esteira a jusante em {group.Key}.");
            }
        }
    }

    // ---------------------------------------------------------------------
    // FlowPortMatcher — cobertura obrigatória de consumidoras (zero lucro fantasma)
    // ---------------------------------------------------------------------

    [Fact]
    public void FlowPortMatcher_BlockedBufferOnSecondDualMachine_ReportsUnpairedConsumer()
    {
        var (catalog, belt, _, _, dualDef) = BuildDualBufferCatalog();
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 6, 16)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);

        // Produtores A e B livres no centro; dual#1 livre em ambos os buffers;
        // dual#2 encostada na parede Z=0 (bloqueia 100% da porta norte do slot2).
        var prodA = new MachineInstance("r-a#1", catalog.Machines["prodA"], new GridCoord3D(2, 0, 10));
        var prodB = new MachineInstance("r-b#1", catalog.Machines["prodB"], new GridCoord3D(2, 0, 4));
        var dual1 = new MachineInstance("r-combo#1", dualDef, new GridCoord3D(10, 0, 8));
        var dual2 = new MachineInstance("r-combo#2", dualDef, new GridCoord3D(10, 0, 0)); // Z=0 bloqueia porta Norte (slot2)
        layout.AddPlaceable(prodA);
        layout.AddPlaceable(prodB);
        layout.AddPlaceable(dual1);
        layout.AddPlaceable(dual2);

        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["combo"] = 0.4 }));
        var instancesByRecipe = new Dictionary<string, IReadOnlyList<MachineInstance>>(StringComparer.OrdinalIgnoreCase)
        {
            ["r-a"] = [prodA],
            ["r-b"] = [prodB],
            ["r-combo"] = [dual1, dual2]
        };

        var (_, notes) = FlowPortMatcher.BuildRouteNets(catalog, plan, instancesByRecipe, space,
            maxChannelRatePerLine: belt.MaxRatePerSecond, layout: layout, includeSurplus: false);

        // Deve denunciar dual#2 sem entrada alcançável em vez de alimentar dual#1 duas vezes silenciosamente.
        Assert.NotEmpty(notes);
        Assert.Contains(notes, n => n.Contains("r-combo#2", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------------
    // AnchorAutoPlacer — deduplicação de cópias salvas e preservação de buffers
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("sell#auto1", true)]
    [InlineData("sell-modulo-2", true)]
    [InlineData("sell-res-3", true)]
    [InlineData("SELL-RES-1", true)]
    [InlineData("sell", false)]
    [InlineData("sellzone principal", false)]
    public void AnchorAutoPlacer_DetectsGeneratedCopyIds(string id, bool expected)
    {
        Assert.Equal(expected, AnchorAutoPlacer.IsAutoGeneratedCopyId(id));
    }

    [Fact]
    public void AnchorAutoPlacer_DeduplicatesSavedAutoCopies_AndPreservesMultiBufferEntry()
    {
        var (catalog, belt, _, _, dualDef) = BuildDualBufferCatalog();
        var sz = new GridCoord3D(3, 1, 3);
        var szPorts = FixedAnchor.CreateEdgePorts(sz, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, idPrefix: "up")
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.West, PortDirection.Input, idPrefix: "w"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.East, PortDirection.Input, idPrefix: "e"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.North, PortDirection.Input, idPrefix: "n"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.South, PortDirection.Input, idPrefix: "s"))
            .ToList();

        // Simula projeto salvo após várias execuções modulares/residuais contendo 4 cópias auto-geradas.
        var savedCopies = new[]
        {
            new FixedAnchor("sell-modulo-1", "SellZone (modulo 1)", FixedAnchorKind.SellZone, new GridCoord3D(1, 0, 1), sz, szPorts,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
                autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2),
            new FixedAnchor("sell-modulo-2", "SellZone (modulo 2)", FixedAnchorKind.SellZone, new GridCoord3D(5, 0, 1), sz, szPorts,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
                autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2),
            new FixedAnchor("sell-res-1", "SellZone (res 1)", FixedAnchorKind.SellZone, new GridCoord3D(9, 0, 1), sz, szPorts,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
                autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2),
            new FixedAnchor("sell#auto2", "SellZone (#auto2)", FixedAnchorKind.SellZone, new GridCoord3D(13, 0, 1), sz, szPorts,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
                autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2)
        };

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 6, 16))], fixedAnchors: savedCopies);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space.WithoutAutoPlacedAnchors(), rules);

        var prodA = new MachineInstance("r-a#1", catalog.Machines["prodA"], new GridCoord3D(2, 0, 10));
        var prodB = new MachineInstance("r-b#1", catalog.Machines["prodB"], new GridCoord3D(2, 0, 3));
        var dual = new MachineInstance("r-combo#1", dualDef, new GridCoord3D(10, 0, 6));
        layout.AddPlaceable(prodA);
        layout.AddPlaceable(prodB);
        layout.AddPlaceable(dual);

        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["combo"] = 0.2 }));
        var instances = new Dictionary<string, IReadOnlyList<MachineInstance>>(StringComparer.OrdinalIgnoreCase)
        {
            ["r-a"] = [prodA],
            ["r-b"] = [prodB],
            ["r-combo"] = [dual]
        };

        var placedSpace = AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, layout, space, instances,
            new RoutingOptions { TransportPieces = [belt] });

        // Deve colapsar as 4 cópias salvas de volta para apenas 1 SellZone canônica para esta única dual.
        var sellZones = placedSpace.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).ToList();
        Assert.Single(sellZones);

        // Nenhuma porta de buffer horizontal da dual pode ter sua célula vizinha bloqueada pela SellZone.
        foreach (var port in dual.GetExternalPorts().Where(p => p.Definition.Direction == PortDirection.Input))
            Assert.False(placedSpace.IsCellOccupiedByAnchor(port.ExternalNeighborCell),
                $"SellZone bloqueou a entrada horizontal {port.Definition.Id} da máquina multi-buffer.");
    }

    // ---------------------------------------------------------------------
    // PlacementConflictRepairer — recuperação de máquina multi-buffer encurralada
    // ---------------------------------------------------------------------

    [Fact]
    public void PlacementConflictRepairer_RecoversWallTrappedMultiBufferMachine()
    {
        var (catalog, belt, _, _, dualDef) = BuildDualBufferCatalog();
        var sz = new GridCoord3D(3, 1, 3);
        var szPorts = FixedAnchor.CreateEdgePorts(sz, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, idPrefix: "up")
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.West, PortDirection.Input, idPrefix: "w"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.East, PortDirection.Input, idPrefix: "e"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.North, PortDirection.Input, idPrefix: "n"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.South, PortDirection.Input, idPrefix: "s"))
            .ToList();
        var sell = new FixedAnchor("sell", "SellZone", FixedAnchorKind.SellZone, new GridCoord3D(16, 0, 6), sz, szPorts,
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
            autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(22, 6, 16))], fixedAnchors: [sell]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true, requireGroundOrSupport: false);
        var rOpt = new RoutingOptions { TransportPieces = [belt], AllowDirectCoupling = false };
        var router = new PathFinder3DRouter();
        var valPipeline = LayoutValidationPipeline.CreateDefault();

        // Posiciona propositalmente a dual encostada na borda Z=0 (slot2 totalmente bloqueado contra a parede).
        var baseLayout = new FactoryLayout(space.WithoutAutoPlacedAnchors(), rules, new PhysicsConfig(AllowDirectCoupling: false));
        var prodA = new MachineInstance("r-a#1", catalog.Machines["prodA"], new GridCoord3D(2, 0, 10), assignedRecipeId: "r-a");
        var prodB = new MachineInstance("r-b#1", catalog.Machines["prodB"], new GridCoord3D(2, 0, 3), assignedRecipeId: "r-b");
        var trappedDual = new MachineInstance("r-combo#1", dualDef, new GridCoord3D(10, 0, 0), assignedRecipeId: "r-combo");
        baseLayout.AddPlaceable(prodA);
        baseLayout.AddPlaceable(prodB);
        baseLayout.AddPlaceable(trappedDual);

        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["combo"] = 0.2 }));
        var instances = new Dictionary<string, IReadOnlyList<MachineInstance>>(StringComparer.OrdinalIgnoreCase)
        {
            ["r-a"] = [prodA],
            ["r-b"] = [prodB],
            ["r-combo"] = [trappedDual]
        };

        var initialSpace = AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, baseLayout, space, instances, rOpt);
        baseLayout.UpdateSpace(initialSpace);
        var initialPlacement = new PlacementResult(baseLayout, instances, [], 0, 0, 0);

        var (initialRouting, initialNotes) = FlowPortMatcher.RouteProduction(
            catalog, plan, instances, baseLayout, rOpt, router, includeSurplus: false, abortOnUnpairedNotes: true);
        Assert.NotEmpty(initialNotes); // confirma que o estado inicial realmente falha por buffer bloqueado

        var outcome = PlacementConflictRepairer.TryRepair(
            catalog, plan, space, initialSpace, initialPlacement, initialRouting, initialNotes,
            rOpt, router, valPipeline, includeSurplus: false, abortOnUnpairedNotes: true,
            maxAttempts: 4, maxElapsedMs: 5000);

        Assert.True(outcome.Improved, "PlacementConflictRepairer deveria rotacionar/deslocar a dual encurralada.");
        Assert.Empty(outcome.Notes);
        Assert.True(outcome.Routing.AllRouted);
        Assert.Equal(0, outcome.Routing.RemainingConflicts);

        foreach (var r in outcome.Routing.Routes)
            outcome.Placement.Layout.SetRoute(r);
        var val = valPipeline.Validate(outcome.Placement.Layout, rOpt.TransportPieces, catalog);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => $"{e.Code}:{e.Message}")));
    }

    // ---------------------------------------------------------------------
    // Empacotamento 2D exato e descoberta de sky-deck residual 3D
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(30, 30, 15, 15, 4)] // 2x2 exato
    [InlineData(30, 30, 30, 15, 2)] // 1x2 exato
    [InlineData(30, 30, 30, 10, 3)] // 1x3 exato
    [InlineData(30, 30, 15, 20, 2)] // 15x20 cabe no máximo 2 vezes (área 900/300=3 superestimava)
    [InlineData(30, 30, 22, 17, 1)] // 22x17 cabe apenas 1 vez (área 900/374=2 superestimava)
    [InlineData(30, 30, 12, 18, 3)] // 2x1 (24x18) + 1 rotacionado (18x12) na faixa 30x12
    public void ComputeMaxTilingCopies2D_ReturnsExactGeometricUpperBound(int plotW, int plotZ, int boxW, int boxZ, int expected)
    {
        Assert.Equal(expected, PlotProfitOptimizer.ComputeMaxTilingCopies2D(plotW, plotZ, boxW, boxZ));
    }

    [Fact]
    public void SelectResidualDeckLevels_DiscoversUpperSkyDeck_WhenLowerLayersAreOccupied()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false);

        // Simula base ocupando densamente Y=0..8 (processadoras em Y=0..3 e minas em Y=4..8),
        // deixando o sky-deck Y=9..13 totalmente livre.
        var blocked = new HashSet<GridCoord3D>();
        for (int y = 0; y <= 8; y++)
            for (int z = 0; z < 26; z++)
                for (int x = 0; x < 26; x++)
                    blocked.Add(new GridCoord3D(x, y, z));

        var decks = PlotProfitOptimizer.SelectResidualDeckLevels(space, rules, blocked, minSkyDeckHeight: 5, twoTierDeckHeight: 9);

        // Deve descobrir um sky-deck elevado em Y >= 8 (ex.: Y=9) com alta disponibilidade (900 células livres).
        Assert.Contains(decks, d => d.YStart == 9 && d.FreeCells == 900);
        // E também incluir o piso base (Y=0) pois ainda há 900 - 676 = 224 células livres nas bordas.
        Assert.Contains(decks, d => d.YStart == 0 && d.FreeCells == 224);
    }

    // ---------------------------------------------------------------------
    // Utilitários de cenário sintético
    // ---------------------------------------------------------------------

    /// <summary>Contêiner 2x2x2 com 2 saídas RoundRobin (pega 1 unidade por volume).</summary>
    private static TransportPieceDef MakeLimitContainer2x2x2()
    {
        var out0 = new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1);
        var out1 = new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1);
        return new TransportPieceDef(
            "limit-container", "Limit Container", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            out0.Cell, TransportShape.Parse("2x2x2"),
            maxRatePerSecond: 1.33, routingCost: 1.0,
            connections: new TransportConnections([], [out0, out1], OutputDistribution.RoundRobin, AllExternalInputs: true),
            stackSize: 1, bufferCapacity: 1, takeUnitsPerVolume: 1);
    }

    /// <summary>Esteira reta de largura 2 (FirstCompatible), 4 itens/s.</summary>
    private static TransportPieceDef MakeBelt2x1()
    {
        var conn = new TransportConnections(
            InputFaces: [],
            Outputs:
            [
                new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
                new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
            ],
            Distribution: OutputDistribution.FirstCompatible,
            InputPorts: null,
            AllExternalInputs: true);

        return new TransportPieceDef(
            id: "belt-2x1", displayName: "Belt 2x1", channel: FlowChannel.Solid,
            segmentKind: TransportSegmentKind.BeltOrPipe, exitLocalOffset: new GridCoord3D(1, 0, 0),
            sweptLocalCells: [new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1)],
            maxRatePerSecond: 4.0, routingCost: 1.0, connections: conn);
    }

    /// <summary>
    /// Posiciona 1 produtor (saída única a leste) e N consumidores distintos alinhados em Z
    /// do outro lado da plot, cada um com 2 entradas a oeste.
    /// </summary>
    private static (MachineInstance Source, MachineInstance[] Sinks) AddFanoutMachines(FactoryLayout layout, int sinkCount)
    {
        var srcDef = new MachineDef("src", new GridCoord3D(2, 2, 2),
            ports: [new PortDef("out-1", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var sinkDef = new MachineDef("sink", new GridCoord3D(2, 2, 2),
            ports:
            [
                new PortDef("in-0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
                new PortDef("in-1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input)
            ]);

        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 0, 10));
        layout.AddPlaceable(src);

        var sinks = new MachineInstance[sinkCount];
        for (int i = 0; i < sinkCount; i++)
        {
            sinks[i] = new MachineInstance($"sink#{i + 1}", sinkDef, new GridCoord3D(22, 0, 2 + i * 5));
            layout.AddPlaceable(sinks[i]);
        }
        return (src, sinks);
    }

    /// <summary>Cria catálogo sintético com dois produtores e uma montadora multi-buffer (slot1 Sul, slot2 Norte).</summary>
    private static (FactoryCatalog Catalog, TransportPieceDef Belt, MachineDef ProdA, MachineDef ProdB, MachineDef Dual) BuildDualBufferCatalog()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("itemA", "Item A", unitValue: 10));
        catalog.RegisterItem(new ItemDef("itemB", "Item B", unitValue: 10));
        catalog.RegisterItem(new ItemDef("combo", "Combo", unitValue: 200));

        var belt = MakeBelt2x1();
        catalog.RegisterTransportPiece(belt);

        var prodA = new MachineDef("prodA", new GridCoord3D(2, 2, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var prodB = new MachineDef("prodB", new GridCoord3D(2, 2, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var dual = new MachineDef("dual", new GridCoord3D(4, 3, 4),
            ports:
            [
                new PortDef("s1-south", new GridCoord3D(1, 0, 3), Direction3D.South, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("s2-north", new GridCoord3D(1, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("out", new GridCoord3D(3, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)
            ],
            buffers: [new MachineBuffer("slot1", 1), new MachineBuffer("slot2", 1)],
            inputPaths:
            [
                new MachinePortPath("s1-south", BufferId: "slot1"),
                new MachinePortPath("s2-north", BufferId: "slot2")
            ]);

        catalog.RegisterMachine(prodA);
        catalog.RegisterMachine(prodB);
        catalog.RegisterMachine(dual);

        catalog.RegisterRecipe(new RecipeDef("r-a", 2.0, "prodA", null, new Dictionary<string, double> { ["itemA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-b", 2.0, "prodB", null, new Dictionary<string, double> { ["itemB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-combo", 5.0, "dual",
            new Dictionary<string, double> { ["itemA"] = 1, ["itemB"] = 1 },
            new Dictionary<string, double> { ["combo"] = 1 },
            inputPositions: [new RecipePosition("slot1", "itemA", 1), new RecipePosition("slot2", "itemB", 1)]));

        return (catalog, belt, prodA, prodB, dual);
    }

    /// <summary>Cria 1 net por consumidor saindo da mesma porta do produtor, com taxa dividida igualmente.</summary>
    private static List<RouteNetRequest> BuildFanoutNets(MachineInstance src, MachineInstance[] sinks, double totalRate)
    {
        var srcPort = src.GetExternalPorts().Single();
        double perNet = totalRate / sinks.Length;
        return sinks.Select((s, i) =>
        {
            var ports = s.GetExternalPorts().ToArray();
            return new RouteNetRequest($"net-{i + 1}", "ore", FlowChannel.Solid, perNet, srcPort, ports[0],
                TargetPortOptions: ports);
        }).ToList();
    }
}
