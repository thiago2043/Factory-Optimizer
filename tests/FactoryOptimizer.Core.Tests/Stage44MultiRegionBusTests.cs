using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Valida a análise multi-região do barramento duplo (L-shape e blocos adjacentes)
/// e verifica integridade física, fluxo estacionário e guia de montagem do projeto t3-L.
/// </summary>
public sealed class Stage44MultiRegionBusTests
{
    private static (FactoryCatalog Catalog, ProductionPlan ProbePlan, Voxel3DRuleset Ruleset, PhysicsConfig Physics, FixedAnchor SellTemplate)
        CreateSyntheticBusCatalog()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore0"));
        catalog.RegisterItem(new ItemDef("mid0"));
        catalog.RegisterItem(new ItemDef("ore1"));
        catalog.RegisterItem(new ItemDef("ingot1"));
        catalog.RegisterItem(new ItemDef("mid1"));
        catalog.RegisterItem(new ItemDef("product", unitValue: 100));

        static TransportPort[] FacePorts(IEnumerable<GridCoord3D> cells, Direction3D face) =>
            cells.Select(c => new TransportPort(c, face)).ToArray();

        static TransportPort[] AllBeltInputs(IReadOnlyList<GridCoord3D> cells, IReadOnlyList<TransportPort>? excludedOutputs = null)
        {
            var list = new List<TransportPort>();
            var set = cells.ToHashSet();
            var excluded = excludedOutputs?.Select(o => (o.Cell, o.Face)).ToHashSet();
            foreach (var c in cells)
                foreach (var dir in new[] { Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West, Direction3D.Up, Direction3D.Down })
                    if (!set.Contains(c.Step(dir)) && excluded?.Contains((c, dir)) != true)
                        list.Add(new TransportPort(c, dir));
            return list.ToArray();
        }

