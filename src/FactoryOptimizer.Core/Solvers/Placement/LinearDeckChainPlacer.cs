using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>Estágio individual de uma cadeia linear de processamento pós-extração.</summary>
internal sealed record LinearStageInfo(
    RecipeAllocation Alloc,
    RecipeDef Recipe,
    MachineDef MachineDef,
    string InputItemId,
    string OutputItemId,
    double OutputPerCycle,
    double CyclesPerSec);

/// <summary>
/// Capacidade geométrica e mapeamento de receitas de uma cadeia linear em camadas
/// (<c>Extratoras em decks -&gt; [P1 -&gt; ... -&gt; Pk -&gt; SellZone] no térreo</c>).
/// </summary>
internal sealed record LayeredChainGeometry(
    IReadOnlyList<string> ExtractorRecipeIds,
    string ExtractorMachineId,
    IReadOnlyList<LinearStageInfo> Stages,
    int MaxExtractors,
    int RegularExtractorCapacity,
    int MinChains,
    int MaxChains,
    bool UsesPreStacking,
    int StackSize,
    double LooseBeltRatePerSecond,
    double EffectiveChainRatePerSecond,
    double ExtractorUnitRatePerSecond,
    string RawItemId,
    string SoldItemId);

/// <summary>
/// Resultado completo de posicionamento e roteamento de uma cadeia linear em camadas.
/// </summary>
internal sealed record LayeredChainBuildResult(
    FactoryLayout Layout,
    ProductionPlan EffectivePlan,
    IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> InstancesByRecipe);

/// <summary>
/// Posicionador e roteador genérico para cadeias lineares em 3D com extratoras empacotadas
/// em decks superiores e cadeias compactas de processamento no térreo, usando empilhadores
/// pré-processador automaticamente quando o catálogo preserva pilhas nas receitas intermediárias.
/// </summary>
internal static class LinearDeckChainPlacer
{
    private const double Eps = 1e-7;

    /// <summary>Analisa se o plano e o espaço comportam uma cadeia linear em camadas.</summary>
    public static LayeredChainGeometry? TryAnalyze(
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

        if (buildSpace.Platforms.Count > 0)
            return null;

        var autoSells = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .ToArray();
        if (autoSells.Length == 0 ||
            buildSpace.FixedAnchors.Any(a => !a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
            return null;

        var chain = TryExtractLinearChain(catalog, plan, allowedRecipeIds);
        if (chain is null)
            return null;

        var (extractors, stages, rawItem, soldItem) = chain.Value;
        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();
        if (!catalog.Items.TryGetValue(rawItem, out var rawDefinition) ||
            !TrySelectTransportPieces(pieces, rawDefinition.ChannelId, out var flatBelt, out _, out var stackPacer))
            return null;

        var extDef = extractors[0].Def;
        if (extractors.Any(e => e.Def.Size != extDef.Size))
            return null;

        var bounds = buildSpace.OverallBounds;
        int maxProcH = stages.Max(s => s.MachineDef.Size.Y);
        int extH = extDef.Size.Y;
        int deck1Y = System.Math.Max(bounds.Min.Y + maxProcH, bounds.MaxExclusive.Y - 2 * extH);
        int deckCount = (bounds.MaxExclusive.Y - deck1Y) / extH;
        if (deckCount < 1)
            return null;

        // Verifica se a extratora permite queda livre de 1 bloco e não exige esteira adjacente.
        var tempLayout = new FactoryLayout(buildSpace, ruleset, physics ?? new PhysicsConfig
        {
            AllowDirectCoupling = routingOptions.AllowDirectCoupling,
            AllowMixedItemsOnLine = routingOptions.AllowMixedItemsOnLine,
            MaxBeltRatePerSecond = routingOptions.MaxChannelRatePerCell,
            BeltSpeedCellsPerSecond = routingOptions.BeltSpeedCellsPerSecond
        });
        bool allowDropOne = CanExtractorDropOne(tempLayout, extDef);
        int? perimeterDeck1Y = GetPerimeterHeight(bounds, deck1Y, deckCount, allowDropOne);

        var canopy = ExtractorDeckPacker.Pack(buildSpace, extDef, flatBelt, deck1Y, deckCount, allowDropOne, perimeterDeck1Y);
        if (canopy.TotalCapacity < 1)
            return null;

        double looseBeltRate = System.Math.Min(flatBelt.MaxRatePerSecond, routingOptions.GetChannelRateCap(rawDefinition.ChannelId));
        bool allPreserveStacks = stackPacer is not null &&
            stackPacer.ChannelId == flatBelt.ChannelId &&
            stages.All(s => s.Recipe.PreserveStacks);
        int stackSize = allPreserveStacks ? stackPacer!.StackSize : 1;
        double packedBeltRate = allPreserveStacks
            ? looseBeltRate * stackSize
            : looseBeltRate;

        // Compare todas as etapas na mesma unidade: matéria-prima por segundo.
        double effectiveChainRate = packedBeltRate;
        double unitsPerRawUnit = 1;
        foreach (var stage in stages)
        {
            double inputPerCycle = stage.Recipe.Inputs[stage.InputItemId];
            effectiveChainRate = System.Math.Min(effectiveChainRate, stage.CyclesPerSec * inputPerCycle / unitsPerRawUnit);
            unitsPerRawUnit *= stage.OutputPerCycle / inputPerCycle;
        }
        if (effectiveChainRate <= Eps)
            return null;

        double extUnitRate = extractors.Max(e =>
        {
            var r = catalog.Recipes[e.Alloc.RecipeId];
            return r.CyclesPerSecond(e.Def, 1) * r.Outputs.GetValueOrDefault(rawItem, 0);
        });
        if (extUnitRate <= Eps)
            return null;

        int maxChains = System.Math.Max(1, (int)System.Math.Ceiling(canopy.TotalCapacity * extUnitRate / effectiveChainRate - 1e-6));
        return new LayeredChainGeometry(
            ExtractorRecipeIds: extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            ExtractorMachineId: extDef.Id,
            Stages: stages,
            MaxExtractors: canopy.TotalCapacity,
            RegularExtractorCapacity: canopy.Groups.Where(group => !group.IsStaggeredPerimeter).Sum(group => group.Slots.Count),
            MinChains: 1,
            MaxChains: maxChains,
            UsesPreStacking: allPreserveStacks,
            StackSize: stackSize,
            LooseBeltRatePerSecond: looseBeltRate,
            EffectiveChainRatePerSecond: effectiveChainRate,
            ExtractorUnitRatePerSecond: extUnitRate,
            RawItemId: rawItem,
            SoldItemId: soldItem);
    }

    /// <summary>Constrói e roteia o layout completo para a contagem desejada de extratoras e cadeias.</summary>
    public static LayeredChainBuildResult? TryBuild(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IRoutingSolver router,
        int targetExtractorCount,
        int chainsNeeded,
        LayeredChainGeometry geom)
    {
        if (targetExtractorCount < 1 || chainsNeeded < 1)
            return null;

        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();
        if (!TrySelectTransportPieces(pieces, catalog.Items[geom.RawItemId].ChannelId,
                out var flatBelt, out var belt1, out var stackPacer))
            return null;

        var beltByLen = pieces
            .Where(p => p.ChannelId == flatBelt.ChannelId && p.IsFlatHorizontal && !p.IsTeleporter &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 && p.Connections is { Outputs.Count: > 0 })
            .GroupBy(p => SpanAlong(p.SweptLocalCells, axisX: true))
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.RoutingCost).First());
        if (!beltByLen.TryGetValue(1, out var shortBelt)) shortBelt = belt1;
        beltByLen.TryGetValue(3, out var longBelt);

        var autoSell = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .OrderBy(a => a.PurchasePrice)
            .FirstOrDefault();
        if (autoSell is null)
            return null;

        var extDef = catalog.Machines[geom.ExtractorMachineId];
        var extRecipeId = geom.ExtractorRecipeIds[0];
        var extRecipe = catalog.Recipes[extRecipeId];
        var bounds = buildSpace.OverallBounds;
        int maxProcH = geom.Stages.Max(s => s.MachineDef.Size.Y);
        int extH = extDef.Size.Y;
        int deck1Y = System.Math.Max(bounds.Min.Y + maxProcH, bounds.MaxExclusive.Y - 2 * extH);
        int deckCount = (bounds.MaxExclusive.Y - deck1Y) / extH;
        if (deckCount < 1)
            return null;

        var baseSpace = buildSpace.WithoutAutoPlacedAnchors();
        var layout = new FactoryLayout(baseSpace, ruleset, placementOptions.Physics);
        var anchors = new List<FixedAnchor>(baseSpace.FixedAnchors);
        var instancesByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
        var groundBlocked = new HashSet<GridCoord3D>();

        // 1. Posiciona as cadeias lineares P1 -> ... -> Pk -> SellZone no térreo.
        var chainHeads = new List<MachineInstance>();
        var directLinks = new List<TransportRoute>();
        if (!PlaceGroundChains(catalog, layout, baseSpace, anchors, instancesByRecipe, groundBlocked,
                autoSell, geom.Stages, chainsNeeded, targetExtractorCount * geom.ExtractorUnitRatePerSecond / chainsNeeded,
                chainHeads, directLinks))
        {
            OptimizationRunContext.Log($"LAYERED_FAIL groundChains chains={chainsNeeded}");
            return null;
        }

        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // 2. Empacota as extratoras nos decks superiores respeitando as regras de queda.
        bool allowDropOne = CanExtractorDropOne(layout, extDef);
        int? perimeterDeck1Y = GetPerimeterHeight(bounds, deck1Y, deckCount, allowDropOne);
        var canopy = ExtractorDeckPacker.Pack(layout.Space, extDef, flatBelt, deck1Y, deckCount,
            allowDropOne, perimeterDeck1Y, groundBlocked);
        if (canopy.TotalCapacity < targetExtractorCount)
        {
            OptimizationRunContext.Log($"LAYERED_FAIL canopy cap={canopy.TotalCapacity} target={targetExtractorCount}");
            return null;
        }

        // Seleciona grupos priorizando os decks/baías regulares primeiro e o perímetro escalonado por último.
        var selectedGroups = SelectSlotsForTarget(canopy.Groups, targetExtractorCount);
        int extCounter = 0;
        var groupMachines = new List<(ExtractorBayGroup Group, List<MachineInstance> Machines)>();
        var extList = new List<MachineInstance>();
        foreach (var (group, slots) in selectedGroups)
        {
            var placedInGroup = new List<MachineInstance>();
            foreach (var slot in slots)
            {
                extCounter++;
                var inst = new MachineInstance($"{extRecipeId}#{extCounter}", extDef, slot.Origin, slot.Rotation, extRecipeId);
                if (!IsValidPlaceable(inst, layout)) return null;
                layout.AddPlaceable(inst);
                placedInGroup.Add(inst);
                extList.Add(inst);
            }
            groupMachines.Add((group, placedInGroup));
        }
        instancesByRecipe[extRecipeId] = extList;

        foreach (var route in directLinks)
            layout.SetRoute(route);

        // 3. Constrói os coletores retos de baía e roteia até P1 (com empilhamento pré-processador quando viável).
        bool useStacking = geom.UsesPreStacking && stackPacer is not null &&
            targetExtractorCount * geom.ExtractorUnitRatePerSecond > geom.LooseBeltRatePerSecond + Eps;

        var routingOk = useStacking
            ? RoutePreStackedBays(layout, catalog, pieces, flatBelt, shortBelt, longBelt, stackPacer!,
                groupMachines, chainHeads, geom.RawItemId, geom.LooseBeltRatePerSecond, geom.ExtractorUnitRatePerSecond, router, routingOptions)
            : RouteUnstackedPartitions(layout, catalog, pieces, flatBelt, shortBelt, longBelt,
                groupMachines, chainHeads, geom.RawItemId, geom.EffectiveChainRatePerSecond, geom.ExtractorUnitRatePerSecond, router, routingOptions);

        if (!routingOk)
        {
            OptimizationRunContext.Log($"LAYERED_FAIL routing stack={useStacking} groups={groupMachines.Count}");
            return null;
        }

        var effectivePlan = RebuildPlan(catalog, instancesByRecipe, geom, targetExtractorCount);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        return new LayeredChainBuildResult(layout, effectivePlan, readOnlyMap);
    }

