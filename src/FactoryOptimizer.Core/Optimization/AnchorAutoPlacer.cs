using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

/// <summary>
/// Otimizador determinístico de posição, rotação e tamanho (fixo ou variável) para SellZones e InputSources.
/// Minimiza distância ponderada por vazão, prioriza acoplamento direto (0 esteiras), respeita suporte 3D
/// e garante número suficiente de portas para o limite de vazão das esteiras sem bloquear máquinas vizinhas.
/// </summary>
public static class AnchorAutoPlacer
{
    private readonly record struct DemandEndpoint(
        WorldPort Port,
        string ItemId,
        string ChannelId,
        double RatePerSecond);

    private readonly record struct SizeVariant(
        GridCoord3D Size,
        Direction3D PortFace,
        List<PortDef> Ports);

    /// <summary>
    /// Índice espacial das portas externas das máquinas para avaliar apenas células próximas
    /// à área ocupada por cada candidata de âncora, evitando varrer todas as portas da fábrica.
    /// </summary>
    private sealed class MachinePortSpatialIndex
    {
        public WorldPort[] Ports { get; }
        public string?[] OwnerIds { get; }
        public bool[] IsBypassInput { get; }
        private readonly Dictionary<GridCoord3D, List<int>> _nearByCell = new();
        private readonly Dictionary<GridCoord3D, List<int>> _tightByCell = new();

        public MachinePortSpatialIndex(FactoryLayout layout, IReadOnlyList<WorldPort> allMachinePorts, int minTransportSpan)
        {
            Ports = allMachinePorts.ToArray();
            OwnerIds = new string?[Ports.Length];
            IsBypassInput = new bool[Ports.Length];

            static void AddCell(Dictionary<GridCoord3D, List<int>> map, GridCoord3D cell, int index)
            {
                if (!map.TryGetValue(cell, out var list))
                {
                    list = new List<int>(2);
                    map[cell] = list;
                }
                list.Add(index);
            }

            for (int i = 0; i < Ports.Length; i++)
            {
                var mp = Ports[i];
                string? ownerId = layout.GetPlaceableIdsAt(mp.WorldCell).FirstOrDefault();
                OwnerIds[i] = ownerId;

                bool bypass = ownerId is not null &&
                    layout.Placeables.TryGetValue(ownerId, out var ownerPl) &&
                    ownerPl is MachineInstance mi &&
                    mi.Definition.IsBypassInput(mp.Definition.Id);
                IsBypassInput[i] = bypass;

                var nearCell = mp.ExternalNeighborCell;
                AddCell(_nearByCell, nearCell, i);

                if (minTransportSpan < 2)
                    continue;

                if (mp.Definition.Direction != PortDirection.Input)
                {
                    bool alreadyDirect = layout.Physics.AllowDirectCoupling && layout.IsCellOccupiedByPlaceable(nearCell);
                    if (!alreadyDirect)
                    {
                        for (int step = 2; step <= minTransportSpan; step++)
                            AddCell(_tightByCell, mp.WorldCell.Step(mp.WorldFace, step), i);
                    }
                }
                else if (!mp.WorldFace.IsVertical() && ownerId is not null && !bypass)
                {
                    for (int step = 2; step <= minTransportSpan; step++)
                        AddCell(_tightByCell, mp.WorldCell.Step(mp.WorldFace, step), i);
                }
            }
        }

        public void CollectHits(BoundingBox3D bounds, HashSet<int> nearHits, HashSet<int> tightHits)
        {
            nearHits.Clear();
            tightHits.Clear();
            var max = bounds.MaxExclusive;
            for (int y = bounds.Min.Y; y < max.Y; y++)
            {
                for (int z = bounds.Min.Z; z < max.Z; z++)
                {
                    for (int x = bounds.Min.X; x < max.X; x++)
                    {
                        var cell = new GridCoord3D(x, y, z);
                        if (_nearByCell.TryGetValue(cell, out var nList))
                        {
                            foreach (int idx in nList)
                                nearHits.Add(idx);
                        }
                        if (_tightByCell.TryGetValue(cell, out var tList))
                        {
                            foreach (int idx in tList)
                                tightHits.Add(idx);
                        }
                    }
                }
            }
            if (nearHits.Count > 0 && tightHits.Count > 0)
                tightHits.ExceptWith(nearHits);
        }
    }

    /// <summary>
    /// Identifica se o ID da âncora corresponde a uma cópia gerada automaticamente por
    /// execuções anteriores do otimizador (<c>#auto</c>, <c>-modulo-</c> ou <c>-res-</c>).
    /// </summary>
    public static bool IsAutoGeneratedCopyId(string instanceId) =>
        instanceId.Contains("#auto", StringComparison.OrdinalIgnoreCase) ||
        instanceId.Contains("-modulo-", StringComparison.OrdinalIgnoreCase) ||
        instanceId.Contains("-res-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Remove sufixos gerados automaticamente (<c>#auto*</c>, <c>-modulo-*</c>, <c>-res-*</c>)
    /// para recuperar o identificador-base canônico de um template de âncora.
    /// </summary>
    private static string StripGeneratedCopySuffix(string instanceId)
    {
        int cut = instanceId.Length;
        foreach (string marker in new[] { "#auto", "-modulo-", "-res-" })
        {
            int idx = instanceId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx > 0 && idx < cut) cut = idx;
        }
        return cut < instanceId.Length ? instanceId.Substring(0, cut) : instanceId;
    }

