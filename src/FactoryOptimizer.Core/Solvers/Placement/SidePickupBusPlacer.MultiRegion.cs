using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

internal static partial class SidePickupBusPlacer
{
    /// <summary>
    /// Analisa topologias de barramento duplo em espaços multi-região (ex.: plots em L ou múltiplos blocos contíguos).
    /// Prioriza a estratégia densa com zonas de venda compartilhadas e oferece decomposição multi-tile como fallback.
    /// </summary>
    internal static IReadOnlyList<SidePickupBusGeometry> TryAnalyzeMultiRegionGeometries(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null,
        bool includeExperimentalDenseL = false)
    {
        if (buildSpace.Platforms.Count > 0)
            return [];

        var results = new List<SidePickupBusGeometry>();

        // Estratégia preferencial em L centralizado: 35 consumidoras no térreo, 1+2 ou 2+2 processadores e 90+90 extratoras.
        var centralL = TryBuildCentralLGeometry(catalog, probePlan, buildSpace, ruleset, routingOptions, allowedRecipeIds);
        if (centralL is not null)
            results.Add(centralL);

        // Estratégia preferencial em L centralizado com pós-processamento (49 pós, 29 duplos, 4 proc, 77+77 extratoras).
        var centralLPost = TryBuildCentralLPostGeometry(catalog, probePlan, buildSpace, ruleset, routingOptions, allowedRecipeIds);
        if (centralLPost is not null)
            results.Add(centralLPost);

        // Estratégia preferencial em L compacto: 2 conjuntos de processadores, baías puras sem buracos e zonas de venda compartilhadas.
        var unifiedL = TryBuildUnifiedLGeometry(catalog, probePlan, buildSpace, ruleset, routingOptions, allowedRecipeIds);
        if (unifiedL is not null)
            results.Add(unifiedL);

        // Estratégia B (experimental): plot em L com zonas de venda compartilhadas.
        // Mantida atrás de includeExperimentalDenseL até o roteamento multi-deck evitar o bloqueio de cânion entre extração e descida (~87s sem ganho sobre multi_tile).
        var lShape = includeExperimentalDenseL ? TryDetectDenseLShape(buildSpace) : null;
        if (lShape is { } shape)
        {
            var probeBox = new BoundingBox3D(shape.Bar.Min, new GridCoord3D(shape.Wing.Size.X, shape.Bar.Size.Y, shape.Bar.Size.Z));
            var topo = TryAnalyzeTopology(catalog, probePlan, buildSpace, ruleset, routingOptions,
                allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true);
            if (topo is not null && CanShareSellZoneOpposingFaces(topo.SellTemplate) &&
                HasRequiredLShapeDimensions(topo, shape))
            {
                // Bus 1W (25 pares) + Bus 1E (26 pares) + Bus 2 (26 pares) + Bus 3 (6 pares) = 83 pares, 35 consumidoras.
                // Bay 2 D1 mantém apenas 2 linhas ao Norte de Spine 1 (4 minas); o par #83 ocupa Bay 2 D2 linha 5.
                int extPerBay = 2 * topo.RowsPerBay;
                int barBays = shape.Bar.Size.X / topo.BayWidth;
                int wingBays = shape.Wing.Size.X / topo.BayWidth;
                int barDeck1Mines = (barBays - 1) * extPerBay + 4;
                int barDeck2Mines = barBays * extPerBay;
                int wingDeck1Mines = wingBays * extPerBay;
                int wingDeck2Mines = wingBays * extPerBay;
                int wingEastDeck2Mines = topo.RowsPerBay;
                int totalMineSlots = barDeck1Mines + wingDeck1Mines + barDeck2Mines + wingDeck2Mines + wingEastDeck2Mines;
                int maxPairs = totalMineSlots / 2;
                int colsHalf = shape.Wing.Size.X / topo.DC;
                int minCons = 3 * (2 * colsHalf) + 3;
                int maxCons = 3 * (2 * colsHalf) + colsHalf;

                results.Add(new SidePickupBusGeometry(
                    MinConsumers: minCons,
                    MaxConsumers: maxCons,
                    MaxExtPerChain: maxPairs,
                    MaxTotalExt: maxPairs * 2,
                    MaxTrunkItemRatePerSecond: topo.MaxTrunkItemRatePerSecond * 4,
                    ConsumerPrimaryRecipeId: topo.Consumer.PrimaryRecipe.Id,
                    ConsumerMirrorRecipeId: topo.Consumer.MirrorRecipe.Id,
                    ConsumerMachineId: topo.Consumer.MachineDef.Id,
                    Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
                    Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
                    Chain1PreRecipeId: topo.Chain1.PreAlloc?.RecipeId,
                    Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
                    Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
                    ZoneCount: 4,
                    Strategy: "dense_l",
                    RequiredFixedPerChain: 4));
            }
        }

        // As mesmas regiões permitem setores menores ou faixas adjacentes contínuas.
        var disjoint = DecomposeIntoDisjointBoxes(buildSpace);
        var partitions = new List<IReadOnlyList<BoundingBox3D>>();
        if (disjoint.Count > 1)
        {
            // Setores quase iguais podem compartilhar a mesma montagem mesmo com sobras na borda.
            var commonSize = new GridCoord3D(disjoint.Min(box => box.Size.X),
                disjoint.Min(box => box.Size.Y), disjoint.Min(box => box.Size.Z));
            if (disjoint.Any(box => box.Size != commonSize))
                partitions.Add(disjoint.Select(box => new BoundingBox3D(box.Min, commonSize)).ToArray());
            partitions.Add(disjoint);
        }
        if (disjoint.Count == 1 && disjoint[0].Size.X >= 48 && disjoint[0].Size.Z >= 48)
        {
            var grid2x2 = SplitRegion2D(disjoint[0], 2, 2);
            if (grid2x2.Length > 0 && partitions.All(existing => !existing.SequenceEqual(grid2x2)))
                partitions.Add(grid2x2);
        }
        foreach (bool alongX in new[] { true, false })
        {
            IReadOnlyList<BoundingBox3D> alternative = disjoint.Count > 1
                ? DecomposeIntoHorizontalBands(disjoint, alongX)
                : SplitRegion(disjoint[0], alongX);
            if (alternative.Count > 0 && partitions.All(existing => !existing.SequenceEqual(alternative)))
                partitions.Add(alternative);
        }
        foreach (var partition in partitions)
        foreach (bool compact in new[] { false, true })
        {
            if (partition.Where((box, i) => partition.Skip(i + 1).Any(box.Intersects)).Any()) continue;
            var usable = partition.Select(box => (Box: box, Topology: TryAnalyzeTopology(catalog, probePlan, SectorSpace(buildSpace, box), ruleset, routingOptions,
                    allowedRecipeIds, enforcePlanCounts: false, plotOverride: box, allowMultiRegion: true,
                    compactCorridor: compact)))
                .Where(sector => sector.Topology is not null)
                .ToArray();
            if (usable.Length != 0)
            {
                var sample = usable[0].Topology!;
                int minCons = usable.Sum(t => t.Topology!.GroundCap);
                int maxCons = minCons + (compact ? 0 : usable.Length);
                int maxExtPerChain = usable.Sum(t => t.Topology!.ExtPerDeckBay + t.Topology.ExtPerEastCol);
                int maxTotalExt = usable.Sum(t => 2 * t.Topology!.ExtPerDeckBay + t.Topology.ExtPerEastCol);
                double maxRate = usable.Sum(t => t.Topology!.MaxTrunkItemRatePerSecond);
                var bounds = usable.Select(sector => sector.Box).ToArray();
                var strategy = compact ? "compact_tiles" : "multi_tile";
                if (results.Any(result => result.Strategy == strategy && result.SectorBounds?.SequenceEqual(bounds) == true))
                    continue;

                results.Add(new SidePickupBusGeometry(
                    MinConsumers: minCons,
                    MaxConsumers: maxCons,
                    MaxExtPerChain: maxExtPerChain,
                    MaxTotalExt: maxTotalExt,
                    MaxTrunkItemRatePerSecond: maxRate,
                    ConsumerPrimaryRecipeId: sample.Consumer.PrimaryRecipe.Id,
                    ConsumerMirrorRecipeId: sample.Consumer.MirrorRecipe.Id,
                    ConsumerMachineId: sample.Consumer.MachineDef.Id,
                    Chain0FinalRecipeId: sample.Chain0.FinalAlloc.RecipeId,
                    Chain1FinalRecipeId: sample.Chain1.FinalAlloc.RecipeId,
                    Chain1PreRecipeId: sample.Chain1.PreAlloc?.RecipeId,
                    Chain0ExtractorRecipeIds: sample.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
                    Chain1ExtractorRecipeIds: sample.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
                    ZoneCount: usable.Length,
                    Strategy: strategy,
                    RequiredFixedPerChain: usable.Length,
                    Chain0PreRecipeId: sample.Chain0.PreAlloc?.RecipeId,
                    SectorBounds: bounds,
                    Chain0PreRecipeIds: sample.Chain0.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
                    Chain1PreRecipeIds: sample.Chain1.PreStages.Select(s => s.Alloc.RecipeId).ToArray()));
            }
        }

        return results;
    }

