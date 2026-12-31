using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Grupos puros de extratoras do barramento compacto em L de 3 zonas (<c>unified_l</c> v2).
/// Cada grupo é roteado em cadeias coletoras desempilhadas (no máximo 18 extratoras por linha).
/// </summary>
internal enum UnifiedLMineGroup
{
    B0D1,
    B0D2,
    B1D1T,
    B1D1D,
    B1D2,
    B2D1N,
    B2D1S,
    B2D2N,
    B2D2S,
    B3D1,
    B3D2,
    B4D1,
    B4D2,
    B5D1,
    B5D2N,
    B5D2S,
    B6D1,
    B6D2,
    WEN,
    WES
}

/// <summary>
/// Especificação completa do layout compacto em L de 3 zonas N-S (<c>unified_l</c> v2) para roteamento
/// 100% determinístico: 14 zonas de venda, 34 consumidoras (11+12+11), 3 conjuntos de processadores,
/// 6 troncos empilhados pós-processador (apenas 6 empilhadores no total) e 170 extratoras puras.
/// </summary>
internal sealed record UnifiedLBusSpec(
    BoundingBox3D Bar,
    BoundingBox3D Wing,
    IReadOnlyList<MachineInstance> C0N,
    IReadOnlyList<MachineInstance> C1N,
    MachineInstance E0,
    IReadOnlyList<MachineInstance> C2,
    IReadOnlyList<MachineInstance> C3,
    IReadOnlyList<MachineInstance> C4,
    IReadOnlyList<MachineInstance> C0S,
    IReadOnlyList<MachineInstance> C1S,
    MachineInstance E2A,
    MachineInstance E2B,
    FixedAnchor Sell0N,
    FixedAnchor Sell0S,
    FixedAnchor Sell1S,
    FixedAnchor SellE2,
    MachineInstance Final0_0,
    MachineInstance Pre1_0,
    MachineInstance Final1_0,
    MachineInstance Final0_1,
    MachineInstance Pre1_1,
    MachineInstance Final1_1,
    MachineInstance Final0_2,
    MachineInstance Pre1_2,
    MachineInstance Final1_2,
    RecipeDef RecA,
    RecipeDef RecB,
    string Item0,
    string Item1,
    string Raw0,
    string Raw1,
    IReadOnlyDictionary<UnifiedLMineGroup, IReadOnlyList<MachineInstance>> MineGroups);

internal static partial class SidePickupBusPlacer
{
    private static bool CanShareSellZoneAllFaces(FixedAnchor sellTemplate)
    {
        var probe = sellTemplate.WithPlacement(GridCoord3D.Zero, newRotationQuarterTurns: 0);
        var ports = probe.GetExternalPorts();
        return ports.Any(p => p.WorldFace == Direction3D.North && p.Definition.Direction != PortDirection.Output) &&
               ports.Any(p => p.WorldFace == Direction3D.South && p.Definition.Direction != PortDirection.Output) &&
               ports.Any(p => p.WorldFace == Direction3D.East && p.Definition.Direction != PortDirection.Output) &&
               ports.Any(p => p.WorldFace == Direction3D.West && p.Definition.Direction != PortDirection.Output) &&
               ports.Any(p => p.WorldFace == Direction3D.Up && p.Definition.Direction != PortDirection.Output);
    }