    /// <summary>
    /// Remove cópias auto-geradas de execuções anteriores mantendo sempre pelo menos 1 template
    /// canônico por assinatura de âncora quando todas as âncoras salvas forem cópias geradas.
    /// </summary>
    private static List<FixedAnchor> DeduplicateAutoGeneratedAnchors(IReadOnlyList<FixedAnchor> anchors)
    {
        var result = new List<FixedAnchor>(anchors.Count);
        var generatedAutoCopies = new List<FixedAnchor>();

        foreach (var anchor in anchors)
        {
            if (anchor.IsAutoPlaced && IsAutoGeneratedCopyId(anchor.InstanceId))
                generatedAutoCopies.Add(anchor);
            else
                result.Add(anchor);
        }

        if (generatedAutoCopies.Count == 0)
            return result;

        // Se o projeto salvo já possui apenas cópias geradas (-modulo- / -res- / #auto) de um tipo
        // de âncora, colapsa essas cópias de volta a 1 único template canônico por assinatura.
        foreach (var group in generatedAutoCopies.GroupBy(a => (
            a.Kind, a.PlacementMode, a.UnrotatedSize, a.AutoPortFace, a.AutoPortChannel, a.AutoPortCustomChannelId)))
        {
            bool alreadyHasBase = result.Any(existing =>
                existing.IsAutoPlaced &&
                existing.Kind == group.Key.Kind &&
                existing.PlacementMode == group.Key.PlacementMode &&
                existing.UnrotatedSize == group.Key.UnrotatedSize &&
                existing.AutoPortFace == group.Key.AutoPortFace &&
                existing.AutoPortChannel == group.Key.AutoPortChannel &&
                string.Equals(existing.AutoPortCustomChannelId, group.Key.AutoPortCustomChannelId, StringComparison.OrdinalIgnoreCase));

            if (alreadyHasBase) continue;

            var sample = group.First();
            string baseId = StripGeneratedCopySuffix(sample.InstanceId);
            string baseName = sample.DisplayName;
            int parenIdx = baseName.IndexOf(" (", StringComparison.Ordinal);
            if (parenIdx > 0) baseName = baseName.Substring(0, parenIdx).Trim();

            result.Add(sample.WithIdentityAndPlacement(baseId, baseName, sample.Origin, newRotationQuarterTurns: 0));
        }

        return result;
    }

    public static BuildSpace PlaceAutoAnchors(
        FactoryCatalog catalog,
        ProductionPlan plan,
        FactoryLayout layout,
        BuildSpace fullTemplateSpace,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe,
        RoutingOptions? routingOptions = null,
        int? minSellZoneCount = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(fullTemplateSpace);

        // Remove cópias #auto / -modulo- / -res- geradas em execuções anteriores para evitar duplicação em cascata
        var baseAnchors = DeduplicateAutoGeneratedAnchors(fullTemplateSpace.FixedAnchors);
        var cleanTemplateSpace = baseAnchors.Count == fullTemplateSpace.FixedAnchors.Count &&
            baseAnchors.SequenceEqual(fullTemplateSpace.FixedAnchors)
            ? fullTemplateSpace
            : fullTemplateSpace.WithReplacedAnchors(baseAnchors);

        var autoAnchors = cleanTemplateSpace.FixedAnchors.Where(a => a.IsAutoPlaced).ToList();
        if (autoAnchors.Count == 0)
            return cleanTemplateSpace;

        var workingSpace = cleanTemplateSpace.WithoutAutoPlacedAnchors();
        var placedAnchorsById = new Dictionary<string, FixedAnchor>(StringComparer.OrdinalIgnoreCase);
        var extraGeneratedAnchors = new List<FixedAnchor>();

        var allMachinePorts = layout.Placeables.Values
            .SelectMany(p => p.GetExternalPorts())
            .ToList();
        int minTransportSpan = ComputeMinSolidTransportSpan(routingOptions);
        var portIndex = new MachinePortSpatialIndex(layout, allMachinePorts, minTransportSpan);

        var baseUsedBox = layout.ComputeUsedBoundingBox() ?? new BoundingBox3D(workingSpace.OverallBounds.Min, GridCoord3D.One);

        // 1. Auto-posiciona SellZones (com suporte a multiplas copias quando reduz custo total ou e solicitado)
        var autoSells = autoAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).ToList();
        if (autoSells.Count > 0)
        {
            var sellDemands = CollectTargetDemands(catalog, plan, layout, instancesByRecipe);
            var intermediateProducerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var flow in plan.FlowRequirements)
            {
                if (flow.TargetId.StartsWith("TARGET:", StringComparison.OrdinalIgnoreCase) ||
                    flow.TargetId.StartsWith("SURPLUS:", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (instancesByRecipe.TryGetValue(flow.SourceId, out var prods))
                {
                    foreach (var prod in prods)
                        intermediateProducerIds.Add(prod.InstanceId);
                }
            }
            double beltCostPerCell = EstimateSolidBeltCostPerCell(catalog, routingOptions);
            bool hasFixedTemplate = autoSells.Any(a => a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize);
            bool canAutoReplicateByCost = beltCostPerCell > 0.0 && hasFixedTemplate;

            int maxAutoCopies = autoSells.All(a => a.PurchasePrice <= 1e-6)
                ? System.Math.Max(8, System.Math.Min(sellDemands.Count, 16))
                : 4;
            int upperCap = System.Math.Max(autoSells.Count, System.Math.Min(sellDemands.Count, maxAutoCopies));
            int maxDesired = minSellZoneCount.HasValue
                ? upperCap
                : (canAutoReplicateByCost ? upperCap : autoSells.Count);
            int minDesired = minSellZoneCount.HasValue
                ? System.Math.Clamp(minSellZoneCount.Value, autoSells.Count, maxDesired)
                : autoSells.Count;

            List<FixedAnchor>? bestSellSet = null;
            double bestCombinedCost = double.PositiveInfinity;
            int noImproveStreak = 0;

            for (int targetCount = minDesired; targetCount <= maxDesired; targetCount++)
            {
                var templatesForK = BuildSellTemplatesForCount(autoSells, targetCount);
                var clusters = PartitionDemandsAcrossAnchors(sellDemands, templatesForK.Count);
                var trialSpace = workingSpace;
                var trialPlaced = new List<FixedAnchor>(templatesForK.Count);
                double totalDistCost = 0.0;
                int totalDirect = 0;

                for (int i = 0; i < templatesForK.Count; i++)
                {
                    var placed = FindBestPlacementForAnchor(
                        templatesForK[i], clusters[i], layout, trialSpace,
                        portIndex, baseUsedBox, routingOptions, minTransportSpan, intermediateProducerIds);
                    trialSpace = trialSpace.WithAnchor(placed);
                    trialPlaced.Add(placed);

                    var (distCells, directHits) = EstimateClusterDistanceCells(placed, clusters[i], layout, intermediateProducerIds);
                    totalDistCost += distCells;
                    totalDirect += directHits;
                }

                int extraCount = templatesForK.Count - autoSells.Count;
                double extraAnchorMoney = templatesForK.Skip(autoSells.Count).Sum(t => t.PurchasePrice);
                double combinedCost;

                if (extraAnchorMoney > 0.0 || beltCostPerCell > 0.0)
                {
                    double effectiveBeltCellCost = beltCostPerCell > 0.0 ? beltCostPerCell : 1.0;
                    combinedCost = extraAnchorMoney + totalDistCost * effectiveBeltCellCost - totalDirect * effectiveBeltCellCost * 2.0;
                }
                else
                {
                    // Sem precos cadastrados: so cria copia extra se economizar pelo menos ~6 celulas de esteira por copia
                    combinedCost = totalDistCost + extraCount * 6.0 - totalDirect * 2.0;
                }

                if (combinedCost < bestCombinedCost - 1e-6)
                {
                    bestCombinedCost = combinedCost;
                    bestSellSet = trialPlaced;
                    noImproveStreak = 0;
                }
                else
                {
                    noImproveStreak++;
                    if (targetCount >= minDesired + 2 && noImproveStreak >= 3)
                        break;
                }
            }

            if (bestSellSet is not null)
            {
                foreach (var placed in bestSellSet)
                {
                    workingSpace = workingSpace.WithAnchor(placed);
                    if (autoSells.Any(a => string.Equals(a.InstanceId, placed.InstanceId, StringComparison.OrdinalIgnoreCase)))
                        placedAnchorsById[placed.InstanceId] = placed;
                    else
                        extraGeneratedAnchors.Add(placed);
                }
            }
        }

        // 2. Auto-posiciona InputSources
        var autoSources = autoAnchors.Where(a => a.Kind == FixedAnchorKind.InputSource).ToList();
        if (autoSources.Count > 0)
        {
            var rawDemands = CollectRawDemands(catalog, plan, instancesByRecipe);
            var clusters = PartitionDemandsAcrossAnchors(rawDemands, autoSources.Count);

            for (int i = 0; i < autoSources.Count; i++)
            {
                var placed = FindBestPlacementForAnchor(
                    autoSources[i], clusters[i], layout, workingSpace,
                    portIndex, baseUsedBox, routingOptions, minTransportSpan);

                workingSpace = workingSpace.WithAnchor(placed);
                placedAnchorsById[placed.InstanceId] = placed;
            }
        }

        // 3. Qualquer outra ancora auto mantem-se intacta
        foreach (var other in autoAnchors.Where(a => !placedAnchorsById.ContainsKey(a.InstanceId)))
        {
            workingSpace = workingSpace.WithAnchor(other);
            placedAnchorsById[other.InstanceId] = other;
        }

        var orderedFinalAnchors = cleanTemplateSpace.FixedAnchors
            .Select(orig => placedAnchorsById.TryGetValue(orig.InstanceId, out var updated) ? updated : orig)
            .Concat(extraGeneratedAnchors)
            .ToList();

        return cleanTemplateSpace.WithReplacedAnchors(orderedFinalAnchors);
    }