    /// <summary>
    /// Constrói o barramento duplo multi-região conforme a estratégia selecionada (<c>dense_l</c> ou <c>multi_tile</c>).
    /// </summary>
    internal static SidePickupBusPlan? TryBuildMultiRegion(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        SidePickupBusGeometry geometry,
        IReadOnlySet<string>? allowedRecipeIds,
        Func<BuildSpace, IReadOnlyList<RecipeAllocation>, ProductionPlan?> planSector)
    {
        string strategy = geometry.Strategy;
        if (string.Equals(strategy, "central_l_post", StringComparison.OrdinalIgnoreCase))
            return TryBuildCentralLPostShape(catalog, plan, buildSpace, ruleset, placementOptions, routingOptions, allowedRecipeIds);

        if (string.Equals(strategy, "central_l", StringComparison.OrdinalIgnoreCase))
            return TryBuildCentralLShape(catalog, plan, buildSpace, ruleset, placementOptions, routingOptions, allowedRecipeIds);

        if (string.Equals(strategy, "unified_l", StringComparison.OrdinalIgnoreCase))
            return TryBuildUnifiedLShape(catalog, plan, buildSpace, ruleset, placementOptions, routingOptions, allowedRecipeIds);

        if (string.Equals(strategy, "dense_l", StringComparison.OrdinalIgnoreCase))
            return TryBuildDenseLShape(catalog, plan, buildSpace, ruleset, placementOptions, routingOptions, allowedRecipeIds);

        bool compactCorridor = string.Equals(strategy, "compact_tiles", StringComparison.OrdinalIgnoreCase);
        if (compactCorridor || string.Equals(strategy, "multi_tile", StringComparison.OrdinalIgnoreCase))
            return TryBuildMultiTile(catalog, plan, buildSpace, ruleset, placementOptions, routingOptions, allowedRecipeIds,
                compactCorridor, geometry.SectorBounds ?? [], planSector);

        return null;
    }

    private readonly record struct LShapeGeometry(BoundingBox3D Bar, BoundingBox3D Wing);

    /// <summary>
    /// Reconhece genericamente um terreno em L composto por uma barra Norte (2× largura) e uma asa SW adjacente em Z.
    /// </summary>
    private static LShapeGeometry? TryDetectDenseLShape(BuildSpace buildSpace)
    {
        var merged = DecomposeIntoHorizontalBands(DecomposeIntoDisjointBoxes(buildSpace));
        if (merged.Count != 2) return null;

        var bar = merged.OrderByDescending(b => b.Size.X).First();
        var wing = merged.OrderBy(b => b.Size.X).First();
        if (bar.Min.Y != wing.Min.Y || bar.Size.Y != wing.Size.Y) return null;
        // Barra ao Norte e asa Oeste adjacente ao Sul (padrão NW+NE+SW).
        if (bar.MaxExclusive.Z != wing.Min.Z) return null;
        if (wing.Min.X != bar.Min.X) return null;
        if (bar.Size.X != wing.Size.X * 2 || bar.Size.Z != wing.Size.Z) return null;
        return new LShapeGeometry(bar, wing);
    }

    private static bool CanShareSellZoneOpposingFaces(FixedAnchor sellTemplate)
    {
        var probe = sellTemplate.WithPlacement(GridCoord3D.Zero, newRotationQuarterTurns: 0);
        var ports = probe.GetExternalPorts();
        bool hasNorth = ports.Any(p => p.WorldFace == Direction3D.North && p.Definition.Direction != PortDirection.Output);
        bool hasSouth = ports.Any(p => p.WorldFace == Direction3D.South && p.Definition.Direction != PortDirection.Output);
        return hasNorth && hasSouth;
    }

    private static bool HasRequiredLShapeDimensions(BusTopology topo, LShapeGeometry shape)
    {
        if (topo.Chain0.PreStages.Count > 1 || topo.Chain1.PreStages.Count != 1 || topo.Chain1.PreDef is null) return false;
        int wingW = shape.Wing.Size.X;
        int tileZ = shape.Bar.Size.Z;
        if (wingW < 2 * topo.BayWidth + topo.DC) return false;
        if (topo.DC != topo.WC || topo.ExtW != topo.ExtD || topo.DeckCount < 2) return false;
        // Térreo do L requer: 3*sellDepth + 5*wC + 5*corrDepth + 3*beltWidth <= 2*tileZ (ex.: 9+30+15+6 = 60 exact!).
        int groundZNeeded = 3 * topo.SellDepth + 5 * topo.WC + 5 * topo.CorrDepth + 3 * topo.BeltWidth;
        if (groundZNeeded > shape.Bar.Size.Z + shape.Wing.Size.Z) return false;
        if (topo.TotalZ > tileZ) return false;
        return topo.RowsPerBay >= 4;
    }