        var belt1Cells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var belt1Outs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
        };
        var belt1Ins = AllBeltInputs(belt1Cells);
        catalog.RegisterTransportPiece(new TransportPieceDef("belt1", "Esteira 2x1", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(1, 0, 0), belt1Cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], belt1Outs, InputPorts: belt1Ins, BeltInputs: belt1Ins), bufferCapacity: 1));

        var rampCells = (from y in Enumerable.Range(0, 3) from x in Enumerable.Range(1, 3) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, y, z)).ToArray();
        var rampDownOuts = new[] { new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West) };
        var rampDownIns = AllBeltInputs(rampCells, rampDownOuts);
        catalog.RegisterTransportPiece(new TransportPieceDef("rampDown", "Rampa descida", FlowChannel.Solid,
            TransportSegmentKind.RampOrLiftDown, new GridCoord3D(1, 0, 0), rampCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([], rampDownOuts, InputPorts: rampDownIns, BeltInputs: rampDownIns), bufferCapacity: 4, tags: ["@rampa"]));

        var box2 = (from y in Enumerable.Range(0, 2) from x in Enumerable.Range(1, 2) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, y, z)).ToArray();
        var box2WestIn = FacePorts(box2.Where(c => c.X == 1), Direction3D.West);
        var box2EastOut = FacePorts(box2.Where(c => c.X == 2 && c.Y == 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef("stack2", "Empilhador", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(2, 0, 0), box2, maxRatePerSecond: 1.33,
            maxPackedRatePerSecond: 1.33, stackSize: 5, bufferCapacity: 5, tags: ["@container"],
            connections: new TransportConnections([], box2EastOut, InputPorts: box2WestIn, BeltInputs: box2WestIn)));

        var limCells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 1, 0) };
        var limIn = new[] { new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West) };
        var limOut = new[] { new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East) };
        catalog.RegisterTransportPiece(new TransportPieceDef("limit1", "Limitador", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(1, 0, 0), limCells, maxRatePerSecond: 1.33,
            takeUnitsPerVolume: 1, bufferCapacity: 1, tags: ["@container"],
            connections: new TransportConnections([], limOut, InputPorts: limIn, BeltInputs: limIn)));

        static PortDef[] AllInputs(int sx, int sz)
        {
            var list = new List<PortDef>();
            for (int x = 0; x < sx; x++)
                for (int z = 0; z < sz; z++)
                {
                    if (x == 0) list.Add(new PortDef($"in-w-{z}", new GridCoord3D(x, 0, z), Direction3D.West, PortDirection.Input, isBeltInput: true));
                    if (x == sx - 1) list.Add(new PortDef($"in-e-{z}", new GridCoord3D(x, 0, z), Direction3D.East, PortDirection.Input, isBeltInput: true));
                    if (z == 0) list.Add(new PortDef($"in-n-{x}", new GridCoord3D(x, 0, z), Direction3D.North, PortDirection.Input, isBeltInput: true));
                    if (z == sz - 1) list.Add(new PortDef($"in-s-{x}", new GridCoord3D(x, 0, z), Direction3D.South, PortDirection.Input, isBeltInput: true));
                    list.Add(new PortDef($"in-d-{x}-{z}", new GridCoord3D(x, 0, z), Direction3D.Down, PortDirection.Input, isBeltInput: true));
                }
            return list.ToArray();
        }

        catalog.RegisterMachine(new MachineDef("ext0", new GridCoord3D(5, 5, 5),
            ports: [new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)], tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("ext1", new GridCoord3D(5, 5, 5),
            ports: [new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)], tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("proc0", new GridCoord3D(7, 2, 6),
            ports: AllInputs(7, 6).Concat([new PortDef("out-1", new(6, 0, 2), Direction3D.East, PortDirection.Output), new PortDef("out-2", new(6, 0, 3), Direction3D.East, PortDirection.Output)]).ToArray(),
            outputPriority: ["out-1", "out-2"]));
        catalog.RegisterMachine(new MachineDef("pre1", new GridCoord3D(5, 2, 3),
            ports: AllInputs(5, 3).Concat([new PortDef("out-1", new(4, 0, 0), Direction3D.East, PortDirection.Output), new PortDef("out-2", new(4, 0, 1), Direction3D.East, PortDirection.Output)]).ToArray(),
            outputPriority: ["out-1", "out-2"]));
        catalog.RegisterMachine(new MachineDef("proc1", new GridCoord3D(5, 3, 4),
            ports: AllInputs(5, 4).Concat([new PortDef("out-1", new(4, 0, 1), Direction3D.East, PortDirection.Output), new PortDef("out-2", new(4, 0, 2), Direction3D.East, PortDirection.Output)]).ToArray(),
            outputPriority: ["out-1", "out-2"]));
        var consPorts = new List<PortDef>
        {
            new("out-1", new(5, 0, 2), Direction3D.East, PortDirection.Output),
            new("out-2", new(5, 0, 3), Direction3D.East, PortDirection.Output)
        };
        var consPaths = new List<MachinePortPath>();
        int cid = 0;
        void AddConsPort(GridCoord3D c, Direction3D f, string buf)
        {
            string id = $"in-{++cid}";
            consPorts.Add(new PortDef(id, c, f, PortDirection.Input, isBeltInput: true));
            consPaths.Add(new MachinePortPath(id, BufferId: buf));
        }
        foreach (int z in new[] { 0, 1 })
        {
            AddConsPort(new(0, 0, z), Direction3D.West, "slot2");
            AddConsPort(new(0, 0, z), Direction3D.North, "slot2");
            AddConsPort(new(1, 0, z), Direction3D.North, "slot2");
            AddConsPort(new(0, 0, z), Direction3D.Up, "slot2");
            AddConsPort(new(1, 0, z), Direction3D.Up, "slot2");
        }
        foreach (int z in new[] { 4, 5 })
        {
            AddConsPort(new(0, 0, z), Direction3D.West, "slot1");
            AddConsPort(new(0, 0, z), Direction3D.South, "slot1");
            AddConsPort(new(1, 0, z), Direction3D.South, "slot1");
            AddConsPort(new(0, 0, z), Direction3D.Up, "slot1");
            AddConsPort(new(1, 0, z), Direction3D.Up, "slot1");
        }
        var distinctConsPorts = consPorts
            .Where(p => p.Direction == PortDirection.Output ||
                (p.Face == Direction3D.West && p.LocalOffset.X == 0) ||
                (p.Face == Direction3D.North && p.LocalOffset.Z == 0) ||
                (p.Face == Direction3D.South && p.LocalOffset.Z == 5) ||
                p.Face == Direction3D.Up)
            .ToArray();
        var distinctConsPaths = consPaths.Where(mp => distinctConsPorts.Any(p => p.Id == mp.InputPortId)).ToArray();

        catalog.RegisterMachine(new MachineDef("consumer", new GridCoord3D(6, 4, 6), speedMultiplier: 2,
            ports: distinctConsPorts, buffers: [new MachineBuffer("slot1", 1), new MachineBuffer("slot2", 1)],
            inputPaths: distinctConsPaths, outputPriority: ["out-1", "out-2"]));

        catalog.RegisterRecipe(new RecipeDef("r_ext0", 10, "ext0", null, new Dictionary<string, double> { ["ore0"] = 2 }));
        catalog.RegisterRecipe(new RecipeDef("r_ext1", 10, "ext1", null, new Dictionary<string, double> { ["ore1"] = 2 }));
        catalog.RegisterRecipe(new RecipeDef("r_proc0", 0.01, "proc0", new Dictionary<string, double> { ["ore0"] = 1 }, new Dictionary<string, double> { ["mid0"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_pre1", 0.01, "pre1", new Dictionary<string, double> { ["ore1"] = 1 }, new Dictionary<string, double> { ["ingot1"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_proc1", 0.01, "proc1", new Dictionary<string, double> { ["ingot1"] = 1 }, new Dictionary<string, double> { ["mid1"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_cons_a", 7.5, "consumer", new Dictionary<string, double> { ["mid0"] = 1, ["mid1"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot1", "mid0"), new RecipePosition("slot2", "mid1")]));
        catalog.RegisterRecipe(new RecipeDef("r_cons_b", 7.5, "consumer", new Dictionary<string, double> { ["mid1"] = 1, ["mid0"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot1", "mid1"), new RecipePosition("slot2", "mid0")]));

        var sellPorts = (from x in Enumerable.Range(0, 3) from z in Enumerable.Range(0, 3)
            from face in new[] { Direction3D.North, Direction3D.South, Direction3D.West, Direction3D.East, Direction3D.Up }
            select new PortDef($"s-{x}-{z}-{face}", new GridCoord3D(x, 0, z), face, PortDirection.Input, isBeltInput: true)).ToArray();
        var sellTemplate = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone, GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            sellPorts, placementMode: AnchorPlacementMode.AutoPlaceFixedSize);

        var solver = new SimplexProductionSolver();
        var probePlan = solver.Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 4.0 }));
        Assert.Equal(ProductionSolveStatus.Optimal, probePlan.Status);

        var ruleset = new Voxel3DRuleset(supportsFreefall: true);
        var physics = PhysicsConfig.Default with { AllowBackboardFreefall = true, AllowDirectCoupling = true };
        return (catalog, probePlan, ruleset, physics, sellTemplate);
    }

    [Fact]
    public void TryAnalyzeMultiRegionGeometries_DetectsLShapeAndDenseFlag()
    {
        var (catalog, probePlan, ruleset, physics, sellTemplate) = CreateSyntheticBusCatalog();
        var lSpace = new BuildSpace(
        [
            new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(30, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(0, 0, 30), new GridCoord3D(30, 14, 30))
        ], fixedAnchors: [sellTemplate]);
        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };

        var defaultGeoms = SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, probePlan, lSpace, ruleset, routing);
        var multiTile = Assert.Single(defaultGeoms);
        Assert.Equal("multi_tile", multiTile.Strategy);
        Assert.Equal(3, multiTile.ZoneCount);
        Assert.Equal(3, multiTile.RequiredFixedPerChain);

        var allGeoms = SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, probePlan, lSpace, ruleset, routing,
            includeExperimentalDenseL: true);
        var dense = Assert.Single(allGeoms, g => g.Strategy == "dense_l");
        Assert.Equal(4, dense.ZoneCount);
        Assert.True(dense.MaxTotalExt > multiTile.MaxTotalExt,
            $"Esperava dense_l.MaxTotalExt ({dense.MaxTotalExt}) > multi_tile.MaxTotalExt ({multiTile.MaxTotalExt}).");
        Assert.True(dense.MaxConsumers >= multiTile.MaxConsumers);
    }

    [Fact]
    public void TryAnalyzeMultiRegionGeometries_PrefersUnifiedLWhenRampUpAvailable()
    {
        var (catalog, probePlan, ruleset, physics, sellTemplate) = CreateSyntheticBusCatalog();
        var rampUpCells = (from y in Enumerable.Range(0, 3) from x in Enumerable.Range(1, 3) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, y, z)).ToArray();
        var rampUpOuts = new[]
        {
            new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.East)
        };
        var rampUpIns = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
        };
        catalog.RegisterTransportPiece(new TransportPieceDef("rampUp", "Rampa subida", FlowChannel.Solid,
            TransportSegmentKind.RampOrLiftUp, new GridCoord3D(1, 0, 0), rampUpCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([], rampUpOuts, InputPorts: rampUpIns, BeltInputs: rampUpIns), bufferCapacity: 4, tags: ["@rampa"]));

        var lSpace = new BuildSpace(
        [
            new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(30, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(0, 0, 30), new GridCoord3D(30, 14, 30))
        ], fixedAnchors: [sellTemplate]);
        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };

        var geoms = SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, probePlan, lSpace, ruleset, routing);
        Assert.NotEmpty(geoms);
        var unified = geoms[0];
        Assert.Equal("unified_l", unified.Strategy);
        Assert.Equal(3, unified.ZoneCount);
        Assert.Equal(3, unified.RequiredFixedPerChain);
        Assert.Equal(34, unified.MinConsumers);
        Assert.Equal(34, unified.MaxConsumers);
        Assert.Equal(85, unified.MaxExtPerChain);
        Assert.Equal(170, unified.MaxTotalExt);
    }

    [Fact]
    public void TryAnalyzeMultiRegionGeometries_DetectsTwoAdjacentBlocks()
    {
        var (catalog, probePlan, ruleset, physics, sellTemplate) = CreateSyntheticBusCatalog();
        var space = new BuildSpace(
        [
            new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(30, 0, 0), new GridCoord3D(30, 14, 30))
        ], fixedAnchors: [sellTemplate]);
        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };

        var geoms = SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, probePlan, space, ruleset, routing);
        var multiTile = Assert.Single(geoms);
        Assert.Equal("multi_tile", multiTile.Strategy);
        Assert.Equal(2, multiTile.ZoneCount);
        Assert.Equal(2, multiTile.RequiredFixedPerChain);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void SavedT3LLayout_IsValid_SteadyState_AndHasFullBuildGuideCoverage()
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "src", "FactoryOptimizer.Godot", "t3-L.fopt.json"));
        if (!File.Exists(path)) return;

        var session = new FactorySession();
        session.LoadProjectFromFile(path);
        var layout = session.ActiveLayout;
        Assert.NotNull(layout);
        Assert.Equal(3, layout!.Space.AllowedRegions.Count);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(layout, session.Catalog.TransportPieces.Values, session.Catalog);
        Assert.True(validation.IsValid, string.Join(" | ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));
        Assert.Empty(validation.Errors);

        double slowestCycle = layout.Placeables.Values.OfType<MachineInstance>()
            .SelectMany(m => m.AssignedRecipeIds.Select(r => 1.0 / session.Catalog.Recipes[r].CyclesPerSecond(m.Definition, 1)))
            .DefaultIfEmpty(1).Max();
        var (before, after) = TransportTimeline.MeasureProduction(layout, session.Catalog, slowestCycle);
        Assert.False(before.Truncated);
        Assert.False(after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);

        var sellPorts = layout.Space.FixedAnchors
            .Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts())
            .Select(p => p.Key)
            .ToHashSet();
        double soldPerMin = after.Deliveries
            .Where(d => d.ProducedByRecipe && layout.Routes.TryGetValue(d.RouteId, out var r) && sellPorts.Contains(r.TargetPort.Key))
            .Sum(d => d.Units) / after.Seconds * 60.0;
        Assert.True(soldPerMin >= 1019.0 - 1e-3, $"Taxa vendida abaixo do esperado: {soldPerMin:0.###}/min.");

        int sellZoneCount = layout.Space.FixedAnchors.Count(a => a.Kind == FixedAnchorKind.SellZone);
        Assert.True(sellZoneCount <= 14, $"Esperava <= 14 SellZones, encontrou {sellZoneCount}.");

        var distinctPieces = layout.Routes.Values
            .SelectMany(r => r.Cells)
            .Where(c => c.PieceId is not null)
            .DistinctBy(c => (c.PieceId, c.PieceOrigin, c.PieceHeading))
            .ToArray();
        int stackPieceCount = distinctPieces.Count(c =>
            session.Catalog.TransportPieces.TryGetValue(c.PieceId!, out var def) && def.StackSize > 1);
        Assert.True(stackPieceCount <= 6, $"Esperava <= 6 empilhadores, encontrou {stackPieceCount}.");
        Assert.DoesNotContain(distinctPieces, c =>
            session.Catalog.TransportPieces.TryGetValue(c.PieceId!, out var def) && def.SegmentKind == TransportSegmentKind.RampOrLiftDown);

        var guide = BuildGuidePlanner.Create(layout, session.Catalog);
        Assert.True(guide.Steps.Count > 0);
        var seenEntities = guide.Steps.SelectMany(s => s.EntityIds).ToList();
        var seenPieces = guide.Steps.SelectMany(s => s.TransportPieces.Select(p => p.Key)).ToList();
        Assert.Equal(seenEntities.Count, seenEntities.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(seenPieces.Count, seenPieces.Distinct().Count());
        Assert.Equal(guide.TotalPieceCount, seenEntities.Count + seenPieces.Count);

        var builtCells = new HashSet<GridCoord3D>();
        foreach (var step in guide.Steps)
        {
            if (step.TransportPieces.Count >= 3)
            {
                var ys = step.TransportPieces.Select(p => p.Key.Origin.Y).Distinct().ToArray();
                if (ys.Length == 1 && (ys[0] == 4 || ys[0] == 9))
                {
                    int xMin = step.TransportPieces.Min(p => p.Key.Origin.X);
                    int xMax = step.TransportPieces.Max(p => p.Key.Origin.X);
                    if (xMax - xMin <= 2)
                    {
                        int zMid = step.TransportPieces[step.TransportPieces.Count / 2].Key.Origin.Z;
                        bool walled = builtCells.Contains(new GridCoord3D(xMin - 1, ys[0], zMid)) &&
                                      builtCells.Contains(new GridCoord3D(xMax + 2, ys[0], zMid));
                        Assert.False(walled, $"Passo {step.Index} ({step.Title}) coloca esteira em cânion após ambas as paredes.");
                    }
                }
            }
            foreach (var eid in step.EntityIds)
            {
                if (!layout.Placeables.TryGetValue(eid, out var placeable)) continue;
                var b = placeable.Bounds;
                for (int x = b.Min.X; x < b.MaxExclusive.X; x++)
                    for (int y = b.Min.Y; y < b.MaxExclusive.Y; y++)
                        for (int z = b.Min.Z; z < b.MaxExclusive.Z; z++)
                            builtCells.Add(new GridCoord3D(x, y, z));
            }
        }
    }
}