    private static List<FixedAnchor> BuildSellTemplatesForCount(List<FixedAnchor> baseAutoSells, int targetCount)
    {
        var list = new List<FixedAnchor>(targetCount);
        list.AddRange(baseAutoSells);
        if (targetCount <= baseAutoSells.Count) return list;

        var cheapestTemplate = baseAutoSells.OrderBy(a => a.PlacementMode == AnchorPlacementMode.AutoPlaceFixedSize ? 0 : 1).ThenBy(a => a.PurchasePrice).First();
        for (int k = baseAutoSells.Count + 1; k <= targetCount; k++)
        {
            list.Add(cheapestTemplate.WithIdentityAndPlacement(
                $"{cheapestTemplate.InstanceId}#auto{k}",
                $"{cheapestTemplate.DisplayName} #{k}",
                cheapestTemplate.Origin));
        }
        return list;
    }

    private static double EstimateSolidBeltCostPerCell(FactoryCatalog catalog, RoutingOptions? routingOptions)
    {
        var pieces = routingOptions?.TransportPieces ?? catalog.TransportPieces.Values.ToList();
        double minPerCell = double.PositiveInfinity;
        foreach (var p in pieces)
        {
            if (p.ChannelId != "solid" || p.IsTeleporter || p.IsJunctionOnly) continue;
            double unitMoney = p.EstimateUnitMoneyCost(catalog);
            if (unitMoney <= 0.0) continue;
            int span = System.Math.Max(1, System.Math.Max(
                p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1,
                p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1));
            double perCell = unitMoney / span;
            if (perCell < minPerCell) minPerCell = perCell;
        }
        return double.IsFinite(minPerCell) ? minPerCell : 0.0;
    }

    private static (double DistCells, int DirectHits) EstimateClusterDistanceCells(
        FixedAnchor anchor,
        List<DemandEndpoint> demands,
        FactoryLayout layout,
        HashSet<string>? intermediateProducerIds = null)
    {
        var ports = anchor.GetExternalPorts();
        double totalDist = 0.0;
        int direct = 0;
        foreach (var d in demands)
        {
            bool forbidDirect = intermediateProducerIds is { Count: > 0 } &&
                layout.GetPlaceableIdsAt(d.Port.WorldCell).Any(intermediateProducerIds.Contains);
            double best = 30.0;
            bool isDirect = false;
            foreach (var ap in ports)
            {
                if (!d.Port.Definition.CanConnectTo(ap.Definition)) continue;
                if (!forbidDirect && layout.Physics.AllowDirectCoupling && d.Port.IsDirectlyConnectedTo(ap))
                {
                    best = 0.0;
                    isDirect = true;
                    break;
                }
                double dist = d.Port.ExternalNeighborCell.ManhattanDistanceTo(ap.ExternalNeighborCell) + 1;
                if (dist < best) best = dist;
            }
            totalDist += best;
            if (isDirect) direct++;
        }
        return (totalDist, direct);
    }