    private sealed record MergedBranch(
        ExtractorBayGroup Group,
        List<MachineInstance> Machines,
        List<TransportCell> CollectorCells,
        List<TransportCell> ChimneyDrops,
        List<TransportCell> LandingBeltCells,
        Dictionary<string, List<TransportCell>> MineEntryCells,
        int RangeStart,
        int RangeEnd);

    private sealed class TrunkRequest
    {
        public required List<MachineInstance> Machines { get; init; }
        public required List<TransportCell> PrefixCells { get; init; }
        public required List<TransportCell> StackerCells { get; init; }
        public required WorldPort StackerExit { get; init; }
        public double SubRate { get; set; }
        public required int Index { get; init; }
        public required Dictionary<string, List<TransportCell>> MineEntryCells { get; init; }
        public required int RangeStart { get; init; }
        public required int RangeEnd { get; init; }
        public required ExtractorBayGroup Group { get; init; }
        public required bool HostFlowPos { get; init; }
        public required int HostStartCoord { get; init; }
        public List<MergedBranch> MergedBranches { get; } = [];
    }

    internal static bool RoutePreStackedBays(
        FactoryLayout layout,
        FactoryCatalog catalog,
        IReadOnlyList<TransportPieceDef> pieces,
        TransportPieceDef flatBelt,
        TransportPieceDef shortBelt,
        TransportPieceDef? longBelt,
        TransportPieceDef stackPacer,
        List<(ExtractorBayGroup Group, List<MachineInstance> Machines)> groupMachines,
        List<MachineInstance> chainHeads,
        string rawItemId,
        double looseBeltRatePerSecond,
        double extractorUnitRatePerSecond,
        IRoutingSolver router,
        RoutingOptions routingOptions)
    {
        if (chainHeads.Count == 0) return false;
        double stackerVolumeRate = System.Math.Min(stackPacer.MaxRatePerSecond,
            stackPacer.MaxPackedRatePerSecond ?? double.PositiveInfinity);
        double maxSubRate = System.Math.Min(looseBeltRatePerSecond, stackerVolumeRate * stackPacer.StackSize);
        // Bloqueia também células já ocupadas por rotas pré-existentes (ex.: troncos/retiradas do fanout).
        var locked = new HashSet<GridCoord3D>();
        foreach (var existingRoute in layout.Routes.Values)
            foreach (var cell in existingRoute.Cells)
                locked.Add(cell.Cell);
        var rawItem = catalog.Items[rawItemId];
        var pieceById = pieces.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        // Calcula os sub-grupos de coleta (cada um com 1 empilhador próprio respeitando a vazão solta).
        var subGroups = new List<(ExtractorBayGroup Group, List<MachineInstance> Machines)>();
        foreach (var (group, machines) in groupMachines)
        {
            double groupRate = machines.Count * extractorUnitRatePerSecond;
            if (groupRate <= maxSubRate + Eps)
            {
                subGroups.Add((group, machines));
                continue;
            }
            int maxPerSub = System.Math.Max(1, (int)System.Math.Floor(maxSubRate / extractorUnitRatePerSecond + 1e-6));
            var ordered = machines
                .OrderBy(m => group.BeltAxisAlongX ? m.Origin.X : m.Origin.Z)
                .ToList();
            for (int i = 0; i < ordered.Count; i += maxPerSub)
                subGroups.Add((group, ordered.Skip(i).Take(maxPerSub).ToList()));
        }

        bool TryAttachStackerExitBelt(
            ExtractorBayGroup group,
            Direction3D stackHeading,
            List<TransportCell> stackCells,
            WorldPort stackExit,
            IEnumerable<GridCoord3D> priorUsed,
            out List<TransportCell> stackOutCells,
            out WorldPort effectiveExit)
        {
            stackOutCells = new List<TransportCell>(stackCells);
            effectiveExit = stackExit;
            if (!FactoryRuleEvaluator.RequiresBeltInput(layout, stackPacer.Id, stackHeading, stackPacer.Tags))
                return true;

            var exitNeighbor = stackExit.ExternalNeighborCell;
            int exitAlong = group.BeltAxisAlongX ? exitNeighbor.X : exitNeighbor.Z;
            var exitBox = group.BeltAxisAlongX
                ? new BoundingBox3D(new GridCoord3D(exitAlong, stackExit.WorldCell.Y, group.BeltFixedCoord), new GridCoord3D(1, 1, group.BeltWidth))
                : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, stackExit.WorldCell.Y, exitAlong), new GridCoord3D(group.BeltWidth, 1, 1));
            var stackUsed = new HashSet<GridCoord3D>(priorUsed);
            foreach (var c in stackCells) stackUsed.Add(c.Cell);

            if (!IsBoxFree(layout, exitBox, locked) ||
                !TryPlacePieceInBox(layout, shortBelt, stackHeading, exitBox,
                    exitNeighbor, stackExit.WorldFace, locked, stackUsed,
                    unitsPerVolume: stackPacer.StackSize, out var exitBeltCells, out effectiveExit))
                return false;

            if (!layout.Space.Contains(effectiveExit.ExternalNeighborCell))
                return false;