    private static bool HasRequiredUnifiedLDimensions(
        BusTopology topo,
        LShapeGeometry shape,
        RoutingOptions routingOptions)
    {
        if (topo.Chain0.PreStages.Count > 0) return false;
        if (topo.Chain1.PreStages.Count != 1 || topo.Chain1.PreDef is null) return false;
        if (topo.DC != topo.WC || topo.ExtW != topo.ExtD || topo.DeckCount < 2) return false;
        if (topo.BeltWidth != 2 || topo.DC != 6 || topo.ExtW != 5 || topo.ExtH != 5 || topo.HC != 4) return false;
        if (topo.SellDepth != 3 || topo.SellTemplate.UnrotatedSize.X != 3 || topo.SellTemplate.UnrotatedSize.Y != 1)
            return false;
        if (shape.Bar.Size.X < 60 || shape.Bar.Size.Z < 30 || shape.Wing.Size.X < 30 || shape.Wing.Size.Z < 30)
            return false;
        if (shape.Bar.Size.Y < 14 || shape.Wing.Size.Y < 14) return false;
        if (topo.Chain0.Extractors.Count != 1 || topo.Chain1.Extractors.Count != 1) return false;
        if (topo.StackPacer is null || topo.StackW != topo.BeltWidth || topo.StackLen != 2 || topo.StackH != 2)
            return false;

        // O v2 posiciona 1 empilhador imediatamente após cada processador final e mantém toda a coleta
        // pré-processador desempilhada, dispensando a exigência de PreserveStacks nos processadores.
        if (topo.Chain0.FinalDef.Size != new GridCoord3D(7, 2, 6)) return false;
        if (topo.Chain1.PreDef.Size != new GridCoord3D(5, 2, 3)) return false;
        if (topo.Chain1.FinalDef.Size != new GridCoord3D(5, 3, 4)) return false;

        // Exige rampa de subida 2x3x3 no mesmo canal da esteira plana.
        string beltChannel = topo.FlatBelt.ChannelId;
        bool hasRampUp = (routingOptions.TransportPieces ?? []).Any(p =>
        {
            if (p.ChannelId != beltChannel || p.IsTeleporter || p.IsJunctionOnly ||
                p.TakeUnitsPerVolume != 0 || p.StackSize != 1 ||
                p.SegmentKind != TransportSegmentKind.RampOrLiftUp ||
                p.Connections is not { Outputs.Count: > 0 })
                return false;
            int sx = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
            int sy = p.SweptLocalCells.Max(c => c.Y) - p.SweptLocalCells.Min(c => c.Y) + 1;
            int sz = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
            return sx == 3 && sy == 3 && sz == 2;
        });
        return hasRampUp;
    }

    private static SidePickupBusGeometry? TryBuildUnifiedLGeometry(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds)
    {
        var shape = TryDetectDenseLShape(buildSpace);
        if (shape is null) return null;

        var probeBox = new BoundingBox3D(shape.Value.Bar.Min, shape.Value.Wing.Size);
        var topo = TryAnalyzeTopology(catalog, probePlan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true);
        if (topo is null || !CanShareSellZoneAllFaces(topo.SellTemplate) ||
            !HasRequiredUnifiedLDimensions(topo, shape.Value, routingOptions))
            return null;

        // Cada zona possui empilhador próprio na saída dos processadores (6 no total), portanto a vazão
        // efetiva por tronco depende da taxa empilhada do empilhador/esteira, mesmo sem PreserveStacks.
        double baseBeltRate = System.Math.Min(topo.FlatBelt.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell);
        double perZoneTrunk = topo.StackPacer is not null && topo.StackW == topo.BeltWidth
            ? baseBeltRate * topo.StackPacer.StackSize
            : topo.MaxTrunkItemRatePerSecond;
        if (topo.StackPacer?.MaxPackedRatePerSecond is { } maxPacked && double.IsFinite(maxPacked))
            perZoneTrunk = System.Math.Min(perZoneTrunk, maxPacked * topo.StackPacer.StackSize);
        double maxTotalTrunkRate = System.Math.Max(topo.MaxTrunkItemRatePerSecond, perZoneTrunk) * 3;

        // 34 consumidoras (11+12+11) e 85 pares (170 extratoras):
        // Zona 0 = 29+29, Zona 1 = 29+29, Zona 2 = 27+27, apenas 6 empilhadores e 14 zonas de venda.
        return new SidePickupBusGeometry(
            MinConsumers: 34,
            MaxConsumers: 34,
            MaxExtPerChain: 85,
            MaxTotalExt: 170,
            MaxTrunkItemRatePerSecond: maxTotalTrunkRate,
            ConsumerPrimaryRecipeId: topo.Consumer.PrimaryRecipe.Id,
            ConsumerMirrorRecipeId: topo.Consumer.MirrorRecipe.Id,
            ConsumerMachineId: topo.Consumer.MachineDef.Id,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain1PreRecipeId: topo.Chain1.PreAlloc?.RecipeId,
            Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            ZoneCount: 3,
            Strategy: "unified_l",
            RequiredFixedPerChain: 3);
    }

    private static SidePickupBusPlan? TryBuildUnifiedLShape(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds)
    {
        var shape = TryDetectDenseLShape(buildSpace);
        if (shape is null) return null;
        var bar = shape.Value.Bar;
        var wing = shape.Value.Wing;

        var probeBox = new BoundingBox3D(bar.Min, wing.Size);
        var topo = TryAnalyzeTopology(catalog, plan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true);
        if (topo is null || !CanShareSellZoneAllFaces(topo.SellTemplate) ||
            !HasRequiredUnifiedLDimensions(topo, shape.Value, routingOptions))
            return null;

        int ox = bar.Min.X;
        int oy = bar.Min.Y;
        int oz = bar.Min.Z;
        int d1 = oy + topo.HC;
        int d2 = d1 + topo.ExtH;

        var baseSpace = buildSpace.WithoutAutoPlacedAnchors();
        var layout = new FactoryLayout(baseSpace, ruleset, placementOptions.Physics);
        var anchors = new List<FixedAnchor>(baseSpace.FixedAnchors);
        var instancesByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);