    private static FixedAnchor FindBestPlacementForAnchor(
        FixedAnchor template,
        List<DemandEndpoint> demands,
        FactoryLayout layout,
        BuildSpace workingSpace,
        MachinePortSpatialIndex portIndex,
        BoundingBox3D baseUsedBox,
        RoutingOptions? routingOptions,
        int minTransportSpan,
        HashSet<string>? intermediateProducerIds = null)
    {
        double beltCap = template.AutoPortChannel == FlowChannel.Solid && template.AutoPortCustomChannelId is null
            ? routingOptions?.MaxChannelRatePerCell ?? layout.Physics.MaxBeltRatePerSecond
            : double.PositiveInfinity;
        double effectiveCap = System.Math.Min(
            double.IsFinite(beltCap) ? beltCap : double.PositiveInfinity,
            double.IsFinite(template.AutoPortMaxRate) ? template.AutoPortMaxRate : double.PositiveInfinity);

        bool allowMixed = layout.Physics.AllowMixedItemsOnLine && template.AutoPortAcceptsMultipleItems;
        int neededPorts = ComputeRequiredPorts(demands, effectiveCap, allowMixed);

        var variants = GenerateSizeVariants(template, neededPorts, demands.Count, layout.Ruleset);
        var demandPortKeys = demands.Select(d => d.Port.Key).ToHashSet();
        var nearHits = new HashSet<int>();
        var tightHits = new HashSet<int>();

        FixedAnchor? bestAnchor = null;
        double bestScore = double.PositiveInfinity;

        foreach (var variant in variants)
        {
            for (int rot = 0; rot < 4; rot++)
            {
                var rotSize = GridTransform.RotateSizeY(variant.Size, rot);
                var candidates = GenerateCandidateOrigins(
                    variant, rot, rotSize, demands, layout, workingSpace, baseUsedBox, intermediateProducerIds);

                foreach (var origin in candidates)
                {
                    var candidate = template.WithPlacement(origin, variant.Size, rot, variant.Ports);
                    if (!IsValidAnchorPlacement(candidate, layout, workingSpace))
                        continue;

                    double score = ScoreCandidate(
                        candidate, demands, demandPortKeys, neededPorts, layout, workingSpace, portIndex,
                        nearHits, tightHits, baseUsedBox, minTransportSpan, intermediateProducerIds);

                    if (score < bestScore - 1e-9)
                    {
                        bestScore = score;
                        bestAnchor = candidate;
                    }
                }
            }
        }

        // fullPlotAnchorFallback: varredura completa da plot se o perimetro imediato nao tinha vaga livre
        if (bestAnchor is null)
        {
            var overall = workingSpace.OverallBounds;
            bool is3D = layout.Ruleset.Is3D;
            foreach (var variant in variants)
            {
                for (int rot = 0; rot < 4; rot++)
                {
                    var rotSize = GridTransform.RotateSizeY(variant.Size, rot);
                    int maxY = is3D ? overall.MaxExclusive.Y - rotSize.Y : overall.Min.Y;
                    for (int y = overall.Min.Y; y <= maxY; y++)
                    {
                        for (int z = overall.Min.Z; z <= overall.MaxExclusive.Z - rotSize.Z; z++)
                        {
                            for (int x = overall.Min.X; x <= overall.MaxExclusive.X - rotSize.X; x++)
                            {
                                var candidate = template.WithPlacement(new GridCoord3D(x, y, z), variant.Size, rot, variant.Ports);
                                if (!IsValidAnchorPlacement(candidate, layout, workingSpace)) continue;
                                double score = ScoreCandidate(
                                    candidate, demands, demandPortKeys, neededPorts, layout, workingSpace, portIndex,
                                    nearHits, tightHits, baseUsedBox, minTransportSpan, intermediateProducerIds);
                                if (score < bestScore - 1e-9)
                                {
                                    bestScore = score;
                                    bestAnchor = candidate;
                                }
                            }
                        }
                        if (bestAnchor is not null) break;
                    }
                }
                if (bestAnchor is not null) break;
            }
        }

        return bestAnchor ?? template;
    }

    private static int ComputeRequiredPorts(List<DemandEndpoint> demands, double effectiveCap, bool allowMixed)
    {
        if (demands.Count == 0) return 1;

        if (allowMixed)
        {
            double totalRate = demands.Sum(d => d.RatePerSecond);
            int byCap = double.IsFinite(effectiveCap) && effectiveCap > 1e-9
                ? (int)System.Math.Ceiling(totalRate / effectiveCap - 1e-9)
                : 1;
            return System.Math.Max(1, byCap);
        }

        int sumByItem = 0;
        foreach (var grp in demands.GroupBy(d => d.ItemId, StringComparer.OrdinalIgnoreCase))
        {
            double itemRate = grp.Sum(x => x.RatePerSecond);
            int lines = double.IsFinite(effectiveCap) && effectiveCap > 1e-9
                ? (int)System.Math.Ceiling(itemRate / effectiveCap - 1e-9)
                : 1;
            sumByItem += System.Math.Max(1, lines);
        }
        return System.Math.Max(1, sumByItem);
    }

    private static List<SizeVariant> GenerateSizeVariants(
        FixedAnchor template,
        int neededPorts,
        int demandPortCount,
        GameRuleset ruleset)
    {
        if (template.PlacementMode != AnchorPlacementMode.AutoPlaceVariableSize)
        {
            var fixedPorts = template.Ports.Count > 0 || template.Kind == FixedAnchorKind.Obstacle || template.UseManualPorts
                ? template.Ports.ToList()
                : template.BuildAutoPortsForSize(template.UnrotatedSize, template.AutoPortFace);
            return new List<SizeVariant>
            {
                new(template.UnrotatedSize, template.AutoPortFace, fixedPorts)
            };
        }

        int minX = System.Math.Max(template.MinSize.X, template.ManualPortMinSize.X);
        int maxX = template.MaxSize.X;
        int minY = ruleset.Is3D ? System.Math.Max(template.MinSize.Y, template.ManualPortMinSize.Y) : 1;
        int maxY = ruleset.Is3D ? template.MaxSize.Y : 1;
        int minZ = System.Math.Max(template.MinSize.Z, template.ManualPortMinSize.Z);
        int maxZ = template.MaxSize.Z;
        if (minX > maxX || minY > maxY || minZ > maxZ ||
            (!ruleset.Is3D && template.ManualPortMinSize.Y > 1))
            return [];

        var rawList = new List<(GridCoord3D Size, Direction3D Face)>();
        var seen = new HashSet<(GridCoord3D, Direction3D)>();

        void Add(int sx, int sy, int sz, Direction3D face)
        {
            sx = System.Math.Clamp(sx, minX, maxX);
            sy = System.Math.Clamp(sy, minY, maxY);
            sz = System.Math.Clamp(sz, minZ, maxZ);
            var key = (new GridCoord3D(sx, sy, sz), face);
            if (seen.Add(key))
                rawList.Add(key);
        }

        var face = template.AutoPortFace;
        if (face is Direction3D.Up or Direction3D.Down)
        {
            // Superfície superior/inferior: área X * Z
            int targetSide = System.Math.Max(1, (int)System.Math.Ceiling(System.Math.Sqrt(neededPorts)));
            Add(minX, minY, minZ, face);
            Add(targetSide, minY, targetSide, face);
            Add(neededPorts, minY, minZ, face);
            Add(minX, minY, neededPorts, face);
            Add(maxX, minY, maxZ, face);
        }
        else
        {
            bool faceSpansX = face is Direction3D.North or Direction3D.South;
            int maxSpan = faceSpansX ? maxX : maxZ;

            // Se a face escolhida tiver Max menor que o outro eixo e não couber neededPorts, permite usar a face do eixo maior
            if (maxSpan < neededPorts && (faceSpansX ? maxZ : maxX) > maxSpan)
            {
                face = faceSpansX ? Direction3D.West : Direction3D.North;
                faceSpansX = !faceSpansX;
            }

            var spans = new HashSet<int>
            {
                neededPorts,
                neededPorts + 1,
                System.Math.Max(neededPorts, demandPortCount),
                faceSpansX ? minX : minZ,
                faceSpansX ? maxX : maxZ
            };

            foreach (int sp in spans.OrderBy(v => v))
            {
                if (faceSpansX) Add(sp, minY, minZ, face);
                else Add(minX, minY, sp, face);
            }
        }

        var variants = new List<SizeVariant>(rawList.Count);
        foreach (var (sz, f) in rawList.OrderBy(x => x.Size.X * x.Size.Y * x.Size.Z))
        {
            var ports = template.BuildAutoPortsForSize(sz, f);
            variants.Add(new SizeVariant(sz, f, ports));
        }

        return variants;
    }

