using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Capacidade geométrica e mapeamento de receitas de um barramento 3D em cascata
/// para duas etapas consumidoras de 2 buffers (<c>C1 -&gt; C2 -&gt; SellZone</c>) alimentadas
/// por três cadeias lineares rápidas independentes (<c>Chain0</c>, <c>Chain1</c> -&gt; <c>C1</c>; <c>Chain2</c> -&gt; <c>C2</c>).
/// Totalmente genérico: não depende de nomes de itens, máquinas, receitas ou peças de jogo.
/// </summary>
internal sealed record CascadedDualBusGeometry(
    int Sectors,
    IReadOnlyList<BoundingBox3D> SectorBounds,
    int ColsPerSector,
    int TotalConsumerPairs,
    int MaxExtPerDeck1Chain,
    int MaxExtDeck2Combined,
    double MaxTrunkItemRatePerSecond,
    string C1PrimaryRecipeId,
    string C1MirrorRecipeId,
    string C1MachineId,
    string C2PrimaryRecipeId,
    string C2MirrorRecipeId,
    string C2MachineId,
    string IntermediateItemId,
    string SoldItemId,
    string Chain0FinalRecipeId,
    IReadOnlyList<string> Chain0PreRecipeIds,
    IReadOnlyList<string> Chain0ExtractorRecipeIds,
    string Chain1FinalRecipeId,
    IReadOnlyList<string> Chain1PreRecipeIds,
    IReadOnlyList<string> Chain1ExtractorRecipeIds,
    string Chain2FinalRecipeId,
    IReadOnlyList<string> Chain2PreRecipeIds,
    IReadOnlyList<string> Chain2ExtractorRecipeIds);

internal static partial class SidePickupBusPlacer
{
    private sealed record CascadedDualTopology(
        TransportPieceDef Tap,
        TransportPieceDef FlatBelt,
        TransportPieceDef DescRelay,
        TransportPieceDef? StackPacer,
        ConsumerProfile C1,
        ConsumerProfile C2,
        string IntermediateItemId,
        string SoldItemId,
        ChainInfo Chain0,
        ChainInfo Chain1,
        ChainInfo Chain2,
        RecipeDef Rec1A,
        RecipeDef Rec1B,
        RecipeDef Rec2A,
        RecipeDef Rec2B,
        FixedAnchor SellTemplate,
        int SellDepth,
        int DC,
        int WC,
        int HC,
        int CorrDepth,
        int BeltWidth,
        int CorridorZ,
        int ExtW,
        int ExtD,
        int ExtH,
        int BayWidth,
        double LooseBeltRatePerSecond,
        double MaxTrunkItemRatePerSecond);