            stackOutCells.AddRange(exitBeltCells);
            return true;
        }

        // Constrói o coletor reto e o empilhador na extremidade de cada sub-grupo.
        var trunkRequests = new List<TrunkRequest>();

        for (int idx = 0; idx < subGroups.Count; idx++)
        {
            var (group, machines) = subGroups[idx];
            var beltCoords = machines.SelectMany(m => m.GetExternalPorts()
                    .Where(p => p.Definition.Direction != PortDirection.Input)
                    .Select(p => group.BeltAxisAlongX ? p.ExternalNeighborCell.X : p.ExternalNeighborCell.Z))
                .ToArray();
            int minA = beltCoords.Min();
            int maxA = beltCoords.Max();

            // Tenta encaixar o empilhador em uma das duas extremidades do corredor (preferindo a mais próxima de P1).
            var targetHead = new GridCoord3D(
                chainHeads[0].Bounds.Min.X + chainHeads[0].Bounds.Size.X / 2,
                chainHeads[0].Bounds.Min.Y,
                chainHeads[0].Bounds.Min.Z + chainHeads[0].Bounds.Size.Z / 2);
            int stackLen = SpanAlong(stackPacer.SweptLocalCells, axisX: true);
            int stackW = SpanAlong(stackPacer.SweptLocalCells, axisX: false);
            if (stackW != group.BeltWidth)
            {
                OptimizationRunContext.Log($"LAYERED_FAIL prestack idx={idx} reason=stackW stackW={stackW} beltW={group.BeltWidth}");
                return false;
            }

            var endCandidates = new[]
            {
                (FlowPos: true,  End: maxA, Start: minA, Heading: group.BeltAxisAlongX ? Direction3D.East : Direction3D.South),
                (FlowPos: false, End: minA, Start: maxA, Heading: group.BeltAxisAlongX ? Direction3D.West : Direction3D.North)
            }
            .OrderBy(e =>
            {
                var p = group.BeltAxisAlongX
                    ? new GridCoord3D(e.End, group.BeltY, group.BeltFixedCoord)
                    : new GridCoord3D(group.BeltFixedCoord, group.BeltY, e.End);
                return System.Math.Abs(p.X - targetHead.X) + System.Math.Abs(p.Z - targetHead.Z);
            })
            .ToArray();

            bool placed = false;
            foreach (var end in endCandidates)
            {
                int step = end.FlowPos ? 1 : -1;
                // 1) Tenta posicionar o empilhador no mesmo nível na extremidade do corredor.
                for (int extra = 0; extra <= 2 && !placed; extra++)
                {
                    int beltEnd = end.End + step * extra;
                    int stackFirst = beltEnd + step;
                    int stackLast = stackFirst + step * (stackLen - 1);
                    int sMin = System.Math.Min(stackFirst, stackLast);
                    int bMin = System.Math.Min(end.Start, beltEnd);
                    int bMax = System.Math.Max(end.Start, beltEnd);

                    var stackBox = group.BeltAxisAlongX
                        ? new BoundingBox3D(new GridCoord3D(sMin, group.BeltY, group.BeltFixedCoord), new GridCoord3D(stackLen, stackPacer.SweptLocalCells.Max(c => c.Y) - stackPacer.SweptLocalCells.Min(c => c.Y) + 1, group.BeltWidth))
                        : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, group.BeltY, sMin), new GridCoord3D(group.BeltWidth, stackPacer.SweptLocalCells.Max(c => c.Y) - stackPacer.SweptLocalCells.Min(c => c.Y) + 1, stackLen));

                    if (!IsBoxFree(layout, stackBox, locked))
                        continue;

                    var collectorBox = group.BeltAxisAlongX
                        ? new BoundingBox3D(new GridCoord3D(bMin, group.BeltY, group.BeltFixedCoord), new GridCoord3D(bMax - bMin + 1, 1, group.BeltWidth))
                        : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, group.BeltY, bMin), new GridCoord3D(group.BeltWidth, 1, bMax - bMin + 1));
                    if (!IsBoxFree(layout, collectorBox, locked))
                        continue;

                    if (!TryBuildFlatCollector(layout, group, end.Start, beltEnd, end.Heading, shortBelt, longBelt, locked,
                            out var collectorCells, out var lastBeltExit))
                        continue;

                    var collectorCellSet = collectorCells.Select(c => c.Cell).ToHashSet();
                    if (!TryPlacePieceInBox(layout, stackPacer, end.Heading, stackBox,
                            lastBeltExit.ExternalNeighborCell, lastBeltExit.WorldFace, locked,
                            collectorCellSet,
                            stackPacer.StackSize, out var stackCells, out var stackExit))
                        continue;

                    if (!layout.Space.Contains(stackExit.ExternalNeighborCell))
                        continue;

                    if (!TryAttachStackerExitBelt(group, end.Heading, stackCells, stackExit, collectorCellSet,
                            out var stackOutCells, out var effectiveExit))
                        continue;

                    if (!TryBuildMineEntries(layout, machines, group.BeltY, rawItem, locked, out var mineEntries))
                        continue;

                    foreach (var c in collectorCells) locked.Add(c.Cell);
                    foreach (var c in stackOutCells) locked.Add(c.Cell);
                    foreach (var drops in mineEntries.Values)
                        foreach (var c in drops) locked.Add(c.Cell);

                    double subRate = machines.Count * extractorUnitRatePerSecond;
                    trunkRequests.Add(new TrunkRequest
                    {
                        Machines = machines,
                        PrefixCells = collectorCells,
                        StackerCells = stackOutCells,
                        StackerExit = effectiveExit,
                        SubRate = subRate,
                        Index = idx,
                        MineEntryCells = mineEntries,
                        RangeStart = end.Start,
                        RangeEnd = beltEnd,
                        Group = group,
                        HostFlowPos = end.FlowPos,
                        HostStartCoord = end.Start
                    });
                    placed = true;
                }

                // 2) Recuo 3D quando a extremidade encosta na borda: para 1 célula antes da borda, solta no vão da borda
                //    (dentro da plot) e retorna por baixo com o empilhador voltado para dentro.
                if (!placed)
                {
                    int plotEdge = group.BeltAxisAlongX
                        ? (end.FlowPos ? layout.Space.OverallBounds.MaxExclusive.X - 1 : layout.Space.OverallBounds.Min.X)
                        : (end.FlowPos ? layout.Space.OverallBounds.MaxExclusive.Z - 1 : layout.Space.OverallBounds.Min.Z);
                    int revStep = -step;
                    int collectorEnd = plotEdge + revStep;
                    if (end.FlowPos ? collectorEnd < end.Start : collectorEnd > end.Start)
                        continue;

                    var revHeading = group.BeltAxisAlongX
                        ? (end.FlowPos ? Direction3D.West : Direction3D.East)
                        : (end.FlowPos ? Direction3D.North : Direction3D.South);
                    int stackH = stackPacer.SweptLocalCells.Max(c => c.Y) - stackPacer.SweptLocalCells.Min(c => c.Y) + 1;
                    int maxBeltDrop = shortBelt.Connections?.Outputs.Select(o => o.MaxDropSightHeight ?? 9).DefaultIfEmpty(9).Min() ?? 9;

                    foreach (int dropDist in new[] { 2, 1, 3, 4, 5, 6, 7 })
                    {
                        if (placed) break;
                        if (dropDist > maxBeltDrop) continue;
                        int lowerY = group.BeltY - dropDist;
                        if (lowerY < layout.Space.OverallBounds.Min.Y) continue;

                        int bMin = System.Math.Min(end.Start, collectorEnd);
                        int bMax = System.Math.Max(end.Start, collectorEnd);
                        var collectorBox = group.BeltAxisAlongX
                            ? new BoundingBox3D(new GridCoord3D(bMin, group.BeltY, group.BeltFixedCoord), new GridCoord3D(bMax - bMin + 1, 1, group.BeltWidth))
                            : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, group.BeltY, bMin), new GridCoord3D(group.BeltWidth, 1, bMax - bMin + 1));
                        if (!IsBoxFree(layout, collectorBox, locked))
                            continue;

                        // Curto trecho de recepção abaixo da borda (1..3 células) + empilhador voltado para dentro.
                        int lowerBeltLen = System.Math.Min(3, System.Math.Abs(plotEdge - end.Start) + 1);
                        if (lowerBeltLen < 1) continue;
                        int lowerEnd = plotEdge + revStep * (lowerBeltLen - 1);
                        int lbMin = System.Math.Min(plotEdge, lowerEnd);
                        var lowerBox = group.BeltAxisAlongX
                            ? new BoundingBox3D(new GridCoord3D(lbMin, lowerY, group.BeltFixedCoord), new GridCoord3D(lowerBeltLen, 1, group.BeltWidth))
                            : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, lowerY, lbMin), new GridCoord3D(group.BeltWidth, 1, lowerBeltLen));
                        int stackFirst = lowerEnd + revStep;
                        int stackLast = stackFirst + revStep * (stackLen - 1);
                        int sMin = System.Math.Min(stackFirst, stackLast);
                        var stackBox = group.BeltAxisAlongX
                            ? new BoundingBox3D(new GridCoord3D(sMin, lowerY, group.BeltFixedCoord), new GridCoord3D(stackLen, stackH, group.BeltWidth))
                            : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, lowerY, sMin), new GridCoord3D(group.BeltWidth, stackH, stackLen));

                        if (!IsBoxFree(layout, lowerBox, locked) || !IsBoxFree(layout, stackBox, locked))
                            continue;

                        if (!TryBuildFlatCollector(layout, group, end.Start, collectorEnd, end.Heading, shortBelt, longBelt, locked,
                                out var collectorCells, out var lastBeltExit))
                            continue;

                        var selfUsed = collectorCells.Select(c => c.Cell).ToHashSet();
                        var dropAnchor = lastBeltExit.ExternalNeighborCell;
                        var dropCells = new List<TransportCell>();
                        bool dropOk = true;
                        for (int y = group.BeltY; y > lowerY; y--)
                        {
                            var air = new GridCoord3D(dropAnchor.X, y, dropAnchor.Z);
                            if (!layout.Space.Contains(air) || locked.Contains(air) || selfUsed.Contains(air) ||
                                layout.IsCellOccupiedByPlaceable(air) || layout.Space.IsCellOccupiedByAnchor(air))
                            {
                                dropOk = false;
                                break;
                            }
                            dropCells.Add(new TransportCell(air, y == group.BeltY ? lastBeltExit.WorldFace : Direction3D.Down,
                                Direction3D.Down, rawItem.Channel, TransportSegmentKind.FreefallDrop,
                                CustomChannelId: rawItem.CustomChannelId, UnitsPerVolume: 1));
                            selfUsed.Add(air);
                        }
                        if (!dropOk) continue;

                        var lowerEntryCell = new GridCoord3D(dropAnchor.X, lowerY, dropAnchor.Z);
                        var lowerPiece = lowerBeltLen == 3 && longBelt is not null ? longBelt : shortBelt;
                        if (lowerPiece == shortBelt && lowerBeltLen > 1)
                        {
                            // Ajusta para uma única peça curta se não houver esteira de comprimento 3.
                            lowerEnd = plotEdge;
                            lowerBox = group.BeltAxisAlongX
                                ? new BoundingBox3D(new GridCoord3D(plotEdge, lowerY, group.BeltFixedCoord), new GridCoord3D(1, 1, group.BeltWidth))
                                : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, lowerY, plotEdge), new GridCoord3D(group.BeltWidth, 1, 1));
                            stackFirst = lowerEnd + revStep;
                            stackLast = stackFirst + revStep * (stackLen - 1);
                            sMin = System.Math.Min(stackFirst, stackLast);
                            stackBox = group.BeltAxisAlongX
                                ? new BoundingBox3D(new GridCoord3D(sMin, lowerY, group.BeltFixedCoord), new GridCoord3D(stackLen, stackH, group.BeltWidth))
                                : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, lowerY, sMin), new GridCoord3D(group.BeltWidth, stackH, stackLen));
                            if (!IsBoxFree(layout, stackBox, locked)) continue;
                        }

                        var incomingDir = dropCells.Count > 0 ? Direction3D.Down : lastBeltExit.WorldFace;
                        if (!TryPlacePieceInBox(layout, lowerPiece, revHeading, lowerBox,
                                lowerEntryCell, incomingDir, locked, selfUsed, 1,
                                out var lowerCells, out var lowerExit, allowSideEntry: true))
                            continue;
                        foreach (var c in lowerCells) selfUsed.Add(c.Cell);

                        if (!TryPlacePieceInBox(layout, stackPacer, revHeading, stackBox,
                                lowerExit.ExternalNeighborCell, lowerExit.WorldFace, locked, selfUsed,
                                stackPacer.StackSize, out var stackCells, out var stackExit))
                            continue;
                        if (!layout.Space.Contains(stackExit.ExternalNeighborCell))
                            continue;

                        if (!TryAttachStackerExitBelt(group, revHeading, stackCells, stackExit, selfUsed,
                                out var stackOutCells, out var effectiveExit))
                            continue;

                        if (!TryBuildMineEntries(layout, machines, group.BeltY, rawItem, locked, out var mineEntries))
                            continue;

                        var combinedPrefix = new List<TransportCell>(collectorCells.Count + dropCells.Count + lowerCells.Count);
                        combinedPrefix.AddRange(collectorCells);
                        combinedPrefix.AddRange(dropCells);
                        combinedPrefix.AddRange(lowerCells);

                        foreach (var c in combinedPrefix) locked.Add(c.Cell);
                        foreach (var c in stackOutCells) locked.Add(c.Cell);
                        foreach (var drops in mineEntries.Values)
                            foreach (var c in drops) locked.Add(c.Cell);

                        double subRate = machines.Count * extractorUnitRatePerSecond;
                        trunkRequests.Add(new TrunkRequest
                        {
                            Machines = machines,
                            PrefixCells = combinedPrefix,
                            StackerCells = stackOutCells,
                            StackerExit = effectiveExit,
                            SubRate = subRate,
                            Index = idx,
                            MineEntryCells = mineEntries,
                            RangeStart = end.Start,
                            RangeEnd = collectorEnd,
                            Group = group,
                            HostFlowPos = end.FlowPos,
                            HostStartCoord = end.Start
                        });
                        placed = true;
                    }
                }
            }

            // 3) Quando uma faixa perimetral escalonada superior (deck > 0) não tem espaço para empilhador próprio,
            //    desce por uma chaminé vertical compartilhada até a extremidade a montante da faixa perimetral do deck 0.
            if (!placed && group.IsStaggeredPerimeter && group.DeckIndex > 0)
            {
                double subRate = machines.Count * extractorUnitRatePerSecond;
                int maxBeltDrop = shortBelt.Connections?.Outputs.Select(o => o.MaxDropSightHeight ?? 9).DefaultIfEmpty(9).Min() ?? 9;

                foreach (var host in trunkRequests)
                {
                    if (placed) break;
                    if (host.Group.RegionIndex != group.RegionIndex ||
                        !host.Group.IsStaggeredPerimeter ||
                        host.Group.DeckIndex != 0 ||
                        host.Group.BeltAxisAlongX != group.BeltAxisAlongX ||
                        host.SubRate + subRate > maxSubRate + Eps)
                        continue;

                    int dropDist = group.BeltY - host.Group.BeltY;
                    if (dropDist < 1 || dropDist > maxBeltDrop)
                        continue;

                    bool upperFlowPos = !host.HostFlowPos;
                    int upperStep = upperFlowPos ? 1 : -1;
                    int hostStep = host.HostFlowPos ? 1 : -1;
                    int landCoord = host.HostStartCoord - hostStep;
                    int upperEnd = landCoord - upperStep;
                    if (upperFlowPos ? upperEnd < maxA : upperEnd > minA)
                        continue;
                    int upperStart = upperFlowPos ? minA : maxA;

                    var upperHeading = group.BeltAxisAlongX
                        ? (upperFlowPos ? Direction3D.East : Direction3D.West)
                        : (upperFlowPos ? Direction3D.South : Direction3D.North);
                    var hostHeading = group.BeltAxisAlongX
                        ? (host.HostFlowPos ? Direction3D.East : Direction3D.West)
                        : (host.HostFlowPos ? Direction3D.South : Direction3D.North);

                    int ubMin = System.Math.Min(upperStart, upperEnd);
                    int ubMax = System.Math.Max(upperStart, upperEnd);
                    var upperBox = group.BeltAxisAlongX
                        ? new BoundingBox3D(new GridCoord3D(ubMin, group.BeltY, group.BeltFixedCoord), new GridCoord3D(ubMax - ubMin + 1, 1, group.BeltWidth))
                        : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, group.BeltY, ubMin), new GridCoord3D(group.BeltWidth, 1, ubMax - ubMin + 1));
                    var landingBox = group.BeltAxisAlongX
                        ? new BoundingBox3D(new GridCoord3D(landCoord, host.Group.BeltY, host.Group.BeltFixedCoord), new GridCoord3D(1, 1, host.Group.BeltWidth))
                        : new BoundingBox3D(new GridCoord3D(host.Group.BeltFixedCoord, host.Group.BeltY, landCoord), new GridCoord3D(host.Group.BeltWidth, 1, 1));
                    if (!IsBoxFree(layout, upperBox, locked) || !IsBoxFree(layout, landingBox, locked))
                        continue;

                    if (!TryBuildFlatCollector(layout, group, upperStart, upperEnd, upperHeading, shortBelt, longBelt, locked,
                            out var upperCollector, out var upperExit))
                        continue;

                    var dropAnchor = upperExit.ExternalNeighborCell;
                    int dropAlong = group.BeltAxisAlongX ? dropAnchor.X : dropAnchor.Z;
                    int dropCross = group.BeltAxisAlongX ? dropAnchor.Z : dropAnchor.X;
                    if (dropAlong != landCoord ||
                        dropCross < host.Group.BeltFixedCoord ||
                        dropCross >= host.Group.BeltFixedCoord + host.Group.BeltWidth)
                        continue;

                    var selfUsed = upperCollector.Select(c => c.Cell).ToHashSet();
                    var chimneyDrops = new List<TransportCell>();
                    bool chimneyOk = true;
                    for (int y = group.BeltY; y > host.Group.BeltY; y--)
                    {
                        var air = new GridCoord3D(dropAnchor.X, y, dropAnchor.Z);
                        if (!layout.Space.Contains(air) || locked.Contains(air) || selfUsed.Contains(air) ||
                            layout.IsCellOccupiedByPlaceable(air) || layout.Space.IsCellOccupiedByAnchor(air))
                        {
                            chimneyOk = false;
                            break;
                        }
                        chimneyDrops.Add(new TransportCell(air, y == group.BeltY ? upperExit.WorldFace : Direction3D.Down,
                            Direction3D.Down, rawItem.Channel, TransportSegmentKind.FreefallDrop,
                            CustomChannelId: rawItem.CustomChannelId, UnitsPerVolume: 1));
                        selfUsed.Add(air);
                    }
                    if (!chimneyOk) continue;

                    var landingEntryCell = new GridCoord3D(dropAnchor.X, host.Group.BeltY, dropAnchor.Z);
                    if (!TryPlacePieceInBox(layout, shortBelt, hostHeading, landingBox,
                            landingEntryCell, Direction3D.Down, locked, selfUsed, unitsPerVolume: 1,
                            out var landingCells, out var landingExit, allowSideEntry: true))
                        continue;

                    // Confirma que a peça de recepção conecta diretamente na primeira peça do coletor do deck 0.
                    var hostFirst = host.PrefixCells[0];
                    if (hostFirst.PieceId is null || !pieceById.TryGetValue(hostFirst.PieceId, out var hostFirstDef) ||
                        !hostFirstDef.AcceptsInputAt(hostFirst.PieceOrigin ?? hostFirst.Cell,
                            hostFirst.PieceHeading ?? hostHeading,
                            landingExit.ExternalNeighborCell,
                            landingExit.WorldFace.Opposite(),
                            requireBelt: false))
                        continue;

                    if (!TryBuildMineEntries(layout, machines, group.BeltY, rawItem, locked, out var mineEntries))
                        continue;

                    foreach (var c in upperCollector) locked.Add(c.Cell);
                    foreach (var c in chimneyDrops) locked.Add(c.Cell);
                    foreach (var c in landingCells) locked.Add(c.Cell);
                    foreach (var drops in mineEntries.Values)
                        foreach (var c in drops) locked.Add(c.Cell);

                    host.SubRate += subRate;
                    host.MergedBranches.Add(new MergedBranch(group, machines, upperCollector, chimneyDrops,
                        landingCells, mineEntries, upperStart, upperEnd));
                    OptimizationRunContext.Log($"LAYERED_MERGE idx={idx}->host={host.Index} drop={dropDist} land={landingEntryCell} combinedRate={host.SubRate:F2}");
                    placed = true;
                }
            }

            if (!placed)
            {
                OptimizationRunContext.Log($"LAYERED_FAIL prestack idx={idx} reason=no_stacker_slot beltY={group.BeltY} axisX={group.BeltAxisAlongX} fixed={group.BeltFixedCoord} range={minA}..{maxA}");
                return false;
            }
        }

        // Roteia apenas os troncos empilhados (saída do stack container -> P1) usando PathFinder3DRouter.
        var routingLayout = new FactoryLayout(layout.Space, layout.Ruleset, layout.Physics);
        foreach (var p in layout.Placeables.Values) routingLayout.AddPlaceable(p);
        foreach (var r in layout.Routes.Values) routingLayout.SetRoute(r);

        // Registra as células reais dos coletores, empilhadores e chaminés para que o roteador
        // enxergue corretamente as regras de cada peça (ex.: RequireBeltInput em @container).
        var maskByCell = new Dictionary<GridCoord3D, TransportCell>();
        void RegisterMask(IEnumerable<TransportCell> cells)
        {
            foreach (var c in cells)
                maskByCell[c.Cell] = c;
        }
        foreach (var tr in trunkRequests)
        {
            RegisterMask(tr.PrefixCells);
            RegisterMask(tr.StackerCells);
            foreach (var drops in tr.MineEntryCells.Values) RegisterMask(drops);
            foreach (var branch in tr.MergedBranches)
            {
                RegisterMask(branch.CollectorCells);
                RegisterMask(branch.ChimneyDrops);
                RegisterMask(branch.LandingBeltCells);
                foreach (var drops in branch.MineEntryCells.Values) RegisterMask(drops);
            }
        }
        foreach (var cell in locked)
        {
            if (layout.GetRouteIdsAt(cell).Count > 0) continue;
            maskByCell.TryAdd(cell, new TransportCell(cell, Direction3D.East, Direction3D.East,
                rawItem.Channel, TransportSegmentKind.BeltOrPipe, shortBelt.Id,
                CustomChannelId: rawItem.CustomChannelId, PieceOrigin: cell, PieceHeading: Direction3D.East,
                UnitsPerVolume: 1));
        }
        var collectorMaskCells = maskByCell.Values.ToList();
        if (collectorMaskCells.Count > 0)
        {
            var dummySrc = trunkRequests[0].Machines[0].GetExternalPorts().First(p => p.Definition.Direction != PortDirection.Input);
            var dummyTgt = chainHeads[0].GetExternalPorts().First(p => p.Definition.Direction == PortDirection.Input);
            routingLayout.SetRoute(new TransportRoute("__mask__", rawItemId, rawItem.Channel, 0,
                dummySrc, dummyTgt, collectorMaskCells, 0, customChannelId: rawItem.CustomChannelId));
        }

        var packedPackage = new PackageContents(rawItemId, stackPacer.StackSize);
        var nets = new List<RouteNetRequest>();
        for (int i = 0; i < trunkRequests.Count; i++)
        {
            var tr = trunkRequests[i];
            var targetHead = chainHeads[i % chainHeads.Count];
            var targetPorts = targetHead.GetExternalPorts()
                .Where(p => p.Definition.Direction == PortDirection.Input && p.Definition.AllowsItem(PortDirection.Input, rawItem.ChannelId, rawItem.Id, rawItem.Tags))
                .ToArray();
            if (targetPorts.Length == 0)
            {
                OptimizationRunContext.Log($"LAYERED_FAIL prestack idx={i} reason=no_target_ports");
                return false;
            }
            var pickedPort = targetPorts.OrderBy(p => p.WorldCell.ManhattanDistanceTo(tr.StackerExit.WorldCell)).First();
            nets.Add(new RouteNetRequest(
                NetId: $"packed-trunk-{i}",
                ItemId: rawItemId,
                Channel: rawItem.Channel,
                RequiredRatePerSecond: tr.SubRate / stackPacer.StackSize,
                SourcePort: tr.StackerExit,
                TargetPort: pickedPort,
                TargetPortOptions: targetPorts,
                CustomChannelId: rawItem.CustomChannelId,
                Package: packedPackage));
        }

        var trunkOpt = routingOptions with
        {
            TransportPieces = pieces.Where(p => p.TakeUnitsPerVolume == 0).ToArray(),
            AllowIntermediateRoutingLayers = true,
            DisableNegotiationFastFail = true,
            MaxNegotiationIterations = System.Math.Max(routingOptions.MaxNegotiationIterations, 20),
            ReservedFutureTransportCells = locked
        };
        var routed = router.RouteAll(routingLayout, nets, trunkOpt);
        if (!routed.CongestionResolved)
        {
            OptimizationRunContext.Log($"LAYERED_FAIL prestack router routed={routed.Routes.Count}/{nets.Count} failed={routed.FailedNetIds.Count} conflicts={routed.RemainingConflicts}");
            return false;
        }

        var trunkByNet = routed.Routes.ToDictionary(r => r.NetId, StringComparer.OrdinalIgnoreCase);

        // Reconstrói as rotas finais completas de cada extratora até P1.
        for (int i = 0; i < trunkRequests.Count; i++)
        {
            var tr = trunkRequests[i];
            if (!trunkByNet.TryGetValue($"packed-trunk-{i}", out var packedTrunk))
                return false;

            foreach (var m in tr.Machines)
            {
                var outPort = m.GetExternalPorts().First(p => p.Definition.Direction != PortDirection.Input);
                int mineCoord = tr.Group.BeltAxisAlongX ? outPort.ExternalNeighborCell.X : outPort.ExternalNeighborCell.Z;
                var fullCells = new List<TransportCell>();
                fullCells.AddRange(tr.MineEntryCells[m.InstanceId]);

                // Sufixo da esteira coletora a partir da entrada desta extratora.
                bool forward = tr.RangeEnd >= tr.RangeStart;
                var suffix = tr.PrefixCells.Where(c =>
                {
                    int ca = tr.Group.BeltAxisAlongX ? c.Cell.X : c.Cell.Z;
                    return forward ? ca >= mineCoord - 2 : ca <= mineCoord + 2;
                });
                // Garante que incluímos sempre a peça inteira onde a extratora despeja e todas as peças até o empilhador.
                var dropPieceOrigin = tr.PrefixCells.FirstOrDefault(c =>
                    c.PieceId is not null &&
                    pieceById.TryGetValue(c.PieceId, out var pd) &&
                    pd.ProjectSweptCells(c.PieceOrigin ?? c.Cell, c.PieceHeading ?? Direction3D.East).Any(sc =>
                        sc.Y == tr.Group.BeltY &&
                        (tr.Group.BeltAxisAlongX
                            ? sc.X == outPort.ExternalNeighborCell.X && sc.Z >= tr.Group.BeltFixedCoord && sc.Z < tr.Group.BeltFixedCoord + tr.Group.BeltWidth
                            : sc.Z == outPort.ExternalNeighborCell.Z && sc.X >= tr.Group.BeltFixedCoord && sc.X < tr.Group.BeltFixedCoord + tr.Group.BeltWidth)));
                int startIdx = dropPieceOrigin.PieceId is not null
                    ? tr.PrefixCells.FindIndex(c => c.PieceId == dropPieceOrigin.PieceId && c.PieceOrigin == dropPieceOrigin.PieceOrigin && c.PieceHeading == dropPieceOrigin.PieceHeading)
                    : -1;
                if (startIdx < 0)
                {
                    OptimizationRunContext.Log($"LAYERED_FAIL prestack idx={i} reason=no_drop_piece mine={m.InstanceId} ext={outPort.ExternalNeighborCell} beltY={tr.Group.BeltY} fixed={tr.Group.BeltFixedCoord} prefixCount={tr.PrefixCells.Count}");
                    return false;
                }

                fullCells.AddRange(tr.PrefixCells.Skip(startIdx));
                fullCells.AddRange(tr.StackerCells);
                fullCells.AddRange(packedTrunk.Cells.Select(c =>
                    c with { UnitsPerVolume = System.Math.Max(c.UnitsPerVolume ?? 1, stackPacer.StackSize) }));

                layout.SetRoute(new TransportRoute(
                    netId: $"line-{m.InstanceId}",
                    itemId: rawItemId,
                    channel: rawItem.Channel,
                    requiredRatePerSecond: extractorUnitRatePerSecond,
                    sourcePort: outPort,
                    targetPort: packedTrunk.TargetPort,
                    cells: fullCells,
                    totalCost: packedTrunk.TotalCost + fullCells.Count,
                    customChannelId: rawItem.CustomChannelId));
            }
            foreach (var branch in tr.MergedBranches)
            {
                foreach (var m in branch.Machines)
                {
                    var outPort = m.GetExternalPorts().First(p => p.Definition.Direction != PortDirection.Input);
                    var dropPieceOrigin = branch.CollectorCells.FirstOrDefault(c =>
                        c.PieceId is not null &&
                        pieceById.TryGetValue(c.PieceId, out var pd) &&
                        pd.ProjectSweptCells(c.PieceOrigin ?? c.Cell, c.PieceHeading ?? Direction3D.East).Any(sc =>
                            sc.Y == branch.Group.BeltY &&
                            (branch.Group.BeltAxisAlongX
                                ? sc.X == outPort.ExternalNeighborCell.X && sc.Z >= branch.Group.BeltFixedCoord && sc.Z < branch.Group.BeltFixedCoord + branch.Group.BeltWidth
                                : sc.Z == outPort.ExternalNeighborCell.Z && sc.X >= branch.Group.BeltFixedCoord && sc.X < branch.Group.BeltFixedCoord + branch.Group.BeltWidth)));
                    int startIdx = dropPieceOrigin.PieceId is not null
                        ? branch.CollectorCells.FindIndex(c => c.PieceId == dropPieceOrigin.PieceId && c.PieceOrigin == dropPieceOrigin.PieceOrigin && c.PieceHeading == dropPieceOrigin.PieceHeading)
                        : -1;
                    if (startIdx < 0)
                    {
                        OptimizationRunContext.Log($"LAYERED_FAIL prestack branch host={tr.Index} reason=no_drop_piece mine={m.InstanceId} ext={outPort.ExternalNeighborCell}");
                        return false;
                    }

                    var fullCells = new List<TransportCell>();
                    fullCells.AddRange(branch.MineEntryCells[m.InstanceId]);
                    fullCells.AddRange(branch.CollectorCells.Skip(startIdx));
                    fullCells.AddRange(branch.ChimneyDrops);
                    fullCells.AddRange(branch.LandingBeltCells);
                    fullCells.AddRange(tr.PrefixCells);
                    fullCells.AddRange(tr.StackerCells);
                    fullCells.AddRange(packedTrunk.Cells.Select(c =>
                        c with { UnitsPerVolume = System.Math.Max(c.UnitsPerVolume ?? 1, stackPacer.StackSize) }));

                    layout.SetRoute(new TransportRoute(
                        netId: $"line-{m.InstanceId}",
                        itemId: rawItemId,
                        channel: rawItem.Channel,
                        requiredRatePerSecond: extractorUnitRatePerSecond,
                        sourcePort: outPort,
                        targetPort: packedTrunk.TargetPort,
                        cells: fullCells,
                        totalCost: packedTrunk.TotalCost + fullCells.Count,
                        customChannelId: rawItem.CustomChannelId));
                }
            }
        }

        return true;
    }

    private static bool TryBuildMineEntries(
        FactoryLayout layout,
        List<MachineInstance> machines,
        int beltY,
        ItemDef rawItem,
        HashSet<GridCoord3D> locked,
        out Dictionary<string, List<TransportCell>> mineEntries)
    {
        mineEntries = new Dictionary<string, List<TransportCell>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in machines)
        {
            var outPort = m.GetExternalPorts().FirstOrDefault(p => p.Definition.Direction != PortDirection.Input);
            if (outPort.Definition is null) return false;
            var drop = new List<TransportCell>();
            int dy = outPort.WorldCell.Y - beltY;
            if (dy == 1)
            {
                var air = outPort.ExternalNeighborCell;
                if (!layout.Space.Contains(air) || locked.Contains(air) ||
                    layout.IsCellOccupiedByPlaceable(air) || layout.Space.IsCellOccupiedByAnchor(air))
                    return false;
                drop.Add(new TransportCell(air, outPort.WorldFace, Direction3D.Down,
                    rawItem.Channel, TransportSegmentKind.FreefallDrop, CustomChannelId: rawItem.CustomChannelId,
                    UnitsPerVolume: 1));
            }
            else if (dy != 0)
            {
                return false;
            }
            mineEntries[m.InstanceId] = drop;
        }
        return true;
    }

    internal static bool RouteUnstackedPartitions(
        FactoryLayout layout,
        FactoryCatalog catalog,
        IReadOnlyList<TransportPieceDef> pieces,
        TransportPieceDef flatBelt,
        TransportPieceDef shortBelt,
        TransportPieceDef? longBelt,
        List<(ExtractorBayGroup Group, List<MachineInstance> Machines)> groupMachines,
        List<MachineInstance> chainHeads,
        string rawItemId,
        double effectiveChainRatePerSecond,
        double extractorUnitRatePerSecond,
        IRoutingSolver router,
        RoutingOptions routingOptions)
    {
        var rawItem = catalog.Items[rawItemId];
        var nets = new List<RouteNetRequest>();
        var allMines = groupMachines.SelectMany(g => g.Machines).ToList();
        int maxPerChain = System.Math.Max(1, (int)System.Math.Floor(effectiveChainRatePerSecond / extractorUnitRatePerSecond + 1e-6));

        for (int i = 0; i < allMines.Count; i++)
        {
            var m = allMines[i];
            var head = chainHeads[System.Math.Min(chainHeads.Count - 1, i / maxPerChain)];
            var outPort = m.GetExternalPorts().First(p => p.Definition.Direction != PortDirection.Input);
            var targetPorts = head.GetExternalPorts()
                .Where(p => p.Definition.Direction == PortDirection.Input && p.Definition.AllowsItem(PortDirection.Input, rawItem.ChannelId, rawItem.Id, rawItem.Tags))
                .ToArray();
            if (targetPorts.Length == 0)
            {
                OptimizationRunContext.Log($"LAYERED_FAIL prestack idx={i} reason=no_target_ports");
                return false;
            }
            var picked = targetPorts.OrderBy(p => p.WorldCell.ManhattanDistanceTo(outPort.WorldCell)).First();
            nets.Add(new RouteNetRequest(
                NetId: $"line-{m.InstanceId}",
                ItemId: rawItemId,
                Channel: rawItem.Channel,
                RequiredRatePerSecond: extractorUnitRatePerSecond,
                SourcePort: outPort,
                TargetPort: picked,
                TargetPortOptions: targetPorts,
                CustomChannelId: rawItem.CustomChannelId));
        }

        var routed = router.RouteAll(layout, nets, routingOptions with { AllowIntermediateRoutingLayers = true });
        if (!routed.CongestionResolved)
            return false;

        foreach (var r in routed.Routes)
            layout.SetRoute(r);
        return true;
    }

    private static bool TryBuildFlatCollector(
        FactoryLayout layout,
        ExtractorBayGroup group,
        int startCoord,
        int endCoord,
        Direction3D heading,
        TransportPieceDef shortBelt,
        TransportPieceDef? longBelt,
        HashSet<GridCoord3D> locked,
        out List<TransportCell> cells,
        out WorldPort lastExit)
    {
        cells = [];
        lastExit = default;
        int dir = endCoord >= startCoord ? 1 : -1;
        int cur = startCoord;
        int remaining = System.Math.Abs(endCoord - startCoord) + 1;
        var entryCell = group.BeltAxisAlongX
            ? new GridCoord3D(cur - dir, group.BeltY, group.BeltFixedCoord)
            : new GridCoord3D(group.BeltFixedCoord, group.BeltY, cur - dir);
        var entryDir = heading;
        var collectorUsed = new HashSet<GridCoord3D>();

        while (remaining > 0)
        {
            bool useLong = longBelt is not null && remaining >= 3;
            var piece = useLong ? longBelt! : shortBelt;
            int len = useLong ? 3 : 1;
            int minC = dir > 0 ? cur : cur - len + 1;
            var box = group.BeltAxisAlongX
                ? new BoundingBox3D(new GridCoord3D(minC, group.BeltY, group.BeltFixedCoord), new GridCoord3D(len, 1, group.BeltWidth))
                : new BoundingBox3D(new GridCoord3D(group.BeltFixedCoord, group.BeltY, minC), new GridCoord3D(group.BeltWidth, 1, len));

            if (!TryPlacePieceInBox(layout, piece, heading, box, entryCell, entryDir, locked, collectorUsed,
                    unitsPerVolume: 1, out var pieceCells, out lastExit, allowSideEntry: cells.Count == 0))
                return false;

            cells.AddRange(pieceCells);
            foreach (var c in pieceCells) collectorUsed.Add(c.Cell);
            remaining -= len;
            cur += dir * len;
            entryCell = lastExit.ExternalNeighborCell;
            entryDir = lastExit.WorldFace;
        }

        return cells.Count > 0;
    }

    internal static bool TryPlacePieceInBox(
        FactoryLayout layout,
        TransportPieceDef piece,
        Direction3D heading,
        BoundingBox3D targetBox,
        GridCoord3D entryCell,
        Direction3D entryDir,
        HashSet<GridCoord3D> locked,
        HashSet<GridCoord3D> selfUsed,
        int unitsPerVolume,
        out List<TransportCell> outCells,
        out WorldPort exitPort,
        bool allowSideEntry = false)
    {
        outCells = [];
        exitPort = default;
        var sampleWorld = piece.ProjectSweptCells(GridCoord3D.Zero, heading);
        var minSample = new GridCoord3D(sampleWorld.Min(c => c.X), sampleWorld.Min(c => c.Y), sampleWorld.Min(c => c.Z));
        var sizeSample = new GridCoord3D(
            sampleWorld.Max(c => c.X) - minSample.X + 1,
            sampleWorld.Max(c => c.Y) - minSample.Y + 1,
            sampleWorld.Max(c => c.Z) - minSample.Z + 1);
        if (sizeSample != targetBox.Size)
            return false;

        var origin = targetBox.Min - minSample;
        var swept = piece.ProjectSweptCells(origin, heading);
        if (swept.Any(c => !targetBox.Contains(c) || !layout.Space.Contains(c) ||
                           layout.IsCellOccupiedByPlaceable(c) || layout.Space.IsCellOccupiedByAnchor(c) ||
                           locked.Contains(c) || selfUsed.Contains(c)))
            return false;

        if (!allowSideEntry && !piece.AcceptsInputAt(origin, heading, entryCell, entryDir.Opposite(), requireBelt: false))
            return false;

        var ordered = TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray();
        if (ordered.Length == 0) return false;
        int outIdx = ordered[0];
        var outDef = piece.Connections!.Outputs[outIdx];
        var outWorldCell = origin + TransportPieceDef.OrientOffset(outDef.Cell, heading);
        var outWorldFace = TransportPieceDef.OrientFace(outDef.Face, heading);

        foreach (var c in swept.OrderBy(c => c == outWorldCell))
        {
            outCells.Add(new TransportCell(c, entryDir, outWorldFace, piece.Channel, piece.SegmentKind,
                piece.Id, piece.CustomChannelId, origin, piece.ObjectCount, heading, outIdx,
                entryCell, entryDir, UnitsPerVolume: unitsPerVolume));
        }

        exitPort = new WorldPort(
            new PortDef("out", outDef.Cell, outDef.Face, PortDirection.Output, piece.Channel, customChannelId: piece.CustomChannelId),
            outWorldCell, outWorldFace);
        return true;
    }

    private static bool PlaceGroundChains(
        FactoryCatalog catalog,
        FactoryLayout layout,
        BuildSpace baseSpace,
        List<FixedAnchor> anchors,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        HashSet<GridCoord3D> blocked,
        FixedAnchor sellTemplate,
        IReadOnlyList<LinearStageInfo> stages,
        int chainCount,
        double rawRatePerChain,
        List<MachineInstance> chainHeads,
        List<TransportRoute> directLinks)
    {
        var bounds = baseSpace.OverallBounds;
        var sellSize = sellTemplate.UnrotatedSize;
        int totalChainLenX = stages.Sum(s => s.MachineDef.Size.X) + sellSize.X;
        int chainMaxZ = System.Math.Max(stages.Max(s => s.MachineDef.Size.Z), sellSize.Z);
        int chainHeight = System.Math.Max(sellSize.Y, stages.Max(stage => stage.MachineDef.Size.Y));
        int startX = bounds.Min.X + System.Math.Max(0, (bounds.Size.X - totalChainLenX) / 2);
        int pitchZ = chainMaxZ + 1;
        int totalZ = chainCount * chainMaxZ + (chainCount - 1);
        int startZ = bounds.Min.Z + System.Math.Max(0, (bounds.Size.Z - totalZ) / 2);
        var chainSize = new GridCoord3D(totalChainLenX, chainHeight, chainMaxZ);
        var stageRates = new double[stages.Count];
        double rate = rawRatePerChain;
        for (int i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            double cycles = System.Math.Min(stage.CyclesPerSec, rate / stage.Recipe.Inputs[stage.InputItemId]);
            rate = cycles * stage.OutputPerCycle;
            stageRates[i] = rate;
        }
        var positions = Enumerable.Range(0, chainCount)
            .Select(i => new GridCoord3D(startX, bounds.Min.Y, startZ + i * pitchZ)).ToArray();
        if (positions.Any(origin => !baseSpace.Contains(new BoundingBox3D(origin, chainSize))))
        {
            // O centro da caixa envolvente de uma plot irregular pode ficar fora do terreno.
            positions = SidePickupBusPlacer.DecomposeIntoDisjointBoxes(baseSpace)
                .Where(region => region.Size.X >= chainSize.X && region.Size.Y >= chainSize.Y)
                .SelectMany(region => Enumerable.Range(0, (region.Size.Z + 1) / pitchZ).Select(i =>
                    new GridCoord3D(region.Min.X + (region.Size.X - chainSize.X) / 2, region.Min.Y,
                        region.Min.Z + i * pitchZ)))
                .Where(origin => !baseSpace.IntersectsAnyAnchor(new BoundingBox3D(origin, chainSize)))
                .Take(chainCount).ToArray();
            if (positions.Length != chainCount) return false;
        }

        // Posiciona P1 -> ... -> Pk -> SellZone com a saída voltada para Oeste.
        for (int ci = 0; ci < chainCount; ci++)
        {
            var (curX, y, curZ) = positions[ci];
            var sellOrigin = new GridCoord3D(curX, y, curZ + (chainMaxZ - sellSize.Z) / 2);
            string sellId = anchors.Count == 0 ? sellTemplate.InstanceId : $"{sellTemplate.InstanceId}#auto{anchors.Count + 1}";
            var sell = sellTemplate.WithIdentityAndPlacement(sellId, $"{sellTemplate.DisplayName} #{anchors.Count + 1}", sellOrigin, newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(sell.Bounds) || anchors.Any(a => a.Bounds.Intersects(sell.Bounds)))
                return false;
            anchors.Add(sell);
            AddBoxCells(blocked, sell.Bounds);
            curX += sellSize.X;

            // Encaixa de Pk até P1 voltados para Oeste (rot=2), alinhando a saída com a entrada da próxima peça.
            IPlaceable downstream = sell;
            MachineInstance? prevMachine = null;
            for (int si = stages.Count - 1; si >= 0; si--)
            {
                var st = stages[si];
                var item = catalog.Items[st.OutputItemId];
                string? requiredPort = st.Recipe.GetOutputPort(item.Id, item.Tags);
                int rot = 2;
                var mSize = GridTransform.RotateSizeY(st.MachineDef.Size, rot);
                int mz = curZ + (chainMaxZ - mSize.Z) / 2;

                // Ajusta Z em [-2..+2] para garantir acoplamento direto face-a-face sempre que possível.
                MachineInstance? chosen = null;
                WorldPort srcOut = default, dstIn = default;
                foreach (int dz in new[] { 0, -1, 1, -2, 2 })
                {
                    var cand = new MachineInstance($"{st.Alloc.RecipeId}#{ci + 1}", st.MachineDef,
                        new GridCoord3D(curX, y, mz + dz), rot, st.Alloc.RecipeId);
                    if (!baseSpace.Contains(cand.Bounds) || anchors.Any(a => a.Bounds.Intersects(cand.Bounds)) ||
                        layout.Placeables.Values.Any(p => p.Bounds.Intersects(cand.Bounds)))
                        continue;

                    var ports = cand.GetExternalPorts();
                    var ordered = requiredPort is null && st.MachineDef.OutputPriority.Count > 0
                        ? TransportTopology.OrderMachineOutputs(layout, cand, ports)
                        : ports;
                    var outs = ordered
                        .Where(p => (requiredPort is null || p.Definition.Id == requiredPort) &&
                            p.Definition.AllowsItem(PortDirection.Output, item.ChannelId, item.Id, item.Tags));
                    var ins = (prevMachine is not null ? prevMachine.GetExternalPorts() : ((FixedAnchor)downstream).GetExternalPorts())
                        .Where(p => p.Definition.AllowsItem(PortDirection.Input, item.ChannelId, item.Id, item.Tags)).ToArray();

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
                AddBoxCells(blocked, chosen.Bounds);
                if (!instancesByRecipe.TryGetValue(st.Alloc.RecipeId, out var list))
                    instancesByRecipe[st.Alloc.RecipeId] = list = [];
                list.Add(chosen);

                directLinks.Add(new TransportRoute(
                    netId: $"direct-{chosen.InstanceId}-{st.OutputItemId}",
                    itemId: st.OutputItemId,
                    channel: item.Channel,
                    requiredRatePerSecond: stageRates[si],
                    sourcePort: srcOut,
                    targetPort: dstIn,
                    cells: [],
                    totalCost: 0,
                    isDirectCoupling: true,
                    customChannelId: item.CustomChannelId));

                prevMachine = chosen;
                downstream = chosen;
                curX += mSize.X;
            }

            if (prevMachine is null) return false;
            chainHeads.Add(prevMachine);
        }

        return true;
    }

    internal static List<(ExtractorBayGroup Group, List<ExtractorSlot> Slots)> SelectSlotsForTarget(
        IReadOnlyList<ExtractorBayGroup> groups, int targetCount)
    {
        var result = new List<(ExtractorBayGroup, List<ExtractorSlot>)>();
        int remaining = targetCount;
        foreach (var g in groups.OrderBy(g => g.IsStaggeredPerimeter ? 1 : 0).ThenBy(g => g.DeckIndex).ThenBy(g => g.RegionIndex))
        {
            if (remaining <= 0) break;
            var take = g.Slots.Take(remaining).ToList();
            if (take.Count == 0) continue;
            result.Add((g, take));
            remaining -= take.Count;
        }
        return result;
    }

    internal static (List<(RecipeAllocation Alloc, MachineDef Def)> Extractors, List<LinearStageInfo> Stages, string RawItem, string SoldItem)?
        TryExtractLinearChain(FactoryCatalog catalog, ProductionPlan plan, IReadOnlySet<string>? allowedRecipeIds)
    {
        var active = plan.Allocations.Where(a => a.RoundedMachines > 0).ToArray();
        if (active.Length < 2) return null;

        var extAllocs = new List<(RecipeAllocation Alloc, MachineDef Def)>();
        var procAllocs = new List<RecipeAllocation>();
        foreach (var a in active)
        {
            if (allowedRecipeIds is not null && !allowedRecipeIds.Contains(a.RecipeId)) return null;
            if (!catalog.Recipes.TryGetValue(a.RecipeId, out var r) ||
                !catalog.Machines.TryGetValue(a.MachineId, out var m))
                return null;
            if (r.IsExtractionRecipe) extAllocs.Add((a, m));
            else procAllocs.Add(a);
        }
        if (extAllocs.Count == 0 || procAllocs.Count == 0) return null;

        // Todos os extratores devem produzir o mesmo item bruto.
        var rawItems = extAllocs.SelectMany(e => catalog.Recipes[e.Alloc.RecipeId].Outputs.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (rawItems.Length != 1) return null;
        string rawItem = rawItems[0];

        // Os estágios de processamento precisam formar uma única cadeia linear 1-entrada -> 1-saída.
        var stages = new List<LinearStageInfo>();
        string currentItem = rawItem;
        var remaining = new HashSet<string>(procAllocs.Select(a => a.RecipeId), StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            var next = procAllocs.FirstOrDefault(a =>
                remaining.Contains(a.RecipeId) &&
                catalog.Recipes[a.RecipeId].Inputs.Count == 1 &&
                catalog.Recipes[a.RecipeId].Outputs.Count == 1 &&
                catalog.Recipes[a.RecipeId].Inputs.ContainsKey(currentItem));
            if (next is null) return null;
            remaining.Remove(next.RecipeId);
            var rec = catalog.Recipes[next.RecipeId];
            var md = catalog.Machines[next.MachineId];
            string outItem = rec.Outputs.Keys.Single();
            double outQty = rec.Outputs[outItem];
            stages.Add(new LinearStageInfo(next, rec, md, currentItem, outItem, outQty, rec.CyclesPerSecond(md, 1)));
            currentItem = outItem;
        }

        if (plan.TargetRates is { Count: > 0 } && !plan.TargetRates.ContainsKey(currentItem))
            return null;

        return (extAllocs, stages, rawItem, currentItem);
    }

    internal static bool TrySelectTransportPieces(
        IReadOnlyList<TransportPieceDef> pieces,
        string channelId,
        out TransportPieceDef flatBelt,
        out TransportPieceDef belt1,
        out TransportPieceDef? stackPacer)
    {
        flatBelt = null!;
        belt1 = null!;
        stackPacer = null;

        var candidate = pieces
            .Where(p => p.ChannelId == channelId && p.IsFlatHorizontal && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } && p.BeltInputs.Count > 0)
            .OrderBy(p => p.SweptLocalCells.Count)
            .FirstOrDefault();
        if (candidate is null) return false;
        flatBelt = candidate;
        belt1 = candidate;
        int beltWidth = SpanAlong(candidate.SweptLocalCells, axisX: false);

        stackPacer = pieces
            .Where(p => p.ChannelId == candidate.ChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize > 1 && p.Connections is { Outputs.Count: > 0 } &&
                        SpanAlong(p.SweptLocalCells, axisX: false) == beltWidth)
            .OrderBy(p => p.SweptLocalCells.Count)
            .ThenBy(p => p.RoutingCost)
            .FirstOrDefault();
        return true;
    }

    internal static bool CanExtractorDropOne(FactoryLayout layout, MachineDef extDef)
    {
        if (FactoryRuleEvaluator.RequiresAdjacentInput(layout, extDef.Id, Direction3D.East, extDef.Tags) ||
            FactoryRuleEvaluator.RequiresAdjacentInput(layout, extDef.Id, Direction3D.West, extDef.Tags) ||
            FactoryRuleEvaluator.RequiresAdjacentInput(layout, extDef.Id, Direction3D.North, extDef.Tags) ||
            FactoryRuleEvaluator.RequiresAdjacentInput(layout, extDef.Id, Direction3D.South, extDef.Tags))
            return false;

        var outPort = extDef.Ports.FirstOrDefault(p => p.Direction != PortDirection.Input);
        if (outPort is null) return false;
        var rules = FactoryRuleEvaluator.GetDropSightRules(layout, extDef.Id, outPort.Face, outPort.MaxDropSightHeight, extDef.Tags);
        int? sight = rules is null ? outPort.MaxDropSightHeight : rules.SearchHeight;
        return sight is null || sight >= 1;
    }

    internal static int? GetPerimeterHeight(BoundingBox3D bounds, int firstDeckY, int deckCount, bool allowDropOne)
    {
        // Num único andar, manter a fileira lateral na mesma altura libera espaço para retornar sob a esteira.
        int height = deckCount == 1 ? firstDeckY : firstDeckY - 1;
        return allowDropOne && height > bounds.Min.Y ? height : null;
    }

    private static ProductionPlan RebuildPlan(
        FactoryCatalog catalog,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        LayeredChainGeometry geom,
        int extCount)
    {
        var allocs = new List<RecipeAllocation>();
        var exactByM = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var roundByM = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        double available = extCount * geom.ExtractorUnitRatePerSecond;
        var processingCycles = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in geom.Stages)
        {
            double cycles = System.Math.Min(instancesByRecipe[stage.Recipe.Id].Count * stage.CyclesPerSec,
                available / stage.Recipe.Inputs[stage.InputItemId]);
            processingCycles.Add(stage.Recipe.Id, cycles);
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
        return new ProductionPlan(ProductionSolveStatus.Optimal, "Cadeia linear em camadas", 0, allocs,
            exactByM, roundByM, empty, empty, flows, 0, 0, 0, targetRates: targets);
    }

    internal static bool IsBoxFree(FactoryLayout layout, BoundingBox3D box, HashSet<GridCoord3D> locked)
    {
        if (!layout.Space.Contains(box) || layout.Space.IntersectsAnyAnchor(box))
            return false;
        for (int y = box.Min.Y; y < box.MaxExclusive.Y; y++)
            for (int z = box.Min.Z; z < box.MaxExclusive.Z; z++)
                for (int x = box.Min.X; x < box.MaxExclusive.X; x++)
                {
                    var c = new GridCoord3D(x, y, z);
                    if (locked.Contains(c) || layout.IsCellOccupiedByPlaceable(c))
                        return false;
                }
        return true;
    }

    internal static bool IsValidPlaceable(MachineInstance inst, FactoryLayout layout)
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

    internal static void AddBoxCells(HashSet<GridCoord3D> set, BoundingBox3D box)
    {
        for (int y = box.Min.Y; y < box.MaxExclusive.Y; y++)
            for (int z = box.Min.Z; z < box.MaxExclusive.Z; z++)
                for (int x = box.Min.X; x < box.MaxExclusive.X; x++)
                    set.Add(new GridCoord3D(x, y, z));
    }

    internal static int SpanAlong(IReadOnlyList<GridCoord3D> cells, bool axisX) =>
        axisX
            ? cells.Max(c => c.X) - cells.Min(c => c.X) + 1
            : cells.Max(c => c.Z) - cells.Min(c => c.Z) + 1;
}