    private static HashSet<GridCoord3D> GenerateCandidateOrigins(
        SizeVariant variant,
        int rot,
        GridCoord3D rotSize,
        List<DemandEndpoint> demands,
        FactoryLayout layout,
        BuildSpace space,
        BoundingBox3D baseUsedBox,
        HashSet<string>? intermediateProducerIds = null)
    {
        var candidates = new HashSet<GridCoord3D>();
        var overall = space.OverallBounds;
        bool is3D = layout.Ruleset.Is3D;
        int maxAllowedY = is3D ? overall.MaxExclusive.Y - rotSize.Y : overall.Min.Y;

        void TryAdd(int x, int y, int z)
        {
            if (x < overall.Min.X || x + rotSize.X > overall.MaxExclusive.X) return;
            if (z < overall.Min.Z || z + rotSize.Z > overall.MaxExclusive.Z) return;
            if (y < overall.Min.Y || y > maxAllowedY) return;
            candidates.Add(new GridCoord3D(x, y, z));
        }

        // Pré-calcula portas locais rotacionadas do candidato
        var relPorts = variant.Ports.Select(p => (
            Port: p,
            RelOffset: GridTransform.RotateLocalCoordY(p.LocalOffset, variant.Size, rot),
            WorldFace: p.Face.RotateClockwiseY(rot)
        )).ToList();

        // 1. Alinhamento direto (distância 0) e corredores curtos (1..3) em frente a cada porta produtora/consumidora
        foreach (var d in demands)
        {
            bool forbidDirect = intermediateProducerIds is { Count: > 0 } &&
                layout.GetPlaceableIdsAt(d.Port.WorldCell).Any(intermediateProducerIds.Contains);
            int minGap = forbidDirect ? 2 : 0;
            var ext = d.Port.ExternalNeighborCell;
            var dirVec = d.Port.WorldFace.ToUnitVector();
            var perpVec = d.Port.WorldFace.IsVertical()
                ? new GridCoord3D(1, 0, 0)
                : d.Port.WorldFace.RotateClockwiseY(1).ToUnitVector();

            foreach (var rp in relPorts)
            {
                if (!d.Port.Definition.CanConnectTo(rp.Port)) continue;

                // Acoplamento frente-a-frente (gap=0) somente para produtor final; intermediario mantem corredor livre
                if (rp.WorldFace == d.Port.WorldFace.Opposite())
                {
                    for (int gap = minGap; gap <= 4; gap++)
                    {
                        var targetPortCell = new GridCoord3D(
                            ext.X + dirVec.X * gap,
                            ext.Y + dirVec.Y * gap,
                            ext.Z + dirVec.Z * gap);

                        for (int lat = -1; lat <= 1; lat++)
                        {
                            var org = new GridCoord3D(
                                targetPortCell.X - rp.RelOffset.X + perpVec.X * lat,
                                targetPortCell.Y - rp.RelOffset.Y,
                                targetPortCell.Z - rp.RelOffset.Z + perpVec.Z * lat);
                            TryAdd(org.X, org.Y, org.Z);
                            if (is3D) TryAdd(org.X, overall.Min.Y, org.Z);
                        }
                    }
                }

                // Captura aérea em queda livre (abaixo da saída produtora)
                if (is3D && layout.Ruleset.SupportsFreefall && rp.Port.CapturesAirborne && rp.WorldFace == Direction3D.Up)
                {
                    for (int forward = 0; forward <= 3; forward++)
                    {
                        int tx = ext.X + dirVec.X * forward - rp.RelOffset.X;
                        int tz = ext.Z + dirVec.Z * forward - rp.RelOffset.Z;
                        TryAdd(tx, overall.Min.Y, tz);
                        foreach (var plat in space.Platforms)
                        {
                            if (plat.FloorY < d.Port.WorldCell.Y)
                                TryAdd(tx, plat.FloorY, tz);
                        }
                    }
                }
            }
        }

        // 2. Perímetro imediato das máquinas posicionadas (Norte, Sul, Leste, Oeste)
        var yLevels = new HashSet<int> { overall.Min.Y };
        if (is3D)
        {
            yLevels.Add(baseUsedBox.Min.Y);
            foreach (var plat in space.Platforms) yLevels.Add(plat.FloorY);
        }

        foreach (int y in yLevels)
        {
            for (int gap = 0; gap <= 2; gap++)
            {
                for (int x = baseUsedBox.Min.X - rotSize.X; x <= baseUsedBox.MaxExclusive.X; x += System.Math.Max(1, rotSize.X / 2))
                {
                    TryAdd(x, y, baseUsedBox.Min.Z - rotSize.Z - gap);
                    TryAdd(x, y, baseUsedBox.MaxExclusive.Z + gap);
                }
                for (int z = baseUsedBox.Min.Z - rotSize.Z; z <= baseUsedBox.MaxExclusive.Z; z += System.Math.Max(1, rotSize.Z / 2))
                {
                    TryAdd(baseUsedBox.Min.X - rotSize.X - gap, y, z);
                    TryAdd(baseUsedBox.MaxExclusive.X + gap, y, z);
                }
            }
        }

        // 3. Fallback: varredura rápida da plot se poucos candidatos foram gerados
        if (candidates.Count < 12)
        {
            int stepX = System.Math.Max(1, overall.Size.X / 10);
            int stepZ = System.Math.Max(1, overall.Size.Z / 10);
            foreach (int y in yLevels)
                for (int z = overall.Min.Z; z <= overall.MaxExclusive.Z - rotSize.Z; z += stepZ)
                    for (int x = overall.Min.X; x <= overall.MaxExclusive.X - rotSize.X; x += stepX)
                        TryAdd(x, y, z);
        }

        return candidates;
    }

