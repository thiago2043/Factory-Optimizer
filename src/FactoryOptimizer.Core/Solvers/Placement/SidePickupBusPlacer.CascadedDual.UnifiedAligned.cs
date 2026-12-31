using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Capacidade geométrica e mapeamento de receitas de um barramento 3D em cascata unificado
/// rotacionado em 90° e alinhado às baías de extratoras (<c>cascaded_dual_unified_aligned</c>):
/// <c>C1_2</c> e os processadores <c>Final0</c>/<c>Final1</c> ocupam a última baía do Deck 1,
/// liberando todas as demais baías puras completas (ex.: 27 pares / 54 consumidoras + 216 minas em 60×14×60).
/// Totalmente genérico: não depende de nomes de itens, máquinas, receitas ou peças de jogo.
/// </summary>
internal sealed record UnifiedCascadedDualAlignedGeometry(
    int Rows,
    int TotalConsumerPairs,
    int MaxExtPerChain,
    int Bays,
    int BayRows,
    string C1PrimaryRecipeId,
    string C1MirrorRecipeId,
    string C1MachineId,
    string C2PrimaryRecipeId,
    string C2MirrorRecipeId,
    string C2MachineId,
    string IntermediateItemId,
    string SoldItemId,
    string Chain0FinalRecipeId,
    string Chain1FinalRecipeId,
    string Chain2FinalRecipeId,
    IReadOnlyList<string> Chain2PreRecipeIds,
    IReadOnlyList<string> Chain0ExtractorRecipeIds,
    IReadOnlyList<string> Chain1ExtractorRecipeIds,
    IReadOnlyList<string> Chain2ExtractorRecipeIds);

/// <summary>
/// Referências exatas e coordenadas derivadas de um layout <c>cascaded_dual_unified_aligned</c>
/// para o roteamento determinístico em <see cref="Optimization.FlowPortMatcher"/>.
/// </summary>
internal sealed record UnifiedCascadedDualAlignedBusSpec(
    TransportPieceDef Belt1,
    TransportPieceDef Belt3,
    TransportPieceDef RampUp,
    TransportPieceDef DescRamp,
    TransportPieceDef StackPacer,
    TransportPieceDef TripleSplitter,
    TransportPieceDef Tap,
    BoundingBox3D Plot,
    int DC,
    int WC,
    int HC,
    int SellDepth,
    int CorrDepth,
    int CorrC2,
    int CorrC1Shared,
    int CorrC2Deep,
    int BeltW,
    int NorthHW,
    int SouthHW,
    int ExtW,
    int ExtD,
    int ExtH,
    int BayW,
    int Sell0X,
    int C2_0X,
    int C2_0CorrX,
    int C1_0X,
    int C1CorrX,
    int C1_1X,
    int C2_1CorrX,
    int C2_1X,
    int Sell1X,
    int C2_2X,
    int C2_2CorrX,
    int C1_2CorrX,
    int C1_2X,
    int C1_2StartZ,
    int GroundY,
    int Deck1Y,
    int Deck2Y,
    int Rows,
    int Bays,
    int BayRows,
    int MaxRowsPerStacker,
    RecipeDef Rec1A,
    RecipeDef Rec1B,
    RecipeDef Rec2A,
    RecipeDef Rec2B,
    string IntermediateItemId,
    string SoldItemId,
    string Chain0ItemId,
    string Chain1ItemId,
    string Chain2ItemId,
    string Raw0ItemId,
    string Raw1ItemId,
    string Raw2ItemId,
    string Chain0FinalRecipeId,
    string Chain1FinalRecipeId,
    string Chain2FinalRecipeId,
    IReadOnlyList<string> Chain2PreRecipeIds,
    MachineInstance[] C2_0,
    MachineInstance[] C1_0,
    MachineInstance[] C1_1,
    MachineInstance[] C2_1,
    MachineInstance[] C2_2,
    MachineInstance[] C1_2,
    FixedAnchor[] Sell0,
    FixedAnchor[] Sell1,
    MachineInstance Final0,
    MachineInstance Final1,
    MachineInstance Final2,
    IReadOnlyList<MachineInstance> Pre2Stages,
    IReadOnlyList<(int BayIndex, int DeckY, IReadOnlyList<MachineInstance> Mines)> Chain0Bays,
    IReadOnlyList<(int BayIndex, int DeckY, IReadOnlyList<MachineInstance> Mines)> Chain1Bays,
    IReadOnlyList<(int BayIndex, int DeckY, IReadOnlyList<MachineInstance> Mines)> Chain2Bays);

internal static partial class SidePickupBusPlacer
{
    private sealed record UnifiedCascadedDualAlignedParams(
        CascadedDualTopology Topo,
        TransportPieceDef Belt1,
        TransportPieceDef Belt3,
        TransportPieceDef RampUp,
        TransportPieceDef DescRamp,
        TransportPieceDef StackPacer,
        TransportPieceDef TripleSplitter,
        BoundingBox3D Plot,
        int NorthHW,
        int SouthHW,
        int Rows,
        int CorrC2,
        int CorrC1Shared,
        int CorrC2Deep,
        int Sell0X,
        int C2_0X,
        int C2_0CorrX,
        int C1_0X,
        int C1CorrX,
        int C1_1X,
        int C2_1CorrX,
        int C2_1X,
        int Sell1X,
        int C2_2X,
        int C2_2CorrX,
        int C1_2CorrX,
        int C1_2X,
        int C1_2StartZ,
        int FinalProcX,
        int FinalProcZ,
        int Final2X,
        int Pre2StartX,
        int GroundY,
        int Deck1Y,
        int Deck2Y,
        int Bays,
        int BayRows,
        int Cap0,
        int Cap1,
        int Cap2,
        int MaxRowsPerStacker,
        GridCoord3D Final0Rot,
        GridCoord3D Final1Rot,
        GridCoord3D Final2Rot,
        GridCoord3D[] Pre2Rots,
        int RampUpLen);

