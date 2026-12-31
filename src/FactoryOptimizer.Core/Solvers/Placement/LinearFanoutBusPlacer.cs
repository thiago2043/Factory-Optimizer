using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Descreve a configuração geométrica e de vazão calculada para uma cadeia linear
/// com leque de consumidoras lentas alimentadas por retiradas laterais em um tronco único:
/// <c>Extratoras -&gt; P1 -&gt; ... -&gt; Pk -&gt; Tronco -&gt; [Retiradas Laterais -&gt; Banco de Consumidoras + Cauda] -&gt; SellZone</c>.
/// </summary>
internal sealed record LinearFanoutGeometry(
    IReadOnlyList<string> ExtractorRecipeIds,
    string ExtractorMachineId,
    IReadOnlyList<LinearStageInfo> FastStages,
    LinearStageInfo ConsumerStage,
    int MaxExtractors,
    int RegularExtractorCapacity,
    int MaxConsumers,
    bool TwoFloors,
    bool UsesPreStacking,
    int StackSize,
    double LooseBeltRatePerSecond,
    double UpstreamRatePerSecond,
    double ExtractorUnitRatePerSecond,
    double ConsumerRawRatePerSecond,
    string RawItemId,
    string ConsumerInputItemId,
    string SoldItemId,
    int ConsRotEast,
    int ConsRotWest,
    int ConsInZOffsetEast,
    int ConsInZOffsetWest,
    int ConsLiftY,
    int Floor0Columns,
    int Floor0Consumers,
    int Floor1Consumers,
    int Deck1WestExtractorRows,
    TransportPieceDef FlatBelt,
    TransportPieceDef ShortBelt,
    TransportPieceDef? LongBelt,
    TransportPieceDef? StackPacer,
    TransportPieceDef TapPiece);

/// <summary>
/// Posicionador e roteador genérico 3D para cadeias lineares com estágios rápidos preservadores
/// de pilhas seguidos por um banco de consumidoras lentas de 1 entrada alimentadas por retiradas laterais.
/// Todos os parâmetros (orientações, alturas, larguras de tronco, posições de porta e capacidades)
/// são inferidos dinamicamente do catálogo, das regras e da região de construção.
/// </summary>
internal static class LinearFanoutBusPlacer
{
    private const double Eps = 1e-7;

