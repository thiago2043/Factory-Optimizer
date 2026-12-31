using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Especificação geométrica de um tronco de distribuição do barramento duplo com retirada lateral.
/// Todos os valores são derivados da planta e do catálogo, sem dependência de nomes de um jogo específico.
/// </summary>
internal sealed record SidePickupTrunkSpec(
    string ItemId,
    string SourceRecipeId,
    MachineInstance Producer,
    int SpineY,
    int SpineZMin,
    int SpineZMax,
    int DropColumnX,
    int SpineStartX,
    int SpineEndX,
    Direction3D SpineHeading,
    MachineInstance TailMachine,
    string TailBufferId,
    WorldPort[] TailPorts,
    bool TailOnNorthRow,
    MachineInstance? OverflowConsumer,
    int OverflowBeltX,
    Direction3D OverflowBeltHeading,
    int UpperDropY,
    int UpperDropX,
    bool UpperDropOnEast,
    GridCoord3D? HighStageProducerDropStart,
    Direction3D? HighStageProducerDropHeading,
    Direction3D ProducerExitHeading = Direction3D.South,
    int ZoneIndex = 0,
    bool PreferStackPacer = true,
    CompactSidePickupCorridor? CompactCorridor = null);

/// <summary>Troncos em níveis distintos dentro do mesmo corredor de retiradas.</summary>
internal sealed record CompactSidePickupCorridor(int WestX, int NorthZ, int Columns, int Pitch, int Depth)
{
    public int UpperStartZ => Columns % 2 == 0 ? NorthZ + Depth - 2 : NorthZ;
    public int LowerStartZ(int x)
    {
        int lastPairStart = WestX + (Columns - 1) / 2 * (2 * Pitch);
        int offset = x - lastPairStart;
        return NorthZ + (offset >= 4 && offset <= Pitch + 3 ? 2 : 1);
    }
}

/// <summary>
/// Agrupamento de extratores e processadores pertencentes a um mesmo barramento em plots multi-região.
/// </summary>
internal sealed record SidePickupSupplyZone(
    int ZoneIndex,
    BoundingBox3D RoutingBounds,
    string Final0InstanceId,
    string Final1InstanceId,
    string? Pre1InstanceId,
    IReadOnlySet<string> AssignedExtractorIds);

/// <summary>
/// Guarda o plano local de um setor e os identificadores que ele usa no layout completo.
/// </summary>
internal sealed record SidePickupSector(
    int ZoneIndex,
    SidePickupBusPlan Plan,
    IReadOnlyDictionary<string, string> MachineIdMap);

/// <summary>
/// Capacidade geométrica e mapeamento de receitas de um barramento duplo com retirada lateral
/// derivado diretamente da plot, das peças de transporte e do plano contínuo (sem IDs fixos de jogo).
/// </summary>
internal sealed record SidePickupBusGeometry(
    int MinConsumers,
    int MaxConsumers,
    int MaxExtPerChain,
    int MaxTotalExt,
    double MaxTrunkItemRatePerSecond,
    string ConsumerPrimaryRecipeId,
    string ConsumerMirrorRecipeId,
    string ConsumerMachineId,
    string Chain0FinalRecipeId,
    string Chain1FinalRecipeId,
    string? Chain1PreRecipeId,
    IReadOnlyList<string> Chain0ExtractorRecipeIds,
    IReadOnlyList<string> Chain1ExtractorRecipeIds,
    int ZoneCount = 1,
    string Strategy = "single",
    int RequiredFixedPerChain = 1,
    string? Chain0PreRecipeId = null,
    string? PostConsumerRecipeId = null,
    string? PostConsumerMachineId = null,
    int MinPostConsumers = 0,
    int MaxPostConsumers = 0,
    IReadOnlyList<BoundingBox3D>? SectorBounds = null,
    IReadOnlyList<string>? Chain0PreRecipeIds = null,
    IReadOnlyList<string>? Chain1PreRecipeIds = null);

/// <summary>
/// Resumo público interno da topologia detectada quando há pós-processador de 1 entrada com buffer
/// após o consumidor duplo (usado para inspeção e testes unitários sem expor <c>BusTopology</c>).
/// </summary>
internal sealed record PostBusTopologyProbe(
    string ConsumerPrimaryRecipeId,
    string ConsumerMirrorRecipeId,
    string ConsumerMachineId,
    string PostConsumerRecipeId,
    string PostConsumerMachineId,
    string PostInputItemId,
    string PostOutputItemId,
    string Chain0FinalRecipeId,
    string? Chain0PreRecipeId,
    string Chain1FinalRecipeId,
    string? Chain1PreRecipeId,
    IReadOnlyList<string> Chain0ExtractorRecipeIds,
    IReadOnlyList<string> Chain1ExtractorRecipeIds);

/// <summary>
/// Resultado completo do posicionamento de barramento duplo com retirada lateral.
/// </summary>
internal sealed record SidePickupBusPlan(
    PlacementResult Placement,
    ProductionPlan EffectivePlan,
    IReadOnlyList<SidePickupTrunkSpec> Trunks,
    IReadOnlyList<BoundingBox3D> ReservedBusZones,
    IReadOnlyList<SidePickupSupplyZone>? SupplyZones = null,
    IReadOnlyList<SidePickupSector>? Sectors = null,
    UnifiedLBusSpec? UnifiedLSpec = null,
    CentralLBusSpec? CentralLSpec = null,
    CentralLPostBusSpec? CentralLPostSpec = null,
    UnifiedCascadedDualBusSpec? UnifiedCascadedDualSpec = null,
    UnifiedCascadedDualAlignedBusSpec? UnifiedCascadedDualAlignedSpec = null);

/// <summary>
/// Posicionador genérico de barramento duplo 3D para fábricas densas com retiradas laterais
/// (dois buffers por consumidora, fileiras espelhadas acopladas a zonas de venda, troncos em
/// alturas alternadas e extratores empilhados em andares superiores por gravidade).
/// </summary>
internal static partial class SidePickupBusPlacer
{
    private sealed record ChainInfo(
        string ItemId,
        RecipeAllocation FinalAlloc,
        MachineDef FinalDef,
        IReadOnlyList<(RecipeAllocation Alloc, MachineDef Def)> PreStages,
        List<(RecipeAllocation Alloc, MachineDef Def)> Extractors)
    {
        public RecipeAllocation? PreAlloc => PreStages.Count > 0 ? PreStages[^1].Alloc : null;
        public MachineDef? PreDef => PreStages.Count > 0 ? PreStages[^1].Def : null;
    }

    private sealed record ConsumerProfile(
        RecipeAllocation PrimaryAlloc,
        RecipeDef PrimaryRecipe,
        RecipeDef MirrorRecipe,
        MachineDef MachineDef,
        int TotalCount,
        string Item0,
        string Item1,
        string SlotForItem0,
        string SlotForItem1);

    private sealed record PostConsumerProfile(
        RecipeAllocation Alloc,
        RecipeDef Recipe,
        MachineDef MachineDef,
        string InputItemId,
        string InputBufferId,
        string OutputItemId);

    private sealed record BusTopology(
        TransportPieceDef Tap,
        TransportPieceDef FlatBelt,
        TransportPieceDef? StackPacer,
        int StackLen,
        int StackW,
        int StackH,
        ConsumerProfile Consumer,
        ChainInfo Chain0,
        ChainInfo Chain1,
        RecipeDef RecA,
        RecipeDef RecB,
        BoundingBox3D Plot,
        FixedAnchor SellTemplate,
        int SellDepth,
        int SellHeight,
        int DC,
        int WC,
        int HC,
        int TapLen,
        int CorrDepth,
        int BeltWidth,
        int TotalZ,
        int Cols,
        int GroundCap,
        int ExtW,
        int ExtD,
        int ExtH,
        int DeckCount,
        int BayWidth,
        int Bays,
        int EastBayX,
        int EastBayW,
        int RowsPerBay,
        int ExtPerDeckBay,
        int ExtPerEastCol,
        double MaxTrunkItemRatePerSecond,
        PostConsumerProfile? PostConsumer = null);