    /// <summary>
    /// Analisa genericamente se o terreno e o plano contínuo comportam o barramento 3D em cascata
    /// unificado rotacionado e alinhado à última baía do Deck 1.
    /// </summary>
    internal static UnifiedCascadedDualAlignedGeometry? TryAnalyzeUnifiedCascadedDualAligned(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null)
    {
        var p = TryComputeUnifiedCascadedDualAlignedParams(
            catalog, probePlan, buildSpace, ruleset, routingOptions, allowedRecipeIds);
        if (p is null) return null;

        int maxPerChain = System.Math.Min(p.Cap0, System.Math.Min(p.Cap1, p.Cap2));
        if (maxPerChain < 1) return null;

        var topo = p.Topo;
        return new UnifiedCascadedDualAlignedGeometry(
            Rows: p.Rows,
            TotalConsumerPairs: 3 * p.Rows,
            MaxExtPerChain: maxPerChain,
            Bays: p.Bays,
            BayRows: p.BayRows,
            C1PrimaryRecipeId: topo.C1.PrimaryRecipe.Id,
            C1MirrorRecipeId: topo.C1.MirrorRecipe.Id,
            C1MachineId: topo.C1.MachineDef.Id,
            C2PrimaryRecipeId: topo.C2.PrimaryRecipe.Id,
            C2MirrorRecipeId: topo.C2.MirrorRecipe.Id,
            C2MachineId: topo.C2.MachineDef.Id,
            IntermediateItemId: topo.IntermediateItemId,
            SoldItemId: topo.SoldItemId,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain2FinalRecipeId: topo.Chain2.FinalAlloc.RecipeId,
            Chain2PreRecipeIds: topo.Chain2.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
            Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain2ExtractorRecipeIds: topo.Chain2.Extractors.Select(e => e.Alloc.RecipeId).ToArray());
    }