    /// <summary>
    /// Analisa genericamente se o plano contínuo e o terreno comportam um barramento 3D
    /// em cascata com duas fileiras de consumidores de 2 buffers por setor (ex.: 4×30×14×30 em 60×14×60).
    /// </summary>
    internal static CascadedDualBusGeometry? TryAnalyzeCascadedDual(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds = null)
    {
        if (!ruleset.Is3D || !ruleset.SupportsFreefall ||
            ruleset is Voxel3DRuleset { RequireGroundOrSupport: true })
            return null;

        if (buildSpace.BlockedRegions.Count > 0 || buildSpace.Platforms.Count > 0)
            return null;

        var autoSells = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .ToArray();
        if (autoSells.Length == 0 ||
            buildSpace.FixedAnchors.Any(a => !a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
            return null;

        var sectors = PartitionCascadedSectors(buildSpace);
        if (sectors.Length == 0)
            return null;

        var topo = TryAnalyzeCascadedDualTopology(catalog, probePlan, autoSells, routingOptions, allowedRecipeIds);
        if (topo is null)
            return null;

        int totalCols = 0;
        int totalDeck1Ext = 0;
        int totalDeck2Ext = 0;
        foreach (var sector in sectors)
        {
            if (!TryMeasureCascadedSector(topo, sector, out int cols, out int deck1Cap, out int deck2Cap))
                return null;
            totalCols += cols;
            totalDeck1Ext += deck1Cap;
            totalDeck2Ext += deck2Cap;
        }

        if (totalCols < 3 || totalDeck1Ext < 1 || totalDeck2Ext < 2)
            return null;

        return new CascadedDualBusGeometry(
            Sectors: sectors.Length,
            SectorBounds: sectors,
            ColsPerSector: sectors[0].Size.X / topo.DC,
            TotalConsumerPairs: totalCols,
            MaxExtPerDeck1Chain: totalDeck1Ext,
            MaxExtDeck2Combined: totalDeck2Ext,
            MaxTrunkItemRatePerSecond: topo.MaxTrunkItemRatePerSecond,
            C1PrimaryRecipeId: topo.C1.PrimaryRecipe.Id,
            C1MirrorRecipeId: topo.C1.MirrorRecipe.Id,
            C1MachineId: topo.C1.MachineDef.Id,
            C2PrimaryRecipeId: topo.C2.PrimaryRecipe.Id,
            C2MirrorRecipeId: topo.C2.MirrorRecipe.Id,
            C2MachineId: topo.C2.MachineDef.Id,
            IntermediateItemId: topo.IntermediateItemId,
            SoldItemId: topo.SoldItemId,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain0PreRecipeIds: topo.Chain0.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
            Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain1PreRecipeIds: topo.Chain1.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
            Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain2FinalRecipeId: topo.Chain2.FinalAlloc.RecipeId,
            Chain2PreRecipeIds: topo.Chain2.PreStages.Select(s => s.Alloc.RecipeId).ToArray(),
            Chain2ExtractorRecipeIds: topo.Chain2.Extractors.Select(e => e.Alloc.RecipeId).ToArray());
    }

    /// <summary>
    /// Constrói o barramento 3D em cascata em um ou mais setores disjuntos, reutilizando o mesmo
    /// esquema geométrico de setor para permitir cache de roteamento em plots 2×2 ou em L.
    /// </summary>
    internal static SidePickupBusPlan? TryBuildCascadedDual(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        CascadedDualBusGeometry geometry,
        IReadOnlySet<string>? allowedRecipeIds,
        Func<BuildSpace, IReadOnlyList<RecipeAllocation>, ProductionPlan?> planSector)
    {
        var autoSells = buildSpace.FixedAnchors
            .Where(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone &&
                        a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize)
            .ToArray();
        if (autoSells.Length == 0) return null;

        var topo = TryAnalyzeCascadedDualTopology(catalog, plan, autoSells, routingOptions, allowedRecipeIds);
        if (topo is null) return null;

        var tiles = geometry.SectorBounds;
        if (tiles.Count == 0) return null;

        var caps = new (int Cols, int Deck1Cap, int Deck2Cap)[tiles.Count];
        for (int i = 0; i < tiles.Count; i++)
        {
            if (!TryMeasureCascadedSector(topo, tiles[i], out int cols, out int deck1Cap, out int deck2Cap))
                return null;
            caps[i] = (cols, deck1Cap, deck2Cap);
        }

        int tileCount = tiles.Count;
        var colWeights = caps.Select(c => c.Cols).ToArray();
        var deck1Slots = caps.Select(c => c.Deck1Cap).ToArray();
        var deck2Slots = caps.Select(c => c.Deck2Cap).ToArray();

        // Garante que cada setor receba exatamente sua cota de consumidores C1/C2 e divide as 3 cadeias de extratores.
        var ext0PerTile = SplitAllocations(topo.Chain0.Extractors, colWeights, deck1Slots, (int[])deck1Slots.Clone());
        var deck2Free = (int[])deck2Slots.Clone();
        var ext1PerTile = SplitAllocations(topo.Chain1.Extractors, colWeights, deck2Slots, deck2Free);
        var ext2PerTile = SplitAllocations(topo.Chain2.Extractors, colWeights, deck2Slots, deck2Free);
        if (ext0PerTile is null || ext1PerTile is null || ext2PerTile is null)
            return null;

        var baseSpace = buildSpace.WithoutAutoPlacedAnchors();
        var mergedLayout = new FactoryLayout(baseSpace, ruleset, placementOptions.Physics);
        var mergedAnchors = new List<FixedAnchor>(baseSpace.FixedAnchors);
        var mergedByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);
        var mergedTrunks = new List<SidePickupTrunkSpec>();
        var mergedReserved = new List<BoundingBox3D>();
        var sectors = new List<SidePickupSector>(tileCount);
        var sellTemplate = topo.SellTemplate;

        for (int i = 0; i < tileCount; i++)
        {
            var tileBox = tiles[i];
            int tileCols = caps[i].Cols;
            var fixedInTile = baseSpace.FixedAnchors.Where(a => tileBox.Intersects(a.Bounds)).ToArray();
            if (fixedInTile.Any(a => !tileBox.Contains(a.Bounds)))
                return null;

            var tileSpace = SectorSpace(buildSpace, tileBox).WithReplacedAnchors(
                [.. fixedInTile, sellTemplate.WithPlacement(tileBox.Min + new GridCoord3D(tileBox.Size.X / 2, 0, tileBox.Size.Z / 2))]);

            var tileAllocs = new List<RecipeAllocation>
            {
                topo.C1.PrimaryAlloc with { RoundedMachines = tileCols },
                topo.C2.PrimaryAlloc with { RoundedMachines = tileCols },
                topo.Chain0.FinalAlloc with { RoundedMachines = 1 },
                topo.Chain1.FinalAlloc with { RoundedMachines = 1 },
                topo.Chain2.FinalAlloc with { RoundedMachines = 1 }
            };
            foreach (var (pre, _) in topo.Chain0.PreStages.Concat(topo.Chain1.PreStages).Concat(topo.Chain2.PreStages))
                tileAllocs.Add(pre with { RoundedMachines = 1 });
            foreach (var (a, _) in ext0PerTile[i]) if (a.RoundedMachines > 0) tileAllocs.Add(a);
            foreach (var (a, _) in ext1PerTile[i]) if (a.RoundedMachines > 0) tileAllocs.Add(a);
            foreach (var (a, _) in ext2PerTile[i]) if (a.RoundedMachines > 0) tileAllocs.Add(a);

            var tileProdPlan = planSector(tileSpace, tileAllocs);
            if (tileProdPlan is null) return null;

            var tilePlan = TryBuildCascadedDualSector(
                catalog, tileProdPlan, topo, tileSpace, ruleset, placementOptions, tileCols,
                ext0PerTile[i], ext1PerTile[i], ext2PerTile[i]);
            if (tilePlan is null || !tilePlan.Placement.AllPlaced)
                return null;

            var machineMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in tilePlan.Placement.Layout.Placeables.Values.OfType<MachineInstance>())
            {
                string newId = i == 0 ? m.InstanceId : $"t{i}_{m.InstanceId}";
                machineMap[m.InstanceId] = newId;
                var clone = new MachineInstance(newId, m.Definition, m.Origin, m.RotationQuarterTurns,
                    m.AssignedRecipeIds.FirstOrDefault(),
                    m.AssignedRecipeIds.Count > 1 ? m.AssignedRecipeIds.Skip(1) : null);
                mergedLayout.AddPlaceable(clone);
                foreach (var rid in m.AssignedRecipeIds)
                {
                    if (!mergedByRecipe.TryGetValue(rid, out var list))
                    {
                        list = [];
                        mergedByRecipe[rid] = list;
                    }
                    list.Add(clone);
                }
            }

            foreach (var a in tilePlan.Placement.Layout.Space.FixedAnchors)
            {
                if (!a.IsAutoPlaced) continue;
                string newId = i == 0 ? a.InstanceId : $"t{i}_{a.InstanceId}";
                mergedAnchors.Add(a.WithIdentityAndPlacement(newId, i == 0 ? a.DisplayName : $"{a.DisplayName} (T{i + 1})", a.Origin));
            }

            foreach (var tr in tilePlan.Trunks)
            {
                var prod = (MachineInstance)mergedLayout.Placeables[machineMap[tr.Producer.InstanceId]];
                var tail = (MachineInstance)mergedLayout.Placeables[machineMap[tr.TailMachine.InstanceId]];
                mergedTrunks.Add(tr with { Producer = prod, TailMachine = tail, OverflowConsumer = null, ZoneIndex = i });
            }
            mergedReserved.AddRange(tilePlan.ReservedBusZones);
            sectors.Add(new SidePickupSector(i, tilePlan, machineMap));
        }

        mergedLayout.UpdateSpace(baseSpace.WithReplacedAnchors(mergedAnchors));
        var effectivePlan = RebuildCascadedEffectivePlan(catalog, plan, mergedByRecipe, topo);
        var readOnlyMap = mergedByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(mergedLayout, readOnlyMap, [], 0, 0, 0, moduleTileCount: tileCount);
        return new SidePickupBusPlan(placement, effectivePlan, mergedTrunks, mergedReserved, Sectors: sectors);
    }

