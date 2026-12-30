using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testa o planejamento do guia de montagem em blocos: cobertura total sem duplicidade,
/// ordem construtiva de baixo para cima, agrupamento por complexidade cognitiva e assinatura estável.
/// </summary>
public sealed class Stage43BuildGuideTests
{
    private static TransportPieceDef MakeBelt(string id, string name, int length)
    {
        var cells = Enumerable.Range(1, length).Select(x => new GridCoord3D(x, 0, 0)).ToArray();
        var exit = new GridCoord3D(length, 0, 0);
        return new TransportPieceDef(id, name, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            exit, cells, maxRatePerSecond: 4, routingCost: 1, bufferCapacity: 4,
            connections: new TransportConnections([], [new TransportPort(exit, Direction3D.East, 1)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)]));
    }

    private static TransportPieceDef MakeRamp(string id, string name)
    {
        var cells = new[]
        {
            new GridCoord3D(1, 0, 0),
            new GridCoord3D(2, 1, 0),
            new GridCoord3D(3, 2, 0)
        };
        return new TransportPieceDef(id, name, FlowChannel.Solid, TransportSegmentKind.RampOrLiftUp,
            new GridCoord3D(3, 2, 0), cells, maxRatePerSecond: 4, routingCost: 2, bufferCapacity: 4,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.East, 1)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)]));
    }

    private static (FactoryLayout Layout, FactoryCatalog Catalog) CreateBaseEnvironment(int sx = 50, int sy = 10, int sz = 20)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        catalog.RegisterItem(new ItemDef("ingot", "Ingot"));
        catalog.RegisterTransportPiece(MakeBelt("belt1", "Belt 1x1", 1));
        catalog.RegisterTransportPiece(MakeBelt("belt3", "Belt 3x1", 3));
        catalog.RegisterTransportPiece(MakeRamp("rampUp", "Ramp Up"));

        var asmDef = new MachineDef("asm", new GridCoord3D(2, 2, 2),
            ports:
            [
                new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)
            ]);
        catalog.RegisterMachine(asmDef);
        catalog.RegisterRecipe(new RecipeDef("r_smelt", 1, "asm",
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["ingot"] = 1 }));

        var sell = new FixedAnchor("sell-1", "Venda 1", FixedAnchorKind.SellZone,
            new GridCoord3D(40, 0, 0), new GridCoord3D(2, 1, 2),
            [new PortDef("s-in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)]);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(sx, sy, sz))], fixedAnchors: [sell]);
        var layout = new FactoryLayout(space, new Voxel3DRuleset("3D", sy, true, false), PhysicsConfig.Default);
        return (layout, catalog);
    }

    private static TransportCell Seg(GridCoord3D cell, string pieceId, GridCoord3D origin, Direction3D heading,
        TransportSegmentKind kind = TransportSegmentKind.BeltOrPipe, bool sidePickup = false) =>
        new(cell, heading.Opposite(), heading, FlowChannel.Solid, kind, pieceId, null, origin, 1, heading,
            IsSidePickup: sidePickup);

    [Fact]
    public void BuildGuide_CoversEveryMachineAnchorAndTransportPieceExactlyOnce()
    {
        var (layout, catalog) = CreateBaseEnvironment();
        var asmDef = catalog.Machines["asm"];
        var m1 = new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt");
        var m2 = new MachineInstance("asm#2", asmDef, new GridCoord3D(0, 4, 0), 0, "r_smelt");
        layout.AddPlaceable(m1);
        layout.AddPlaceable(m2);

        // Duas rotas compartilham a mesma peça física (belt3 em (1,0,0) -> deve aparecer só 1 vez).
        var sharedCells = new[]
        {
            Seg(new GridCoord3D(2, 0, 0), "belt3", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(3, 0, 0), "belt3", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(4, 0, 0), "belt3", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(5, 0, 0), "belt1", new GridCoord3D(4, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(5, 1, 0), "belt1", new GridCoord3D(4, 1, 0), Direction3D.East, TransportSegmentKind.FreefallDrop)
        };
        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        layout.SetRoute(new TransportRoute("r1", "ingot", FlowChannel.Solid, 1, m1.GetExternalPorts().Last(), portIn, sharedCells, 1));
        layout.SetRoute(new TransportRoute("r2", "ingot", FlowChannel.Solid, 1, m1.GetExternalPorts().Last(), portIn,
            [
                sharedCells[0], sharedCells[1], sharedCells[2],
                Seg(new GridCoord3D(5, 0, 1), "belt1", new GridCoord3D(4, 0, 1), Direction3D.South, sidePickup: true)
            ], 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var seenEntities = plan.Steps.SelectMany(s => s.EntityIds).ToList();
        var seenPieces = plan.Steps.SelectMany(s => s.TransportPieces.Select(p => p.Key)).ToList();

        Assert.Equal(3, seenEntities.Count);
        Assert.Equal(seenEntities.Count, seenEntities.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("sell-1", seenEntities);
        Assert.Contains("asm#1", seenEntities);
        Assert.Contains("asm#2", seenEntities);

        Assert.Equal(3, seenPieces.Count);
        Assert.Equal(seenPieces.Count, seenPieces.Distinct().Count());
        Assert.Equal(6, plan.TotalPieceCount);
        Assert.Equal(6, plan.TotalBom.Sum(b => b.Quantity));
    }

    [Fact]
    public void BuildGuide_OrdersConstructivelyBottomUp_AnchorsMachinesBeforeTransport()
    {
        var (layout, catalog) = CreateBaseEnvironment();
        var asmDef = catalog.Machines["asm"];
        var m0 = new MachineInstance("asm#0", asmDef, new GridCoord3D(4, 0, 0), 0, "r_smelt");
        var m4 = new MachineInstance("asm#4", asmDef, new GridCoord3D(4, 4, 0), 0, "r_smelt");
        layout.AddPlaceable(m0);
        layout.AddPlaceable(m4);

        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        layout.SetRoute(new TransportRoute("r0", "ingot", FlowChannel.Solid, 1, m0.GetExternalPorts().Last(), portIn,
            [Seg(new GridCoord3D(6, 0, 0), "belt1", new GridCoord3D(5, 0, 0), Direction3D.East)], 1));
        layout.SetRoute(new TransportRoute("r4", "ingot", FlowChannel.Solid, 1, m4.GetExternalPorts().Last(), portIn,
            [Seg(new GridCoord3D(6, 4, 0), "belt1", new GridCoord3D(5, 4, 0), Direction3D.East)], 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        for (int i = 1; i < plan.Steps.Count; i++)
            Assert.True(plan.Steps[i].MinY >= plan.Steps[i - 1].MinY);

        var y0Categories = plan.Steps.Where(s => s.MinY == 0).Select(s => s.Category).ToArray();
        Assert.Equal(["Âncoras", "Máquinas", "Transporte"], y0Categories);

        var y4Categories = plan.Steps.Where(s => s.MinY == 4).Select(s => s.Category).ToArray();
        Assert.Equal(["Máquinas", "Transporte"], y4Categories);
    }

    [Fact]
    public void BuildGuide_KeepsLongStraightBeltLineAsSingleStep_NotSplitByDistance()
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 60);
        var asmDef = catalog.Machines["asm"];
        var m = new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt");
        layout.AddPlaceable(m);

        var cells = new List<TransportCell>();
        for (int i = 0; i < 12; i++)
        {
            int startX = 2 + i * 3;
            var origin = new GridCoord3D(startX - 1, 0, 0);
            cells.Add(Seg(new GridCoord3D(startX, 0, 0), "belt3", origin, Direction3D.East));
            cells.Add(Seg(new GridCoord3D(startX + 1, 0, 0), "belt3", origin, Direction3D.East));
            cells.Add(Seg(new GridCoord3D(startX + 2, 0, 0), "belt3", origin, Direction3D.East));
        }
        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        layout.SetRoute(new TransportRoute("long", "ingot", FlowChannel.Solid, 1, m.GetExternalPorts().Last(), portIn, cells, 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var transportSteps = plan.Steps.Where(s => s.Category == "Transporte").ToArray();

        Assert.Single(transportSteps);
        Assert.Equal(12, transportSteps[0].TransportPieces.Count);
        Assert.Equal(1, transportSteps[0].DecisionCount);
        Assert.True(transportSteps[0].ComplexityScore <= 8.0);
        Assert.Contains("Linha reta", transportSteps[0].Title);
    }

    [Fact]
    public void BuildGuide_KeepsStraightMixedBeltLengthsAsSingleSimpleStep()
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 40);
        var asmDef = catalog.Machines["asm"];
        var m = new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt");
        layout.AddPlaceable(m);

        var cells = new List<TransportCell>
        {
            Seg(new GridCoord3D(2, 0, 0), "belt3", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(3, 0, 0), "belt3", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(4, 0, 0), "belt3", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(5, 0, 0), "belt3", new GridCoord3D(4, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(6, 0, 0), "belt3", new GridCoord3D(4, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(7, 0, 0), "belt3", new GridCoord3D(4, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(8, 0, 0), "belt1", new GridCoord3D(7, 0, 0), Direction3D.East)
        };
        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        layout.SetRoute(new TransportRoute("mixed-straight", "ingot", FlowChannel.Solid, 1, m.GetExternalPorts().Last(), portIn, cells, 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var transportSteps = plan.Steps.Where(s => s.Category == "Transporte").ToArray();

        Assert.Single(transportSteps);
        Assert.Equal(3, transportSteps[0].TransportPieces.Count);
        Assert.Equal(1, transportSteps[0].DecisionCount);
        Assert.True(transportSteps[0].ComplexityScore <= 2.5);
        Assert.Contains("Linha reta", transportSteps[0].Title);
    }

    [Fact]
    public void BuildGuide_SplitsTwistyMultiElevationRouteByCognitiveComplexity()
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 40, sy: 12, sz: 20);
        var asmDef = catalog.Machines["asm"];
        var m = new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt");
        layout.AddPlaceable(m);

        var cells = new List<TransportCell>
        {
            Seg(new GridCoord3D(2, 0, 0), "belt1", new GridCoord3D(1, 0, 0), Direction3D.East),
            Seg(new GridCoord3D(3, 0, 0), "belt1", new GridCoord3D(2, 0, 1), Direction3D.South),
            Seg(new GridCoord3D(3, 0, 1), "rampUp", new GridCoord3D(2, 0, 1), Direction3D.East, TransportSegmentKind.RampOrLiftUp),
            Seg(new GridCoord3D(4, 1, 1), "rampUp", new GridCoord3D(2, 0, 1), Direction3D.East, TransportSegmentKind.RampOrLiftUp),
            Seg(new GridCoord3D(5, 2, 1), "rampUp", new GridCoord3D(2, 0, 1), Direction3D.East, TransportSegmentKind.RampOrLiftUp),
            Seg(new GridCoord3D(6, 2, 1), "belt3", new GridCoord3D(5, 2, 1), Direction3D.North),
            Seg(new GridCoord3D(6, 2, 2), "belt1", new GridCoord3D(6, 2, 1), Direction3D.West),
            Seg(new GridCoord3D(5, 2, 2), "belt1", new GridCoord3D(4, 2, 2), Direction3D.South),
            Seg(new GridCoord3D(5, 2, 3), "rampUp", new GridCoord3D(5, 2, 3), Direction3D.East, TransportSegmentKind.RampOrLiftUp),
            Seg(new GridCoord3D(6, 3, 3), "rampUp", new GridCoord3D(5, 2, 3), Direction3D.East, TransportSegmentKind.RampOrLiftUp),
            Seg(new GridCoord3D(7, 4, 3), "rampUp", new GridCoord3D(5, 2, 3), Direction3D.East, TransportSegmentKind.RampOrLiftUp),
            Seg(new GridCoord3D(8, 4, 3), "belt1", new GridCoord3D(7, 4, 3), Direction3D.North),
            Seg(new GridCoord3D(8, 4, 2), "belt1", new GridCoord3D(8, 4, 1), Direction3D.West),
            Seg(new GridCoord3D(7, 4, 2), "belt1", new GridCoord3D(6, 4, 2), Direction3D.South)
        };
        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        layout.SetRoute(new TransportRoute("twisty", "ingot", FlowChannel.Solid, 1, m.GetExternalPorts().Last(), portIn, cells, 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var transportSteps = plan.Steps.Where(s => s.Category == "Transporte").ToArray();

        Assert.True(transportSteps.Length >= 2, $"Esperava >= 2 blocos para rota complexa, obteve {transportSteps.Length}.");
        Assert.All(transportSteps, step => Assert.True(step.ComplexityScore <= 8.0));
        Assert.Equal(10, transportSteps.Sum(s => s.TransportPieces.Count));
    }

    [Fact]
    public void BuildGuide_PairsOppositeSymmetricMachineRowsIntoSingleStep()
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 50, sy: 6, sz: 20);
        var asmDef = catalog.Machines["asm"];
        for (int i = 0; i < 5; i++)
        {
            layout.AddPlaceable(new MachineInstance($"n#{i}", asmDef, new GridCoord3D(i * 4, 0, 2), 3, "r_smelt"));
            layout.AddPlaceable(new MachineInstance($"s#{i}", asmDef, new GridCoord3D(i * 4, 0, 10), 1, "r_smelt"));
        }

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var machineSteps = plan.Steps.Where(s => s.Category == "Máquinas").ToArray();

        Assert.Single(machineSteps);
        Assert.Equal(10, machineSteps[0].EntityIds.Count);
        Assert.Contains("2 fileiras", machineSteps[0].Title);
    }

    [Fact]
    public void BuildGuide_SignatureIsStableAndChangesWhenLayoutChanges()
    {
        var (layout, catalog) = CreateBaseEnvironment();
        var asmDef = catalog.Machines["asm"];
        layout.AddPlaceable(new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt"));

        var sig1 = BuildGuidePlanner.Create(layout, catalog).LayoutSignature;
        var sig2 = BuildGuidePlanner.Create(layout, catalog).LayoutSignature;
        Assert.Equal(sig1, sig2);

        layout.AddPlaceable(new MachineInstance("asm#2", asmDef, new GridCoord3D(6, 0, 0), 0, "r_smelt"));
        var sig3 = BuildGuidePlanner.Create(layout, catalog).LayoutSignature;
        Assert.NotEqual(sig1, sig3);
    }

    [Fact]
    public void BuildGuide_RealT3ProjectProducesFullCoverageWhenPresent()
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "src", "FactoryOptimizer.Godot", "t3.fopt.json"));
        if (!File.Exists(path)) return;

        var session = new FactorySession();
        session.LoadProjectFromFile(path);
        if (session.ActiveLayout is not { } layout) return;

        var plan = BuildGuidePlanner.Create(layout, session.Catalog);
        // O projeto t3.fopt.json atualizado no commit 6981f80 (68 máquinas / 88 rotas / 232 peças)
        // gera 43 blocos coesos respeitando a ordem de cânion e complexidade <= 8.0.
        Assert.True(plan.Steps.Count > 0 && plan.Steps.Count <= 45,
            $"Esperava <= 45 blocos no T3, obteve {plan.Steps.Count}.");
        Assert.Equal(plan.TotalPieceCount,
            plan.Steps.Sum(s => s.EntityIds.Count + s.TransportPieces.Count));
        Assert.All(plan.Steps.Where(s => s.Category == "Transporte"),
            s => Assert.True(s.ComplexityScore <= 8.0));

        // Colunas de minas no Deck 1 (Y=4) devem seguir ordem espacial X crescente (sem backtracking X=0->12->7->19).
        var deck1MineSteps = plan.Steps
            .Where(s => s.Category == "Máquinas" && s.MinY == 4 && s.Title.Contains("diamond mine", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        for (int i = 1; i < deck1MineSteps.Length; i++)
            Assert.True(deck1MineSteps[i].Bounds.Min.X >= deck1MineSteps[i - 1].Bounds.Min.X,
                $"Backtracking nas minas Y=4: {deck1MineSteps[i - 1].Title} ({deck1MineSteps[i - 1].Bounds.Min.X}) -> {deck1MineSteps[i].Title} ({deck1MineSteps[i].Bounds.Min.X}).");
    }

    [Fact]
    public void BuildGuide_Keeps20PieceStraightMixedFlatBeltRunAsSingleSimpleStep()
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 80, sy: 6, sz: 10);
        var asmDef = catalog.Machines["asm"];
        var m = new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt");
        layout.AddPlaceable(m);

        var cells = new List<TransportCell>();
        int x = 2;
        for (int i = 0; i < 20; i++)
        {
            bool useLong = i % 2 == 0;
            string pieceId = useLong ? "belt3" : "belt1";
            int len = useLong ? 3 : 1;
            var origin = new GridCoord3D(x - 1, 0, 0);
            for (int k = 0; k < len; k++)
                cells.Add(Seg(new GridCoord3D(x + k, 0, 0), pieceId, origin, Direction3D.East));
            x += len;
        }

        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        layout.SetRoute(new TransportRoute("mixed-20", "ingot", FlowChannel.Solid, 1, m.GetExternalPorts().Last(), portIn, cells, 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var transportSteps = plan.Steps.Where(s => s.Category == "Transporte").ToArray();

        Assert.Single(transportSteps);
        Assert.Equal(20, transportSteps[0].TransportPieces.Count);
        Assert.True(transportSteps[0].ComplexityScore <= 2.6,
            $"Esperava <= 2.6 para linha reta plana, obteve {transportSteps[0].ComplexityScore}.");
    }

    [Fact]
    public void BuildGuide_Splits27SidePickupsEvenly()
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 80, sy: 6, sz: 20);
        var asmDef = catalog.Machines["asm"];
        var m = new MachineInstance("asm#1", asmDef, new GridCoord3D(0, 0, 0), 0, "r_smelt");
        layout.AddPlaceable(m);
        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();

        for (int i = 0; i < 27; i++)
        {
            var c = new GridCoord3D(4 + i * 2, 0, 4);
            layout.SetRoute(new TransportRoute($"sp-{i}", "ingot", FlowChannel.Solid, 1,
                m.GetExternalPorts().Last(), portIn,
                [Seg(c, "belt1", new GridCoord3D(c.X - 1, 0, 4), Direction3D.South, sidePickup: true)], 1));
        }

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var pickupSteps = plan.Steps.Where(s => s.Category == "Retiradas laterais").ToArray();

        Assert.True(pickupSteps.Length == 2, $"Esperava 2 blocos equilibrados para 27 retiradas, obteve {pickupSteps.Length}.");
        Assert.All(pickupSteps, st => Assert.True(st.TransportPieces.Count >= 8,
            $"Bloco muito pequeno: {st.TransportPieces.Count} peças."));
        Assert.Equal(27, pickupSteps.Sum(st => st.TransportPieces.Count));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void BuildGuide_BayFloorBeltAlwaysBeforeSecondWall(int secondRowRotation)
    {
        var (layout, catalog) = CreateBaseEnvironment(sx: 30, sy: 8, sz: 20);
        var asmDef = catalog.Machines["asm"];
        // Duas fileiras paralelas em X=4 e X=8 (corredor X=6..7 de largura 2).
        for (int z = 0; z < 10; z += 2)
        {
            layout.AddPlaceable(new MachineInstance($"w#{z}", asmDef, new GridCoord3D(4, 0, z), 0, "r_smelt"));
            layout.AddPlaceable(new MachineInstance($"e#{z}", asmDef, new GridCoord3D(8, 0, z), secondRowRotation, "r_smelt"));
        }

        var portIn = layout.Space.FixedAnchors[0].GetExternalPorts().Single();
        var src = layout.Placeables["w#0"].GetExternalPorts().Last();
        var beltCells = Enumerable.Range(0, 8)
            .Select(z => Seg(new GridCoord3D(6, 0, z), "belt1", new GridCoord3D(5, 0, z), Direction3D.South))
            .ToArray();
        layout.SetRoute(new TransportRoute("bay-floor", "ingot", FlowChannel.Solid, 1, src, portIn, beltCells, 1));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        int eastWallIdx = plan.Steps
            .Select((s, idx) => (s, idx))
            .First(x => x.s.EntityIds.Any(id => id.StartsWith("e#", StringComparison.Ordinal))).idx;
        int beltStepIdx = plan.Steps
            .Select((s, idx) => (s, idx))
            .First(x => x.s.TransportPieces.Count > 0).idx;

        Assert.True(beltStepIdx < eastWallIdx,
            $"Esteira do corredor (passo {beltStepIdx + 1}) deve vir antes da segunda parede (passo {eastWallIdx + 1}).");
    }
}