        void RegisterInstance(MachineInstance inst, string recipeId)
        {
            if (!instancesByRecipe.TryGetValue(recipeId, out var list))
            {
                list = [];
                instancesByRecipe[recipeId] = list;
            }
            list.Add(inst);
        }

        bool TryAddMachine(MachineInstance inst, string recipeId)
        {
            if (!IsValidPlaceable(inst, layout)) return false;
            layout.AddPlaceable(inst);
            RegisterInstance(inst, recipeId);
            return true;
        }

        int sellCounter = 0;
        FixedAnchor? TryAddSellZone(int dx, int y, int dz)
        {
            string sellId = sellCounter == 0 ? topo.SellTemplate.InstanceId : $"{topo.SellTemplate.InstanceId}#auto{sellCounter + 1}";
            string sellName = sellCounter == 0 ? topo.SellTemplate.DisplayName : $"{topo.SellTemplate.DisplayName} #{sellCounter + 1}";
            sellCounter++;
            var anchor = topo.SellTemplate.WithIdentityAndPlacement(
                sellId, sellName, new GridCoord3D(ox + dx, y, oz + dz), newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(anchor.Bounds) ||
                anchors.Any(a => a.Bounds.Intersects(anchor.Bounds)) ||
                layout.Placeables.Values.Any(p => p.Bounds.Intersects(anchor.Bounds)))
                return null;
            anchors.Add(anchor);
            return anchor;
        }

        // 1. 14 zonas de venda compartilhadas e elevadas (reduzidas de 31 no baseline multi-tile).
        var sell0N = TryAddSellZone(0, oy, 13);
        var sell0S = TryAddSellZone(0, oy, 43);
        if (sell0N is null || sell0S is null) return null;
        foreach (int z in new[] { 1, 7, 13, 19 })
            if (TryAddSellZone(23, oy, z) is null) return null;
        if (TryAddSellZone(23, oy, 25) is null) return null;
        var sell1S = TryAddSellZone(23, oy, 49);
        if (sell1S is null) return null;
        foreach (int z in new[] { 3, 9, 15, 21 })
            if (TryAddSellZone(46, oy, z) is null) return null;
        if (TryAddSellZone(25, d1, 36) is null) return null;
        var sellE2 = TryAddSellZone(24, oy + 1, 57);
        if (sellE2 is null) return null;

        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // 2. 34 consumidoras em 3 zonas N-S (11 + 12 + 11) com seleção dinâmica RecA/RecB pela ordem dos buffers.
        var recA = topo.RecA;
        var recB = topo.RecB;
        int machineSeq = 0;
        MachineInstance? AddMachine(MachineDef def, RecipeDef rec, int dx, int y, int dz, int rot)
        {
            machineSeq++;
            var inst = new MachineInstance($"{rec.Id}#{machineSeq}", def,
                new GridCoord3D(ox + dx, y, oz + dz), rot, rec.Id);
            return TryAddMachine(inst, rec.Id) ? inst : null;
        }

        MachineInstance? AddConsumer(RecipeDef rec, int dx, int y, int dz, int rot) =>
            AddMachine(topo.Consumer.MachineDef, rec, dx, y, dz, rot);

        var c0N = new List<MachineInstance>(5);
        var c1N = new List<MachineInstance>(5);
        for (int r = 0; r < 5; r++)
        {
            var m0 = AddConsumer(recA, 3, oy, r * 6, 2);
            var m1 = AddConsumer(r == 0 ? recA : recB, 17, oy, r * 6, 0);
            if (m0 is null || m1 is null) return null;
            c0N.Add(m0);
            c1N.Add(m1);
        }
        var e0 = AddConsumer(recA, 24, d1, 30, 1);
        if (e0 is null) return null;

        var c2 = new List<MachineInstance>(4);
        var c3 = new List<MachineInstance>(4);
        var c4 = new List<MachineInstance>(4);
        for (int r = 0; r < 4; r++)
        {
            var m2 = AddConsumer(r == 0 || r == 3 ? recB : recA, 26, oy, r * 6, 2);
            var m3 = AddConsumer(recB, 40, oy, 2 + r * 6, 0);
            var m4 = AddConsumer(recA, 49, oy, 2 + r * 6, 2);
            if (m2 is null || m3 is null || m4 is null) return null;
            c2.Add(m2);
            c3.Add(m3);
            c4.Add(m4);
        }

