using System.Security.Cryptography;
using System.Text;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Layout;

/// <summary>Identifica fisicamente uma peça de transporte posicionada no mapa (tipo, origem e orientação).</summary>
public readonly record struct BuildGuidePieceKey(string PieceId, GridCoord3D Origin, Direction3D Heading)
{
    public bool Equals(BuildGuidePieceKey other) =>
        string.Equals(PieceId, other.PieceId, StringComparison.OrdinalIgnoreCase) &&
        Origin == other.Origin &&
        Heading == other.Heading;

    public override int GetHashCode() =>
        HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(PieceId), Origin, Heading);
}

/// <summary>Peça física deduplicada de transporte exibida em um bloco de montagem.</summary>
public sealed record BuildGuideTransportPiece(
    BuildGuidePieceKey Key,
    string DisplayName,
    IReadOnlyList<GridCoord3D> Cells,
    BoundingBox3D Bounds,
    IReadOnlyList<string> ItemIds,
    bool IsSidePickup);

/// <summary>Linha consolidada da lista de materiais (BOM) de um bloco ou da fábrica inteira.</summary>
public sealed record BuildGuideBomEntry(string Kind, string TypeId, string DisplayName, int Quantity);

/// <summary>Dois receptores disputam uma saída. A rota indica qual deve estar pronto primeiro.</summary>
public sealed record BuildGuideOrderHint(
    GridCoord3D ExitCell,
    BuildGuideTransportPiece Source,
    BuildGuideTransportPiece SameLevelReceiver,
    BuildGuideTransportPiece LowerReceiver,
    BuildGuideTransportPiece? FirstReceiver)
{
    public BuildGuideTransportPiece? LaterReceiver => FirstReceiver is not { } first
        ? null
        : first.Key == SameLevelReceiver.Key ? LowerReceiver : SameLevelReceiver;
}

/// <summary>Bloco de montagem agrupado por complexidade cognitiva e ordem construtiva de baixo para cima.</summary>
public sealed record BuildGuideStep(
    int Index,
    string Title,
    string Category,
    int MinY,
    int MaxY,
    BoundingBox3D Bounds,
    double ComplexityScore,
    int DecisionCount,
    IReadOnlyList<string> EntityIds,
    IReadOnlyList<BuildGuideTransportPiece> TransportPieces,
    IReadOnlyList<string> ItemIds,
    IReadOnlyList<BuildGuideBomEntry> Bom,
    string PlacementHint);

/// <summary>Plano completo de montagem passo a passo gerado a partir de um layout existente.</summary>
public sealed record BuildGuidePlan(
    string LayoutSignature,
    IReadOnlyList<BuildGuideStep> Steps,
    IReadOnlyList<BuildGuideBomEntry> TotalBom,
    int TotalPieceCount)
{
    public IReadOnlyList<BuildGuideOrderHint> OrderHints { get; init; } = [];
}

/// <summary>
/// Organiza um layout em blocos construtivos coesos (âncoras pareadas, baías intercaladas com seus
/// coletores, fileiras simétricas de máquinas, retiradas laterais agrupadas e linhas de transporte 3D
/// contínuas), ordenados de baixo para cima e sem backtracking espacial.
/// </summary>
public static class BuildGuidePlanner
{
    private const string KindAnchor = "Âncora";
    private const string KindMachine = "Máquina";
    private const string KindTransport = "Transporte";

    private const double MaxTransportComplexity = 8.0;
    private const int MaxStraightRunPieces = 36;
    private const int MaxMixedRunPieces = 14;
    private const int MaxAnchorRowCount = 32;
    private const int MaxAnchorPairedCount = 48;
    private const int MaxMachineRowCount = 16;
    private const int MaxSymmetricMachinePairCount = 20;
    private const int MaxSidePickupUnitsPerStep = 16;
    private const int MaxCollectorBayGap = 4;

    private sealed class MutableTransportPiece
    {
        public required BuildGuidePieceKey Key { get; init; }
        public required string DisplayName { get; init; }
        public HashSet<GridCoord3D> Cells { get; } = [];
        public SortedSet<string> ItemIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsSidePickup { get; set; }
    }

    private sealed record SidePickupUnit(
        string RouteId,
        int TapMinY,
        IReadOnlyList<BuildGuideTransportPiece> Pieces,
        BoundingBox3D Bounds,
        IReadOnlyList<string> ItemIds);

    private sealed record MachineRow(
        string MachineId,
        string DisplayName,
        int Rotation,
        bool AlongX,
        int FixedCoord,
        int RangeMin,
        int RangeMax,
        List<MachineInstance> Machines,
        BoundingBox3D Bounds);

    private sealed record AnchorRow(
        FixedAnchorKind Kind,
        string Label,
        GridCoord3D Size,
        bool AlongX,
        int FixedCoord,
        int RangeMin,
        int RangeMax,
        List<FixedAnchor> Anchors,
        BoundingBox3D Bounds);

    private sealed record OrderedStep(
        int SortFloorY,
        int CategoryOrder,
        int SpatialX,
        int SpatialZ,
        int SubOrder,
        BuildGuideStep Step);

