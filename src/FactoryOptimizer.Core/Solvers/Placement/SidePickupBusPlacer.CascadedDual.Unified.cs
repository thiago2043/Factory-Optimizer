using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Capacidade geométrica e mapeamento de receitas de um barramento 3D em cascata unificado
/// com corredor central compartilhado de dupla face (<c>C1_0</c> e <c>C1_1</c>), <c>SellZone</c>
/// compartilhada entre <c>C2_1</c> e <c>C2_2</c> e apenas 1 conjunto de processadores rápidos.
/// Totalmente genérico: não depende de nomes de itens, máquinas, receitas ou peças de jogo.
/// </summary>
internal sealed record UnifiedCascadedDualGeometry(
    int Cols,
    int Row2Cols,
    int TotalConsumerPairs,
    int MaxExtPerChain,
    int D2NorthRows,
    int D2SouthRows,
    int Bays,
    int C0D1Bays,
    int C1D2NBays,
    int C1D2SBays,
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
/// Referências exatas e coordenadas derivadas de um layout <c>cascaded_dual_unified</c>
/// para o roteamento determinístico em <see cref="Optimization.FlowPortMatcher"/>.
/// </summary>
internal sealed record UnifiedCascadedDualBusSpec(
    TransportPieceDef Belt1,
    TransportPieceDef Belt3,
    TransportPieceDef RampUp,
    TransportPieceDef DescRamp,
    TransportPieceDef StackPacer,
    TransportPieceDef Tap,
    BoundingBox3D Plot,
    int DC,
    int WC,
    int HC,
    int SellDepth,
    int CorrDepth,
    int BeltW,
    int WestHW,
    int EastHW,
    int ExtW,
    int ExtD,
    int ExtH,
    int BayW,
    int Sell0Z,
    int C2_0Z,
    int C2_0CorrZ,
    int C1_0Z,
    int C1CorrZ,
    int C1_1Z,
    int C2_1CorrZ,
    int C2_1Z,
    int Sell1Z,
    int C2_2Z,
    int C2_2CorrZ,
    int C1_2CorrZ,
    int C1_2Z,
    int GroundY,
    int Deck1Y,
    int Deck2Y,
    int D1Rows,
    int D2NorthRows,
    int D2SouthRows,
    int Bays,
    int C0D1Bays,
    int C1D2NBays,
    int C1D2SBays,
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
    IReadOnlyList<(int BayIndex, IReadOnlyList<MachineInstance> Mines)> Chain0D1Bays,
    IReadOnlyList<(int BayIndex, IReadOnlyList<MachineInstance> Mines)> Chain2D1Bays,
    IReadOnlyList<(int BayIndex, IReadOnlyList<MachineInstance> Mines)> Chain1D2NBays,
    IReadOnlyList<(int BayIndex, IReadOnlyList<MachineInstance> Mines)> Chain2D2NBays,
    IReadOnlyList<(int BayIndex, IReadOnlyList<MachineInstance> Mines)> Chain1D2SBays,
    IReadOnlyList<(int BayIndex, IReadOnlyList<MachineInstance> Mines)> Chain2D2SBays);

internal static partial class SidePickupBusPlacer
{
    private sealed record UnifiedCascadedDualParams(
        CascadedDualTopology Topo,
        TransportPieceDef Belt1,
        TransportPieceDef Belt3,
        TransportPieceDef RampUp,
        TransportPieceDef DescRamp,
        TransportPieceDef StackPacer,
        BoundingBox3D Plot,
        int WestHW,
        int EastHW,
        int Cols,
        int Row2Cols,
        int CorrC2,
        int CorrC1Shared,
        int Sell0Z,
        int C2_0Z,
        int C2_0CorrZ,
        int C1_0Z,
        int C1CorrZ,
        int C1_1Z,
        int C2_1CorrZ,
        int C2_1Z,
        int Sell1Z,
        int C2_2Z,
        int C2_2CorrZ,
        int C1_2CorrZ,
        int C1_2Z,
        int FinalProcX,
        int FinalProcZ,
        int Final2Z,
        int GroundY,
        int Deck1Y,
        int Deck2Y,
        int D1Rows,
        int D2TotalRows,
        int D2NorthRows,
        int D2SouthRows,
        int Bays,
        int C0D1Bays,
        int C1D2NBays,
        int C1D2SBays,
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
    /// Analisa genericamente se o terreno e o plano contínuo comportam o barramento 3D
    /// em cascata unificado (sem tiling 2×2, com apenas 1 conjunto de processadores rápidos).
    /// </summary>
    internal static UnifiedCascadedDualGeometry? TryAnalyzeUnifiedCascadedDual(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null,
        int? d2NorthRowsOverride = null)
    {
        var p = TryComputeUnifiedCascadedDualParams(
            catalog, probePlan, buildSpace, ruleset, routingOptions, allowedRecipeIds, d2NorthRowsOverride);
        if (p is null) return null;

        int maxPerChain = System.Math.Min(p.Cap0, System.Math.Min(p.Cap1, p.Cap2));
        if (maxPerChain < 1) return null;

        var topo = p.Topo;
        return new UnifiedCascadedDualGeometry(
            Cols: p.Cols,
            Row2Cols: p.Row2Cols,
            TotalConsumerPairs: 2 * p.Cols + p.Row2Cols,
            MaxExtPerChain: maxPerChain,
            D2NorthRows: p.D2NorthRows,
            D2SouthRows: p.D2SouthRows,
            Bays: p.Bays,
            C0D1Bays: p.C0D1Bays,
            C1D2NBays: p.C1D2NBays,
            C1D2SBays: p.C1D2SBays,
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
    /// Posiciona o barramento 3D em cascata unificado com corredor central de dupla face,
    /// zonas de venda compartilhadas, 1 único conjunto de processadores rápidos e baías puras de extratoras.
    /// </summary>
    internal static SidePickupBusPlan? TryBuildUnifiedCascadedDual(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        UnifiedCascadedDualGeometry geometry,
        IReadOnlySet<string>? allowedRecipeIds = null)
    {
        var p = TryComputeUnifiedCascadedDualParams(
            catalog, plan, buildSpace, ruleset, routingOptions, allowedRecipeIds, geometry.D2NorthRows);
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

        int ox = plot.Min.X;
        int dC = topo.DC;
        int sellOffsetX = (dC - topo.SellTemplate.UnrotatedSize.X) / 2;
        int xStart = ox + p.WestHW;

        var sell0 = new FixedAnchor[p.Cols];
        var sell1 = new FixedAnchor[p.Cols];
        var c2_0 = new MachineInstance[p.Cols];
        var c1_0 = new MachineInstance[p.Cols];
        var c1_1 = new MachineInstance[p.Cols];
        var c2_1 = new MachineInstance[p.Cols];
        var c2_2 = new MachineInstance[p.Row2Cols];
        var c1_2 = new MachineInstance[p.Row2Cols];

        int rec1ACount = 0, rec1BCount = 0, rec2ACount = 0, rec2BCount = 0;

        for (int c = 0; c < p.Cols; c++)
        {
            int x = xStart + c * dC;

            // Fileira Norte (rot=3): Sell0 <- C2_0 <- C1_0. A última coluna de C1_0 usa Rec1B
            // para receber o tronco Chain1 em x+4..5 sem colidir com o tronco Chain0 em C1_1[^1].
            var mC2_0 = new MachineInstance($"{topo.Rec2A.Id}#{++rec2ACount}", topo.C2.MachineDef,
                new GridCoord3D(x, p.GroundY, p.C2_0Z), 3, topo.Rec2A.Id);
            if (!TryAddMachine(mC2_0, topo.Rec2A.Id)) return null;
            var s0 = TryAddSellZone(new GridCoord3D(x + sellOffsetX, p.GroundY, p.Sell0Z));
            if (s0 is null || !HasDirectCoupling(mC2_0, s0)) return null;
            c2_0[c] = mC2_0;
            sell0[c] = s0;

            var c1_0Rec = c < p.Cols - 1 ? topo.Rec1A : topo.Rec1B;
            int c1_0Idx = c < p.Cols - 1 ? ++rec1ACount : ++rec1BCount;
            var mC1_0 = new MachineInstance($"{c1_0Rec.Id}#{c1_0Idx}", topo.C1.MachineDef,
                new GridCoord3D(x, p.GroundY, p.C1_0Z), 3, c1_0Rec.Id);
            if (!TryAddMachine(mC1_0, c1_0Rec.Id)) return null;
            c1_0[c] = mC1_0;

            // Fileira Sul da Banda A (rot=1): C1_1 -> C2_1 -> Sell1 compartilhada.
            var mC1_1 = new MachineInstance($"{topo.Rec1B.Id}#{++rec1BCount}", topo.C1.MachineDef,
                new GridCoord3D(x, p.GroundY, p.C1_1Z), 1, topo.Rec1B.Id);
            if (!TryAddMachine(mC1_1, topo.Rec1B.Id)) return null;
            c1_1[c] = mC1_1;

            var mC2_1 = new MachineInstance($"{topo.Rec2B.Id}#{++rec2BCount}", topo.C2.MachineDef,
                new GridCoord3D(x, p.GroundY, p.C2_1Z), 1, topo.Rec2B.Id);
            if (!TryAddMachine(mC2_1, topo.Rec2B.Id)) return null;
            var s1 = TryAddSellZone(new GridCoord3D(x + sellOffsetX, p.GroundY, p.Sell1Z));
            if (s1 is null || !HasDirectCoupling(mC2_1, s1)) return null;
            c2_1[c] = mC2_1;
            sell1[c] = s1;
        }

        // Fileira 2 (abaixo de Sell1): C2_2 no térreo acoplada à face Sul de Sell1 e C1_2 no Deck 1.
        for (int c = 0; c < p.Row2Cols; c++)
        {
            int x = xStart + c * dC;
            var mC2_2 = new MachineInstance($"{topo.Rec2A.Id}#{++rec2ACount}", topo.C2.MachineDef,
                new GridCoord3D(x, p.GroundY, p.C2_2Z), 3, topo.Rec2A.Id);
            if (!TryAddMachine(mC2_2, topo.Rec2A.Id)) return null;
            if (!HasDirectCoupling(mC2_2, sell1[c])) return null;
            c2_2[c] = mC2_2;

            var mC1_2 = new MachineInstance($"{topo.Rec1B.Id}#{++rec1BCount}", topo.C1.MachineDef,
                new GridCoord3D(x, p.Deck1Y, p.C1_2Z), 1, topo.Rec1B.Id);
            if (!TryAddMachine(mC1_2, topo.Rec1B.Id)) return null;
            c1_2[c] = mC1_2;
        }

        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // 1 único conjunto de processadores rápidos: Final0/Final1 empilhados ao lado de C1_2
        // e Final2 + Pre2Stages na rodovia Leste do térreo.
        var final0 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#1", topo.Chain0.FinalDef,
            new GridCoord3D(p.FinalProcX, p.Deck1Y, p.FinalProcZ), 3, topo.Chain0.FinalAlloc.RecipeId);
        if (!TryAddMachine(final0, topo.Chain0.FinalAlloc.RecipeId)) return null;

        var final1 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#1", topo.Chain1.FinalDef,
            new GridCoord3D(p.FinalProcX, p.Deck1Y + p.Final0Rot.Y, p.FinalProcZ), 3, topo.Chain1.FinalAlloc.RecipeId);
        if (!TryAddMachine(final1, topo.Chain1.FinalAlloc.RecipeId)) return null;

        int final2X = plot.MaxExclusive.X - p.Final2Rot.X;
        var final2 = new MachineInstance($"{topo.Chain2.FinalAlloc.RecipeId}#1", topo.Chain2.FinalDef,
            new GridCoord3D(final2X, p.GroundY, p.Final2Z), 3, topo.Chain2.FinalAlloc.RecipeId);
        if (!TryAddMachine(final2, topo.Chain2.FinalAlloc.RecipeId)) return null;

        // Pre2Stages empilhados ao Sul de Final2 (de jusante para montante), tentando acoplamento direto nas portas North/South.
        var pre2Stages = new List<MachineInstance>();
        var downstream = final2;
        int nextZ = p.Final2Z + p.Final2Rot.Z;
        for (int i = topo.Chain2.PreStages.Count - 1; i >= 0; i--)
        {
            var (alloc, def) = topo.Chain2.PreStages[i];
            var rotSize = p.Pre2Rots[i];
            var downIn = downstream.GetExternalPorts()
                .Where(ep => ep.Definition.Direction != PortDirection.Output && ep.WorldFace == Direction3D.South)
                .OrderBy(ep => ep.WorldCell.X)
                .ToArray();
            if (downIn.Length == 0) return null;

            int chosenX = -1;
            int chosenZ = -1;
            foreach (int zGap in i == topo.Chain2.PreStages.Count - 1 ? new[] { 2 } : new[] { 0, 1 })
            {
                int candZ = nextZ + zGap;
                if (candZ + rotSize.Z > p.C2_1CorrZ - 1) continue;
                for (int px = plot.MaxExclusive.X - rotSize.X; px >= plot.MaxExclusive.X - p.EastHW; px--)
                {
                    var probe = new MachineInstance($"{alloc.RecipeId}#1", def,
                        new GridCoord3D(px, p.GroundY, candZ), 3, alloc.RecipeId);
                    var probeOut = probe.GetExternalPorts()
                        .Where(ep => ep.Definition.Direction != PortDirection.Input && ep.WorldFace == Direction3D.North)
                        .OrderBy(ep => ep.WorldCell.X)
                        .ToArray();
                    if (probeOut.Length == 0) continue;
                    bool aligned = zGap == 0
                        ? probeOut.Any(op => downIn.Any(ip => op.IsDirectlyConnectedTo(ip)))
                        : probeOut.Min(op => op.WorldCell.X) == downIn.Min(ip => ip.WorldCell.X);
                    if (aligned && IsValidPlaceable(probe, layout))
                    {
                        chosenX = px;
                        chosenZ = candZ;
                        break;
                    }
                }
                if (chosenX >= 0) break;
            }
            if (chosenX < 0) return null;

            var inst = new MachineInstance($"{alloc.RecipeId}#1", def,
                new GridCoord3D(chosenX, p.GroundY, chosenZ), 3, alloc.RecipeId);
            if (!TryAddMachine(inst, alloc.RecipeId)) return null;
            pre2Stages.Insert(0, inst);
            downstream = inst;
            nextZ = chosenZ + rotSize.Z;
        }

        // Preenche as 3 cadeias de extratoras em baías 100% puras respeitando as contagens do plano.
        var q0 = ExpandExtractors(topo.Chain0.Extractors);
        var q1 = ExpandExtractors(topo.Chain1.Extractors);
        var q2 = ExpandExtractors(topo.Chain2.Extractors);
        int idx0 = 0, idx1 = 0, idx2 = 0;

        List<MachineInstance>? FillBayGroup(
            int bayIndex, int deckY, int rowStart, int rowEndExclusive,
            Queue<(string RecipeId, MachineDef Def)> queue, ref int counter)
        {
            var placed = new List<MachineInstance>();
            int bx = ox + bayIndex * topo.BayWidth;
            for (int r = rowStart; r < rowEndExclusive && queue.Count > 0; r++)
            {
                int rz = plot.Min.Z + r * topo.ExtD;
                for (int side = 0; side < 2 && queue.Count > 0; side++)
                {
                    var item = queue.Dequeue();
                    counter++;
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

        var c0D1Bays = new List<(int BayIndex, IReadOnlyList<MachineInstance> Mines)>();
        for (int b = 0; b < p.C0D1Bays && q0.Count > 0; b++)
        {
            var mines = FillBayGroup(b, p.Deck1Y, 0, p.D1Rows, q0, ref idx0);
            if (mines is null) return null;
            if (mines.Count > 0) c0D1Bays.Add((b, mines));
        }
        if (q0.Count > 0) return null;

        var c2D1Bays = new List<(int BayIndex, IReadOnlyList<MachineInstance> Mines)>();
        for (int b = p.C0D1Bays; b < p.Bays && q2.Count > 0; b++)
        {
            var mines = FillBayGroup(b, p.Deck1Y, 0, p.D1Rows, q2, ref idx2);
            if (mines is null) return null;
            if (mines.Count > 0) c2D1Bays.Add((b, mines));
        }

        var c1D2NBays = new List<(int BayIndex, IReadOnlyList<MachineInstance> Mines)>();
        for (int b = 0; b < p.C1D2NBays && q1.Count > 0; b++)
        {
            var mines = FillBayGroup(b, p.Deck2Y, 0, p.D2NorthRows, q1, ref idx1);
            if (mines is null) return null;
            if (mines.Count > 0) c1D2NBays.Add((b, mines));
        }

        var c1D2SBays = new List<(int BayIndex, IReadOnlyList<MachineInstance> Mines)>();
        for (int b = 0; b < p.C1D2SBays && q1.Count > 0; b++)
        {
            var mines = FillBayGroup(b, p.Deck2Y, p.D2NorthRows, p.D2TotalRows, q1, ref idx1);
            if (mines is null) return null;
            if (mines.Count > 0) c1D2SBays.Add((b, mines));
        }
        if (q1.Count > 0) return null;

        var c2D2NBays = new List<(int BayIndex, IReadOnlyList<MachineInstance> Mines)>();
        for (int b = p.C1D2NBays; b < p.Bays && q2.Count > 0; b++)
        {
            var mines = FillBayGroup(b, p.Deck2Y, 0, p.D2NorthRows, q2, ref idx2);
            if (mines is null) return null;
            if (mines.Count > 0) c2D2NBays.Add((b, mines));
        }

        var c2D2SBays = new List<(int BayIndex, IReadOnlyList<MachineInstance> Mines)>();
        for (int b = p.C1D2SBays; b < p.Bays && q2.Count > 0; b++)
        {
            var mines = FillBayGroup(b, p.Deck2Y, p.D2NorthRows, p.D2TotalRows, q2, ref idx2);
            if (mines is null) return null;
            if (mines.Count > 0) c2D2SBays.Add((b, mines));
        }
        if (q2.Count > 0) return null;

        string raw0 = catalog.Recipes[topo.Chain0.Extractors[0].Alloc.RecipeId].Outputs.Keys.First();
        string raw1 = catalog.Recipes[topo.Chain1.Extractors[0].Alloc.RecipeId].Outputs.Keys.First();
        string raw2 = catalog.Recipes[topo.Chain2.Extractors[0].Alloc.RecipeId].Outputs.Keys.First();

        var spec = new UnifiedCascadedDualBusSpec(
            Belt1: p.Belt1,
            Belt3: p.Belt3,
            RampUp: p.RampUp,
            DescRamp: p.DescRamp,
            StackPacer: p.StackPacer,
            Tap: topo.Tap,
            Plot: plot,
            DC: topo.DC,
            WC: topo.WC,
            HC: topo.HC,
            SellDepth: topo.SellDepth,
            CorrDepth: topo.CorrDepth,
            BeltW: topo.BeltWidth,
            WestHW: p.WestHW,
            EastHW: p.EastHW,
            ExtW: topo.ExtW,
            ExtD: topo.ExtD,
            ExtH: topo.ExtH,
            BayW: topo.BayWidth,
            Sell0Z: p.Sell0Z,
            C2_0Z: p.C2_0Z,
            C2_0CorrZ: p.C2_0CorrZ,
            C1_0Z: p.C1_0Z,
            C1CorrZ: p.C1CorrZ,
            C1_1Z: p.C1_1Z,
            C2_1CorrZ: p.C2_1CorrZ,
            C2_1Z: p.C2_1Z,
            Sell1Z: p.Sell1Z,
            C2_2Z: p.C2_2Z,
            C2_2CorrZ: p.C2_2CorrZ,
            C1_2CorrZ: p.C1_2CorrZ,
            C1_2Z: p.C1_2Z,
            GroundY: p.GroundY,
            Deck1Y: p.Deck1Y,
            Deck2Y: p.Deck2Y,
            D1Rows: p.D1Rows,
            D2NorthRows: p.D2NorthRows,
            D2SouthRows: p.D2SouthRows,
            Bays: p.Bays,
            C0D1Bays: p.C0D1Bays,
            C1D2NBays: p.C1D2NBays,
            C1D2SBays: p.C1D2SBays,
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
            Chain0D1Bays: c0D1Bays,
            Chain2D1Bays: c2D1Bays,
            Chain1D2NBays: c1D2NBays,
            Chain2D2NBays: c2D2NBays,
            Chain1D2SBays: c1D2SBays,
            Chain2D2SBays: c2D2SBays);

        var effectivePlan = RebuildCascadedEffectivePlan(catalog, plan, instancesByRecipe, topo);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [], [], UnifiedCascadedDualSpec: spec);
    }

    private static UnifiedCascadedDualParams? TryComputeUnifiedCascadedDualParams(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds,
        int? d2NorthRowsOverride)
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

        // Exige pré-empilhamento sem estágios intermediários em Chain0/Chain1 e preservação de pilhas em toda cadeia rápida.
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
            SpanY(stackPacer.SweptLocalCells) != 2)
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
        var rampUp = pieces
            .Where(p => p.ChannelId == belt1.ChannelId && !p.IsFlatHorizontal && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } &&
                        (p.BeltInputs.Count > 0 || p.Connections.InputPorts?.Count > 0) &&
                        p.Connections.Outputs.All(o => !o.Face.IsVertical() && o.Cell.Y == 2) &&
                        SpanAlong(p.SweptLocalCells, axisX: true) == 3 &&
                        SpanAlong(p.SweptLocalCells, axisX: false) == beltW &&
                        SpanY(p.SweptLocalCells) == 3)
            .OrderBy(p => p.RoutingCost)
            .FirstOrDefault();
        var descRamp = topo.DescRelay;
        if (belt3 is null || rampUp is null ||
            SpanAlong(descRamp.SweptLocalCells, axisX: true) != 3 ||
            SpanAlong(descRamp.SweptLocalCells, axisX: false) != beltW ||
            SpanY(descRamp.SweptLocalCells) != 3)
            return null;

        var plot = disjoint[0];
        int groundY = plot.Min.Y;
        int deck1Y = groundY + topo.HC;
        int deck2Y = deck1Y + topo.ExtH;
        int deckCount = (plot.Size.Y - topo.HC) / topo.ExtH;
        if (deckCount < 2 || topo.ExtH < topo.HC + 1)
            return null;

        var final0Rot = GridTransform.RotateSizeY(topo.Chain0.FinalDef.Size, 3);
        var final1Rot = GridTransform.RotateSizeY(topo.Chain1.FinalDef.Size, 3);
        var final2Rot = GridTransform.RotateSizeY(topo.Chain2.FinalDef.Size, 3);
        var pre2Rots = topo.Chain2.PreStages.Select(s => GridTransform.RotateSizeY(s.Def.Size, 3)).ToArray();

        if (final0Rot.Y + final1Rot.Y > topo.HC || final2Rot.Y > topo.HC || pre2Rots.Any(r => r.Y > topo.HC))
            return null;

        // Confirma que o molde de SellZone aceita acoplamento direto simultâneo pelas faces Norte e Sul.
        int sellOffsetX = (topo.DC - topo.SellTemplate.UnrotatedSize.X) / 2;
        var probeSell = topo.SellTemplate.WithIdentityAndPlacement("probe-sell", "probe",
            new GridCoord3D(sellOffsetX, 0, topo.WC), newRotationQuarterTurns: 0);
        var probeNorth = new MachineInstance("probe-n", topo.C2.MachineDef, new GridCoord3D(0, 0, 0), 1, topo.Rec2B.Id);
        var probeSouth = new MachineInstance("probe-s", topo.C2.MachineDef,
            new GridCoord3D(0, 0, topo.WC + topo.SellDepth), 3, topo.Rec2A.Id);
        bool coupleNorth = probeNorth.GetExternalPorts().Any(op =>
            op.Definition.Direction != PortDirection.Input &&
            probeSell.GetExternalPorts().Any(sp => sp.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(sp)));
        bool coupleSouth = probeSouth.GetExternalPorts().Any(op =>
            op.Definition.Direction != PortDirection.Input &&
            probeSell.GetExternalPorts().Any(sp => sp.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(sp)));
        if (!coupleNorth || !coupleSouth)
            return null;

        int westHW = beltW;
        int eastHW = System.Math.Max(4, System.Math.Max(final2Rot.X, pre2Rots.Select(r => r.X).DefaultIfEmpty(0).Max()));
        int cols = (plot.Size.X - westHW - eastHW) / topo.DC;
        if (cols < 4)
            return null;

        int corrC2 = topo.CorrDepth + beltW;
        int corrC1Shared = 2 * topo.CorrDepth + beltW;
        int bandAZ = topo.SellDepth + topo.WC + corrC2 + topo.WC + corrC1Shared + topo.WC + corrC2 + topo.WC + topo.SellDepth;
        int row2NeededZ = bandAZ + topo.WC + corrC2;
        if (plot.Size.Z < row2NeededZ)
            return null;

        int sell0Z = plot.Min.Z;
        int c2_0Z = sell0Z + topo.SellDepth;
        int c2_0CorrZ = c2_0Z + topo.WC;
        int c1_0Z = c2_0CorrZ + corrC2;
        int c1CorrZ = c1_0Z + topo.WC;
        int c1_1Z = c1CorrZ + corrC1Shared;
        int c2_1CorrZ = c1_1Z + topo.WC;
        int c2_1Z = c2_1CorrZ + corrC2;
        int sell1Z = c2_1Z + topo.WC;
        int c2_2Z = sell1Z + topo.SellDepth;
        int c2_2CorrZ = c2_2Z + topo.WC;
        int c1_2CorrZ = sell1Z;
        int c1_2Z = c1_2CorrZ + corrC2;

        int procMaxW = System.Math.Max(final0Rot.X, final1Rot.X);
        int row2Cols = System.Math.Min(cols, (plot.Size.X - westHW - beltW - procMaxW - beltW) / topo.DC);
        if (row2Cols < 2)
            return null;

        int finalProcX = plot.Min.X + westHW + row2Cols * topo.DC + beltW;
        int finalProcZ = sell1Z + topo.SellDepth;
        if (finalProcZ + System.Math.Max(final0Rot.Z, final1Rot.Z) > plot.MaxExclusive.Z - 5)
            return null;
        if (finalProcX + procMaxW + beltW > plot.MaxExclusive.X)
            return null;

        int rampUpLen = SpanAlong(rampUp.SweptLocalCells, axisX: true);
        int c2_0SpineZMax = c2_0CorrZ + corrC2 - 1;
        int final2Z = c2_0SpineZMax + 3 + rampUpLen;
        int pre2Depth = pre2Rots.Sum(r => r.Z) + (pre2Rots.Length > 0 ? 2 : 0);
        if (final2Z + final2Rot.Z + pre2Depth > c2_1CorrZ - 1)
            return null;

        int bays = plot.Size.X / topo.BayWidth;
        if (bays < 3)
            return null;

        int d1Rows = (sell1Z - plot.Min.Z) / topo.ExtD;
        if (d1Rows < 2)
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
        int d2TotalRows = plot.Size.Z / topo.ExtD;
        if (maxRowsPerStacker < 2 || d2TotalRows < 4)
            return null;

        int d2NorthRows = System.Math.Min(d2NorthRowsOverride ?? maxRowsPerStacker,
            System.Math.Min(maxRowsPerStacker, d2TotalRows - 2));
        int d2SouthRows = d2TotalRows - d2NorthRows;
        if (d2NorthRows < 2 || d2SouthRows < 1)
            return null;

        // Garante que a queda do empilhador Norte do Deck 2 caia além de sell1Z (sobre ar livre em Y=deck2Y-1)
        // e que as rodovias empilhadas de Deck 2 (c2D2NHw + c1NHw) caibam antes de finalProcZ + final1Rot.Z.
        int d2NorthDropZ = plot.Min.Z + d2NorthRows * topo.ExtD;
        int c2D2NCorrZ = System.Math.Max(d2NorthDropZ, sell1Z + beltW);
        if (d2NorthDropZ < sell1Z || c2D2NCorrZ + 2 * beltW > finalProcZ + final1Rot.Z)
            return null;

        int c0D1Bays = System.Math.Max(1, bays - 1);
        int c2D1Bays = bays - c0D1Bays;
        int c1D2NBays = (bays + 1) / 2;
        int c2D2NBays = bays - c1D2NBays;

        int bestC1South = -1;
        int bestMinCap = -1;
        int bestCap0 = 0, bestCap1 = 0, bestCap2 = 0;
        for (int s = 0; s <= bays; s++)
        {
            int c1SouthMines = s * 2 * d2SouthRows;
            int c2SouthMines = (bays - s) * 2 * d2SouthRows;
            if (c1SouthMines > 2 * maxRowsPerStacker || c2SouthMines > 2 * maxRowsPerStacker)
                continue;
            int cap0 = c0D1Bays * 2 * d1Rows;
            int cap1 = c1D2NBays * 2 * d2NorthRows + c1SouthMines;
            int cap2 = c2D1Bays * 2 * d1Rows + c2D2NBays * 2 * d2NorthRows + c2SouthMines;
            int minCap = System.Math.Min(cap0, System.Math.Min(cap1, cap2));
            if (minCap > bestMinCap)
            {
                bestMinCap = minCap;
                bestC1South = s;
                bestCap0 = cap0;
                bestCap1 = cap1;
                bestCap2 = cap2;
            }
        }
        if (bestC1South < 0 || bestMinCap < 1)
            return null;

        // Verifica capacidade de vazão empilhada de cada processador rápido e do tronco principal.
        double maxChainDemand = bestMinCap * extUnitRate;
        if (maxChainDemand > topo.MaxTrunkItemRatePerSecond + 1e-6)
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
        {
            return null;
        }

        // Exige que cada grupo de baías do Deck 1 não exceda o limite de 1 esteira solta antes do empilhador.
        if (d1Rows > maxRowsPerStacker)
            return null;

        return new UnifiedCascadedDualParams(
            Topo: topo,
            Belt1: belt1,
            Belt3: belt3,
            RampUp: rampUp,
            DescRamp: descRamp,
            StackPacer: stackPacer,
            Plot: plot,
            WestHW: westHW,
            EastHW: eastHW,
            Cols: cols,
            Row2Cols: row2Cols,
            CorrC2: corrC2,
            CorrC1Shared: corrC1Shared,
            Sell0Z: sell0Z,
            C2_0Z: c2_0Z,
            C2_0CorrZ: c2_0CorrZ,
            C1_0Z: c1_0Z,
            C1CorrZ: c1CorrZ,
            C1_1Z: c1_1Z,
            C2_1CorrZ: c2_1CorrZ,
            C2_1Z: c2_1Z,
            Sell1Z: sell1Z,
            C2_2Z: c2_2Z,
            C2_2CorrZ: c2_2CorrZ,
            C1_2CorrZ: c1_2CorrZ,
            C1_2Z: c1_2Z,
            FinalProcX: finalProcX,
            FinalProcZ: finalProcZ,
            Final2Z: final2Z,
            GroundY: groundY,
            Deck1Y: deck1Y,
            Deck2Y: deck2Y,
            D1Rows: d1Rows,
            D2TotalRows: d2TotalRows,
            D2NorthRows: d2NorthRows,
            D2SouthRows: d2SouthRows,
            Bays: bays,
            C0D1Bays: c0D1Bays,
            C1D2NBays: c1D2NBays,
            C1D2SBays: bestC1South,
            Cap0: bestCap0,
            Cap1: bestCap1,
            Cap2: bestCap2,
            MaxRowsPerStacker: maxRowsPerStacker,
            Final0Rot: final0Rot,
            Final1Rot: final1Rot,
            Final2Rot: final2Rot,
            Pre2Rots: pre2Rots,
            RampUpLen: rampUpLen);
    }

    private static int SpanY(IReadOnlyList<GridCoord3D> cells) =>
        cells.Count == 0 ? 0 : cells.Max(c => c.Y) - cells.Min(c => c.Y) + 1;
}