        var c0S = new List<MachineInstance>(5);
        for (int r = 0; r < 5; r++)
        {
            var m = AddConsumer(recA, 3, oy, 30 + r * 6, 2);
            if (m is null) return null;
            c0S.Add(m);
        }
        var c1S = new List<MachineInstance>(4);
        for (int r = 0; r < 4; r++)
        {
            var m = AddConsumer(r == 3 ? recA : recB, 17, oy, 36 + r * 6, 0);
            if (m is null) return null;
            c1S.Add(m);
        }
        var e2A = AddConsumer(recB, 24, d1, 39, 3);
        var e2B = AddConsumer(recA, 24, d1, 52, 1);
        if (e2A is null || e2B is null) return null;

        // 3. 3 conjuntos completos de processadores (com acoplamento direto Pre1 -> Final1 em cada zona).
        var f0Rec = catalog.Recipes[topo.Chain0.FinalAlloc.RecipeId];
        var p1Rec = catalog.Recipes[topo.Chain1.PreAlloc!.RecipeId];
        var f1Rec = catalog.Recipes[topo.Chain1.FinalAlloc.RecipeId];

        var final0_0 = AddMachine(topo.Chain0.FinalDef, f0Rec, 12, oy + 2, 30, 0);
        var final1_0 = AddMachine(topo.Chain1.FinalDef, f1Rec, 26, oy,     30, 3);
        var pre1_0   = AddMachine(topo.Chain1.PreDef!,  p1Rec, 27, oy,     35, 3);

        var final0_1 = AddMachine(topo.Chain0.FinalDef, f0Rec, 29, oy, 24, 0);
        var pre1_1   = AddMachine(topo.Chain1.PreDef!,  p1Rec, 43, oy, 26, 0);
        var final1_1 = AddMachine(topo.Chain1.FinalDef, f1Rec, 48, oy, 26, 0);

        var final0_2 = AddMachine(topo.Chain0.FinalDef, f0Rec, 24, oy + 2, 37, 1);
        var final1_2 = AddMachine(topo.Chain1.FinalDef, f1Rec, 26, oy,     50, 3);
        var pre1_2   = AddMachine(topo.Chain1.PreDef!,  p1Rec, 27, oy,     55, 3);

        if (final0_0 is null || pre1_0 is null || final1_0 is null ||
            final0_1 is null || pre1_1 is null || final1_1 is null ||
            final0_2 is null || pre1_2 is null || final1_2 is null)
            return null;

        // 4. 170 extratoras puras (85 chain0 + 85 chain1) com 3 portas e 3 unidades na linha 5 da baía 2.
        var ext0Info = topo.Chain0.Extractors[0];
        var ext1Info = topo.Chain1.Extractors[0];
        if (ext0Info.Alloc.RoundedMachines != 85 || ext1Info.Alloc.RoundedMachines != 85)
            return null;

        var ext0Rec = catalog.Recipes[ext0Info.Alloc.RecipeId];
        var ext1Rec = catalog.Recipes[ext1Info.Alloc.RecipeId];
        string raw0 = ext0Rec.Outputs.Keys.First();
        string raw1 = ext1Rec.Outputs.Keys.First();

        int ext0Count = 0, ext1Count = 0;
        var mineGroups = new Dictionary<UnifiedLMineGroup, IReadOnlyList<MachineInstance>>();

        MachineInstance? AddExt(int chainIdx, int dx, int y, int dz, int rot)
        {
            var info = chainIdx == 0 ? ext0Info : ext1Info;
            var rec = chainIdx == 0 ? ext0Rec : ext1Rec;
            var inst = AddMachine(info.Def, rec, dx, y, dz, rot);
            if (inst is null) return null;
            if (chainIdx == 0) ext0Count++;
            else ext1Count++;
            return inst;
        }