    public static BuildGuidePlan Create(FactoryLayout layout, FactoryCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(catalog);

        var anchors = layout.Space.FixedAnchors
            .OrderBy(a => a.Origin.Y)
            .ThenBy(a => a.Kind)
            .ThenBy(a => a.Origin.Z)
            .ThenBy(a => a.Origin.X)
            .ThenBy(a => a.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var machines = layout.Placeables.Values
            .OfType<MachineInstance>()
            .OrderBy(m => m.Origin.Y)
            .ThenBy(m => m.Definition.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Origin.X)
            .ThenBy(m => m.Origin.Z)
            .ThenBy(m => m.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var transportPieces = CollectPhysicalTransportPieces(
            layout, catalog, out var routeSequences, out var routeDrops, out var sidePickupUnits);
        string signature = ComputeLayoutSignature(anchors, machines, transportPieces);

        var sidePickupKeys = sidePickupUnits
            .SelectMany(u => u.Pieces.Select(p => p.Key))
            .ToHashSet();

        // Peças de transporte comuns ainda não consumidas por coletores de baía.
        var remainingTransport = transportPieces
            .Where(t => !sidePickupKeys.Contains(t.Key))
            .ToDictionary(t => t.Key);

        var emitted = new List<OrderedStep>();

        var anchorFloors = anchors.GroupBy(a => a.Bounds.Min.Y).OrderBy(g => g.Key);
        foreach (var fg in anchorFloors)
            EmitAnchorSteps(fg.Key, fg.ToList(), emitted);

        var machineFloors = machines.GroupBy(m => m.Bounds.Min.Y).OrderBy(g => g.Key);
        foreach (var fg in machineFloors)
            EmitMachineAndBaySteps(fg.Key, fg.ToList(), catalog, remainingTransport, routeSequences, routeDrops, emitted);

        // Passagem de segurança: garante que nenhuma esteira no piso entre duas fileiras paralelas fique para depois das duas paredes.
        InsertEnclosedFloorBayPiecesBeforeSecondWall(machines, catalog, remainingTransport, routeSequences, routeDrops, emitted);

        EmitSidePickupSteps(sidePickupUnits, emitted);

        // Roteamento/agrupamento 3D contínuo para todas as peças de transporte restantes (sem fatiar por Y).
        if (remainingTransport.Count > 0)
            EmitConnectedTransportSteps(remainingTransport.Values.ToList(), catalog, routeSequences, routeDrops, emitted);

        emitted = MergeIdenticalTranslatedSmallSteps(emitted);

        var indexedSteps = emitted
            .OrderBy(e => e.SortFloorY)
            .ThenBy(e => e.CategoryOrder)
            .ThenBy(e => e.SpatialX)
            .ThenBy(e => e.SpatialZ)
            .ThenBy(e => e.SubOrder)
            .Select((e, idx) =>
            {
                var s = e.Step;
                int count = s.EntityIds.Count + s.TransportPieces.Count;
                // Blocos de 1 a 3 peças nunca devem ser rotulados como Moderado ou Detalhado.
                double clampedScore = count <= 3 ? System.Math.Min(s.ComplexityScore, 2.5) : s.ComplexityScore;
                return s with { Index = idx + 1, ComplexityScore = System.Math.Round(clampedScore, 2) };
            })
            .ToList();

        var totalBom = AggregateBom(indexedSteps.SelectMany(s => s.Bom));
        int totalPieces = anchors.Count + machines.Count + transportPieces.Count;

        return new BuildGuidePlan(signature, indexedSteps, totalBom, totalPieces)
        {
            OrderHints = CollectOrderHints(layout, catalog, transportPieces)
        };
    }

    private static IReadOnlyList<BuildGuideOrderHint> CollectOrderHints(
        FactoryLayout layout, FactoryCatalog catalog, List<BuildGuideTransportPiece> transportPieces)
    {
        var piecesByKey = transportPieces.ToDictionary(piece => piece.Key);
        var hints = new List<BuildGuideOrderHint>();
        var points = TransportTopology.DetectAmbiguousBuildOrderReceivers(layout, catalog.TransportPieces)
            .GroupBy(hit => (hit.ExitCell, hit.Source, hit.SameLevel, hit.Below))
            .OrderBy(g => g.Key.ExitCell.Y).ThenBy(g => g.Key.ExitCell.Z).ThenBy(g => g.Key.ExitCell.X);
        foreach (var point in points)
        {
            var (exit, source, sameLevel, below) = point.Key;
            if (!piecesByKey.TryGetValue(source, out var emitter) ||
                !piecesByKey.TryGetValue(sameLevel, out var direct) ||
                !piecesByKey.TryGetValue(below, out var lower))
                continue;

            var used = point.First().RouteReceiver;
            BuildGuideTransportPiece? first = null;
            if (point.All(hit => hit.RouteReceiver == used))
            {
                if (used == sameLevel) first = direct;
                else if (used == below) first = lower;
            }
            hints.Add(new BuildGuideOrderHint(exit, emitter, direct, lower, first));
        }

        // A mesma peça pode disputar saídas de pontos diferentes. Não recomende uma sequência circular.
        var mustPrecede = hints.Where(hint => hint.FirstReceiver is not null)
            .ToLookup(hint => hint.FirstReceiver!.Key, hint => hint.LaterReceiver!.Key);
        for (int i = 0; i < hints.Count; i++)
        {
            var hint = hints[i];
            if (hint.FirstReceiver is { } first && Reaches(hint.LaterReceiver!.Key, first.Key))
                hints[i] = hint with { FirstReceiver = null };
        }
        return hints;

        bool Reaches(BuildGuidePieceKey start, BuildGuidePieceKey target)
        {
            var seen = new HashSet<BuildGuidePieceKey>();
            var pending = new Stack<BuildGuidePieceKey>();
            pending.Push(start);
            while (pending.TryPop(out var key))
            {
                if (key == target) return true;
                if (!seen.Add(key)) continue;
                foreach (var next in mustPrecede[key]) pending.Push(next);
            }
            return false;
        }
    }

    private static bool IsFlatBelt(string pieceId, FactoryCatalog catalog) =>
        catalog.TransportPieces.TryGetValue(pieceId, out var def) &&
        def.IsFlatHorizontal &&
        !def.IsTeleporter &&
        def.TakeUnitsPerVolume == 0 &&
        def.StackSize == 1;

    private static List<BuildGuideTransportPiece> CollectPhysicalTransportPieces(
        FactoryLayout layout,
        FactoryCatalog catalog,
        out List<List<BuildGuidePieceKey>> routeSequences,
        out List<(BuildGuidePieceKey From, BuildGuidePieceKey To)> routeDrops,
        out List<SidePickupUnit> sidePickupUnits)
    {
        var byKey = new Dictionary<BuildGuidePieceKey, MutableTransportPiece>();
        routeSequences = [];
        routeDrops = [];
        var pickupKeysByRoute = new List<(string RouteId, List<BuildGuidePieceKey> Keys)>();

        foreach (var route in layout.Routes.Values.OrderBy(r => r.NetId, StringComparer.OrdinalIgnoreCase))
        {
            var seq = new List<BuildGuidePieceKey>();
            var routePickupKeys = new List<BuildGuidePieceKey>();
            bool isPickupRoute = route.IsSidePickup || route.Cells.Any(c => c.IsSidePickup);
            BuildGuidePieceKey? lastKey = null;
            int freefallGap = 0;

            foreach (var seg in route.Cells)
            {
                if (seg.Kind is TransportSegmentKind.MachineBypass or TransportSegmentKind.BallisticArc)
                {
                    lastKey = null;
                    freefallGap = 0;
                    continue;
                }
                if (seg.Kind == TransportSegmentKind.FreefallDrop)
                {
                    freefallGap++;
                    continue;
                }

                BuildGuidePieceKey key;
                string displayName;
                if (!string.IsNullOrWhiteSpace(seg.PieceId) &&
                    seg.PieceOrigin.HasValue &&
                    seg.PieceHeading.HasValue)
                {
                    string canonicalId = catalog.TransportPieces.TryGetValue(seg.PieceId, out var def)
                        ? def.Id
                        : seg.PieceId;
                    displayName = def?.DisplayName ?? seg.PieceId;
                    key = new BuildGuidePieceKey(canonicalId, seg.PieceOrigin.Value, seg.PieceHeading.Value);
                }
                else
                {
                    string fallbackId = !string.IsNullOrWhiteSpace(seg.PieceId) ? seg.PieceId : seg.Kind.ToString();
                    displayName = !string.IsNullOrWhiteSpace(seg.PieceId) && catalog.TransportPieces.TryGetValue(seg.PieceId, out var def)
                        ? def.DisplayName
                        : fallbackId;
                    key = new BuildGuidePieceKey(fallbackId, seg.Cell, seg.OutgoingDirection);
                }

                if (!byKey.TryGetValue(key, out var acc))
                {
                    acc = new MutableTransportPiece { Key = key, DisplayName = displayName };
                    byKey[key] = acc;
                }

                acc.Cells.Add(seg.Cell);
                if (!string.IsNullOrWhiteSpace(route.ItemId))
                    acc.ItemIds.Add(route.ItemId);
                if (isPickupRoute)
                    acc.IsSidePickup = true;

                if (lastKey.HasValue && lastKey.Value != key)
                {
                    if (freefallGap > 0)
                    {
                        if (freefallGap <= 3)
                            routeDrops.Add((lastKey.Value, key));
                        // Queda livre encerra a sequência direta, mas mantém ligação suave em routeDrops.
                        if (seq.Count > 0)
                        {
                            routeSequences.Add(seq);
                            seq = [];
                        }
                    }
                }

                if (seq.Count == 0 || seq[^1] != key)
                    seq.Add(key);
                if (isPickupRoute && (routePickupKeys.Count == 0 || routePickupKeys[^1] != key))
                    routePickupKeys.Add(key);

                lastKey = key;
                freefallGap = 0;
            }

            if (seq.Count > 0)
                routeSequences.Add(seq);
            if (isPickupRoute && routePickupKeys.Count > 0)
                pickupKeysByRoute.Add((route.NetId, routePickupKeys.Distinct().ToList()));
        }

        var pieceMap = byKey.Values.ToDictionary(
            acc => acc.Key,
            acc =>
            {
                var orderedCells = acc.Cells
                    .OrderBy(c => c.Y)
                    .ThenBy(c => c.Z)
                    .ThenBy(c => c.X)
                    .ToArray();
                return new BuildGuideTransportPiece(
                    acc.Key,
                    acc.DisplayName,
                    orderedCells,
                    BoundsOfCells(orderedCells),
                    acc.ItemIds.ToArray(),
                    acc.IsSidePickup);
            });

        // Empacota cada rota de retirada lateral como unidade atômica (tap + relé opcional).
        sidePickupUnits = [];
        var claimedPickup = new HashSet<BuildGuidePieceKey>();
        foreach (var (routeId, keys) in pickupKeysByRoute)
        {
            var unitPieces = keys
                .Where(k => claimedPickup.Add(k) && pieceMap.ContainsKey(k))
                .Select(k => pieceMap[k])
                .ToArray();
            if (unitPieces.Length == 0) continue;

            var tap = unitPieces[0];
            var items = unitPieces
                .SelectMany(p => p.ItemIds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            sidePickupUnits.Add(new SidePickupUnit(
                routeId,
                tap.Bounds.Min.Y,
                unitPieces,
                UnionBounds(unitPieces.Select(p => p.Bounds)),
                items));
        }

        return pieceMap.Values
            .OrderBy(p => p.Bounds.Min.Y)
            .ThenBy(p => p.Key.Origin.Z)
            .ThenBy(p => p.Key.Origin.X)
            .ThenBy(p => p.Key.PieceId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void EmitAnchorSteps(int floorY, List<FixedAnchor> anchors, List<OrderedStep> emitted)
    {
        if (anchors.Count == 0) return;

        var rows = new List<AnchorRow>();
        foreach (var group in anchors.GroupBy(a => (a.Kind, a.Bounds.Size)))
        {
            string label = group.Key.Kind switch
            {
                FixedAnchorKind.SellZone => "Zona de venda",
                FixedAnchorKind.InputSource => "Fonte externa",
                _ => group.Key.Kind.ToString()
            };
            var clusters = ClusterAlignedItems(
                group.ToList(),
                a => a.Bounds,
                a => a.Origin,
                gapAllowance: 6,
                maxCount: MaxAnchorRowCount);

            foreach (var (cluster, alongX) in clusters)
            {
                var bounds = UnionBounds(cluster.Select(a => a.Bounds));
                int fixedCoord = alongX ? cluster[0].Origin.Z : cluster[0].Origin.X;
                int minV = cluster.Min(a => alongX ? a.Origin.X : a.Origin.Z);
                int maxV = cluster.Max(a => alongX ? a.Bounds.MaxExclusive.X : a.Bounds.MaxExclusive.Z);
                rows.Add(new AnchorRow(group.Key.Kind, label, group.Key.Size, alongX, fixedCoord, minV, maxV, cluster, bounds));
            }
        }

        // Junta fileiras do mesmo tipo de âncora no mesmo andar quando o total cabe em um único passo alinhado.
        var orderedRows = rows.OrderBy(r => r.Kind).ThenBy(r => r.Bounds.Min.Z).ThenBy(r => r.Bounds.Min.X).ToList();
        var used = new bool[orderedRows.Count];
        for (int i = 0; i < orderedRows.Count; i++)
        {
            if (used[i]) continue;
            var group = new List<AnchorRow> { orderedRows[i] };
            used[i] = true;
            int total = orderedRows[i].Anchors.Count;

            for (int j = i + 1; j < orderedRows.Count; j++)
            {
                if (used[j]) continue;
                var cand = orderedRows[j];
                if (cand.Kind != orderedRows[i].Kind) continue;
                if (total + cand.Anchors.Count > MaxAnchorPairedCount) continue;
                group.Add(cand);
                total += cand.Anchors.Count;
                used[j] = true;
            }

            if (group.Count > 1)
            {
                var all = group.SelectMany(r => r.Anchors).ToList();
                var bounds = UnionBounds(group.Select(r => r.Bounds));
                string title = $"Y={floorY} · {all.Count}× {group[0].Label} ({group.Count} fileiras)";
                string hint = string.Join(" · ", group.Select(FormatAnchorRowShort));
                var bom = new[] { new BuildGuideBomEntry(KindAnchor, group[0].Kind.ToString(), group[0].Label, all.Count) };
                emitted.Add(new OrderedStep(
                    floorY, 0, bounds.Min.X, bounds.Min.Z, 0,
                    new BuildGuideStep(0, title, "Âncoras", bounds.Min.Y, bounds.MaxExclusive.Y - 1,
                        bounds, System.Math.Min(2.4, 1.0 + 0.05 * (all.Count - 1)), 1,
                        all.Select(a => a.InstanceId).ToArray(), [], [], bom, hint)));
            }
            else
            {
                var r1 = group[0];
                var bounds = r1.Bounds;
                string title = r1.Anchors.Count == 1
                    ? $"Y={floorY} · {r1.Label} ({r1.Anchors[0].DisplayName})"
                    : $"Y={floorY} · {r1.Anchors.Count}× {r1.Label} (alinhadas)";
                string hint = FormatAlignedPlacementHint(
                    r1.Anchors.Select(a => a.Origin).ToList(), floorY,
                    NormalizeRotationDegrees(r1.Anchors[0].RotationQuarterTurns), r1.AlongX);
                var bom = new[] { new BuildGuideBomEntry(KindAnchor, r1.Kind.ToString(), r1.Label, r1.Anchors.Count) };
                emitted.Add(new OrderedStep(
                    floorY, 0, bounds.Min.X, bounds.Min.Z, 0,
                    new BuildGuideStep(0, title, "Âncoras", bounds.Min.Y, bounds.MaxExclusive.Y - 1,
                        bounds, System.Math.Min(2.0, 1.0 + 0.06 * (r1.Anchors.Count - 1)), 1,
                        r1.Anchors.Select(a => a.InstanceId).ToArray(), [], [], bom, hint)));
            }
        }
    }

    private static void EmitMachineAndBaySteps(
        int floorY,
        List<MachineInstance> machines,
        FactoryCatalog catalog,
        Dictionary<BuildGuidePieceKey, BuildGuideTransportPiece> remainingTransport,
        List<List<BuildGuidePieceKey>> routeSequences,
        List<(BuildGuidePieceKey From, BuildGuidePieceKey To)> routeDrops,
        List<OrderedStep> emitted)
    {
        if (machines.Count == 0) return;

        // Agrupa somente por tipo físico e rotação dentro do tipo (nunca separa receitas espelhadas a/b).
        var rows = new List<MachineRow>();
        foreach (var typeGroup in machines.GroupBy(m => m.Definition.Id, StringComparer.OrdinalIgnoreCase))
        {
            string machineId = typeGroup.Key;
            string displayName = typeGroup.First().Definition.DisplayName;
            var allOfType = typeGroup.ToList();

            // Determina o eixo predominante de alinhamento do tipo inteiro neste andar.
            int distinctX = allOfType.Select(m => m.Origin.X).Distinct().Count();
            int distinctZ = allOfType.Select(m => m.Origin.Z).Distinct().Count();
            bool preferAlongX = distinctZ <= distinctX;

            foreach (var rotGroup in allOfType.GroupBy(m => m.RotationQuarterTurns))
            {
                var clusters = ClusterAlignedItems(
                    rotGroup.ToList(),
                    m => m.Bounds,
                    m => m.Origin,
                    gapAllowance: 4,
                    maxCount: MaxMachineRowCount,
                    forcedAlongX: preferAlongX);

                foreach (var (cluster, alongX) in clusters)
                {
                    var bounds = UnionBounds(cluster.Select(m => m.Bounds));
                    int fixedCoord = alongX ? cluster[0].Origin.Z : cluster[0].Origin.X;
                    int minV = cluster.Min(m => alongX ? m.Origin.X : m.Origin.Z);
                    int maxV = cluster.Max(m => alongX ? m.Bounds.MaxExclusive.X : m.Bounds.MaxExclusive.Z);
                    rows.Add(new MachineRow(machineId, displayName, rotGroup.Key, alongX, fixedCoord, minV, maxV, cluster, bounds));
                }
            }
        }

        // Ordena espacialmente (X depois Z) para eliminar qualquer backtracking entre colunas.
        rows = rows.OrderBy(r => r.Bounds.Min.X).ThenBy(r => r.Bounds.Min.Z).ToList();
        var used = new bool[rows.Count];

        for (int i = 0; i < rows.Count; i++)
        {
            if (used[i]) continue;
            var r1 = rows[i];

            // Procura a fileira paralela mais próxima do mesmo tipo (rotação oposta ou igual quando há baía coletora no corredor).
            int partnerIdx = -1;
            int bestGap = int.MaxValue;
            for (int j = i + 1; j < rows.Count; j++)
            {
                if (used[j]) continue;
                var cand = rows[j];
                if (!string.Equals(r1.MachineId, cand.MachineId, StringComparison.OrdinalIgnoreCase)) continue;
                if (r1.AlongX != cand.AlongX) continue;
                bool oppositeRot = ((r1.Rotation + 2) % 4) == cand.Rotation;
                bool sameRot = r1.Rotation == cand.Rotation;
                if (!oppositeRot && !sameRot) continue;
                if (!HasIntervalOverlap(r1.RangeMin, r1.RangeMax, cand.RangeMin, cand.RangeMax, 0.5)) continue;

                int gap = ComputeGapBetweenParallelRows(r1.Bounds, cand.Bounds, r1.AlongX);
                if (gap < 1 || gap >= bestGap) continue;
                if (sameRot)
                {
                    if (gap > MaxCollectorBayGap) continue;
                    var (f, s) = r1.AlongX
                        ? (r1.Bounds.Min.Z <= cand.Bounds.Min.Z ? (r1, cand) : (cand, r1))
                        : (r1.Bounds.Min.X <= cand.Bounds.Min.X ? (r1, cand) : (cand, r1));
                    var box = BuildCorridorBox(f.Bounds, s.Bounds, f.AlongX);
                    if (!box.HasValue || !remainingTransport.Values.Any(t => IsPieceInsideCorridor(t, box.Value)))
                        continue;
                }
                bestGap = gap;
                partnerIdx = j;
            }

            if (partnerIdx < 0)
            {
                used[i] = true;
                EmitSingleMachineRowStep(floorY, r1, emitted);
                continue;
            }

            var r2 = rows[partnerIdx];
            used[i] = true;
            used[partnerIdx] = true;

            // Ordena fisicamente: esquerda->direita ou norte->sul.
            var (first, second) = r1.AlongX
                ? (r1.Bounds.Min.Z <= r2.Bounds.Min.Z ? (r1, r2) : (r2, r1))
                : (r1.Bounds.Min.X <= r2.Bounds.Min.X ? (r1, r2) : (r2, r1));

            // Caso A: baía com corredor estreito contendo peças coletoras ainda não emitidas.
            var corridorBox = BuildCorridorBox(first.Bounds, second.Bounds, first.AlongX);
            var bayCollectorPieces = bestGap <= MaxCollectorBayGap && corridorBox.HasValue
                ? remainingTransport.Values
                    .Where(t => IsPieceInsideCorridor(t, corridorBox.Value))
                    .ToList()
                : [];

            if (bayCollectorPieces.Count > 0)
            {
                foreach (var p in bayCollectorPieces)
                    remainingTransport.Remove(p.Key);

                int bayX = System.Math.Min(first.Bounds.Min.X, second.Bounds.Min.X);
                int bayZ = System.Math.Min(first.Bounds.Min.Z, second.Bounds.Min.Z);
                EmitSingleMachineRowStep(floorY, first, emitted, overrideSpatial: (bayX, bayZ, 0));

                var baySteps = BuildConnectedTransportSteps(
                    bayCollectorPieces, catalog, routeSequences, routeDrops, categoryOverride: "Transporte");
                int sub = 1;
                foreach (var st in baySteps)
                {
                    emitted.Add(new OrderedStep(floorY, 1, bayX, bayZ, sub++, st with
                    {
                        Title = st.Title.Contains("coletor", StringComparison.OrdinalIgnoreCase)
                            ? st.Title
                            : $"{st.Title} [baía]"
                    }));
                }

                EmitSingleMachineRowStep(floorY, second, emitted, overrideSpatial: (bayX, bayZ, sub));
                continue;
            }

            // Caso B: par simétrico amplo (ex.: duas fileiras de consumidoras Norte+Sul).
            int total = first.Machines.Count + second.Machines.Count;
            if (total <= MaxSymmetricMachinePairCount)
            {
                EmitSymmetricMachinePairStep(floorY, first, second, emitted);
            }
            else
            {
                // Divide pares muito longos em fatias equilibradas para evitar caudas minúsculas.
                var firstOrdered = first.Machines.OrderBy(m => first.AlongX ? m.Origin.X : m.Origin.Z).ToList();
                var secondOrdered = second.Machines.OrderBy(m => second.AlongX ? m.Origin.X : m.Origin.Z).ToList();
                int maxLen = System.Math.Max(firstOrdered.Count, secondOrdered.Count);
                int maxPerRow = MaxSymmetricMachinePairCount / 2;
                int chunkCount = (maxLen + maxPerRow - 1) / maxPerRow;
                int fOff = 0, sOff = 0;
                for (int ci = 0; ci < chunkCount; ci++)
                {
                    int fRem = firstOrdered.Count - fOff;
                    int sRem = secondOrdered.Count - sOff;
                    int remChunks = chunkCount - ci;
                    int fTake = fRem > 0 ? (fRem + remChunks - 1) / remChunks : 0;
                    int sTake = sRem > 0 ? (sRem + remChunks - 1) / remChunks : 0;
                    var slice1 = firstOrdered.Skip(fOff).Take(fTake).ToList();
                    var slice2 = secondOrdered.Skip(sOff).Take(sTake).ToList();
                    fOff += fTake;
                    sOff += sTake;
                    if (slice1.Count > 0 && slice2.Count > 0)
                    {
                        var s1 = first with { Machines = slice1, Bounds = UnionBounds(slice1.Select(m => m.Bounds)) };
                        var s2 = second with { Machines = slice2, Bounds = UnionBounds(slice2.Select(m => m.Bounds)) };
                        EmitSymmetricMachinePairStep(floorY, s1, s2, emitted);
                    }
                    else if (slice1.Count > 0)
                    {
                        EmitSingleMachineRowStep(floorY, first with { Machines = slice1, Bounds = UnionBounds(slice1.Select(m => m.Bounds)) }, emitted);
                    }
                    else if (slice2.Count > 0)
                    {
                        EmitSingleMachineRowStep(floorY, second with { Machines = slice2, Bounds = UnionBounds(slice2.Select(m => m.Bounds)) }, emitted);
                    }
                }
            }
        }
    }

    private static void EmitSingleMachineRowStep(
        int floorY,
        MachineRow row,
        List<OrderedStep> emitted,
        (int X, int Z, int SubOrder)? overrideSpatial = null)
    {
        var bounds = row.Bounds;
        int deg = NormalizeRotationDegrees(row.Rotation);
        string recipeTag = SummarizeRecipesInline(row.Machines);
        string title = row.Machines.Count == 1
            ? $"Y={floorY} · {row.DisplayName}{recipeTag}"
            : $"Y={floorY} · {row.Machines.Count}× {row.DisplayName}{recipeTag}";
        string hint = FormatMachineRowHint(row.Machines, floorY, deg, row.AlongX);
        var bom = new[] { new BuildGuideBomEntry(KindMachine, row.MachineId, row.DisplayName, row.Machines.Count) };
        double complexity = System.Math.Min(2.8, 1.0 + 0.14 * (row.Machines.Count - 1));
        var (sx, sz, sub) = overrideSpatial ?? (bounds.Min.X, bounds.Min.Z, 0);

        emitted.Add(new OrderedStep(
            floorY, 1, sx, sz, sub,
            new BuildGuideStep(0, title, "Máquinas", bounds.Min.Y, bounds.MaxExclusive.Y - 1,
                bounds, complexity, 1,
                row.Machines.Select(m => m.InstanceId).ToArray(), [], [], bom, hint)));
    }

    private static void EmitSymmetricMachinePairStep(
        int floorY,
        MachineRow first,
        MachineRow second,
        List<OrderedStep> emitted)
    {
        var all = first.Machines.Concat(second.Machines).ToList();
        var bounds = UnionBounds([first.Bounds, second.Bounds]);
        string recipeSummary = SummarizeRecipesInline(all);
        string title = $"Y={floorY} · {all.Count}× {first.DisplayName} (2 fileiras){recipeSummary}";
        string h1 = FormatMachineRowShort(first.Machines, first.Rotation, first.AlongX);
        string h2 = FormatMachineRowShort(second.Machines, second.Rotation, second.AlongX);
        var bom = new[] { new BuildGuideBomEntry(KindMachine, first.MachineId, first.DisplayName, all.Count) };
        double complexity = System.Math.Min(3.2, 1.2 + 0.12 * (all.Count - 1));

        emitted.Add(new OrderedStep(
            floorY, 1, bounds.Min.X, bounds.Min.Z, 0,
            new BuildGuideStep(0, title, "Máquinas", bounds.Min.Y, bounds.MaxExclusive.Y - 1,
                bounds, complexity, 2,
                all.Select(m => m.InstanceId).ToArray(), [], [], bom, $"{h1} · {h2}")));
    }

    private static void InsertEnclosedFloorBayPiecesBeforeSecondWall(
        List<MachineInstance> machines,
        FactoryCatalog catalog,
        Dictionary<BuildGuidePieceKey, BuildGuideTransportPiece> remainingTransport,
        List<List<BuildGuidePieceKey>> routeSequences,
        List<(BuildGuidePieceKey From, BuildGuidePieceKey To)> routeDrops,
        List<OrderedStep> emitted)
    {
        if (remainingTransport.Count == 0) return;

        var machineById = machines.ToDictionary(m => m.InstanceId, StringComparer.OrdinalIgnoreCase);

        foreach (var floorGroup in remainingTransport.Values.GroupBy(t => t.Bounds.Min.Y).ToList())
        {
            int floorY = floorGroup.Key;
            // Considera passos de máquinas já emitidos nesse andar (ordenados como o usuário vai construir).
            var wallSteps = emitted
                .Select((entry, idx) => (entry, idx))
                .Where(x => x.entry.CategoryOrder == 1 &&
                            x.entry.Step.EntityIds.Count > 0 &&
                            x.entry.Step.MinY <= floorY &&
                            x.entry.Step.MaxY >= floorY)
                .OrderBy(x => x.entry.SortFloorY)
                .ThenBy(x => x.entry.SpatialX)
                .ThenBy(x => x.entry.SpatialZ)
                .ThenBy(x => x.entry.SubOrder)
                .ToList();

            if (wallSteps.Count < 2) continue;

            // Mapeia cada peça restante no piso que esteja encerrada entre duas paredes paralelas (gap <= MaxCollectorBayGap).
            var additions = new Dictionary<int, List<BuildGuideTransportPiece>>();
            foreach (var piece in floorGroup.ToList())
            {
                if (!remainingTransport.ContainsKey(piece.Key)) continue;
                var (px0, py0, pz0) = (piece.Bounds.Min.X, piece.Bounds.Min.Y, piece.Bounds.Min.Z);
                var (px1, pz1) = (piece.Bounds.MaxExclusive.X, piece.Bounds.MaxExclusive.Z);
                if (py0 != floorY) continue;

                var enclosing = new List<(int ListIdx, MachineInstance Machine)>();
                foreach (var (entry, idx) in wallSteps)
                {
                    foreach (var eid in entry.Step.EntityIds)
                    {
                        if (!machineById.TryGetValue(eid, out var m)) continue;
                        if (m.Bounds.Min.Y > floorY || m.Bounds.MaxExclusive.Y <= floorY) continue;
                        enclosing.Add((idx, m));
                    }
                }

                // Verifica cercamento ao longo de X (paredes a Oeste e Leste) ou ao longo de Z (Norte e Sul).
                int? secondWallIdx = FindEnclosingSecondWallIndex(enclosing, px0, px1, pz0, pz1, wallAlongZ: true, emitted)
                                     ?? FindEnclosingSecondWallIndex(enclosing, px0, px1, pz0, pz1, wallAlongZ: false, emitted);

                if (secondWallIdx.HasValue)
                {
                    remainingTransport.Remove(piece.Key);
                    if (!additions.TryGetValue(secondWallIdx.Value, out var list))
                    {
                        list = [];
                        additions[secondWallIdx.Value] = list;
                    }
                    list.Add(piece);
                }
            }

            foreach (var (wallIdx, bayPieces) in additions)
            {
                var wall = emitted[wallIdx];
                var baySteps = BuildConnectedTransportSteps(
                    bayPieces, catalog, routeSequences, routeDrops, categoryOverride: "Transporte");
                // Desloca a segunda parede para subOrder posterior para garantir que o coletor venha imediatamente antes dela.
                int baseSub = wall.SubOrder;
                emitted[wallIdx] = wall with { SubOrder = baseSub + baySteps.Count };
                int sub = baseSub;
                foreach (var st in baySteps)
                {
                    emitted.Add(new OrderedStep(
                        wall.SortFloorY, 1, wall.SpatialX, wall.SpatialZ, sub++,
                        st with
                        {
                            Title = st.Title.Contains("baía", StringComparison.OrdinalIgnoreCase) ||
                                    st.Title.Contains("coletor", StringComparison.OrdinalIgnoreCase)
                                ? st.Title
                                : $"{st.Title} [baía]"
                        }));
                }
            }
        }
    }

    private static int? FindEnclosingSecondWallIndex(
        List<(int ListIdx, MachineInstance Machine)> candidates,
        int px0, int px1, int pz0, int pz1,
        bool wallAlongZ,
        List<OrderedStep> emitted)
    {
        int pStart = wallAlongZ ? px0 : pz0;
        int pEnd = wallAlongZ ? px1 : pz1;
        int oStart = wallAlongZ ? pz0 : px0;
        int oEnd = wallAlongZ ? pz1 : px1;

        (int Idx, int Gap)? negWall = null;
        (int Idx, int Gap)? posWall = null;

        foreach (var (idx, m) in candidates)
        {
            int mOStart = wallAlongZ ? m.Bounds.Min.Z : m.Bounds.Min.X;
            int mOEnd = wallAlongZ ? m.Bounds.MaxExclusive.Z : m.Bounds.MaxExclusive.X;
            if (mOEnd <= oStart || mOStart >= oEnd) continue;

            int mStart = wallAlongZ ? m.Bounds.Min.X : m.Bounds.Min.Z;
            int mEnd = wallAlongZ ? m.Bounds.MaxExclusive.X : m.Bounds.MaxExclusive.Z;

            if (mEnd <= pStart)
            {
                int gap = pStart - mEnd;
                if (gap <= MaxCollectorBayGap && (!negWall.HasValue || gap < negWall.Value.Gap))
                    negWall = (idx, gap);
            }
            else if (mStart >= pEnd)
            {
                int gap = mStart - pEnd;
                if (gap <= MaxCollectorBayGap && (!posWall.HasValue || gap < posWall.Value.Gap))
                    posWall = (idx, gap);
            }
        }

        if (!negWall.HasValue || !posWall.HasValue) return null;
        if (negWall.Value.Idx == posWall.Value.Idx) return null;
        if (negWall.Value.Gap + (pEnd - pStart) + posWall.Value.Gap > MaxCollectorBayGap) return null;

        var a = emitted[negWall.Value.Idx];
        var b = emitted[posWall.Value.Idx];
        bool bIsLater = (b.SortFloorY, b.SpatialX, b.SpatialZ, b.SubOrder)
            .CompareTo((a.SortFloorY, a.SpatialX, a.SpatialZ, a.SubOrder)) > 0;
        return bIsLater ? posWall.Value.Idx : negWall.Value.Idx;
    }

    private static void EmitSidePickupSteps(List<SidePickupUnit> units, List<OrderedStep> emitted)
    {
        if (units.Count == 0) return;

        // Agrupa retiradas laterais pela altura do tap e item principal, com fatiamento equilibrado.
        var groups = units
            .GroupBy(u => (u.TapMinY, Item: u.ItemIds.FirstOrDefault() ?? string.Empty),
                (key, g) => (key.TapMinY, key.Item, Units: g.ToList()))
            .OrderBy(g => g.TapMinY)
            .ThenBy(g => g.Item, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            int floorY = group.TapMinY;
            var ordered = group.Units
                .OrderBy(u => u.Bounds.Min.X)
                .ThenBy(u => u.Bounds.Min.Z)
                .ToList();

            int chunkCount = (ordered.Count + MaxSidePickupUnitsPerStep - 1) / MaxSidePickupUnitsPerStep;
            int offset = 0;
            for (int ci = 0; ci < chunkCount; ci++)
            {
                int remaining = ordered.Count - offset;
                int take = (remaining + (chunkCount - ci) - 1) / (chunkCount - ci);
                var slice = ordered.Skip(offset).Take(take).ToList();
                offset += take;

                var pieces = slice.SelectMany(u => u.Pieces).ToList();
                var bounds = UnionBounds(pieces.Select(p => p.Bounds));
                var items = slice.SelectMany(u => u.ItemIds)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                string itemTag = items.Length == 0 ? "" : $" {string.Join(", ", items.Take(2))}";
                var bom = pieces
                    .GroupBy(p => p.Key.PieceId, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new BuildGuideBomEntry(KindTransport, g.First().Key.PieceId, g.First().DisplayName, g.Count()))
                    .ToArray();

                string bomSummary = string.Join(" + ", bom.Select(b => $"{b.Quantity}× {b.DisplayName}"));
                string title = slice.Count == 1
                    ? $"Y={floorY} · Retirada lateral{itemTag} ({bomSummary})"
                    : $"Y={floorY} · Retiradas laterais{itemTag} ({bomSummary})";
                string hint = FormatSidePickupHint(slice);
                double complexity = System.Math.Min(2.5, 1.4 + 0.06 * (slice.Count - 1));

                emitted.Add(new OrderedStep(
                    floorY, 2, bounds.Min.X, bounds.Min.Z, 0,
                    new BuildGuideStep(0, title, "Retiradas laterais", bounds.Min.Y, bounds.MaxExclusive.Y - 1,
                        bounds, complexity, 1, [], pieces, items, bom, hint)));
            }
        }
    }

    private static void EmitConnectedTransportSteps(
        List<BuildGuideTransportPiece> pool,
        FactoryCatalog catalog,
        List<List<BuildGuidePieceKey>> routeSequences,
        List<(BuildGuidePieceKey From, BuildGuidePieceKey To)> routeDrops,
        List<OrderedStep> emitted)
    {
        var steps = BuildConnectedTransportSteps(pool, catalog, routeSequences, routeDrops, categoryOverride: "Transporte");
        foreach (var st in steps)
        {
            emitted.Add(new OrderedStep(
                st.MinY, 3, st.Bounds.Min.X, st.Bounds.Min.Z, 0, st));
        }
    }

    private static List<BuildGuideStep> BuildConnectedTransportSteps(
        List<BuildGuideTransportPiece> pool,
        FactoryCatalog catalog,
        List<List<BuildGuidePieceKey>> routeSequences,
        List<(BuildGuidePieceKey From, BuildGuidePieceKey To)> routeDrops,
        string categoryOverride)
    {
        if (pool.Count == 0) return [];

        var byKey = pool.ToDictionary(p => p.Key);
        var outgoing = pool.ToDictionary(p => p.Key, _ => new HashSet<BuildGuidePieceKey>());
        var incoming = pool.ToDictionary(p => p.Key, _ => new HashSet<BuildGuidePieceKey>());

        foreach (var seq in routeSequences)
        {
            for (int i = 0; i + 1 < seq.Count; i++)
            {
                var a = seq[i];
                var b = seq[i + 1];
                if (a == b || !byKey.ContainsKey(a) || !byKey.ContainsKey(b)) continue;
                outgoing[a].Add(b);
                incoming[b].Add(a);
            }
        }

        // Liga quedas curtas (<= 3 voxels) dentro da mesma rota para evitar fatiar linhas verticais simples.
        foreach (var (from, to) in routeDrops)
        {
            if (from == to || !byKey.ContainsKey(from) || !byKey.ContainsKey(to)) continue;
            outgoing[from].Add(to);
            incoming[to].Add(from);
        }

        // Complementa vizinhança física colinear quando não há aresta explícita de rota.
        foreach (var piece in pool)
        {
            if (piece.Key.Heading.IsVertical()) continue;
            var (dx, _, dz) = piece.Key.Heading.ToUnitVector();
            foreach (var candidate in pool)
            {
                if (candidate.Key == piece.Key) continue;
                if (outgoing[piece.Key].Contains(candidate.Key)) continue;
                if (!ItemsOverlap(piece.ItemIds, candidate.ItemIds)) continue;
                if (piece.Bounds.Min.Y == candidate.Bounds.Min.Y &&
                    piece.Bounds.MaxExclusive.Y == candidate.Bounds.MaxExclusive.Y &&
                    IsCollinearForward(piece, candidate, dx, dz))
                {
                    outgoing[piece.Key].Add(candidate.Key);
                    incoming[candidate.Key].Add(piece.Key);
                }
            }
        }

        var unvisited = pool.Select(p => p.Key).ToHashSet();
        var orderedPool = pool
            .OrderBy(p => p.ItemIds.FirstOrDefault() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Bounds.Min.Y)
            .ThenBy(p => p.Key.Origin.X)
            .ThenBy(p => p.Key.Origin.Z)
            .ThenBy(p => p.Key.PieceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var startCandidates = orderedPool
            .Where(p => incoming[p.Key].Count == 0)
            .Concat(orderedPool.Where(p => incoming[p.Key].Count > 0));

        var steps = new List<BuildGuideStep>();
        foreach (var seed in startCandidates)
        {
            if (!unvisited.Contains(seed.Key)) continue;

            var chain = new List<BuildGuideTransportPiece>();
            var current = seed;
            while (true)
            {
                unvisited.Remove(current.Key);
                chain.Add(current);

                var nextKey = outgoing[current.Key]
                    .Where(unvisited.Contains)
                    .OrderBy(k => IsStraightContinuation(current, byKey[k]) ? 0 :
                                  IsFlatBeltFamilyContinuation(current, byKey[k], catalog) ? 1 : 2)
                    .ThenBy(k => ItemsOverlap(current.ItemIds, byKey[k].ItemIds) ? 0 : 1)
                    .ThenBy(k => k.Origin.Y)
                    .ThenBy(k => k.Origin.X)
                    .ThenBy(k => k.Origin.Z)
                    .Cast<BuildGuidePieceKey?>()
                    .FirstOrDefault();

                if (nextKey is null) break;
                current = byKey[nextKey.Value];
            }

            SplitChainByCognitiveComplexity(chain, catalog, incoming, outgoing, categoryOverride, steps);
        }

        return CoalesceTinyAdjacentSteps(steps, catalog, categoryOverride);
    }

    private static List<OrderedStep> MergeIdenticalTranslatedSmallSteps(List<OrderedStep> emitted)
    {
        var eligible = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < emitted.Count; i++)
        {
            var e = emitted[i];
            if (e.CategoryOrder != 3) continue;
            int pieceCount = e.Step.TransportPieces.Count;
            if (pieceCount is < 3 or > 8) continue;

            var b = e.Step.Bounds;
            var relSig = string.Join(";", e.Step.TransportPieces
                .Select(p => $"{p.Key.PieceId.ToLowerInvariant()}|{p.Key.Heading}|{p.Key.Origin.X - b.Min.X},{p.Key.Origin.Y - b.Min.Y},{p.Key.Origin.Z - b.Min.Z}")
                .OrderBy(x => x, StringComparer.Ordinal));
            var itemSig = string.Join(",", e.Step.ItemIds.Select(x => x.ToLowerInvariant()));
            string key = $"{e.SortFloorY}#{itemSig}#{relSig}";
            if (!eligible.TryGetValue(key, out var list))
            {
                list = [];
                eligible[key] = list;
            }
            list.Add(i);
        }

        var removed = new HashSet<int>();
        var mergedAdditions = new List<OrderedStep>();

        foreach (var group in eligible.Values)
        {
            if (group.Count < 2) continue;
            int piecesPerCopy = emitted[group[0]].Step.TransportPieces.Count;
            int maxCopies = System.Math.Min(4, 24 / piecesPerCopy);
            if (maxCopies < 2) continue;

            var ordered = group
                .OrderBy(idx => emitted[idx].SpatialX)
                .ThenBy(idx => emitted[idx].SpatialZ)
                .ToList();

            for (int off = 0; off < ordered.Count; off += maxCopies)
            {
                var slice = ordered.Skip(off).Take(maxCopies).ToList();
                if (slice.Count < 2) continue;

                foreach (var idx in slice) removed.Add(idx);

                var entries = slice.Select(idx => emitted[idx]).ToList();
                var pieces = entries.SelectMany(e => e.Step.TransportPieces).ToList();
                var bounds = UnionBounds(entries.Select(e => e.Step.Bounds));
                int minY = bounds.Min.Y;
                int maxY = bounds.MaxExclusive.Y - 1;
                string yLabel = maxY > minY ? $"Y={minY}..{maxY}" : $"Y={minY}";
                var items = entries.SelectMany(e => e.Step.ItemIds)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                string itemTag = items.Length == 0 ? "transporte" : string.Join(", ", items.Take(2));
                var bom = AggregateBom(entries.SelectMany(e => e.Step.Bom));
                double singleScore = entries.Max(e => e.Step.ComplexityScore);
                double mergedScore = System.Math.Min(4.5, singleScore + 0.5);
                string origins = string.Join(", ", entries.Select(e => FormatCoord(e.Step.Bounds.Min)));
                var step = new BuildGuideStep(
                    Index: 0,
                    Title: $"{yLabel} · {entries.Count}× padrão {itemTag} ({pieces.Count} peças)",
                    Category: "Transporte",
                    MinY: minY,
                    MaxY: maxY,
                    Bounds: bounds,
                    ComplexityScore: System.Math.Round(mergedScore, 2),
                    DecisionCount: entries[0].Step.DecisionCount,
                    EntityIds: [],
                    TransportPieces: pieces,
                    ItemIds: items,
                    Bom: bom,
                    PlacementHint: $"Origens: {origins}");

                mergedAdditions.Add(new OrderedStep(
                    entries[0].SortFloorY, 3, bounds.Min.X, bounds.Min.Z, 0, step));
            }
        }

        if (removed.Count == 0) return emitted;
        var result = new List<OrderedStep>(emitted.Count - removed.Count + mergedAdditions.Count);
        for (int i = 0; i < emitted.Count; i++)
            if (!removed.Contains(i))
                result.Add(emitted[i]);
        result.AddRange(mergedAdditions);
        return result;
    }

    private static void SplitChainByCognitiveComplexity(
        List<BuildGuideTransportPiece> chain,
        FactoryCatalog catalog,
        Dictionary<BuildGuidePieceKey, HashSet<BuildGuidePieceKey>> incoming,
        Dictionary<BuildGuidePieceKey, HashSet<BuildGuidePieceKey>> outgoing,
        string category,
        List<BuildGuideStep> steps)
    {
        if (chain.Count == 0) return;

        var current = new List<BuildGuideTransportPiece> { chain[0] };
        double complexity = 1.0;
        int decisions = 1;
        bool allCollinearStraight = true;

        for (int i = 1; i < chain.Count; i++)
        {
            var prev = current[^1];
            var next = chain[i];

            bool sameType = string.Equals(next.Key.PieceId, prev.Key.PieceId, StringComparison.OrdinalIgnoreCase);
            bool sameHeading = next.Key.Heading == prev.Key.Heading;
            bool sameY = next.Bounds.Min.Y == prev.Bounds.Min.Y &&
                         next.Bounds.MaxExclusive.Y == prev.Bounds.MaxExclusive.Y;
            bool exactStraight = IsStraightContinuation(prev, next);
            bool familyStraight = !exactStraight && IsFlatBeltFamilyContinuation(prev, next, catalog);
            bool isBranch = incoming[next.Key].Count > 1 || outgoing[prev.Key].Count > 1;

            double delta;
            int deltaDecisions;
            if (exactStraight)
            {
                delta = 0.25;
                deltaDecisions = 0;
            }
            else if (familyStraight)
            {
                // Alternar comprimento de esteira reta (ex.: 2x3 + 2x1) mantém a mesma decisão cognitiva.
                delta = 0.35;
                deltaDecisions = 0;
            }
            else
            {
                delta = 0.2 +
                        (!sameHeading ? 1.2 : 0.0) +
                        ((!sameY || !sameType) ? 1.2 : 0.0) +
                        (isBranch ? 0.8 : 0.0);
                deltaDecisions = (!sameHeading ? 1 : 0) + ((!sameY || !sameType) ? 1 : 0);
            }

            bool nextAllStraight = allCollinearStraight && (exactStraight || familyStraight);
            int remainingInChain = chain.Count - i;
            bool shouldSplit;
            if (nextAllStraight)
            {
                // Nunca quebra linha reta de esteira plana por complexidade acumulada.
                shouldSplit = current.Count >= MaxStraightRunPieces;
            }
            else
            {
                bool absorbTail = remainingInChain <= 2 &&
                                  (exactStraight || familyStraight || delta <= 1.4) &&
                                  complexity + delta <= MaxTransportComplexity &&
                                  current.Count + remainingInChain <= MaxMixedRunPieces + 2;
                shouldSplit = !absorbTail && (complexity + delta > MaxTransportComplexity || current.Count >= MaxMixedRunPieces);
            }

            if (shouldSplit)
            {
                steps.Add(FinalizeTransportStep(current, complexity, decisions, nextAllStraight: allCollinearStraight, category));
                current = [next];
                complexity = 1.0;
                decisions = 1;
                allCollinearStraight = true;
            }
            else
            {
                current.Add(next);
                complexity += delta;
                decisions += deltaDecisions;
                allCollinearStraight = nextAllStraight;
            }
        }

        steps.Add(FinalizeTransportStep(current, complexity, decisions, allCollinearStraight, category));
    }

    private static List<BuildGuideStep> CoalesceTinyAdjacentSteps(
        List<BuildGuideStep> steps,
        FactoryCatalog catalog,
        string category)
    {
        if (steps.Count <= 1) return steps;
        var list = new List<BuildGuideStep>(steps);
        bool mergedAny = true;

        while (mergedAny)
        {
            mergedAny = false;
            for (int i = 0; i < list.Count; i++)
            {
                var tiny = list[i];
                if (tiny.TransportPieces.Count > 2) continue;

                int bestIdx = -1;
                int bestDist = int.MaxValue;
                for (int j = 0; j < list.Count; j++)
                {
                    if (i == j) continue;
                    var other = list[j];
                    if (tiny.TransportPieces.Count + other.TransportPieces.Count > MaxMixedRunPieces + 3) continue;
                    if (!ItemsOverlap(tiny.ItemIds, other.ItemIds)) continue;
                    int dist = BoundingBoxDistance(tiny.Bounds, other.Bounds);
                    if (dist <= 2 && dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = j;
                    }
                }

                if (bestIdx < 0) continue;

                var target = list[bestIdx];
                var combined = target.TransportPieces.Concat(tiny.TransportPieces).ToList();
                bool allStraight = AreAllCollinearFlatBelts(combined, catalog);
                double mergedComplexity = System.Math.Min(MaxTransportComplexity,
                    System.Math.Max(target.ComplexityScore, tiny.ComplexityScore) + 0.4);
                int mergedDecisions = System.Math.Max(target.DecisionCount, tiny.DecisionCount);
                list[bestIdx] = FinalizeTransportStep(combined, mergedComplexity, mergedDecisions, allStraight, category);
                list.RemoveAt(i);
                mergedAny = true;
                break;
            }
        }

        return list;
    }

    private static BuildGuideStep FinalizeTransportStep(
        List<BuildGuideTransportPiece> pieces,
        double complexity,
        int decisions,
        bool nextAllStraight,
        string category)
    {
        var first = pieces[0];
        var last = pieces[^1];
        var bounds = UnionBounds(pieces.Select(p => p.Bounds));
        int minY = bounds.Min.Y;
        int maxY = bounds.MaxExclusive.Y - 1;
        string yLabel = maxY > minY ? $"Y={minY}..{maxY}" : $"Y={minY}";
        var items = pieces.SelectMany(p => p.ItemIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string itemTag = items.Length == 0 ? "transporte" : string.Join(", ", items.Take(2));
        string headingLabel = FormatHeading(first.Key.Heading);

        var bom = pieces
            .GroupBy(p => p.Key.PieceId, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BuildGuideBomEntry(KindTransport, g.First().Key.PieceId, g.First().DisplayName, g.Count()))
            .ToArray();

        string title;
        string hint;
        if (pieces.Count == 1)
        {
            title = $"{yLabel} · {itemTag} ({first.DisplayName}, {headingLabel})";
            hint = $"Em {FormatCoord(first.Key.Origin)} · {headingLabel}";
        }
        else if (nextAllStraight)
        {
            string bomShort = bom.Length == 1
                ? $"{pieces.Count}× {first.DisplayName}"
                : string.Join(" + ", bom.Select(b => $"{b.Quantity}× {b.DisplayName}"));
            title = $"{yLabel} · Linha reta {itemTag} ({bomShort}, {headingLabel})";
            hint = $"De {FormatCoord(first.Key.Origin)} até {FormatCoord(last.Key.Origin)} · {headingLabel}";
        }
        else
        {
            title = $"{yLabel} · Linha {itemTag} ({pieces.Count} peças)";
            hint = $"De {FormatCoord(first.Key.Origin)} ({headingLabel}) até {FormatCoord(last.Key.Origin)} ({FormatHeading(last.Key.Heading)})";
        }

        double effectiveScore = nextAllStraight
            ? System.Math.Min(complexity, 2.5)
            : (pieces.Count <= 3 ? System.Math.Min(complexity, 2.5) : complexity);
        return new BuildGuideStep(
            Index: 0,
            Title: title,
            Category: category,
            MinY: minY,
            MaxY: maxY,
            Bounds: bounds,
            ComplexityScore: System.Math.Round(effectiveScore, 2),
            DecisionCount: decisions,
            EntityIds: [],
            TransportPieces: pieces.ToArray(),
            ItemIds: items,
            Bom: bom,
            PlacementHint: hint);
    }

    private static bool IsStraightContinuation(BuildGuideTransportPiece prev, BuildGuideTransportPiece next)
    {
        if (!string.Equals(prev.Key.PieceId, next.Key.PieceId, StringComparison.OrdinalIgnoreCase)) return false;
        if (prev.Key.Heading != next.Key.Heading || prev.Key.Heading.IsVertical()) return false;
        if (prev.Bounds.Min.Y != next.Bounds.Min.Y || prev.Bounds.MaxExclusive.Y != next.Bounds.MaxExclusive.Y) return false;

        var (dx, _, dz) = prev.Key.Heading.ToUnitVector();
        return IsCollinearForward(prev, next, dx, dz);
    }

    private static bool IsFlatBeltFamilyContinuation(
        BuildGuideTransportPiece prev,
        BuildGuideTransportPiece next,
        FactoryCatalog catalog)
    {
        if (!IsFlatBelt(prev.Key.PieceId, catalog) || !IsFlatBelt(next.Key.PieceId, catalog)) return false;
        if (prev.Key.Heading != next.Key.Heading || prev.Key.Heading.IsVertical()) return false;
        if (prev.Bounds.Min.Y != next.Bounds.Min.Y || prev.Bounds.MaxExclusive.Y != next.Bounds.MaxExclusive.Y) return false;

        var (dx, _, dz) = prev.Key.Heading.ToUnitVector();
        return IsCollinearForward(prev, next, dx, dz);
    }

    private static bool AreAllCollinearFlatBelts(List<BuildGuideTransportPiece> pieces, FactoryCatalog catalog)
    {
        if (pieces.Count <= 1) return true;
        var heading = pieces[0].Key.Heading;
        if (heading.IsVertical()) return false;
        int minY = pieces[0].Bounds.Min.Y;
        int maxY = pieces[0].Bounds.MaxExclusive.Y;
        foreach (var p in pieces)
        {
            if (p.Key.Heading != heading || p.Bounds.Min.Y != minY || p.Bounds.MaxExclusive.Y != maxY) return false;
            if (!IsFlatBelt(p.Key.PieceId, catalog)) return false;
        }
        bool alongX = heading is Direction3D.East or Direction3D.West;
        int fixedMin = alongX ? pieces[0].Bounds.Min.Z : pieces[0].Bounds.Min.X;
        int fixedMax = alongX ? pieces[0].Bounds.MaxExclusive.Z : pieces[0].Bounds.MaxExclusive.X;
        return pieces.All(p =>
            (alongX ? p.Bounds.Min.Z : p.Bounds.Min.X) == fixedMin &&
            (alongX ? p.Bounds.MaxExclusive.Z : p.Bounds.MaxExclusive.X) == fixedMax);
    }

    private static bool IsCollinearForward(BuildGuideTransportPiece prev, BuildGuideTransportPiece next, int dx, int dz)
    {
        if (dx != 0)
        {
            if (prev.Bounds.Min.Z != next.Bounds.Min.Z || prev.Bounds.MaxExclusive.Z != next.Bounds.MaxExclusive.Z)
                return false;
            return dx > 0
                ? next.Bounds.Min.X == prev.Bounds.MaxExclusive.X
                : next.Bounds.MaxExclusive.X == prev.Bounds.Min.X;
        }
        if (dz != 0)
        {
            if (prev.Bounds.Min.X != next.Bounds.Min.X || prev.Bounds.MaxExclusive.X != next.Bounds.MaxExclusive.X)
                return false;
            return dz > 0
                ? next.Bounds.Min.Z == prev.Bounds.MaxExclusive.Z
                : next.Bounds.MaxExclusive.Z == prev.Bounds.Min.Z;
        }
        return false;
    }

    private static bool HasIntervalOverlap(int aMin, int aMax, int bMin, int bMax, double minRatio)
    {
        int overlap = System.Math.Min(aMax, bMax) - System.Math.Max(aMin, bMin);
        int shorter = System.Math.Min(aMax - aMin, bMax - bMin);
        return shorter > 0 && overlap >= shorter * minRatio;
    }

    private static int ComputeGapBetweenParallelRows(BoundingBox3D a, BoundingBox3D b, bool alongX)
    {
        if (alongX)
            return a.MaxExclusive.Z <= b.Min.Z ? b.Min.Z - a.MaxExclusive.Z :
                   b.MaxExclusive.Z <= a.Min.Z ? a.Min.Z - b.MaxExclusive.Z : 0;
        return a.MaxExclusive.X <= b.Min.X ? b.Min.X - a.MaxExclusive.X :
               b.MaxExclusive.X <= a.Min.X ? a.Min.X - b.MaxExclusive.X : 0;
    }

    private static BoundingBox3D? BuildCorridorBox(BoundingBox3D first, BoundingBox3D second, bool alongX)
    {
        int minY = System.Math.Min(first.Min.Y, second.Min.Y);
        int maxY = System.Math.Max(first.MaxExclusive.Y, second.MaxExclusive.Y);
        if (alongX)
        {
            int z0 = first.MaxExclusive.Z;
            int z1 = second.Min.Z;
            if (z1 <= z0) return null;
            int x0 = System.Math.Min(first.Min.X, second.Min.X);
            int x1 = System.Math.Max(first.MaxExclusive.X, second.MaxExclusive.X);
            return new BoundingBox3D(new GridCoord3D(x0, minY, z0), new GridCoord3D(x1 - x0, maxY - minY, z1 - z0));
        }
        else
        {
            int x0 = first.MaxExclusive.X;
            int x1 = second.Min.X;
            if (x1 <= x0) return null;
            int z0 = System.Math.Min(first.Min.Z, second.Min.Z);
            int z1 = System.Math.Max(first.MaxExclusive.Z, second.MaxExclusive.Z);
            return new BoundingBox3D(new GridCoord3D(x0, minY, z0), new GridCoord3D(x1 - x0, maxY - minY, z1 - z0));
        }
    }

    private static bool IsPieceInsideCorridor(BuildGuideTransportPiece piece, BoundingBox3D corridor) =>
        piece.Cells.Any(corridor.Contains);

    private static int BoundingBoxDistance(BoundingBox3D a, BoundingBox3D b)
    {
        int dx = a.MaxExclusive.X <= b.Min.X ? b.Min.X - a.MaxExclusive.X :
                 b.MaxExclusive.X <= a.Min.X ? a.Min.X - b.MaxExclusive.X : 0;
        int dy = a.MaxExclusive.Y <= b.Min.Y ? b.Min.Y - a.MaxExclusive.Y :
                 b.MaxExclusive.Y <= a.Min.Y ? a.Min.Y - b.MaxExclusive.Y : 0;
        int dz = a.MaxExclusive.Z <= b.Min.Z ? b.Min.Z - a.MaxExclusive.Z :
                 b.MaxExclusive.Z <= a.Min.Z ? a.Min.Z - b.MaxExclusive.Z : 0;
        return dx + dy + dz;
    }

    private static bool ItemsOverlap(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        foreach (var x in a)
            foreach (var y in b)
                if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase))
                    return true;
        return false;
    }

    private static List<(List<T> Cluster, bool AlongX)> ClusterAlignedItems<T>(
        List<T> items,
        Func<T, BoundingBox3D> boundsOf,
        Func<T, GridCoord3D> originOf,
        int gapAllowance,
        int maxCount,
        bool? forcedAlongX = null)
    {
        if (items.Count <= 1)
            return [(items, forcedAlongX ?? true)];

        int distinctZ = items.Select(x => originOf(x).Z).Distinct().Count();
        int distinctX = items.Select(x => originOf(x).X).Distinct().Count();
        bool alongX = forcedAlongX ?? (distinctZ <= distinctX);

        var result = new List<(List<T>, bool)>();
        var rows = items
            .GroupBy(x => alongX ? originOf(x).Z : originOf(x).X)
            .OrderBy(g => g.Key);

        foreach (var row in rows)
        {
            var ordered = row
                .OrderBy(x => alongX ? originOf(x).X : originOf(x).Z)
                .ToList();

            var current = new List<T> { ordered[0] };
            for (int i = 1; i < ordered.Count; i++)
            {
                var prevBounds = boundsOf(current[^1]);
                var nextBounds = boundsOf(ordered[i]);
                int prevEnd = alongX ? prevBounds.MaxExclusive.X : prevBounds.MaxExclusive.Z;
                int nextStart = alongX ? nextBounds.Min.X : nextBounds.Min.Z;
                int maxSpan = alongX
                    ? System.Math.Max(prevBounds.Size.X, nextBounds.Size.X)
                    : System.Math.Max(prevBounds.Size.Z, nextBounds.Size.Z);
                int gap = nextStart - prevEnd;

                if (gap > maxSpan + gapAllowance || current.Count >= maxCount)
                {
                    result.Add((current, alongX));
                    current = [ordered[i]];
                }
                else
                {
                    current.Add(ordered[i]);
                }
            }
            result.Add((current, alongX));
        }

        return result;
    }

    private static string SummarizeRecipesInline(List<MachineInstance> machines)
    {
        var distinct = machines
            .Select(m => string.Join("+", m.AssignedRecipeIds.OrderBy(r => r, StringComparer.OrdinalIgnoreCase)))
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinct.Length == 0) return string.Empty;
        if (distinct.Length == 1) return $" [{distinct[0]}]";
        return $" [{distinct.Length} receitas]";
    }

    private static string FormatAnchorRowShort(AnchorRow row)
    {
        string fixedAxis = row.AlongX ? "Z" : "X";
        string varyAxis = row.AlongX ? "X" : "Z";
        string coords = string.Join(", ", row.Anchors.Select(a => row.AlongX ? a.Origin.X : a.Origin.Z));
        return $"{fixedAxis}={row.FixedCoord} ({varyAxis}={coords})";
    }

    private static string FormatMachineRowHint(List<MachineInstance> machines, int floorY, int rotationDeg, bool alongX)
    {
        if (machines.Count == 1)
            return $"{FormatCoord(machines[0].Origin)} · Rot: {rotationDeg}°";
        return $"Y={floorY} · {FormatMachineRowShort(machines, machines[0].RotationQuarterTurns, alongX)}";
    }

    private static string FormatMachineRowShort(List<MachineInstance> machines, int rot, bool alongX)
    {
        var ordered = machines.OrderBy(m => alongX ? m.Origin.X : m.Origin.Z).ToList();
        int fixedCoord = alongX ? ordered[0].Origin.Z : ordered[0].Origin.X;
        string fixedAxis = alongX ? "Z" : "X";
        string varyAxis = alongX ? "X" : "Z";
        int deg = NormalizeRotationDegrees(rot);

        var recipeGroups = ordered
            .GroupBy(m => string.Join("+", m.AssignedRecipeIds.OrderBy(r => r, StringComparer.OrdinalIgnoreCase)),
                StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (recipeGroups.Count <= 1)
        {
            string coords = string.Join(", ", ordered.Select(m => alongX ? m.Origin.X : m.Origin.Z));
            string rec = recipeGroups.Count == 1 && recipeGroups[0].Key.Length > 0 ? $", {recipeGroups[0].Key}" : "";
            return $"{fixedAxis}={fixedCoord} ({varyAxis}={coords}, {deg}°{rec})";
        }

        string details = string.Join("; ", recipeGroups.Select(g =>
        {
            string coords = string.Join(",", g.Select(m => alongX ? m.Origin.X : m.Origin.Z));
            string label = g.Key.Length > 0 ? g.Key : "sem receita";
            return $"{g.Count()}× {label} em {varyAxis}={coords}";
        }));
        return $"{fixedAxis}={fixedCoord} ({deg}°: {details})";
    }

    private static string FormatSidePickupHint(List<SidePickupUnit> units)
    {
        if (units.Count == 1)
            return $"Em {FormatCoord(units[0].Pieces[0].Key.Origin)}";

        var byZ = units.GroupBy(u => u.Pieces[0].Key.Origin.Z).OrderBy(g => g.Key).ToList();
        if (byZ.Count <= 4)
            return string.Join(" · ", byZ.Select(g =>
                $"Z={g.Key} (X={string.Join(", ", g.Select(u => u.Pieces[0].Key.Origin.X).Distinct().OrderBy(x => x))})"));

        var b = UnionBounds(units.Select(u => u.Bounds));
        return $"Entre {FormatCoord(b.Min)} e {FormatCoord(new GridCoord3D(b.MaxExclusive.X - 1, b.MaxExclusive.Y - 1, b.MaxExclusive.Z - 1))}";
    }

    private static string FormatAlignedPlacementHint(List<GridCoord3D> origins, int floorY, int rotationDeg, bool alongX)
    {
        if (origins.Count == 1)
            return $"{FormatCoord(origins[0])} · Rot: {rotationDeg}°";

        int fixedCoord = alongX ? origins[0].Z : origins[0].X;
        string fixedAxis = alongX ? "Z" : "X";
        string varyAxis = alongX ? "X" : "Z";
        string coords = string.Join(", ", origins.Select(o => alongX ? o.X : o.Z));
        return $"Y={floorY} · {fixedAxis}={fixedCoord} · {varyAxis}={coords} · Rot: {rotationDeg}°";
    }

    private static BoundingBox3D BoundsOfCells(IReadOnlyList<GridCoord3D> cells)
    {
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (var c in cells)
        {
            if (c.X < minX) minX = c.X;
            if (c.Y < minY) minY = c.Y;
            if (c.Z < minZ) minZ = c.Z;
            if (c.X + 1 > maxX) maxX = c.X + 1;
            if (c.Y + 1 > maxY) maxY = c.Y + 1;
            if (c.Z + 1 > maxZ) maxZ = c.Z + 1;
        }
        return new BoundingBox3D(
            new GridCoord3D(minX, minY, minZ),
            new GridCoord3D(maxX - minX, maxY - minY, maxZ - minZ));
    }

    private static BoundingBox3D UnionBounds(IEnumerable<BoundingBox3D> boxes)
    {
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (var b in boxes)
        {
            if (b.Min.X < minX) minX = b.Min.X;
            if (b.Min.Y < minY) minY = b.Min.Y;
            if (b.Min.Z < minZ) minZ = b.Min.Z;
            if (b.MaxExclusive.X > maxX) maxX = b.MaxExclusive.X;
            if (b.MaxExclusive.Y > maxY) maxY = b.MaxExclusive.Y;
            if (b.MaxExclusive.Z > maxZ) maxZ = b.MaxExclusive.Z;
        }
        return new BoundingBox3D(
            new GridCoord3D(minX, minY, minZ),
            new GridCoord3D(maxX - minX, maxY - minY, maxZ - minZ));
    }

    private static IReadOnlyList<BuildGuideBomEntry> AggregateBom(IEnumerable<BuildGuideBomEntry> entries)
    {
        static int CategoryOrder(string kind) => kind switch
        {
            KindAnchor => 0,
            KindMachine => 1,
            _ => 2
        };

        return entries
            .GroupBy(e => (e.Kind, TypeId: e.TypeId.ToLowerInvariant()))
            .Select(g => new BuildGuideBomEntry(
                g.First().Kind,
                g.First().TypeId,
                g.First().DisplayName,
                g.Sum(x => x.Quantity)))
            .OrderBy(e => CategoryOrder(e.Kind))
            .ThenByDescending(e => e.Quantity)
            .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ComputeLayoutSignature(
        List<FixedAnchor> anchors,
        List<MachineInstance> machines,
        List<BuildGuideTransportPiece> transportPieces)
    {
        var sb = new StringBuilder();
        foreach (var a in anchors)
            sb.Append("A|").Append(a.InstanceId).Append('|').Append(a.Kind).Append('|')
              .Append(a.Origin.X).Append(',').Append(a.Origin.Y).Append(',').Append(a.Origin.Z).Append('|')
              .Append(a.RotationQuarterTurns).Append('\n');

        foreach (var m in machines)
            sb.Append("M|").Append(m.InstanceId).Append('|').Append(m.Definition.Id.ToLowerInvariant()).Append('|')
              .Append(m.Origin.X).Append(',').Append(m.Origin.Y).Append(',').Append(m.Origin.Z).Append('|')
              .Append(m.RotationQuarterTurns).Append('|')
              .Append(string.Join(",", m.AssignedRecipeIds.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))).Append('\n');

        foreach (var t in transportPieces.OrderBy(p => p.Key.PieceId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.Key.Origin.Y).ThenBy(p => p.Key.Origin.Z).ThenBy(p => p.Key.Origin.X))
            sb.Append("T|").Append(t.Key.PieceId.ToLowerInvariant()).Append('|')
              .Append(t.Key.Origin.X).Append(',').Append(t.Key.Origin.Y).Append(',').Append(t.Key.Origin.Z).Append('|')
              .Append(t.Key.Heading).Append('\n');

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16];
    }

    private static int NormalizeRotationDegrees(int quarterTurns) =>
        ((quarterTurns % 4) + 4) % 4 * 90;

    private static string FormatHeading(Direction3D dir) => dir switch
    {
        Direction3D.North => "Norte",
        Direction3D.South => "Sul",
        Direction3D.East => "Leste",
        Direction3D.West => "Oeste",
        Direction3D.Up => "Cima",
        Direction3D.Down => "Baixo",
        _ => dir.ToString()
    };

    private static string FormatCoord(GridCoord3D c) => $"({c.X}, {c.Y}, {c.Z})";
}