    private static BoundingBox3D[] PartitionCascadedSectors(BuildSpace buildSpace)
    {
        var disjoint = DecomposeIntoDisjointBoxes(buildSpace);
        if (disjoint.Count == 1)
        {
            var box = disjoint[0];
            if (box.Size.X >= 48 && box.Size.Z >= 48)
                return SplitRegion2D(box, 2, 2);
            if (box.Size.X >= 48)
                return SplitRegion(box, alongX: true);
            if (box.Size.Z >= 48)
                return SplitRegion(box, alongX: false);
            return [box];
        }
        return disjoint.ToArray();
    }

    private static bool TryMeasureCascadedSector(
        CascadedDualTopology topo,
        BoundingBox3D plot,
        out int cols,
        out int deck1Cap,
        out int deck2Cap)
    {
        cols = 0;
        deck1Cap = 0;
        deck2Cap = 0;

        int zNeeded = topo.SellDepth + topo.WC + topo.CorridorZ + topo.WC + topo.CorridorZ;
        if (zNeeded > plot.Size.Z) return false;
        int deckCount = (plot.Size.Y - topo.HC) / topo.ExtH;
        if (deckCount < 2) return false;

        cols = plot.Size.X / topo.DC;
        if (cols < 3) return false;

        int bays = (plot.Size.X - topo.DC) / topo.BayWidth;
        int rowsPerBay = plot.Size.Z / topo.ExtD;
        if (bays < 1 || rowsPerBay < 2) return false;

        // Linha 0 do Deck 1 fica aberta como rodovia plana para Chain0 e pré-estágios de Chain2.
        deck1Cap = bays * 2 * (rowsPerBay - 1);
        deck2Cap = bays * 2 * rowsPerBay + rowsPerBay;
        return deck1Cap >= 1 && deck2Cap >= 2;
    }

    private static CascadedDualTopology? TryAnalyzeCascadedDualTopology(
        FactoryCatalog catalog,
        ProductionPlan plan,
        IReadOnlyList<FixedAnchor> autoSells,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds)
    {
        var pieces = routingOptions.TransportPieces ?? catalog.TransportPieces.Values.ToArray();
        var tap = pieces.FirstOrDefault(p => p.TakeUnitsPerVolume > 0 && p.Connections is { Outputs.Count: > 0 });
        var flatBelt = pieces
            .Where(p => p.IsFlatHorizontal && !p.IsTeleporter && p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } && p.BeltInputs.Count > 0)
            .OrderBy(p => p.SweptLocalCells.Count)
            .FirstOrDefault();
        var descRelay = pieces
            .Where(p => !p.IsFlatHorizontal && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 &&
                        p.Connections is { Outputs.Count: > 0 } && (p.BeltInputs.Count > 0 || p.Connections.InputPorts?.Count > 0) &&
                        p.Connections.Outputs.All(o => !o.Face.IsVertical() && o.Cell.Y == 0))
            .OrderBy(p => p.SweptLocalCells.Count)
            .FirstOrDefault();
        if (tap is null || flatBelt is null || descRelay is null)
            return null;

        var stackPacer = pieces
            .Where(p => p.ChannelId == tap.ChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize > 1 &&
                        p.Connections is { Outputs.Count: > 0 })
            .OrderBy(p => p.SweptLocalCells.Count)
            .ThenBy(p => p.RoutingCost)
            .FirstOrDefault();

        // Identifica todas as receitas consumidoras de 2 buffers com par espelhado presentes no plano.
        var dualGroups = plan.Allocations
            .Where(a => a.RoundedMachines > 0 &&
                        catalog.Machines.TryGetValue(a.MachineId, out var md) && md.Buffers.Count == 2 &&
                        catalog.Recipes.TryGetValue(a.RecipeId, out var rec) && rec.InputPositions.Count == 2 &&
                        rec.Inputs.Count == 2 && rec.Outputs.Count == 1)
            .GroupBy(a =>
            {
                var r = catalog.Recipes[a.RecipeId];
                string outItem = r.Outputs.Keys.Single();
                return (MachineId: a.MachineId.ToLowerInvariant(), OutItem: outItem.ToLowerInvariant());
            })
            .ToArray();
        if (dualGroups.Length < 2)
            return null;