    /// <summary>
    /// Analisa se o plano de referência é compatível com a topologia de barramento duplo 3D
    /// e retorna seus limites geométricos exatos sem exigir que as contagens já estejam escaladas.
    /// </summary>
    internal static SidePickupBusGeometry? TryAnalyzeGeometry(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null,
        bool compactCorridor = false)
    {
        var topo = TryAnalyzeTopology(catalog, probePlan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: null, allowMultiRegion: false,
            compactCorridor: compactCorridor);
        if (topo is null) return null;

        return new SidePickupBusGeometry(
            MinConsumers: topo.GroundCap,
            MaxConsumers: topo.GroundCap + (compactCorridor ? 0 : 1),
            MaxExtPerChain: topo.ExtPerDeckBay + topo.ExtPerEastCol,
            MaxTotalExt: 2 * topo.ExtPerDeckBay + topo.ExtPerEastCol,
            MaxTrunkItemRatePerSecond: topo.MaxTrunkItemRatePerSecond,
            ConsumerPrimaryRecipeId: topo.Consumer.PrimaryRecipe.Id,
            ConsumerMirrorRecipeId: topo.Consumer.MirrorRecipe.Id,
            ConsumerMachineId: topo.Consumer.MachineDef.Id,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain1PreRecipeId: topo.Chain1.PreAlloc?.RecipeId,
            Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Strategy: compactCorridor ? "compact_corridor" : "single",
            Chain0PreRecipeId: topo.Chain0.PreAlloc?.RecipeId,
            Chain0PreRecipeIds: topo.Chain0.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
            Chain1PreRecipeIds: topo.Chain1.PreStages.Select(s => s.Alloc.RecipeId).ToArray());
    }

    /// <summary>
    /// Sonda genericamente se o plano contínuo forma um barramento duplo seguido por um estágio
    /// terminal de pós-processamento com 1 entrada em buffer.
    /// </summary>
    internal static PostBusTopologyProbe? TryProbePostConsumerTopology(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null)
    {
        bool multiRegion = buildSpace.AllowedRegions.Count > 1;
        BoundingBox3D? plotOverride = null;
        if (multiRegion && TryDetectDenseLShape(buildSpace) is { } shape)
            plotOverride = new BoundingBox3D(shape.Bar.Min, shape.Wing.Size);
        else if (multiRegion)
            plotOverride = buildSpace.AllowedRegions[0];

        var topo = TryAnalyzeTopology(catalog, probePlan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: plotOverride,
            allowMultiRegion: multiRegion, compactCorridor: false, allowPostConsumer: true);
        if (topo?.PostConsumer is not { } post) return null;

        return new PostBusTopologyProbe(
            ConsumerPrimaryRecipeId: topo.Consumer.PrimaryRecipe.Id,
            ConsumerMirrorRecipeId: topo.Consumer.MirrorRecipe.Id,
            ConsumerMachineId: topo.Consumer.MachineDef.Id,
            PostConsumerRecipeId: post.Alloc.RecipeId,
            PostConsumerMachineId: post.MachineDef.Id,
            PostInputItemId: post.InputItemId,
            PostOutputItemId: post.OutputItemId,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain0PreRecipeId: topo.Chain0.PreAlloc?.RecipeId,
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain1PreRecipeId: topo.Chain1.PreAlloc?.RecipeId,
            Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray());
    }

    private static BusTopology? TryAnalyzeTopology(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds,
        bool enforcePlanCounts,
        BoundingBox3D? plotOverride = null,
        bool allowMultiRegion = false,
        bool compactCorridor = false,
        bool allowPostConsumer = false)
    {
        if (!ruleset.Is3D || !ruleset.SupportsFreefall ||
            ruleset is Voxel3DRuleset { RequireGroundOrSupport: true })
            return null;

        if ((!allowMultiRegion && buildSpace.AllowedRegions.Count != 1) ||
            buildSpace.BlockedRegions.Count > 0 ||
            buildSpace.Platforms.Count > 0)
            return null;

        var autoSells = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .ToArray();
        if (autoSells.Length == 0 ||
            buildSpace.FixedAnchors.Any(a => !a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
            return null;

        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();
        var tap = pieces.FirstOrDefault(p => p.TakeUnitsPerVolume > 0 && p.Connections is { Outputs.Count: > 0 } &&
            (!compactCorridor || (SpanAlong(p.SweptLocalCells, axisX: true) == 2 && p.SweptLocalCells.Max(c => c.Y) == 1)));
        var flatBelt = pieces
            .Where(p => p.IsFlatHorizontal && !p.IsTeleporter && p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } && p.BeltInputs.Count > 0 &&
                        (!compactCorridor || SpanAlong(p.SweptLocalCells, axisX: false) == 2))
            .OrderBy(p => p.SweptLocalCells.Count)
            .FirstOrDefault();
        var descRelay = pieces
            .Where(p => !p.IsFlatHorizontal && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } && (p.BeltInputs.Count > 0 || p.Connections.InputPorts?.Count > 0) &&
                        p.Connections.Outputs.All(o => !o.Face.IsVertical() && o.Cell.Y == 0))
            .OrderBy(p => p.SweptLocalCells.Count)
            .FirstOrDefault();
        if (tap is null || flatBelt is null || (descRelay is null && !compactCorridor))
            return null;

        var stackPacer = pieces
            .Where(p => p.ChannelId == tap.ChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize > 1 &&
                        p.Connections is { Outputs.Count: > 0 })
            .OrderBy(p => p.SweptLocalCells.Count)
            .ThenBy(p => p.RoutingCost)
            .FirstOrDefault();
        int stackLen = stackPacer is null ? 0 : SpanAlong(stackPacer.SweptLocalCells, axisX: true);
        int stackW = stackPacer is null ? 0 : SpanAlong(stackPacer.SweptLocalCells, axisX: false);
        int stackH = stackPacer is null ? 0
            : stackPacer.SweptLocalCells.Max(c => c.Y) - stackPacer.SweptLocalCells.Min(c => c.Y) + 1;

        var consumer = FindConsumerProfile(catalog, plan, allowedRecipeIds, enforcePlanCounts, allowPostConsumer, out var postConsumer);
        if (consumer is null) return null;

        var chains = BuildInputChains(catalog, plan, consumer, enforcePlanCounts);
        if (chains is null) return null;

        // Identifica cadeia de 1 estágio (tronco inferior Y=0) e cadeia de 2 estágios (tronco superior Y=2).
        // Se ambas tiverem o mesmo número de estágios, posiciona o processador final mais largo em Z na cadeia 0
        // (que dispõe da largura total da baía Leste / Final0), evitando rejeição ou falta de folga na cadeia 1.
        var chain0 = chains.Value.Item0Chain;
        var chain1 = chains.Value.Item1Chain;
        if ((chain0.PreAlloc is not null && chain1.PreAlloc is null) ||
            ((chain0.PreAlloc is null) == (chain1.PreAlloc is null) &&
             GridTransform.RotateSizeY(chain0.FinalDef.Size, 1).X < GridTransform.RotateSizeY(chain1.FinalDef.Size, 1).X))
        {
            (chain0, chain1) = (chain1, chain0);
        }

        // Permite cadeias lineares rápidas com múltiplos pré-estágios (ex.: 1+3 ou 3+3 estágios).
        // Garante que todas as receitas intermediárias das duas cadeias sejam distintas entre si.
        var intermediateRecipeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rid in chain0.PreStages.Select(s => s.Alloc.RecipeId)
                     .Append(chain0.FinalAlloc.RecipeId)
                     .Concat(chain1.PreStages.Select(s => s.Alloc.RecipeId))
                     .Append(chain1.FinalAlloc.RecipeId))
        {
            if (!intermediateRecipeIds.Add(rid))
                return null;
        }

        // Exige que 100% das alocações ativas do plano estejam cobertas pela topologia do barramento
        // (evita descartar silenciosamente estágios extras como um 3º estágio consumidor).
        var accountedRecipes = new HashSet<string>(intermediateRecipeIds, StringComparer.OrdinalIgnoreCase)
        {
            consumer.PrimaryRecipe.Id,
            consumer.MirrorRecipe.Id
        };
        if (postConsumer is not null) accountedRecipes.Add(postConsumer.Alloc.RecipeId);
        foreach (var (extAlloc, _) in chain0.Extractors) accountedRecipes.Add(extAlloc.RecipeId);
        foreach (var (extAlloc, _) in chain1.Extractors) accountedRecipes.Add(extAlloc.RecipeId);
        if (plan.Allocations.Any(a => a.RoundedMachines > 0 && !accountedRecipes.Contains(a.RecipeId)))
            return null;

        // Garante que Item0/Item1 correspondem exatamente à ordem (chain0 = tronco Y=0, chain1 = tronco Y=2).
        string item0 = chain0.ItemId;
        string item1 = chain1.ItemId;