    /// <summary>
    /// Posiciona o barramento 3D em cascata unificado rotacionado em 90° e alinhado à última baía
    /// do Deck 1, mantendo 1 único conjunto de processadores rápidos e todas as demais baías puras.
    /// </summary>
    internal static SidePickupBusPlan? TryBuildUnifiedCascadedDualAligned(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null)
    {
        var p = TryComputeUnifiedCascadedDualAlignedParams(
            catalog, plan, buildSpace, ruleset, routingOptions, allowedRecipeIds);
        if (p is null) return null;

        var topo = p.Topo;
        var plot = p.Plot;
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
        FixedAnchor? TryAddSellZone(GridCoord3D sellOrigin)
        {
            string sellId = sellCounter == 0
                ? topo.SellTemplate.InstanceId
                : $"{topo.SellTemplate.InstanceId}#auto{sellCounter + 1}";
            string sellName = sellCounter == 0
                ? topo.SellTemplate.DisplayName
                : $"{topo.SellTemplate.DisplayName} #{sellCounter + 1}";
            sellCounter++;
            var anchor = topo.SellTemplate.WithIdentityAndPlacement(sellId, sellName, sellOrigin, newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(anchor.Bounds) ||
                anchors.Any(a => a.Bounds.Intersects(anchor.Bounds)) ||
                layout.Placeables.Values.Any(m => m.Bounds.Intersects(anchor.Bounds)))
                return null;
            anchors.Add(anchor);
            return anchor;
        }

        bool HasDirectCoupling(MachineInstance producer, FixedAnchor sell) =>
            producer.GetExternalPorts().Any(op =>
                op.Definition.Direction != PortDirection.Input &&
                sell.GetExternalPorts().Any(sp =>
                    sp.Definition.Direction != PortDirection.Output &&
                    op.IsDirectlyConnectedTo(sp)));

        int oz = plot.Min.Z;
        int dC = topo.DC;
        int sellOffsetZ = (dC - topo.SellTemplate.UnrotatedSize.Z) / 2;
        int zStart = oz + p.NorthHW;

        var sell0 = new FixedAnchor[p.Rows];
        var sell1 = new FixedAnchor[p.Rows];
        var c2_0 = new MachineInstance[p.Rows];
        var c1_0 = new MachineInstance[p.Rows];
        var c1_1 = new MachineInstance[p.Rows];
        var c2_1 = new MachineInstance[p.Rows];
        var c2_2 = new MachineInstance[p.Rows];
        var c1_2 = new MachineInstance[p.Rows];

        int rec1ACount = 0, rec1BCount = 0, rec2ACount = 0, rec2BCount = 0;

        for (int r = 0; r < p.Rows; r++)
        {
            int z = zStart + r * dC;

            // Coluna Oeste (rot=2): Sell0 <- C2_0 <- C1_0.
            var mC2_0 = new MachineInstance($"{topo.Rec2B.Id}#{++rec2BCount}", topo.C2.MachineDef,
                new GridCoord3D(p.C2_0X, p.GroundY, z), 2, topo.Rec2B.Id);
            if (!TryAddMachine(mC2_0, topo.Rec2B.Id)) return null;
            var s0 = TryAddSellZone(new GridCoord3D(p.Sell0X, p.GroundY, z + sellOffsetZ));
            if (s0 is null || !HasDirectCoupling(mC2_0, s0)) return null;
            c2_0[r] = mC2_0;
            sell0[r] = s0;

            // Todas as linhas usam Rec1A em C1_0 e Rec1B em C1_1 (Chain0 em Z=z..z+1 e Chain1 em Z=z+4..z+5)
            // para alinhar a árvore de divisão balanceada de 6 vias na cauda de Trunk 0 e Trunk 1.
            var mC1_0 = new MachineInstance($"{topo.Rec1A.Id}#{++rec1ACount}", topo.C1.MachineDef,
                new GridCoord3D(p.C1_0X, p.GroundY, z), 2, topo.Rec1A.Id);
            if (!TryAddMachine(mC1_0, topo.Rec1A.Id)) return null;
            c1_0[r] = mC1_0;

            // Coluna Central-Leste (rot=0): C1_1 -> C2_1 -> Sell1 compartilhada.
            var mC1_1 = new MachineInstance($"{topo.Rec1B.Id}#{++rec1BCount}", topo.C1.MachineDef,
                new GridCoord3D(p.C1_1X, p.GroundY, z), 0, topo.Rec1B.Id);
            if (!TryAddMachine(mC1_1, topo.Rec1B.Id)) return null;
            c1_1[r] = mC1_1;

            var mC2_1 = new MachineInstance($"{topo.Rec2A.Id}#{++rec2ACount}", topo.C2.MachineDef,
                new GridCoord3D(p.C2_1X, p.GroundY, z), 0, topo.Rec2A.Id);
            if (!TryAddMachine(mC2_1, topo.Rec2A.Id)) return null;
            var s1 = TryAddSellZone(new GridCoord3D(p.Sell1X, p.GroundY, z + sellOffsetZ));
            if (s1 is null || !HasDirectCoupling(mC2_1, s1)) return null;
            c2_1[r] = mC2_1;
            sell1[r] = s1;

            // Coluna Leste (a Leste de Sell1): C2_2 no térreo (rot=2) acoplada à face Leste de Sell1.
            var mC2_2 = new MachineInstance($"{topo.Rec2A.Id}#{++rec2ACount}", topo.C2.MachineDef,
                new GridCoord3D(p.C2_2X, p.GroundY, z), 2, topo.Rec2A.Id);
            if (!TryAddMachine(mC2_2, topo.Rec2A.Id)) return null;
            if (!HasDirectCoupling(mC2_2, s1)) return null;
            c2_2[r] = mC2_2;

            // C1_2 no Deck 1 (rot=0), alinhado na última baía e deslocado +2 em Z para queda reta sobre C2_2.
            int c1_2Z = p.C1_2StartZ + r * dC;
            var mC1_2 = new MachineInstance($"{topo.Rec1B.Id}#{++rec1BCount}", topo.C1.MachineDef,
                new GridCoord3D(p.C1_2X, p.Deck1Y, c1_2Z), 0, topo.Rec1B.Id);
            if (!TryAddMachine(mC1_2, topo.Rec1B.Id)) return null;
            c1_2[r] = mC1_2;
        }

        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // Processadores rápidos: Final0/Final1 empilhados no início da última baía do Deck 1;
        // Final2 na rodovia Norte (Oeste) e Pre2Stages à Leste de C1_1 (com rodovia livre em Y=0, Z=0..1).
        var final0 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#1", topo.Chain0.FinalDef,
            new GridCoord3D(p.FinalProcX, p.Deck1Y, p.FinalProcZ), 2, topo.Chain0.FinalAlloc.RecipeId);
        if (!TryAddMachine(final0, topo.Chain0.FinalAlloc.RecipeId)) return null;