        bool AddBay(
            UnifiedLMineGroup group,
            int chainIdx,
            int bx,
            int y,
            int z0,
            int rows,
            bool eastOnly = false,
            (int X, int Z)[]? skip = null,
            (int X, int Y, int Z, int Rot)? extraSolo = null)
        {
            var placed = new List<MachineInstance>(rows * (eastOnly ? 1 : 2) + (extraSolo.HasValue ? 1 : 0));
            bool IsSkipped(int x, int z) => skip is not null && skip.Any(s => s.X == x && s.Z == z);

            for (int r = 0; r < rows; r++)
            {
                int z = z0 + r * 5;
                if (!eastOnly && !IsSkipped(bx, z))
                {
                    var w = AddExt(chainIdx, bx, y, z, 0);
                    if (w is null) return false;
                    placed.Add(w);
                }
                int ex = eastOnly ? bx : bx + 7;
                if (!IsSkipped(ex, z))
                {
                    var e = AddExt(chainIdx, ex, y, z, 2);
                    if (e is null) return false;
                    placed.Add(e);
                }
            }
            if (extraSolo is { } solo)
            {
                var m = AddExt(chainIdx, solo.X, solo.Y, solo.Z, solo.Rot);
                if (m is null) return false;
                placed.Add(m);
            }
            mineGroups[group] = placed;
            return true;
        }

        if (!AddBay(UnifiedLMineGroup.B0D1,  0,  0, d1,  0, 6, skip: [(7, 25)]) ||
            !AddBay(UnifiedLMineGroup.B0D2,  0,  0, d2,  0, 6) ||
            !AddBay(UnifiedLMineGroup.B1D1T, 1, 12, d1,  0, 1) ||
            !AddBay(UnifiedLMineGroup.B1D1D, 0, 12, d1,  5, 5, skip: [(12, 25)]) ||
            !AddBay(UnifiedLMineGroup.B1D2,  1, 12, d2,  0, 6) ||
            !AddBay(UnifiedLMineGroup.B2D1N, 1, 24, d1,  0, 3) ||
            !AddBay(UnifiedLMineGroup.B2D1S, 0, 24, d1, 15, 2, extraSolo: (31, d1, 25, 2)) ||
            !AddBay(UnifiedLMineGroup.B2D2N, 1, 24, d2,  0, 2, extraSolo: (31, d2, 25, 2)) ||
            !AddBay(UnifiedLMineGroup.B2D2S, 1, 24, d2, 10, 3, extraSolo: (24, d2, 25, 0)) ||
            !AddBay(UnifiedLMineGroup.B3D1,  0, 36, d1,  0, 6) ||
            !AddBay(UnifiedLMineGroup.B3D2,  0, 36, d2,  0, 6) ||
            !AddBay(UnifiedLMineGroup.B4D1,  1, 48, d1,  0, 6) ||
            !AddBay(UnifiedLMineGroup.B4D2,  1, 48, d2,  0, 6) ||
            !AddBay(UnifiedLMineGroup.B5D1,  0,  0, d1, 30, 6) ||
            !AddBay(UnifiedLMineGroup.B5D2N, 0,  0, d2, 30, 3) ||
            !AddBay(UnifiedLMineGroup.B5D2S, 0,  0, d2, 45, 3) ||
            !AddBay(UnifiedLMineGroup.B6D1,  1, 12, d1, 30, 6, skip: [(19, 35)]) ||
            !AddBay(UnifiedLMineGroup.B6D2,  1, 12, d2, 30, 6) ||
            !AddBay(UnifiedLMineGroup.WEN,   1, 25, d2, 30, 3, eastOnly: true) ||
            !AddBay(UnifiedLMineGroup.WES,   1, 25, d2, 45, 3, eastOnly: true))
            return null;

        if (ext0Count != 85 || ext1Count != 85) return null;

        var unifiedSpec = new UnifiedLBusSpec(
            Bar: bar, Wing: wing,
            C0N: c0N, C1N: c1N, E0: e0,
            C2: c2, C3: c3, C4: c4,
            C0S: c0S, C1S: c1S, E2A: e2A, E2B: e2B,
            Sell0N: sell0N, Sell0S: sell0S, Sell1S: sell1S, SellE2: sellE2,
            Final0_0: final0_0, Pre1_0: pre1_0, Final1_0: final1_0,
            Final0_1: final0_1, Pre1_1: pre1_1, Final1_1: final1_1,
            Final0_2: final0_2, Pre1_2: pre1_2, Final1_2: final1_2,
            RecA: recA, RecB: recB,
            Item0: topo.Chain0.ItemId, Item1: topo.Chain1.ItemId,
            Raw0: raw0, Raw1: raw1,
            MineGroups: mineGroups);

        var effectivePlan = RebuildEffectivePlan(catalog, plan, instancesByRecipe, topo.Consumer, recA, recB);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [], [], UnifiedLSpec: unifiedSpec);
    }
}