    /// <summary>
    /// Analisa se o plano de produção e o espaço comportam um tronco linear com retiradas laterais
    /// para a consumidora final, escolhendo automaticamente entre 1 ou 2 andares de consumidoras.
    /// </summary>
    public static LinearFanoutGeometry? TryAnalyze(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null,
        PhysicsConfig? physics = null)
    {
        if (!ruleset.Is3D || !ruleset.SupportsFreefall || !routingOptions.AllowDirectCoupling ||
            ruleset is Voxel3DRuleset { RequireGroundOrSupport: true })
            return null;

        if (buildSpace.Platforms.Count > 0 || SidePickupBusPlacer.DecomposeIntoDisjointBoxes(buildSpace).Count != 1)
            return null;

        var autoSell = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .OrderBy(a => a.PurchasePrice)
            .FirstOrDefault();
        if (autoSell is null ||
            buildSpace.FixedAnchors.Any(a => !a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
            return null;

        var chain = LinearDeckChainPlacer.TryExtractLinearChain(catalog, plan, allowedRecipeIds);
        if (chain is null)
            return null;

        var (extractors, stages, rawItemId, soldItemId) = chain.Value;
        if (stages.Count < 2)
            return null;

        var consumerStage = stages[^1];
        var fastStages = stages.Take(stages.Count - 1).ToArray();

        // Banco de retiradas laterais atende exclusivamente consumidoras lentas com 1 buffer
        // que não preservam pilhas, mantendo exclusão mútua com LinearDeckChainPlacer.
        if (consumerStage.Recipe.PreserveStacks || consumerStage.Recipe.InputPositions.Count != 1)
            return null;
        if (!fastStages.All(s => s.Recipe.PreserveStacks))
            return null;

        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();
        if (!catalog.Items.TryGetValue(rawItemId, out var rawItem) ||
            !catalog.Items.TryGetValue(consumerStage.InputItemId, out var consInItem) ||
            !catalog.Items.TryGetValue(soldItemId, out var soldItem))
            return null;

        if (!string.Equals(rawItem.ChannelId, consInItem.ChannelId, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!LinearDeckChainPlacer.TrySelectTransportPieces(pieces, rawItem.ChannelId,
                out var flatBelt, out var shortBelt, out var stackPacer))
            return null;

        int beltW = LinearDeckChainPlacer.SpanAlong(flatBelt.SweptLocalCells, axisX: false);
        var longBelt = pieces
            .Where(p => p.ChannelId == flatBelt.ChannelId && p.IsFlatHorizontal && !p.IsTeleporter &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 && p.Connections is { Outputs.Count: > 0 } &&
                        LinearDeckChainPlacer.SpanAlong(p.SweptLocalCells, axisX: false) == beltW &&
                        LinearDeckChainPlacer.SpanAlong(p.SweptLocalCells, axisX: true) == 3)
            .OrderBy(p => p.RoutingCost)
            .FirstOrDefault();

        var tapPiece = SelectTapPiece(pieces, flatBelt.ChannelId, beltW);
        if (tapPiece is null)
            return null;

        // Normaliza todas as vazões em unidades de matéria-prima por segundo.
        double looseBeltRate = System.Math.Min(flatBelt.MaxRatePerSecond, routingOptions.GetChannelRateCap(rawItem.ChannelId));
        bool usesPreStacking = stackPacer is not null &&
            string.Equals(stackPacer.ChannelId, flatBelt.ChannelId, StringComparison.OrdinalIgnoreCase);
        int stackSize = usesPreStacking ? stackPacer!.StackSize : 1;
        double upstreamRate = usesPreStacking ? looseBeltRate * stackSize : looseBeltRate;
        double unitsPerRaw = 1.0;

        foreach (var stage in fastStages)
        {
            double inQty = stage.Recipe.Inputs[stage.InputItemId];
            upstreamRate = System.Math.Min(upstreamRate, stage.CyclesPerSec * inQty / unitsPerRaw);
            unitsPerRaw *= stage.OutputPerCycle / inQty;
        }

        double consInQty = consumerStage.Recipe.Inputs[consumerStage.InputItemId];
        double consRawRate = consumerStage.CyclesPerSec * consInQty / unitsPerRaw;
        double consInPerSec = consumerStage.CyclesPerSec * consInQty;

        // Exclusão mútua com cadeias 1-para-1 rápidas: exige que a consumidora seja de fato lenta.
        if (consRawRate <= Eps || consRawRate >= upstreamRate * 0.75)
            return null;
        if (consInPerSec > tapPiece.MaxRatePerSecond + Eps)
            return null;

        double extUnitRate = extractors.Max(e =>
        {
            var r = catalog.Recipes[e.Alloc.RecipeId];
            return r.CyclesPerSecond(e.Def, 1) * r.Outputs.GetValueOrDefault(rawItemId, 0);
        });
        if (extUnitRate <= Eps)
            return null;

        var extDef = extractors[0].Def;
        if (extractors.Any(e => e.Def.Size != extDef.Size))
            return null;

        var tempLayout = new FactoryLayout(buildSpace, ruleset, physics ?? new PhysicsConfig
        {
            AllowDirectCoupling = routingOptions.AllowDirectCoupling,
            AllowMixedItemsOnLine = routingOptions.AllowMixedItemsOnLine,
            MaxBeltRatePerSecond = routingOptions.MaxChannelRatePerCell,
            BeltSpeedCellsPerSecond = routingOptions.BeltSpeedCellsPerSecond
        });

        if (!TryDiscoverConsumerOrientation(
                consumerStage, consInItem, soldItem, beltW,
                out int rotEast, out int rotWest, out int inZOffsetEast, out int inZOffsetWest,
                out int cLen, out int cDepth))
            return null;

        int cH = consumerStage.MachineDef.Size.Y;
        int tapH = SpanY(tapPiece.SweptLocalCells);
        int tapLen = LinearDeckChainPlacer.SpanAlong(tapPiece.SweptLocalCells, axisX: true);
        int tapOutLocalY = tapPiece.Connections!.Outputs.Min(o => o.Cell.Y);

        var bounds = buildSpace.OverallBounds;
        int extH = extDef.Size.Y;
        bool sellHasUpPorts = autoSell.Ports.Any(p => p.Face == Direction3D.Up && p.Direction == PortDirection.Input) ||
                              (!autoSell.UseManualPorts && autoSell.AutoPortFace == Direction3D.Up);

        int consLiftY = 0;
        if (tapOutLocalY > 0 && sellHasUpPorts && bounds.Size.Y >= cH + tapOutLocalY + extH)
        {
            var probeEast = new MachineInstance("__probe_c", consumerStage.MachineDef, GridCoord3D.Zero, rotEast, consumerStage.Recipe.Id);
            string? reqOut = consumerStage.Recipe.GetOutputPort(soldItem.Id, soldItem.Tags);
            var outPort = probeEast.GetExternalPorts()
                .FirstOrDefault(p => p.WorldFace == Direction3D.East &&
                    (reqOut is null || p.Definition.Id == reqOut) &&
                    p.Definition.AllowsItem(PortDirection.Output, soldItem.ChannelId, soldItem.Id, soldItem.Tags));
            if (outPort.Definition is not null && CanDropHeight(tempLayout, consumerStage.MachineDef, outPort.Definition, tapOutLocalY))
                consLiftY = tapOutLocalY;
        }

        if (consLiftY == 0 && tapOutLocalY > 0)
            return null;

        int floorH = System.Math.Max(cH + consLiftY, tapH);
        int maxFastH = fastStages.Max(s => s.MachineDef.Size.Y);
        int fastLen = fastStages.Sum(s => s.MachineDef.Size.X);
        int fastDepth = fastStages.Max(s => s.MachineDef.Size.Z);
        int sellW = autoSell.UnrotatedSize.X;
        int sellD = autoSell.UnrotatedSize.Z;
        if (bounds.Size.X < beltW + tapLen + cLen + 1 || bounds.Size.Z < fastDepth + cDepth + beltW)
            return null;

        bool allowDropOne = LinearDeckChainPlacer.CanExtractorDropOne(tempLayout, extDef);
        var common = new AnalysisContext(
            catalog, buildSpace, tempLayout, extDef, flatBelt, shortBelt, longBelt, stackPacer, tapPiece,
            extractors.Select(e => e.Alloc.RecipeId).ToArray(), fastStages, consumerStage,
            usesPreStacking, stackSize, looseBeltRate, upstreamRate, extUnitRate, consRawRate,
            rawItemId, consumerStage.InputItemId, soldItemId,
            rotEast, rotWest, inZOffsetEast, inZOffsetWest,
            cLen, cDepth, cH, tapLen, beltW, floorH, consLiftY, maxFastH, fastLen, fastDepth,
            sellW, sellD, allowDropOne);

        // Avalia ambos os arranjos genéricos (1 andar vs 2 andares) e escolhe o de maior vazão efetiva.
        var single = EvaluateSingleFloorOption(common);
        var two = EvaluateTwoFloorOption(common);

        LinearFanoutGeometry? best = null;
        double bestRate = 0.0;
        foreach (var cand in new[] { single, two })
        {
            if (cand is null) continue;
            double rate = System.Math.Min(cand.MaxExtractors * extUnitRate, cand.MaxConsumers * consRawRate);
            if (rate > bestRate + Eps || (System.Math.Abs(rate - bestRate) <= Eps && cand.TwoFloors == false))
            {
                bestRate = rate;
                best = cand;
            }
        }
        return best;
    }

    private sealed record AnalysisContext(
        FactoryCatalog Catalog,
        BuildSpace Space,
        FactoryLayout TempLayout,
        MachineDef ExtDef,
        TransportPieceDef FlatBelt,
        TransportPieceDef ShortBelt,
        TransportPieceDef? LongBelt,
        TransportPieceDef? StackPacer,
        TransportPieceDef TapPiece,
        IReadOnlyList<string> ExtractorRecipeIds,
        IReadOnlyList<LinearStageInfo> FastStages,
        LinearStageInfo ConsumerStage,
        bool UsesPreStacking,
        int StackSize,
        double LooseBeltRate,
        double UpstreamRate,
        double ExtUnitRate,
        double ConsRawRate,
        string RawItemId,
        string ConsInItemId,
        string SoldItemId,
        int RotEast,
        int RotWest,
        int InZOffsetEast,
        int InZOffsetWest,
        int CLen,
        int CDepth,
        int CH,
        int TapLen,
        int BeltW,
        int FloorH,
        int ConsLiftY,
        int MaxFastH,
        int FastLen,
        int FastDepth,
        int SellW,
        int SellD,
        bool AllowDropOne);

    private static int ComputeFloor0Columns(AnalysisContext ctx, int width)
    {
        int dropGap = ctx.ConsLiftY > 0 ? 1 : ctx.SellW;
        int col3End = ctx.BeltW + ctx.TapLen + ctx.CLen + dropGap + ctx.CLen + ctx.TapLen + ctx.BeltW + ctx.TapLen + ctx.CLen + 1;
        if (width >= col3End && ctx.SellW <= 3) return 3;

        int col2End = ctx.BeltW + ctx.TapLen + ctx.CLen + dropGap + ctx.CLen + ctx.TapLen + ctx.BeltW;
        if (width >= col2End) return 2;

        int col1End = ctx.BeltW + ctx.TapLen + ctx.CLen + (ctx.ConsLiftY > 0 ? 1 : ctx.SellW);
        if (width >= col1End) return 1;

        return 0;
    }

    private static LinearFanoutGeometry? EvaluateSingleFloorOption(AnalysisContext ctx)
    {
        var bounds = ctx.Space.OverallBounds;
        int cols = ComputeFloor0Columns(ctx, bounds.Size.X);
        if (cols < 1) return null;

        int minDeck1Y = bounds.Min.Y + System.Math.Max(ctx.FloorH, ctx.MaxFastH);
        int deckCount = (bounds.MaxExclusive.Y - minDeck1Y) / ctx.ExtDef.Size.Y;
        if (deckCount < 1) return null;
        int deck1Y = bounds.MaxExclusive.Y - deckCount * ctx.ExtDef.Size.Y;

        // Em 1 andar, P1..Pk ocupam a faixa Norte (Z = 0..fastDepth-1) e o banco ocupa Z = fastDepth..D-beltW-1.
        if (ctx.BeltW + ctx.FastLen > bounds.Size.X) return null;
        if (cols >= 2)
        {
            int trunk1X = ctx.BeltW + ctx.TapLen + ctx.CLen + (ctx.ConsLiftY > 0 ? 1 : ctx.SellW) + ctx.CLen + ctx.TapLen;
            if (ctx.BeltW + ctx.FastLen > trunk1X) return null;
        }

        int bankDepth = bounds.Size.Z - ctx.FastDepth - ctx.BeltW;
        int rows = bankDepth / ctx.CDepth;
        if (rows < 1) return null;

        // Col 0..2 recebem linhas inteiras + 1 consumidora de cauda no topo (Z=0..cDepth-1).
        int floor0Consumers = cols * rows + (cols >= 3 && ctx.FastDepth >= ctx.BeltW ? 1 : 0);
        if (cols == 1)
            floor0Consumers = rows;
        else if (cols == 2 && rows >= 2)
            floor0Consumers = rows + (rows - 1) + 1;

        int? perimY = LinearDeckChainPlacer.GetPerimeterHeight(bounds, deck1Y, deckCount, ctx.AllowDropOne);
        var canopy = ExtractorDeckPacker.Pack(ctx.Space, ctx.ExtDef, ctx.FlatBelt, deck1Y, deckCount, ctx.AllowDropOne, perimY);
        if (canopy.TotalCapacity < 1) return null;

        int regCap = canopy.Groups.Where(g => !g.IsStaggeredPerimeter).Sum(g => g.Slots.Count);
        return new LinearFanoutGeometry(
            ctx.ExtractorRecipeIds, ctx.ExtDef.Id, ctx.FastStages, ctx.ConsumerStage,
            canopy.TotalCapacity, regCap, floor0Consumers, TwoFloors: false,
            ctx.UsesPreStacking, ctx.StackSize, ctx.LooseBeltRate, ctx.UpstreamRate,
            ctx.ExtUnitRate, ctx.ConsRawRate, ctx.RawItemId, ctx.ConsInItemId, ctx.SoldItemId,
            ctx.RotEast, ctx.RotWest, ctx.InZOffsetEast, ctx.InZOffsetWest, ctx.ConsLiftY,
            cols, floor0Consumers, Floor1Consumers: 0, Deck1WestExtractorRows: 0,
            ctx.FlatBelt, ctx.ShortBelt, ctx.LongBelt, ctx.StackPacer, ctx.TapPiece);
    }

    private static LinearFanoutGeometry? EvaluateTwoFloorOption(AnalysisContext ctx)
    {
        var bounds = ctx.Space.OverallBounds;
        int extH = ctx.ExtDef.Size.Y;
        int deck1Y = bounds.Min.Y + ctx.FloorH;
        int deck2Y = deck1Y + extH;
        if (deck2Y + extH > bounds.MaxExclusive.Y) return null;
        if (ctx.MaxFastH > extH || ctx.FloorH > extH) return null;

        int cols = ComputeFloor0Columns(ctx, bounds.Size.X);
        if (cols < 3) return null;

        // Deck 1 Oeste: 1 baía dupla de extratoras (extDepthX + beltW + extDepthX).
        if (!TryFindExtractorHorizontalOrientation(ctx.ExtDef, out _, out int extDepthX, out int extPitchZ))
            return null;
        int westW = 2 * extDepthX + ctx.BeltW;
        int eastW = bounds.Size.X - westW;
        int eastNeededX = System.Math.Max(ctx.BeltW + ctx.FastLen,
            ctx.BeltW + ctx.TapLen + ctx.CLen + (ctx.ConsLiftY > 0 ? 1 : ctx.SellW));
        if (eastW < eastNeededX) return null;

        // Deixa espaço para o empilhador e a saída da baía dupla no Deck 1 Oeste.
        int stackLen = ctx.StackPacer is not null
            ? LinearDeckChainPlacer.SpanAlong(ctx.StackPacer.SweptLocalCells, axisX: true)
            : 0;
        int reserveZ = ctx.UsesPreStacking ? stackLen + 1 : 0;
        int westRows = (bounds.Size.Z - reserveZ) / extPitchZ;
        if (westRows < 1) return null;

        // Térreo (3 colunas com U-turn no Sul e no Norte):
        // col 0 deixa 1 célula de folga após a curva Norte se a entrada do consumidor começar em zOffset=0.
        int usableZ = bounds.Size.Z - 2 * ctx.BeltW;
        int col0ExtraLead = ctx.InZOffsetEast == 0 ? 1 : 0;
        int rows0 = (bounds.Size.Z - 2 * ctx.BeltW - col0ExtraLead) / ctx.CDepth;
        int rows2 = usableZ / ctx.CDepth;
        int rows1 = System.Math.Max(0, (usableZ - ctx.CDepth) / ctx.CDepth);
        int floor0Consumers = rows0 + rows1 + rows2 + 1;
        if (floor0Consumers < 4) return null;

        // Deck 1 Leste: processadores em Z=0..fastDepth-1 + coluna de consumidoras até Z=D-beltW-1.
        int upperBankDepth = bounds.Size.Z - ctx.FastDepth - ctx.BeltW;
        int upperRows = upperBankDepth / ctx.CDepth;
        if (upperRows < 1) return null;

        // Bloqueia apenas a altura realmente ocupada no Deck 1 (Oeste=extH, Leste=max(floorH, maxFastH)),
        // liberando o espaço acima do Deck 1 Leste para a faixa perimetral escalonada do Deck 2.
        int eastOccupiedH = System.Math.Max(ctx.FloorH, ctx.MaxFastH);
        var blocked = new HashSet<GridCoord3D>();
        LinearDeckChainPlacer.AddBoxCells(blocked, new BoundingBox3D(
            new GridCoord3D(bounds.Min.X, deck1Y, bounds.Min.Z),
            new GridCoord3D(westW, extH, bounds.Size.Z)));
        LinearDeckChainPlacer.AddBoxCells(blocked, new BoundingBox3D(
            new GridCoord3D(bounds.Min.X + westW, deck1Y, bounds.Min.Z),
            new GridCoord3D(eastW, eastOccupiedH, bounds.Size.Z)));

        int? deck2PerimY = LinearDeckChainPlacer.GetPerimeterHeight(bounds, deck2Y, deckCount: 1, ctx.AllowDropOne);
        var deck2Canopy = ExtractorDeckPacker.Pack(
            ctx.Space, ctx.ExtDef, ctx.FlatBelt, deck2Y, deckCount: 1,
            ctx.AllowDropOne, perimeterDeck1Y: deck2PerimY, blockedCells: blocked);
        if (deck2Canopy.TotalCapacity < 1) return null;

        int deck2Reg = deck2Canopy.Groups.Where(g => !g.IsStaggeredPerimeter).Sum(g => g.Slots.Count);
        int maxExt = deck2Canopy.TotalCapacity + westRows * 2;
        int regExt = deck2Reg + westRows * 2;
        int maxCons = floor0Consumers + upperRows;
        return new LinearFanoutGeometry(
            ctx.ExtractorRecipeIds, ctx.ExtDef.Id, ctx.FastStages, ctx.ConsumerStage,
            maxExt, regExt, maxCons, TwoFloors: true,
            ctx.UsesPreStacking, ctx.StackSize, ctx.LooseBeltRate, ctx.UpstreamRate,
            ctx.ExtUnitRate, ctx.ConsRawRate, ctx.RawItemId, ctx.ConsInItemId, ctx.SoldItemId,
            ctx.RotEast, ctx.RotWest, ctx.InZOffsetEast, ctx.InZOffsetWest, ctx.ConsLiftY,
            cols, floor0Consumers, upperRows, westRows,
            ctx.FlatBelt, ctx.ShortBelt, ctx.LongBelt, ctx.StackPacer, ctx.TapPiece);
    }

    /// <summary>
    /// Constrói e roteia o layout completo do tronco linear com retiradas laterais para a
    /// contagem desejada de extratoras e consumidoras, garantindo ausência de sobreposição.
    /// </summary>
    public static LayeredChainBuildResult? TryBuild(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IRoutingSolver router,
        int targetExtractorCount,
        int targetConsumerCount,
        LinearFanoutGeometry geom)
    {
        if (targetExtractorCount < 1 || targetConsumerCount < 1)
            return null;

        var autoSell = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .OrderBy(a => a.PurchasePrice)
            .FirstOrDefault();
        if (autoSell is null) return null;

        // Nunca fornece mais matéria-prima do que o banco de consumidoras consegue absorver,
        // evitando fila crescente na simulação temporal após a consumidora de cauda.
        int maxFeedExtractors = (int)System.Math.Floor(
            targetConsumerCount * geom.ConsumerRawRatePerSecond / geom.ExtractorUnitRatePerSecond + 1e-6);
        int effectiveExtCount = System.Math.Min(targetExtractorCount, maxFeedExtractors);
        if (effectiveExtCount < 1) return null;

        var baseSpace = buildSpace.WithoutAutoPlacedAnchors();
        var layout = new FactoryLayout(baseSpace, ruleset, placementOptions.Physics);
        var anchors = new List<FixedAnchor>(baseSpace.FixedAnchors);
        var instancesByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
        var blocked = new HashSet<GridCoord3D>();

        var bounds = baseSpace.OverallBounds;
        var extDef = catalog.Machines[geom.ExtractorMachineId];
        var extRecipeId = geom.ExtractorRecipeIds[0];
        var consDef = geom.ConsumerStage.MachineDef;
        var consRecipeId = geom.ConsumerStage.Recipe.Id;
        var consInItem = catalog.Items[geom.ConsumerInputItemId];
        var soldItem = catalog.Items[geom.SoldItemId];
        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();

        int beltW = LinearDeckChainPlacer.SpanAlong(geom.FlatBelt.SweptLocalCells, axisX: false);
        int tapLen = LinearDeckChainPlacer.SpanAlong(geom.TapPiece.SweptLocalCells, axisX: true);
        int cLen = GridTransform.RotateSizeY(consDef.Size, geom.ConsRotEast).X;
        int cDepth = GridTransform.RotateSizeY(consDef.Size, geom.ConsRotEast).Z;
        int cH = consDef.Size.Y;
        int floorH = System.Math.Max(cH + geom.ConsLiftY, SpanY(geom.TapPiece.SweptLocalCells));
        int sellW = autoSell.UnrotatedSize.X;
        int sellD = autoSell.UnrotatedSize.Z;
        int dropGap = geom.ConsLiftY > 0 ? 1 : sellW;
        int fastDepth = geom.FastStages.Max(s => s.MachineDef.Size.Z);

        // 1. Constrói piso(s) de consumidoras, processadores rápidos, zonas de venda e tronco.
        MachineInstance headProcessor;
        var consumers = new List<MachineInstance>();
        var sellRoutes = new List<TransportRoute>();
        TransportRoute trunkRoute;
        MachineInstance tailConsumer;
        var groupMachines = new List<(ExtractorBayGroup Group, List<MachineInstance> Machines)>();
        var allExtractors = new List<MachineInstance>();

        if (geom.TwoFloors)
        {
            if (!BuildTwoFloorCore(
                    catalog, layout, baseSpace, anchors, instancesByRecipe, blocked, autoSell, geom,
                    bounds, extDef, extRecipeId, consDef, consRecipeId, consInItem, soldItem,
                    beltW, tapLen, cLen, cDepth, floorH, sellW, sellD, dropGap, fastDepth,
                    targetConsumerCount, effectiveExtCount,
                    out headProcessor, out consumers, out tailConsumer, out sellRoutes, out trunkRoute,
                    out groupMachines, out allExtractors))
            {
                return null;
            }
        }
        else
        {
            if (!BuildSingleFloorCore(
                    catalog, layout, baseSpace, anchors, instancesByRecipe, blocked, autoSell, geom,
                    bounds, extDef, extRecipeId, consDef, consRecipeId, consInItem, soldItem,
                    beltW, tapLen, cLen, cDepth, floorH, sellW, sellD, dropGap, fastDepth,
                    targetConsumerCount, effectiveExtCount,
                    out headProcessor, out consumers, out tailConsumer, out sellRoutes, out trunkRoute,
                    out groupMachines, out allExtractors))
            {
                return null;
            }
        }

        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));
        instancesByRecipe[consRecipeId] = consumers;
        instancesByRecipe[extRecipeId] = allExtractors;

        // 2. Comita tronco e saídas de venda antes de chamar SidePickupPlanner.Connect.
        layout.SetRoute(trunkRoute);
        foreach (var sr in sellRoutes)
            layout.SetRoute(sr);

        int connectedPickups = SidePickupPlanner.Connect(layout, catalog, pieces, shareOutputs: false);
        int expectedPickups = consumers.Count - 1;
        if (connectedPickups < expectedPickups)
        {
            OptimizationRunContext.Log($"FANOUT_FAIL sidepickups={connectedPickups}/{expectedPickups} twoFloors={geom.TwoFloors}");
            return null;
        }

        // 3. Roteia os coletores das extratoras (sempre pré-empilhados quando o catálogo suporta).
        bool useStacking = geom.UsesPreStacking && geom.StackPacer is not null;

        bool extRouted = useStacking
            ? LinearDeckChainPlacer.RoutePreStackedBays(
                layout, catalog, pieces, geom.FlatBelt, geom.ShortBelt, geom.LongBelt, geom.StackPacer!,
                groupMachines, [headProcessor],
                geom.RawItemId, geom.LooseBeltRatePerSecond, geom.ExtractorUnitRatePerSecond,
                router, routingOptions)
            : LinearDeckChainPlacer.RouteUnstackedPartitions(
                layout, catalog, pieces, geom.FlatBelt, geom.ShortBelt, geom.LongBelt,
                groupMachines, [headProcessor],
                geom.RawItemId, geom.UpstreamRatePerSecond, geom.ExtractorUnitRatePerSecond,
                router, routingOptions);

        if (!extRouted)
        {
            OptimizationRunContext.Log($"FANOUT_FAIL extRouting stack={useStacking} twoFloors={geom.TwoFloors} ext={allExtractors.Count}");
            return null;
        }

        var effectivePlan = RebuildPlan(catalog, instancesByRecipe, geom, allExtractors.Count);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        return new LayeredChainBuildResult(layout, effectivePlan, readOnlyMap);
    }

    private static bool BuildSingleFloorCore(
        FactoryCatalog catalog,
        FactoryLayout layout,
        BuildSpace baseSpace,
        List<FixedAnchor> anchors,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        HashSet<GridCoord3D> blocked,
        FixedAnchor sellTemplate,
        LinearFanoutGeometry geom,
        BoundingBox3D bounds,
        MachineDef extDef,
        string extRecipeId,
        MachineDef consDef,
        string consRecipeId,
        ItemDef consInItem,
        ItemDef soldItem,
        int beltW,
        int tapLen,
        int cLen,
        int cDepth,
        int floorH,
        int sellW,
        int sellD,
        int dropGap,
        int fastDepth,
        int targetConsumers,
        int effectiveExtCount,
        out MachineInstance headProcessor,
        out List<MachineInstance> consumers,
        out MachineInstance tailConsumer,
        out List<TransportRoute> sellRoutes,
        out TransportRoute trunkRoute,
        out List<(ExtractorBayGroup Group, List<MachineInstance> Machines)> groupMachines,
        out List<MachineInstance> allExtractors)
    {
        headProcessor = null!;
        consumers = [];
        tailConsumer = null!;
        sellRoutes = [];
        trunkRoute = null!;
        groupMachines = [];
        allExtractors = [];

        int ox = bounds.Min.X;
        int oy = bounds.Min.Y;
        int oz = bounds.Min.Z;
        int cols = geom.Floor0Columns;
        int trunkY = oy;
        int consY = oy + geom.ConsLiftY;

        int trunk0X = ox;
        int col0X = trunk0X + beltW + tapLen;
        int drop0X = col0X + cLen;
        int col1X = drop0X + dropGap;
        int trunk1X = col1X + cLen + tapLen;
        int col2X = trunk1X + beltW + tapLen;
        int drop2X = col2X + cLen;

        // 1. Posiciona P_k <- ... <- P_1 na faixa Norte (Z=oz..oz+fastDepth-1), saindo para Oeste no tronco 0.
        if (!PlaceFastStageChainWest(
                catalog, layout, baseSpace, instancesByRecipe, blocked, geom.FastStages,
                startX: trunk0X + beltW, y: trunkY, z: oz, suffix: "f0",
                out var pkMachine, out headProcessor, out var pkOutPort))
            return false;

        int rows = (bounds.Size.Z - fastDepth - beltW) / cDepth;
        if (rows < 1) return false;

        // 2. Zonas de venda contínuas para cada faixa de saída.
        // Quando há 2 colunas com elevação, a cauda fica em Y=oy em col1X; recua a SellZone para não colidir.
        int drop0SellX = cols == 2 && geom.ConsLiftY > 0
            ? System.Math.Max(ox, drop0X - sellW + 1)
            : ResolveSellStripX(drop0X, sellW, ox, bounds.MaxExclusive.X, geom.ConsLiftY > 0);
        if (!PlaceContiguousSellStrip(baseSpace, anchors, blocked, sellTemplate,
                x: drop0SellX,
                y: oy, zStart: oz + fastDepth, zEndExcl: bounds.MaxExclusive.Z - beltW, sellD))
            return false;

        if (cols >= 3)
        {
            if (!PlaceContiguousSellStrip(baseSpace, anchors, blocked, sellTemplate,
                    x: ResolveSellStripX(drop2X, sellW, ox, bounds.MaxExclusive.X, geom.ConsLiftY > 0),
                    y: oy, zStart: oz, zEndExcl: bounds.MaxExclusive.Z - beltW, sellD))
                return false;
        }

        // 3. Posiciona consumidoras respeitando targetConsumers e reservando 1 slot de cauda.
        int bankStartZ = oz + fastDepth;
        int tailZ = oz;
        int southHighwayZ = bankStartZ + rows * cDepth;
        int placedCons = 0;

        if (cols >= 3)
        {
            var tailPos = new GridCoord3D(col2X, trunkY, tailZ);
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef, tailPos, geom.ConsRotEast,
                    consRecipeId, ref placedCons, consumers, out tailConsumer))
                return false;
            AddBoxSafe(blocked, tailConsumer.Bounds);
        }
        else if (cols == 2)
        {
            var tailPos = new GridCoord3D(col1X, trunkY, bankStartZ);
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef, tailPos, geom.ConsRotWest,
                    consRecipeId, ref placedCons, consumers, out tailConsumer))
                return false;
            AddBoxSafe(blocked, tailConsumer.Bounds);
        }
        else
        {
            var tailPos = new GridCoord3D(col0X, trunkY, bankStartZ + (rows - 1) * cDepth);
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef, tailPos, geom.ConsRotEast,
                    consRecipeId, ref placedCons, consumers, out tailConsumer))
                return false;
            AddBoxSafe(blocked, tailConsumer.Bounds);
        }

        // Col 0 (rotEast)
        for (int r = 0; r < rows && placedCons < targetConsumers; r++)
        {
            if (cols == 1 && r == rows - 1) break;
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                    new GridCoord3D(col0X, consY, bankStartZ + r * cDepth), geom.ConsRotEast,
                    consRecipeId, ref placedCons, consumers, out var c))
                return false;
            AddBoxSafe(blocked, c.Bounds);
        }

        // Col 1 (rotWest)
        if (cols >= 2)
        {
            for (int r = rows - 1; r >= 0 && placedCons < targetConsumers; r--)
            {
                if (cols == 2 && r == 0) break;
                if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                        new GridCoord3D(col1X, consY, bankStartZ + r * cDepth), geom.ConsRotWest,
                        consRecipeId, ref placedCons, consumers, out var c))
                    return false;
                AddBoxSafe(blocked, c.Bounds);
            }
        }

        // Col 2 (rotEast)
        if (cols >= 3)
        {
            for (int r = rows - 1; r >= 0 && placedCons < targetConsumers; r--)
            {
                if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                        new GridCoord3D(col2X, consY, bankStartZ + r * cDepth), geom.ConsRotEast,
                        consRecipeId, ref placedCons, consumers, out var c))
                    return false;
                AddBoxSafe(blocked, c.Bounds);
            }
        }

        // 4. Constrói as rotas de venda das consumidoras para as SellZones.
        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));
        if (!BuildConsumerSellRoutes(layout, consumers, soldItem, geom, out sellRoutes))
            return false;

        // 5. Constrói o tronco contínuo determinístico com continuação reta em todas as retiradas.
        var trunkBuilder = new TrunkPathBuilder(layout, geom.ShortBelt, consInItem, geom.UsesPreStacking ? geom.StackSize : 1,
            pkOutPort);

        int pkExitZ = pkOutPort.WorldCell.Z;
        if (cols >= 3)
        {
            // Desce Sul pelo tronco 0 até a pista Sul, vira Leste parando antes do tronco 1, sobe Norte e vira Leste na cauda.
            if (!trunkBuilder.AddStraightRun(trunk0X, trunkY, pkExitZ, southHighwayZ - 1, axisX: false, Direction3D.South, beltW) ||
                !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, trunk1X - 1, trunkY, southHighwayZ, Direction3D.East, beltW) ||
                !trunkBuilder.AddStraightRun(trunk1X, trunkY, trunkBuilder.LastExit.ExternalNeighborCell.Z, tailZ + geom.ConsInZOffsetEast + beltW, axisX: false, Direction3D.North, beltW) ||
                !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, col2X - 1, trunkY, tailZ + geom.ConsInZOffsetEast, Direction3D.East, beltW))
                return false;
        }
        else if (cols == 2)
        {
            if (!trunkBuilder.AddStraightRun(trunk0X, trunkY, pkExitZ, southHighwayZ - 1, axisX: false, Direction3D.South, beltW) ||
                !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, trunk1X - 1, trunkY, southHighwayZ, Direction3D.East, beltW) ||
                !trunkBuilder.AddStraightRun(trunk1X, trunkY, trunkBuilder.LastExit.ExternalNeighborCell.Z, bankStartZ + geom.ConsInZOffsetWest + beltW, axisX: false, Direction3D.North, beltW) ||
                !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, col1X + cLen, trunkY, bankStartZ + geom.ConsInZOffsetWest, Direction3D.West, beltW))
                return false;
        }
        else
        {
            if (!trunkBuilder.AddStraightRun(trunk0X, trunkY, pkExitZ, bankStartZ + (rows - 1) * cDepth + geom.ConsInZOffsetEast - 1, axisX: false, Direction3D.South, beltW) ||
                !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, col0X - 1, trunkY, bankStartZ + (rows - 1) * cDepth + geom.ConsInZOffsetEast, Direction3D.East, beltW))
                return false;
        }

        var tailTargetPort = FindMatchedTailInputPort(tailConsumer, consInItem, trunkBuilder.LastExit);
        if (tailTargetPort.Definition is null) return false;

        double consInRate = geom.ConsumerStage.CyclesPerSec * geom.ConsumerStage.Recipe.Inputs[geom.ConsumerInputItemId];
        trunkRoute = trunkBuilder.Build("fanout-trunk-0", consInRate * consumers.Count, tailTargetPort);

        // 6. Empacota as extratoras nos decks superiores (alinhados ao teto para liberar altura quando deckCount==1).
        int minDeck1Y = oy + System.Math.Max(floorH, geom.FastStages.Max(s => s.MachineDef.Size.Y));
        int deckCount = (bounds.MaxExclusive.Y - minDeck1Y) / extDef.Size.Y;
        if (deckCount < 1) return false;
        int deck1Y = bounds.MaxExclusive.Y - deckCount * extDef.Size.Y;
        bool allowDropOne = LinearDeckChainPlacer.CanExtractorDropOne(layout, extDef);
        int? perimY = LinearDeckChainPlacer.GetPerimeterHeight(bounds, deck1Y, deckCount, allowDropOne);
        var canopy = ExtractorDeckPacker.Pack(layout.Space, extDef, geom.FlatBelt, deck1Y, deckCount, allowDropOne, perimY, blocked);
        if (canopy.TotalCapacity < effectiveExtCount) return false;

        var orderedCanopy = canopy.Groups
            .OrderBy(g => g.IsStaggeredPerimeter ? 1 : 0)
            .ThenBy(g => g.DeckIndex)
            .ThenBy(g => g.RegionIndex)
            .ToArray();
        int stackAlign = geom.UsesPreStacking && geom.StackPacer is not null ? geom.StackSize : 1;
        var targets = AllocateBalancedGroupTargets(orderedCanopy.Select(g => g.Slots.Count).ToArray(), effectiveExtCount, stackAlign);
        int extCounter = 0;
        for (int gi = 0; gi < orderedCanopy.Length; gi++)
        {
            if (targets[gi] <= 0) continue;
            var group = orderedCanopy[gi];
            var inGroup = new List<MachineInstance>();
            foreach (var slot in group.Slots.Take(targets[gi]))
            {
                extCounter++;
                var inst = new MachineInstance($"{extRecipeId}#{extCounter}", extDef, slot.Origin, slot.Rotation, extRecipeId);
                if (!LinearDeckChainPlacer.IsValidPlaceable(inst, layout)) return false;
                layout.AddPlaceable(inst);
                inGroup.Add(inst);
                allExtractors.Add(inst);
            }
            groupMachines.Add((group, inGroup));
        }

        return true;
    }

    private static bool BuildTwoFloorCore(
        FactoryCatalog catalog,
        FactoryLayout layout,
        BuildSpace baseSpace,
        List<FixedAnchor> anchors,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        HashSet<GridCoord3D> blocked,
        FixedAnchor sellTemplate,
        LinearFanoutGeometry geom,
        BoundingBox3D bounds,
        MachineDef extDef,
        string extRecipeId,
        MachineDef consDef,
        string consRecipeId,
        ItemDef consInItem,
        ItemDef soldItem,
        int beltW,
        int tapLen,
        int cLen,
        int cDepth,
        int floorH,
        int sellW,
        int sellD,
        int dropGap,
        int fastDepth,
        int targetConsumers,
        int effectiveExtCount,
        out MachineInstance headProcessor,
        out List<MachineInstance> consumers,
        out MachineInstance tailConsumer,
        out List<TransportRoute> sellRoutes,
        out TransportRoute trunkRoute,
        out List<(ExtractorBayGroup Group, List<MachineInstance> Machines)> groupMachines,
        out List<MachineInstance> allExtractors)
    {
        headProcessor = null!;
        consumers = [];
        tailConsumer = null!;
        sellRoutes = [];
        trunkRoute = null!;
        groupMachines = [];
        allExtractors = [];

        int ox = bounds.Min.X;
        int oy = bounds.Min.Y;
        int oz = bounds.Min.Z;
        int extH = extDef.Size.Y;
        int deck1Y = oy + floorH;
        int deck2Y = deck1Y + extH;

        int f0TrunkY = oy;
        int f0ConsY = oy + geom.ConsLiftY;
        int f1TrunkY = deck1Y;
        int f1ConsY = deck1Y + geom.ConsLiftY;

        int trunk0X = ox;
        int col0X = trunk0X + beltW + tapLen;
        int drop0X = col0X + cLen;
        int col1X = drop0X + dropGap;
        int trunk1X = col1X + cLen + tapLen;
        int col2X = trunk1X + beltW + tapLen;
        int drop2X = col2X + cLen;

        if (!TryFindExtractorHorizontalOrientation(extDef, out int extRotEast, out int extDepthX, out int extPitchZ))
            return false;
        int extRotWest = (extRotEast + 2) % 4;
        int westW = 2 * extDepthX + beltW;
        int f1TrunkX = ox + westW;
        int f1ColX = f1TrunkX + beltW + tapLen;
        int f1DropX = f1ColX + cLen;
        int northHighwayZ = oz;
        int southDropZ = bounds.MaxExclusive.Z - beltW;

        // 1. Deck 1 Leste: processadores rápidos saindo para Oeste no tronco superior (f1TrunkX..f1TrunkX+beltW-1).
        if (!PlaceFastStageChainWest(
                catalog, layout, baseSpace, instancesByRecipe, blocked, geom.FastStages,
                startX: f1TrunkX + beltW, y: f1TrunkY, z: oz, suffix: "d1",
                out _, out headProcessor, out var pkOutPort))
            return false;

        // 2. Zonas de venda do térreo e do Deck 1 Leste.
        int f0BankStartZ = oz + beltW;
        int col0StartZ = f0BankStartZ + (geom.ConsInZOffsetEast == 0 ? 1 : 0);
        int f0Rows0 = (bounds.Size.Z - (col0StartZ - oz) - beltW) / cDepth;
        int f0Rows = (bounds.Size.Z - 2 * beltW) / cDepth;
        int f0Rows1 = System.Math.Max(0, (bounds.Size.Z - 2 * beltW - cDepth) / cDepth);
        int f0TailZ = f0BankStartZ + f0Rows * cDepth;
        int upperBankStartZ = oz + fastDepth;
        int upperRows = (bounds.Size.Z - fastDepth - beltW) / cDepth;

        if (!PlaceContiguousSellStrip(baseSpace, anchors, blocked, sellTemplate,
                x: ResolveSellStripX(drop0X, sellW, ox, bounds.MaxExclusive.X, geom.ConsLiftY > 0),
                y: oy, zStart: col0StartZ, zEndExcl: southDropZ, sellD))
            return false;
        if (!PlaceContiguousSellStrip(baseSpace, anchors, blocked, sellTemplate,
                x: ResolveSellStripX(drop2X, sellW, ox, bounds.MaxExclusive.X, geom.ConsLiftY > 0),
                y: oy, zStart: f0BankStartZ, zEndExcl: bounds.MaxExclusive.Z, sellD))
            return false;
        if (!PlaceContiguousSellStrip(baseSpace, anchors, blocked, sellTemplate,
                x: ResolveSellStripX(f1DropX, sellW, ox, bounds.MaxExclusive.X, geom.ConsLiftY > 0),
                y: f1TrunkY, zStart: upperBankStartZ, zEndExcl: southDropZ, sellD))
            return false;

        // 3. Posiciona cauda no térreo (col 2, linha final em Y=oy) e demais consumidoras nos 2 pisos.
        int placedCons = 0;
        if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                new GridCoord3D(col2X, f0TrunkY, f0TailZ), geom.ConsRotEast,
                consRecipeId, ref placedCons, consumers, out tailConsumer))
            return false;
        AddBoxSafe(blocked, tailConsumer.Bounds);

        // Deck 1 Leste (rotEast) — recebe primeiro ao longo do tronco descendente.
        for (int r = 0; r < upperRows && placedCons < targetConsumers; r++)
        {
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                    new GridCoord3D(f1ColX, f1ConsY, upperBankStartZ + r * cDepth), geom.ConsRotEast,
                    consRecipeId, ref placedCons, consumers, out var c))
                return false;
            AddBoxSafe(blocked, c.Bounds);
        }

        // Térreo col 0 (rotEast, sobe Norte)
        for (int r = f0Rows0 - 1; r >= 0 && placedCons < targetConsumers; r--)
        {
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                    new GridCoord3D(col0X, f0ConsY, col0StartZ + r * cDepth), geom.ConsRotEast,
                    consRecipeId, ref placedCons, consumers, out var c))
                return false;
            AddBoxSafe(blocked, c.Bounds);
        }

        // Térreo col 1 (rotWest, desce Sul)
        for (int r = 0; r < f0Rows1 && placedCons < targetConsumers; r++)
        {
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                    new GridCoord3D(col1X, f0ConsY, f0BankStartZ + r * cDepth), geom.ConsRotWest,
                    consRecipeId, ref placedCons, consumers, out var c))
                return false;
            AddBoxSafe(blocked, c.Bounds);
        }

        // Térreo col 2 (rotEast, desce Sul até a cauda)
        for (int r = 0; r < f0Rows && placedCons < targetConsumers; r++)
        {
            if (!TryPlaceConsumer(layout, baseSpace, anchors, consRecipeId, consDef,
                    new GridCoord3D(col2X, f0ConsY, f0BankStartZ + r * cDepth), geom.ConsRotEast,
                    consRecipeId, ref placedCons, consumers, out var c))
                return false;
            AddBoxSafe(blocked, c.Bounds);
        }

        // 4. Rotas de venda para todas as consumidoras.
        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));
        if (!BuildConsumerSellRoutes(layout, consumers, soldItem, geom, out sellRoutes))
            return false;

        // 5. Constrói o tronco único contínuo: Deck 1 Sul -> queda livre (1 coluna) -> Oeste -> Norte (col 0) -> Leste -> Sul (col 1/2) -> Cauda.
        var trunkBuilder = new TrunkPathBuilder(layout, geom.ShortBelt, consInItem, geom.UsesPreStacking ? geom.StackSize : 1,
            pkOutPort);

        int pkExitZ = pkOutPort.WorldCell.Z;
        if (!trunkBuilder.AddStraightRun(f1TrunkX, f1TrunkY, pkExitZ, southDropZ - 1, axisX: false, Direction3D.South, beltW) ||
            !trunkBuilder.AddVerticalDrop(f1TrunkY, f0TrunkY, Direction3D.South) ||
            !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, trunk0X + beltW, f0TrunkY, southDropZ, Direction3D.West, beltW) ||
            !trunkBuilder.AddStraightRun(trunk0X, f0TrunkY, trunkBuilder.LastExit.ExternalNeighborCell.Z, northHighwayZ + beltW, axisX: false, Direction3D.North, beltW) ||
            !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, trunk1X - 1, f0TrunkY, northHighwayZ, Direction3D.East, beltW) ||
            !trunkBuilder.AddStraightRun(trunk1X, f0TrunkY, trunkBuilder.LastExit.ExternalNeighborCell.Z, f0TailZ + geom.ConsInZOffsetEast - 1, axisX: false, Direction3D.South, beltW) ||
            !trunkBuilder.AddCornerAndRunX(trunkBuilder.LastExit.ExternalNeighborCell.X, col2X - 1, f0TrunkY, f0TailZ + geom.ConsInZOffsetEast, Direction3D.East, beltW))
            return false;

        var tailTargetPort = FindMatchedTailInputPort(tailConsumer, consInItem, trunkBuilder.LastExit);
        if (tailTargetPort.Definition is null) return false;

        double consInRate = geom.ConsumerStage.CyclesPerSec * geom.ConsumerStage.Recipe.Inputs[geom.ConsumerInputItemId];
        trunkRoute = trunkBuilder.Build("fanout-trunk-2f", consInRate * consumers.Count, tailTargetPort);

        // 6. Empacota as extratoras: Deck 2 completo primeiro (liberando perímetro escalonado acima do Deck 1 Leste)
        //    e, se necessário, baía dupla do Deck 1 Oeste.
        int eastOccupiedH = System.Math.Max(floorH, geom.FastStages.Max(s => s.MachineDef.Size.Y));
        var deck1Blocked = new HashSet<GridCoord3D>(blocked);
        LinearDeckChainPlacer.AddBoxCells(deck1Blocked, new BoundingBox3D(
            new GridCoord3D(ox, deck1Y, oz), new GridCoord3D(westW, extH, bounds.Size.Z)));
        LinearDeckChainPlacer.AddBoxCells(deck1Blocked, new BoundingBox3D(
            new GridCoord3D(ox + westW, deck1Y, oz), new GridCoord3D(bounds.Size.X - westW, eastOccupiedH, bounds.Size.Z)));
        bool allowDropOne = LinearDeckChainPlacer.CanExtractorDropOne(layout, extDef);
        int? deck2PerimY = LinearDeckChainPlacer.GetPerimeterHeight(bounds, deck2Y, deckCount: 1, allowDropOne);
        var deck2Canopy = ExtractorDeckPacker.Pack(
            layout.Space, extDef, geom.FlatBelt, deck2Y, deckCount: 1,
            allowDropOne, perimeterDeck1Y: deck2PerimY, blockedCells: deck1Blocked);

        var orderedDeck2 = deck2Canopy.Groups
            .OrderBy(g => g.IsStaggeredPerimeter ? 1 : 0)
            .ThenBy(g => g.DeckIndex)
            .ThenBy(g => g.RegionIndex)
            .ToArray();
        int westRows = geom.Deck1WestExtractorRows;
        int westCap = westRows * 2;
        if (deck2Canopy.TotalCapacity + westCap < effectiveExtCount) return false;

        // Distribui de forma unificada entre Deck 2 e baía dupla do Deck 1 Oeste,
        // minimizando empilhadores com resto não-múltiplo de stackSize.
        var allCaps = orderedDeck2.Select(g => g.Slots.Count).Append(westCap).ToArray();
        int stackAlign = geom.UsesPreStacking && geom.StackPacer is not null ? geom.StackSize : 1;
        var targets = AllocateBalancedGroupTargets(allCaps, effectiveExtCount, stackAlign);

        int extCounter = 0;
        for (int gi = 0; gi < orderedDeck2.Length; gi++)
        {
            if (targets[gi] <= 0) continue;
            var group = orderedDeck2[gi];
            var inGroup = new List<MachineInstance>();
            foreach (var slot in group.Slots.Take(targets[gi]))
            {
                extCounter++;
                var inst = new MachineInstance($"{extRecipeId}#{extCounter}", extDef, slot.Origin, slot.Rotation, extRecipeId);
                if (!LinearDeckChainPlacer.IsValidPlaceable(inst, layout)) return false;
                layout.AddPlaceable(inst);
                inGroup.Add(inst);
                allExtractors.Add(inst);
            }
            groupMachines.Add((group, inGroup));
        }

        int westTarget = targets[^1];
        if (westTarget > 0)
        {
            int usedWestRows = (westTarget + 1) / 2;
            var westSlots = new List<ExtractorSlot>();
            for (int r = 0; r < usedWestRows && westSlots.Count < westTarget; r++)
            {
                int z = oz + r * extPitchZ;
                westSlots.Add(new ExtractorSlot(new GridCoord3D(ox, deck1Y, z), Rotation: extRotEast, DeckIndex: 0));
                if (westSlots.Count < westTarget)
                    westSlots.Add(new ExtractorSlot(new GridCoord3D(ox + extDepthX + beltW, deck1Y, z), Rotation: extRotWest, DeckIndex: 0));
            }

            var westMachines = new List<MachineInstance>();
            foreach (var slot in westSlots)
            {
                extCounter++;
                var inst = new MachineInstance($"{extRecipeId}#{extCounter}", extDef, slot.Origin, slot.Rotation, extRecipeId);
                if (!LinearDeckChainPlacer.IsValidPlaceable(inst, layout)) return false;
                layout.AddPlaceable(inst);
                westMachines.Add(inst);
                allExtractors.Add(inst);
            }
            var westGroup = new ExtractorBayGroup(
                RegionIndex: 0, DeckIndex: 0, IsStaggeredPerimeter: false,
                BeltAxisAlongX: false, BeltFixedCoord: ox + extDepthX,
                BeltRangeMin: oz, BeltRangeMax: oz + usedWestRows * extPitchZ - 1,
                BeltY: deck1Y, BeltFlowHeading: Direction3D.South, BeltWidth: beltW,
                Slots: westSlots);
            groupMachines.Add((westGroup, westMachines));
        }

        return true;
    }

    private static bool PlaceFastStageChainWest(
        FactoryCatalog catalog,
        FactoryLayout layout,
        BuildSpace baseSpace,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        HashSet<GridCoord3D> blocked,
        IReadOnlyList<LinearStageInfo> fastStages,
        int startX,
        int y,
        int z,
        string suffix,
        out MachineInstance tailProcessor,
        out MachineInstance headProcessor,
        out WorldPort tailOutPort)
    {
        tailProcessor = null!;
        headProcessor = null!;
        tailOutPort = default;
        var bounds = baseSpace.OverallBounds;
        int curX = startX;
        MachineInstance? prev = null;
        var directLinks = new List<TransportRoute>();

        for (int si = fastStages.Count - 1; si >= 0; si--)
        {
            var st = fastStages[si];
            var outItem = catalog.Items[st.OutputItemId];
            string? reqOut = st.Recipe.GetOutputPort(outItem.Id, outItem.Tags);
            const int rot = 2;
            var mSize = GridTransform.RotateSizeY(st.MachineDef.Size, rot);

            MachineInstance? chosen = null;
            WorldPort srcOut = default, dstIn = default;
            foreach (int dz in new[] { 0, 1, 2, -1, -2 })
            {
                int mz = z + dz;
                if (mz < bounds.Min.Z || mz + mSize.Z > bounds.MaxExclusive.Z) continue;
                var cand = new MachineInstance($"{st.Alloc.RecipeId}#{suffix}-{si + 1}", st.MachineDef,
                    new GridCoord3D(curX, y, mz), rot, st.Alloc.RecipeId);
                if (!LinearDeckChainPlacer.IsValidPlaceable(cand, layout)) continue;

                var ports = cand.GetExternalPorts();
                var ordered = reqOut is null && st.MachineDef.OutputPriority.Count > 0
                    ? TransportTopology.OrderMachineOutputs(layout, cand, ports)
                    : ports;
                var outs = ordered
                    .Where(p => p.WorldFace == Direction3D.West &&
                                (reqOut is null || p.Definition.Id == reqOut) &&
                                p.Definition.AllowsItem(PortDirection.Output, outItem.ChannelId, outItem.Id, outItem.Tags))
                    .ToArray();
                if (outs.Length == 0) continue;

                if (prev is null)
                {
                    chosen = cand;
                    srcOut = outs[0];
                    break;
                }

                var ins = prev.GetExternalPorts()
                    .Where(p => p.Definition.AllowsItem(PortDirection.Input, outItem.ChannelId, outItem.Id, outItem.Tags))
                    .ToArray();
                var match = outs.SelectMany(o => ins.Where(i => o.IsDirectlyConnectedTo(i)).Select(i => (o, i))).FirstOrDefault();
                if (match.o.Definition is not null)
                {
                    chosen = cand;
                    srcOut = match.o;
                    dstIn = match.i;
                    break;
                }
            }

            if (chosen is null) return false;
            layout.AddPlaceable(chosen);
            LinearDeckChainPlacer.AddBoxCells(blocked, chosen.Bounds);
            if (!instancesByRecipe.TryGetValue(st.Alloc.RecipeId, out var list))
                instancesByRecipe[st.Alloc.RecipeId] = list = [];
            list.Add(chosen);

            if (prev is null)
            {
                tailProcessor = chosen;
                tailOutPort = srcOut;
            }
            else
            {
                directLinks.Add(new TransportRoute(
                    netId: $"direct-{chosen.InstanceId}-{st.OutputItemId}",
                    itemId: st.OutputItemId,
                    channel: outItem.Channel,
                    requiredRatePerSecond: st.CyclesPerSec * st.OutputPerCycle,
                    sourcePort: srcOut,
                    targetPort: dstIn,
                    cells: [],
                    totalCost: 0,
                    isDirectCoupling: true,
                    customChannelId: outItem.CustomChannelId));
            }

            prev = chosen;
            curX += mSize.X;
        }

        if (prev is null) return false;
        headProcessor = prev;
        foreach (var route in directLinks)
            layout.SetRoute(route);
        return true;
    }

    private static bool TryPlaceConsumer(
        FactoryLayout layout,
        BuildSpace baseSpace,
        List<FixedAnchor> anchors,
        string recipeId,
        MachineDef def,
        GridCoord3D origin,
        int rot,
        string idPrefix,
        ref int counter,
        List<MachineInstance> consumers,
        out MachineInstance placed)
    {
        placed = new MachineInstance($"{idPrefix}#{counter + 1}", def, origin, rot, recipeId);
        var box = placed.Bounds;
        if (!baseSpace.Contains(box) || anchors.Any(a => a.Bounds.Intersects(box)) ||
            layout.Placeables.Values.Any(p => p.Bounds.Intersects(box)))
            return false;
        layout.AddPlaceable(placed);
        consumers.Add(placed);
        counter++;
        return true;
    }

    private static int ResolveSellStripX(int dropX, int sellW, int minX, int maxExclX, bool canTuckUnderConsumer)
    {
        if (dropX + sellW <= maxExclX) return dropX;
        if (!canTuckUnderConsumer) return System.Math.Max(minX, maxExclX - sellW);
        return System.Math.Max(minX, System.Math.Min(dropX - 1, maxExclX - sellW));
    }

    private static bool PlaceContiguousSellStrip(
        BuildSpace baseSpace,
        List<FixedAnchor> anchors,
        HashSet<GridCoord3D> blocked,
        FixedAnchor sellTemplate,
        int x,
        int y,
        int zStart,
        int zEndExcl,
        int sellD)
    {
        for (int z = zStart; z < zEndExcl; z += sellD)
        {
            int actualZ = System.Math.Min(z, zEndExcl - sellD);
            if (actualZ < baseSpace.OverallBounds.Min.Z) return false;
            if (actualZ + sellD > zEndExcl) return false;
            var origin = new GridCoord3D(x, y, actualZ);
            string id = anchors.Count == 0 ? sellTemplate.InstanceId : $"{sellTemplate.InstanceId}#auto{anchors.Count + 1}";
            var sell = sellTemplate.WithIdentityAndPlacement(id, $"{sellTemplate.DisplayName} #{anchors.Count + 1}", origin, newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(sell.Bounds)) return false;
            if (anchors.Any(a => a.Bounds.Intersects(sell.Bounds)))
                continue;
            anchors.Add(sell);
            LinearDeckChainPlacer.AddBoxCells(blocked, sell.Bounds);
        }
        return true;
    }

    private static bool BuildConsumerSellRoutes(
        FactoryLayout layout,
        List<MachineInstance> consumers,
        ItemDef soldItem,
        LinearFanoutGeometry geom,
        out List<TransportRoute> sellRoutes)
    {
        sellRoutes = [];
        var sellPorts = layout.Space.FixedAnchors
            .Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts())
            .Where(p => p.Definition.AllowsItem(PortDirection.Input, soldItem.ChannelId, soldItem.Id, soldItem.Tags))
            .ToArray();

        foreach (var cons in consumers)
        {
            string? reqOut = geom.ConsumerStage.Recipe.GetOutputPort(soldItem.Id, soldItem.Tags);
            var outPorts = cons.GetExternalPorts()
                .Where(p => (reqOut is null || p.Definition.Id == reqOut) &&
                            p.Definition.AllowsItem(PortDirection.Output, soldItem.ChannelId, soldItem.Id, soldItem.Tags));
            var orderedOuts = reqOut is null && cons.Definition.OutputPriority.Count > 0
                ? TransportTopology.OrderMachineOutputs(layout, cons, outPorts)
                : outPorts;

            bool matched = false;
            foreach (var outPort in orderedOuts)
            {
                var ext = outPort.ExternalNeighborCell;
                var directSell = sellPorts.FirstOrDefault(sp => outPort.IsDirectlyConnectedTo(sp));
                if (directSell.Definition is not null)
                {
                    sellRoutes.Add(new TransportRoute(
                        netId: $"sell-{cons.InstanceId}",
                        itemId: soldItem.Id,
                        channel: soldItem.Channel,
                        requiredRatePerSecond: geom.ConsumerStage.CyclesPerSec * geom.ConsumerStage.OutputPerCycle,
                        sourcePort: outPort,
                        targetPort: directSell,
                        cells: [],
                        totalCost: 0,
                        isDirectCoupling: true,
                        customChannelId: soldItem.CustomChannelId));
                    matched = true;
                    break;
                }

                if (geom.ConsLiftY > 0)
                {
                    var dropTarget = sellPorts.FirstOrDefault(sp =>
                        sp.WorldFace == Direction3D.Up &&
                        sp.WorldCell.X == ext.X &&
                        sp.WorldCell.Z == ext.Z &&
                        sp.WorldCell.Y < outPort.WorldCell.Y &&
                        outPort.WorldCell.Y - sp.WorldCell.Y <= geom.ConsLiftY);
                    if (dropTarget.Definition is not null)
                    {
                        var cells = new List<TransportCell>();
                        for (int y = outPort.WorldCell.Y; y > dropTarget.WorldCell.Y; y--)
                        {
                            cells.Add(new TransportCell(
                                new GridCoord3D(ext.X, y, ext.Z),
                                y == outPort.WorldCell.Y ? outPort.WorldFace : Direction3D.Down,
                                Direction3D.Down,
                                soldItem.Channel,
                                TransportSegmentKind.FreefallDrop,
                                CustomChannelId: soldItem.CustomChannelId,
                                UnitsPerVolume: 1));
                        }
                        sellRoutes.Add(new TransportRoute(
                            netId: $"sell-{cons.InstanceId}",
                            itemId: soldItem.Id,
                            channel: soldItem.Channel,
                            requiredRatePerSecond: geom.ConsumerStage.CyclesPerSec * geom.ConsumerStage.OutputPerCycle,
                            sourcePort: outPort,
                            targetPort: dropTarget,
                            cells: cells,
                            totalCost: cells.Count,
                            customChannelId: soldItem.CustomChannelId));
                        matched = true;
                        break;
                    }
                }
            }

            if (!matched)
            {
                OptimizationRunContext.Log($"FANOUT_FAIL sell_route cons={cons.InstanceId} origin={cons.Origin}");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Construtor determinístico do tronco em esteira reta/curva de 90°/queda vertical,
    /// garantindo continuidade de direção e respeito às prioridades de saída de cada peça.
    /// </summary>
    private sealed class TrunkPathBuilder
    {
        private readonly FactoryLayout _layout;
        private readonly TransportPieceDef _belt;
        private readonly ItemDef _item;
        private readonly int _unitsPerVol;
        private readonly WorldPort _srcPort;
        private readonly List<TransportCell> _cells = [];
        private readonly HashSet<GridCoord3D> _used = [];
        private WorldPort _lastExit;
        private bool _hasPrev;

        public WorldPort LastExit => _lastExit;

        public TrunkPathBuilder(
            FactoryLayout layout, TransportPieceDef belt, ItemDef item, int unitsPerVol,
            WorldPort srcPort)
        {
            _layout = layout;
            _belt = belt;
            _item = item;
            _unitsPerVol = unitsPerVol;
            _srcPort = srcPort;
            _lastExit = srcPort;
            _hasPrev = false;
        }

        public bool AddStraightRun(int fixedCoord, int y, int startCoord, int endCoord, bool axisX, Direction3D heading, int width)
        {
            int step = endCoord >= startCoord ? 1 : -1;
            int count = System.Math.Abs(endCoord - startCoord) + 1;
            for (int i = 0; i < count; i++)
            {
                int a = startCoord + i * step;
                var box = axisX
                    ? new BoundingBox3D(new GridCoord3D(a, y, fixedCoord), new GridCoord3D(1, 1, width))
                    : new BoundingBox3D(new GridCoord3D(fixedCoord, y, a), new GridCoord3D(width, 1, 1));
                if (!AppendPiece(box, heading)) return false;
            }
            return true;
        }

        public bool AddCornerAndRunX(int startX, int endX, int y, int fixedZ, Direction3D heading, int width)
        {
            int step = endX >= startX ? 1 : -1;
            int count = System.Math.Abs(endX - startX) + 1;
            for (int i = 0; i < count; i++)
            {
                int x = startX + i * step;
                var box = new BoundingBox3D(new GridCoord3D(x, y, fixedZ), new GridCoord3D(1, 1, width));
                if (!AppendPiece(box, heading)) return false;
            }
            return true;
        }

        public bool AddVerticalDrop(int fromY, int toY, Direction3D entryHeading)
        {
            if (fromY <= toY) return false;
            var dropAnchor = _lastExit.ExternalNeighborCell;
            for (int y = fromY; y > toY; y--)
            {
                var air = new GridCoord3D(dropAnchor.X, y, dropAnchor.Z);
                if (!_layout.Space.Contains(air) || _used.Contains(air) ||
                    _layout.IsCellOccupiedByPlaceable(air) || _layout.Space.IsCellOccupiedByAnchor(air))
                {
                    OptimizationRunContext.Log($"FANOUT_FAIL vertical_drop blocked={air}");
                    return false;
                }
                _cells.Add(new TransportCell(air, y == fromY ? entryHeading : Direction3D.Down,
                    Direction3D.Down, _item.Channel, TransportSegmentKind.FreefallDrop,
                    CustomChannelId: _item.CustomChannelId, UnitsPerVolume: _unitsPerVol));
                _used.Add(air);
            }
            _lastExit = new WorldPort(
                new PortDef("drop", GridCoord3D.Zero, Direction3D.Down, PortDirection.Output, _item.Channel, customChannelId: _item.CustomChannelId),
                new GridCoord3D(dropAnchor.X, toY + 1, dropAnchor.Z), Direction3D.Down);
            _hasPrev = true;
            return true;
        }

        private bool AppendPiece(BoundingBox3D box, Direction3D heading)
        {
            var entryCell = _hasPrev ? _lastExit.ExternalNeighborCell : _srcPort.ExternalNeighborCell;
            var entryDir = _hasPrev ? _lastExit.WorldFace : _srcPort.WorldFace;
            if (!LinearDeckChainPlacer.TryPlacePieceInBox(
                    _layout, _belt, heading, box, entryCell, entryDir,
                    locked: [], selfUsed: _used, unitsPerVolume: _unitsPerVol,
                    out var pieceCells, out var nextExit, allowSideEntry: false))
            {
                OptimizationRunContext.Log($"FANOUT_FAIL trunk_piece box={box} h={heading} entry={entryCell} dir={entryDir}");
                return false;
            }
            _cells.AddRange(pieceCells);
            foreach (var c in pieceCells) _used.Add(c.Cell);
            _lastExit = nextExit;
            _hasPrev = true;
            return true;
        }

        public TransportRoute Build(string netId, double ratePerSecond, WorldPort targetPort) =>
            new(netId, _item.Id, _item.Channel, ratePerSecond, _srcPort, targetPort,
                _cells, _cells.Count, customChannelId: _item.CustomChannelId);
    }

    private static bool TryDiscoverConsumerOrientation(
        LinearStageInfo consStage,
        ItemDef inItem,
        ItemDef soldItem,
        int beltW,
        out int rotEast,
        out int rotWest,
        out int inZOffsetEast,
        out int inZOffsetWest,
        out int cLen,
        out int cDepth)
    {
        rotEast = rotWest = inZOffsetEast = inZOffsetWest = cLen = cDepth = 0;
        string? bufferId = consStage.Recipe.InputPositions[0].BufferId;
        string? reqOut = consStage.Recipe.GetOutputPort(soldItem.Id, soldItem.Tags);

        for (int rot = 0; rot < 4; rot++)
        {
            var probe = new MachineInstance("__probe_rot", consStage.MachineDef, GridCoord3D.Zero, rot, consStage.Recipe.Id);
            var westIns = probe.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output &&
                            p.WorldFace == Direction3D.West &&
                            p.WorldCell.Y == 0 &&
                            p.WorldCell.X == 0 &&
                            p.Definition.IsBeltInput &&
                            (bufferId is null || string.Equals(consStage.MachineDef.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId, bufferId, StringComparison.OrdinalIgnoreCase)) &&
                            p.Definition.AllowsItem(PortDirection.Input, inItem.ChannelId, inItem.Id, inItem.Tags))
                .Select(p => p.WorldCell.Z)
                .Distinct()
                .OrderBy(z => z)
                .ToArray();

            var eastOuts = probe.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Input &&
                            p.WorldFace == Direction3D.East &&
                            p.WorldCell.Y == 0 &&
                            p.WorldCell.X == probe.Bounds.MaxExclusive.X - 1 &&
                            (reqOut is null || p.Definition.Id == reqOut) &&
                            p.Definition.AllowsItem(PortDirection.Output, soldItem.ChannelId, soldItem.Id, soldItem.Tags))
                .ToArray();

            if (westIns.Length < beltW || eastOuts.Length == 0)
                continue;

            int zOff = -1;
            for (int i = 0; i <= westIns.Length - beltW; i++)
            {
                if (westIns[i + beltW - 1] - westIns[i] == beltW - 1)
                {
                    zOff = westIns[i];
                    break;
                }
            }
            if (zOff < 0) continue;

            int mirrorRot = (rot + 2) % 4;
            var mirror = new MachineInstance("__probe_rot_m", consStage.MachineDef, GridCoord3D.Zero, mirrorRot, consStage.Recipe.Id);
            var eastIns = mirror.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output &&
                            p.WorldFace == Direction3D.East &&
                            p.WorldCell.Y == 0 &&
                            p.WorldCell.X == mirror.Bounds.MaxExclusive.X - 1 &&
                            p.Definition.IsBeltInput &&
                            (bufferId is null || string.Equals(consStage.MachineDef.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId, bufferId, StringComparison.OrdinalIgnoreCase)) &&
                            p.Definition.AllowsItem(PortDirection.Input, inItem.ChannelId, inItem.Id, inItem.Tags))
                .Select(p => p.WorldCell.Z)
                .Distinct()
                .OrderBy(z => z)
                .ToArray();

            int zOffW = -1;
            for (int i = 0; i <= eastIns.Length - beltW; i++)
            {
                if (eastIns[i + beltW - 1] - eastIns[i] == beltW - 1)
                {
                    zOffW = eastIns[i];
                    break;
                }
            }
            if (zOffW < 0) continue;

            rotEast = rot;
            rotWest = mirrorRot;
            inZOffsetEast = zOff;
            inZOffsetWest = zOffW;
            cLen = probe.Bounds.Size.X;
            cDepth = probe.Bounds.Size.Z;
            return true;
        }
        return false;
    }

    private static WorldPort FindMatchedTailInputPort(MachineInstance consumer, ItemDef item, WorldPort lastExit)
    {
        var matched = consumer.GetExternalPorts().FirstOrDefault(p =>
            p.Definition.Direction != PortDirection.Output &&
            p.WorldCell == lastExit.ExternalNeighborCell &&
            p.WorldFace == lastExit.WorldFace.Opposite() &&
            p.Definition.AllowsItem(PortDirection.Input, item.ChannelId, item.Id, item.Tags));
        if (matched.Definition is null)
            OptimizationRunContext.Log($"FANOUT_FAIL tail_port cons={consumer.InstanceId} exit={lastExit.ExternalNeighborCell} face={lastExit.WorldFace}");
        return matched;
    }

    private static bool TryFindExtractorHorizontalOrientation(MachineDef extDef, out int rotEast, out int depthX, out int pitchZ)
    {
        rotEast = 0;
        depthX = extDef.Size.X;
        pitchZ = extDef.Size.Z;
        var outPort = extDef.Ports.FirstOrDefault(p => p.Direction != PortDirection.Input);
        if (outPort is null) return false;
        for (int rot = 0; rot < 4; rot++)
        {
            if (outPort.Face.RotateClockwiseY(rot) != Direction3D.East) continue;
            var sz = GridTransform.RotateSizeY(extDef.Size, rot);
            rotEast = rot;
            depthX = sz.X;
            pitchZ = sz.Z;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Distribui <paramref name="totalTarget"/> extratoras entre as baías priorizando múltiplos
    /// exatos de <paramref name="stackSize"/> para minimizar o número de empilhadores com resto
    /// (reduzindo rajadas periódicas na entrada dos limitadores laterais).
    /// </summary>
    internal static int[] AllocateBalancedGroupTargets(IReadOnlyList<int> capacities, int totalTarget, int stackSize)
    {
        var assigned = new int[capacities.Count];
        int remaining = System.Math.Min(totalTarget, capacities.Sum());
        if (remaining <= 0) return assigned;

        if (stackSize <= 1)
        {
            for (int i = 0; i < capacities.Count && remaining > 0; i++)
            {
                int take = System.Math.Min(capacities[i], remaining);
                assigned[i] = take;
                remaining -= take;
            }
            return assigned;
        }

        // 1. Preenche múltiplos completos de stackSize em todas as baías.
        for (int i = 0; i < capacities.Count && remaining >= stackSize; i++)
        {
            int maxMult = (System.Math.Min(capacities[i], remaining) / stackSize) * stackSize;
            assigned[i] = maxMult;
            remaining -= maxMult;
        }

        // 2. Tenta concentrar todo o resto em uma única baía com folga suficiente.
        if (remaining > 0)
        {
            int singleFit = -1;
            for (int i = 0; i < capacities.Count; i++)
            {
                if (capacities[i] - assigned[i] >= remaining)
                {
                    singleFit = i;
                    break;
                }
            }
            if (singleFit >= 0)
            {
                assigned[singleFit] += remaining;
                remaining = 0;
            }
        }

        // 3. Caso contrário, distribui o resto nas maiores folgas restantes.
        if (remaining > 0)
        {
            foreach (int i in Enumerable.Range(0, capacities.Count)
                .OrderByDescending(idx => capacities[idx] - assigned[idx]))
            {
                if (remaining <= 0) break;
                int add = System.Math.Min(capacities[i] - assigned[i], remaining);
                assigned[i] += add;
                remaining -= add;
            }
        }

        return assigned;
    }

    private static TransportPieceDef? SelectTapPiece(IReadOnlyList<TransportPieceDef> pieces, string channelId, int beltW) =>
        pieces
            .Where(p => string.Equals(p.ChannelId, channelId, StringComparison.OrdinalIgnoreCase) &&
                        p.TakeUnitsPerVolume > 0 &&
                        !p.IsTeleporter &&
                        p.Connections is { Outputs.Count: > 0 } &&
                        p.LocalInputPorts.Count > 0 &&
                        LinearDeckChainPlacer.SpanAlong(p.SweptLocalCells, axisX: false) == beltW &&
                        p.LocalInputPorts.Any(ip => ip.Face == Direction3D.West && ip.Cell.Y == 0) &&
                        p.Connections.Outputs.Any(op => op.Face == Direction3D.East))
            .OrderBy(p => p.SweptLocalCells.Count)
            .ThenBy(p => p.RoutingCost)
            .FirstOrDefault();

    private static bool CanDropHeight(FactoryLayout layout, MachineDef def, PortDef outPort, int dropHeight)
    {
        var rules = FactoryRuleEvaluator.GetDropSightRules(layout, def.Id, outPort.Face, outPort.MaxDropSightHeight, def.Tags);
        int? sight = rules is null ? outPort.MaxDropSightHeight : rules.SearchHeight;
        return sight is null || sight >= dropHeight;
    }

    private static int SpanY(IReadOnlyList<GridCoord3D> cells) =>
        cells.Max(c => c.Y) - cells.Min(c => c.Y) + 1;

    private static void AddBoxSafe(HashSet<GridCoord3D> blocked, BoundingBox3D box) =>
        LinearDeckChainPlacer.AddBoxCells(blocked, box);

    private static ProductionPlan RebuildPlan(
        FactoryCatalog catalog,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        LinearFanoutGeometry geom,
        int extCount)
    {
        var allocs = new List<RecipeAllocation>();
        var exactByM = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var roundByM = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        double available = extCount * geom.ExtractorUnitRatePerSecond;
        var allStages = geom.FastStages.Append(geom.ConsumerStage).ToArray();
        var processingCycles = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in allStages)
        {
            int count = instancesByRecipe[stage.Recipe.Id].Count;
            double cycles = System.Math.Min(count * stage.CyclesPerSec,
                available / stage.Recipe.Inputs[stage.InputItemId]);
            processingCycles[stage.Recipe.Id] = cycles;
            available = cycles * stage.OutputPerCycle;
        }

        foreach (var (rId, list) in instancesByRecipe)
        {
            if (list.Count == 0) continue;
            var rec = catalog.Recipes[rId];
            var md = list[0].Definition;
            double cycles = rec.IsExtractionRecipe
                ? list.Count * rec.CyclesPerSecond(md, 1)
                : processingCycles[rId];
            var inputs = rec.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            var outputs = rec.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            allocs.Add(new RecipeAllocation(rId, md.Id, list.Count, list.Count, cycles, 0, 0, inputs, outputs));
            exactByM[md.Id] = exactByM.GetValueOrDefault(md.Id) + list.Count;
            roundByM[md.Id] = roundByM.GetValueOrDefault(md.Id) + list.Count;
        }

        var empty = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var targets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [geom.SoldItemId] = available };
        var flows = ProductionFlows.Build(allocs, empty, targets, empty, Eps, null, catalog);
        return new ProductionPlan(ProductionSolveStatus.Optimal, "Cadeia linear com retiradas laterais", 0, allocs,
            exactByM, roundByM, empty, empty, flows, 0, 0, 0, targetRates: targets);
    }
}