    private static SidePickupBusPlan? TryBuildDenseLShape(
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
        if (topo is null || !CanShareSellZoneOpposingFaces(topo.SellTemplate) ||
            !HasRequiredLShapeDimensions(topo, shape.Value))
            return null;

        int groundY = bar.Min.Y;
        int deck1Y = groundY + topo.HC;
        int deck2Y = deck1Y + topo.ExtH;
        int dC = topo.DC, wC = topo.WC, sellDepth = topo.SellDepth, corrDepth = topo.CorrDepth, beltW = topo.BeltWidth;
        int extW = topo.ExtW, extD = topo.ExtD, bayW = topo.BayWidth, rowsPerBay = topo.RowsPerBay;
        int colsHalf = wing.Size.X / dC; // 5 colunas em 30m.
        int sellOffsetX = (dC - topo.SellTemplate.UnrotatedSize.X) / 2;

        // Zonas do térreo (topo = Norte -Z): 5 fileiras de consumidoras, 3 fileiras de SellZones (2 compartilhadas!).
        int sell0Z = bar.Min.Z;
        int row0Z = sell0Z + sellDepth;
        int spine1ZMin = row0Z + wC + corrDepth;
        int spine1ZMax = spine1ZMin + beltW - 1;
        int row1Z = spine1ZMax + 1 + corrDepth;
        int sell1Z = row1Z + wC;
        int row2Z = sell1Z + sellDepth;
        int spine2ZMin = row2Z + wC + corrDepth;
        int spine2ZMax = spine2ZMin + beltW - 1;
        int row3Z = spine2ZMax + 1 + corrDepth;
        int sell2Z = row3Z + wC;
        int row4Z = sell2Z + sellDepth;
        int spine3ZMin = row4Z + wC + corrDepth;
        int spine3ZMax = spine3ZMin + beltW - 1;
        if (spine3ZMax >= wing.MaxExclusive.Z) return null;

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
        bool TryAddSellZone(GridCoord3D origin)
        {
            string sellId = sellCounter == 0 ? topo.SellTemplate.InstanceId : $"{topo.SellTemplate.InstanceId}#auto{sellCounter + 1}";
            string sellName = sellCounter == 0 ? topo.SellTemplate.DisplayName : $"{topo.SellTemplate.DisplayName} #{sellCounter + 1}";
            sellCounter++;
            var anchor = topo.SellTemplate.WithIdentityAndPlacement(sellId, sellName, origin, newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(anchor.Bounds) ||
                anchors.Any(a => a.Bounds.Intersects(anchor.Bounds)) ||
                layout.Placeables.Values.Any(p => p.Bounds.Intersects(anchor.Bounds)))
                return false;
            anchors.Add(anchor);
            return true;
        }

        // SellZones: Row 0 (10x), Row 1 (10x, West 5x compartilhadas!), Row 2 (5x compartilhadas!).
        for (int c = 0; c < colsHalf * 2; c++)
        {
            if (!TryAddSellZone(new GridCoord3D(bar.Min.X + c * dC + sellOffsetX, groundY, sell0Z))) return null;
            if (!TryAddSellZone(new GridCoord3D(bar.Min.X + c * dC + sellOffsetX, groundY, sell1Z))) return null;
        }
        for (int c = 0; c < colsHalf; c++)
            if (!TryAddSellZone(new GridCoord3D(wing.Min.X + c * dC + sellOffsetX, groundY, sell2Z))) return null;

        int consBudget = topo.Consumer.TotalCount;
        int bus3ConsTarget = System.Math.Clamp(consBudget - 3 * (2 * colsHalf), 3, colsHalf);
        if (3 * (2 * colsHalf) + bus3ConsTarget != consBudget)
            return null;

        var consumerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int NextConsumerIdx(string rId)
        {
            int next = consumerCounts.GetValueOrDefault(rId) + 1;
            consumerCounts[rId] = next;
            return next;
        }

        MachineInstance? AddConsumer(RecipeDef rec, int x, int z, int rot)
        {
            var inst = new MachineInstance($"{rec.Id}#{NextConsumerIdx(rec.Id)}", topo.Consumer.MachineDef,
                new GridCoord3D(x, groundY, z), rot, rec.Id);
            return TryAddMachine(inst, rec.Id) ? inst : null;
        }

        var recA = topo.RecA;
        var recB = topo.RecB;
        int westX = bar.Min.X;
        int eastX = bar.Min.X + wing.Size.X;

        // Zone 0 (Bus 1W, West-going): Norte = recA (rot=3), Sul = recB (rot=1) exceto S0 em X=westX (recA).
        MachineInstance? s0Zone0 = null;
        for (int c = 0; c < colsHalf; c++)
        {
            int x = westX + c * dC;
            if (AddConsumer(recA, x, row0Z, 3) is null) return null;
            var s = AddConsumer(c == 0 ? recA : recB, x, row1Z, 1);
            if (s is null) return null;
            if (c == 0) s0Zone0 = s;
        }

        // Zone 1 (Bus 1E, East-going): espelho X exato de Bus 1W!
        // Norte (rot=3) = recB (item0 em x+0..1, item1 em x+4..5).
        // Sul (rot=1) = recA (exceto cauda Leste X=eastX+(colsHalf-1)*dC que usa recB -> item0 em x+4..5!).
        MachineInstance? s0Zone1 = null;
        for (int c = 0; c < colsHalf; c++)
        {
            int x = eastX + c * dC;
            if (AddConsumer(recB, x, row0Z, 3) is null) return null;
            var s = AddConsumer(c == colsHalf - 1 ? recB : recA, x, row1Z, 1);
            if (s is null) return null;
            if (c == colsHalf - 1) s0Zone1 = s;
        }

        // Zone 2 (Bus 2, West-going): Norte = recA (rot=3), Sul = recB (rot=1) exceto S0 em X=westX (recA).
        MachineInstance? s0Zone2 = null;
        for (int c = 0; c < colsHalf; c++)
        {
            int x = westX + c * dC;
            if (AddConsumer(recA, x, row2Z, 3) is null) return null;
            var s = AddConsumer(c == 0 ? recA : recB, x, row3Z, 1);
            if (s is null) return null;
            if (c == 0) s0Zone2 = s;
        }

        // Zone 3 (Bus 3, West-going, lado único Norte): recB coloca item0 em x+0..1 e item1 em x+4..5!
        MachineInstance? n0Zone3 = null;
        for (int c = 0; c < bus3ConsTarget; c++)
        {
            int x = westX + c * dC;
            var n = AddConsumer(recB, x, row4Z, 3);
            if (n is null) return null;
            if (c == 0) n0Zone3 = n;
        }

        if (s0Zone0 is null || s0Zone1 is null || s0Zone2 is null || n0Zone3 is null) return null;

        // Atualiza âncoras antes de posicionar máquinas elevadas.
        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // Processadores das 4 zonas: todos em Deck 1 (Y=4..8), f0/f1 apontando para Norte nas zonas 0..2
        // e para Sul na zona 3; pre1 acoplado diretamente a f1 nas zonas 0..2 e plano em Y=6 na zona 3.
        var final0Size = GridTransform.RotateSizeY(topo.Chain0.FinalDef.Size, 1);
        var final1Size = GridTransform.RotateSizeY(topo.Chain1.FinalDef.Size, 1);
        int preDefH = topo.Chain1.PreDef!.Size.Y;
        if (deck1Y + final0Size.Y + 1 + preDefH > deck2Y) return null;
        int stackLen = topo.StackPacer is null ? 0 : topo.StackLen;
        int pacerGap = topo.StackPacer is not null && topo.StackW == beltW ? stackLen + 1 : 0;
        int pacerGapMin = topo.StackPacer is not null && topo.StackW == beltW ? stackLen : 0;

        MachineInstance? TryCreateDirectCoupledPre(
            string id,
            MachineDef preDef,
            int preRot,
            MachineInstance targetFinal,
            string preRecipeId,
            int bandMinX,
            int bandMaxExclX)
        {
            var preSize = GridTransform.RotateSizeY(preDef.Size, preRot);
            int y = targetFinal.Origin.Y;
            var targetInputs = targetFinal.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output)
                .ToArray();
            var zCandidates = new[]
            {
                targetFinal.Bounds.MaxExclusive.Z,
                targetFinal.Bounds.Min.Z - preSize.Z
            };
            MachineInstance? best = null;
            int bestMatches = 0;
            foreach (int z in zCandidates)
            {
                for (int x = bandMinX; x + preSize.X <= bandMaxExclX; x++)
                {
                    var cand = new MachineInstance(id, preDef, new GridCoord3D(x, y, z), preRot, preRecipeId);
                    if (!IsValidPlaceable(cand, layout)) continue;
                    int matches = cand.GetExternalPorts()
                        .Where(p => p.Definition.Direction != PortDirection.Input)
                        .Count(op => targetInputs.Any(ip => op.IsDirectlyConnectedTo(ip)));
                    if (matches > bestMatches)
                    {
                        bestMatches = matches;
                        best = cand;
                    }
                }
            }
            return best;
        }