        // Calcula orientação das receitas primária/espelhada para que, na face Sul da fileira Norte (rot=3),
        // o Item1 (tronco Y=2) fique no lado interno (x+0..1) e o Item0 (tronco Y=0) no lado externo (x+4..5).
        var (recA, recB) = ResolveMirroredOrientation(consumer, item0, item1);
        if (recA is null || recB is null) return null;

        var plot = plotOverride ?? buildSpace.OverallBounds;
        var sellTemplate = autoSells.OrderBy(a => a.PurchasePrice).First();
        int sellDepth = System.Math.Min(sellTemplate.UnrotatedSize.X, sellTemplate.UnrotatedSize.Z);
        int sellHeight = sellTemplate.UnrotatedSize.Y;

        var rotCons = GridTransform.RotateSizeY(consumer.MachineDef.Size, 1);
        int dC = rotCons.X;
        int wC = rotCons.Z;
        int hC = rotCons.Y;
        if (dC < sellTemplate.UnrotatedSize.X) return null;

        // Usa o menor relé plano possível (tap + esteira curta) para minimizar a latência de retirada lateral,
        // mantendo folga suficiente para a rampa descendente na cauda do tronco elevado.
        int tapLen = SpanAlong(tap.SweptLocalCells, axisX: true);
        int shortRelayLen = SpanAlong(flatBelt.SweptLocalCells, axisX: true);
        int descRelayLen = descRelay is null ? 0 : SpanAlong(descRelay.SweptLocalCells, axisX: true);
        int corrDepth = System.Math.Max(tapLen + shortRelayLen, descRelayLen);
        int beltWidth = SpanAlong(flatBelt.SweptLocalCells, axisX: false);
        // O encaixe alternado exige dois buffers nos cantos e espaço para curvas de uma esteira de largura dupla.
        if (compactCorridor && (shortRelayLen != 1 || dC < 3 * beltWidth))
            return null;
        int gap = compactCorridor ? 2 * tapLen + 1 : 2 * corrDepth + beltWidth;
        int totalZ = 2 * sellDepth + 2 * wC + gap;
        if (totalZ > plot.Size.Z) return null;

        int cols = plot.Size.X / dC;
        if (cols < 2) return null;
        int groundCap = cols * 2;
        if (enforcePlanCounts && (consumer.TotalCount < groundCap ||
            consumer.TotalCount > groundCap + (compactCorridor ? 0 : 1)))
            return null;

        var extSampleDef = chain0.Extractors.Concat(chain1.Extractors).Select(e => e.Def).FirstOrDefault();
        if (extSampleDef is null) return null;
        int extW = extSampleDef.Size.X;
        int extD = extSampleDef.Size.Z;
        int extH = extSampleDef.Size.Y;
        if (extW != extD) return null;

        int deckCount = (plot.Size.Y - hC) / extH;
        if (deckCount < 2) return null;

        int bayWidth = 2 * extW + beltWidth;
        // Reserve a faixa de serviço antes de contar as baías, inclusive em larguras divisíveis pela baía.
        int bays = (plot.Size.X - dC) / bayWidth;
        int eastBayX = plot.Min.X + bays * bayWidth;
        int eastBayW = plot.MaxExclusive.X - eastBayX;
        if (bays < 1 || eastBayW < dC) return null;

        int rowsPerBay = plot.Size.Z / extD;
        int extPerDeckBay = bays * 2 * rowsPerBay;
        int extPerEastCol = rowsPerBay;
        if (enforcePlanCounts)
        {
            int totalExt0 = chain0.Extractors.Sum(e => e.Alloc.RoundedMachines);
            int totalExt1 = chain1.Extractors.Sum(e => e.Alloc.RoundedMachines);
            if (totalExt0 > extPerDeckBay + extPerEastCol ||
                totalExt1 > extPerDeckBay + extPerEastCol ||
                totalExt0 + totalExt1 > 2 * extPerDeckBay + extPerEastCol)
                return null;
        }

        int skybridgeSpan = eastBayX - beltWidth - plot.Min.X;
        if ((chain0.PreStages.Count > 1 && chain0.PreStages.Sum(s => s.Def.Size.X) > skybridgeSpan) ||
            (chain1.PreStages.Count > 1 && chain1.PreStages.Sum(s => s.Def.Size.X) > skybridgeSpan))
            return null;

        bool chain0Preserves = chain0.PreStages.Select(s => s.Alloc.RecipeId).Append(chain0.FinalAlloc.RecipeId)
            .All(rid => catalog.Recipes.TryGetValue(rid, out var r) && r.PreserveStacks);
        bool chain1Preserves = chain1.PreStages.Select(s => s.Alloc.RecipeId).Append(chain1.FinalAlloc.RecipeId)
            .All(rid => catalog.Recipes.TryGetValue(rid, out var r) && r.PreserveStacks);
        double baseBeltRate = System.Math.Min(flatBelt.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell);
        double maxTrunkRate = stackPacer is not null && stackW == beltWidth
            ? (chain0Preserves && chain1Preserves
                ? baseBeltRate * stackPacer.StackSize
                : System.Math.Min(stackPacer.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell) * stackPacer.StackSize)
            : baseBeltRate;