    private static bool IsValidAnchorPlacement(FixedAnchor candidate, FactoryLayout layout, BuildSpace space)
    {
        var bounds = candidate.Bounds;
        if (!layout.Ruleset.ValidatePlacement(candidate, space).IsValid)
            return false;

        var max = bounds.MaxExclusive;
        for (int y = bounds.Min.Y; y < max.Y; y++)
            for (int z = bounds.Min.Z; z < max.Z; z++)
                for (int x = bounds.Min.X; x < max.X; x++)
                    if (layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, y, z)))
                        return false;

        if (layout.Ruleset is Voxel3DRuleset { RequireGroundOrSupport: true } && bounds.Min.Y > 0)
        {
            bool supported = false;
            int supportY = bounds.Min.Y - 1;
            for (int z = bounds.Min.Z; z < max.Z && !supported; z++)
                for (int x = bounds.Min.X; x < max.X && !supported; x++)
                    if (space.HasPlatformSupportAt(new GridCoord3D(x, bounds.Min.Y, z)) ||
                        layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, supportY, z)))
                        supported = true;

            if (!supported) return false;
        }

        return true;
    }

    private static int ComputeMinSolidTransportSpan(RoutingOptions? routingOptions)
    {
        var pieces = routingOptions?.TransportPieces;
        if (pieces is null || pieces.Count == 0) return 1;
        int minSpan = int.MaxValue;
        foreach (var p in pieces)
        {
            if (p.ChannelId != "solid" || p.IsTeleporter || p.IsJunctionOnly) continue;
            int sx = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
            int sz = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
            int narrow = System.Math.Min(sx, sz);
            if (narrow < minSpan) minSpan = narrow;
        }
        return System.Math.Max(1, minSpan == int.MaxValue ? 1 : minSpan);
    }

    private static double ScoreCandidate(
        FixedAnchor candidate,
        List<DemandEndpoint> demands,
        HashSet<(GridCoord3D, Direction3D, string)> demandPortKeys,
        int neededPorts,
        FactoryLayout layout,
        BuildSpace space,
        MachinePortSpatialIndex portIndex,
        HashSet<int> nearHits,
        HashSet<int> tightHits,
        BoundingBox3D baseUsedBox,
        int minTransportSpan = 1,
        HashSet<string>? intermediateProducerIds = null)
    {
        var anchorPorts = candidate.GetExternalPorts();
        var bounds = candidate.Bounds;
        bool IsIntermediatePort(WorldPort wp) =>
            intermediateProducerIds is { Count: > 0 } &&
            layout.GetPlaceableIdsAt(wp.WorldCell).Any(intermediateProducerIds.Contains);

        // 1. Conta portas acessíveis (vizinho livre na plot ou diretamente acoplado a uma máquina compatível)
        var accessiblePorts = new List<WorldPort>(anchorPorts.Count);
        foreach (var ap in anchorPorts)
        {
            var ext = ap.ExternalNeighborCell;
            if (!space.Contains(ext) || space.IsCellOccupiedByAnchor(ext))
                continue;

            if (!layout.IsCellOccupiedByPlaceable(ext))
            {
                accessiblePorts.Add(ap);
            }
            else if (layout.Physics.AllowDirectCoupling && demands.Any(d => !IsIntermediatePort(d.Port) && d.Port.IsDirectlyConnectedTo(ap)))
            {
                accessiblePorts.Add(ap);
            }
        }

        double score = 0.0;

        // Penalidade pesada se não oferecer portas suficientes ou acessíveis para o throughput exigido
        if (anchorPorts.Count < neededPorts)
            score += (neededPorts - anchorPorts.Count) * 220.0;
        if (accessiblePorts.Count < neededPorts)
            score += (neededPorts - accessiblePorts.Count) * 260.0;

        if (accessiblePorts.Count < System.Math.Max(neededPorts, demands.Count))
        {
            int blockedPorts = anchorPorts.Count - accessiblePorts.Count;
            if (blockedPorts > 0)
                score += blockedPorts * 6.0;
        }
        score += bounds.Min.Y * 4.5;

        // 2. Evita selar portas de máquinas que NÃO se conectam diretamente com esta âncora
        var directlyCoupledOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directlyCoupledDemands = new HashSet<(GridCoord3D, Direction3D, string)>();
        if (layout.Physics.AllowDirectCoupling)
        {
            foreach (var d in demands)
            {
                if (IsIntermediatePort(d.Port)) continue;
                if (anchorPorts.Any(ap => d.Port.Definition.CanConnectTo(ap.Definition) && d.Port.IsDirectlyConnectedTo(ap)))
                {
                    directlyCoupledDemands.Add(d.Port.Key);
                    foreach (var oid in layout.GetPlaceableIdsAt(d.Port.WorldCell))
                        directlyCoupledOwners.Add(oid);
                }
            }
        }

        static string? ResolvePortBufferId(MachineInstance mi, string portId) =>
            mi.Definition.InputPaths.TryGetValue(portId, out var path) ? path.BufferId : null;

        bool HasAlternativeFreeInputForSameBuffer(IPlaceable ownerPl, WorldPort blockedPort, bool requireHorizontal)
        {
            string? targetBuffer = ownerPl is MachineInstance mi ? ResolvePortBufferId(mi, blockedPort.Definition.Id) : null;
            foreach (var other in ownerPl.GetExternalPorts())
            {
                if (other.Definition.Direction == PortDirection.Output) continue;
                if (other.Key.Equals(blockedPort.Key)) continue;
                if (ownerPl is MachineInstance miOther)
                {
                    if (miOther.Definition.IsBypassInput(other.Definition.Id)) continue;
                    if (targetBuffer is not null)
                    {
                        string? otherBuffer = ResolvePortBufferId(miOther, other.Definition.Id);
                        if (!string.Equals(otherBuffer, targetBuffer, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                }
                if (requireHorizontal && other.WorldFace.IsVertical()) continue;
                var ext = other.ExternalNeighborCell;
                if (bounds.Contains(ext) || !space.Contains(ext) ||
                    layout.IsCellOccupiedByPlaceable(ext) || space.IsCellOccupiedByAnchor(ext))
                    continue;
                return true;
            }
            return false;
        }

        portIndex.CollectHits(bounds, nearHits, tightHits);

        foreach (int idx in tightHits)
        {
            var mp = portIndex.Ports[idx];
            string? ownerId = portIndex.OwnerIds[idx];
            if (mp.Definition.Direction != PortDirection.Input)
            {
                if (ownerId is null || !directlyCoupledOwners.Contains(ownerId))
                {
                    bool isIntermTight = ownerId is not null && intermediateProducerIds is { Count: > 0 } && intermediateProducerIds.Contains(ownerId);
                    score += isIntermTight ? 900.0 : (demandPortKeys.Contains(mp.Key) ? 320.0 : 220.0);
                }
            }
            else if (ownerId is not null && layout.Placeables.TryGetValue(ownerId, out var inOwnerPl) &&
                     !portIndex.IsBypassInput[idx] &&
                     !HasAlternativeFreeInputForSameBuffer(inOwnerPl, mp, requireHorizontal: true))
            {
                score += 180.0;
            }
        }

        foreach (int idx in nearHits)
        {
            var mp = portIndex.Ports[idx];
            string? ownerId = portIndex.OwnerIds[idx];
            if (directlyCoupledDemands.Contains(mp.Key)) continue;

            // Portas secundárias/bypass na mesma face de uma máquina que já acopla direto com esta âncora não são bloqueio,
            // mas jamais deve selar a última entrada horizontal de um buffer (ex.: entradas laterais de montadoras multi-buffer).
            if (ownerId is not null && directlyCoupledOwners.Contains(ownerId))
            {
                if (mp.Definition.Direction != PortDirection.Input)
                    continue;
                if (layout.Placeables.TryGetValue(ownerId, out var coupledPl) &&
                    (portIndex.IsBypassInput[idx] ||
                     HasAlternativeFreeInputForSameBuffer(coupledPl, mp, requireHorizontal: !mp.WorldFace.IsVertical())))
                {
                    continue;
                }
            }

            if (mp.Definition.Direction != PortDirection.Input)
            {
                bool isIntermOut = ownerId is not null && intermediateProducerIds is { Count: > 0 } && intermediateProducerIds.Contains(ownerId);
                score += isIntermOut ? 2500.0 : 450.0;
            }
            else if (ownerId is not null && layout.Placeables.TryGetValue(ownerId, out var ownerPl))
            {
                if (portIndex.IsBypassInput[idx])
                    continue;

                bool hasOtherFreeHoriz = HasAlternativeFreeInputForSameBuffer(ownerPl, mp, requireHorizontal: !mp.WorldFace.IsVertical());
                score += (mp.Definition.Required || !hasOtherFreeHoriz) ? 450.0 : 1.5;
            }
            else
            {
                score += mp.Definition.Required ? 450.0 : 1.5;
            }
        }

        // 3. Soma das distâncias ponderadas por vazão para cada demanda atribuída
        var usedPortLoad = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var portsPool = accessiblePorts.Count > 0 ? accessiblePorts : anchorPorts.ToList();

        foreach (var d in demands)
        {
            double bestDistCost = 200.0;
            string? chosenPortId = null;

            foreach (var ap in portsPool)
            {
                if (!d.Port.Definition.CanConnectTo(ap.Definition)) continue;

                double cost;
                if (layout.Physics.AllowDirectCoupling && !IsIntermediatePort(d.Port) && d.Port.IsDirectlyConnectedTo(ap))
                {
                    cost = -15.0; // Recompensa forte por acoplamento direto (0 esteiras!)
                }
                else if (ap.Definition.CapturesAirborne && ap.WorldFace == Direction3D.Up && layout.Ruleset.SupportsFreefall &&
                         d.Port.WorldCell.Y > ap.WorldCell.Y &&
                         System.Math.Abs(d.Port.WorldCell.X - ap.WorldCell.X) + System.Math.Abs(d.Port.WorldCell.Z - ap.WorldCell.Z) <= 3)
                {
                    int hDist = System.Math.Abs(d.Port.WorldCell.X - ap.WorldCell.X) + System.Math.Abs(d.Port.WorldCell.Z - ap.WorldCell.Z);
                    int vDist = d.Port.WorldCell.Y - ap.WorldCell.Y;
                    cost = hDist * 0.65 + vDist * 0.35;
                }
                else
                {
                    int manhattan = d.Port.ExternalNeighborCell.ManhattanDistanceTo(ap.ExternalNeighborCell) + 1;
                    cost = manhattan * (1.0 + System.Math.Min(d.RatePerSecond, 40.0) * 0.04);
                }

                // Incentiva espalhar linhas paralelas em portas distintas quando há múltiplas demandas
                int load = usedPortLoad.GetValueOrDefault(ap.Definition.Id, 0);
                cost += load * 1.4;

                if (cost < bestDistCost)
                {
                    bestDistCost = cost;
                    chosenPortId = ap.Definition.Id;
                }
            }

            if (chosenPortId is not null)
                usedPortLoad[chosenPortId] = usedPortLoad.GetValueOrDefault(chosenPortId) + 1;

            score += bestDistCost;
        }

        // 4. Compacidade: evita que SellZones de tamanho variável cresçam além do necessário
        score += bounds.Volume * 0.45;
        var expanded = baseUsedBox.Union(bounds);
        score += (expanded.Volume - baseUsedBox.Volume) * 0.02;

        BoundingBox3D? sameLevelBox = null;
        foreach (var pl in layout.Placeables.Values)
        {
            var pb = pl.Bounds;
            if (pb.Min.Y < bounds.MaxExclusive.Y && pb.MaxExclusive.Y > bounds.Min.Y)
                sameLevelBox = sameLevelBox.HasValue ? sameLevelBox.Value.Union(pb) : pb;
        }
        if (sameLevelBox.HasValue)
        {
            var levelExpanded = sameLevelBox.Value.Union(bounds);
            score += (levelExpanded.FootprintArea - sameLevelBox.Value.FootprintArea) * 0.08;
        }

        if (directlyCoupledOwners.Count > 0)
        {
            BoundingBox3D? coupledBox = null;
            foreach (var oid in directlyCoupledOwners)
            {
                if (layout.Placeables.TryGetValue(oid, out var cpl))
                    coupledBox = coupledBox.HasValue ? coupledBox.Value.Union(cpl.Bounds) : cpl.Bounds;
            }
            if (coupledBox.HasValue)
            {
                var cb = coupledBox.Value;
                int overhangX = System.Math.Max(0, cb.Min.X - bounds.Min.X) + System.Math.Max(0, bounds.MaxExclusive.X - cb.MaxExclusive.X);
                int overhangZ = System.Math.Max(0, cb.Min.Z - bounds.Min.Z) + System.Math.Max(0, bounds.MaxExclusive.Z - cb.MaxExclusive.Z);
                score += (overhangX + overhangZ) * 0.05;
            }
        }

        return score;
    }

    private static List<DemandEndpoint> CollectTargetDemands(
        FactoryCatalog catalog,
        ProductionPlan plan,
        FactoryLayout layout,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe)
    {
        var list = new List<DemandEndpoint>();
        foreach (var flow in plan.FlowRequirements)
        {
            if (!flow.TargetId.StartsWith("TARGET:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!instancesByRecipe.TryGetValue(flow.SourceId, out var producers) || producers.Count == 0) continue;

            var channel = catalog.Items.TryGetValue(flow.ItemId, out var itemDef) ? itemDef.Channel : FlowChannel.Solid;
            string channelId = itemDef?.ChannelId ?? channel.ToString().ToLowerInvariant();
            var itemTags = itemDef?.Tags ?? TagSet.Empty;
            string? fixedOutput = catalog.Recipes.GetValueOrDefault(flow.SourceId)?.GetOutputPort(flow.ItemId, itemTags);

            var outPorts = new List<WorldPort>();
            foreach (var m in producers)
            {
                var matching = m.GetExternalPorts()
                    .Where(p => (fixedOutput is null || p.Definition.Id == fixedOutput)
                        && p.Definition.AllowsItem(PortDirection.Output, channelId, flow.ItemId, itemTags))
                    .ToList();

                if (fixedOutput is null && m.Definition.OutputPriority.Count > 0)
                {
                    var top = TransportTopology.OrderMachineOutputs(layout, m, matching).FirstOrDefault();
                    if (top.Definition is not null) { outPorts.Add(top); continue; }
                }
                outPorts.AddRange(matching);
            }

            if (outPorts.Count == 0) continue;
            double ratePerPort = flow.RatePerSecond / outPorts.Count;
            foreach (var p in outPorts)
                list.Add(new DemandEndpoint(p, flow.ItemId, channelId, ratePerPort));
        }
        return list;
    }

    private static List<DemandEndpoint> CollectRawDemands(
        FactoryCatalog catalog,
        ProductionPlan plan,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe)
    {
        var list = new List<DemandEndpoint>();
        foreach (var flow in plan.FlowRequirements)
        {
            if (!flow.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!instancesByRecipe.TryGetValue(flow.TargetId, out var consumers) || consumers.Count == 0) continue;

            var channel = catalog.Items.TryGetValue(flow.ItemId, out var itemDef) ? itemDef.Channel : FlowChannel.Solid;
            string channelId = itemDef?.ChannelId ?? channel.ToString().ToLowerInvariant();
            var itemTags = itemDef?.Tags ?? TagSet.Empty;

            var inPorts = consumers
                .SelectMany(m => m.GetExternalPorts().Where(port => !m.Definition.IsBypassInput(port.Definition.Id)))
                .Where(p => p.Definition.Direction != PortDirection.Output
                    && string.Equals(p.Definition.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)
                    && p.Definition.ItemFilter.Allows(flow.ItemId, itemTags))
                .ToList();

            if (inPorts.Count == 0) continue;
            double ratePerPort = flow.RatePerSecond / inPorts.Count;
            foreach (var p in inPorts)
                list.Add(new DemandEndpoint(p, flow.ItemId, channelId, ratePerPort));
        }
        return list;
    }

    /// <summary>Divide demandas espacialmente entre K âncoras automáticas (farthest-point seeding determinístico).</summary>
    private static List<List<DemandEndpoint>> PartitionDemandsAcrossAnchors(List<DemandEndpoint> demands, int anchorCount)
    {
        var clusters = Enumerable.Range(0, anchorCount).Select(_ => new List<DemandEndpoint>()).ToList();
        if (anchorCount <= 1 || demands.Count == 0)
        {
            if (anchorCount >= 1) clusters[0].AddRange(demands);
            return clusters;
        }

        var ordered = demands
            .OrderBy(d => d.Port.WorldCell.X)
            .ThenBy(d => d.Port.WorldCell.Z)
            .ThenBy(d => d.Port.WorldCell.Y)
            .ToList();

        var seeds = new List<GridCoord3D> { ordered[0].Port.WorldCell };
        while (seeds.Count < System.Math.Min(anchorCount, ordered.Count))
        {
            GridCoord3D bestCell = ordered[0].Port.WorldCell;
            int bestMinDist = -1;
            foreach (var d in ordered)
            {
                int minDist = seeds.Min(s => s.ManhattanDistanceTo(d.Port.WorldCell));
                if (minDist > bestMinDist)
                {
                    bestMinDist = minDist;
                    bestCell = d.Port.WorldCell;
                }
            }
            seeds.Add(bestCell);
        }

        foreach (var d in ordered)
        {
            int bestCluster = 0;
            int bestDist = int.MaxValue;
            for (int c = 0; c < seeds.Count; c++)
            {
                int dist = seeds[c].ManhattanDistanceTo(d.Port.WorldCell);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestCluster = c;
                }
            }
            clusters[bestCluster].Add(d);
        }

        return clusters;
    }
}