        int preXOffset = eastX - dC; // 24.
        // Zone 0 (Bus 1W, lado Sul de Spine 1, rot=3 apontando para Norte).
        var f0_0 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#1", topo.Chain0.FinalDef,
            new GridCoord3D(eastX - final0Size.X, deck1Y, spine1ZMax + 1 + pacerGap), 3, topo.Chain0.FinalAlloc.RecipeId);
        var f1_0 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#1", topo.Chain1.FinalDef,
            new GridCoord3D(eastX - final1Size.X, deck1Y + final0Size.Y, spine1ZMax + 1 + pacerGap), 3, topo.Chain1.FinalAlloc.RecipeId);
        var p1_0 = TryCreateDirectCoupledPre($"{topo.Chain1.PreAlloc!.RecipeId}#1", topo.Chain1.PreDef,
            3, f1_0, topo.Chain1.PreAlloc.RecipeId, eastX - dC, eastX);
        // Zone 1 (Bus 1E, lado Sul de Spine 1, rot=3 apontando para Norte; deixa X=30..31 aberto em Y=6..8).
        var f0_1 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#2", topo.Chain0.FinalDef,
            new GridCoord3D(eastX, deck1Y, spine1ZMax + 1 + pacerGap), 3, topo.Chain0.FinalAlloc.RecipeId);
        var f1_1 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#2", topo.Chain1.FinalDef,
            new GridCoord3D(eastX + dC - final1Size.X, deck1Y + final0Size.Y, spine1ZMax + 1 + pacerGap), 3, topo.Chain1.FinalAlloc.RecipeId);
        var p1_1 = TryCreateDirectCoupledPre($"{topo.Chain1.PreAlloc.RecipeId}#2", topo.Chain1.PreDef,
            3, f1_1, topo.Chain1.PreAlloc.RecipeId, eastX, eastX + dC);
        // Zone 2 (Bus 2, SW East Bay, rot=3 apontando para Norte).
        var f0_2 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#3", topo.Chain0.FinalDef,
            new GridCoord3D(eastX - final0Size.X, deck1Y, spine2ZMax + 1 + pacerGapMin), 3, topo.Chain0.FinalAlloc.RecipeId);
        var f1_2 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#3", topo.Chain1.FinalDef,
            new GridCoord3D(eastX - final1Size.X, deck1Y + final0Size.Y, spine2ZMax + 1 + pacerGapMin), 3, topo.Chain1.FinalAlloc.RecipeId);
        var p1_2 = TryCreateDirectCoupledPre($"{topo.Chain1.PreAlloc.RecipeId}#3", topo.Chain1.PreDef,
            3, f1_2, topo.Chain1.PreAlloc.RecipeId, eastX - dC, eastX);
        // Zone 3 (Bus 3, SW East Bay, rot=1 apontando para Sul; pre1 plano em Y=7 sob minas de z3).
        var f0_3 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#4", topo.Chain0.FinalDef,
            new GridCoord3D(eastX - final0Size.X, deck1Y, row4Z), 1, topo.Chain0.FinalAlloc.RecipeId);
        var f1_3 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#4", topo.Chain1.FinalDef,
            new GridCoord3D(eastX - final1Size.X, deck1Y + final0Size.Y, spine3ZMin - final1Size.Z - pacerGapMin), 1, topo.Chain1.FinalAlloc.RecipeId);
        var p1_3 = new MachineInstance($"{topo.Chain1.PreAlloc.RecipeId}#4", topo.Chain1.PreDef,
            new GridCoord3D(eastX - final1Size.X, deck1Y + final0Size.Y + 1, wing.Min.Z), 1, topo.Chain1.PreAlloc.RecipeId);

        if (p1_0 is null || p1_1 is null || p1_2 is null) return null;

        if (!TryAddMachine(f0_0, topo.Chain0.FinalAlloc.RecipeId) ||
            !TryAddMachine(f1_0, topo.Chain1.FinalAlloc.RecipeId) ||
            !TryAddMachine(p1_0, topo.Chain1.PreAlloc.RecipeId) ||
            !TryAddMachine(f0_1, topo.Chain0.FinalAlloc.RecipeId) ||
            !TryAddMachine(f1_1, topo.Chain1.FinalAlloc.RecipeId) ||
            !TryAddMachine(p1_1, topo.Chain1.PreAlloc.RecipeId) ||
            !TryAddMachine(f0_2, topo.Chain0.FinalAlloc.RecipeId) ||
            !TryAddMachine(f1_2, topo.Chain1.FinalAlloc.RecipeId) ||
            !TryAddMachine(p1_2, topo.Chain1.PreAlloc.RecipeId) ||
            !TryAddMachine(f0_3, topo.Chain0.FinalAlloc.RecipeId) ||
            !TryAddMachine(f1_3, topo.Chain1.FinalAlloc.RecipeId) ||
            !TryAddMachine(p1_3, topo.Chain1.PreAlloc.RecipeId))
            return null;

        // Preenche extratores em ordem determinística por zona (100% balanceados em Deck 1 + Deck 2!).
        var extQueue0 = ExpandExtractors(topo.Chain0.Extractors);
        var extQueue1 = ExpandExtractors(topo.Chain1.Extractors);
        int ext0Counter = 0, ext1Counter = 0;
        var zoneExtIds = new[]
        {
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        };

        bool PlaceExtractor(int zoneIdx, Queue<(string RecipeId, MachineDef Def)> queue, bool isChain0,
            int x, int y, int z, int rot)
        {
            if (queue.Count == 0) return true;
            var item = queue.Dequeue();
            int idx = isChain0 ? ++ext0Counter : ++ext1Counter;
            string instId = $"{item.RecipeId}#{idx}";
            var inst = new MachineInstance(instId, item.Def, new GridCoord3D(x, y, z), rot, item.RecipeId);
            if (!TryAddMachine(inst, item.RecipeId)) return false;
            zoneExtIds[zoneIdx].Add(instId);
            return true;
        }

        bool PlaceFullBay(int zoneIdx, Queue<(string RecipeId, MachineDef Def)> queue, bool isChain0,
            int bayX, int y, int zStart, int rowCount)
        {
            for (int r = 0; r < rowCount && queue.Count > 0; r++)
            {
                int rz = zStart + r * extD;
                if (!PlaceExtractor(zoneIdx, queue, isChain0, bayX, y, rz, 0)) return false;
                if (!PlaceExtractor(zoneIdx, queue, isChain0, bayX + extW + beltW, y, rz, 2)) return false;
            }
            return true;
        }

        int bay2X = bar.Min.X + 2 * bayW;
        int wingEastColX = wing.MaxExclusive.X - extW;

        // Zone 0 (Bus 1W, 25 + 25 — 100% contígua na Barra Norte Z=0..29, sem cruzar a Asa SW):
        //   chain0: Bay 0 D1 (12) + Bay 1 D1 r0..4 (10) + Bay 2 D1 r1 (2) + Bay 2 D2 r5 W (1) = 25
        //   chain1: Bay 0 D2 (12) + Bay 1 D2 r0..4 (10) + Bay 2 D2 r1 (2) + Bay 2 D2 r5 E (1) = 25
        if (!PlaceFullBay(0, extQueue0, true, bar.Min.X + 0 * bayW, deck1Y, bar.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(0, extQueue0, true, bar.Min.X + 1 * bayW, deck1Y, bar.Min.Z, 5)) return null;
        if (!PlaceFullBay(0, extQueue0, true, bay2X, deck1Y, bar.Min.Z + 1 * extD, 1)) return null;
        if (!PlaceExtractor(0, extQueue0, true, bay2X, deck2Y, bar.Min.Z + 5 * extD, 0)) return null;
        if (!PlaceFullBay(0, extQueue1, false, bar.Min.X + 0 * bayW, deck2Y, bar.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(0, extQueue1, false, bar.Min.X + 1 * bayW, deck2Y, bar.Min.Z, 5)) return null;
        if (!PlaceFullBay(0, extQueue1, false, bay2X, deck2Y, bar.Min.Z + 1 * extD, 1)) return null;
        if (!PlaceExtractor(0, extQueue1, false, bay2X + extW + beltW, deck2Y, bar.Min.Z + 5 * extD, 2)) return null;

        // Zone 1 (Bus 1E, 26 + 26 — recebe Bay 2 linha 0 ao Norte, livre para sair para Bay 3):
        //   chain0: Bay 3 D1 (12) + Bay 4 D1 (12) + Bay 2 D1 r0 (2) = 26
        //   chain1: Bay 3 D2 (12) + Bay 4 D2 (12) + Bay 2 D2 r0 (2) = 26
        if (!PlaceFullBay(1, extQueue0, true, bar.Min.X + 3 * bayW, deck1Y, bar.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(1, extQueue0, true, bar.Min.X + 4 * bayW, deck1Y, bar.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(1, extQueue0, true, bay2X, deck1Y, bar.Min.Z + 0 * extD, 1)) return null;
        if (!PlaceFullBay(1, extQueue1, false, bar.Min.X + 3 * bayW, deck2Y, bar.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(1, extQueue1, false, bar.Min.X + 4 * bayW, deck2Y, bar.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(1, extQueue1, false, bay2X, deck2Y, bar.Min.Z + 0 * extD, 1)) return null;

        // Zone 2 (Bus 2, 26 + 26 — Wing East Col D2 fica imediatamente adjacente a f0_2):
        //   chain0: Bay 5 D1 (12) + Bay 6 D1 r0..2 (6) + Wing East Col D2 (6) + Bay 1 D1 r5 (2) = 26
        //   chain1: Bay 5 D2 (12) + Bay 6 D2 (12) + Bay 1 D2 r5 (2) = 26
        if (!PlaceFullBay(2, extQueue0, true, wing.Min.X + 0 * bayW, deck1Y, wing.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(2, extQueue0, true, wing.Min.X + 1 * bayW, deck1Y, wing.Min.Z, 3)) return null;
        for (int r = 0; r < rowsPerBay && extQueue0.Count > 0; r++)
            if (!PlaceExtractor(2, extQueue0, true, wingEastColX, deck2Y, wing.Min.Z + r * extD, 2)) return null;
        if (!PlaceFullBay(2, extQueue0, true, bar.Min.X + 1 * bayW, deck1Y, bar.Min.Z + 5 * extD, 1)) return null;
        if (!PlaceFullBay(2, extQueue1, false, wing.Min.X + 0 * bayW, deck2Y, wing.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(2, extQueue1, false, wing.Min.X + 1 * bayW, deck2Y, wing.Min.Z, rowsPerBay)) return null;
        if (!PlaceFullBay(2, extQueue1, false, bar.Min.X + 1 * bayW, deck2Y, bar.Min.Z + 5 * extD, 1)) return null;

        // Zone 3 (Bus 3, 6 + 6):
        //   chain0: Bay 6 D1 r3..5 (6) = 6
        //   chain1: Bay 2 D2 r2..4 (6) = 6
        if (!PlaceFullBay(3, extQueue0, true, wing.Min.X + 1 * bayW, deck1Y, wing.Min.Z + 3 * extD, 3)) return null;
        if (!PlaceFullBay(3, extQueue1, false, bay2X, deck2Y, bar.Min.Z + 2 * extD, 3)) return null;

        if (extQueue0.Count > 0 || extQueue1.Count > 0) return null;

        // Monta as especificações de tronco e zonas reservadas para os 4 barramentos duplos.
        string item0 = topo.Chain0.ItemId;
        string item1 = topo.Chain1.ItemId;
        var trunks = new List<SidePickupTrunkSpec>();
        var reserved = new List<BoundingBox3D>();

        bool TryAddZoneTrunks(int zIdx, int xMin, int xMaxExcl, int rowNZ, int rowSZ, int spineZMin, int spineZMax,
            Direction3D spineHeading, bool tailOnNorthRow, MachineInstance tailMachine, RecipeDef tailRecipe,
            MachineInstance final0, MachineInstance final1, Direction3D producerExitHeading, bool preferStackPacer)
        {
            var t0Ports = GetBufferPorts(tailMachine, item0, tailRecipe);
            var t1Ports = GetBufferPorts(tailMachine, item1, tailRecipe);
            if (t0Ports.Length == 0 || t1Ports.Length == 0) return false;
            string t0Buf = tailMachine.Definition.InputPaths[t0Ports[0].Definition.Id].BufferId!;
            string t1Buf = tailMachine.Definition.InputPaths[t1Ports[0].Definition.Id].BufferId!;

            bool west = spineHeading == Direction3D.West;
            int bayMinX = west ? xMaxExcl - dC : xMin;
            int bayMaxX = west ? xMaxExcl - 1 : xMin + dC - 1;
            int drop0X = west ? bayMaxX : bayMinX;
            int drop1X = west ? bayMinX : bayMaxX;
            int spine0End = west ? xMin + beltW : xMaxExcl - beltW - 1;
            int spine1End = west ? xMin + 1 : xMaxExcl - 2;
            int highDropStartX = west ? bayMinX + 2 : bayMaxX - 2;

            trunks.Add(new SidePickupTrunkSpec(
                item0, topo.Chain0.FinalAlloc.RecipeId, final0, groundY, spineZMin, spineZMax,
                drop0X, drop0X, spine0End, spineHeading, tailMachine, t0Buf, t0Ports, tailOnNorthRow,
                OverflowConsumer: null, OverflowBeltX: drop0X, OverflowBeltHeading: spineHeading,
                UpperDropY: deck1Y, UpperDropX: drop0X, UpperDropOnEast: west,
                HighStageProducerDropStart: null, HighStageProducerDropHeading: null,
                ProducerExitHeading: producerExitHeading, ZoneIndex: zIdx, PreferStackPacer: preferStackPacer));

            trunks.Add(new SidePickupTrunkSpec(
                item1, topo.Chain1.FinalAlloc.RecipeId, final1, groundY + 2, spineZMin, spineZMax,
                drop1X, drop1X, spine1End, spineHeading, tailMachine, t1Buf, t1Ports, tailOnNorthRow,
                OverflowConsumer: null, OverflowBeltX: drop1X + (west ? 1 : -1), OverflowBeltHeading: spineHeading,
                UpperDropY: deck1Y, UpperDropX: drop1X, UpperDropOnEast: !west,
                HighStageProducerDropStart: new GridCoord3D(highDropStartX, final1.Origin.Y, spineZMin),
                HighStageProducerDropHeading: spineHeading,
                ProducerExitHeading: producerExitHeading, ZoneIndex: zIdx, PreferStackPacer: preferStackPacer));

            // Reserva o corredor térreo do barramento (Y=0..hC-1) e apenas as faixas reais de saída/queda dos processadores.
            int corrZ0 = rowNZ + wC;
            int corrZ1 = tailOnNorthRow ? spineZMax + 1 : rowSZ;
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(xMin, groundY, corrZ0),
                new GridCoord3D(xMaxExcl - xMin, topo.HC, corrZ1 - corrZ0)));

            int f0OutMinX = final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
            int f1OutMinX = final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
            int sp0X0 = System.Math.Min(f0OutMinX, drop0X);
            int sp0X1 = System.Math.Max(f0OutMinX + beltW - 1, drop0X);
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(sp0X0, deck1Y, spineZMin),
                new GridCoord3D(sp0X1 - sp0X0 + 1, 1, beltW)));
            int sp1X0 = System.Math.Min(f1OutMinX, drop1X);
            int sp1X1 = System.Math.Max(f1OutMinX + beltW - 1, drop1X);
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(sp1X0, final1.Origin.Y, spineZMin),
                new GridCoord3D(sp1X1 - sp1X0 + 1, 1, beltW)));

            // Reserva apenas a faixa 2-wide de pacer/saída entre os processadores e a espinha.
            int exitZMin = producerExitHeading == Direction3D.South ? final0.Bounds.MaxExclusive.Z : spineZMax + 1;
            int exitZMaxExcl = producerExitHeading == Direction3D.South ? spineZMin : final0.Bounds.Min.Z;
            if (exitZMaxExcl > exitZMin)
            {
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(f0OutMinX, deck1Y, exitZMin),
                    new GridCoord3D(beltW, topo.StackPacer is not null && preferStackPacer ? topo.StackH : 1, exitZMaxExcl - exitZMin)));
            }
            int f1ExitZMin = producerExitHeading == Direction3D.South ? final1.Bounds.MaxExclusive.Z : spineZMax + 1;
            int f1ExitZMaxExcl = producerExitHeading == Direction3D.South ? spineZMin : final1.Bounds.Min.Z;
            if (f1ExitZMaxExcl > f1ExitZMin)
            {
                reserved.Add(new BoundingBox3D(
                    new GridCoord3D(f1OutMinX, final1.Origin.Y, f1ExitZMin),
                    new GridCoord3D(beltW, topo.StackPacer is not null && preferStackPacer ? topo.StackH : 1, f1ExitZMaxExcl - f1ExitZMin)));
            }
            return true;
        }

        if (!TryAddZoneTrunks(0, westX, eastX, row0Z, row1Z, spine1ZMin, spine1ZMax,
                Direction3D.West, false, s0Zone0, recA, f0_0, f1_0, Direction3D.North, preferStackPacer: true) ||
            !TryAddZoneTrunks(1, eastX, bar.MaxExclusive.X, row0Z, row1Z, spine1ZMin, spine1ZMax,
                Direction3D.East, false, s0Zone1, recB, f0_1, f1_1, Direction3D.North, preferStackPacer: true) ||
            !TryAddZoneTrunks(2, westX, eastX, row2Z, row3Z, spine2ZMin, spine2ZMax,
                Direction3D.West, false, s0Zone2, recA, f0_2, f1_2, Direction3D.North, preferStackPacer: true) ||
            !TryAddZoneTrunks(3, westX, eastX, row4Z, row4Z, spine3ZMin, spine3ZMax,
                Direction3D.West, true, n0Zone3, recB, f0_3, f1_3, Direction3D.South, preferStackPacer: bus3ConsTarget >= 5))
            return null;

        var supplyZones = new List<SidePickupSupplyZone>
        {
            new(0, new BoundingBox3D(bar.Min, new GridCoord3D(wing.Size.X + 6, bar.Size.Y, bar.Size.Z)),
                f0_0.InstanceId, f1_0.InstanceId, p1_0.InstanceId, zoneExtIds[0]),
            new(1, new BoundingBox3D(new GridCoord3D(eastX - 6, bar.Min.Y, bar.Min.Z), new GridCoord3D(wing.Size.X + 6, bar.Size.Y, bar.Size.Z)),
                f0_1.InstanceId, f1_1.InstanceId, p1_1.InstanceId, zoneExtIds[1]),
            new(2, new BoundingBox3D(new GridCoord3D(wing.Min.X, wing.Min.Y, bar.Min.Z + 25), new GridCoord3D(wing.Size.X + 6, wing.Size.Y, wing.Size.Z + 5)),
                f0_2.InstanceId, f1_2.InstanceId, p1_2.InstanceId, zoneExtIds[2]),
            new(3, buildSpace.OverallBounds,
                f0_3.InstanceId, f1_3.InstanceId, p1_3.InstanceId, zoneExtIds[3])
        };

        var effectivePlan = RebuildEffectivePlan(catalog, plan, instancesByRecipe, topo.Consumer, recA, recB);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, trunks, reserved, supplyZones);
    }

    private static SidePickupBusPlan? TryBuildMultiTile(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds,
        bool compactCorridor,
        IReadOnlyList<BoundingBox3D> tiles,
        Func<BuildSpace, IReadOnlyList<RecipeAllocation>, ProductionPlan?> planSector)
    {
        if (tiles.Count == 0) return null;

        var tileTopos = tiles
            .Select(t => TryAnalyzeTopology(catalog, plan, SectorSpace(buildSpace, t), ruleset, routingOptions,
                allowedRecipeIds, enforcePlanCounts: false, plotOverride: t, allowMultiRegion: true,
                compactCorridor: compactCorridor))
            .ToArray();
        if (tileTopos.Any(t => t is null)) return null;

        var sample = tileTopos[0]!;
        var capacities = tileTopos.Select(t => t!.GroundCap).ToArray();
        var sharedSlots = tileTopos.Select(t => 2 * t!.ExtPerDeckBay + t.ExtPerEastCol).ToArray();
        var individualSlots = tileTopos.Select(t => t!.ExtPerDeckBay + t.ExtPerEastCol).ToArray();

        int tileCount = tiles.Count;
        var baseSpace = buildSpace.WithoutAutoPlacedAnchors();
        var mergedLayout = new FactoryLayout(baseSpace, ruleset, placementOptions.Physics);
        var mergedAnchors = new List<FixedAnchor>(baseSpace.FixedAnchors);
        var mergedByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
        var mergedTrunks = new List<SidePickupTrunkSpec>();
        var mergedReserved = new List<BoundingBox3D>();
        var sectors = new List<SidePickupSector>();

        // Distribua pela capacidade de cada setor, inclusive quando as faixas têm larguras diferentes.
        int totalCons = sample.Consumer.TotalCount;
        int extraConsumers = totalCons - capacities.Sum();
        if (extraConsumers < 0 || extraConsumers > (compactCorridor ? 0 : tileCount)) return null;
        var ext0PerTile = SplitAllocations(sample.Chain0.Extractors, capacities, individualSlots, sharedSlots);
        var ext1PerTile = SplitAllocations(sample.Chain1.Extractors, capacities, individualSlots, sharedSlots);
        if (ext0PerTile is null || ext1PerTile is null) return null;
        var sellTemplate = sample.SellTemplate;

        for (int i = 0; i < tileCount; i++)
        {
            var tileBox = tiles[i];
            int tileCons = capacities[i] + (i < extraConsumers ? 1 : 0);
            var fixedInTile = baseSpace.FixedAnchors.Where(anchor => tileBox.Intersects(anchor.Bounds)).ToArray();
            if (fixedInTile.Any(anchor => !tileBox.Contains(anchor.Bounds))) return null;
            var tileSpace = SectorSpace(buildSpace, tileBox).WithReplacedAnchors(
                [.. fixedInTile, sellTemplate.WithPlacement(tileBox.Min + new GridCoord3D(tileBox.Size.X / 2, 0, tileBox.Size.Z / 2))]);
            var tileAllocs = new List<RecipeAllocation>
            {
                sample.Consumer.PrimaryAlloc with { RoundedMachines = tileCons },
                sample.Chain0.FinalAlloc with { RoundedMachines = 1 },
                sample.Chain1.FinalAlloc with { RoundedMachines = 1 }
            };
            foreach (var (preAlloc, _) in sample.Chain0.PreStages)
                tileAllocs.Add(preAlloc with { RoundedMachines = 1 });
            foreach (var (preAlloc, _) in sample.Chain1.PreStages)
                tileAllocs.Add(preAlloc with { RoundedMachines = 1 });
            foreach (var (a, _) in ext0PerTile[i]) if (a.RoundedMachines > 0) tileAllocs.Add(a);
            foreach (var (a, _) in ext1PerTile[i]) if (a.RoundedMachines > 0) tileAllocs.Add(a);

            // Cada setor tem seus próprios processadores. Dimensione entradas e saídas pelos recursos dele.
            var tileProdPlan = planSector(tileSpace, tileAllocs);
            if (tileProdPlan is null) return null;
            var tPlan = TryBuild(catalog, tileProdPlan, tileSpace, ruleset, placementOptions, routingOptions, allowedRecipeIds,
                compactCorridor: compactCorridor);
            if (tPlan is null || !tPlan.Placement.AllPlaced) return null;

            var machineMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var m in tPlan.Placement.Layout.Placeables.Values.OfType<MachineInstance>())
            {
                string newId = i == 0 ? m.InstanceId : $"t{i}_{m.InstanceId}";
                machineMap[m.InstanceId] = newId;
                var clone = new MachineInstance(newId, m.Definition, m.Origin, m.RotationQuarterTurns,
                    m.AssignedRecipeIds.FirstOrDefault(),
                    m.AssignedRecipeIds.Count > 1 ? m.AssignedRecipeIds.Skip(1) : null);
                mergedLayout.AddPlaceable(clone);
                foreach (var rId in m.AssignedRecipeIds)
                {
                    if (!mergedByRecipe.TryGetValue(rId, out var list))
                    {
                        list = [];
                        mergedByRecipe[rId] = list;
                    }
                    list.Add(clone);
                }
            }

            foreach (var a in tPlan.Placement.Layout.Space.FixedAnchors)
            {
                if (!a.IsAutoPlaced) continue;
                string newId = i == 0 ? a.InstanceId : $"t{i}_{a.InstanceId}";
                mergedAnchors.Add(a.WithIdentityAndPlacement(newId, i == 0 ? a.DisplayName : $"{a.DisplayName} (T{i + 1})", a.Origin));
            }

            foreach (var tr in tPlan.Trunks)
            {
                var prod = (MachineInstance)mergedLayout.Placeables[machineMap[tr.Producer.InstanceId]];
                var tail = (MachineInstance)mergedLayout.Placeables[machineMap[tr.TailMachine.InstanceId]];
                var ov = tr.OverflowConsumer is null ? null : (MachineInstance)mergedLayout.Placeables[machineMap[tr.OverflowConsumer.InstanceId]];
                mergedTrunks.Add(tr with { Producer = prod, TailMachine = tail, OverflowConsumer = ov, ZoneIndex = i });
            }
            mergedReserved.AddRange(tPlan.ReservedBusZones);

            sectors.Add(new SidePickupSector(i, tPlan, machineMap));
        }

        mergedLayout.UpdateSpace(baseSpace.WithReplacedAnchors(mergedAnchors));
        var effectivePlan = RebuildEffectivePlan(catalog, plan, mergedByRecipe, sample.Consumer, sample.RecA, sample.RecB);
        var readOnlyMap = mergedByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(mergedLayout, readOnlyMap, [], 0, 0, 0, moduleTileCount: tileCount);
        return new SidePickupBusPlan(placement, effectivePlan, mergedTrunks, mergedReserved, Sectors: sectors);
    }

    private static BuildSpace SectorSpace(BuildSpace space, BoundingBox3D box) =>
        new([box], space.BlockedRegions.Where(box.Intersects),
            space.FixedAnchors.Where(anchor => anchor.IsAutoPlaced || box.Intersects(anchor.Bounds)));

    internal static BoundingBox3D[] SplitRegion(BoundingBox3D region, bool alongX)
    {
        int length = alongX ? region.Size.X : region.Size.Z;
        if (length < 2) return [];
        int firstLength = length / 2;
        var firstSize = alongX
            ? new GridCoord3D(firstLength, region.Size.Y, region.Size.Z)
            : new GridCoord3D(region.Size.X, region.Size.Y, firstLength);
        var offset = alongX ? new GridCoord3D(firstLength, 0, 0) : new GridCoord3D(0, 0, firstLength);
        return [new(region.Min, firstSize), new(region.Min + offset, region.Size - offset)];
    }

    /// <summary>
    /// Divide uma região contínua em uma grade 2D disjunta de setores <paramref name="nx"/>×<paramref name="nz"/>,
    /// distribuindo eventual resto de forma uniforme para permitir reutilização de setores idênticos.
    /// </summary>
    internal static BoundingBox3D[] SplitRegion2D(BoundingBox3D region, int nx, int nz)
    {
        if (nx < 1 || nz < 1 || region.Size.X < nx || region.Size.Z < nz) return [];
        var result = new List<BoundingBox3D>(nx * nz);
        int zOffset = 0;
        for (int iz = 0; iz < nz; iz++)
        {
            int zSize = (region.Size.Z - zOffset) / (nz - iz);
            int xOffset = 0;
            for (int ix = 0; ix < nx; ix++)
            {
                int xSize = (region.Size.X - xOffset) / (nx - ix);
                result.Add(new BoundingBox3D(
                    new GridCoord3D(region.Min.X + xOffset, region.Min.Y, region.Min.Z + zOffset),
                    new GridCoord3D(xSize, region.Size.Y, zSize)));
                xOffset += xSize;
            }
            zOffset += zSize;
        }
        return result.ToArray();
    }

    private static List<List<(RecipeAllocation Alloc, MachineDef Def)>>? SplitAllocations(
        List<(RecipeAllocation Alloc, MachineDef Def)> extractors,
        int[] consumers, int[] individualSlots, int[] freeSlots)
    {
        var indices = Enumerable.Range(0, consumers.Length).ToArray();
        var result = indices
            .Select(_ => new List<(RecipeAllocation, MachineDef)>())
            .ToList();
        var assigned = new int[consumers.Length];
        foreach (var (alloc, def) in extractors)
        {
            var bySector = new int[consumers.Length];
            for (int n = 0; n < alloc.RoundedMachines; n++)
            {
                int i = indices.Where(index => freeSlots[index] > 0 && assigned[index] < individualSlots[index])
                    .OrderBy(index => (assigned[index] + 1) / (double)consumers[index]).FirstOrDefault(-1);
                if (i < 0) return null;
                freeSlots[i]--;
                assigned[i]++;
                bySector[i]++;
            }
            foreach (int i in indices.Where(index => bySector[index] > 0))
                result[i].Add((alloc with { RoundedMachines = bySector[i] }, def));
        }
        return result;
    }

    private static List<BoundingBox3D> DecomposeIntoHorizontalBands(IReadOnlyList<BoundingBox3D> regions, bool alongX = true)
    {
        var list = new List<BoundingBox3D>(regions);
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < list.Count && !merged; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    var a = list[i];
                    var b = list[j];
                    bool adjacent = alongX
                        ? a.Min.Z == b.Min.Z && a.MaxExclusive.Z == b.MaxExclusive.Z &&
                          (a.MaxExclusive.X == b.Min.X || b.MaxExclusive.X == a.Min.X)
                        : a.Min.X == b.Min.X && a.MaxExclusive.X == b.MaxExclusive.X &&
                          (a.MaxExclusive.Z == b.Min.Z || b.MaxExclusive.Z == a.Min.Z);
                    if (a.Min.Y == b.Min.Y && a.MaxExclusive.Y == b.MaxExclusive.Y && adjacent)
                    {
                        list[i] = a.Union(b);
                        list.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
            }
        }
        return list.OrderBy(b => b.Min.Z).ThenBy(b => b.Min.X).ToList();
    }

    internal static List<BoundingBox3D> DecomposeIntoDisjointBoxes(BuildSpace space)
    {
        // Uma célula de duas regiões sobrepostas só pode pertencer a um setor.
        var disjoint = new List<BoundingBox3D>();
        foreach (var region in space.AllowedRegions.OrderBy(r => r.Min.Z).ThenBy(r => r.Min.X).ThenByDescending(r => r.Size.X))
        {
            var remaining = new List<BoundingBox3D> { region };
            foreach (var earlier in disjoint.Where(region.Intersects))
            {
                remaining = remaining.SelectMany(box => Subtract(box, earlier)).ToList();
                if (remaining.Count == 0) break;
            }
            disjoint.AddRange(remaining);
        }
        return disjoint;

        static IEnumerable<BoundingBox3D> Subtract(BoundingBox3D box, BoundingBox3D occupied)
        {
            if (!box.Intersects(occupied))
            {
                yield return box;
                yield break;
            }

            var min = box.Min;
            var max = box.MaxExclusive;
            var low = new GridCoord3D(System.Math.Max(min.X, occupied.Min.X), System.Math.Max(min.Y, occupied.Min.Y),
                System.Math.Max(min.Z, occupied.Min.Z));
            var high = new GridCoord3D(System.Math.Min(max.X, occupied.MaxExclusive.X), System.Math.Min(max.Y, occupied.MaxExclusive.Y),
                System.Math.Min(max.Z, occupied.MaxExclusive.Z));

            // Depois de recortar um eixo, só divida a faixa central nos demais eixos.
            if (min.X < low.X) yield return new(min, max with { X = low.X } - min);
            if (high.X < max.X) yield return new(min with { X = high.X }, max - (min with { X = high.X }));
            min = min with { X = low.X };
            max = max with { X = high.X };
            if (min.Y < low.Y) yield return new(min, max with { Y = low.Y } - min);
            if (high.Y < max.Y) yield return new(min with { Y = high.Y }, max - (min with { Y = high.Y }));
            min = min with { Y = low.Y };
            max = max with { Y = high.Y };
            if (min.Z < low.Z) yield return new(min, max with { Z = low.Z } - min);
            if (high.Z < max.Z) yield return new(min with { Z = high.Z }, max - (min with { Z = high.Z }));
        }
    }
}