        var final1 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#1", topo.Chain1.FinalDef,
            new GridCoord3D(p.FinalProcX, p.Deck1Y + p.Final0Rot.Y, p.FinalProcZ), 2, topo.Chain1.FinalAlloc.RecipeId);
        if (!TryAddMachine(final1, topo.Chain1.FinalAlloc.RecipeId)) return null;

        var final2 = new MachineInstance($"{topo.Chain2.FinalAlloc.RecipeId}#1", topo.Chain2.FinalDef,
            new GridCoord3D(p.Final2X, p.GroundY, oz), 2, topo.Chain2.FinalAlloc.RecipeId);
        if (!TryAddMachine(final2, topo.Chain2.FinalAlloc.RecipeId)) return null;

        var pre2Stages = new List<MachineInstance>();
        int nextPreX = p.Pre2StartX;
        for (int i = topo.Chain2.PreStages.Count - 1; i >= 0; i--)
        {
            var (alloc, def) = topo.Chain2.PreStages[i];
            var rotSize = p.Pre2Rots[i];
            if (nextPreX + rotSize.X >= plot.MaxExclusive.X - 1) return null;
            var inst = new MachineInstance($"{alloc.RecipeId}#1", def,
                new GridCoord3D(nextPreX, p.GroundY, oz), 2, alloc.RecipeId);
            if (!TryAddMachine(inst, alloc.RecipeId)) return null;
            pre2Stages.Insert(0, inst);
            nextPreX += rotSize.X + (i > 0 ? 1 : 0);
        }

        // Preenche as 9 baías puras: fileiras 11..1 primeiro e fileira 0 por último,
        // garantindo que reduções (72 -> 71 -> 70) removam primeiro as minas soltas (1×).
        var q0 = ExpandExtractors(topo.Chain0.Extractors);
        var q1 = ExpandExtractors(topo.Chain1.Extractors);
        var q2 = ExpandExtractors(topo.Chain2.Extractors);
        int idx0 = 0, idx1 = 0, idx2 = 0;

        int totalPerBay = 2 * p.BayRows;
        int[] AllocateEvenly(int total, int bayCount)
        {
            var result = new int[bayCount];
            int remaining = total;
            for (int r = p.BayRows - 1; r >= 0 && remaining > 0; r--)
            {
                for (int b = 0; b < bayCount && remaining > 0; b++)
                {
                    int add = System.Math.Min(2, remaining);
                    result[b] += add;
                    remaining -= add;
                }
            }
            for (int b = 0; b < bayCount; b++)
                result[b] = System.Math.Min(result[b], totalPerBay);
            return result;
        }

        List<MachineInstance>? FillPureBay(
            int bayIndex, int deckY, int quota,
            Queue<(string RecipeId, MachineDef Def)> queue, ref int counter)
        {
            var placed = new List<MachineInstance>();
            int bx = plot.Min.X + bayIndex * topo.BayWidth;
            int remaining = System.Math.Min(quota, queue.Count);
            for (int r = p.BayRows - 1; r >= 0 && remaining > 0; r--)
            {
                int rz = oz + r * topo.ExtD;
                for (int side = 0; side < 2 && remaining > 0; side++)
                {
                    var item = queue.Dequeue();
                    counter++;
                    remaining--;
                    int x = side == 0 ? bx : bx + topo.ExtW + topo.BeltWidth;
                    int rot = side == 0 ? 0 : 2;
                    var inst = new MachineInstance($"{item.RecipeId}#{counter}", item.Def,
                        new GridCoord3D(x, deckY, rz), rot, item.RecipeId);
                    if (!TryAddMachine(inst, item.RecipeId)) return null;
                    placed.Add(inst);
                }
            }
            return placed;
        }

        // Chain0: baías 1..bays-2 no Deck 1.
        var c0Slots = Enumerable.Range(1, p.Bays - 2).Select(b => (Bay: b, DeckY: p.Deck1Y)).ToArray();
        var c0Quotas = AllocateEvenly(q0.Count, c0Slots.Length);
        var c0Bays = new List<(int BayIndex, int DeckY, IReadOnlyList<MachineInstance> Mines)>();
        for (int i = 0; i < c0Slots.Length; i++)
        {
            var mines = FillPureBay(c0Slots[i].Bay, c0Slots[i].DeckY, c0Quotas[i], q0, ref idx0);
            if (mines is null) return null;
            if (mines.Count > 0) c0Bays.Add((c0Slots[i].Bay, c0Slots[i].DeckY, mines));
        }
        if (q0.Count > 0) return null;

        // Chain1: baías 2..bays-1 no Deck 2.
        var c1Slots = Enumerable.Range(2, p.Bays - 2).Select(b => (Bay: b, DeckY: p.Deck2Y)).ToArray();
        var c1Quotas = AllocateEvenly(q1.Count, c1Slots.Length);
        var c1Bays = new List<(int BayIndex, int DeckY, IReadOnlyList<MachineInstance> Mines)>();
        for (int i = 0; i < c1Slots.Length; i++)
        {
            var mines = FillPureBay(c1Slots[i].Bay, c1Slots[i].DeckY, c1Quotas[i], q1, ref idx1);
            if (mines is null) return null;
            if (mines.Count > 0) c1Bays.Add((c1Slots[i].Bay, c1Slots[i].DeckY, mines));
        }
        if (q1.Count > 0) return null;

        // Chain2: baía 0 no Deck 1 + baías 0 e 1 no Deck 2 (todas no lado Oeste).
        var c2Slots = new[] { (Bay: 0, DeckY: p.Deck1Y), (Bay: 0, DeckY: p.Deck2Y), (Bay: 1, DeckY: p.Deck2Y) };
        var c2Quotas = AllocateEvenly(q2.Count, c2Slots.Length);
        var c2Bays = new List<(int BayIndex, int DeckY, IReadOnlyList<MachineInstance> Mines)>();
        for (int i = 0; i < c2Slots.Length; i++)
        {
            var mines = FillPureBay(c2Slots[i].Bay, c2Slots[i].DeckY, c2Quotas[i], q2, ref idx2);
            if (mines is null) return null;
            if (mines.Count > 0) c2Bays.Add((c2Slots[i].Bay, c2Slots[i].DeckY, mines));
        }
        if (q2.Count > 0) return null;

        string raw0 = catalog.Recipes[topo.Chain0.Extractors[0].Alloc.RecipeId].Outputs.Keys.First();
        string raw1 = catalog.Recipes[topo.Chain1.Extractors[0].Alloc.RecipeId].Outputs.Keys.First();
        string raw2 = catalog.Recipes[topo.Chain2.Extractors[0].Alloc.RecipeId].Outputs.Keys.First();

        var spec = new UnifiedCascadedDualAlignedBusSpec(
            Belt1: p.Belt1,
            Belt3: p.Belt3,
            RampUp: p.RampUp,
            DescRamp: p.DescRamp,
            StackPacer: p.StackPacer,
            TripleSplitter: p.TripleSplitter,
            Tap: topo.Tap,
            Plot: plot,
            DC: topo.DC,
            WC: topo.WC,
            HC: topo.HC,
            SellDepth: topo.SellDepth,
            CorrDepth: topo.CorrDepth,
            CorrC2: p.CorrC2,
            CorrC1Shared: p.CorrC1Shared,
            CorrC2Deep: p.CorrC2Deep,
            BeltW: topo.BeltWidth,
            NorthHW: p.NorthHW,
            SouthHW: p.SouthHW,
            ExtW: topo.ExtW,
            ExtD: topo.ExtD,
            ExtH: topo.ExtH,
            BayW: topo.BayWidth,
            Sell0X: p.Sell0X,
            C2_0X: p.C2_0X,
            C2_0CorrX: p.C2_0CorrX,
            C1_0X: p.C1_0X,
            C1CorrX: p.C1CorrX,
            C1_1X: p.C1_1X,
            C2_1CorrX: p.C2_1CorrX,
            C2_1X: p.C2_1X,
            Sell1X: p.Sell1X,
            C2_2X: p.C2_2X,
            C2_2CorrX: p.C2_2CorrX,
            C1_2CorrX: p.C1_2CorrX,
            C1_2X: p.C1_2X,
            C1_2StartZ: p.C1_2StartZ,
            GroundY: p.GroundY,
            Deck1Y: p.Deck1Y,
            Deck2Y: p.Deck2Y,
            Rows: p.Rows,
            Bays: p.Bays,
            BayRows: p.BayRows,
            MaxRowsPerStacker: p.MaxRowsPerStacker,
            Rec1A: topo.Rec1A,
            Rec1B: topo.Rec1B,
            Rec2A: topo.Rec2A,
            Rec2B: topo.Rec2B,
            IntermediateItemId: topo.IntermediateItemId,
            SoldItemId: topo.SoldItemId,
            Chain0ItemId: topo.Chain0.ItemId,
            Chain1ItemId: topo.Chain1.ItemId,
            Chain2ItemId: topo.Chain2.ItemId,
            Raw0ItemId: raw0,
            Raw1ItemId: raw1,
            Raw2ItemId: raw2,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain2FinalRecipeId: topo.Chain2.FinalAlloc.RecipeId,
            Chain2PreRecipeIds: topo.Chain2.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
            C2_0: c2_0,
            C1_0: c1_0,
            C1_1: c1_1,
            C2_1: c2_1,
            C2_2: c2_2,
            C1_2: c1_2,
            Sell0: sell0,
            Sell1: sell1,
            Final0: final0,
            Final1: final1,
            Final2: final2,
            Pre2Stages: pre2Stages,
            Chain0Bays: c0Bays,
            Chain1Bays: c1Bays,
            Chain2Bays: c2Bays);

        var effectivePlan = RebuildCascadedEffectivePlan(catalog, plan, instancesByRecipe, topo);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [], [], UnifiedCascadedDualAlignedSpec: spec);
    }

    private static UnifiedCascadedDualAlignedParams? TryComputeUnifiedCascadedDualAlignedParams(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds)
    {
        if (!ruleset.Is3D || !ruleset.SupportsFreefall ||
            ruleset is Voxel3DRuleset { RequireGroundOrSupport: true })
            return null;

        if (buildSpace.BlockedRegions.Count > 0 || buildSpace.Platforms.Count > 0)
            return null;

        var disjoint = DecomposeIntoDisjointBoxes(buildSpace);
        if (disjoint.Count != 1)
            return null;

        var autoSells = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .ToArray();
        if (autoSells.Length == 0 ||
            buildSpace.FixedAnchors.Any(a => !a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
            return null;

        var topo = TryAnalyzeCascadedDualTopology(catalog, plan, autoSells, routingOptions, allowedRecipeIds);
        if (topo is null)
            return null;

        if (topo.Chain0.PreStages.Count != 0 || topo.Chain1.PreStages.Count != 0 || topo.Chain2.PreStages.Count > 2)
            return null;

        var fastStageIds = topo.Chain2.PreStages.Select(s => s.Alloc.RecipeId)
            .Append(topo.Chain0.FinalAlloc.RecipeId)
            .Append(topo.Chain1.FinalAlloc.RecipeId)
            .Append(topo.Chain2.FinalAlloc.RecipeId)
            .ToArray();
        foreach (string rid in fastStageIds)
        {
            if (!catalog.Recipes.TryGetValue(rid, out var rec) || !rec.PreserveStacks)
                return null;
        }

        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();
        int beltW = topo.BeltWidth;
        if (beltW != 2 || topo.StackPacer is not { StackSize: >= 2 } stackPacer)
            return null;
        if (SpanAlong(stackPacer.SweptLocalCells, axisX: true) != beltW ||
            SpanAlong(stackPacer.SweptLocalCells, axisX: false) != beltW ||
            SpanY(stackPacer.SweptLocalCells) != 2 ||
            stackPacer.Connections is not { IsRoundRobinDistribution: true, Outputs.Count: >= 2 })
            return null;

        var belt1 = topo.FlatBelt;
        if (SpanAlong(belt1.SweptLocalCells, axisX: true) != 1 || SpanY(belt1.SweptLocalCells) != 1)
            return null;

        var belt3 = pieces
            .Where(p => p.ChannelId == belt1.ChannelId && p.IsFlatHorizontal && !p.IsTeleporter &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } && p.BeltInputs.Count > 0 &&
                        SpanAlong(p.SweptLocalCells, axisX: true) == 3 &&
                        SpanAlong(p.SweptLocalCells, axisX: false) == beltW &&
                        SpanY(p.SweptLocalCells) == 1)
            .OrderBy(p => p.RoutingCost)
            .FirstOrDefault();

        // Exige rampa de subida com elevação líquida >= 3 (ex.: exitOffset.Y >= 1) e entrada lateral na base.
        var rampUp = pieces
            .Where(p => p.ChannelId == belt1.ChannelId && !p.IsFlatHorizontal && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } &&
                        (p.BeltInputs.Count > 0 || p.Connections.InputPorts?.Count > 0) &&
                        p.Connections.Outputs.All(o => !o.Face.IsVertical() && o.Cell.Y == 2 && (o.ExitOffset?.Y ?? 0) >= 1) &&
                        SpanAlong(p.SweptLocalCells, axisX: true) == 3 &&
                        SpanAlong(p.SweptLocalCells, axisX: false) == beltW &&
                        SpanY(p.SweptLocalCells) == 3 &&
                        HasLateralLowStepInput(p))
            .OrderBy(p => p.RoutingCost)
            .FirstOrDefault();
        var descRamp = topo.DescRelay;
        if (belt3 is null || rampUp is null ||
            SpanAlong(descRamp.SweptLocalCells, axisX: true) != 3 ||
            SpanAlong(descRamp.SweptLocalCells, axisX: false) != beltW ||
            SpanY(descRamp.SweptLocalCells) != 3)
            return null;

        // Divisor de 3 faces (Norte/Sul/Leste) com RoundRobinByFace para dividir as 6 últimas consumidoras de cada tronco.
        var tripleSplitter = pieces
            .Where(p => p.ChannelId == belt1.ChannelId && !p.IsTeleporter && !p.IsFilter &&
                        p.StackSize == 1 && p.TakeUnitsPerVolume == 0 && p.BufferCapacity > 0 &&
                        p.Connections is { Distribution: OutputDistribution.RoundRobinByFace, EffectiveBranchCount: >= 3 } &&
                        SpanAlong(p.SweptLocalCells, axisX: true) == beltW &&
                        SpanAlong(p.SweptLocalCells, axisX: false) == beltW &&
                        SpanY(p.SweptLocalCells) == 2 &&
                        p.Connections.Outputs.Any(o => o.Face == Direction3D.North) &&
                        p.Connections.Outputs.Any(o => o.Face == Direction3D.South) &&
                        p.Connections.Outputs.Any(o => o.Face == Direction3D.East))
            .OrderByDescending(p => p.MaxRatePerSecond)
            .ThenBy(p => p.RoutingCost)
            .FirstOrDefault();
        if (tripleSplitter is null)
            return null;

        static bool HasLateralLowStepInput(TransportPieceDef piece) =>
            piece.LocalInputPorts.Any(ip => ip.Cell.Y == 0 && (ip.Face == Direction3D.North || ip.Face == Direction3D.South));

        var plot = disjoint[0];
        int groundY = plot.Min.Y;
        int deck1Y = groundY + topo.HC;
        int deck2Y = deck1Y + topo.ExtH;
        int deckCount = (plot.Size.Y - topo.HC) / topo.ExtH;
        if (deckCount < 2 || topo.ExtH < topo.HC + 1)
            return null;

        var final0Rot = GridTransform.RotateSizeY(topo.Chain0.FinalDef.Size, 2);
        var final1Rot = GridTransform.RotateSizeY(topo.Chain1.FinalDef.Size, 2);
        var final2Rot = GridTransform.RotateSizeY(topo.Chain2.FinalDef.Size, 2);
        var pre2Rots = topo.Chain2.PreStages.Select(s => GridTransform.RotateSizeY(s.Def.Size, 2)).ToArray();

        if (final0Rot.Y + final1Rot.Y > topo.HC || final2Rot.Y > topo.HC || pre2Rots.Any(r => r.Y > topo.HC))
            return null;

        // Confirma acoplamento direto simultâneo de SellZone pelas faces Oeste e Leste.
        int sellOffsetZ = (topo.DC - topo.SellTemplate.UnrotatedSize.Z) / 2;
        var probeSell = topo.SellTemplate.WithIdentityAndPlacement("probe-sell", "probe",
            new GridCoord3D(topo.WC, 0, sellOffsetZ), newRotationQuarterTurns: 0);
        var probeWest = new MachineInstance("probe-w", topo.C2.MachineDef, new GridCoord3D(0, 0, 0), 0, topo.Rec2A.Id);
        var probeEast = new MachineInstance("probe-e", topo.C2.MachineDef,
            new GridCoord3D(topo.WC + topo.SellDepth, 0, 0), 2, topo.Rec2A.Id);
        bool coupleWest = probeWest.GetExternalPorts().Any(op =>
            op.Definition.Direction != PortDirection.Input &&
            probeSell.GetExternalPorts().Any(sp => sp.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(sp)));
        bool coupleEast = probeEast.GetExternalPorts().Any(op =>
            op.Definition.Direction != PortDirection.Input &&
            probeSell.GetExternalPorts().Any(sp => sp.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(sp)));
        if (!coupleWest || !coupleEast)
            return null;

        // Exige que as consumidoras C1 e C2 aceitem alimentação coberta pela face Up
        // (Trunk 1 em Y=6 alimenta C1_2 em Y=4..7; c12-{r}-w em Y=3 alimenta C2_2 em Y=0..3).
        var c1Probe = new MachineInstance("probe-c1", topo.C1.MachineDef, GridCoord3D.Zero, 0, topo.Rec1B.Id);
        bool c1HasUpBuf = c1Probe.GetExternalPorts().Any(ep =>
            ep.Definition.Direction != PortDirection.Output &&
            ep.WorldFace == Direction3D.Up &&
            c1Probe.Definition.InputPaths.GetValueOrDefault(ep.Definition.Id)?.BufferId is not null);
        var c2Probe = new MachineInstance("probe-c2", topo.C2.MachineDef, GridCoord3D.Zero, 2, topo.Rec2A.Id);
        bool c2HasUpBuf = c2Probe.GetExternalPorts().Any(ep =>
            ep.Definition.Direction != PortDirection.Output &&
            ep.WorldFace == Direction3D.Up &&
            c2Probe.Definition.InputPaths.GetValueOrDefault(ep.Definition.Id)?.BufferId is not null);
        if (!c1HasUpBuf || !c2HasUpBuf)
            return null;

        // Geometria horizontal (X) das 5 colunas de consumidoras + 2 SellZones + corredores.
        int corrC2 = topo.CorrDepth + beltW;
        int corrC1Shared = 2 * topo.CorrDepth + beltW;
        int corrC2Deep = corrC2 + 1;
        int neededX = topo.SellDepth + topo.WC + corrC2 + topo.WC + corrC1Shared + topo.WC +
                      corrC2 + topo.WC + topo.SellDepth + topo.WC + corrC2Deep;
        if (plot.Size.X < neededX)
            return null;

        int ox = plot.Min.X;
        int sell0X = ox;
        int c2_0X = sell0X + topo.SellDepth;
        int c2_0CorrX = c2_0X + topo.WC;
        int c1_0X = c2_0CorrX + corrC2;
        int c1CorrX = c1_0X + topo.WC;
        int c1_1X = c1CorrX + corrC1Shared;
        int c2_1CorrX = c1_1X + topo.WC;
        int c2_1X = c2_1CorrX + corrC2;
        int sell1X = c2_1X + topo.WC;
        int c2_2X = sell1X + topo.SellDepth;
        int c2_2CorrX = c2_2X + topo.WC;

        int northHW = System.Math.Max(4, System.Math.Max(final2Rot.Z, pre2Rots.Select(r => r.Z).DefaultIfEmpty(0).Max()));
        int southHW = beltW;
        int rows = (plot.Size.Z - northHW - southHW) / topo.DC;
        if (rows < 4)
            return null;

        int bays = plot.Size.X / topo.BayWidth;
        if (bays < 5)
            return null;

        int lastBayX = ox + (bays - 1) * topo.BayWidth;
        int c1_2CorrX = lastBayX;
        int c1_2X = lastBayX + corrC2;
        if (c1_2X + topo.WC + 1 > plot.MaxExclusive.X)
            return null;

        int finalProcX = lastBayX + beltW;
        int finalProcZ = plot.Min.Z;
        int finalProcMaxX = System.Math.Max(final0Rot.X, final1Rot.X);
        int finalProcMaxZ = System.Math.Max(final0Rot.Z, final1Rot.Z);
        if (finalProcX + finalProcMaxX + 3 > plot.MaxExclusive.X)
            return null;
        int c1_2StartZ = finalProcZ + finalProcMaxZ;
        if (c1_2StartZ + rows * topo.DC > plot.MaxExclusive.Z)
            return null;

        // Confirma que C1_2[r] fica deslocado em Z de modo a alinhar sua saída com o slot intermediário de C2_2[r].
        int zStart = plot.Min.Z + northHW;
        var probeC1_2 = new MachineInstance("probe-c12", topo.C1.MachineDef,
            new GridCoord3D(c1_2X, deck1Y, c1_2StartZ), 0, topo.Rec1B.Id);
        var probeC2_2 = new MachineInstance("probe-c22", topo.C2.MachineDef,
            new GridCoord3D(c2_2X, groundY, zStart), 2, topo.Rec2A.Id);
        var c1_2OutZs = probeC1_2.GetExternalPorts()
            .Where(ep => ep.Definition.Direction != PortDirection.Input && ep.WorldFace == Direction3D.East)
            .Select(ep => ep.WorldCell.Z).OrderBy(z => z).ToArray();
        var c2_2InterZs = GetBufferPorts(probeC2_2, topo.IntermediateItemId, topo.Rec2A)
            .Where(ep => ep.WorldFace == Direction3D.East)
            .Select(ep => ep.WorldCell.Z).OrderBy(z => z).ToArray();
        if (c1_2OutZs.Length < beltW || c2_2InterZs.Length < beltW || !c1_2OutZs.Take(beltW).SequenceEqual(c2_2InterZs.Take(beltW)))
            return null;

        int rampUpLen = SpanAlong(rampUp.SweptLocalCells, axisX: true);
        int final2X = ox + beltW + 2 + rampUpLen;
        int pre2StartX = c2_1CorrX + beltW;
        int pre2SpanX = pre2Rots.Sum(r => r.X) + System.Math.Max(0, pre2Rots.Length - 1);
        if (final2X + final2Rot.X >= pre2StartX - 1 || pre2StartX + pre2SpanX >= plot.MaxExclusive.X - 1)
            return null;

        // Confirma que Pre2 (se houver) e Final2 têm portas East/West compatíveis na faixa Z=0..2.
        var probeF2 = new MachineInstance("probe-f2", topo.Chain2.FinalDef,
            new GridCoord3D(final2X, groundY, plot.Min.Z), 2, topo.Chain2.FinalAlloc.RecipeId);
        if (!probeF2.GetExternalPorts().Any(ep => ep.Definition.Direction != PortDirection.Input && ep.WorldFace == Direction3D.West) ||
            !probeF2.GetExternalPorts().Any(ep => ep.Definition.Direction != PortDirection.Output && ep.WorldFace == Direction3D.East))
            return null;

        double extUnitRate = topo.Chain0.Extractors
            .Concat(topo.Chain1.Extractors)
            .Concat(topo.Chain2.Extractors)
            .Select(e =>
            {
                var r = catalog.Recipes[e.Alloc.RecipeId];
                return r.CyclesPerSecond(e.Def, 1) * r.Outputs.Values.Max();
            })
            .DefaultIfEmpty(0)
            .Min();
        if (extUnitRate <= 1e-9)
            return null;

        int maxRowsPerStacker = (int)System.Math.Floor(topo.LooseBeltRatePerSecond / (2.0 * extUnitRate) + 1e-6);
        int bayRows = plot.Size.Z / topo.ExtD;
        if (maxRowsPerStacker < 2 || bayRows < 4 || bayRows > maxRowsPerStacker + 2)
            return null;

        // Capacidade das 9 baías puras: Chain0 = bays-2 no Deck 1; Chain1 = bays-2 no Deck 2; Chain2 = 1 Deck 1 + 2 Deck 2.
        int cap0 = (bays - 2) * 2 * bayRows;
        int cap1 = (bays - 2) * 2 * bayRows;
        int cap2 = 3 * 2 * bayRows;
        int maxCap = System.Math.Min(cap0, System.Math.Min(cap1, cap2));
        if (maxCap < 1)
            return null;

        double maxChainDemand = maxCap * extUnitRate;
        if (maxChainDemand > topo.MaxTrunkItemRatePerSecond + 1e-6)
            return null;

        // Valida vazão mista nas rodovias principais (até 2 minas soltas/baía na fileira 0 + demais empilhadas).
        int bayCountPerChain = System.Math.Max(3, bays - 2);
        int looseMines = bayCountPerChain * 2;
        int packedMines = System.Math.Max(0, maxCap - looseMines);
        double looseRate = looseMines * extUnitRate;
        double packedRate = packedMines * extUnitRate / stackPacer.StackSize;
        if (!belt1.SupportsRates(looseRate, packedRate) ||
            !belt3.SupportsRates(looseRate, packedRate) ||
            !rampUp.SupportsRates(looseRate, packedRate))
            return null;

        bool ProcessorSupports(RecipeAllocation alloc, MachineDef def)
        {
            var r = catalog.Recipes[alloc.RecipeId];
            double inputPerCycle = r.Inputs.Values.First();
            return r.CyclesPerSecond(def, 1) * inputPerCycle * stackPacer.StackSize >= maxChainDemand - 1e-6;
        }
        if (!ProcessorSupports(topo.Chain0.FinalAlloc, topo.Chain0.FinalDef) ||
            !ProcessorSupports(topo.Chain1.FinalAlloc, topo.Chain1.FinalDef) ||
            !ProcessorSupports(topo.Chain2.FinalAlloc, topo.Chain2.FinalDef) ||
            topo.Chain2.PreStages.Any(s => !ProcessorSupports(s.Alloc, s.Def)))
            return null;

        double tailSixItemRate = 6.0 * topo.Rec1A.CyclesPerSecond(topo.C1.MachineDef, 1) * topo.Rec1A.Inputs.Values.First();
        double tailSixPackedVolRate = tailSixItemRate / stackPacer.StackSize;
        if (tailSixPackedVolRate > stackPacer.MaxRatePerSecond + 1e-6 ||
            0.5 * tailSixPackedVolRate > tripleSplitter.MaxRatePerSecond + 1e-6)
            return null;

        return new UnifiedCascadedDualAlignedParams(
            Topo: topo,
            Belt1: belt1,
            Belt3: belt3,
            RampUp: rampUp,
            DescRamp: descRamp,
            StackPacer: stackPacer,
            TripleSplitter: tripleSplitter,
            Plot: plot,
            NorthHW: northHW,
            SouthHW: southHW,
            Rows: rows,
            CorrC2: corrC2,
            CorrC1Shared: corrC1Shared,
            CorrC2Deep: corrC2Deep,
            Sell0X: sell0X,
            C2_0X: c2_0X,
            C2_0CorrX: c2_0CorrX,
            C1_0X: c1_0X,
            C1CorrX: c1CorrX,
            C1_1X: c1_1X,
            C2_1CorrX: c2_1CorrX,
            C2_1X: c2_1X,
            Sell1X: sell1X,
            C2_2X: c2_2X,
            C2_2CorrX: c2_2CorrX,
            C1_2CorrX: c1_2CorrX,
            C1_2X: c1_2X,
            C1_2StartZ: c1_2StartZ,
            FinalProcX: finalProcX,
            FinalProcZ: finalProcZ,
            Final2X: final2X,
            Pre2StartX: pre2StartX,
            GroundY: groundY,
            Deck1Y: deck1Y,
            Deck2Y: deck2Y,
            Bays: bays,
            BayRows: bayRows,
            Cap0: cap0,
            Cap1: cap1,
            Cap2: cap2,
            MaxRowsPerStacker: maxRowsPerStacker,
            Final0Rot: final0Rot,
            Final1Rot: final1Rot,
            Final2Rot: final2Rot,
            Pre2Rots: pre2Rots,
            RampUpLen: rampUpLen);
    }
}