        return new BusTopology(
            Tap: tap,
            FlatBelt: flatBelt,
            StackPacer: stackPacer,
            StackLen: stackLen,
            StackW: stackW,
            StackH: stackH,
            Consumer: consumer,
            Chain0: chain0,
            Chain1: chain1,
            RecA: recA,
            RecB: recB,
            Plot: plot,
            SellTemplate: sellTemplate,
            SellDepth: sellDepth,
            SellHeight: sellHeight,
            DC: dC,
            WC: wC,
            HC: hC,
            TapLen: tapLen,
            CorrDepth: corrDepth,
            BeltWidth: beltWidth,
            TotalZ: totalZ,
            Cols: cols,
            GroundCap: groundCap,
            ExtW: extW,
            ExtD: extD,
            ExtH: extH,
            DeckCount: deckCount,
            BayWidth: bayWidth,
            Bays: bays,
            EastBayX: eastBayX,
            EastBayW: eastBayW,
            RowsPerBay: rowsPerBay,
            ExtPerDeckBay: extPerDeckBay,
            ExtPerEastCol: extPerEastCol,
            MaxTrunkItemRatePerSecond: maxTrunkRate,
            PostConsumer: postConsumer);
    }

    /// <summary>
    /// Tenta construir um arranjo de barramento duplo com retiradas laterais.
    /// Retorna <c>null</c> se o cenário não atender às pré-condições geométricas ou de catálogo,
    /// permitindo recuo transparente para o posicionador genérico padrão.
    /// </summary>
    public static SidePickupBusPlan? TryBuild(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null,
        bool compactCorridor = false)
    {
        var topo = TryAnalyzeTopology(catalog, plan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: true, plotOverride: null, allowMultiRegion: false,
            compactCorridor: compactCorridor);
        if (topo is null) return null;

        var tap = topo.Tap;
        var flatBelt = topo.FlatBelt;
        var stackPacer = topo.StackPacer;
        int stackLen = topo.StackLen;
        int stackW = topo.StackW;
        int stackH = topo.StackH;
        var consumer = topo.Consumer;
        var chain0 = topo.Chain0;
        var chain1 = topo.Chain1;
        string item0 = chain0.ItemId;
        string item1 = chain1.ItemId;
        var recA = topo.RecA;
        var recB = topo.RecB;
        var plot = topo.Plot;
        var sellTemplate = topo.SellTemplate;
        int sellDepth = topo.SellDepth;
        int sellHeight = topo.SellHeight;
        int dC = topo.DC;
        int wC = topo.WC;
        int hC = topo.HC;
        int tapLen = topo.TapLen;
        int corrDepth = topo.CorrDepth;
        int beltWidth = topo.BeltWidth;
        int totalZ = topo.TotalZ;
        int cols = topo.Cols;
        int groundCap = topo.GroundCap;
        bool hasOverflow = consumer.TotalCount == groundCap + 1;
        int extW = topo.ExtW;
        int extD = topo.ExtD;
        int extH = topo.ExtH;
        int bayWidth = topo.BayWidth;
        int bays = topo.Bays;
        int eastBayX = topo.EastBayX;
        int eastBayW = topo.EastBayW;
        int rowsPerBay = topo.RowsPerBay;

        // Monta o layout com todas as máquinas e âncoras de venda diretas.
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
        bool TryAddDirectSellZone(MachineInstance producer, GridCoord3D sellOrigin)
        {
            string sellId = sellCounter == 0 ? sellTemplate.InstanceId : $"{sellTemplate.InstanceId}#auto{sellCounter + 1}";
            string sellName = sellCounter == 0 ? sellTemplate.DisplayName : $"{sellTemplate.DisplayName} #{sellCounter + 1}";
            sellCounter++;
            var anchor = sellTemplate.WithIdentityAndPlacement(sellId, sellName, sellOrigin, newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(anchor.Bounds) ||
                anchors.Any(a => a.Bounds.Intersects(anchor.Bounds)) ||
                layout.Placeables.Values.Any(p => p.Bounds.Intersects(anchor.Bounds)))
                return false;
            if (!producer.GetExternalPorts().Any(op => op.Definition.Direction != PortDirection.Input &&
                    anchor.GetExternalPorts().Any(sp => sp.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(sp))))
                return false;
            anchors.Add(anchor);
            return true;
        }

        int groundY = plot.Min.Y;
        int deck1Y = groundY + hC;
        int deck2Y = deck1Y + extH;
        var final0Size = GridTransform.RotateSizeY(chain0.FinalDef.Size, 1);
        var final1Size = GridTransform.RotateSizeY(chain1.FinalDef.Size, 1);
        bool stackFinalsVertically = deck1Y + final0Size.Y + final1Size.Y <= deck2Y;

        int northPad = (plot.Size.Z - totalZ) / 2;
        if (compactCorridor && !stackFinalsVertically)
        {
            // No corredor compacto com processadores finais altos lado a lado no mesmo deck,
            // desloca as fileiras para Sul o suficiente para acomodar final0 + final1 (e folga de curva).
            int final1YPreview = deck2Y - final1Size.Y;
            int wantedPacerGap = stackPacer is not null && stackW == beltWidth && final1YPreview + stackH <= deck2Y
                ? stackLen + 1
                : 0;
            int compactDepth = 2 * tapLen + 1;
            int upperSpineOffset = cols % 2 == 0 ? compactDepth - 2 : 0;
            int minNorthPad = final0Size.Z + final1Size.Z + wantedPacerGap - (sellDepth + wC + upperSpineOffset);
            int maxNorthPad = plot.Size.Z - totalZ;
            int maxPre1Z = chain1.PreStages.Select(s => s.Def.Size.Z).DefaultIfEmpty(0).Max();
            if (maxPre1Z > sellDepth)
                maxNorthPad = System.Math.Min(maxNorthPad, plot.Size.Z - totalZ + sellDepth - maxPre1Z);
            if (minNorthPad > northPad && minNorthPad <= maxNorthPad)
                northPad = System.Math.Min(maxNorthPad, minNorthPad + beltWidth);
        }

        int rowNZ = plot.Min.Z + northPad + sellDepth;
        int spineZMin = rowNZ + wC + corrDepth;
        int spineZMax = spineZMin + beltWidth - 1;
        int rowSZ = spineZMax + 1 + corrDepth;
        CompactSidePickupCorridor? compact = null;
        if (compactCorridor)
        {
            int corridorNorth = rowNZ + wC;
            compact = new CompactSidePickupCorridor(plot.Min.X, corridorNorth, cols, dC, 2 * tapLen + 1);
            rowSZ = corridorNorth + compact.Depth;
            spineZMin = compact.LowerStartZ(plot.MaxExclusive.X - 1);
            spineZMax = spineZMin + beltWidth - 1;
        }
        int upperSpineZMin = compact?.UpperStartZ ?? spineZMin;
        int upperDropX = compact is null ? eastBayX : plot.MaxExclusive.X - 1;
        int sellOffsetX = (dC - sellTemplate.UnrotatedSize.X) / 2;

        MachineInstance? s0 = null, n0 = null, overflowConsumer = null;
        var consumerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int NextConsumerIndex(string recipeId)
        {
            int next = consumerCounts.GetValueOrDefault(recipeId) + 1;
            consumerCounts[recipeId] = next;
            return next;
        }

        // Fileira Norte (rot=3, aponta para Norte -> SellZone em Z=0..sellDepth-1).
        for (int c = 0; c < cols; c++)
        {
            int x = plot.Min.X + c * dC;
            var rec = compact is not null && c % 2 != 0 ? recB : recA;
            var inst = new MachineInstance($"{rec.Id}#{NextConsumerIndex(rec.Id)}", consumer.MachineDef,
                new GridCoord3D(x, groundY, rowNZ), 3, rec.Id);
            if (!TryAddMachine(inst, rec.Id)) return null;
            if (!TryAddDirectSellZone(inst, new GridCoord3D(x + sellOffsetX, groundY, rowNZ - sellDepth))) return null;
            if (c == 0) n0 = inst;
        }

        // Fileira Sul (rot=1, aponta para Sul -> SellZone em Z=plotMaxZ-sellDepth..plotMaxZ-1).
        // Apenas a cauda compartilhada (S0) usa recA; S1..S4 usam recB para alinhar a ordem X de coleta com a fileira Norte.
        for (int c = 0; c < cols; c++)
        {
            int x = plot.Min.X + c * dC;
            var rec = (compact is null ? c == 0 : c % 2 == 0) ? recA : recB;
            var inst = new MachineInstance($"{rec.Id}#{NextConsumerIndex(rec.Id)}", consumer.MachineDef,
                new GridCoord3D(x, groundY, rowSZ), 1, rec.Id);
            if (!TryAddMachine(inst, rec.Id)) return null;
            if (!TryAddDirectSellZone(inst, new GridCoord3D(x + sellOffsetX, groundY, rowSZ + wC))) return null;
            if (c == 0) s0 = inst;
        }

        // Posiciona cadeias lineares rápidas nas pontes aéreas Sul (cadeia 1) e Norte (cadeia 0),
        // andando de jusante para montante para suportar 1, 2 ou mais pré-estágios em série.
        List<MachineInstance>? PlacePreStagesSkybridge(IReadOnlyList<(RecipeAllocation Alloc, MachineDef Def)> preStages, bool isSouth)
        {
            var placed = new List<MachineInstance>(preStages.Count);
            MachineInstance? downstream = null;
            for (int i = preStages.Count - 1; i >= 0; i--)
            {
                var (alloc, def) = preStages[i];
                int y, z, x;
                if (downstream is null)
                {
                    y = System.Math.Max(groundY + sellHeight, deck1Y - def.Size.Y);
                    z = isSouth ? plot.MaxExclusive.Z - def.Size.Z : plot.Min.Z;
                    x = eastBayX - beltWidth - def.Size.X;
                    if (y + def.Size.Y > deck1Y || def.Size.Z > sellDepth)
                        x = eastBayX;
                }
                else
                {
                    y = downstream.Origin.Y;
                    z = isSouth ? plot.MaxExclusive.Z - def.Size.Z : plot.Min.Z;
                    int tightX = downstream.Origin.X - def.Size.X;
                    var tightProbe = new MachineInstance($"{alloc.RecipeId}#1", def, new GridCoord3D(tightX, y, z), 0, alloc.RecipeId);
                    bool coupled = tightProbe.GetExternalPorts().Any(op =>
                        op.Definition.Direction != PortDirection.Input &&
                        downstream.GetExternalPorts().Any(ip =>
                            ip.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(ip)));
                    x = coupled ? tightX : tightX - 2;
                }
                if (x < plot.Min.X) return null;
                var inst = new MachineInstance($"{alloc.RecipeId}#1", def, new GridCoord3D(x, y, z), 0, alloc.RecipeId);
                if (!TryAddMachine(inst, alloc.RecipeId)) return null;
                placed.Insert(0, inst);
                downstream = inst;
            }
            return placed;
        }

        var pre1Stages = PlacePreStagesSkybridge(chain1.PreStages, isSouth: true);
        if (pre1Stages is null) return null;
        var pre0Stages = PlacePreStagesSkybridge(chain0.PreStages, isSouth: false);
        if (pre0Stages is null) return null;

        // Processadores finais em East Bay Deck 1, apontando para Sul.
        // Quando a soma das alturas cabe no pé-direito do Deck 1, mantém empilhamento vertical idêntico.
        // Quando excede (ex.: cadeia 2+2 com processadores altos), escalona final0 em Z=plot.Min.Z e encosta final1 no teto do Deck 1.
        int final0X = stackFinalsVertically
            ? eastBayX
            : (final0Size.X < eastBayW ? plot.MaxExclusive.X - final0Size.X : eastBayX);
        int final0Z = stackFinalsVertically
            ? (deck1Y >= groundY + hC ? plot.Min.Z + 2 : plot.Min.Z)
            : plot.Min.Z;
        if (final0X + final0Size.X > plot.MaxExclusive.X || final0Z + final0Size.Z > spineZMin) return null;

        var probeFinal1 = new MachineInstance("__probe_f1", chain1.FinalDef, GridCoord3D.Zero, 1, chain1.FinalAlloc.RecipeId);
        var probeFinal1Outs = probeFinal1.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Input)
            .ToArray();
        int final1OutMinXOffset = probeFinal1Outs.Length > 0 ? probeFinal1Outs.Min(p => p.WorldCell.X) : -1;
        int maxFinal1X = plot.MaxExclusive.X - final1Size.X;
        int desiredFinal1X = hasOverflow && final1OutMinXOffset >= 0
            ? System.Math.Min(maxFinal1X, plot.MaxExclusive.X - beltWidth - 1 - final1OutMinXOffset)
            : maxFinal1X;
        int final1X = System.Math.Min(maxFinal1X, System.Math.Max(eastBayX + beltWidth, desiredFinal1X));
        int final1Y = stackFinalsVertically ? deck1Y + final0Size.Y : deck2Y - final1Size.Y;
        int final1PacerGap = stackPacer is not null && stackW == beltWidth &&
                             final1Y + stackH <= deck2Y &&
                             upperSpineZMin - final1Size.Z - (stackLen + 1) >= plot.Min.Z
            ? stackLen + 1
            : 0;
        int final1Z = upperSpineZMin - final1Size.Z - final1PacerGap;
        if (final1X < eastBayX + beltWidth || final1Y < deck1Y || final1Y + final1Size.Y > deck2Y || final1Z < plot.Min.Z)
            return null;
        if (!stackFinalsVertically && final0Z + final0Size.Z > final1Z)
            return null;

        var final0 = new MachineInstance($"{chain0.FinalAlloc.RecipeId}#1", chain0.FinalDef,
            new GridCoord3D(final0X, deck1Y, final0Z), 1, chain0.FinalAlloc.RecipeId);
        if (!TryAddMachine(final0, chain0.FinalAlloc.RecipeId)) return null;

        var final1 = new MachineInstance($"{chain1.FinalAlloc.RecipeId}#1", chain1.FinalDef,
            new GridCoord3D(final1X, final1Y, final1Z), 1, chain1.FinalAlloc.RecipeId);
        if (!TryAddMachine(final1, chain1.FinalAlloc.RecipeId)) return null;

        // Consumidor excedente (ex.: 11º montador) em East Bay Deck 1 ao sul do corredor de entrada.
        // Quando há altura suficiente (final1Y >= deck1Y + 2), usa recA para que ambos os troncos passem
        // em linha reta de 4 células acima das entradas (evitando travamento de Limit Container em curvas).
        int final0OutMinX = final0.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Input)
            .Min(p => p.WorldCell.X);
        int final1OutMinX = final1.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Input)
            .Min(p => p.WorldCell.X);
        bool useElevatedStraightOverflow = hasOverflow &&
            final1PacerGap > 0 &&
            stackPacer is not null &&
            stackH >= 2 &&
            final1Y + stackH <= deck2Y &&
            final1Y >= deck1Y + 2 &&
            final0OutMinX > eastBayX + 1 &&
            final1OutMinX < plot.MaxExclusive.X - beltWidth;
        int ovCorrDepth = tapLen + SpanAlong(flatBelt.SweptLocalCells, axisX: true);
        int overflowZ = spineZMax + 1 + ovCorrDepth;
        if (hasOverflow)
        {
            var ovRec = useElevatedStraightOverflow ? recA : recB;
            overflowConsumer = new MachineInstance($"{ovRec.Id}#{NextConsumerIndex(ovRec.Id)}", consumer.MachineDef,
                new GridCoord3D(eastBayX, deck1Y, overflowZ), 1, ovRec.Id);
            if (!TryAddMachine(overflowConsumer, ovRec.Id)) return null;
            if (!TryAddDirectSellZone(overflowConsumer,
                    new GridCoord3D(eastBayX + sellOffsetX, deck1Y, overflowZ + wC)))
                return null;
        }

        // Atualiza âncoras antes de posicionar extratores para garantir zero colisão com SellZones elevadas.
        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // Deck 1 (Y=4..8): até 24 extratores da cadeia 0 em Bay 1 + Bay 2 (East Bay fica 100% livre para serviço!).
        var extQueue0 = ExpandExtractors(chain0.Extractors);
        var extQueue1 = ExpandExtractors(chain1.Extractors);
        int placedExt0 = 0, placedExt1 = 0;

        bool PlaceInBays(int deckY, Queue<(string RecipeId, MachineDef Def)> queue, ref int counter)
        {
            for (int b = 0; b < bays && queue.Count > 0; b++)
            {
                int bx = plot.Min.X + b * bayWidth;
                for (int r = 0; r < rowsPerBay && queue.Count > 0; r++)
                {
                    int rz = plot.Min.Z + r * extD;
                    var left = queue.Dequeue();
                    counter++;
                    if (!TryAddMachine(new MachineInstance($"{left.RecipeId}#{counter}", left.Def,
                            new GridCoord3D(bx, deckY, rz), 0, left.RecipeId), left.RecipeId))
                        return false;
                    if (queue.Count == 0) break;
                    var right = queue.Dequeue();
                    counter++;
                    if (!TryAddMachine(new MachineInstance($"{right.RecipeId}#{counter}", right.Def,
                            new GridCoord3D(bx + extW + beltWidth, deckY, rz), 2, right.RecipeId), right.RecipeId))
                        return false;
                }
            }
            return true;
        }

        if (!PlaceInBays(deck1Y, extQueue0, ref placedExt0)) return null;
        if (!PlaceInBays(deck2Y, extQueue1, ref placedExt1)) return null;

        // Zonas reservadas mínimas durante a coleta de minérios e para impedir que minas extras
        // invadam as faixas reais dos troncos, retiradas laterais ou portas dos processadores.
        int tapH = tap.SweptLocalCells.Max(c => c.Y) - tap.SweptLocalCells.Min(c => c.Y) + 1;
        int final0ExitLen = spineZMin - (final0Z + final0Size.Z);
        int final0ExitH = stackPacer is not null && stackW == beltWidth &&
                          final0ExitLen >= stackLen + 1 && deck1Y + stackH <= final1Y
            ? stackH
            : 1;
        var reserved = new List<BoundingBox3D>
        {
            // Corredor térreo do barramento duplo (Y=0..hC-1, entre as fileiras Norte e Sul).
            new(new GridCoord3D(plot.Min.X, groundY, rowNZ + wC),
                new GridCoord3D(plot.Size.X, hC, rowSZ - (rowNZ + wC))),
            // Espinha superior em Y=deck1Y (altura 1 apenas).
            new(new GridCoord3D(eastBayX, deck1Y, spineZMin),
                new GridCoord3D(eastBayW, 1, beltWidth)),
            // Saída do estágio elevado final1 em Y=final1Y (altura 1 apenas).
            new(new GridCoord3D(eastBayX + 1, final1Y, upperSpineZMin),
                new GridCoord3D(eastBayW - 1, 1, beltWidth))
        };
        int final0ExitStartZ = final0Z + final0Size.Z;
        if (final0ExitH > 1)
        {
            // Reserva altura do empilhador apenas no trecho pacer + queda (stackLen + 1); o restante fica livre em Y+1.
            int pacerSpan = System.Math.Min(final0ExitLen, stackLen + 1);
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(final0OutMinX, deck1Y, final0ExitStartZ),
                new GridCoord3D(beltWidth, final0ExitH, pacerSpan)));
            if (final0ExitLen > pacerSpan)
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(final0OutMinX, deck1Y, final0ExitStartZ + pacerSpan),
                    new GridCoord3D(beltWidth, 1, final0ExitLen - pacerSpan)));
        }
        else
        {
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(final0OutMinX, deck1Y, final0ExitStartZ),
                new GridCoord3D(beltWidth, 1, final0ExitLen)));
        }
        if (final1PacerGap > 0)
        {
            // Faixa do empilhador de cabeça na saída Sul de final1 (antes de dobrar para Oeste em spineZMin).
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(final1OutMinX, final1Y, final1Z + final1Size.Z),
                new GridCoord3D(beltWidth, stackH, final1PacerGap)));
        }
        if (!useElevatedStraightOverflow && final1Y > deck1Y + 1)
        {
            // Poço vertical único de queda do tronco superior entre final1Y (inclusivo) e deck1Y + 1.
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(upperDropX, deck1Y + 1, upperSpineZMin),
                new GridCoord3D(1, final1Y - deck1Y, beltWidth)));
        }
        if (hasOverflow)
        {
            if (useElevatedStraightOverflow)
            {
                // Desvio para Oeste em Z=spineZMin-2..spineZMin-1 cobrindo ambas as faixas de saída de final0.
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(eastBayX + 1, deck1Y, spineZMin - 2),
                    new GridCoord3D(final0OutMinX + beltWidth - 1 - eastBayX, 1, 2)));
                // Saída elevada do empilhador (Y=final1Y+1) seguindo para Leste até a queda sobre Y=final1Y.
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(final1OutMinX, final1Y + 1, spineZMin),
                    new GridCoord3D(plot.MaxExclusive.X - 1 - final1OutMinX, 1, beltWidth)));
                // Poço vertical único de queda do tronco superior em X=eastBayX de Y=final1Y até Y=deck1Y.
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(eastBayX, deck1Y, spineZMax),
                    new GridCoord3D(1, final1Y - deck1Y + 1, 1)));
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(eastBayX, deck1Y, spineZMax + 1),
                    new GridCoord3D(beltWidth, tapH, ovCorrDepth)));
                // Retirada lateral de slot2 no teto do consumidor excedente a partir da reta em Y=final1Y.
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(plot.MaxExclusive.X - beltWidth, final1Y, spineZMax + 1),
                    new GridCoord3D(beltWidth, tapH, ovCorrDepth)));
            }
            else
            {
                // Apenas as duas faixas de retirada lateral do consumidor excedente, deixando o eixo central livre.
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(eastBayX, deck1Y, spineZMax + 1),
                    new GridCoord3D(beltWidth, tapH, ovCorrDepth)));
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(plot.MaxExclusive.X - beltWidth, deck1Y, spineZMax + 1),
                    new GridCoord3D(beltWidth, tapH, ovCorrDepth)));
            }
        }

        // Protege as células imediatamente adjacentes às portas de entrada e saída dos processadores
        // para que minas extras na faixa Leste não bloqueiem o acoplamento do barramento.
        var processorPortGuards = new HashSet<GridCoord3D>();
        foreach (var proc in pre0Stages.Concat(pre1Stages).Append(final0).Append(final1))
        {
            foreach (var port in proc.GetExternalPorts())
            {
                var cell = port.ExternalNeighborCell;
                if (plot.Contains(cell))
                    processorPortGuards.Add(cell);
            }
        }

        var eastExitClearances = new HashSet<GridCoord3D>();
        var eastRowUsed = new bool[rowsPerBay];
        int exitClearanceLength = SpanAlong(flatBelt.SweptLocalCells, axisX: true) + beltWidth - 1;
        if (!PlaceEastExtras(extQueue0, pre0Stages.Count > 0 ? pre0Stages[0] : final0, ref placedExt0, preferSouthRows: false) ||
            !PlaceEastExtras(extQueue1, pre1Stages.Count > 0 ? pre1Stages[0] : final1, ref placedExt1, preferSouthRows: true))
            return null;

        bool IsExitCellFree(GridCoord3D cell) =>
            plot.Contains(cell) && layout.Space.Contains(cell) &&
            !layout.IsCellOccupied(cell) && !eastExitClearances.Contains(cell) &&
            !reserved.Any(b => b.Contains(cell)) && !processorPortGuards.Contains(cell);

        bool PlaceEastExtras(Queue<(string RecipeId, MachineDef Def)> queue, MachineInstance processor, ref int count, bool preferSouthRows)
        {
            var inputCells = processor.GetExternalPorts().Where(port => port.Definition.Direction != PortDirection.Output)
                .Select(port => port.ExternalNeighborCell).Distinct().ToArray();
            var rowOrder = preferSouthRows
                ? Enumerable.Range(0, rowsPerBay).Reverse().ToArray()
                : Enumerable.Range(0, rowsPerBay).ToArray();
            while (queue.TryDequeue(out var item))
            {
                count++;
                bool placed = false;

                // Passo A: empacota a coluna Leste exclusivamente no deck superior (deck2Y),
                // mantendo o corredor de serviço do Deck 1 totalmente livre e preservando a queda para Oeste.
                foreach (int r in rowOrder)
                {
                    if (eastRowUsed[r]) continue;
                    int rz = plot.Min.Z + r * extD;
                    for (int rotation = 0; rotation < 4 && !placed; rotation++)
                    {
                        var size = GridTransform.RotateSizeY(item.Def.Size, rotation);
                        var origin = new GridCoord3D(plot.MaxExclusive.X - size.X, deck2Y, rz);
                        if (origin.X < eastBayX) continue;
                        var mine = new MachineInstance($"{item.RecipeId}#{count}", item.Def, origin, rotation, item.RecipeId);
                        if (!plot.Contains(mine.Bounds) ||
                            eastExitClearances.Any(mine.Bounds.Contains) ||
                            reserved.Any(mine.Bounds.Intersects) ||
                            processorPortGuards.Any(mine.Bounds.Contains) ||
                            !IsValidPlaceable(mine, layout))
                            continue;

                        foreach (var output in mine.GetExternalPorts().Where(port =>
                                     port.Definition.Direction != PortDirection.Input && port.WorldFace == Direction3D.West))
                        {
                            var exitCell = output.ExternalNeighborCell;
                            if (!IsExitCellFree(exitCell)) continue;
                            var below = exitCell.Step(Direction3D.Down);
                            bool hasHorizontalRoom = IsExitCellFree(exitCell.Step(Direction3D.West));
                            bool hasCanyonDrop = plot.Contains(below) && layout.Space.Contains(below) &&
                                !layout.IsCellOccupied(below) && !reserved.Any(b => b.Contains(below));
                            if (!hasHorizontalRoom && !hasCanyonDrop) continue;

                            if (!TryAddMachine(mine, item.RecipeId)) return false;
                            eastRowUsed[r] = true;
                            eastExitClearances.Add(exitCell);
                            OptimizationRunContext.Log($"BUS_EXTRA {item.RecipeId} {mine.Origin} saída={exitCell}");
                            placed = true;
                            break;
                        }
                    }
                    if (placed) break;
                }
                if (placed) continue;

                // Passo B: alternativa genérica restrita ao deck superior (nunca ocupa deck1Y).
                var candidates = new List<(MachineInstance Machine, GridCoord3D[] Exit, int Distance)>();
                for (int rotation = 0; rotation < 4; rotation++)
                {
                    var size = GridTransform.RotateSizeY(item.Def.Size, rotation);
                    for (int z = plot.Min.Z; z + size.Z <= plot.MaxExclusive.Z; z++)
                    {
                        var origin = new GridCoord3D(plot.MaxExclusive.X - size.X, deck2Y, z);
                        if (origin.X < eastBayX) continue;
                        var mine = new MachineInstance($"{item.RecipeId}#{count}", item.Def, origin, rotation, item.RecipeId);
                        if (eastExitClearances.Any(mine.Bounds.Contains) ||
                            reserved.Any(mine.Bounds.Intersects) ||
                            processorPortGuards.Any(mine.Bounds.Contains) ||
                            !IsValidPlaceable(mine, layout))
                            continue;

                        foreach (var output in mine.GetExternalPorts().Where(port => port.Definition.Direction != PortDirection.Input))
                        {
                            // Deixe espaço para o primeiro trecho antes de encaixar outra mina.
                            var clearance = Enumerable.Range(1, exitClearanceLength)
                                .Select(step => output.WorldCell.Step(output.WorldFace, step))
                                .TakeWhile(IsExitCellFree)
                                .ToArray();
                            if (clearance.Length == 0) continue;
                            int distance = inputCells.Select(cell => cell.ManhattanDistanceTo(clearance[^1]))
                                .DefaultIfEmpty(int.MaxValue).Min();
                            candidates.Add((mine, clearance, distance));
                        }
                    }
                }

                var chosen = candidates.OrderByDescending(candidate => candidate.Exit.Length)
                    .ThenBy(candidate => candidate.Distance).FirstOrDefault();
                if (chosen.Machine is null || !TryAddMachine(chosen.Machine, item.RecipeId)) return false;
                for (int r = 0; r < rowsPerBay; r++)
                {
                    int rowStart = plot.Min.Z + r * extD;
                    int rowEnd = rowStart + extD;
                    if (rowStart < chosen.Machine.Bounds.MaxExclusive.Z && rowEnd > chosen.Machine.Bounds.Min.Z)
                        eastRowUsed[r] = true;
                }
                eastExitClearances.UnionWith(chosen.Exit);
                OptimizationRunContext.Log($"BUS_EXTRA {item.RecipeId} {chosen.Machine.Origin} saída={chosen.Exit[0]}");
            }
            return true;
        }

        if (s0 is null || n0 is null) return null;

        // Localiza exatamente as portas de buffer da máquina-cauda compartilhada (S0).
        var tail0Ports = GetBufferPorts(s0, item0, recA);
        var upperTail = compact is null ? s0 : n0;
        var tail1Ports = GetBufferPorts(upperTail, item1, recA);
        if (tail0Ports.Length == 0 || tail1Ports.Length == 0) return null;

        string tail0Buf = s0.Definition.InputPaths[tail0Ports[0].Definition.Id].BufferId!;
        string tail1Buf = upperTail.Definition.InputPaths[tail1Ports[0].Definition.Id].BufferId!;

        var trunk0 = new SidePickupTrunkSpec(
            ItemId: item0,
            SourceRecipeId: chain0.FinalAlloc.RecipeId,
            Producer: final0,
            SpineY: groundY,
            SpineZMin: spineZMin,
            SpineZMax: spineZMax,
            DropColumnX: plot.MaxExclusive.X - 1,
            SpineStartX: plot.MaxExclusive.X - 1,
            SpineEndX: plot.Min.X + beltWidth,
            SpineHeading: Direction3D.West,
            TailMachine: s0,
            TailBufferId: tail0Buf,
            TailPorts: tail0Ports,
            TailOnNorthRow: false,
            OverflowConsumer: overflowConsumer,
            OverflowBeltX: useElevatedStraightOverflow ? eastBayX + 1 : plot.MaxExclusive.X - 2,
            OverflowBeltHeading: Direction3D.East,
            UpperDropY: deck1Y,
            UpperDropX: plot.MaxExclusive.X - 1,
            UpperDropOnEast: true,
            HighStageProducerDropStart: null,
            HighStageProducerDropHeading: null,
            CompactCorridor: compact);

        var trunk1 = new SidePickupTrunkSpec(
            ItemId: item1,
            SourceRecipeId: chain1.FinalAlloc.RecipeId,
            Producer: final1,
            SpineY: groundY + 2,
            SpineZMin: upperSpineZMin,
            SpineZMax: upperSpineZMin + beltWidth - 1,
            DropColumnX: upperDropX,
            SpineStartX: upperDropX,
            SpineEndX: plot.Min.X + 1,
            SpineHeading: Direction3D.West,
            TailMachine: upperTail,
            TailBufferId: tail1Buf,
            TailPorts: tail1Ports,
            TailOnNorthRow: compact is not null,
            OverflowConsumer: overflowConsumer,
            OverflowBeltX: useElevatedStraightOverflow ? plot.MaxExclusive.X - 2 : eastBayX + 1,
            OverflowBeltHeading: Direction3D.West,
            UpperDropY: deck1Y,
            UpperDropX: upperDropX,
            UpperDropOnEast: false,
            HighStageProducerDropStart: new GridCoord3D(eastBayX + 2, final1Y, upperSpineZMin),
            HighStageProducerDropHeading: Direction3D.West,
            CompactCorridor: compact);

        var effectivePlan = RebuildEffectivePlan(catalog, plan, instancesByRecipe, consumer, recA, recB);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [trunk0, trunk1], reserved);
    }

    private static Queue<(string RecipeId, MachineDef Def)> ExpandExtractors(List<(RecipeAllocation Alloc, MachineDef Def)> extractors)
    {
        var q = new Queue<(string, MachineDef)>();
        foreach (var (alloc, def) in extractors)
            for (int i = 0; i < alloc.RoundedMachines; i++)
                q.Enqueue((alloc.RecipeId, def));
        return q;
    }

    private static WorldPort[] GetBufferPorts(MachineInstance machine, string itemId, RecipeDef recipe)
    {
        var pos = recipe.InputPositions.FirstOrDefault(p => string.Equals(p.ItemId, itemId, StringComparison.OrdinalIgnoreCase));
        if (pos is null) return [];
        return machine.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Output &&
                        machine.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == pos.BufferId)
            .ToArray();
    }

    private static int SpanAlong(IReadOnlyList<GridCoord3D> cells, bool axisX) =>
        axisX
            ? cells.Max(c => c.X) - cells.Min(c => c.X) + 1
            : cells.Max(c => c.Z) - cells.Min(c => c.Z) + 1;

    private static bool IsValidPlaceable(MachineInstance inst, FactoryLayout layout)
    {
        var box = inst.Bounds;
        if (!layout.Space.Contains(box) || layout.Space.IntersectsAnyAnchor(box)) return false;
        for (int y = box.Min.Y; y < box.MaxExclusive.Y; y++)
            for (int z = box.Min.Z; z < box.MaxExclusive.Z; z++)
                for (int x = box.Min.X; x < box.MaxExclusive.X; x++)
                    if (layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, y, z)))
                        return false;
        return true;
    }

    private static ConsumerProfile? FindConsumerProfile(
        FactoryCatalog catalog,
        ProductionPlan plan,
        IReadOnlySet<string>? allowedRecipeIds,
        bool enforcePlanCounts,
        bool allowPostConsumer,
        out PostConsumerProfile? postConsumer)
    {
        postConsumer = null;
        var consumerAllocs = plan.Allocations
            .Where(a => a.RoundedMachines > 0 &&
                        catalog.Machines.TryGetValue(a.MachineId, out var md) && md.Buffers.Count == 2 &&
                        catalog.Recipes.TryGetValue(a.RecipeId, out var rec) && rec.InputPositions.Count == 2)
            .GroupBy(a => a.MachineId, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(a => a.RoundedMachines))
            .FirstOrDefault();
        if (consumerAllocs is null) return null;

        int total = consumerAllocs.Sum(a => a.RoundedMachines);
        if (enforcePlanCounts && total < 4) return null;

        var primaryAlloc = consumerAllocs.OrderByDescending(a => a.RoundedMachines).First();
        var primaryRecipe = catalog.Recipes[primaryAlloc.RecipeId];
        var machineDef = catalog.Machines[primaryAlloc.MachineId];
        if (primaryRecipe.Inputs.Count != 2 || primaryRecipe.Outputs.Count != 1) return null;

        var pos0 = primaryRecipe.InputPositions[0];
        var pos1 = primaryRecipe.InputPositions[1];
        if (string.Equals(pos0.ItemId, pos1.ItemId, StringComparison.OrdinalIgnoreCase)) return null;

        // Procura a receita espelhada de mesmo rendimento com as 2 posições trocadas.
        var candidateRecipes = catalog.Recipes.Values.Where(r =>
            (allowedRecipeIds is null || allowedRecipeIds.Contains(r.Id)) &&
            r.CanRunIn(machineDef));

        var mirror = candidateRecipes.FirstOrDefault(r =>
            !string.Equals(r.Id, primaryRecipe.Id, StringComparison.OrdinalIgnoreCase) &&
            System.Math.Abs(r.DurationSeconds - primaryRecipe.DurationSeconds) < 1e-9 &&
            System.Math.Abs(r.ExtraPower - primaryRecipe.ExtraPower) < 1e-9 &&
            r.PreserveStacks == primaryRecipe.PreserveStacks &&
            r.InputPositions.Count == 2 &&
            r.Outputs.Count == primaryRecipe.Outputs.Count &&
            primaryRecipe.Outputs.All(o => r.Outputs.TryGetValue(o.Key, out var q) && System.Math.Abs(q - o.Value) < 1e-9) &&
            r.Inputs.Count == primaryRecipe.Inputs.Count &&
            primaryRecipe.Inputs.All(i => r.Inputs.TryGetValue(i.Key, out var q) && System.Math.Abs(q - i.Value) < 1e-9) &&
            r.InputPositions.Any(p => p.BufferId == pos0.BufferId && string.Equals(p.ItemId, pos1.ItemId, StringComparison.OrdinalIgnoreCase)) &&
            r.InputPositions.Any(p => p.BufferId == pos1.BufferId && string.Equals(p.ItemId, pos0.ItemId, StringComparison.OrdinalIgnoreCase)));
        if (mirror is null) return null;

        // Verifica se a saída do consumidor duplo é terminal ou alimenta um único pós-processador de 1 entrada com buffer.
        string outItem = primaryRecipe.Outputs.Keys.Single();
        var downstream = plan.Allocations
            .Where(a => a.RoundedMachines > 0 &&
                        !string.Equals(a.RecipeId, primaryRecipe.Id, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(a.RecipeId, mirror.Id, StringComparison.OrdinalIgnoreCase) &&
                        catalog.Recipes.TryGetValue(a.RecipeId, out var otherRec) &&
                        otherRec.Inputs.ContainsKey(outItem))
            .ToArray();
        if (downstream.Length == 0)
        {
            if (plan.TargetRates is { Count: > 0 } && !plan.TargetRates.ContainsKey(outItem))
                return null;
        }
        else
        {
            if (!allowPostConsumer || downstream.Length != 1)
                return null;
            var postAlloc = downstream[0];
            if (!catalog.Recipes.TryGetValue(postAlloc.RecipeId, out var postRec) ||
                !catalog.Machines.TryGetValue(postAlloc.MachineId, out var postDef))
                return null;
            if (postDef.Buffers.Count != 1 || postRec.Inputs.Count != 1 || postRec.Outputs.Count != 1 ||
                postRec.InputPositions.Count != 1 || !postRec.Inputs.ContainsKey(outItem))
                return null;
            string postOutItem = postRec.Outputs.Keys.Single();
            if (plan.TargetRates is { Count: > 0 } && !plan.TargetRates.ContainsKey(postOutItem))
                return null;
            if (plan.Allocations.Any(a =>
                    a.RoundedMachines > 0 &&
                    !string.Equals(a.RecipeId, postAlloc.RecipeId, StringComparison.OrdinalIgnoreCase) &&
                    catalog.Recipes.TryGetValue(a.RecipeId, out var otherRec) &&
                    otherRec.Inputs.ContainsKey(postOutItem)))
                return null;
            postConsumer = new PostConsumerProfile(
                postAlloc, postRec, postDef, outItem, postRec.InputPositions[0].BufferId, postOutItem);
        }

        return new ConsumerProfile(primaryAlloc, primaryRecipe, mirror, machineDef, total,
            pos0.ItemId, pos1.ItemId, pos0.BufferId, pos1.BufferId);
    }

    private static (RecipeDef? RecA, RecipeDef? RecB) ResolveMirroredOrientation(
        ConsumerProfile consumer, string item0, string item1)
    {
        // Testa qual das duas receitas (Primary ou Mirror) coloca item0 no lado de maior Z (X=x+4..5 em rot=3)
        // e item1 no lado de menor Z (X=x+0..1 em rot=3) quando o consumidor está em rot=0 (saída East).
        var temp = new MachineInstance("probe", consumer.MachineDef, GridCoord3D.Zero, 3);
        foreach (var candidate in new[] { consumer.PrimaryRecipe, consumer.MirrorRecipe })
        {
            var other = ReferenceEquals(candidate, consumer.PrimaryRecipe) ? consumer.MirrorRecipe : consumer.PrimaryRecipe;
            var p0 = GetBufferPorts(temp, item0, candidate).Where(p => p.WorldFace == Direction3D.South).ToArray();
            var p1 = GetBufferPorts(temp, item1, candidate).Where(p => p.WorldFace == Direction3D.South).ToArray();
            if (p0.Length == 0 || p1.Length == 0) continue;
            double avgX0 = p0.Average(p => p.WorldCell.X);
            double avgX1 = p1.Average(p => p.WorldCell.X);
            if (avgX0 > avgX1) return (candidate, other);
        }
        return (null, null);
    }

    private static (ChainInfo Item0Chain, ChainInfo Item1Chain)? BuildInputChains(
        FactoryCatalog catalog, ProductionPlan plan, ConsumerProfile consumer, bool enforcePlanCounts)
    {
        var allocByRecipe = plan.Allocations.ToDictionary(a => a.RecipeId, StringComparer.OrdinalIgnoreCase);

        ChainInfo? Trace(string itemId)
        {
            var prodFlow = plan.FlowRequirements.FirstOrDefault(f =>
                string.Equals(f.ItemId, itemId, StringComparison.OrdinalIgnoreCase) &&
                !f.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase) &&
                !f.TargetId.StartsWith("TARGET:", StringComparison.OrdinalIgnoreCase) &&
                !f.TargetId.StartsWith("SURPLUS:", StringComparison.OrdinalIgnoreCase));
            if (prodFlow is null || !allocByRecipe.TryGetValue(prodFlow.SourceId, out var finalAlloc) ||
                (enforcePlanCounts ? finalAlloc.RoundedMachines != 1 : finalAlloc.RoundedMachines < 1) ||
                !catalog.Machines.TryGetValue(finalAlloc.MachineId, out var finalDef))
                return null;

            var preStages = new List<(RecipeAllocation Alloc, MachineDef Def)>();
            var extractors = new List<(RecipeAllocation, MachineDef)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { finalAlloc.RecipeId };

            bool CollectUpstream(string recipeId)
            {
                foreach (var upFlow in plan.FlowRequirements.Where(f =>
                             string.Equals(f.TargetId, recipeId, StringComparison.OrdinalIgnoreCase) &&
                             !f.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!visited.Add(upFlow.SourceId) || !allocByRecipe.TryGetValue(upFlow.SourceId, out var upAlloc) ||
                        !catalog.Recipes.TryGetValue(upAlloc.RecipeId, out var upRec) ||
                        !catalog.Machines.TryGetValue(upAlloc.MachineId, out var upDef))
                        continue;

                    if (upRec.IsExtractionRecipe)
                    {
                        extractors.Add((upAlloc, upDef));
                    }
                    else if (preStages.Count < 4 && upRec.Inputs.Count == 1 && upRec.InputPositions.Count == 0 &&
                             (!enforcePlanCounts || upAlloc.RoundedMachines == 1))
                    {
                        preStages.Insert(0, (upAlloc, upDef));
                        if (!CollectUpstream(upAlloc.RecipeId)) return false;
                    }
                    else
                    {
                        return false;
                    }
                }
                return true;
            }

            if (!CollectUpstream(finalAlloc.RecipeId) || extractors.Count == 0) return null;
            return new ChainInfo(itemId, finalAlloc, finalDef, preStages, extractors);
        }

        var c0 = Trace(consumer.Item0);
        var c1 = Trace(consumer.Item1);
        return c0 is not null && c1 is not null ? (c0, c1) : null;
    }

    private static ProductionPlan RebuildEffectivePlan(
        FactoryCatalog catalog,
        ProductionPlan original,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        ConsumerProfile consumer,
        RecipeDef recA,
        RecipeDef recB)
    {
        int countA = instancesByRecipe.GetValueOrDefault(recA.Id)?.Count ?? 0;
        int countB = instancesByRecipe.GetValueOrDefault(recB.Id)?.Count ?? 0;
        if (countA + countB != consumer.TotalCount) return original;

        var oldConsumerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { recA.Id, recB.Id };
        var oldConsumerAllocs = original.Allocations.Where(a => oldConsumerIds.Contains(a.RecipeId)).ToArray();
        double totalExact = oldConsumerAllocs.Sum(a => a.ExactMachines);
        double totalCycles = oldConsumerAllocs.Sum(a => a.CyclesPerSecond);
        double ratioA = (double)countA / consumer.TotalCount;
        double ratioB = (double)countB / consumer.TotalCount;

        var newAllocs = original.Allocations.Where(a => !oldConsumerIds.Contains(a.RecipeId)).ToList();
        void AddConsumerAlloc(RecipeDef rec, int count, double ratio)
        {
            if (count <= 0) return;
            double cycles = totalCycles * ratio;
            double exact = totalExact * ratio;
            double power = exact * (consumer.MachineDef.PowerUsage + rec.ExtraPower);
            double area = count * consumer.MachineDef.Size.X * (double)consumer.MachineDef.Size.Z;
            var inputs = rec.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            var outputs = rec.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            newAllocs.Add(new RecipeAllocation(rec.Id, consumer.MachineDef.Id, exact, count, cycles, power, area, inputs, outputs));
        }
        AddConsumerAlloc(recA, countA, ratioA);
        AddConsumerAlloc(recB, countB, ratioB);

        var targetRates = original.TargetRates ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var flows = ProductionFlows.Build(newAllocs, original.RawMaterialRates, targetRates, original.SurplusRates, 1e-9, null, catalog);
        var depFlows = ProductionFlows.Build(newAllocs, original.RawMaterialRates, targetRates, original.SurplusRates, 1e-9);
        return new ProductionPlan(original.Status, original.Message, original.SimplexIterations, newAllocs,
            original.ExactMachinesByType, original.RoundedMachinesByType, original.RawMaterialRates, original.SurplusRates,
            flows, original.TotalPower, original.TotalFootprintArea, original.NetProfitPerSecond,
            dependencyFlows: depFlows, targetRates: targetRates);
    }
}