        var profiles = new List<(ConsumerProfile Profile, string OutItem)>();
        foreach (var grp in dualGroups)
        {
            var primaryAlloc = grp.OrderByDescending(a => a.RoundedMachines).First();
            var primaryRecipe = catalog.Recipes[primaryAlloc.RecipeId];
            var machineDef = catalog.Machines[primaryAlloc.MachineId];
            var pos0 = primaryRecipe.InputPositions[0];
            var pos1 = primaryRecipe.InputPositions[1];
            if (string.Equals(pos0.ItemId, pos1.ItemId, StringComparison.OrdinalIgnoreCase))
                continue;

            var mirror = catalog.Recipes.Values.FirstOrDefault(r =>
                (allowedRecipeIds is null || allowedRecipeIds.Contains(r.Id)) &&
                r.CanRunIn(machineDef) &&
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
            if (mirror is null) continue;

            int total = grp.Sum(a => a.RoundedMachines);
            var profile = new ConsumerProfile(primaryAlloc, primaryRecipe, mirror, machineDef, total,
                pos0.ItemId, pos1.ItemId, pos0.BufferId, pos1.BufferId);
            profiles.Add((profile, primaryRecipe.Outputs.Keys.Single()));
        }

        // Seleciona o estágio terminal C2 (cuja saída é vendida) e o estágio anterior C1 (que alimenta exatamente 1 entrada de C2).
        var allocByRecipe = plan.Allocations.ToDictionary(a => a.RecipeId, StringComparer.OrdinalIgnoreCase);
        var profileByOut = profiles.ToDictionary(p => p.OutItem, p => p.Profile, StringComparer.OrdinalIgnoreCase);

        foreach (var (c2, soldItem) in profiles)
        {
            if (plan.TargetRates is { Count: > 0 } && !plan.TargetRates.ContainsKey(soldItem))
                continue;
            bool hasDownstream = plan.Allocations.Any(a =>
                a.RoundedMachines > 0 &&
                !string.Equals(a.RecipeId, c2.PrimaryRecipe.Id, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(a.RecipeId, c2.MirrorRecipe.Id, StringComparison.OrdinalIgnoreCase) &&
                catalog.Recipes.TryGetValue(a.RecipeId, out var r) &&
                r.Inputs.ContainsKey(soldItem));
            if (hasDownstream) continue;

            bool has0 = profileByOut.TryGetValue(c2.Item0, out var c1From0);
            bool has1 = profileByOut.TryGetValue(c2.Item1, out var c1From1);
            if (has0 == has1) continue;

            var c1 = has0 ? c1From0! : c1From1!;
            string intermediateItem = has0 ? c2.Item0 : c2.Item1;
            string chain2Item = has0 ? c2.Item1 : c2.Item0;

            var rotC1 = GridTransform.RotateSizeY(c1.MachineDef.Size, 1);
            var rotC2 = GridTransform.RotateSizeY(c2.MachineDef.Size, 1);
            if (rotC1.X != rotC2.X || rotC1.Z != rotC2.Z || rotC1.Y != rotC2.Y)
                continue;

            var chain0 = TraceSingleLinearChain(catalog, plan, allocByRecipe, c1.Item0, enforcePlanCounts: false, maxPreStages: 2);
            var chain1 = TraceSingleLinearChain(catalog, plan, allocByRecipe, c1.Item1, enforcePlanCounts: false, maxPreStages: 2);
            var chain2 = TraceSingleLinearChain(catalog, plan, allocByRecipe, chain2Item, enforcePlanCounts: false, maxPreStages: 2);
            if (chain0 is null || chain1 is null || chain2 is null)
                continue;

            // Garante que as três cadeias intermediárias são distintas e cobrem 100% das alocações ativas.
            var intermediateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool allDistinct = true;
            foreach (var ch in new[] { chain0, chain1, chain2 })
            {
                foreach (string rid in ch.PreStages.Select(s => s.Alloc.RecipeId).Append(ch.FinalAlloc.RecipeId))
                {
                    if (!intermediateIds.Add(rid))
                    {
                        allDistinct = false;
                        break;
                    }
                }
                if (!allDistinct) break;
            }
            if (!allDistinct) continue;

            var accounted = new HashSet<string>(intermediateIds, StringComparer.OrdinalIgnoreCase)
            {
                c1.PrimaryRecipe.Id, c1.MirrorRecipe.Id,
                c2.PrimaryRecipe.Id, c2.MirrorRecipe.Id
            };
            foreach (var ext in chain0.Extractors.Concat(chain1.Extractors).Concat(chain2.Extractors))
                accounted.Add(ext.Alloc.RecipeId);
            if (plan.Allocations.Any(a => a.RoundedMachines > 0 && !accounted.Contains(a.RecipeId)))
                continue;

            var (rec1A, rec1B) = ResolveMirroredOrientation(c1, chain0.ItemId, chain1.ItemId);
            var (rec2A, rec2B) = ResolveMirroredOrientation(c2, chain2.ItemId, intermediateItem);
            if (rec1A is null || rec1B is null || rec2A is null || rec2B is null)
                continue;

            var sellTemplate = autoSells.OrderBy(a => a.PurchasePrice).First();
            int sellDepth = System.Math.Min(sellTemplate.UnrotatedSize.X, sellTemplate.UnrotatedSize.Z);
            if (rotC2.X < sellTemplate.UnrotatedSize.X) continue;

            var extSample = chain0.Extractors.Concat(chain1.Extractors).Concat(chain2.Extractors).Select(e => e.Def).FirstOrDefault();
            if (extSample is null || extSample.Size.X != extSample.Size.Z) continue;
            if (chain0.Extractors.Concat(chain1.Extractors).Concat(chain2.Extractors).Any(e => e.Def.Size != extSample.Size))
                continue;

            int tapLen = SpanAlong(tap.SweptLocalCells, axisX: true);
            int shortRelayLen = SpanAlong(flatBelt.SweptLocalCells, axisX: true);
            int descRelayLen = SpanAlong(descRelay.SweptLocalCells, axisX: true);
            int corrDepth = System.Math.Max(tapLen + shortRelayLen, descRelayLen);
            int beltWidth = SpanAlong(flatBelt.SweptLocalCells, axisX: false);
            int bayWidth = 2 * extSample.Size.X + beltWidth;

            double looseRate = System.Math.Min(flatBelt.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell);
            int stackW = stackPacer is null ? 0 : SpanAlong(stackPacer.SweptLocalCells, axisX: false);
            double maxTrunkRate = stackPacer is not null && stackW == beltWidth
                ? looseRate * stackPacer.StackSize
                : looseRate;

            return new CascadedDualTopology(
                tap, flatBelt, descRelay, stackPacer,
                c1, c2, intermediateItem, soldItem,
                chain0, chain1, chain2,
                rec1A, rec1B, rec2A, rec2B,
                sellTemplate, sellDepth,
                rotC2.X, rotC2.Z, rotC2.Y,
                corrDepth, beltWidth, corrDepth + beltWidth,
                extSample.Size.X, extSample.Size.Z, extSample.Size.Y,
                bayWidth, looseRate, maxTrunkRate);
        }

        return null;
    }

    private static ChainInfo? TraceSingleLinearChain(
        FactoryCatalog catalog,
        ProductionPlan plan,
        Dictionary<string, RecipeAllocation> allocByRecipe,
        string itemId,
        bool enforcePlanCounts,
        int maxPreStages)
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
                else if (preStages.Count < maxPreStages && upRec.Inputs.Count == 1 && upRec.InputPositions.Count == 0 &&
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

    private static SidePickupBusPlan? TryBuildCascadedDualSector(
        FactoryCatalog catalog,
        ProductionPlan plan,
        CascadedDualTopology topo,
        BuildSpace sectorSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        int cols,
        List<(RecipeAllocation Alloc, MachineDef Def)> ext0List,
        List<(RecipeAllocation Alloc, MachineDef Def)> ext1List,
        List<(RecipeAllocation Alloc, MachineDef Def)> ext2List)
    {
        var plot = sectorSpace.OverallBounds;
        var baseSpace = sectorSpace.WithoutAutoPlacedAnchors();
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
            string sellId = sellCounter == 0 ? topo.SellTemplate.InstanceId : $"{topo.SellTemplate.InstanceId}#auto{sellCounter + 1}";
            string sellName = sellCounter == 0 ? topo.SellTemplate.DisplayName : $"{topo.SellTemplate.DisplayName} #{sellCounter + 1}";
            sellCounter++;
            var anchor = topo.SellTemplate.WithIdentityAndPlacement(sellId, sellName, sellOrigin, newRotationQuarterTurns: 0);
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
        int deck1Y = groundY + topo.HC;
        int deck2Y = deck1Y + topo.ExtH;
        int dC = topo.DC, wC = topo.WC, sellDepth = topo.SellDepth, corrDepth = topo.CorrDepth, beltW = topo.BeltWidth;
        int bays = (plot.Size.X - dC) / topo.BayWidth;
        int eastBayX = plot.Min.X + bays * topo.BayWidth;
        int rowsPerBay = plot.Size.Z / topo.ExtD;
        int sellOffsetX = (dC - topo.SellTemplate.UnrotatedSize.X) / 2;

        // Térreo (Y=0): SellZone -> C2 (rot=3) -> corredor C2 -> C1 (rot=3) -> corredor C1.
        int sellZ = plot.Min.Z;
        int c2Z = sellZ + sellDepth;
        int c2CorrZ = c2Z + wC;
        int c1Z = c2CorrZ + topo.CorridorZ;
        int c1CorrZ = c1Z + wC;
        int spine2ZMin = c2CorrZ + corrDepth;
        int spine1ZMin = c1CorrZ + corrDepth;

        MachineInstance? c2Tail = null, c1Tail = null;
        for (int c = 0; c < cols; c++)
        {
            int x = plot.Min.X + c * dC;
            var inst2 = new MachineInstance($"{topo.Rec2A.Id}#{c + 1}", topo.C2.MachineDef,
                new GridCoord3D(x, groundY, c2Z), 3, topo.Rec2A.Id);
            if (!TryAddMachine(inst2, topo.Rec2A.Id)) return null;
            if (!TryAddDirectSellZone(inst2, new GridCoord3D(x + sellOffsetX, groundY, sellZ))) return null;
            if (c == 0) c2Tail = inst2;

            var inst1 = new MachineInstance($"{topo.Rec1A.Id}#{c + 1}", topo.C1.MachineDef,
                new GridCoord3D(x, groundY, c1Z), 3, topo.Rec1A.Id);
            if (!TryAddMachine(inst1, topo.Rec1A.Id)) return null;
            if (c == 0) c1Tail = inst1;
        }
        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // Processadores das 3 cadeias rápidas:
        // Final2 na baía Leste Deck 1 alinhada com C2; PreStages2 na rodovia aberta Z=0..2 (Deck 1).
        var final2Size = GridTransform.RotateSizeY(topo.Chain2.FinalDef.Size, 1);
        int final2X = plot.MaxExclusive.X - final2Size.X;
        int final2Z = c2Z;
        if (final2X < eastBayX || deck1Y + final2Size.Y > deck2Y || final2Z + final2Size.Z > spine2ZMin)
            return null;
        var final2 = new MachineInstance($"{topo.Chain2.FinalAlloc.RecipeId}#1", topo.Chain2.FinalDef,
            new GridCoord3D(final2X, deck1Y, final2Z), 1, topo.Chain2.FinalAlloc.RecipeId);
        if (!TryAddMachine(final2, topo.Chain2.FinalAlloc.RecipeId)) return null;

        var pre2Stages = new List<MachineInstance>();
        MachineInstance? prevPre2 = null;
        for (int i = topo.Chain2.PreStages.Count - 1; i >= 0; i--)
        {
            var (alloc, def) = topo.Chain2.PreStages[i];
            int px = prevPre2 is null
                ? eastBayX - def.Size.X
                : prevPre2.Origin.X - def.Size.X;
            int pz = plot.Min.Z;
            if (prevPre2 is not null)
            {
                var tightProbe = new MachineInstance($"{alloc.RecipeId}#1", def, new GridCoord3D(px, deck1Y, pz), 0, alloc.RecipeId);
                bool coupled = tightProbe.GetExternalPorts().Any(op =>
                    op.Definition.Direction != PortDirection.Input &&
                    prevPre2.GetExternalPorts().Any(ip =>
                        ip.Definition.Direction != PortDirection.Output && op.IsDirectlyConnectedTo(ip)));
                if (!coupled) px -= 2;
            }
            if (px < plot.Min.X || def.Size.Z > topo.ExtD - beltW) return null;
            var inst = new MachineInstance($"{alloc.RecipeId}#1", def, new GridCoord3D(px, deck1Y, pz), 0, alloc.RecipeId);
            if (!TryAddMachine(inst, alloc.RecipeId)) return null;
            pre2Stages.Insert(0, inst);
            prevPre2 = inst;
        }

        // Final0 e Final1 empilhados na baía Leste Deck 1 alinhados com C1 (saída Sul em Z=21 -> corredor Z=22..24).
        var final0Size = GridTransform.RotateSizeY(topo.Chain0.FinalDef.Size, 1);
        var final1Size = GridTransform.RotateSizeY(topo.Chain1.FinalDef.Size, 1);
        int final0Z = c1Z + 1;
        if (eastBayX + final0Size.X > plot.MaxExclusive.X || eastBayX + final1Size.X > plot.MaxExclusive.X)
            return null;
        if (final0Z + final0Size.Z > spine1ZMin - 1 || final0Z + final1Size.Z > spine1ZMin - 1)
            return null;

        var final0 = new MachineInstance($"{topo.Chain0.FinalAlloc.RecipeId}#1", topo.Chain0.FinalDef,
            new GridCoord3D(eastBayX, deck1Y, final0Z), 1, topo.Chain0.FinalAlloc.RecipeId);
        if (!TryAddMachine(final0, topo.Chain0.FinalAlloc.RecipeId)) return null;

        int final1Y = deck1Y + final0Size.Y;
        if (final1Y + final1Size.Y > deck2Y) return null;
        var final1 = new MachineInstance($"{topo.Chain1.FinalAlloc.RecipeId}#1", topo.Chain1.FinalDef,
            new GridCoord3D(eastBayX, final1Y, final0Z), 1, topo.Chain1.FinalAlloc.RecipeId);
        if (!TryAddMachine(final1, topo.Chain1.FinalAlloc.RecipeId)) return null;

        // Qualquer pré-estágio adicional de Chain0/Chain1 fica na faixa térrea livre ao Sul do corredor C1.
        int groundSouthZ = c1CorrZ + topo.CorridorZ;
        var extraPreCursorX = plot.Min.X;
        bool PlaceGroundPreStages(IReadOnlyList<(RecipeAllocation Alloc, MachineDef Def)> stages)
        {
            foreach (var (alloc, def) in stages)
            {
                if (groundSouthZ + def.Size.Z > plot.MaxExclusive.Z || extraPreCursorX + def.Size.X > eastBayX)
                    return false;
                var inst = new MachineInstance($"{alloc.RecipeId}#1", def,
                    new GridCoord3D(extraPreCursorX, groundY, groundSouthZ), 0, alloc.RecipeId);
                if (!TryAddMachine(inst, alloc.RecipeId)) return false;
                extraPreCursorX += def.Size.X + 2;
            }
            return true;
        }
        if (!PlaceGroundPreStages(topo.Chain0.PreStages) || !PlaceGroundPreStages(topo.Chain1.PreStages))
            return null;

        // Três grupos puros de extratoras:
        // Chain0 no Deck 1 (pula linha 0 em Z=0..4 para manter rodovia plana até Final0 e PreStages2);
        // Chain1 no Deck 2 (baía 1 + linhas Sul da baía 2);
        // Chain2 no Deck 2 (linhas Norte da baía 2 + coluna Leste).
        var q0 = ExpandExtractors(ext0List);
        var q1 = ExpandExtractors(ext1List);
        var q2 = ExpandExtractors(ext2List);
        int idx0 = 0, idx1 = 0, idx2 = 0;

        bool PlacePair(int bx, int deckY, int rz, bool placeLeft, Queue<(string RecipeId, MachineDef Def)> q, ref int counter)
        {
            if (q.Count == 0) return true;
            var item = q.Dequeue();
            counter++;
            int x = placeLeft ? bx : bx + topo.ExtW + beltW;
            int rot = placeLeft ? 0 : 2;
            return TryAddMachine(new MachineInstance($"{item.RecipeId}#{counter}", item.Def,
                new GridCoord3D(x, deckY, rz), rot, item.RecipeId), item.RecipeId);
        }

        // Chain0 -> Deck 1, linhas r=1..rowsPerBay-1.
        for (int b = 0; b < bays && q0.Count > 0; b++)
        {
            int bx = plot.Min.X + b * topo.BayWidth;
            for (int r = 1; r < rowsPerBay && q0.Count > 0; r++)
            {
                int rz = plot.Min.Z + r * topo.ExtD;
                if (!PlacePair(bx, deck1Y, rz, true, q0, ref idx0) ||
                    !PlacePair(bx, deck1Y, rz, false, q0, ref idx0))
                    return null;
            }
        }
        if (q0.Count > 0) return null;

        // Chain1 -> Deck 2, baía 0 completa e depois linhas Sul das baías seguintes.
        for (int r = 0; r < rowsPerBay && q1.Count > 0; r++)
        {
            int rz = plot.Min.Z + r * topo.ExtD;
            if (!PlacePair(plot.Min.X, deck2Y, rz, true, q1, ref idx1) ||
                !PlacePair(plot.Min.X, deck2Y, rz, false, q1, ref idx1))
                return null;
        }
        for (int b = 1; b < bays && q1.Count > 0; b++)
        {
            int bx = plot.Min.X + b * topo.BayWidth;
            for (int r = rowsPerBay - 1; r >= 0 && q1.Count > 0; r--)
            {
                int rz = plot.Min.Z + r * topo.ExtD;
                if (!PlacePair(bx, deck2Y, rz, true, q1, ref idx1) ||
                    !PlacePair(bx, deck2Y, rz, false, q1, ref idx1))
                    return null;
            }
        }
        if (q1.Count > 0) return null;

        // Chain2 -> Deck 2, linhas Norte das baías 1..bays-1 (não ocupadas por Chain1) + coluna Leste.
        for (int b = 1; b < bays && q2.Count > 0; b++)
        {
            int bx = plot.Min.X + b * topo.BayWidth;
            for (int r = 0; r < rowsPerBay && q2.Count > 0; r++)
            {
                int rz = plot.Min.Z + r * topo.ExtD;
                if (layout.IsCellOccupiedByPlaceable(new GridCoord3D(bx, deck2Y, rz))) continue;
                if (!PlacePair(bx, deck2Y, rz, true, q2, ref idx2)) return null;
                if (!layout.IsCellOccupiedByPlaceable(new GridCoord3D(bx + topo.ExtW + beltW, deck2Y, rz)))
                    if (!PlacePair(bx, deck2Y, rz, false, q2, ref idx2)) return null;
            }
        }
        for (int r = 0; r < rowsPerBay && q2.Count > 0; r++)
        {
            int rz = plot.Min.Z + r * topo.ExtD;
            var item = q2.Dequeue();
            idx2++;
            var mine = new MachineInstance($"{item.RecipeId}#{idx2}", item.Def,
                new GridCoord3D(plot.MaxExclusive.X - topo.ExtW, deck2Y, rz), 2, item.RecipeId);
            if (!TryAddMachine(mine, item.RecipeId)) return null;
        }
        if (q2.Count > 0) return null;

        if (c1Tail is null || c2Tail is null) return null;
        var tail0Ports = GetBufferPorts(c1Tail, topo.Chain0.ItemId, topo.Rec1A);
        var tail1Ports = GetBufferPorts(c1Tail, topo.Chain1.ItemId, topo.Rec1A);
        var tail2Ports = GetBufferPorts(c2Tail, topo.Chain2.ItemId, topo.Rec2A);
        if (tail0Ports.Length == 0 || tail1Ports.Length == 0 || tail2Ports.Length == 0)
            return null;

        string tail0Buf = c1Tail.Definition.InputPaths[tail0Ports[0].Definition.Id].BufferId!;
        string tail1Buf = c1Tail.Definition.InputPaths[tail1Ports[0].Definition.Id].BufferId!;
        string tail2Buf = c2Tail.Definition.InputPaths[tail2Ports[0].Definition.Id].BufferId!;

        int final0OutMinX = final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
        int final1OutMinX = final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
        int final2OutMinX = final2.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);

        double c2RatePerCons = topo.C2.PrimaryRecipe.CyclesPerSecond(topo.C2.MachineDef, 1) *
            topo.C2.PrimaryRecipe.Inputs[topo.Chain2.ItemId];
        bool needsStackPacer = cols * c2RatePerCons > topo.LooseBeltRatePerSecond + 1e-6;

        // Zonas reservadas: protege o corredor C1 inteiro, camadas superiores do corredor C2 (deixando Y=0 livre para C1->C2),
        // rampa descendente da cauda de C2 e colunas de saída/queda dos 3 processadores finais.
        var reserved = new List<BoundingBox3D>
        {
            new(new GridCoord3D(plot.Min.X, groundY, c1CorrZ),
                new GridCoord3D(plot.Size.X, topo.HC, topo.CorridorZ)),
            new(new GridCoord3D(plot.Min.X, groundY + 1, c2CorrZ),
                new GridCoord3D(plot.Size.X, topo.HC - 1, topo.CorridorZ)),
            new(new GridCoord3D(plot.Min.X + dC - beltW, groundY, c2CorrZ),
                new GridCoord3D(beltW, 1, corrDepth)),
            new(new GridCoord3D(final0OutMinX, deck1Y, final0Z + final0Size.Z),
                new GridCoord3D(plot.MaxExclusive.X - final0OutMinX, 1, spine1ZMin + beltW - (final0Z + final0Size.Z))),
            new(new GridCoord3D(eastBayX + 1, final1Y, final0Z + final1Size.Z),
                new GridCoord3D(final1OutMinX + beltW - (eastBayX + 1), 1, spine1ZMin + beltW - (final0Z + final1Size.Z))),
            new(new GridCoord3D(eastBayX + 1, groundY + 2, spine1ZMin),
                new GridCoord3D(1, final1Y - (groundY + 2), beltW)),
            new(new GridCoord3D(plot.MaxExclusive.X - 1, groundY, spine1ZMin),
                new GridCoord3D(1, deck1Y - groundY + 1, beltW)),
            new(new GridCoord3D(final2OutMinX, deck1Y, final2Z + final2Size.Z),
                new GridCoord3D(plot.MaxExclusive.X - final2OutMinX, 1, spine2ZMin + beltW - (final2Z + final2Size.Z))),
            new(new GridCoord3D(plot.MaxExclusive.X - 1, groundY + 2, spine2ZMin),
                new GridCoord3D(1, deck1Y - (groundY + 2) + 1, beltW))
        };
        for (int c = 1; c < cols; c++)
        {
            reserved.Add(new BoundingBox3D(
                new GridCoord3D(plot.Min.X + c * dC + dC - beltW, groundY, c2CorrZ),
                new GridCoord3D(beltW, 1, 1)));
        }

        var trunk0 = new SidePickupTrunkSpec(
            ItemId: topo.Chain0.ItemId,
            SourceRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Producer: final0,
            SpineY: groundY,
            SpineZMin: spine1ZMin,
            SpineZMax: spine1ZMin + beltW - 1,
            DropColumnX: plot.MaxExclusive.X - 1,
            SpineStartX: plot.MaxExclusive.X - 1,
            SpineEndX: plot.Min.X + dC,
            SpineHeading: Direction3D.West,
            TailMachine: c1Tail,
            TailBufferId: tail0Buf,
            TailPorts: tail0Ports,
            TailOnNorthRow: true,
            OverflowConsumer: null,
            OverflowBeltX: plot.MaxExclusive.X - 2,
            OverflowBeltHeading: Direction3D.East,
            UpperDropY: deck1Y,
            UpperDropX: plot.MaxExclusive.X - 1,
            UpperDropOnEast: true,
            HighStageProducerDropStart: null,
            HighStageProducerDropHeading: null,
            PreferStackPacer: needsStackPacer);

        var trunk1 = new SidePickupTrunkSpec(
            ItemId: topo.Chain1.ItemId,
            SourceRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Producer: final1,
            SpineY: groundY + 2,
            SpineZMin: spine1ZMin,
            SpineZMax: spine1ZMin + beltW - 1,
            DropColumnX: eastBayX + 1,
            SpineStartX: eastBayX + 1,
            SpineEndX: plot.Min.X + beltW,
            SpineHeading: Direction3D.West,
            TailMachine: c1Tail,
            TailBufferId: tail1Buf,
            TailPorts: tail1Ports,
            TailOnNorthRow: true,
            OverflowConsumer: null,
            OverflowBeltX: eastBayX + 1,
            OverflowBeltHeading: Direction3D.West,
            UpperDropY: deck1Y,
            UpperDropX: eastBayX + 1,
            UpperDropOnEast: false,
            HighStageProducerDropStart: new GridCoord3D(final1OutMinX, final1Y, spine1ZMin),
            HighStageProducerDropHeading: Direction3D.West,
            PreferStackPacer: needsStackPacer);

        var trunk2 = new SidePickupTrunkSpec(
            ItemId: topo.Chain2.ItemId,
            SourceRecipeId: topo.Chain2.FinalAlloc.RecipeId,
            Producer: final2,
            SpineY: groundY + 2,
            SpineZMin: spine2ZMin,
            SpineZMax: spine2ZMin + beltW - 1,
            DropColumnX: plot.MaxExclusive.X - 1,
            SpineStartX: plot.MaxExclusive.X - 1,
            SpineEndX: plot.Min.X + dC,
            SpineHeading: Direction3D.West,
            TailMachine: c2Tail,
            TailBufferId: tail2Buf,
            TailPorts: tail2Ports,
            TailOnNorthRow: true,
            OverflowConsumer: null,
            OverflowBeltX: plot.MaxExclusive.X - 2,
            OverflowBeltHeading: Direction3D.East,
            UpperDropY: deck1Y,
            UpperDropX: plot.MaxExclusive.X - 1,
            UpperDropOnEast: true,
            HighStageProducerDropStart: new GridCoord3D(final2OutMinX, deck1Y, spine2ZMin),
            HighStageProducerDropHeading: Direction3D.West,
            PreferStackPacer: needsStackPacer);

        var effectivePlan = RebuildCascadedEffectivePlan(catalog, plan, instancesByRecipe, topo);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [trunk0, trunk1, trunk2], reserved);
    }

    private static ProductionPlan RebuildCascadedEffectivePlan(
        FactoryCatalog catalog,
        ProductionPlan original,
        Dictionary<string, List<MachineInstance>> instancesByRecipe,
        CascadedDualTopology topo)
    {
        int c1Total = (instancesByRecipe.GetValueOrDefault(topo.Rec1A.Id)?.Count ?? 0) +
                      (instancesByRecipe.GetValueOrDefault(topo.Rec1B.Id)?.Count ?? 0);
        int c2Total = (instancesByRecipe.GetValueOrDefault(topo.Rec2A.Id)?.Count ?? 0) +
                      (instancesByRecipe.GetValueOrDefault(topo.Rec2B.Id)?.Count ?? 0);
        var updated = c1Total > 0
            ? RebuildEffectivePlan(catalog, original, instancesByRecipe,
                topo.C1 with { TotalCount = c1Total }, topo.Rec1A, topo.Rec1B)
            : original;
        return c2Total > 0
            ? RebuildEffectivePlan(catalog, updated, instancesByRecipe,
                topo.C2 with { TotalCount = c2Total }, topo.Rec2A, topo.Rec2B)
            : updated;
    }
}
