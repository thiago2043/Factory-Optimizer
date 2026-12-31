using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

/// <summary>
/// Busca rotas por A* com cache O(1) de portas, alinhamento estrito de peças configuradas FirstCompatible,
/// proteção de OutputPriority e diagnóstico detalhado do motivo de falha de cada rota.
/// </summary>
public sealed class PathFinder3DRouter : IRoutingSolver
{
    private static readonly AsyncLocal<Dictionary<string, string>?> LastDiagStore = new();
    private static readonly AsyncLocal<Dictionary<GridCoord3D, List<(string NetId, string ItemId, string ChannelId)>>?> ActiveSourceNeighbors = new();
    private static readonly AsyncLocal<Dictionary<(string OwnerId, string ItemId), (double TotalRate, int TargetCount)>?> ActiveFanoutGroups = new();
    private static readonly AsyncLocal<Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>?> ActiveSplitPlans = new();
    private static readonly AsyncLocal<HashSet<string>?> ActiveRoundRobinPieceIds = new();
    private static readonly AsyncLocal<HashSet<string>?> ActivePackCollectors = new();
    private static volatile IReadOnlyDictionary<string, string> _lastGlobalDiag = new Dictionary<string, string>();
    public static IReadOnlyDictionary<string, string> LastNetDiagnostics =>
        LastDiagStore.Value ?? _lastGlobalDiag;

    private readonly record struct AssignedSplitterNode(
        string PieceId,
        GridCoord3D Origin,
        Direction3D Heading,
        int BaseOutputIdx,
        GridCoord3D? EntryCell,
        Direction3D? EntryDirection);

    private readonly record struct SearchState(
        GridCoord3D Cell, Direction3D IncomingDir, bool CanTurn = false, bool MustTurn = false, bool HorizontalTurnsOnly = false,
        int UnitsPerVolume = 1,
        int? MaxDropSightHeight = null,
        int SplitterDepth = 0, bool RequiresBelt = false,
        FactoryRuleEvaluator.DropSightRules? DropRules = null, int Fallen = 0,
        int MaxHorizontalSight = 1, bool IsHorizontalAirGap = false)
    {
        public bool CanExitTowards(Direction3D direction) => direction == IncomingDir
            ? !MustTurn
            : !IsHorizontalAirGap && CanTurn && direction != IncomingDir.Opposite() && (!HorizontalTurnsOnly || !direction.IsVertical());

        public bool AllowsDrop(int remaining, string? receiverId, TagSet? receiverTags = null, int dropReceiveBonus = 0)
        {
            int? limit = DropRules is null
                ? (MaxDropSightHeight is int h ? h + dropReceiveBonus : null)
                : DropRules.ForReceiver(receiverId, receiverTags, dropReceiveBonus);
            return limit is null || remaining + Fallen <= limit;
        }
    }

    private readonly record struct TransitionStep(
        SearchState PrevState,
        IReadOnlyList<GridCoord3D> SweptCells,
        Direction3D MoveDirection,
        TransportSegmentKind SegmentKind,
        string? PieceId,
        int ObjectCount,
        Direction3D? PieceHeading = null,
        GridCoord3D? PieceOrigin = null,
        GridCoord3D? EntryCell = null,
        Direction3D? EntryDirection = null,
        int? OutputIndex = null,
        string? MachineEntryPortId = null,
        string? MachineExitPortId = null);

    private readonly record struct NetOccupancyEntry(
        string NetId,
        string ItemId,
        string ChannelId,
        double Rate,
        bool Packed,
        TransportCell Segment,
        int PreSplitDepth = 0);

    private readonly record struct GoalTarget(
        WorldPort Port,
        GridCoord3D Cell,
        Direction3D ExitDir);

    private static readonly AsyncLocal<NavGrid?> ActiveNavGrid = new();

    private sealed class NavGrid
    {
        private readonly bool[] _nav;
        private readonly int _minX, _minY, _minZ, _sizeX, _sizeY, _sizeZ, _strideY;

        public NavGrid(FactoryLayout layout)
        {
            var b = layout.Space.OverallBounds;
            _minX = b.Min.X; _minY = b.Min.Y; _minZ = b.Min.Z;
            _sizeX = b.Size.X; _sizeY = b.Size.Y; _sizeZ = b.Size.Z;
            _strideY = _sizeX * _sizeZ;
            _nav = new bool[_sizeX * _sizeY * _sizeZ];
            for (int y = 0; y < _sizeY; y++)
            {
                int wy = _minY + y;
                int yOff = y * _strideY;
                for (int z = 0; z < _sizeZ; z++)
                {
                    int wz = _minZ + z;
                    int zOff = yOff + z * _sizeX;
                    for (int x = 0; x < _sizeX; x++)
                        _nav[zOff + x] = IsCellNavigableSlow(layout, new GridCoord3D(_minX + x, wy, wz));
                }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool IsNavigable(GridCoord3D cell)
        {
            int x = cell.X - _minX;
            if ((uint)x >= (uint)_sizeX) return false;
            int y = cell.Y - _minY;
            if ((uint)y >= (uint)_sizeY) return false;
            int z = cell.Z - _minZ;
            if ((uint)z >= (uint)_sizeZ) return false;
            return _nav[y * _strideY + z * _sizeX + x];
        }
    }

    private static NavGrid? TryCreateNavGrid(FactoryLayout layout)
    {
        var s = layout.Space.OverallBounds.Size;
        long vol = (long)s.X * s.Y * s.Z;
        return vol > 0 && vol <= 500_000 ? new NavGrid(layout) : null;
    }

    private readonly record struct PreparedOutput(
        int Rank,
        int OutputIndex,
        Direction3D OutputDir,
        GridCoord3D OutputRel,
        int? MaxDropSightHeight,
        bool RequiresBelt,
        FactoryRuleEvaluator.DropSightRules? DropRules,
        GridCoord3D[] StepRel,
        int MaxHorizontalSight = 1);

    private sealed class PreparedInputEntry
    {
        public readonly TransportPieceDef Piece;
        public readonly Direction3D Heading;
        public readonly GridCoord3D InputRel;
        public readonly GridCoord3D ContactRel;
        public readonly bool BeltInput;
        public readonly GridCoord3D[] SweptRel;
        public readonly PreparedOutput[] Outputs;
        public readonly bool IsFirstCompat;
        public readonly bool IsRoundRobinByFace;
        public readonly bool HorizTurnsOnly;
        public readonly bool IsAirSegment;
        public readonly int StackSize;
        public readonly int InputHorizontalSight;
        public readonly int DropReceiveBonus;
        public readonly int ContactDepth;
        public readonly int InputIndex;

        public PreparedInputEntry(
            TransportPieceDef piece, Direction3D heading, GridCoord3D inputRel, GridCoord3D contactRel, bool beltInput,
            GridCoord3D[] sweptRel, PreparedOutput[] outputs,
            bool isFirstCompat, bool horizTurnsOnly, bool isAirSegment, int stackSize,
            int inputHorizontalSight = 1, int dropReceiveBonus = 0, int contactDepth = 0,
            bool isRoundRobinByFace = false, int inputIndex = -1)
        {
            Piece = piece; Heading = heading; InputRel = inputRel; ContactRel = contactRel; BeltInput = beltInput;
            SweptRel = sweptRel; Outputs = outputs;
            IsFirstCompat = isFirstCompat; IsRoundRobinByFace = isRoundRobinByFace; HorizTurnsOnly = horizTurnsOnly;
            IsAirSegment = isAirSegment; StackSize = stackSize;
            InputHorizontalSight = inputHorizontalSight;
            DropReceiveBonus = dropReceiveBonus;
            ContactDepth = contactDepth;
            InputIndex = inputIndex;
        }
    }

    private static readonly Direction3D[] HorizontalHeadings =
    {
        Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West
    };

    private static readonly Direction3D[] AllDirections =
    {
        Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West, Direction3D.Up, Direction3D.Down
    };

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int DirIndex(Direction3D dir) => dir switch
    {
        Direction3D.North => 0,
        Direction3D.East => 1,
        Direction3D.South => 2,
        Direction3D.West => 3,
        Direction3D.Up => 4,
        Direction3D.Down => 5,
        _ => -1
    };

    private readonly record struct PieceHeadingRules(bool RequiresBelt, int[] OrderedOutputs);

    private static Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules> BuildPieceRuleCache(
        FactoryLayout layout, IReadOnlyList<TransportPieceDef> catalog)
    {
        var cache = new Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>(catalog.Count * 4);
        for (int i = 0; i < catalog.Count; i++)
        {
            var piece = catalog[i];
            var headings = piece.AllowedHeadings.Count > 0 ? piece.AllowedHeadings : HorizontalHeadings;
            for (int h = 0; h < headings.Count; h++)
            {
                var heading = headings[h];
                var key = (piece.Id, heading);
                if (cache.ContainsKey(key)) continue;
                bool reqBelt = FactoryRuleEvaluator.RequiresBeltInput(layout, piece.Id, heading, piece.Tags);
                int[] ordered = piece.Connections is not null
                    ? TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray()
                    : Array.Empty<int>();
                cache[key] = new PieceHeadingRules(reqBelt, ordered);
            }
        }
        return cache;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static PieceHeadingRules GetPieceHeadingRules(
        FactoryLayout layout, TransportPieceDef piece, Direction3D heading,
        Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>? cache)
    {
        if (cache is not null && cache.TryGetValue((piece.Id, heading), out var rules))
            return rules;
        bool reqBelt = FactoryRuleEvaluator.RequiresBeltInput(layout, piece.Id, heading, piece.Tags);
        int[] ordered = piece.Connections is not null
            ? TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray()
            : Array.Empty<int>();
        return new PieceHeadingRules(reqBelt, ordered);
    }

    private static List<PreparedInputEntry>?[] BuildPreparedConfiguredPieces(
        FactoryLayout layout, List<TransportPieceDef> activePieces,
        Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>? pieceRuleCache)
    {
        var allowedDirections = layout.Ruleset.GetAllowedTransportDirections();
        var byDir = new List<PreparedInputEntry>?[6];
        for (int pi = 0; pi < activePieces.Count; pi++)
        {
            var piece = activePieces[pi];
            if (piece.Connections is not { } settings) continue;
            var headings = piece.AllowedHeadings.Count > 0 ? piece.AllowedHeadings : HorizontalHeadings;
            bool isFirstCompat = settings.Distribution == OutputDistribution.FirstCompatible;
            bool isRoundRobinByFace = settings.Distribution == OutputDistribution.RoundRobinByFace;
            bool horizTurnsOnly = piece.IsJunctionOnly && !piece.AllowsTurns;
            bool isAirSegment = piece.SegmentKind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc;

            foreach (var heading in headings)
            {
                var sweptRel = piece.ProjectSweptCells(GridCoord3D.Zero, heading).ToArray();
                var pRules = GetPieceHeadingRules(layout, piece, heading, pieceRuleCache);
                bool needsBelt = pRules.RequiresBelt;
                var orderedOutIdx = pRules.OrderedOutputs;
                var outList = new List<PreparedOutput>(orderedOutIdx.Length);
                for (int rank = 0; rank < orderedOutIdx.Length; rank++)
                {
                    int index = orderedOutIdx[rank];
                    var port = settings.Outputs[index];
                    var outDir = TransportPieceDef.OrientFace(port.Face, heading);
                    if (!allowedDirections.Contains(outDir)) continue;
                    var outRel = TransportPieceDef.OrientOffset(port.ExitCell, heading);
                    // A face de apoio continua sendo o último bloco da peça. A emissão
                    // pode ocorrer dentro de uma parede sem criar um bloco de transporte.
                    var anchor = TransportPieceDef.OrientOffset(port.Cell, heading);
                    var stepRelList = new List<GridCoord3D>(sweptRel.Length);
                    for (int si = 0; si < sweptRel.Length; si++)
                        if (sweptRel[si] != anchor) stepRelList.Add(sweptRel[si]);
                    stepRelList.Add(anchor);
                    bool portNeedsBelt = needsBelt && !port.BypassBeltInputRequirement;
                    var dropRules = FactoryRuleEvaluator.GetDropSightRules(layout, piece.Id, outDir, port.MaxDropSightHeight, piece.Tags);
                    outList.Add(new PreparedOutput(rank, index, outDir, outRel,
                        dropRules is null ? port.MaxDropSightHeight : dropRules.SearchHeight, portNeedsBelt, dropRules, stepRelList.ToArray(),
                        port.MaxHorizontalSight ?? 1));
                }
                if (outList.Count == 0) continue;
                var outputsArr = outList.ToArray();

                foreach (var input in piece.LocalInputPorts)
                {
                    var dir = TransportPieceDef.OrientFace(input.Face, heading).Opposite();
                    if (!allowedDirections.Contains(dir)) continue;
                    int dIdx = DirIndex(dir);
                    if (dIdx < 0) continue;
                    var inputRel = TransportPieceDef.OrientOffset(input.Cell, heading);
                    var bucket = byDir[dIdx];
                    if (bucket is null)
                    {
                        bucket = new List<PreparedInputEntry>(16);
                        byDir[dIdx] = bucket;
                    }
                    bool isBelt = piece.IsBeltInputPort(input);
                    int inHoriz = input.MaxHorizontalSight ?? 1;
                    int inputIndex = -1;
                    if (settings.InputPorts is { Count: > 0 } declaredInputs)
                    {
                        for (int di = 0; di < declaredInputs.Count; di++)
                        {
                            if (declaredInputs[di].Cell == input.Cell && declaredInputs[di].Face == input.Face)
                            {
                                inputIndex = di;
                                break;
                            }
                        }
                    }
                    for (var contact = input.Cell; piece.OccupiesLocalCell(contact); contact = contact.Step(input.Face))
                        bucket.Add(new PreparedInputEntry(piece, heading, inputRel, TransportPieceDef.OrientOffset(contact, heading),
                            isBelt, sweptRel, outputsArr,
                            isFirstCompat, horizTurnsOnly, isAirSegment, piece.StackSize,
                            inHoriz, input.DropReceiveBonus, input.Cell.ManhattanDistanceTo(contact),
                            isRoundRobinByFace, inputIndex));
                }
            }
        }
        return byDir;
    }

    private static bool IsStaticUnroutableDiag(string? reason) =>
        reason is not null &&
        (reason.StartsWith("START_NOT_NAVIGABLE", StringComparison.Ordinal) ||
         reason.StartsWith("GOAL_NOT_NAVIGABLE", StringComparison.Ordinal) ||
         reason.StartsWith("NO_ACTIVE_PIECES", StringComparison.Ordinal) ||
         reason.StartsWith("SOURCE_REQUIRES_ADJACENT_INPUT", StringComparison.Ordinal));

    /// <summary>
    /// Identifica becos sem saída estáticos (<c>A*_NO_PATH(exp=&lt;=8, ...)</c>), onde a porta
    /// está fisicamente encurralada por sólidos/bordas e não abre apenas reroteando outras nets.
    /// </summary>
    private static bool IsSmallDeadEndDiag(string? reason)
    {
        if (reason is null || !reason.StartsWith("A*_NO_PATH(exp=", StringComparison.Ordinal))
            return false;
        int start = "A*_NO_PATH(exp=".Length;
        int comma = reason.IndexOf(',', start);
        if (comma <= start) return false;
        return int.TryParse(reason.AsSpan(start, comma - start), out int exp) && exp <= 8;
    }

    internal static bool LastRunHadStaticPortFailure() =>
        LastDiagStore.Value is { Count: > 0 } d && d.Values.Any(IsStaticUnroutableDiag);

    public RoutingResult RouteAll(
        FactoryLayout layout,
        IReadOnlyList<RouteNetRequest> nets,
        RoutingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(nets);

        var diag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        LastDiagStore.Value = diag;

        OptimizationRunContext.ThrowIfCancellationRequested();
        var swRoute = System.Diagnostics.Stopwatch.StartNew();
        var opt = options ?? new RoutingOptions();
        ActiveSourceNeighbors.Value = null;
        if (nets.Count == 0)
            return new RoutingResult(0, 0, Array.Empty<TransportRoute>(), Array.Empty<string>());
        var navGrid = TryCreateNavGrid(layout);
        ActiveNavGrid.Value = navGrid;
        try
        {
        OptimizationRunContext.SetPhase($"Roteando {nets.Count} conexões...");
        OptimizationRunContext.Log($"ROUTE_START nets={nets.Count}");

        // Ordena da maior taxa para menor e da rota mais longa para a mais curta (forma troncos coletores limpos)
        var orderedNets = nets
            .OrderByDescending(n => n.RequiredRatePerSecond)
            .ThenBy(n => n.SourcePort.WorldCell.Y)
            .ThenByDescending(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
            .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sourceNeighborMap = new Dictionary<GridCoord3D, List<(string NetId, string ItemId, string ChannelId)>>();
        foreach (var n in orderedNets)
        {
            var ext = n.SourcePort.ExternalNeighborCell;
            if (!sourceNeighborMap.TryGetValue(ext, out var sList))
            {
                sList = new List<(string, string, string)>(2);
                sourceNeighborMap[ext] = sList;
            }
            sList.Add((n.NetId, n.ItemId, n.EffectiveChannelId));
        }
        ActiveSourceNeighbors.Value = sourceNeighborMap;

        var portLookup = TransportTopology.BuildPortLookup(layout);
        var pieceLookup = (opt.TransportPieces ?? Array.Empty<TransportPieceDef>())
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        var machinePriorityGuards = new Dictionary<GridCoord3D, List<(WorldPort TopOut, WorldPort[] SecondaryOuts, WorldPort[] AllPorts)>>();
        foreach (var mi in layout.Placeables.Values.OfType<MachineInstance>())
        {
            if (mi.Definition.OutputPriority.Count <= 1 || mi.Definition.OutputDistribution == OutputDistribution.RoundRobin) continue;
            var allPorts = mi.GetExternalPorts().ToArray();
            var orderedOuts = TransportTopology.OrderMachineOutputs(layout, mi, allPorts).ToArray();
            if (orderedOuts.Length <= 1) continue;
            for (int oi = 0; oi < orderedOuts.Length - 1; oi++)
            {
                var topOut = orderedOuts[oi];
                var secondaryOuts = orderedOuts.Skip(oi + 1).ToArray();
                var guardCell = topOut.ExternalNeighborCell;
                AddGuard(guardCell, (topOut, secondaryOuts, allPorts));

                if (topOut.Definition.MaxDropSightHeight is int sight && sight > 0 &&
                    layout.Ruleset.SupportsFreefall && topOut.WorldFace != Direction3D.Up &&
                    layout.Space.Contains(guardCell) && !layout.IsCellOccupiedByPlaceable(guardCell) &&
                    !layout.Space.IsCellOccupiedByAnchor(guardCell))
                {
                    for (int dy = 1; dy <= sight; dy++)
                    {
                        var dropCell = new GridCoord3D(guardCell.X, guardCell.Y - dy, guardCell.Z);
                        if (!layout.Space.Contains(dropCell) || layout.IsCellOccupiedByPlaceable(dropCell) ||
                            layout.Space.IsCellOccupiedByAnchor(dropCell))
                            break;
                        AddGuard(dropCell, (topOut, secondaryOuts, allPorts));
                    }
                }
            }
        }
        void AddGuard(GridCoord3D cell, (WorldPort TopOut, WorldPort[] SecondaryOuts, WorldPort[] AllPorts) entry)
        {
            if (!machinePriorityGuards.TryGetValue(cell, out var list))
            {
                list = new List<(WorldPort, WorldPort[], WorldPort[])>(1);
                machinePriorityGuards[cell] = list;
            }
            list.Add(entry);
        }

        var routedMap = new Dictionary<string, TransportRoute>(StringComparer.OrdinalIgnoreCase);
        var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var cellOccupancy = new Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>>();
        var historyPenalty = new Dictionary<GridCoord3D, double>();
        double presentFactor = opt.BaseCongestionPenalty;

        var runCtrl = OptimizationRunContext.Current;
        using var primaryWork = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;

        var fanoutMap = new Dictionary<(string OwnerId, string ItemId), (double TotalRate, int TargetCount)>();
        var splitPlans = new Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>(StringComparer.OrdinalIgnoreCase);
        var transportCatalogAll = opt.TransportPieces ?? Array.Empty<TransportPieceDef>();
        var pieceRuleCache = BuildPieceRuleCache(layout, transportCatalogAll);
        foreach (var grp in orderedNets
            .Select(n => (Net: n, OwnerId: layout.GetPlaceableIdsAt(n.SourcePort.WorldCell).FirstOrDefault()))
            .Where(x => x.OwnerId is not null)
            .GroupBy(x => (OwnerId: x.OwnerId!, ItemId: x.Net.ItemId.ToLowerInvariant())))
        {
            if (grp.Count() < 2) continue;
            if (!layout.Placeables.TryGetValue(grp.Key.OwnerId, out var pl) ||
                pl is not MachineInstance mi ||
                mi.Definition.OutputDistribution != OutputDistribution.FirstCompatible)
                continue;
            var distinctOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var grpNets = new List<RouteNetRequest>();
            foreach (var entry in grp)
            {
                var gn = entry.Net;
                grpNets.Add(gn);
                var tids = layout.GetPlaceableIdsAt(gn.TargetPort.WorldCell);
                if (tids.Count > 0) distinctOwners.Add(tids[0]);
                else if (layout.Space.FixedAnchors.FirstOrDefault(a => a.Bounds.Contains(gn.TargetPort.WorldCell)) is { } anc) distinctOwners.Add("A:" + anc.InstanceId);
                else distinctOwners.Add(gn.TargetPort.WorldCell.ToString());
            }
            if (distinctOwners.Count >= 2)
            {
                double totalRate = grpNets.Sum(n => n.RequiredRatePerSecond);
                fanoutMap[grp.Key] = (totalRate, distinctOwners.Count);

                // Planeja a árvore RoundRobin determinística (1→2, 1→4, 1→8...) quando aplicável.
                string chId = grpNets[0].EffectiveChannelId;
                var chPieces = transportCatalogAll
                    .Where(p => string.Equals(p.ChannelId, chId, StringComparison.OrdinalIgnoreCase) && !p.IsTeleporter)
                    .ToList();
                if (distinctOwners.Count == grpNets.Count &&
                    RoundRobinFanoutGuide.TrySelectArityAndDepth(chPieces, distinctOwners.Count, totalRate, out int arity, out int depth))
                {
                    string gKey = $"{grp.Key.OwnerId}|{grp.Key.ItemId}";
                    foreach (var kv in RoundRobinFanoutGuide.BuildGroupPlans(gKey, grpNets, arity, depth, totalRate))
                        splitPlans[kv.Key] = kv.Value;
                }
            }
        }
        ActiveFanoutGroups.Value = fanoutMap.Count > 0 ? fanoutMap : null;
        ActiveSplitPlans.Value = splitPlans.Count > 0 ? splitPlans : null;
        var rrPieceIdSet = transportCatalogAll
            .Where(p => p.Connections is { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 })
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        ActiveRoundRobinPieceIds.Value = rrPieceIdSet.Count > 0 ? rrPieceIdSet : null;

        // Mantém as nets irmãs de um mesmo grupo de árvore RoundRobin agrupadas consecutivamente
        // na ordem espacial dos ramos (0, 1, 2, 3...) para que a árvore seja ancorada de forma coerente.
        List<RouteNetRequest> GroupSplitSiblings(IEnumerable<RouteNetRequest> sequence)
        {
            var list = sequence as List<RouteNetRequest> ?? sequence.ToList();
            if (splitPlans.Count == 0 || list.Count <= 1) return list;
            var groupOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int nextOrd = 0;
            foreach (var n in list)
            {
                string key = splitPlans.TryGetValue(n.NetId, out var sp) ? sp.GroupKey : $"single:{n.NetId}";
                if (!groupOrder.ContainsKey(key)) groupOrder[key] = nextOrd++;
            }
            return list
                .OrderBy(n => groupOrder[splitPlans.TryGetValue(n.NetId, out var sp) ? sp.GroupKey : $"single:{n.NetId}"])
                .ThenBy(n => splitPlans.TryGetValue(n.NetId, out var sp) ? sp.NetIndexInGroup : 0)
                .ToList();
        }
        orderedNets = GroupSplitSiblings(orderedNets);
        var collectorNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in orderedNets.Where(net => (net.PreferPackedDelivery || net.MinimumArrivalUnitsPerVolume > 1) && net.Package is null)
            .GroupBy(net => (Owner: layout.GetPlaceableIdsAt(net.TargetPort.WorldCell).FirstOrDefault(),
                net.ItemId, net.EffectiveChannelId)))
        {
            if (group.Key.Owner is null || group.Count() < 2) continue;
            if (group.Any(net => net.MinimumArrivalUnitsPerVolume > 1))
            {
                collectorNets.UnionWith(group.Select(net => net.NetId));
                continue;
            }
            var matching = pieceLookup.Values.Where(piece => piece.ChannelId == group.Key.EffectiveChannelId).ToArray();
            double looseCapacity = matching.Where(piece => piece.IsFlatHorizontal && piece.StackSize == 1)
                .Select(piece => piece.MaxRatePerSecond).DefaultIfEmpty(0).Max();
            double rate = group.Sum(net => net.RequiredRatePerSecond);
            if (rate <= looseCapacity || !matching.Any(piece => piece.StackSize > 1 && piece.SupportsRates(0, rate / piece.StackSize)))
                continue;
            collectorNets.UnionWith(group.Select(net => net.NetId));
        }
        ActivePackCollectors.Value = collectorNets;

        static bool SharesCollectorCorridor(RouteNetRequest a, RouteNetRequest b, FactoryLayout layoutRef)
        {
            if (!string.Equals(a.ItemId, b.ItemId, StringComparison.OrdinalIgnoreCase))
                return false;
            string? targetA = layoutRef.GetPlaceableIdsAt(a.TargetPort.WorldCell).FirstOrDefault();
            string? targetB = layoutRef.GetPlaceableIdsAt(b.TargetPort.WorldCell).FirstOrDefault();
            if (targetA is null || !string.Equals(targetA, targetB, StringComparison.OrdinalIgnoreCase))
                return false;
            var extA = a.SourcePort.ExternalNeighborCell;
            var extB = b.SourcePort.ExternalNeighborCell;
            if (extA.Y != extB.Y)
                return false;
            var faceA = a.SourcePort.WorldFace;
            var faceB = b.SourcePort.WorldFace;
            if (faceA != faceB && faceA != faceB.Opposite())
                return false;
            if (faceA is Direction3D.East or Direction3D.West)
                return System.Math.Abs(extA.X - extB.X) <= 2;
            if (faceA is Direction3D.North or Direction3D.South)
                return System.Math.Abs(extA.Z - extB.Z) <= 2;
            return extA.ManhattanDistanceTo(extB) <= 4;
        }

        // Agrupa redes coletoras por corredor físico para projetar a vazão total futura de cada ramo
        // e incentivar o empilhamento antes que dois corredores saturem uma esteira solta.
        Dictionary<string, (int CorridorId, double CorridorRate)>? collectorCorridors = null;
        if (collectorNets.Count > 0)
        {
            var corrNets = orderedNets.Where(n => collectorNets.Contains(n.NetId)).ToList();
            var groups = new List<List<RouteNetRequest>>();
            foreach (var cn in corrNets)
            {
                List<RouteNetRequest>? match = null;
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    if (SharesCollectorCorridor(groups[gi][0], cn, layout))
                    {
                        match = groups[gi];
                        break;
                    }
                }
                if (match is null) groups.Add([cn]);
                else match.Add(cn);
            }
            collectorCorridors = new Dictionary<string, (int, double)>(corrNets.Count, StringComparer.OrdinalIgnoreCase);
            for (int gi = 0; gi < groups.Count; gi++)
            {
                double rateSum = 0.0;
                foreach (var gn in groups[gi]) rateSum += gn.RequiredRatePerSecond;
                foreach (var gn in groups[gi]) collectorCorridors[gn.NetId] = (gi, rateSum);
            }
        }

        // Pré-roteamento paralelo determinístico por agrupamentos espaciais (sementes afastadas) no Pass 1:
        // mantém múltiplos workers ativos em lotes sem árvores RoundRobin, descartando qualquer semente que
        // colida, falhe em regras de transferência ou cujo ponto de saída já foi absorvido por tronco anterior.
        if (orderedNets.Count >= 6 && splitPlans.Count == 0 && runCtrl is not null && runCtrl.GetEffectiveWorkerTarget() > 1)
        {
            var seeds = new List<int> { 0 };
            int maxSeeds = System.Math.Min(6, System.Math.Min(runCtrl.GetEffectiveWorkerTarget(), orderedNets.Count / 2));
            for (int i = 1; i < orderedNets.Count && seeds.Count < maxSeeds; i++)
            {
                var cand = orderedNets[i];
                bool farEnough = true;
                for (int j = 0; j < seeds.Count; j++)
                {
                    var prev = orderedNets[seeds[j]];
                    if (SharesCollectorCorridor(prev, cand, layout))
                    {
                        farEnough = false;
                        break;
                    }
                    int minDist = string.Equals(prev.ItemId, cand.ItemId, StringComparison.OrdinalIgnoreCase) ? 12 : 6;
                    if (cand.SourcePort.WorldCell.ManhattanDistanceTo(prev.SourcePort.WorldCell) < minDist)
                    {
                        farEnough = false;
                        break;
                    }
                }
                if (farEnough) seeds.Add(i);
            }

            if (seeds.Count >= 2)
            {
                int seedExtraSlots = runCtrl.AcquireExtraWorkerSlots(seeds.Count - 1);
                if (seedExtraSlots > 0)
                {
                    var seedRoutes = new TransportRoute?[seeds.Count];
                    var seedDiags = new Dictionary<string, string>[seeds.Count];
                    try
                    {
                        System.Threading.Tasks.Parallel.For(0, seeds.Count,
                            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 1 + seedExtraSlots, CancellationToken = runCtrl.Token },
                            si =>
                            {
                                using var _ = OptimizationRunContext.Enter(runCtrl);
                                runCtrl.EnforceResourceGuard(allowGc: false);
                                var localOcc = new Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>>();
                                var localHist = new Dictionary<GridCoord3D, double>();
                                var localDiag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                seedRoutes[si] = RouteSingleNet(layout, orderedNets[seeds[si]], opt, localOcc, localHist, presentFactor,
                                    portLookup, pieceLookup, machinePriorityGuards, localDiag, routedContext: null,
                                    navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, pieceRuleCache: pieceRuleCache,
                                    collectorCorridors: collectorCorridors);
                                seedDiags[si] = localDiag;
                            });
                    }
                    finally
                    {
                        runCtrl.ReleaseExtraWorkerSlots(seedExtraSlots);
                    }

                    var committedSeedRoutes = new List<TransportRoute>(seeds.Count);
                    var committedSeedNets = new List<RouteNetRequest>(seeds.Count);
                    for (int si = 0; si < seeds.Count; si++)
                    {
                        var route = seedRoutes[si];
                        if (route is null) continue;
                        var candNet = orderedNets[seeds[si]];

                        if (si > 0)
                        {
                            if (cellOccupancy.TryGetValue(candNet.SourcePort.ExternalNeighborCell, out var exitUsers) &&
                                exitUsers.Values.Any(u => string.Equals(u.ItemId, route.ItemId, StringComparison.OrdinalIgnoreCase)))
                                continue;
                            if (WouldRouteIntroduceConflict(route, cellOccupancy, opt))
                                continue;

                            if (collectorCorridors is not null && collectorCorridors.TryGetValue(candNet.NetId, out var seedCorr))
                            {
                                bool corridorMergeRisk = false;
                                for (int ci = 0; ci < route.Cells.Count && !corridorMergeRisk; ci++)
                                {
                                    var rc = route.Cells[ci];
                                    if ((rc.UnitsPerVolume ?? candNet.SourceUnitsPerVolume) != 1 || rc.PieceId is null)
                                        continue;
                                    if (!pieceLookup.TryGetValue(rc.PieceId, out var sp) || sp.StackSize > 1)
                                        continue;
                                    if (!cellOccupancy.TryGetValue(rc.Cell, out var occUsers))
                                        continue;
                                    foreach (var ou in occUsers.Values)
                                    {
                                        if (!ou.Packed && collectorCorridors.TryGetValue(ou.NetId, out var otherCorr) &&
                                            otherCorr.CorridorId != seedCorr.CorridorId &&
                                            seedCorr.CorridorRate + otherCorr.CorridorRate > sp.MaxRatePerSecond + 1e-9)
                                        {
                                            corridorMergeRisk = true;
                                            break;
                                        }
                                    }
                                }
                                if (corridorMergeRisk)
                                    continue;
                            }

                            var tempFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            var tempDiag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            var trialRoutes = new List<TransportRoute>(committedSeedRoutes.Count + 1);
                            trialRoutes.AddRange(committedSeedRoutes);
                            trialRoutes.Add(route);
                            var trialNets = new List<RouteNetRequest>(committedSeedNets.Count + 1);
                            trialNets.AddRange(committedSeedNets);
                            trialNets.Add(candNet);
                            ValidateConfiguredTransfers(layout, trialNets, opt, trialRoutes, tempFailed, portLookup, pieceLookup, tempDiag);
                            if (tempFailed.Count > 0)
                                continue;
                        }

                        diag.Remove(candNet.NetId);
                        routedMap[candNet.NetId] = route;
                        RegisterRouteOccupancy(route, cellOccupancy);
                        committedSeedRoutes.Add(route);
                        committedSeedNets.Add(candNet);
                    }
                }
            }
        }

        // Pass 1 sequencial com aborto imediato em falha estatica, estouro repetido de limite A* ou congestao irreversivel
        int pass1ConflictCap = System.Math.Max(36, orderedNets.Count);
        int pass1FailedConflictCap = System.Math.Max(24, (int)(orderedNets.Count * 0.75));
        int pass1FailCap = System.Math.Max(4, orderedNets.Count / 10);
        int pass1NodeLimitFails = 0;
        bool pass1FastFailed = false;
        for (int ni = 0; ni < orderedNets.Count; ni++)
        {
            OptimizationRunContext.EnforceResourceGuard(allowGc: false);
            var net = orderedNets[ni];
            if (routedMap.ContainsKey(net.NetId)) continue;
            var route = RouteSingleNet(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, routedContext: routedMap,
                navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, pieceRuleCache: pieceRuleCache,
                collectorCorridors: collectorCorridors);
            if (route is null)
            {
                failedIds.Add(net.NetId);
                string? dNow = diag.TryGetValue(net.NetId, out var dVal) ? dVal : null;
                bool staticNow = dNow is not null && IsStaticUnroutableDiag(dNow);
                if (dNow is not null && dNow.StartsWith("A*_NODE_LIMIT", StringComparison.Ordinal))
                    pass1NodeLimitFails++;
                if (staticNow || (!opt.DisableNegotiationFastFail && (
                    failedIds.Count > pass1FailCap ||
                    pass1NodeLimitFails >= 4 ||
                    (failedIds.Count >= 3 && swRoute.ElapsedMilliseconds >= 20_000) ||
                    (failedIds.Count >= 2 && swRoute.ElapsedMilliseconds >= 45_000))))
                {
                    pass1FastFailed = true;
                    for (int ri = ni + 1; ri < orderedNets.Count; ri++)
                        failedIds.Add(orderedNets[ri].NetId);
                    OptimizationRunContext.Log($"FASTFAIL_ABORTED_PASS1 at={ni + 1}/{orderedNets.Count} static={staticNow} nodeLimit={pass1NodeLimitFails} failed={failedIds.Count} ({swRoute.ElapsedMilliseconds}ms)");
                    break;
                }
            }
            else
            {
                diag.Remove(net.NetId);
                routedMap[net.NetId] = route;
                RegisterRouteOccupancy(route, cellOccupancy);
                if (orderedNets.Count >= 16 && ((ni & 3) == 3 || failedIds.Count > 0))
                {
                    int curConf = CountCongestedCells(cellOccupancy, opt);
                    if (!opt.DisableNegotiationFastFail && (curConf > pass1ConflictCap || (failedIds.Count > 0 && curConf > pass1FailedConflictCap)))
                    {
                        pass1FastFailed = true;
                        for (int ri = ni + 1; ri < orderedNets.Count; ri++)
                            failedIds.Add(orderedNets[ri].NetId);
                        OptimizationRunContext.Log($"FASTFAIL_ABORTED_PASS1 at={ni + 1}/{orderedNets.Count} conf={curConf} failed={failedIds.Count} ({swRoute.ElapsedMilliseconds}ms)");
                        break;
                    }
                }
            }
        }

        // Portfolio paralelo de ordens alternativas quando Pass 1 teve conflitos/falhas nao estaticas
        bool pass1StaticFail = failedIds.Any(id => diag.TryGetValue(id, out var d) && IsStaticUnroutableDiag(d));
        int pass1Conflicts = CountCongestedCells(cellOccupancy, opt);
        bool pass1ExcessiveCongestion = pass1FastFailed
            || failedIds.Count > pass1FailCap
            || pass1Conflicts > pass1ConflictCap
            || (failedIds.Count > 0 && pass1Conflicts > pass1FailedConflictCap);
        if (!pass1StaticFail && !pass1ExcessiveCongestion && (failedIds.Count > 0 || pass1Conflicts > 0))
        {
            var portfolioOrders = new List<List<RouteNetRequest>>(4);
            if (failedIds.Count > 0)
            {
                portfolioOrders.Add(GroupSplitSiblings(orderedNets
                    .OrderByDescending(n => failedIds.Contains(n.NetId))
                    .ThenBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenBy(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)));
            }
            if (runCtrl is not null && runCtrl.GetEffectiveWorkerTarget() > 1 && orderedNets.Count <= 48 && swRoute.ElapsedMilliseconds < 4000)
            {
                portfolioOrders.Add(GroupSplitSiblings(orderedNets
                    .OrderBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenByDescending(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)));
                portfolioOrders.Add(GroupSplitSiblings(orderedNets
                    .OrderBy(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.SourcePort.WorldCell.Y)
                    .ThenBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)));
                portfolioOrders.Add(GroupSplitSiblings(orderedNets
                    .OrderBy(n => n.TargetPort.WorldCell.ManhattanDistanceTo(n.SourcePort.WorldCell))
                    .ThenByDescending(n => n.SourcePort.WorldCell.Y)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)));
            }

            int extraSlots = runCtrl is not null && portfolioOrders.Count >= 2
                ? runCtrl.AcquireExtraWorkerSlots(System.Math.Min(portfolioOrders.Count - 1, 3))
                : 0;
            int maxTrials = extraSlots > 0 ? portfolioOrders.Count : (failedIds.Count > 0 && failedIds.Count <= 6 && orderedNets.Count <= 24 ? 1 : 0);

            if (maxTrials > 0)
            {
                var trials = new (
                    Dictionary<string, TransportRoute> Routed,
                    HashSet<string> Failed,
                    Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> Occ,
                    Dictionary<GridCoord3D, double> Hist,
                    Dictionary<string, string> Diag,
                    int Conflicts)?[maxTrials];

                void RunPortfolioTrial(int idx)
                {
                    if (runCtrl is not null) runCtrl.EnforceResourceGuard(allowGc: false);
                    var rOcc = new Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>>();
                    var rHist = new Dictionary<GridCoord3D, double>();
                    var rRouted = new Dictionary<string, TransportRoute>(StringComparer.OrdinalIgnoreCase);
                    var rFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var rDiag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var net in portfolioOrders[idx])
                    {
                        var route = RouteSingleNet(layout, net, opt, rOcc, rHist, presentFactor, portLookup, pieceLookup, machinePriorityGuards, rDiag, routedContext: rRouted,
                            navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, pieceRuleCache: pieceRuleCache,
                            collectorCorridors: collectorCorridors);
                        if (route is null) rFailed.Add(net.NetId);
                        else { rDiag.Remove(net.NetId); rRouted[net.NetId] = route; RegisterRouteOccupancy(route, rOcc); }
                    }
                    trials[idx] = (rRouted, rFailed, rOcc, rHist, rDiag, CountCongestedCells(rOcc, opt));
                }

                try
                {
                    if (extraSlots > 0)
                    {
                        System.Threading.Tasks.Parallel.For(0, maxTrials,
                            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 1 + extraSlots, CancellationToken = runCtrl!.Token },
                            idx =>
                            {
                                using var _ = OptimizationRunContext.Enter(runCtrl);
                                RunPortfolioTrial(idx);
                            });
                    }
                    else
                    {
                        RunPortfolioTrial(0);
                    }
                }
                finally
                {
                    if (extraSlots > 0) runCtrl!.ReleaseExtraWorkerSlots(extraSlots);
                }

                int bestF = failedIds.Count;
                int bestC = pass1Conflicts;
                for (int ti = 0; ti < maxTrials; ti++)
                {
                    if (trials[ti] is not { } tr) continue;
                    if (tr.Failed.Count < bestF || (tr.Failed.Count == bestF && tr.Conflicts < bestC))
                    {
                        bestF = tr.Failed.Count;
                        bestC = tr.Conflicts;
                        routedMap = tr.Routed;
                        failedIds = tr.Failed;
                        cellOccupancy = tr.Occ;
                        historyPenalty = tr.Hist;
                        diag.Clear();
                        foreach (var kv in tr.Diag) diag[kv.Key] = kv.Value;
                    }
                }
            }
        }

        int iterations = 1;
        int conflicts = CountCongestedCells(cellOccupancy, opt);
        int bestFailed = failedIds.Count;
        int bestConflicts = conflicts;
        int stagnantIterations = 0;
        var bestRoutedSnap = new Dictionary<string, TransportRoute>(routedMap, StringComparer.OrdinalIgnoreCase);
        var bestFailedSnap = new HashSet<string>(failedIds, StringComparer.OrdinalIgnoreCase);
        var bestDiagSnap = new Dictionary<string, string>(diag, StringComparer.OrdinalIgnoreCase);

        bool hasStaticUnroutable = failedIds.Any(id => diag.TryGetValue(id, out var d) && IsStaticUnroutableDiag(d));
        bool hasExcessivePass1Failures = !opt.DisableNegotiationFastFail && (
            failedIds.Count > pass1FailCap
            || conflicts > pass1ConflictCap
            || (failedIds.Count > 0 && conflicts > pass1FailedConflictCap)
            || (swRoute.ElapsedMilliseconds > 12000 && (failedIds.Count > 1 || conflicts > 8)));
        if (hasStaticUnroutable || hasExcessivePass1Failures)
            OptimizationRunContext.Log($"ROUTE_FASTFAIL static={hasStaticUnroutable} pass1Fail={failedIds.Count}/{orderedNets.Count} pass1Conf={conflicts} ({swRoute.ElapsedMilliseconds}ms)");

        var netByIdNeg = orderedNets.ToDictionary(n => n.NetId, StringComparer.OrdinalIgnoreCase);

        while (!hasStaticUnroutable && !hasExcessivePass1Failures && (conflicts > 0 || failedIds.Count > 0) && iterations <= opt.MaxNegotiationIterations)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            OptimizationRunContext.SetPhase($"Negociando conflitos (iter {iterations}/{opt.MaxNegotiationIterations}, conflitos={conflicts}, falhas={failedIds.Count})...");
            if (iterations == 1 || (iterations % 5) == 0)
                OptimizationRunContext.Log($"ROUTE_NEG iter={iterations}/{opt.MaxNegotiationIterations} conflicts={conflicts} failed={failedIds.Count} ({swRoute.ElapsedMilliseconds}ms)");

            var congestedCells = new List<GridCoord3D>();
            var congestedNetIds = new HashSet<string>(failedIds, StringComparer.OrdinalIgnoreCase);
            foreach (var (cell, users) in cellOccupancy)
            {
                if (IsCellCongested(users, opt))
                {
                    congestedCells.Add(cell);
                    historyPenalty[cell] = System.Math.Min(160.0, historyPenalty.GetValueOrDefault(cell) + opt.HistoryPenaltyStep * (users.Count - 1) * System.Math.Min(iterations, 4));
                    foreach (var netId in users.Keys) congestedNetIds.Add(netId);
                }
            }

            presentFactor = System.Math.Min(presentFactor * System.Math.Max(opt.CongestionGrowthFactor, 2.0), 120.0);

            int mode = iterations % 3;
            bool collectiveRipUp = mode != 1;
            if (mode == 0 && congestedCells.Count > 0)
            {
                foreach (var (cell, users) in cellOccupancy)
                {
                    if (congestedCells.Any(cc => cc.ManhattanDistanceTo(cell) <= 2))
                    {
                        foreach (var netId in users.Keys) congestedNetIds.Add(netId);
                    }
                }
            }

            // Quando ha nets falhas, arranca vizinhas ao redor de seus terminais (ou camada Y) e roteia as falhas primeiro
            if (failedIds.Count > 0 && (congestedCells.Count == 0 || stagnantIterations >= 1))
            {
                collectiveRipUp = true;
                var failedEndpoints = new List<GridCoord3D>(failedIds.Count * 2);
                var failedLayers = new HashSet<int>();
                foreach (var fid in failedIds)
                {
                    if (!netByIdNeg.TryGetValue(fid, out var fn)) continue;
                    var sExt = fn.SourcePort.ExternalNeighborCell;
                    var tExt = fn.TargetPort.ExternalNeighborCell;
                    failedEndpoints.Add(sExt);
                    failedEndpoints.Add(tExt);
                    failedLayers.Add(sExt.Y);
                    failedLayers.Add(tExt.Y);
                }

                int beforeAdded = congestedNetIds.Count;
                int radius = stagnantIterations >= 2 ? 8 : 4;
                foreach (var (cell, users) in cellOccupancy)
                {
                    if (failedEndpoints.Any(ep => ep.ManhattanDistanceTo(cell) <= radius))
                    {
                        historyPenalty[cell] = historyPenalty.GetValueOrDefault(cell) + opt.HistoryPenaltyStep * 0.5;
                        foreach (var netId in users.Keys) congestedNetIds.Add(netId);
                    }
                }

                if (congestedNetIds.Count == beforeAdded || stagnantIterations >= 3)
                {
                    foreach (var (cell, users) in cellOccupancy)
                    {
                        if (failedLayers.Contains(cell.Y) || orderedNets.Count <= 24)
                            foreach (var netId in users.Keys) congestedNetIds.Add(netId);
                    }
                }
            }

            // Para árvores RoundRobin: só arranca o grupo inteiro quando alguma irmã falhou, quando um divisor
            // RoundRobin do grupo está congestionado ou em estagnação (>= 2). Conflitos apenas nas esteiras-folha
            // permitem rerotear somente as nets em conflito reutilizando os divisores já ancorados (10x mais rápido).
            HashSet<string>? ripUpSplitNets = null;
            if (splitPlans.Count > 0)
            {
                var fullRipGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var id in congestedNetIds)
                {
                    if (!splitPlans.TryGetValue(id, out var sp)) continue;
                    if (failedIds.Contains(id) || stagnantIterations >= 2)
                    {
                        fullRipGroups.Add(sp.GroupKey);
                        continue;
                    }
                    // Verifica se alguma célula congestionada envolve uma peça RoundRobin desta net
                    foreach (var cc in congestedCells)
                    {
                        if (cellOccupancy.TryGetValue(cc, out var cUsers) &&
                            cUsers.TryGetValue(id, out var entry) &&
                            entry.Segment.PieceId is not null &&
                            pieceLookup.TryGetValue(entry.Segment.PieceId, out var cPiece) &&
                            cPiece.Connections is { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 })
                        {
                            fullRipGroups.Add(sp.GroupKey);
                            break;
                        }
                    }
                }
                if (fullRipGroups.Count > 0)
                {
                    ripUpSplitNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in splitPlans)
                    {
                        if (fullRipGroups.Contains(kv.Value.GroupKey))
                        {
                            congestedNetIds.Add(kv.Key);
                            ripUpSplitNets.Add(kv.Key);
                        }
                    }
                }
            }

            if (collectiveRipUp)
            {
                foreach (var netId in congestedNetIds)
                {
                    if (routedMap.TryGetValue(netId, out var oldRoute))
                    {
                        UnregisterRouteOccupancy(oldRoute, cellOccupancy);
                        routedMap.Remove(netId);
                    }
                }
            }
            else if (ripUpSplitNets is not null)
            {
                foreach (var netId in ripUpSplitNets)
                {
                    if (routedMap.TryGetValue(netId, out var oldRoute))
                    {
                        UnregisterRouteOccupancy(oldRoute, cellOccupancy);
                        routedMap.Remove(netId);
                    }
                }
            }

            IEnumerable<RouteNetRequest> passNets = mode switch
            {
                2 => orderedNets
                    .OrderByDescending(n => failedIds.Contains(n.NetId))
                    .ThenBy(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.SourcePort.WorldCell.Y)
                    .ThenBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase),
                0 => orderedNets
                    .OrderByDescending(n => failedIds.Contains(n.NetId))
                    .ThenBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenBy(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase),
                _ => orderedNets
                    .OrderByDescending(n => failedIds.Contains(n.NetId))
            };

            var toReroute = GroupSplitSiblings(passNets.Where(n => congestedNetIds.Contains(n.NetId)));

            foreach (var net in toReroute)
            {
                OptimizationRunContext.EnforceResourceGuard(allowGc: false);
                if (!collectiveRipUp && routedMap.TryGetValue(net.NetId, out var oldRoute))
                {
                    UnregisterRouteOccupancy(oldRoute, cellOccupancy);
                    routedMap.Remove(net.NetId);
                }

                var newRoute = RouteSingleNet(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, routedContext: routedMap,
                    navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, pieceRuleCache: pieceRuleCache,
                    collectorCorridors: collectorCorridors);
                if (newRoute is null)
                {
                    routedMap.Remove(net.NetId);
                    failedIds.Add(net.NetId);
                }
                else
                {
                    failedIds.Remove(net.NetId);
                    diag.Remove(net.NetId);
                    routedMap[net.NetId] = newRoute;
                    RegisterRouteOccupancy(newRoute, cellOccupancy);
                }
            }

            conflicts = CountCongestedCells(cellOccupancy, opt);
            int minConflictDrop = bestConflicts >= 10 ? System.Math.Max(1, bestConflicts / 10) : 1;
            bool improved = failedIds.Count < bestFailed
                || (failedIds.Count == bestFailed && conflicts <= bestConflicts - minConflictDrop);
            if (improved)
            {
                bestFailed = failedIds.Count;
                bestConflicts = conflicts;
                stagnantIterations = 0;
                bestRoutedSnap = new Dictionary<string, TransportRoute>(routedMap, StringComparer.OrdinalIgnoreCase);
                bestFailedSnap = new HashSet<string>(failedIds, StringComparer.OrdinalIgnoreCase);
                bestDiagSnap = new Dictionary<string, string>(diag, StringComparer.OrdinalIgnoreCase);
            }
            else if (++stagnantIterations >= (bestConflicts <= 4 ? 6 : 3) ||
                (stagnantIterations >= (failedIds.Count == 0 && bestConflicts <= 2 ? 4 : 2) && swRoute.ElapsedMilliseconds > 12000) ||
                (conflicts == 0 && failedIds.Count > 0 && stagnantIterations >= 2 &&
                 failedIds.All(id => diag.TryGetValue(id, out var d) && (IsStaticUnroutableDiag(d) || IsSmallDeadEndDiag(d)))))
            {
                break;
            }
            if (iterations >= 10 && conflicts > 12)
                break;
            if (swRoute.ElapsedMilliseconds > 18000 && (failedIds.Count > 0 || conflicts > 6))
                break;
            iterations++;
        }

        if ((conflicts > 0 || failedIds.Count > 0) &&
            (failedIds.Count > bestFailed || (failedIds.Count == bestFailed && conflicts >= bestConflicts)))
        {
            routedMap = bestRoutedSnap;
            failedIds = bestFailedSnap;
            diag.Clear();
            foreach (var kv in bestDiagSnap) diag[kv.Key] = kv.Value;
            cellOccupancy.Clear();
            foreach (var r in routedMap.Values) RegisterRouteOccupancy(r, cellOccupancy);
            conflicts = CountCongestedCells(cellOccupancy, opt);
        }

        if (conflicts > 0)
        {
            foreach (var (cell, users) in cellOccupancy)
            {
                if (!IsCellCongested(users, opt)) continue;
                var info = string.Join(",", users.Values.Select(u =>
                    $"{u.NetId}:{u.Segment.PieceId}@{u.Segment.PieceOrigin}h={u.Segment.PieceHeading}out={u.Segment.OutputIndex}r={u.Rate:0.##}"));
                diag[$"CONFLICT@{cell}"] = info;
            }
        }

        var junctionPieces = new Dictionary<GridCoord3D, TransportPieceDef>();
        foreach (var (cell, users) in cellOccupancy)
        {
            if (users.Count > 1 && IsCellCompatible(users, opt, out var piece) && piece is not null)
                junctionPieces.Add(cell, piece);
        }

        var passages = TransportTopology.MachinePassages(layout).ToArray();
        var portUse = routedMap.Values.SelectMany(route =>
            new[] { (Port: route.SourcePort, Route: route, Rate: route.RequiredRatePerSecond),
                    (Port: route.TargetPort, Route: route, Rate: route.ArrivalVolumeRate) }
                .Concat(route.Cells.Where(cell => cell.Kind == TransportSegmentKind.MachineBypass)
                    .SelectMany(cell => passages.Where(passage => passage.IsUsedBy(cell))
                        .SelectMany(passage => passage.Ports.Select(port => (Port: port, Route: route, Rate: route.VolumeRate(cell)))))));
        foreach (var group in portUse.GroupBy(link => link.Port.Key))
        {
            var definition = group.First().Port.Definition;
            double sumRate = group.Sum(link => link.Rate);
            bool overCapacity = sumRate > definition.MaxRatePerSecond + 1e-9;
            bool rejectsMixed = !definition.AcceptsMultipleItems && group.Select(link => link.Route.ItemId).Distinct().Skip(1).Any();
            if (overCapacity || rejectsMixed)
            {
                string reason = overCapacity
                    ? $"PORT_CAP({definition.Id}@{group.Key.Cell}: {sumRate:0.##}>{definition.MaxRatePerSecond:0.##})"
                    : $"PORT_MIXED({definition.Id}@{group.Key.Cell})";
                foreach (var link in group)
                {
                    failedIds.Add(link.Route.NetId);
                    diag[link.Route.NetId] = reason;
                }
            }
        }

        List<TransportRoute> BuildFinalRoutes()
        {
            var list = new List<TransportRoute>(routedMap.Count);
            foreach (var net in nets)
            {
                if (!routedMap.TryGetValue(net.NetId, out var route)) continue;

                if (junctionPieces.Count > 0 && route.Cells.Any(c => junctionPieces.ContainsKey(c.Cell)))
                {
                    var taggedCells = route.Cells.Select(c =>
                        junctionPieces.TryGetValue(c.Cell, out var piece)
                            ? c with { Kind = TransportSegmentKind.SplitterOrMerger, PieceId = piece.Id, PieceOrigin = c.Cell, PieceObjectCount = piece.ObjectCount, PieceHeading = null }
                            : c).ToList();

                    route = new TransportRoute(
                        route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                        route.SourcePort, route.TargetPort, taggedCells, route.TotalCost, route.IsDirectCoupling, route.CustomChannelId,
                        package: route.Package);
                }

                list.Add(route);
            }
            return list;
        }

        var finalRoutes = BuildFinalRoutes();
        var offendingInstances = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
        ValidateConfiguredTransfers(layout, nets, opt, finalRoutes, failedIds, portLookup, pieceLookup, diag, offendingInstances);

        if (conflicts == 0 && offendingInstances.Count > 0)
        {
            var forbiddenInstances = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            var netByIdRepair = nets.ToDictionary(n => n.NetId, StringComparer.OrdinalIgnoreCase);

            for (int repairIter = 0; repairIter < 4 && offendingInstances.Count > 0; repairIter++)
            {
                int prevCount = forbiddenInstances.Count;
                foreach (var inst in offendingInstances)
                    forbiddenInstances.Add(inst);
                if (forbiddenInstances.Count == prevCount) break;

                var toReroute = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in routedMap)
                {
                    if (kv.Value.Cells.Any(c => c.PieceId is not null && c.PieceOrigin.HasValue && c.PieceHeading.HasValue &&
                        offendingInstances.Contains((c.PieceId, c.PieceOrigin.Value, c.PieceHeading.Value))))
                    {
                        toReroute.Add(kv.Key);
                    }
                }
                if (toReroute.Count == 0) break;

                if (splitPlans.Count > 0)
                {
                    var affectedGroups = toReroute
                        .Select(id => splitPlans.TryGetValue(id, out var sp) ? sp.GroupKey : null)
                        .Where(k => k is not null)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (affectedGroups.Count > 0)
                    {
                        foreach (var kv in splitPlans)
                            if (affectedGroups.Contains(kv.Value.GroupKey) && routedMap.ContainsKey(kv.Key))
                                toReroute.Add(kv.Key);
                    }
                }

                foreach (var netId in toReroute)
                {
                    UnregisterRouteOccupancy(routedMap[netId], cellOccupancy);
                    routedMap.Remove(netId);
                    failedIds.Remove(netId);
                    diag.Remove(netId);
                }

                foreach (var netId in toReroute
                    .OrderBy(id => splitPlans.TryGetValue(id, out var sp) ? sp.GroupKey : id, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(id => splitPlans.TryGetValue(id, out var sp) ? sp.NetIndexInGroup : 0))
                {
                    var net = netByIdRepair[netId];
                    var repaired = RouteSingleNet(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, forbiddenInstances, routedContext: routedMap,
                        navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, pieceRuleCache: pieceRuleCache,
                        collectorCorridors: collectorCorridors);
                    if (repaired is null)
                    {
                        failedIds.Add(netId);
                    }
                    else
                    {
                        diag.Remove(netId);
                        routedMap[netId] = repaired;
                        RegisterRouteOccupancy(repaired, cellOccupancy);
                    }
                }

                conflicts = CountCongestedCells(cellOccupancy, opt);
                finalRoutes = BuildFinalRoutes();
                offendingInstances.Clear();
                ValidateConfiguredTransfers(layout, nets, opt, finalRoutes, failedIds, portLookup, pieceLookup, diag, offendingInstances);
                if (conflicts > 0) break;
            }
        }

        OptimizationRunContext.Log($"ROUTE_END routed={finalRoutes.Count}/{nets.Count} fail={failedIds.Count} conf={conflicts} iter={iterations - 1} ({swRoute.ElapsedMilliseconds}ms)");
        return new RoutingResult(
            negotiationIterations: iterations - 1,
            remainingConflicts: conflicts,
            routes: finalRoutes,
            failedNetIds: failedIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList(),
            junctionCells: junctionPieces.Keys.ToArray());
        }
        finally
        {
            _lastGlobalDiag = new Dictionary<string, string>(diag, StringComparer.OrdinalIgnoreCase);
            ActiveNavGrid.Value = null;
            ActiveFanoutGroups.Value = null;
            ActiveSplitPlans.Value = null;
            ActiveRoundRobinPieceIds.Value = null;
            ActivePackCollectors.Value = null;
            ActiveSourceNeighbors.Value = null;
        }
    }

    private static TransportRoute? RouteSingleNet(
        FactoryLayout layout, RouteNetRequest net, RoutingOptions opt,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty, double presentFactor,
        Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> portLookup,
        Dictionary<string, TransportPieceDef> pieceLookup,
        Dictionary<GridCoord3D, List<(WorldPort TopOut, WorldPort[] SecondaryOuts, WorldPort[] AllPorts)>> machinePriorityGuards,
        Dictionary<string, string> diag,
        HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? forbiddenInstances = null,
        IReadOnlyDictionary<string, TransportRoute>? routedContext = null,
        NavGrid? navGrid = null,
        Dictionary<GridCoord3D, List<(string NetId, string ItemId, string ChannelId)>>? sourceNeighborMap = null,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans = null,
        Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>? pieceRuleCache = null,
        Dictionary<string, (int CorridorId, double CorridorRate)>? collectorCorridors = null)
    {
        OptimizationRunContext.ThrowIfCancellationRequested();
        OptimizationRunContext.SetPhase($"Roteando {net.NetId} ({net.ItemId})...");
        if (net.SourcePortOptions is not { Count: > 0 } ports)
            return FindRouteFromSource(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, forbiddenInstances, routedContext, navGrid, sourceNeighborMap, splitPlans, pieceRuleCache, collectorCorridors);

        var catalog = opt.TransportPieces ?? Array.Empty<TransportPieceDef>();
        var selected = TransportTopology.FirstConnectedOutput(layout, ports, net, catalog, cell =>
            cellOccupancy.TryGetValue(cell, out var entries) ? entries.Values.Select(entry => entry.Segment) : [], portLookup, pieceLookup);
        foreach (var source in selected.HasValue ? [selected.Value] : ports)
        {
            var route = FindRouteFromSource(layout, net with { SourcePort = source }, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, forbiddenInstances, routedContext, navGrid, sourceNeighborMap, splitPlans, pieceRuleCache, collectorCorridors);
            if (route is not null) return route;
        }
        return null;
    }

    private static TransportRoute? FindRouteFromSource(
        FactoryLayout layout,
        RouteNetRequest net,
        RoutingOptions opt,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty,
        double presentFactor,
        Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> portLookup,
        Dictionary<string, TransportPieceDef> pieceLookup,
        Dictionary<GridCoord3D, List<(WorldPort TopOut, WorldPort[] SecondaryOuts, WorldPort[] AllPorts)>> machinePriorityGuards,
        Dictionary<string, string> diag,
        HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? forbiddenInstances = null,
        IReadOnlyDictionary<string, TransportRoute>? routedContext = null,
        NavGrid? navGrid = null,
        Dictionary<GridCoord3D, List<(string NetId, string ItemId, string ChannelId)>>? sourceNeighborMap = null,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans = null,
        Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>? pieceRuleCache = null,
        Dictionary<string, (int CorridorId, double CorridorRate)>? collectorCorridors = null)
    {
        navGrid ??= ActiveNavGrid.Value;
        sourceNeighborMap ??= ActiveSourceNeighbors.Value;
        splitPlans ??= ActiveSplitPlans.Value;
        var tags = net.ItemTags ?? TagSet.Empty;
        if (!net.SourcePort.Definition.AllowsItem(PortDirection.Output, net.EffectiveChannelId, net.ItemId, tags) ||
            net.RequiredRatePerSecond > net.SourcePort.Definition.MaxRatePerSecond + 1e-9)
        {
            diag[net.NetId] = $"SOURCE_REJECT_OR_RATE(rate={net.RequiredRatePerSecond:0.##})";
            return null;
        }
        if (TransportTopology.IsSourceBlocked(layout, net.SourcePort, cell => cellOccupancy.TryGetValue(cell, out var users)
            ? users.Values.Select(entry => entry.Segment) : Array.Empty<TransportCell>(), evaluatingCandidate: true, pieces: pieceLookup))
        {
            diag[net.NetId] = $"SOURCE_BLOCKED_BY_RULE({net.SourcePort.WorldCell})";
            return null;
        }

        bool sourceRequiresAdjacentInput = FactoryRuleEvaluator.SourceRequiresAdjacentInput(layout, net.SourcePort);
        bool sourceRequiresBelt = FactoryRuleEvaluator.SourceRequiresBeltInput(layout, net.SourcePort);
        var sourceDropRules = FactoryRuleEvaluator.GetDropSightRules(layout, net.SourcePort);
        int? sourceSight = sourceDropRules is null ? net.SourcePort.Definition.MaxDropSightHeight : sourceDropRules.SearchHeight;

        var candidateTargets = (net.TargetPortOptions is { Count: > 0 } ? net.TargetPortOptions : [net.TargetPort])
            .Where(tp => tp.Definition.AllowsItem(PortDirection.Input, net.EffectiveChannelId, net.ItemId, tags))
            .Distinct()
            .ToList();
        if (candidateTargets.Count == 0)
        {
            diag[net.NetId] = "NO_COMPAT_TARGET_PORT";
            return null;
        }

        bool mustPackBeforeArrival = net.SourceUnitsPerVolume < net.MinimumArrivalUnitsPerVolume;
        if (opt.AllowDirectCoupling && !mustPackBeforeArrival)
        {
            foreach (var tp in candidateTargets)
            {
                if (sourceRequiresBelt && !tp.Definition.IsBeltInput) continue;
                var contact = TransportTopology.InputContact(layout, tp);
                var neighbor = net.SourcePort.ExternalNeighborCell;
                bool direct = contact == neighbor && net.SourcePort.WorldFace.Opposite() == tp.WorldFace;
                bool coveredDrop = contact == neighbor && contact != tp.WorldCell && tp.WorldFace == Direction3D.Up &&
                    !net.SourcePort.WorldFace.IsVertical() && !sourceRequiresAdjacentInput && opt.AllowBackboardFreefall &&
                    layout.Ruleset.SupportsFreefall;
                if (!direct && !coveredDrop) continue;
                var (receiver, receiverTags) = FactoryRuleEvaluator.ElementAt(layout, tp.WorldCell);
                int? sight = sourceDropRules is null ? sourceSight : sourceDropRules.ForReceiver(receiver, receiverTags);
                if ((sight is null || neighbor.Y - tp.WorldCell.Y <= sight) &&
                    net.RequiredRatePerSecond <= tp.Definition.MaxRatePerSecond + 1e-9)
                {
                    return new TransportRoute(
                        net.NetId, net.ItemId, net.Channel, net.RequiredRatePerSecond,
                        net.SourcePort, tp,
                        Array.Empty<TransportCell>(), 0.0, isDirectCoupling: true, customChannelId: net.CustomChannelId, placedObjectCount: 0,
                        package: net.Package);
                }
            }
        }

        var startCell = net.SourcePort.ExternalNeighborCell;
        var initialDir = net.SourcePort.WorldFace;

        var transportCatalog = opt.TransportPieces ?? Array.Empty<TransportPieceDef>();
        var passages = TransportTopology.MachinePassages(layout)
            .Where(passage => (opt.ForbiddenBypassMachineIds is null || !opt.ForbiddenBypassMachineIds.Contains(passage.MachineId)) &&
                passage.AcceptsItem(net.EffectiveChannelId, net.ItemId, tags))
            .GroupBy(passage => passage.Input)
            .SelectMany(group =>
            {
                var selected = group.First().Prioritized
                    ? TransportTopology.FirstConnectedOutput(layout, group.Select(passage => passage.Output), net, transportCatalog,
                        cell => cellOccupancy.TryGetValue(cell, out var entries) ? entries.Values.Select(entry => entry.Segment) : [], portLookup, pieceLookup)
                    : null;
                return group.Where(passage => !selected.HasValue || passage.Output == selected.Value);
            })
            .ToLookup(passage => TransportTopology.InputContact(layout, passage.Input).Step(passage.Input.WorldFace));
        var passageDropRules = layout.Physics.FactoryRules?.Any(r => r.Effect == FactoryRuleEffect.SetDropSightHeight) == true
            ? passages.SelectMany(group => group).Select(p => p.Output).Distinct()
                .ToDictionary(p => p, p => FactoryRuleEvaluator.GetDropSightRules(layout, p))
            : null;

        var validGoals = new List<GoalTarget>();
        bool hasOffsetExit = transportCatalog.Any(p => p.Connections?.Outputs.Any(o => o.ExitOffset is not null) == true);
        foreach (var tp in candidateTargets)
        {
            var gCell = TransportTopology.InputContact(layout, tp).Step(tp.WorldFace);
            var gDir = tp.WorldFace.Opposite();
            bool navigable = IsCellNavigable(layout, gCell) || (hasOffsetExit && layout.Space.OverallBounds.Contains(gCell)) ||
                (opt.AllowDirectCoupling &&
                passages.SelectMany(g => g).Any(p => p.Output.WorldCell == gCell && p.Output.WorldFace == gDir));
            if (navigable)
                validGoals.Add(new GoalTarget(tp, gCell, gDir));
        }

        if (!mustPackBeforeArrival && !sourceRequiresAdjacentInput && !sourceRequiresBelt &&
            opt.ChannelCatalog?.GetValueOrDefault(net.EffectiveChannelId)?.IsWireless == true)
        {
            foreach (var target in candidateTargets)
            {
                if (net.RequiredRatePerSecond > target.Definition.MaxRatePerSecond + 1e-9) continue;
                return new TransportRoute(net.NetId, net.ItemId, net.Channel, net.RequiredRatePerSecond,
                    net.SourcePort, target, [], 0, customChannelId: net.CustomChannelId, package: net.Package);
            }
        }

        if (validGoals.Count == 0)
        {
            diag[net.NetId] = $"NO_NAVIGABLE_GOAL(targets={candidateTargets.Count}, sample={candidateTargets[0].ExternalNeighborCell})";
            return null;
        }
        if (!IsCellNavigable(layout, startCell) && !(opt.AllowDirectCoupling && passages[net.SourcePort.WorldCell].Any()))
        {
            diag[net.NetId] = $"START_NOT_NAVIGABLE({startCell})";
            return null;
        }

        var goalsByCell = validGoals.ToLookup(g => g.Cell);
        var goalCells = validGoals.Select(g => g.Cell).Distinct().ToArray();

        bool channelAllowsGravity = (opt.ChannelCatalog is not null && opt.ChannelCatalog.TryGetValue(net.EffectiveChannelId, out var chDef))
            ? chDef.SupportsGravity
            : (net.Channel == FlowChannel.Solid && string.IsNullOrEmpty(net.CustomChannelId));
        bool canUseFreefall = layout.Ruleset.SupportsFreefall && channelAllowsGravity;

        var channelMatches = transportCatalog.Where(p => p.ChannelId == net.EffectiveChannelId).ToList();
        bool channelHasFilter = channelMatches.Any(p => p.IsFilter);
        if (!channelMatches.Any(piece => piece.StackSize > 1))
            channelMatches.RemoveAll(piece => !piece.SupportsRates(net.Package is null ? net.RequiredRatePerSecond : 0,
                net.Package is null ? 0 : net.RequiredRatePerSecond));
        var teleporterPieces = channelMatches.Where(p => p.IsTeleporter).ToList();
        var allActivePieces = channelMatches
            .Where(p => !p.IsTeleporter && (!p.IsJunctionOnly || p.IsSingleCellJunction || p.Connections is not null)
                && (layout.Ruleset.Is3D || p.SweptLocalCells.All(c => c.Y == 0))
                && (p.SegmentKind != TransportSegmentKind.FreefallDrop || (canUseFreefall && opt.AllowBackboardFreefall)))
            .ToList();
        bool hasRegisteredDropPiece = allActivePieces.Any(p => p.SegmentKind == TransportSegmentKind.FreefallDrop);

        bool hasNonAirPiece = allActivePieces.Any(p => p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc));
        if (!hasNonAirPiece && teleporterPieces.Count == 0 && passages.Count == 0 && (sourceRequiresAdjacentInput || !canUseFreefall))
        {
            diag[net.NetId] = sourceRequiresAdjacentInput
                ? $"SOURCE_REQUIRES_ADJACENT_INPUT(no_physical_piece ch={net.EffectiveChannelId})"
                : $"NO_ACTIVE_PIECES(ch={net.EffectiveChannelId}, rate={net.RequiredRatePerSecond:0.##})";
            return null;
        }

        bool needsUpward = goalCells.Length > 0 && goalCells.All(g => g.Y > startCell.Y);

        static bool IsHeavyContainerPiece(TransportPieceDef p) =>
            p.Connections is { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 }
            || p.StackSize > 1
            || p.TakeUnitsPerVolume > 0
            || (p.IsFilter && p.BufferCapacity > 0);

        static bool IsBulkyRampPiece(TransportPieceDef p) =>
            p.SegmentKind is TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown
            && p.Connections is not null && p.SweptLocalCells.Count >= 6;

        bool hasHeavyContainer = allActivePieces.Any(IsHeavyContainerPiece);
        bool hasBulkyRamp = allActivePieces.Any(IsBulkyRampPiece);

        bool requireRoundRobinSplit = false;
        int requiredSplitterDepth = 0;
        int requiredSplitterArity = 0;
        double fanoutTotalRate = net.RequiredRatePerSecond;
        RoundRobinFanoutGuide.NetSplitPlan? splitPlan = null;
        Dictionary<string, AssignedSplitterNode>? assignedSplitterNodes = null;
        HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? usedTreeSplitters = null;

        if (ActiveSplitPlans.Value is { } allSplitPlans && allSplitPlans.TryGetValue(net.NetId, out var plannedSplit))
        {
            splitPlan = plannedSplit;
            requireRoundRobinSplit = true;
            requiredSplitterDepth = plannedSplit.RequiredDepth;
            requiredSplitterArity = plannedSplit.Arity;
            fanoutTotalRate = plannedSplit.GroupTotalRate;
            if (routedContext is { Count: > 0 })
            {
                (assignedSplitterNodes, usedTreeSplitters) = CollectAssignedSplitterNodes(
                    routedContext, allSplitPlans, pieceLookup, plannedSplit.GroupKey, net.NetId);
            }
        }
        else
        {
            string? srcOwnerId = layout.GetPlaceableIdsAt(net.SourcePort.WorldCell).FirstOrDefault();
            if (srcOwnerId is not null &&
                ActiveFanoutGroups.Value is { } fg &&
                fg.TryGetValue((srcOwnerId, net.ItemId.ToLowerInvariant()), out var fInfo) &&
                RoundRobinFanoutGuide.TrySelectArityAndDepth(allActivePieces, fInfo.TargetCount, fInfo.TotalRate, out int fallbackArity, out int fallbackDepth))
            {
                requireRoundRobinSplit = true;
                requiredSplitterDepth = fallbackDepth;
                requiredSplitterArity = fallbackArity;
                fanoutTotalRate = fInfo.TotalRate;
            }
        }

        List<TransportPieceDef> SelectCanonicalSplitPieces(List<TransportPieceDef> sourcePieces, int targetArity, bool includeRamps)
        {
            var basePieces = sourcePieces
                .Where(p => !IsHeavyContainerPiece(p) && (includeRamps || !IsBulkyRampPiece(p)))
                .ToList();
            var assignedPieceIds = assignedSplitterNodes?.Values
                .Select(n => n.PieceId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var selectedSplitters = new List<TransportPieceDef>();
            var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddSplitter(TransportPieceDef p)
            {
                if (selectedIds.Add(p.Id))
                    selectedSplitters.Add(p);
            }

            if (assignedPieceIds is { Count: > 0 })
            {
                foreach (var p in sourcePieces.Where(p => assignedPieceIds.Contains(p.Id)))
                    AddSplitter(p);
            }

            var matchingArity = sourcePieces
                .Where(p => p.Connections is { IsRoundRobinDistribution: true, HasUniformEqualSplit: true } c &&
                    (targetArity < 2 || c.EffectiveBranchCount == targetArity))
                .ToList();

            // Prioridade 1: divisor horizontal neutro (evita explorar elevadores/droppers/filtros sem necessidade).
            var neutral = matchingArity
                .Where(p => p.TakeUnitsPerVolume == 0 && !p.IsFilter && p.StackSize == 1 &&
                    p.LocalInputPorts.Any(ip => !ip.Face.IsVertical()) &&
                    p.Connections!.Outputs.All(o => !o.Face.IsVertical()))
                .OrderBy(p => p.IsSplitter ? 0 : 1)
                .ThenBy(p => p.RoutingCost)
                .ThenBy(p => p.SweptLocalCells.Count)
                .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (neutral is not null)
                AddSplitter(neutral);

            double maxLooseRate = basePieces
                .Where(p => p.IsFlatHorizontal && p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc))
                .Select(p => System.Math.Min(p.MaxRatePerSecond, opt.MaxChannelRatePerCell))
                .DefaultIfEmpty(0.0)
                .Max();
            bool needsPacker = mustPackBeforeArrival ||
                ActivePackCollectors.Value?.Contains(net.NetId) == true ||
                (maxLooseRate > 1e-6 && fanoutTotalRate > maxLooseRate + 1e-6);
            if (needsPacker)
            {
                var packerSplitter = matchingArity
                    .Where(p => p.StackSize > 1 && p.TakeUnitsPerVolume == 0)
                    .OrderBy(p => p.RoutingCost)
                    .ThenBy(p => p.SweptLocalCells.Count)
                    .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (packerSplitter is not null)
                    AddSplitter(packerSplitter);
            }

            // Fallback (ex.: catálogos compactos sem divisor neutro): mantém apenas divisores exatos da aridade exigida.
            if (selectedSplitters.Count == 0)
            {
                foreach (var p in matchingArity)
                    AddSplitter(p);
            }

            basePieces.AddRange(selectedSplitters);
            return basePieces;
        }

        if (requireRoundRobinSplit)
        {
            var canonicalPieces = SelectCanonicalSplitPieces(allActivePieces, requiredSplitterArity, includeRamps: needsUpward || !hasBulkyRamp);
            var splitRoute = RunAStar(canonicalPieces, requireDepth: requiredSplitterDepth);
            if (splitRoute is not null)
                return splitRoute;
            if (!needsUpward && hasBulkyRamp)
            {
                var canonicalWithRamps = SelectCanonicalSplitPieces(allActivePieces, requiredSplitterArity, includeRamps: true);
                splitRoute = RunAStar(canonicalWithRamps, requireDepth: requiredSplitterDepth);
                if (splitRoute is not null)
                    return splitRoute;
                canonicalPieces = canonicalWithRamps;
            }
            if (allActivePieces.Count <= 8 && canonicalPieces.Count < allActivePieces.Count)
            {
                splitRoute = RunAStar(allActivePieces, requireDepth: requiredSplitterDepth);
                if (splitRoute is not null)
                    return splitRoute;
            }
            // Nunca cai para requireDepth=0: sem os divisores exigidos a bifurcação RoundRobin é fisicamente inválida.
            return null;
        }

        if (mustPackBeforeArrival || ActivePackCollectors.Value?.Contains(net.NetId) == true)
        {
            var packPieces = allActivePieces.Where(p => !IsHeavyContainerPiece(p) || p.StackSize > 1).ToList();
            var packed = RunAStar(packPieces, requireDepth: 0, requirePacked: true);

            // Só recorre a elevadores verticais quando o destino está acima e há contêiner que sobe (face Up);
            // nunca libera todos os divisores/filtros/droppers irrelevantes em rotas planas ou descendentes.
            if (packed is null && mustPackBeforeArrival && needsUpward)
            {
                var verticalLifters = allActivePieces
                    .Where(p => IsHeavyContainerPiece(p) && p.StackSize == 1 &&
                                p.Connections?.Outputs.Any(o => o.Face == Direction3D.Up) == true)
                    .ToList();
                if (verticalLifters.Count > 0)
                {
                    var packWithLift = packPieces.Concat(verticalLifters).Distinct().ToList();
                    packed = RunAStar(packWithLift, requireDepth: 0, requirePacked: true);
                }
            }
            if (packed is not null || mustPackBeforeArrival) return packed;
        }

        double looseRequiredRate = net.SourceUnitsPerVolume == 1 ? net.RequiredRatePerSecond : 0;
        double packedRequiredRate = net.SourceUnitsPerVolume > 1 ? net.RequiredRatePerSecond : 0;
        bool triedUsableSimple = false;
        TransportRoute? conflictedSimpleRoute = null;
        if (!needsUpward && (hasHeavyContainer || hasBulkyRamp))
        {
            var simplePieces = allActivePieces.Where(p => !IsHeavyContainerPiece(p) && !IsBulkyRampPiece(p)).ToList();
            bool hasUsableSimple = simplePieces.Any(p =>
                p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc) &&
                p.SupportsRates(looseRequiredRate, packedRequiredRate));
            if (hasUsableSimple)
            {
                triedUsableSimple = true;
                var simpleRoute = RunAStar(simplePieces, requireDepth: 0);
                if (simpleRoute is not null)
                {
                    // Em Pass 1 e nas primeiras iterações planas retorna rápido; só recorre a ponte 3D com rampa
                    // quando a negociação plana já subiu o fator de congestão (>= 4x) e ainda há conflito.
                    bool lateNegotiation = presentFactor >= opt.BaseCongestionPenalty * 4.0 - 1e-6;
                    if (!lateNegotiation || !hasBulkyRamp || !WouldRouteIntroduceConflict(simpleRoute, cellOccupancy, opt))
                        return simpleRoute;
                    conflictedSimpleRoute = simpleRoute;
                }
                else if (diag.TryGetValue(net.NetId, out var sDiag) && IsStaticUnroutableDiag(sDiag))
                {
                    return null;
                }
            }
        }

        if ((hasHeavyContainer || hasBulkyRamp) && (needsUpward || hasBulkyRamp))
        {
            var noContainerPieces = allActivePieces.Where(p => !IsHeavyContainerPiece(p)).ToList();
            bool hasUsable = noContainerPieces.Any(p =>
                p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc) &&
                p.SupportsRates(looseRequiredRate, packedRequiredRate));
            if (hasUsable)
            {
                var rampRoute = RunAStar(noContainerPieces, requireDepth: 0);
                if (rampRoute is not null)
                {
                    if (conflictedSimpleRoute is null ||
                        !WouldRouteIntroduceConflict(rampRoute, cellOccupancy, opt) ||
                        rampRoute.TotalCost < conflictedSimpleRoute.TotalCost - 1e-6)
                        return rampRoute;
                    return conflictedSimpleRoute;
                }
                if (conflictedSimpleRoute is not null)
                    return conflictedSimpleRoute;
            }
        }

        if (conflictedSimpleRoute is not null)
            return conflictedSimpleRoute;

        return RunAStar(allActivePieces, requireDepth: 0, complexFallback: triedUsableSimple);

        TransportRoute? RunAStar(List<TransportPieceDef> activePieces, int requireDepth,
            bool requirePacked = false, bool complexFallback = false)
        {
            requirePacked |= mustPackBeforeArrival;
            int minArrivalUnits = System.Math.Max(net.MinimumArrivalUnitsPerVolume, requirePacked ? 2 : 1);
        bool requireSplit = requireDepth > 0;
        bool hasUpwardPiece = activePieces.Any(p =>
            p.ExitLocalOffset.Y > 0 ||
            p.SweptLocalCells.Any(c => c.Y > 0) ||
            (p.Connections is { } pc && pc.Outputs.Any(o => o.ExitCell.Y > 0 || o.Face == Direction3D.Up)));
        if (needsUpward && !hasUpwardPiece && teleporterPieces.Count == 0 && passages.Count == 0)
        {
            diag[net.NetId] = $"GOAL_ABOVE_WITHOUT_UPWARD(srcY={startCell.Y}->minGoalY={goalCells.Min(g => g.Y)})";
            return null;
        }
        // Quando há rampas ou árvores multi-nível de contêineres RoundRobin ativas, libera também
        // as camadas Y alcançáveis no topo de cada nível de elevação para esteiras de interligação.
        HashSet<int>? allowedFlatLayers = null;
        if (!opt.AllowIntermediateRoutingLayers && canUseFreefall &&
            (!hasUpwardPiece || !needsUpward) && activePieces.Any(p => p.Connections is not null))
        {
            allowedFlatLayers = new HashSet<int>((needsUpward ? goalCells : goalCells.Where(g => g.Y <= startCell.Y))
                .Select(g => g.Y)
                .Append(layout.Space.OverallBounds.Min.Y)
                .Append(layout.Space.OverallBounds.Min.Y + 1)
                .Append(startCell.Y)
                .Concat(layout.Space.Platforms.Select(p => p.FloorY)));

            int maxY = layout.Space.OverallBounds.MaxExclusive.Y - 1;
            if (requireDepth > 0)
            {
                for (int d = 1; d <= requireDepth; d++)
                {
                    if (startCell.Y + d <= maxY) allowedFlatLayers.Add(startCell.Y + d);
                    if (layout.Space.OverallBounds.Min.Y + d <= maxY) allowedFlatLayers.Add(layout.Space.OverallBounds.Min.Y + d);
                }
            }

            if (hasUpwardPiece)
            {
                foreach (var p in activePieces)
                {
                    if (!IsBulkyRampPiece(p)) continue;
                    int rise = p.Connections is { Outputs.Count: > 0 } rc
                        ? rc.Outputs.Max(o => o.ExitCell.Y)
                        : p.ExitLocalOffset.Y;
                    if (rise > 0)
                    {
                        if (startCell.Y + rise <= maxY) allowedFlatLayers.Add(startCell.Y + rise);
                        if (layout.Space.OverallBounds.Min.Y + rise <= maxY) allowedFlatLayers.Add(layout.Space.OverallBounds.Min.Y + rise);
                    }
                }
            }
        }

        var higherPrioritySourcePorts = new List<WorldPort>();
        if (net.SourcePortOptions is { Count: > 1 } srcOpts)
        {
            foreach (var sp in srcOpts)
            {
                if (sp == net.SourcePort) break;
                higherPrioritySourcePorts.Add(sp);
            }
        }

        bool hasMultiCellConfigured = activePieces.Any(p => p.Connections is not null && p.SweptLocalCells.Count >= 4);
        int minGoalY = startCell.Y;
        int maxGoalY = startCell.Y;
        bool hasGoalYBounds = goalCells.Length > 0;
        if (hasGoalYBounds)
        {
            minGoalY = goalCells[0].Y;
            maxGoalY = goalCells[0].Y;
            for (int gi = 1; gi < goalCells.Length; gi++)
            {
                int gy = goalCells[gi].Y;
                if (gy < minGoalY) minGoalY = gy;
                if (gy > maxGoalY) maxGoalY = gy;
            }
        }
        var (hHoriz, hUp, hDown) = ComputeAdmissibleHeuristicWeights(opt, activePieces, canUseFreefall);
        double hScale = presentFactor > opt.BaseCongestionPenalty + 1e-6
            ? (hasMultiCellConfigured ? 2.6 : 1.6)
            : (hasMultiCellConfigured ? 2.0 : 1.0);
        if (hScale > 1.0)
        {
            hHoriz *= hScale;
            hUp *= hScale;
            hDown *= hScale;
        }
        double teleCapH = teleporterPieces.Count > 0 ? teleporterPieces.Min(tp => tp.RoutingCost + tp.ObjectCount * opt.ObjectCapPenaltyWeight) : double.PositiveInfinity;

        HashSet<(GridCoord3D Cell, bool RequiresBelt)>? verticalFirstCompatGuards = null;
        if (layout.Ruleset.SupportsFreefall && cellOccupancy.Count > 0)
        {
            foreach (var (occCell, occUsers) in cellOccupancy)
            {
                foreach (var u in occUsers.Values)
                {
                    if (!u.Segment.OutputIndex.HasValue || u.Segment.PieceId is null || !u.Segment.PieceOrigin.HasValue || !u.Segment.PieceHeading.HasValue)
                        continue;
                    if (!pieceLookup.TryGetValue(u.Segment.PieceId, out var adjPiece) ||
                        adjPiece.Connections is not { Distribution: OutputDistribution.FirstCompatible } adjConn)
                        continue;

                    foreach (int hiIdx in GetPieceHeadingRules(layout, adjPiece, u.Segment.PieceHeading.Value, pieceRuleCache).OrderedOutputs)
                    {
                        if (hiIdx == u.Segment.OutputIndex.Value) break;
                        var hiOut = adjConn.Outputs[hiIdx];
                        if (hiOut.MaxDropSightHeight is not int hiSight || hiSight <= 0) continue;
                        if (u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(hiOut.Cell, u.Segment.PieceHeading.Value) != occCell) continue;
                        var hiCell = u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(hiOut.ExitCell, u.Segment.PieceHeading.Value);
                        var hiFace = TransportPieceDef.OrientFace(hiOut.Face, u.Segment.PieceHeading.Value);
                        if (hiFace == Direction3D.Up) continue;
                        var airCell = hiCell.Step(hiFace);
                        if (!IsCellNavigable(layout, airCell, navGrid)) continue;
                        if (cellOccupancy.TryGetValue(airCell, out var au0) && au0.Values.Any(x => x.Segment.PieceId is not null))
                            continue;

                        bool adjRequiresBelt = GetPieceHeadingRules(layout, adjPiece, u.Segment.PieceHeading.Value, pieceRuleCache).RequiresBelt;
                        for (int dy = 1; dy <= hiSight; dy++)
                        {
                            var dropCell = new GridCoord3D(airCell.X, airCell.Y - dy, airCell.Z);
                            if (!IsCellNavigable(layout, dropCell, navGrid)) break;
                            verticalFirstCompatGuards ??= [];
                            verticalFirstCompatGuards.Add((dropCell, adjRequiresBelt));
                            if (cellOccupancy.TryGetValue(dropCell, out var du) && du.Values.Any(x => x.Segment.PieceId is not null))
                                break;
                        }
                    }
                }
            }
        }

        bool hasBlockTransferRules = layout.Physics.FactoryRules is { Count: > 0 } fr &&
            fr.Any(r => r.Effect == FactoryRuleEffect.BlockTransfer);
        var preparedByDir = activePieces.Any(p => p.Connections is not null)
            ? BuildPreparedConfiguredPieces(layout, activePieces, pieceRuleCache)
            : null;
        var nonConfigPieces = preparedByDir is not null
            ? activePieces.Where(p => p.Connections is null).ToList()
            : activePieces;
        var priorityCache = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), int>();

bool hasNearbySiblingRr = false;
        if (requireSplit && cellOccupancy.Count > 0)
        {
            foreach (var occ in cellOccupancy.Values)
            {
                foreach (var u in occ.Values)
                {
                    if (string.Equals(u.NetId, net.NetId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(u.ItemId, net.ItemId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (u.Segment.PieceId is not null && u.Segment.PieceOrigin is { } po &&
                        po.ManhattanDistanceTo(startCell) <= 16 &&
                        pieceLookup.TryGetValue(u.Segment.PieceId, out var ep) &&
                        ep.Connections is { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 })
                    {
                        hasNearbySiblingRr = true;
                        break;
                    }
                }
                if (hasNearbySiblingRr) break;
            }
        }

        int minBeltWidth = 1;
        {
            int bestW = int.MaxValue;
            foreach (var p in activePieces)
            {
                if (p.IsTeleporter || p.IsJunctionOnly || p.SegmentKind != TransportSegmentKind.BeltOrPipe || p.Connections is null)
                    continue;
                if (p.Connections.IsRoundRobinDistribution)
                    continue;
                // Em coordenadas locais (heading East = +X), a largura transversal da esteira é o span em Z.
                int w = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
                if (w < bestW) bestW = w;
            }
            if (bestW < int.MaxValue) minBeltWidth = System.Math.Max(1, bestW);
        }

        int maxPieceDropReceiveBonus = activePieces.Select(p => p.MaxDropReceiveBonus).DefaultIfEmpty(0).Max();
        bool anyPieceHighHorizInput = activePieces.Any(p => p.MaxInputHorizontalSight >= 2);
        var openSet = new PriorityQueue<SearchState, double>();
        var gScore = new Dictionary<SearchState, double>();
        var cameFrom = new Dictionary<SearchState, TransitionStep>();
        var closed = new HashSet<SearchState>();

        var startState = new SearchState(net.SourcePort.WorldCell, initialDir, UnitsPerVolume: net.SourceUnitsPerVolume,
            MaxDropSightHeight: sourceSight, RequiresBelt: sourceRequiresBelt, DropRules: sourceDropRules);
        gScore[startState] = 0;
        openSet.Enqueue(startState, ComputeMinHeuristic(startCell, goalCells, hHoriz, hUp, hDown, teleCapH));

        int expansions = 0; var swNet = System.Diagnostics.Stopwatch.StartNew();
        GoalTarget[] airborneGoals = (canUseFreefall && opt.EnableBallisticArcs)
            ? validGoals.Where(g => g.Port.Definition.CapturesAirborne).ToArray()
            : Array.Empty<GoalTarget>();

        // A busca geral é mais cara. Limite a segunda tentativa para que um bloqueio plano não monopolize o candidato.
        int expansionLimit = complexFallback && !opt.AllowIntermediateRoutingLayers
            ? System.Math.Min(opt.MaxNodeExpansionsPerNet, 3500) : opt.MaxNodeExpansionsPerNet;
        while (openSet.Count > 0 && expansions < expansionLimit)
        {
            if ((expansions & 511) == 0) OptimizationRunContext.EnforceResourceGuard(allowGc: false);
            var current = openSet.Dequeue();
            if (!closed.Add(current)) continue;

            bool onlyHighSightAir = current.IsHorizontalAirGap && current.MaxHorizontalSight < 2;
            if (!onlyHighSightAir && current.SplitterDepth >= requireDepth && current.UnitsPerVolume >= minArrivalUnits && goalsByCell.Contains(current.Cell))
            {
                double arrivedVolRate = net.VolumeRate(current.UnitsPerVolume);
                foreach (var g in goalsByCell[current.Cell])
                {
                    if (current.RequiresBelt && !g.Port.Definition.IsBeltInput) continue;
                    if (!current.CanExitTowards(g.ExitDir) || arrivedVolRate > g.Port.Definition.MaxRatePerSecond + 1e-9) continue;
                    if (g.ExitDir == Direction3D.Down)
                    {
                        var (id, tags) = FactoryRuleEvaluator.ElementAt(layout, g.Port.WorldCell);
                        bool falling = cameFrom.TryGetValue(current, out var previous) &&
                            previous is { SegmentKind: TransportSegmentKind.FreefallDrop, PieceId: null };
                        if (!current.AllowsDrop(g.Cell.Y - g.Port.WorldCell.Y - (falling ? 0 : 1), id, tags)) continue;
                    }
                    if (swNet.ElapsedMilliseconds >= 2000)
                        OptimizationRunContext.Log($"SLOW_NET {net.NetId}({net.ItemId}) ok=True exp={expansions} closed={closed.Count} goals={goalCells.Length} pf={presentFactor:0.#} ({swNet.ElapsedMilliseconds}ms)");
                    return ReconstructRoute(net with { TargetPort = g.Port }, current, cameFrom, gScore[current]);
                }
            }

            if (!onlyHighSightAir && current != startState && canUseFreefall && opt.AllowBackboardFreefall && !current.IncomingDir.IsVertical() &&
                !current.MustTurn && current.SplitterDepth >= requireDepth && current.UnitsPerVolume >= minArrivalUnits)
            {
                var cover = current.Cell.Step(current.IncomingDir);
                foreach (var g in goalsByCell[cover.Step(Direction3D.Up)])
                {
                    if (g.ExitDir != Direction3D.Down || g.Port.WorldCell.Y >= cover.Y ||
                        (current.RequiresBelt && !g.Port.Definition.IsBeltInput) ||
                        net.VolumeRate(current.UnitsPerVolume) > g.Port.Definition.MaxRatePerSecond + 1e-9) continue;
                    var (id, tags) = FactoryRuleEvaluator.ElementAt(layout, g.Port.WorldCell);
                    if (current.AllowsDrop(cover.Y - g.Port.WorldCell.Y, id, tags))
                        return ReconstructRoute(net with { TargetPort = g.Port }, current, cameFrom, gScore[current]);
                }
            }

            expansions++;
            double currentG = gScore[current];

            foreach (var passage in onlyHighSightAir ? Array.Empty<TransportTopology.MachinePassage>() : passages[current.Cell])
            {
                if (mustPackBeforeArrival && layout.Placeables.GetValueOrDefault(passage.MachineId) is MachineInstance machine &&
                    machine.Definition.InputPaths.GetValueOrDefault(passage.Input.Definition.Id)?.TakeUnitsPerVolume > 0)
                    continue;
                if (current.RequiresBelt && !passage.Input.Definition.IsBeltInput) continue;
                if (!passage.SupportsRate(net.VolumeRate(current.UnitsPerVolume))) continue;
                var entryDirection = passage.Input.WorldFace.Opposite();
                if (!current.CanExitTowards(entryDirection) || (current == startState && !opt.AllowDirectCoupling)) continue;
                if (entryDirection == Direction3D.Down)
                {
                    var (id, tags) = FactoryRuleEvaluator.ElementAt(layout, passage.Input.WorldCell);
                    bool falling = cameFrom.TryGetValue(current, out var previous) &&
                        previous is { SegmentKind: TransportSegmentKind.FreefallDrop, PieceId: null };
                    if (!current.AllowsDrop(current.Cell.Y - passage.Input.WorldCell.Y - (falling ? 0 : 1), id, tags)) continue;
                }
                var siblingOutputs = passages[current.Cell]
                    .Where(other => other.MachineId == passage.MachineId && other.Input == passage.Input)
                    .Select(other => other.Output);
                if (passage.Prioritized && TransportTopology.FirstConnectedOutput(layout, siblingOutputs,
                    net, transportCatalog, cell => cellOccupancy.TryGetValue(cell, out var used)
                        ? used.Values.Select(entry => entry.Segment) : [], portLookup, pieceLookup) is { } connected
                    && connected != passage.Output)
                    continue;
                var dropRules = passageDropRules?.GetValueOrDefault(passage.Output);
                var next = new SearchState(passage.Output.WorldCell, passage.Output.WorldFace, UnitsPerVolume: current.UnitsPerVolume,
                    MaxDropSightHeight: dropRules is null ? passage.Output.Definition.MaxDropSightHeight : dropRules.SearchHeight,
                    SplitterDepth: current.SplitterDepth, RequiresBelt: FactoryRuleEvaluator.SourceRequiresBeltInput(layout, passage.Output),
                    DropRules: dropRules);
                if (goalsByCell.Contains(next.Cell) && (!opt.AllowDirectCoupling || !goalsByCell[next.Cell].Any(g => g.ExitDir == next.IncomingDir)))
                    continue;
                double cost = currentG + 1;
                if (closed.Contains(next) || (gScore.TryGetValue(next, out var best) && best <= cost)) continue;
                gScore[next] = cost;
                cameFrom[next] = new TransitionStep(current, [next.Cell], next.IncomingDir, TransportSegmentKind.MachineBypass,
                    passage.MachineId, 0, PieceOrigin: passage.Input.WorldCell, EntryCell: passage.Input.WorldCell, EntryDirection: entryDirection,
                    MachineEntryPortId: passage.Input.Definition.Id, MachineExitPortId: passage.Output.Definition.Id);
                openSet.Enqueue(next, cost + ComputeMinHeuristic(next.Cell, goalCells, hHoriz, hUp, hDown, teleCapH));
            }

            if (activePieces.Count > 0)
            {
                ExpandWithTransportPieces(
                    layout, net, opt, nonConfigPieces, portLookup, pieceLookup, machinePriorityGuards, allowedFlatLayers, higherPrioritySourcePorts,
                    sourceRequiresAdjacentInput, current, currentG, validGoals, goalsByCell, goalCells,
                    hHoriz, hUp, hDown, teleCapH, cellOccupancy, historyPenalty, presentFactor,
                    openSet, gScore, cameFrom, closed, forbiddenInstances, verticalFirstCompatGuards, hasBlockTransferRules, preparedByDir, navGrid, priorityCache,
                    requireDepth, fanoutTotalRate, hasNearbySiblingRr, splitPlan, assignedSplitterNodes, usedTreeSplitters, minBeltWidth,
                    allowCoveredDrop: !onlyHighSightAir && canUseFreefall && opt.AllowBackboardFreefall && !(current == startState && sourceRequiresAdjacentInput),
                    sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, channelHasFilter: channelHasFilter, pieceRuleCache: pieceRuleCache,
                    minGoalY: minGoalY, maxGoalY: maxGoalY, hasGoalYBounds: hasGoalYBounds, canUseFreefall: canUseFreefall, requirePacked: requirePacked,
                    collectorCorridors: collectorCorridors, anyPieceHighHorizInput: anyPieceHighHorizInput, maxPieceDropReceiveBonus: maxPieceDropReceiveBonus,
                    isAtSourcePort: current == startState);
            }

            if (!onlyHighSightAir && canUseFreefall && (opt.EnableBallisticArcs || (opt.AllowBackboardFreefall && !hasRegisteredDropPiece))
                && current.Cell.Y > layout.Space.OverallBounds.Min.Y
                && !(current == startState && sourceRequiresAdjacentInput))
            {
                ExpandBallisticAndGravityDrops(
                    layout, net, opt, current, currentG, validGoals, goalsByCell, goalCells,
                    hHoriz, hUp, hDown, teleCapH, cellOccupancy, historyPenalty, presentFactor,
                    openSet, gScore, cameFrom, closed,
                    isAtSourcePort: current == startState,
                    allowGenericVerticalDrop: opt.AllowBackboardFreefall && !hasRegisteredDropPiece,
                    preparedByDir?[DirIndex(Direction3D.Down)],
                    airborneGoals: airborneGoals, navGrid: navGrid, splitPlans: splitPlans, channelHasFilter: channelHasFilter,
                    maxPieceDropReceiveBonus: maxPieceDropReceiveBonus);
            }

            if (!onlyHighSightAir && !current.IsHorizontalAirGap && !current.RequiresBelt && teleporterPieces.Count > 0)
            {
                ExpandTeleporters(
                    layout, net, opt, teleporterPieces, current, currentG, validGoals,
                    cellOccupancy, historyPenalty, presentFactor,
                    openSet, gScore, cameFrom, closed,
                    navGrid: navGrid, splitPlans: splitPlans, channelHasFilter: channelHasFilter);
            }
        }

        diag[net.NetId] = expansions >= expansionLimit
            ? $"A*_NODE_LIMIT(exp={expansions}, src={startCell}->{goalCells[0]})"
            : $"A*_NO_PATH(exp={expansions}, closed={closed.Count}, src={startCell}->{goalCells[0]})";
        if (swNet.ElapsedMilliseconds >= 2000)
            OptimizationRunContext.Log($"SLOW_NET {net.NetId}({net.ItemId}) ok=False exp={expansions} closed={closed.Count} goals={goalCells.Length} pf={presentFactor:0.#} ({swNet.ElapsedMilliseconds}ms)");
        return null;
        }
    }

    private static void ValidateConfiguredTransfers(FactoryLayout layout, IReadOnlyList<RouteNetRequest> nets, RoutingOptions options,
        IReadOnlyList<TransportRoute> routes, HashSet<string> failedIds,
        Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> portLookup,
        Dictionary<string, TransportPieceDef> pieceLookup,
        Dictionary<string, string> diag,
        HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? offendingInstances = null)
    {
        var catalog = options.TransportPieces ?? Array.Empty<TransportPieceDef>();
        var machinePriorities = TransportTopology.MachinePassages(layout).Where(passage => passage.Prioritized).ToLookup(passage => passage.MachineId);
        if (!catalog.Any(piece => piece.Connections is not null) && layout.Physics.FactoryRules is not { Count: > 0 } &&
            machinePriorities.Count == 0 && !nets.Any(net => net.SourcePortOptions is { Count: > 0 })) return;

        var cells = routes.SelectMany(route => route.Cells.Select(cell => (Route: route, Cell: cell))).ToArray();
        var occupied = cells.ToLookup(pair => pair.Cell.Cell, pair => pair.Cell);
        var netById = nets.ToDictionary(net => net.NetId, StringComparer.OrdinalIgnoreCase);
        foreach (var route in routes)
        {
            if (TransportTopology.IsSourceBlocked(layout, route.SourcePort, cell => occupied[cell], pieces: pieceLookup))
            {
                failedIds.Add(route.NetId);
                diag[route.NetId] = $"VAL_SOURCE_BLOCKED({route.SourcePort.WorldCell})";
            }
            if (route.IsWirelessLink) continue;
            var net = netById[route.NetId];
            if (net.SourcePortOptions is { Count: > 0 } sourcePorts &&
                TransportTopology.FirstConnectedOutput(layout, sourcePorts, net, catalog, cell => occupied[cell], portLookup, pieceLookup) is { } source &&
                source != route.SourcePort)
            {
                failedIds.Add(route.NetId);
                diag[route.NetId] = $"VAL_SOURCE_PRIORITY(used={route.SourcePort.Definition.Id}@{route.SourcePort.WorldCell}, expected={source.Definition.Id}@{source.WorldCell})";
            }

            foreach (var segment in route.Cells.Where(cell => cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId is not null))
                if (TransportTopology.UsesLowerPriorityPassage(layout, machinePriorities[segment.PieceId!], segment, net, catalog, cell => occupied[cell]))
                {
                    failedIds.Add(route.NetId);
                    diag[route.NetId] = $"VAL_BYPASS_PRIORITY({segment.PieceId})";
                }
        }

        var instances = cells.Where(pair => pair.Cell.PieceId is not null && pair.Cell.PieceOrigin.HasValue && pair.Cell.PieceHeading.HasValue)
            .GroupBy(pair => (Id: pair.Cell.PieceId!, Origin: pair.Cell.PieceOrigin!.Value, Heading: pair.Cell.PieceHeading!.Value));

        foreach (var instance in instances)
        {
            var (id, origin, heading) = instance.Key;
            var uses = instance.DistinctBy(pair => pair.Route.NetId).ToArray();
            bool blocked = TransportTopology.IsTransferBlocked(layout, id, origin, heading, cell => occupied[cell], pieces: pieceLookup);
            if (blocked)
            {
                offendingInstances?.Add((id, origin, heading));
                foreach (var use in uses)
                {
                    failedIds.Add(use.Route.NetId);
                    diag[use.Route.NetId] = $"VAL_TRANSFER_BLOCKED({id}@{origin}h={heading})";
                }
                continue;
            }

            var piece = pieceLookup.GetValueOrDefault(id);
            if (piece?.Connections is not { } settings) continue;

            if (settings.InputInterferenceRules is { Count: > 0 })
            {
                bool anyInputBlocked = false;
                foreach (var use in uses)
                {
                    if (use.Cell.PieceEntryCell is { } ec && use.Cell.PieceEntryDirection is { } ed &&
                        piece.TryFindDeclaredInputIndex(origin, heading, ec, ed.Opposite(), out int inIdx, out _) &&
                        TransportInputRules.IsInputBlockedByInterference(layout, piece, origin, heading, inIdx, cell => occupied[cell]))
                    {
                        anyInputBlocked = true;
                        failedIds.Add(use.Route.NetId);
                        diag[use.Route.NetId] = $"VAL_INPUT_BLOCKED({id}@{origin}h={heading}, in={inIdx})";
                    }
                }
                if (anyInputBlocked)
                {
                    offendingInstances?.Add((id, origin, heading));
                    continue;
                }
            }

            foreach (var itemGroup in uses.GroupBy(use => use.Route.ItemId))
            {
                var net = netById[itemGroup.First().Route.NetId];
                var connectedTargets = TransportTopology.ConnectedOutputTargets(layout, piece, origin, heading, net, catalog, cell => occupied[cell], portLookup, pieceLookup).ToArray();
                var connections = connectedTargets.Select(t => t.OutputIndex).ToArray();
                var usedRates = itemGroup.GroupBy(use => use.Cell.OutputIndex.GetValueOrDefault(-1))
                    .ToDictionary(output => output.Key, output => output.Sum(use => use.Route.VolumeRate(use.Cell)));
                bool valid = connections.Length > 0 && usedRates.Keys.All(connections.Contains);
                string? failTag = null;
                if (!valid)
                    failTag = $"VAL_NO_CONNECTED_OUT({id}@{origin}h={heading}, used=[{string.Join(",", usedRates.Keys)}], conn=[{string.Join(",", connections)}])";
                else if (settings.Distribution == OutputDistribution.FirstCompatible &&
                    connectedTargets.Any(target => usedRates.ContainsKey(target.OutputIndex) &&
                        target.TargetKey != connectedTargets[0].TargetKey))
                {
                    valid = false;
                    failTag = $"VAL_FIRST_COMPAT({id}@{origin}h={heading}, used=[{string.Join(",", usedRates.Keys)}], expected={connections[0]}, conn=[{string.Join(",", connections)}])";
                }
                else if (settings.Distribution == OutputDistribution.RoundRobin)
                {
                    var expectedShares = TransportTopology.ComputeExpectedOutputShares(settings, connectedTargets);
                    if (expectedShares.Count > 1)
                    {
                        double totalRate = usedRates.Values.Sum();
                        bool balanced = expectedShares.All(pair =>
                        {
                            double expectedGroup = totalRate * pair.Value;
                            double actualGroup = connectedTargets
                                .Where(t => string.Equals(t.TargetKey, pair.Key, StringComparison.OrdinalIgnoreCase))
                                .Sum(t => usedRates.GetValueOrDefault(t.OutputIndex));
                            return System.Math.Abs(actualGroup - expectedGroup) <= 1e-6;
                        });
                        if (!balanced)
                        {
                            valid = false;
                            failTag = $"VAL_ROUND_ROBIN({id}@{origin}h={heading})";
                        }
                    }
                }
                else if (settings.Distribution == OutputDistribution.RoundRobinByFace)
                {
                    var faceWinners = TransportTopology.SelectFaceWinners(settings, connectedTargets);
                    var winnerByFace = faceWinners.ToDictionary(w => w.LocalFace, w => w.TargetKey);
                    foreach (var usedOut in usedRates.Keys)
                    {
                        var face = settings.Outputs[usedOut].Face;
                        var usedTarget = connectedTargets.FirstOrDefault(t => t.OutputIndex == usedOut).TargetKey;
                        if (winnerByFace.TryGetValue(face, out var expectedTarget) &&
                            !string.Equals(usedTarget, expectedTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            valid = false;
                            failTag = $"VAL_FIRST_COMPAT_IN_FACE({id}@{origin}h={heading}, face={face}, used={usedOut})";
                            break;
                        }
                    }

                    if (valid)
                    {
                        var expectedShares = TransportTopology.ComputeExpectedOutputShares(settings, connectedTargets);
                        if (expectedShares.Count > 1)
                        {
                            double totalRate = usedRates.Values.Sum();
                            bool balanced = expectedShares.All(pair =>
                            {
                                double expectedGroup = totalRate * pair.Value;
                                double actualGroup = connectedTargets
                                    .Where(t => string.Equals(t.TargetKey, pair.Key, StringComparison.OrdinalIgnoreCase))
                                    .Sum(t => usedRates.GetValueOrDefault(t.OutputIndex));
                                return System.Math.Abs(actualGroup - expectedGroup) <= 1e-6;
                            });
                            if (!balanced)
                            {
                                valid = false;
                                failTag = $"VAL_ROUND_ROBIN_BY_FACE({id}@{origin}h={heading})";
                            }
                        }
                    }
                }
                if (!valid)
                {
                    offendingInstances?.Add((id, origin, heading));
                    foreach (var use in itemGroup)
                    {
                        failedIds.Add(use.Route.NetId);
                        diag[use.Route.NetId] = failTag!;
                    }
                }
            }
        }
    }

    private static void ExpandWithTransportPieces(
        FactoryLayout layout,
        RouteNetRequest net,
        RoutingOptions opt,
        List<TransportPieceDef> pieces,
        Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> portLookup,
        Dictionary<string, TransportPieceDef> pieceLookup,
        Dictionary<GridCoord3D, List<(WorldPort TopOut, WorldPort[] SecondaryOuts, WorldPort[] AllPorts)>> machinePriorityGuards,
        HashSet<int>? allowedFlatLayers,
        List<WorldPort> higherPrioritySourcePorts,
        bool sourceRequiresAdjacentInput,
        SearchState current,
        double currentG,
        List<GoalTarget> validGoals,
        ILookup<GridCoord3D, GoalTarget> goalsByCell,
        GridCoord3D[] goalCells,
        double hHoriz,
        double hUp,
        double hDown,
        double teleCapH,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty,
        double presentFactor,
        PriorityQueue<SearchState, double> openSet,
        Dictionary<SearchState, double> gScore,
        Dictionary<SearchState, TransitionStep> cameFrom,
        HashSet<SearchState> closed, HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? forbiddenInstances = null, HashSet<(GridCoord3D Cell, bool RequiresBelt)>? verticalFirstCompatGuards = null, bool hasBlockTransferRules = true, List<PreparedInputEntry>?[]? preparedByDir = null, NavGrid? navGrid = null, Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), int>? priorityCache = null, int requireSplitterDepth = 0, double fanoutTotalRate = 0.0, bool hasNearbySiblingRr = false, RoundRobinFanoutGuide.NetSplitPlan? splitPlan = null, Dictionary<string, AssignedSplitterNode>? assignedSplitterNodes = null, HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? usedTreeSplitters = null, int minBeltWidth = 1, bool allowCoveredDrop = false,
        Dictionary<GridCoord3D, List<(string NetId, string ItemId, string ChannelId)>>? sourceNeighborMap = null,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans = null,
        bool channelHasFilter = false,
        Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>? pieceRuleCache = null,
        int minGoalY = 0,
        int maxGoalY = 0,
        bool hasGoalYBounds = false,
        bool canUseFreefall = false,
        bool requirePacked = false,
        Dictionary<string, (int CorridorId, double CorridorRate)>? collectorCorridors = null,
        bool anyPieceHighHorizInput = false,
        int maxPieceDropReceiveBonus = 0,
        bool isAtSourcePort = false)
    {
        var allowedDirections = layout.Ruleset.GetAllowedTransportDirections();
        bool atSourcePort = isAtSourcePort || current.Cell == net.SourcePort.WorldCell;
        for (int pIdx = 0; pIdx < pieces.Count && !current.IsHorizontalAirGap; pIdx++)
        {
            var piece = pieces[pIdx];
            if (current.RequiresBelt) continue; // Sem faces explícitas a peça não possui entradas de esteira.
            if (atSourcePort && sourceRequiresAdjacentInput && piece.SegmentKind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)
                continue;
            if (piece.Connections is not null) continue;

            if (piece.IsPurelyVertical)
            {
                var moveDir = piece.ExitLocalOffset.Y > 0 ? Direction3D.Up : Direction3D.Down;
                if (!allowedDirections.Contains(moveDir)) continue;
                if (!current.CanExitTowards(moveDir) && piece.SegmentKind != TransportSegmentKind.FreefallDrop)
                    continue;
                if (moveDir == current.IncomingDir.Opposite()) continue;

                    var swept = piece.ProjectSweptCells(current.Cell, Direction3D.North);
                TryEnqueuePieceTransition(
                    layout, net, opt, piece, pieceLookup, machinePriorityGuards, higherPrioritySourcePorts,
                    current, currentG, moveDir, swept, goalsByCell, goalCells,
                    hHoriz, hUp, hDown, teleCapH,
                    cellOccupancy, historyPenalty, presentFactor, openSet, gScore, cameFrom, closed,
                    navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, channelHasFilter: channelHasFilter, pieceRuleCache: pieceRuleCache,
                    minGoalY: minGoalY, maxGoalY: maxGoalY, hasGoalYBounds: hasGoalYBounds, canUseFreefall: canUseFreefall, requirePacked: requirePacked,
                    collectorCorridors: collectorCorridors);
            }
            else
            {
                for (int h = 0; h < HorizontalHeadings.Length; h++)
                {
                    var heading = HorizontalHeadings[h];
                    if (piece.AllowedHeadings.Count > 0 && !piece.AllowedHeadings.Contains(heading)) continue;
                    if (!allowedDirections.Contains(heading)) continue;
                    if (!current.CanExitTowards(heading)) continue;

                    var swept = piece.ProjectSweptCells(current.Cell, heading);
                    TryEnqueuePieceTransition(
                        layout, net, opt, piece, pieceLookup, machinePriorityGuards, higherPrioritySourcePorts,
                        current, currentG, heading, swept, goalsByCell, goalCells,
                        hHoriz, hUp, hDown, teleCapH,
                        cellOccupancy, historyPenalty, presentFactor, openSet, gScore, cameFrom, closed,
                        navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, channelHasFilter: channelHasFilter, pieceRuleCache: pieceRuleCache,
                        minGoalY: minGoalY, maxGoalY: maxGoalY, hasGoalYBounds: hasGoalYBounds, canUseFreefall: canUseFreefall, requirePacked: requirePacked,
                    collectorCorridors: collectorCorridors);
                }
            }
        }

        if (preparedByDir is not null)
        {
            var catalog = opt.TransportPieces ?? Array.Empty<TransportPieceDef>();
            for (int dIdx = 0; dIdx < 6; dIdx++)
            {
                var entries = preparedByDir[dIdx];
                if (entries is null) continue;
                var direction = AllDirections[dIdx];
                bool coveredDrop = direction == Direction3D.Down && !current.CanExitTowards(direction) && !current.IncomingDir.IsVertical() &&
                    !current.MustTurn && allowCoveredDrop && current.MaxDropSightHeight != 0;
                if (!current.CanExitTowards(direction) && !coveredDrop) continue;

                var entry = current.Cell.Step(coveredDrop ? current.IncomingDir : direction);
                if (direction != Direction3D.Down && direction != Direction3D.Up && allowedFlatLayers is not null && !allowedFlatLayers.Contains(entry.Y) &&
                    (navGrid is not null ? navGrid.IsNavigable(entry.Step(Direction3D.Down)) : IsCellNavigable(layout, entry.Step(Direction3D.Down))))
                    continue;

                // Passo de 1 bloco vazio horizontal (exclusivo de peças com MaxHorizontalSight >= 2).
                if (opt.AllowHorizontalAirGaps && !current.IsHorizontalAirGap && !direction.IsVertical() &&
                    !(atSourcePort && sourceRequiresAdjacentInput) &&
                    !goalsByCell.Contains(current.Cell) &&
                    (current.MaxHorizontalSight >= 2 || anyPieceHighHorizInput) &&
                    (navGrid is not null ? navGrid.IsNavigable(entry) : IsCellNavigable(layout, entry)) &&
                    !(cellOccupancy.TryGetValue(entry, out var midUsers) && midUsers.Values.Any(u => u.Segment.PieceId is not null)))
                {
                    var farEntry = entry.Step(direction);
                    if (navGrid is not null ? navGrid.IsNavigable(farEntry) : IsCellNavigable(layout, farEntry))
                    {
                        bool canJump = current.MaxHorizontalSight >= 2 ||
                            entries.Any(e => e.InputHorizontalSight >= 2 && (!current.RequiresBelt || e.BeltInput));
                        if (canJump)
                        {
                            var airState = new SearchState(
                                entry, direction, CanTurn: false, MustTurn: false, HorizontalTurnsOnly: false,
                                UnitsPerVolume: current.UnitsPerVolume,
                                MaxDropSightHeight: current.MaxDropSightHeight,
                                SplitterDepth: current.SplitterDepth,
                                RequiresBelt: current.RequiresBelt,
                                DropRules: current.DropRules,
                                Fallen: current.Fallen,
                                MaxHorizontalSight: current.MaxHorizontalSight,
                                IsHorizontalAirGap: true);
                            double airCost = currentG + opt.FreefallStepCost + 0.35;
                            if (!closed.Contains(airState) && (!gScore.TryGetValue(airState, out var knownAirG) || airCost < knownAirG - 1e-11))
                            {
                                gScore[airState] = airCost;
                                cameFrom[airState] = new TransitionStep(current, [entry], direction, TransportSegmentKind.FreefallDrop, null, 0);
                                openSet.Enqueue(airState, airCost + ComputeMinHeuristic(entry, goalCells, hHoriz, hUp, hDown, teleCapH));
                            }
                        }
                    }
                }

                if (!(navGrid is not null ? navGrid.IsNavigable(entry) : IsCellNavigable(layout, entry)))
                    continue;

                int horizontalDist = current.IsHorizontalAirGap && !direction.IsVertical() ? 2 : 1;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var pe = entries[ei];
                    if (current.RequiresBelt && !pe.BeltInput) continue;
                    if (atSourcePort && sourceRequiresAdjacentInput && pe.IsAirSegment) continue;
                    if (direction != Direction3D.Down)
                    {
                        int effHoriz = System.Math.Max(current.MaxHorizontalSight, pe.InputHorizontalSight);
                        if (horizontalDist + pe.ContactDepth > effHoriz) continue;
                    }
                    else if (current.IsHorizontalAirGap && current.MaxHorizontalSight < 2)
                    {
                        continue;
                    }

                    var origin = entry - pe.ContactRel;
                    var inputCell = origin + pe.InputRel;
                    if (coveredDrop && (pe.IsAirSegment || inputCell == entry)) continue;
                    if (direction == Direction3D.Down)
                    {
                        bool falling = cameFrom.TryGetValue(current, out var prior) &&
                            prior is { SegmentKind: TransportSegmentKind.FreefallDrop, PieceId: null, MoveDirection: Direction3D.Down };
                        if (!current.AllowsDrop(entry.Y - inputCell.Y + (falling ? 1 : 0), pe.Piece.Id, pe.Piece.Tags, pe.DropReceiveBonus)) continue;
                    }
                    if (forbiddenInstances is not null && forbiddenInstances.Contains((pe.Piece.Id, origin, pe.Heading)))
                        continue;

                    bool allNav = true;
                    var sRel = pe.SweptRel;
                    for (int si = 0; si < sRel.Length; si++)
                    {
                        var sc = origin + sRel[si];
                        if (!(navGrid is not null ? navGrid.IsNavigable(sc) : IsCellNavigable(layout, sc)))
                        {
                            allNav = false;
                            break;
                        }
                    }
                    if (!allNav) continue;

                    if (hasBlockTransferRules && TransportTopology.IsTransferBlocked(layout, pe.Piece.Id, origin, pe.Heading, TransportAt, evaluatingCandidate: true, pieces: pieceLookup))
                        continue;

                    if (pe.Piece.Connections?.InputInterferenceRules is { Count: > 0 } && pe.InputIndex >= 0 &&
                        TransportInputRules.IsInputBlockedByInterference(layout, pe.Piece, origin, pe.Heading, pe.InputIndex, TransportAt))
                        continue;

                    int priority = -1;
                    HashSet<int>? blockedByFacePriority = null;
                    if (pe.IsFirstCompat)
                    {
                        var pKey = (pe.Piece.Id, origin, pe.Heading);
                        if (priorityCache is null || !priorityCache.TryGetValue(pKey, out priority))
                        {
                            bool mayConnect = false;
                            bool canDropSight = layout.Ruleset.SupportsFreefall;
                            int minY = layout.Space.OverallBounds.Min.Y;
                            var pOuts = pe.Outputs;
                            for (int pOi = 0; pOi < pOuts.Length && !mayConnect; pOi++)
                            {
                                var pOut = pOuts[pOi];
                                var nb = (origin + pOut.OutputRel).Step(pOut.OutputDir);
                                var opp = pOut.OutputDir.Opposite();
                                if ((net.TargetPort.WorldCell == nb && net.TargetPort.WorldFace == opp) ||
                                    portLookup.ContainsKey((nb, opp)) ||
                                    cellOccupancy.ContainsKey(nb))
                                {
                                    mayConnect = true;
                                    break;
                                }
                                int sight = pOut.MaxDropSightHeight ?? (pOut.RequiresBelt ? nb.Y - minY : 0);
                                if (sight > 0 && canDropSight && pOut.OutputDir != Direction3D.Up &&
                                    nb.Y > minY && (navGrid is not null ? navGrid.IsNavigable(nb) : IsCellNavigable(layout, nb)))
                                {
                                    int limit = System.Math.Min(sight + maxPieceDropReceiveBonus, nb.Y - minY);
                                    for (int dy = 1; dy <= limit; dy++)
                                    {
                                        var dc = new GridCoord3D(nb.X, nb.Y - dy, nb.Z);
                                        if ((net.TargetPort.WorldCell == dc && net.TargetPort.WorldFace == Direction3D.Up) ||
                                            portLookup.ContainsKey((dc, Direction3D.Up)) ||
                                            cellOccupancy.ContainsKey(dc))
                                        {
                                            mayConnect = true;
                                            break;
                                        }
                                        if (!(navGrid is not null ? navGrid.IsNavigable(dc) : IsCellNavigable(layout, dc)))
                                            break;
                                    }
                                }
                                if (!mayConnect && !pOut.OutputDir.IsVertical() &&
                                    (navGrid is not null ? navGrid.IsNavigable(nb) : IsCellNavigable(layout, nb)) &&
                                    !(cellOccupancy.TryGetValue(nb, out var nbUsers) && nbUsers.Values.Any(u => u.Segment.PieceId is not null)))
                                {
                                    var far = nb.Step(pOut.OutputDir);
                                    if (pOut.MaxHorizontalSight >= 2 &&
                                        (portLookup.ContainsKey((far, opp)) || cellOccupancy.ContainsKey(far)))
                                    {
                                        mayConnect = true;
                                        break;
                                    }
                                    if (anyPieceHighHorizInput && cellOccupancy.ContainsKey(far))
                                    {
                                        mayConnect = true;
                                        break;
                                    }
                                }
                            }

                            priority = mayConnect
                                ? TransportTopology.ConnectedOutputs(layout, pe.Piece, origin, pe.Heading, net, catalog, TransportAt, portLookup, pieceLookup).FirstOrDefault(-1)
                                : -1;
                            if (priorityCache is not null) priorityCache[pKey] = priority;
                        }
                    }
                    else if (pe.IsRoundRobinByFace)
                    {
                        var connectedTargets = TransportTopology.ConnectedOutputTargets(layout, pe.Piece, origin, pe.Heading, net, catalog, TransportAt, portLookup, pieceLookup).ToArray();
                        if (connectedTargets.Length > 0)
                        {
                            var winnerByFace = TransportTopology.SelectFaceWinners(pe.Piece.Connections!, connectedTargets)
                                .ToDictionary(w => w.LocalFace, w => w.OutputIndex);
                            for (int oi2 = 0; oi2 < pe.Outputs.Length; oi2++)
                            {
                                int outIdx = pe.Outputs[oi2].OutputIndex;
                                var localFace = pe.Piece.Connections!.Outputs[outIdx].Face;
                                if (winnerByFace.TryGetValue(localFace, out int winnerIdx) && winnerIdx != outIdx)
                                    (blockedByFacePriority ??= []).Add(outIdx);
                            }
                        }
                    }

                    int unitsPerVolQuick = pe.StackSize > 1 ? pe.StackSize : current.UnitsPerVolume;
                    var outs = pe.Outputs;
                    for (int oi = 0; oi < outs.Length; oi++)
                    {
                        var po = outs[oi];
                        if (priority >= 0 && priority != po.OutputIndex) continue;
                        if (blockedByFacePriority is not null && blockedByFacePriority.Contains(po.OutputIndex)) continue;

                        if (pe.IsFirstCompat && oi > 0 && opt.ReservedFutureTransportCells is { Count: > 0 } reservedTransport)
                        {
                            // Evita escolher saída secundária quando uma saída prioritária alcança transporte reservado ou já comprometido.
                            bool higherHitsReserved = false;
                            for (int hi = 0; hi < oi; hi++)
                            {
                                var hiOut = outs[hi];
                                var nb = (origin + hiOut.OutputRel).Step(hiOut.OutputDir);
                                if (reservedTransport.Contains(nb))
                                {
                                    higherHitsReserved = true;
                                    break;
                                }
                                if (layout.Ruleset.SupportsFreefall && hiOut.OutputDir != Direction3D.Up &&
                                    IsCellNavigable(layout, nb, navGrid))
                                {
                                    int minY = layout.Space.OverallBounds.Min.Y;
                                    int sight = hiOut.MaxDropSightHeight ?? (hiOut.RequiresBelt ? nb.Y - minY : 0);
                                    for (int dy = 1; dy <= System.Math.Min(sight, nb.Y - minY); dy++)
                                    {
                                        var dc = new GridCoord3D(nb.X, nb.Y - dy, nb.Z);
                                        if (reservedTransport.Contains(dc))
                                        {
                                            higherHitsReserved = true;
                                            break;
                                        }
                                        if (!IsCellNavigable(layout, dc, navGrid))
                                            break;
                                    }
                                    if (higherHitsReserved) break;
                                }
                            }
                            if (higherHitsReserved) continue;
                        }

                        var outputCell = origin + po.OutputRel;
                        bool peIsRrSplit = pe.Piece.Connections is { HasUniformEqualSplit: true };
                        int quickNextDepth = requireSplitterDepth > 0 && peIsRrSplit && current.SplitterDepth < requireSplitterDepth
                            ? current.SplitterDepth + 1
                            : current.SplitterDepth;
                        var quickState = new SearchState(outputCell, po.OutputDir, false, false,
                            HorizontalTurnsOnly: pe.HorizTurnsOnly,
                            UnitsPerVolume: unitsPerVolQuick,
                            MaxDropSightHeight: po.MaxDropSightHeight,
                            SplitterDepth: quickNextDepth, RequiresBelt: po.RequiresBelt, DropRules: po.DropRules,
                            MaxHorizontalSight: po.MaxHorizontalSight);
                        if (closed.Contains(quickState)) continue;
                        if (gScore.TryGetValue(quickState, out var knownQuickG) && currentG + 0.099 >= knownQuickG) continue;

                        var sr = po.StepRel;
                        var stepCells = new List<GridCoord3D>(sr.Length);
                        for (int k = 0; k < sr.Length; k++)
                            stepCells.Add(origin + sr[k]);

                        TryEnqueuePieceTransition(layout, net, opt, pe.Piece, pieceLookup, machinePriorityGuards, higherPrioritySourcePorts,
                            current, currentG, po.OutputDir, stepCells, goalsByCell, goalCells,
                            hHoriz, hUp, hDown, teleCapH, cellOccupancy, historyPenalty, presentFactor,
                            openSet, gScore, cameFrom, closed, pe.Heading, origin, inputCell, direction, po.OutputIndex,
                            outputPriorityPenalty: po.Rank * 0.02, verticalFirstCompatGuards: verticalFirstCompatGuards, requireSplitterDepth: requireSplitterDepth, fanoutTotalRate: fanoutTotalRate, hasNearbySiblingRr: hasNearbySiblingRr, splitPlan: splitPlan, assignedSplitterNodes: assignedSplitterNodes, usedTreeSplitters: usedTreeSplitters, portLookup: portLookup, minBeltWidth: minBeltWidth, outputDropRules: po.DropRules,
                            outputRequiresBelt: po.RequiresBelt, navGrid: navGrid, sourceNeighborMap: sourceNeighborMap, splitPlans: splitPlans, channelHasFilter: channelHasFilter, pieceRuleCache: pieceRuleCache,
                            minGoalY: minGoalY, maxGoalY: maxGoalY, hasGoalYBounds: hasGoalYBounds, canUseFreefall: canUseFreefall, requirePacked: requirePacked,
                    collectorCorridors: collectorCorridors);
                    }
                }
            }
        }

        IEnumerable<TransportCell> TransportAt(GridCoord3D cell) => cellOccupancy.TryGetValue(cell, out var users)
            ? users.Values.Select(user => user.Segment) : Array.Empty<TransportCell>();
    }

    private static void TryEnqueuePieceTransition(
        FactoryLayout layout,
        RouteNetRequest net,
        RoutingOptions opt,
        TransportPieceDef piece,
        Dictionary<string, TransportPieceDef> pieceLookup,
        Dictionary<GridCoord3D, List<(WorldPort TopOut, WorldPort[] SecondaryOuts, WorldPort[] AllPorts)>> machinePriorityGuards,
        List<WorldPort> higherPrioritySourcePorts,
        SearchState current,
        double currentG,
        Direction3D moveDir,
        List<GridCoord3D> swept,
        ILookup<GridCoord3D, GoalTarget> goalsByCell,
        GridCoord3D[] goalCells,
        double hHoriz,
        double hUp,
        double hDown,
        double teleCapH,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty,
        double presentFactor,
        PriorityQueue<SearchState, double> openSet,
        Dictionary<SearchState, double> gScore,
        Dictionary<SearchState, TransitionStep> cameFrom,
        HashSet<SearchState> closed,
        Direction3D? heading = null,
        GridCoord3D? origin = null,
        GridCoord3D? entryCell = null,
        Direction3D? entryDirection = null,
        int? outputIndex = null,
        double outputPriorityPenalty = 0.0, HashSet<(GridCoord3D Cell, bool RequiresBelt)>? verticalFirstCompatGuards = null, int requireSplitterDepth = 0, double fanoutTotalRate = 0.0, bool hasNearbySiblingRr = false, RoundRobinFanoutGuide.NetSplitPlan? splitPlan = null, Dictionary<string, AssignedSplitterNode>? assignedSplitterNodes = null, HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? usedTreeSplitters = null, Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null, int minBeltWidth = 1, FactoryRuleEvaluator.DropSightRules? outputDropRules = null,
        bool? outputRequiresBelt = null,
        NavGrid? navGrid = null,
        Dictionary<GridCoord3D, List<(string NetId, string ItemId, string ChannelId)>>? sourceNeighborMap = null,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans = null,
        bool channelHasFilter = false,
        Dictionary<(string PieceId, Direction3D Heading), PieceHeadingRules>? pieceRuleCache = null,
        int minGoalY = 0,
        int maxGoalY = 0,
        bool hasGoalYBounds = false,
        bool canUseFreefall = false,
        bool requirePacked = false,
        Dictionary<string, (int CorridorId, double CorridorRate)>? collectorCorridors = null)
    {
        bool requireRoundRobinSplit = requireSplitterDepth > 0;
        bool atSource = current.Cell == net.SourcePort.WorldCell;
        if (atSource && !swept.Contains(net.SourcePort.ExternalNeighborCell)) return;

        var pieceOrigin = origin ?? current.Cell;
        var pieceHeading = heading ?? moveDir;
        var nextCell = outputIndex is { } index && piece.Connections is { } connections
            ? pieceOrigin + TransportPieceDef.OrientOffset(connections.Outputs[index].ExitCell, pieceHeading)
            : swept[^1];
        if (!layout.Space.OverallBounds.Contains(nextCell)) return;

        // 1. Evita auto-interseção com qualquer passo anterior da mesma rota e captura de saída prioritária
        var ancCursor = current;
        var firstSc = swept[0];
        int ancDepth = 0;
        bool hasPrevious = false;
        TransitionStep previous = default;
        while (cameFrom.TryGetValue(ancCursor, out var ancStep) && ancDepth++ < 512)
        {
            if (!hasPrevious)
            {
                hasPrevious = true;
                previous = ancStep;
            }
            var ancRef = ancStep.SweptCells[0];
            int bound = swept.Count + ancStep.SweptCells.Count;
            if (System.Math.Abs(ancRef.X - firstSc.X) <= bound &&
                System.Math.Abs(ancRef.Y - firstSc.Y) <= bound &&
                System.Math.Abs(ancRef.Z - firstSc.Z) <= bound)
            {
                for (int si = 0; si < swept.Count; si++)
                {
                    var sc = swept[si];
                    for (int ai = 0; ai < ancStep.SweptCells.Count; ai++)
                        if (ancStep.SweptCells[ai] == sc) return;
                }
            }
            ancCursor = ancStep.PrevState;
        }

        if (hasPrevious)
        {

            if (previous.OutputIndex is { } prevOutIdx &&
                previous.PieceId is { } prevPieceId &&
                previous.PieceOrigin is { } prevOrigin &&
                previous.PieceHeading is { } prevHeading &&
                pieceLookup.TryGetValue(prevPieceId, out var prevPiece) &&
                prevPiece.Connections is { Distribution: OutputDistribution.FirstCompatible } prevConn)
            {
                foreach (int hiIdx in GetPieceHeadingRules(layout, prevPiece, prevHeading, pieceRuleCache).OrderedOutputs)
                {
                    if (hiIdx == prevOutIdx) break;
                    var hiOut = prevConn.Outputs[hiIdx];
                    var hiCell = prevOrigin + TransportPieceDef.OrientOffset(hiOut.ExitCell, prevHeading);
                    var hiFace = TransportPieceDef.OrientFace(hiOut.Face, prevHeading);
                    var hiNeighbor = hiCell.Step(hiFace);
                    if (!swept.Contains(hiNeighbor)) continue;

                    bool wouldCapture = piece.Connections is not null
                        ? piece.AcceptsInputAt(pieceOrigin, pieceHeading, hiNeighbor, hiFace.Opposite(), current.RequiresBelt)
                        : !current.RequiresBelt && (entryCell ?? current.Cell.Step(moveDir)) == hiNeighbor && (entryDirection ?? moveDir) == hiFace;
                    if (wouldCapture) return;
                }
            }
            else if (requireRoundRobinSplit &&
                previous.OutputIndex is { } prevRrOutIdx &&
                previous.PieceId is { } prevRrId &&
                previous.PieceOrigin is { } prevRrOrigin &&
                previous.PieceHeading is { } prevRrHeading &&
                pieceLookup.TryGetValue(prevRrId, out var prevRrPiece) &&
                prevRrPiece.Connections is { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 } prevRrConn)
            {
                var prevFace = prevRrConn.Outputs[prevRrOutIdx].Face;
                bool isByFace = prevRrConn.Distribution == OutputDistribution.RoundRobinByFace;
                var prevOrdered = isByFace ? GetPieceHeadingRules(layout, prevRrPiece, prevRrHeading, pieceRuleCache).OrderedOutputs : [];
                for (int rrIdx = 0; rrIdx < prevRrConn.Outputs.Count; rrIdx++)
                {
                    if (rrIdx == prevRrOutIdx) continue;
                    if (isByFace && prevRrConn.Outputs[rrIdx].Face == prevFace &&
                        Array.IndexOf(prevOrdered, rrIdx) > Array.IndexOf(prevOrdered, prevRrOutIdx))
                        continue;
                    var rrOut = prevRrConn.Outputs[rrIdx];
                    var rrCell = prevRrOrigin + TransportPieceDef.OrientOffset(rrOut.ExitCell, prevRrHeading);
                    var rrFace = TransportPieceDef.OrientFace(rrOut.Face, prevRrHeading);
                    if (swept.Contains(rrCell.Step(rrFace))) return;
                }
            }
        }
        else if (atSource && higherPrioritySourcePorts.Count > 0)
        {
            foreach (var hiSrc in higherPrioritySourcePorts)
            {
                var hiNeighbor = hiSrc.ExternalNeighborCell;
                if (!swept.Contains(hiNeighbor)) continue;
                bool requiresBelt = FactoryRuleEvaluator.SourceRequiresBeltInput(layout, hiSrc);
                bool wouldCapture = piece.Connections is not null
                    ? piece.AcceptsInputAt(pieceOrigin, pieceHeading, hiNeighbor, hiSrc.WorldFace.Opposite(), requiresBelt)
                    : !requiresBelt && (entryCell ?? current.Cell.Step(moveDir)) == hiNeighbor && (entryDirection ?? moveDir) == hiSrc.WorldFace;
                if (wouldCapture) return;
            }
        }

        bool usesExplicitOutput = outputIndex.HasValue;
        int unitsPerVolume = piece.StackSize > 1 ? piece.StackSize : current.UnitsPerVolume;
        // Peça de retirada parcial (ex.: TakeUnitsPerVolume=1) não pode ser usada em linha sobre fluxo empilhado.
        if (current.UnitsPerVolume > 1 && piece.TakeUnitsPerVolume > 0 && piece.TakeUnitsPerVolume < current.UnitsPerVolume)
            return;
        double volumeRate = net.VolumeRate(unitsPerVolume);
        if (volumeRate > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9 ||
            !piece.SupportsRates(unitsPerVolume == 1 ? volumeRate : 0, unitsPerVolume > 1 ? volumeRate : 0))
            return;

        bool canTurn = !usesExplicitOutput && (piece.AllowsTurns || piece.IsJunctionOnly || piece.SegmentKind is TransportSegmentKind.Turn or TransportSegmentKind.FreefallDrop);
        int? outputDropSight = outputDropRules is not null ? outputDropRules.SearchHeight :
            outputIndex.HasValue && piece.Connections is not null
            ? piece.Connections.Outputs[outputIndex.Value].MaxDropSightHeight
            : null;
        bool isRoundRobinSplitter = piece.Connections is { HasUniformEqualSplit: true };
        if (requireRoundRobinSplit && isRoundRobinSplitter)
        {
            // Já atingiu todos os níveis necessários da árvore: evita inserir contêineres redundantes
            // (exceto se ainda precisar empilhar por limite de taxa).
            if (current.SplitterDepth >= requireSplitterDepth && !(current.UnitsPerVolume == 1 && piece.StackSize > 1))
                return;

            double levelRate = splitPlan is not null && current.SplitterDepth < splitPlan.RequiredDepth
                ? splitPlan.BranchTotalRateAt(current.SplitterDepth)
                : fanoutTotalRate;
            if (levelRate > 1e-9)
            {
                double grpRate = unitsPerVolume > 1 ? levelRate / unitsPerVolume : levelRate;
                if (!piece.SupportsRates(unitsPerVolume == 1 ? grpRate : 0, unitsPerVolume > 1 ? grpRate : 0))
                    return;
            }
        }
        int nextSplitterDepth = requireRoundRobinSplit && isRoundRobinSplitter && current.SplitterDepth < requireSplitterDepth
            ? current.SplitterDepth + 1
            : current.SplitterDepth;
        int? outputHorizontalSight = outputIndex.HasValue && piece.Connections is not null
            ? piece.Connections.Outputs[outputIndex.Value].MaxHorizontalSight ?? 1
            : 1;
        var nextState = new SearchState(nextCell, moveDir, canTurn, !usesExplicitOutput && piece.SegmentKind == TransportSegmentKind.Turn,
            HorizontalTurnsOnly: piece.IsJunctionOnly && !piece.AllowsTurns, UnitsPerVolume: unitsPerVolume,
            MaxDropSightHeight: outputDropSight, SplitterDepth: nextSplitterDepth,
            RequiresBelt: outputRequiresBelt ?? GetPieceHeadingRules(layout, piece, pieceHeading, pieceRuleCache).RequiresBelt, DropRules: outputDropRules,
            MaxHorizontalSight: outputHorizontalSight ?? 1);

        if (closed.Contains(nextState))
            return;

        // 2. Verifica em O(1) se esta nova esteira roubaria saída prioritária de máquina vizinha ou esteira FirstCompatible já existente
        if (piece.Connections is not null)
        {
            for (int i = 0; i < swept.Count; i++)
            {
                var c = swept[i];
                if (cellOccupancy.ContainsKey(c)) continue;

                if (machinePriorityGuards.TryGetValue(c, out var guards))
                {
                    for (int gi = 0; gi < guards.Count; gi++)
                    {
                        var g = guards[gi];
                        if (g.TopOut == net.SourcePort) continue;
                        var expectedFace = c == g.TopOut.ExternalNeighborCell ? g.TopOut.WorldFace.Opposite() : Direction3D.Up;
                        if (!piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, expectedFace,
                            FactoryRuleEvaluator.SourceRequiresBeltInput(layout, g.TopOut))) continue;
                        // Se esta net sai de uma porta secundária da mesma máquina, jamais pode capturar a saída prioritária.
                        if (g.SecondaryOuts.Contains(net.SourcePort))
                            return;
                        for (int si = 0; si < g.SecondaryOuts.Length; si++)
                            if (cellOccupancy.ContainsKey(g.SecondaryOuts[si].ExternalNeighborCell))
                                return;
                    }
                }

                for (int hi = 0; hi < higherPrioritySourcePorts.Count; hi++)
                {
                    var hp = higherPrioritySourcePorts[hi];
                    if (hp.Definition.MaxDropSightHeight is not int hpSight || hpSight <= 0) continue;
                    var hpExt = hp.ExternalNeighborCell;
                    if (c.X == hpExt.X && c.Z == hpExt.Z && c.Y < hpExt.Y && hpExt.Y - c.Y <= hpSight &&
                        piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, Direction3D.Up,
                            FactoryRuleEvaluator.SourceRequiresBeltInput(layout, hp)) &&
                        TransportTopology.IsVerticalDropSightClear(layout, hpExt, c.Y))
                        return;
                }

                for (int d = 0; d < HorizontalHeadings.Length; d++)
                {
                    var adj = c.Step(HorizontalHeadings[d]);
                    if (!cellOccupancy.TryGetValue(adj, out var adjUsers)) continue;
                    foreach (var u in adjUsers.Values)
                    {
                        if (!u.Segment.OutputIndex.HasValue || u.Segment.PieceId is null || !u.Segment.PieceOrigin.HasValue || !u.Segment.PieceHeading.HasValue)
                            continue;
                        if (u.Segment.PieceOrigin == pieceOrigin && u.Segment.PieceHeading == pieceHeading && u.Segment.PieceId == piece.Id)
                            continue;
                        if (!pieceLookup.TryGetValue(u.Segment.PieceId, out var adjPiece) ||
                            adjPiece.Connections is not { } adjConn)
                            continue;

                        if (adjConn.Distribution is OutputDistribution.FirstCompatible or OutputDistribution.RoundRobinByFace)
                        {
                            var adjRules = GetPieceHeadingRules(layout, adjPiece, u.Segment.PieceHeading.Value, pieceRuleCache);
                            bool ruleRequiresBelt = adjRules.RequiresBelt;
                            var usedFace = adjConn.Outputs[u.Segment.OutputIndex.Value].Face;
                            foreach (int hiIdx in adjRules.OrderedOutputs)
                            {
                                if (hiIdx == u.Segment.OutputIndex.Value) break;
                                var hiOut = adjConn.Outputs[hiIdx];
                                if (adjConn.Distribution == OutputDistribution.RoundRobinByFace && hiOut.Face != usedFace)
                                    continue;
                                bool requiresBelt = ruleRequiresBelt && !hiOut.BypassBeltInputRequirement;
                                var hiCell = u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(hiOut.ExitCell, u.Segment.PieceHeading.Value);
                                var hiFace = TransportPieceDef.OrientFace(hiOut.Face, u.Segment.PieceHeading.Value);
                                if (hiCell == adj && hiCell.Step(hiFace) == c &&
                                    piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, hiFace.Opposite(), requiresBelt))
                                    return;
                            }
                        }
                        if (adjConn.IsRoundRobinDistribution && adjConn.EffectiveBranchCount > 1)
                        {
                            var usedFace = adjConn.Outputs[u.Segment.OutputIndex.Value].Face;
                            for (int rrIdx = 0; rrIdx < adjConn.Outputs.Count; rrIdx++)
                            {
                                if (rrIdx == u.Segment.OutputIndex.Value) continue;
                                if (adjConn.Distribution == OutputDistribution.RoundRobinByFace && adjConn.Outputs[rrIdx].Face == usedFace)
                                    continue;
                                if (cameFrom.TryGetValue(current, out var prevStep) &&
                                    prevStep.PieceId == u.Segment.PieceId &&
                                    prevStep.PieceOrigin == u.Segment.PieceOrigin &&
                                    prevStep.PieceHeading == u.Segment.PieceHeading &&
                                    prevStep.OutputIndex == rrIdx)
                                    continue;
                                var rrOut = adjConn.Outputs[rrIdx];
                                var rrCell = u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(rrOut.ExitCell, u.Segment.PieceHeading.Value);
                                var rrFace = TransportPieceDef.OrientFace(rrOut.Face, u.Segment.PieceHeading.Value);
                                if (rrCell == adj && rrCell.Step(rrFace) == c &&
                                    piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, rrFace.Opposite()))
                                    return;
                            }
                        }
                    }
                }

                // verticalDropFirstCompatGuard O(1): consulta HashSet pre-computado no inicio do A*
                if (verticalFirstCompatGuards is not null &&
                    ((verticalFirstCompatGuards.Contains((c, false)) && piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, Direction3D.Up)) ||
                     (verticalFirstCompatGuards.Contains((c, true)) && piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, Direction3D.Up, requireBelt: true))))
                    return;
            }

            // Protege TODAS as saídas-irmãs dos divisores RoundRobin já atravessados por ESTA própria rota:
            // impede que uma esteira larga (2x1 / 2x3) ou contêiner filho da net-1 invada a célula de saída
            // livre (out=1) do seu próprio divisor, o que bloquearia as nets irmãs (A*_NO_PATH / VAL_ROUND_ROBIN).
            if (current.SplitterDepth > 0)
            {
                var cursorState = current;
                while (cameFrom.TryGetValue(cursorState, out var ancStep))
                {
                    if (ancStep.PieceId is not null && ancStep.PieceOrigin is { } ancOrig &&
                        ancStep.PieceHeading is { } ancHead && ancStep.OutputIndex is { } ancOutIdx &&
                        pieceLookup.TryGetValue(ancStep.PieceId, out var ancPiece) &&
                        ancPiece.Connections is { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 } ancConn)
                    {
                        bool isSameInst = string.Equals(ancStep.PieceId, piece.Id, StringComparison.OrdinalIgnoreCase) &&
                            ancOrig == pieceOrigin && ancHead == pieceHeading;
                        if (!isSameInst)
                        {
                            for (int oi = 0; oi < ancConn.Outputs.Count; oi++)
                            {
                                if (oi == ancOutIdx) continue;
                                var sibOut = ancConn.Outputs[oi];
                                var sibCell = ancOrig + TransportPieceDef.OrientOffset(sibOut.ExitCell, ancHead);
                                var sibFace = TransportPieceDef.OrientFace(sibOut.Face, ancHead);
                                var sibNeighbor = sibCell.Step(sibFace);
                                for (int si = 0; si < swept.Count; si++)
                                {
                                    var sc = swept[si];
                                    if (sc == sibNeighbor)
                                        return;
                                    if (layout.Ruleset.SupportsFreefall && sibOut.MaxDropSightHeight is int sibSight && sibSight > 0 &&
                                        sibFace != Direction3D.Up && sc.X == sibNeighbor.X && sc.Z == sibNeighbor.Z &&
                                        sc.Y < sibNeighbor.Y && sibNeighbor.Y - sc.Y <= sibSight &&
                                        piece.AcceptsInputAt(pieceOrigin, pieceHeading, sc, Direction3D.Up))
                                        return;
                                }
                            }
                        }
                    }
                    cursorState = ancStep.PrevState;
                    if (cursorState.SplitterDepth == 0) break;
                }
            }
        }

        double totalCongestion = 0.0;
        bool allShared = true;
        for (int i = 0; i < swept.Count; i++)
        {
            var c = swept[i];
            if (!IsCellNavigable(layout, c, navGrid))
                return;

            totalCongestion += ComputeCellCongestionCost(
                c, net, volumeRate, unitsPerVolume > 1,
                piece, pieceOrigin, pieceHeading, outputIndex, usesExplicitOutput, isFreefall: piece.SegmentKind == TransportSegmentKind.FreefallDrop,
                cellOccupancy, historyPenalty, presentFactor, opt, out bool shared, candidatePreSplitDepth: current.SplitterDepth,
                splitPlans: splitPlans, channelHasFilter: channelHasFilter, collectorCorridors: collectorCorridors);
            if (!shared) allShared = false;
        }

        double speed = System.Math.Max(0.1, opt.BeltSpeedCellsPerSecond);
        double transitPenalty = swept.Count * (volumeRate / speed) * opt.InTransitItemPenaltyWeight;
        double objectPenalty = piece.ObjectCount * opt.ObjectCapPenaltyWeight;
        double pieceDiscount = System.Math.Min(piece.RoutingCost * 0.45, opt.SameItemSharingDiscount);

        bool onSourceDeck = pieceOrigin.Y == net.SourcePort.WorldCell.Y;
        bool isFlatPiece = piece.IsFlatHorizontal;
        bool isRampPiece = piece.SegmentKind is TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown;
        bool isDownChutePiece = !isFlatPiece && !isRampPiece
            && piece.Connections is { Outputs.Count: > 0 } downConn
            && downConn.Outputs.All(o => o.Face == Direction3D.Down);

        double elevationBias = 0.0;
        if (piece.Connections is not null && isFlatPiece && hasGoalYBounds)
        {
            // Acima do andar máximo de destino (fora do andar de origem): penaliza pontes aéreas o suficiente
            // para descer cedo ao plano dos destinos (preservando colunas de queda livre em T1 e evitando
            // desvios em Y=5 na Baia 1), mantendo o custo estritamente menor que chutes (8.0) e rampas (11-13).
            if (pieceOrigin.Y > maxGoalY && !onSourceDeck)
            {
                bool isElevatedChain = !atSource && !current.IncomingDir.IsVertical();
                elevationBias = isElevatedChain
                    ? 3.2 + System.Math.Min(1.3, (pieceOrigin.Y - maxGoalY) * 0.25)
                    : 0.25;
            }
            else if (pieceOrigin.Y < minGoalY)
            {
                elevationBias = 0.20 * (minGoalY - pieceOrigin.Y);
            }
            else if (minGoalY < maxGoalY && pieceOrigin.Y > minGoalY && !onSourceDeck)
            {
                elevationBias = 0.15;
            }
        }

        double unpackedCollectorBias = 0.0;
        if (requirePacked && current.UnitsPerVolume == 1 && piece.StackSize <= 1 && !allShared && !onSourceDeck)
        {
            // Em grupos cuja vazão total excede uma esteira solta, incentiva empilhar logo após
            // sair do andar de coleta em vez de cruzar a plot inteira solto e saturar o tronco.
            int horizSpan = System.Math.Max(1,
                System.Math.Abs(nextCell.X - current.Cell.X) + System.Math.Abs(nextCell.Z - current.Cell.Z));
            unpackedCollectorBias = 0.25 * horizSpan;
        }

        double collectorBonus = 0.0;
        double foreignSourcePenalty = 0.0;
        if (isFlatPiece && sourceNeighborMap is { Count: > 0 })
        {
            int sameItemSources = 0;
            int foreignItemSources = 0;
            for (int si = 0; si < swept.Count; si++)
            {
                if (!sourceNeighborMap.TryGetValue(swept[si], out var sList)) continue;
                for (int k = 0; k < sList.Count; k++)
                {
                    var s = sList[k];
                    if (string.Equals(s.NetId, net.NetId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(s.ChannelId, net.EffectiveChannelId, StringComparison.OrdinalIgnoreCase)) continue;
                    bool isSameItem = string.Equals(s.ItemId, net.ItemId, StringComparison.OrdinalIgnoreCase);
                    if (isSameItem)
                    {
                        if (!allShared && (opt.AllowSameItemSharing || opt.AllowMixedItemsOnLine))
                            sameItemSources++;
                    }
                    else
                    {
                        // Evita que uma esteira larga de um item invada a célula de saída de um extrator/máquina
                        // de outro item (misturando itens com destinos distintos em uma esteira FirstCompatible).
                        foreignItemSources++;
                    }
                }
            }
            if (sameItemSources > 0)
                collectorBonus = System.Math.Min(piece.RoutingCost * 0.45, sameItemSources * 0.35);
            if (foreignItemSources > 0)
                foreignSourcePenalty = foreignItemSources * 25.0;
        }

        bool rrSharedFreeBranch = false;
        double containerBias = 0.0;
        if (requireRoundRobinSplit && isRoundRobinSplitter && current.SplitterDepth < requireSplitterDepth)
        {
            if (splitPlan is not null)
            {
                string nodeKey = splitPlan.NodeKeyAt(current.SplitterDepth);
                if (assignedSplitterNodes is not null && assignedSplitterNodes.TryGetValue(nodeKey, out var assignedNode))
                {
                    // Este nó da árvore já foi ancorado por uma net irmã: reutiliza exatamente a mesma
                    // instância física na saída designada ao ramo desta net (garante balanço 50/50 perfeito).
                    bool sameInstance =
                        string.Equals(assignedNode.PieceId, piece.Id, StringComparison.OrdinalIgnoreCase) &&
                        assignedNode.Origin == pieceOrigin &&
                        assignedNode.Heading == pieceHeading;
                    if (!sameInstance)
                        return;

                    int[] ord = GetPieceHeadingRules(layout, piece, pieceHeading, pieceRuleCache).OrderedOutputs;
                    int expectedSlot = (assignedNode.BaseOutputIdx + splitPlan.BranchDigits[current.SplitterDepth]) % splitPlan.Arity;
                    int actualSlot = GetBranchSlot(piece, outputIndex ?? -1, ord);
                    if (actualSlot != expectedSlot)
                        return;

                    // Mantém todas as irmãs entrando pelo mesmo ponto/direção do tronco comum do divisor,
                    // evitando que duas irmãs cheguem por lados opostos e colidam antes da bifurcação.
                    bool sameEntry = (!assignedNode.EntryCell.HasValue || !entryCell.HasValue || assignedNode.EntryCell.Value == entryCell.Value) &&
                                     (!assignedNode.EntryDirection.HasValue || !entryDirection.HasValue || assignedNode.EntryDirection.Value == entryDirection.Value);
                    if (sameEntry)
                    {
                        rrSharedFreeBranch = true;
                        containerBias = 0.0;
                    }
                    else
                    {
                        containerBias = 30.0;
                    }
                }
                else
                {
                    // Primeira net a ancorar este nó da árvore: exige aridade compatível, evita reutilizar
                    // um divisor já dedicado a outro nó da árvore e exige que todas as saídas sejam navegáveis.
                    if (piece.Connections!.EffectiveBranchCount != splitPlan.Arity)
                        return;
                    if (usedTreeSplitters is not null && usedTreeSplitters.Contains((piece.Id, pieceOrigin, pieceHeading)))
                        return;
                    if (portLookup is not null &&
                        !RoundRobinFanoutGuide.AllOutputsHaveReachableExit(
                            layout, piece, pieceOrigin, pieceHeading, c => IsCellNavigable(layout, c), portLookup,
                            activeOutputIndex: outputIndex,
                            allowDirectTargetOnActiveOutput: current.SplitterDepth + 1 >= requireSplitterDepth,
                            minBeltWidth: minBeltWidth,
                            activeTargetOwnerId: RoundRobinFanoutGuide.GetPortOwnerId(layout, net.TargetPort.WorldCell)))
                        return;

                    containerBias = piece.StackSize == 1 ? 0.5 : 2.5;
                }
            }
            else
            {
                bool siblingSameInst = false;
                bool siblingSameOut = false;
                for (int si = 0; si < swept.Count; si++)
                {
                    if (!cellOccupancy.TryGetValue(swept[si], out var occ)) continue;
                    foreach (var u in occ.Values)
                    {
                        if (string.Equals(u.NetId, net.NetId, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.Equals(u.ItemId, net.ItemId, StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(u.Segment.PieceId, piece.Id, StringComparison.OrdinalIgnoreCase) &&
                            u.Segment.PieceOrigin == pieceOrigin && u.Segment.PieceHeading == pieceHeading)
                        {
                            siblingSameInst = true;
                            if (u.Segment.OutputIndex == outputIndex)
                                siblingSameOut = true;
                        }
                    }
                }
                if (siblingSameInst && !siblingSameOut)
                {
                    rrSharedFreeBranch = true;
                    containerBias = 0.0;
                }
                else if (siblingSameInst && siblingSameOut)
                {
                    return;
                }
                else
                {
                    containerBias = hasNearbySiblingRr
                        ? (piece.StackSize == 1 ? 18.0 : 26.0)
                        : (piece.StackSize == 1 ? 0.5 : 8.0);
                }
            }
        }
        else if (!allShared)
        {
            if (isRoundRobinSplitter)
                containerBias = 14.0;
            else if (piece.StackSize > 1 || piece.TakeUnitsPerVolume > 0)
                containerBias = 8.0;
            else if (isRampPiece)
                containerBias = piece.SegmentKind == TransportSegmentKind.RampOrLiftDown && canUseFreefall ? 12.0 : 10.0;
            else if (isDownChutePiece)
                containerBias = canUseFreefall ? 7.0 : 2.5;
            else if (!isFlatPiece && piece.Connections is not null && piece.SweptLocalCells.Count >= 6)
                containerBias = 6.0;
        }
        double moveCost = piece.RoutingCost + containerBias + foreignSourcePenalty + (allShared ? 0.0 : objectPenalty) + transitPenalty + outputPriorityPenalty + (allShared ? 0.0 : elevationBias) + unpackedCollectorBias - collectorBonus;
        if ((allShared && isFlatPiece) || rrSharedFreeBranch)
            moveCost = System.Math.Max(0.10, System.Math.Min(moveCost - pieceDiscount, moveCost * 0.12));
        else
            moveCost = System.Math.Max(0.15, moveCost);

        if (layout.Ruleset.Is3D && !moveDir.IsVertical() && isFlatPiece)
        {
            bool evenLayer = (current.Cell.Y & 1) == 0;
            bool alongX = moveDir is Direction3D.East or Direction3D.West;
            if ((evenLayer && !alongX) || (!evenLayer && alongX))
                moveCost += opt.LayerDirectionBias;
        }

        if (moveDir != current.IncomingDir)
            moveCost += opt.TurnPenalty;
        if (goalsByCell.Contains(nextCell) && !goalsByCell[nextCell].Any(g => g.ExitDir == moveDir || g.ExitDir == Direction3D.Down))
            moveCost += opt.TurnPenalty;

        double tentativeG = currentG + moveCost + totalCongestion;
        if (!gScore.TryGetValue(nextState, out var knownG) || tentativeG < knownG - 1e-11)
        {
            gScore[nextState] = tentativeG;
            cameFrom[nextState] = new TransitionStep(current, swept, moveDir, piece.SegmentKind, piece.Id, piece.ObjectCount,
                pieceHeading, pieceOrigin, entryCell ?? current.Cell.Step(moveDir), entryDirection ?? moveDir, outputIndex);
            openSet.Enqueue(nextState, tentativeG + ComputeMinHeuristic(nextCell, goalCells, hHoriz, hUp, hDown, teleCapH));
        }
    }

    private static void ExpandBallisticAndGravityDrops(
        FactoryLayout layout,
        RouteNetRequest net,
        RoutingOptions opt,
        SearchState current,
        double currentG,
        List<GoalTarget> validGoals,
        ILookup<GridCoord3D, GoalTarget> goalsByCell,
        GridCoord3D[] goalCells,
        double hHoriz,
        double hUp,
        double hDown,
        double teleCapH,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty,
        double presentFactor,
        PriorityQueue<SearchState, double> openSet,
        Dictionary<SearchState, double> gScore,
        Dictionary<SearchState, TransitionStep> cameFrom,
        HashSet<SearchState> closed,
        bool isAtSourcePort,
        bool allowGenericVerticalDrop,
        List<PreparedInputEntry>? verticalEntries,
        GoalTarget[] airborneGoals,
        NavGrid? navGrid,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans,
        bool channelHasFilter,
        int maxPieceDropReceiveBonus = 0)
    {
        double gravity = layout.Ruleset.Gravity;
        double volumeRate = net.VolumeRate(current.UnitsPerVolume);
        if (volumeRate > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9) return;
        int? dropSightLimit = current.MaxDropSightHeight;
        if (dropSightLimit == 0) return;

        if (!isAtSourcePort && opt.EnableBallisticArcs && !current.RequiresBelt)
        {
            if (airborneGoals.Length > 0)
            {
                int maxArcDrop = System.Math.Min(current.Cell.Y - layout.Space.OverallBounds.Min.Y, opt.MaxBallisticDropCells);
                if (dropSightLimit is int arcSightCap)
                    maxArcDrop = System.Math.Min(maxArcDrop, arcSightCap);
                for (int h = 0; h < HorizontalHeadings.Length; h++)
                {
                    var heading = HorizontalHeadings[h];
                    if (!current.CanExitTowards(heading)) continue;

                    for (int dy = 1; dy <= maxArcDrop; dy++)
                    {
                        var arc = BallisticTrajectoryCalculator.ComputeDropArc(
                            current.Cell, heading, dy,
                            opt.BallisticLaunchSpeed, gravity, opt.BallisticLaunchAngleDegrees);
                        if (arc is null) continue;

                        foreach (var g in airborneGoals)
                        {
                            var swept = arc.SweptCells.ToList();
                            var landCell = arc.LandingCell;
                            int captureHeight = g.Port.Definition.CaptureHeight;

                            if (captureHeight > 0 &&
                                landCell.X == g.Cell.X && landCell.Z == g.Cell.Z &&
                                landCell.Y > g.Cell.Y && landCell.Y <= g.Cell.Y + captureHeight)
                            {
                                for (int cy = landCell.Y - 1; cy >= g.Cell.Y; cy--)
                                    swept.Add(new GridCoord3D(g.Cell.X, cy, g.Cell.Z));
                                landCell = g.Cell;
                            }

                            if (landCell != g.Cell || heading == g.ExitDir.Opposite()) continue;
                            if (dropSightLimit.HasValue || current.DropRules is not null)
                            {
                                int portDrop = current.Cell.Y - g.Port.WorldCell.Y;
                                int effectiveArcDrop = g.ExitDir == Direction3D.Down ? (current.Cell.Y - landCell.Y) + 1 : (current.Cell.Y - landCell.Y);
                                var (id, tags) = FactoryRuleEvaluator.ElementAt(layout, g.Port.WorldCell);
                                if (!current.AllowsDrop(System.Math.Max(portDrop, effectiveArcDrop), id, tags)) continue;
                            }
                            swept.Remove(g.Cell);
                            swept.Add(g.Cell);

                            var nextState = new SearchState(landCell, heading, CanTurn: true, UnitsPerVolume: current.UnitsPerVolume, SplitterDepth: current.SplitterDepth);
                            if (closed.Contains(nextState)) continue;

                            double totalCongestion = 0.0;
                            bool navigable = true;
                            for (int i = 0; i < swept.Count; i++)
                            {
                                if (!IsCellNavigable(layout, swept[i], navGrid)) { navigable = false; break; }
                                totalCongestion += ComputeCellCongestionCost(
                                    swept[i], net, volumeRate, current.UnitsPerVolume > 1,
                                    null, null, null, null, false, isFreefall: false,
                                    cellOccupancy, historyPenalty, presentFactor, opt, out _, candidatePreSplitDepth: current.SplitterDepth,
                                    splitPlans: splitPlans, channelHasFilter: channelHasFilter);
                            }
                            if (!navigable) continue;

                            double arcCost = arc.ForwardSteps * (opt.StepCost * opt.BallisticArcCostMultiplier)
                                + (current.Cell.Y - landCell.Y) * opt.FreefallStepCost;
                            if (heading != current.IncomingDir) arcCost += opt.TurnPenalty;
                            if (heading != g.ExitDir) arcCost += opt.TurnPenalty;

                            double tentativeG = currentG + arcCost + totalCongestion;
                            if (!gScore.TryGetValue(nextState, out var knownG) || tentativeG < knownG - 1e-11)
                            {
                                gScore[nextState] = tentativeG;
                                cameFrom[nextState] = new TransitionStep(current, swept, heading, TransportSegmentKind.BallisticArc, null, 0);
                                openSet.Enqueue(nextState, tentativeG + ComputeMinHeuristic(landCell, goalCells, hHoriz, hUp, hDown, teleCapH));
                            }
                        }
                    }
                }
            }
        }

        if (allowGenericVerticalDrop && !current.IncomingDir.IsVertical())
        {
            var dropTopCell = isAtSourcePort ? net.SourcePort.ExternalNeighborCell : current.Cell.Step(current.IncomingDir);
            if (!IsCellNavigable(layout, dropTopCell, navGrid)) return;
            if (!isAtSourcePort && cameFrom.TryGetValue(current, out var prevDropStep) && prevDropStep.SweptCells.Contains(dropTopCell)) return;

            int maxDrop = dropTopCell.Y - layout.Space.OverallBounds.Min.Y;
            if (dropSightLimit is int vertSightCap)
                maxDrop = System.Math.Min(maxDrop, vertSightCap + maxPieceDropReceiveBonus - current.Fallen - 1);
            if (maxDrop < 0) return;
            var colSwept = new List<GridCoord3D>(maxDrop + 1);
            double colCongestion = 0.0;

            colSwept.Add(dropTopCell);
            colCongestion += ComputeCellCongestionCost(
                dropTopCell, net, volumeRate, current.UnitsPerVolume > 1,
                null, null, null, null, false, isFreefall: true,
                cellOccupancy, historyPenalty, presentFactor, opt, out _, candidatePreSplitDepth: current.SplitterDepth,
                splitPlans: splitPlans, channelHasFilter: channelHasFilter);

            int startDy = 0;
            for (int dy = startDy; dy <= maxDrop; dy++)
            {
                var cellBelow = new GridCoord3D(dropTopCell.X, dropTopCell.Y - dy, dropTopCell.Z);
                if (dy > 0)
                {
                    if (!IsCellNavigable(layout, cellBelow, navGrid)) break;
                    colSwept.Add(cellBelow);
                    colCongestion += ComputeCellCongestionCost(
                        cellBelow, net, volumeRate, current.UnitsPerVolume > 1,
                        null, null, null, null, false, isFreefall: true,
                        cellOccupancy, historyPenalty, presentFactor, opt, out _, candidatePreSplitDepth: current.SplitterDepth,
                        splitPlans: splitPlans, channelHasFilter: channelHasFilter);
                }

                var under = cellBelow.Step(Direction3D.Down);
                bool topFreefallGoalHere = goalsByCell.Contains(cellBelow) &&
                    goalsByCell[cellBelow].Any(g => g.ExitDir == Direction3D.Down);
                bool usefulLanding =
                    cellBelow.Y <= layout.Space.OverallBounds.Min.Y + 2 ||
                    topFreefallGoalHere ||
                    goalsByCell.Contains(under) ||
                    !IsCellNavigable(layout, under, navGrid) ||
                    layout.Space.HasPlatformSupportAt(cellBelow) ||
                    cellOccupancy.ContainsKey(under);
                if (!usefulLanding && verticalEntries is not null)
                {
                    for (int vi = 0; vi < verticalEntries.Count; vi++)
                    {
                        var entry = verticalEntries[vi];
                        if (entry.IsAirSegment) continue;
                        var baseOrig = under - entry.ContactRel;
                        bool ok = true;
                        var sRel = entry.SweptRel;
                        for (int si = 0; si < sRel.Length; si++)
                        {
                            if (!IsCellNavigable(layout, baseOrig + sRel[si], navGrid))
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok) { usefulLanding = true; break; }
                    }
                }

                if (!usefulLanding) continue;

                var nextState = new SearchState(cellBelow, Direction3D.Down, CanTurn: false, UnitsPerVolume: current.UnitsPerVolume,
                    MaxDropSightHeight: dropSightLimit,
                    SplitterDepth: current.SplitterDepth, RequiresBelt: current.RequiresBelt,
                    DropRules: current.DropRules, Fallen: dropSightLimit.HasValue || current.DropRules is not null ? current.Fallen + dy : 0);
                if (closed.Contains(nextState)) continue;

                double dropCost = opt.FreefallStepCost * System.Math.Max(1, dy) + (isAtSourcePort ? 0.35 : 0.0);
                double tentativeG = currentG + dropCost + colCongestion;
                if (!gScore.TryGetValue(nextState, out var knownG) || tentativeG < knownG - 1e-11)
                {
                    gScore[nextState] = tentativeG;
                    cameFrom[nextState] = new TransitionStep(current, colSwept.ToList(), Direction3D.Down, TransportSegmentKind.FreefallDrop, null, 0);
                    openSet.Enqueue(nextState, tentativeG + ComputeMinHeuristic(cellBelow, goalCells, hHoriz, hUp, hDown, teleCapH));
                }
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool IsCellNavigable(FactoryLayout layout, GridCoord3D cell) =>
        ActiveNavGrid.Value is { } nav ? nav.IsNavigable(cell) : IsCellNavigableSlow(layout, cell);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool IsCellNavigable(FactoryLayout layout, GridCoord3D cell, NavGrid? navGrid) =>
        navGrid is not null ? navGrid.IsNavigable(cell) : IsCellNavigableSlow(layout, cell);

    private static bool IsCellNavigableSlow(FactoryLayout layout, GridCoord3D cell)
    {
        if (!layout.Space.Contains(cell)) return false;
        if (!layout.Ruleset.Is3D && cell.Y != 0) return false;
        if (layout.Ruleset is Voxel3DRuleset rules && cell.Y >= rules.MaxHeightY) return false;
        if (layout.Space.IsCellOccupiedByAnchor(cell)) return false;
        return !layout.IsCellOccupiedByPlaceable(cell);
    }

    private static (double Horiz, double Up, double Down) ComputeAdmissibleHeuristicWeights(
        RoutingOptions opt,
        List<TransportPieceDef>? pieces,
        bool canUseFreefall)
    {
        double h, u, d;

        if (pieces is null || pieces.Count == 0)
        {
            h = (opt.AllowSameItemSharing || opt.AllowMixedItemsOnLine)
                ? System.Math.Max(0.1, opt.StepCost - opt.SameItemSharingDiscount)
                : opt.StepCost;
            u = opt.StepCost + opt.VerticalStepPenalty;
            d = canUseFreefall ? opt.FreefallStepCost : u;
        }
        else
        {
            h = double.PositiveInfinity;
            foreach (var p in pieces)
            {
                int dxz;
                if (p.Connections is { Outputs.Count: > 0 })
                {
                    int spanX = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
                    int spanZ = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
                    dxz = System.Math.Max(1, spanX + spanZ - 1);
                }
                else
                {
                    dxz = System.Math.Abs(p.ExitLocalOffset.X) + System.Math.Abs(p.ExitLocalOffset.Z);
                }

                if (dxz > 0)
                {
                    double disc = System.Math.Min(p.RoutingCost * 0.45, opt.SameItemSharingDiscount);
                    double eff = ((opt.AllowSameItemSharing || opt.AllowMixedItemsOnLine) && p.IsFlatHorizontal)
                        ? System.Math.Max(0.15, p.RoutingCost - disc)
                        : (p.RoutingCost + p.ObjectCount * opt.ObjectCapPenaltyWeight);
                    h = System.Math.Min(h, eff / dxz);
                }
            }
            if (double.IsPositiveInfinity(h)) h = 0.1;

            u = double.PositiveInfinity;
            d = double.PositiveInfinity;
            foreach (var p in pieces)
            {
                int dxz = System.Math.Abs(p.ExitLocalOffset.X) + System.Math.Abs(p.ExitLocalOffset.Z);
                if (p.Connections is { Outputs.Count: > 0 } pc)
                {
                    int minInY = p.LocalInputPorts.Count > 0 ? p.LocalInputPorts.Min(ip => ip.Cell.Y) : p.SweptLocalCells.Min(c => c.Y);
                    int maxInY = p.LocalInputPorts.Count > 0 ? p.LocalInputPorts.Max(ip => ip.Cell.Y) : p.SweptLocalCells.Max(c => c.Y);
                    int maxOutY = pc.Outputs.Max(o => o.ExitCell.Y + (o.Face == Direction3D.Up ? 1 : 0));
                    int minOutY = pc.Outputs.Min(o => o.ExitCell.Y - (o.Face == Direction3D.Down ? 1 : 0));
                    int upGain = maxOutY - minInY;
                    int downGain = maxInY - minOutY;
                    if (upGain > 0)
                        u = System.Math.Min(u, System.Math.Max(0.0, (p.RoutingCost - dxz * h) / upGain));
                    if (downGain > 0)
                        d = System.Math.Min(d, System.Math.Max(0.0, (p.RoutingCost - dxz * h) / downGain));
                }
                else if (p.ExitLocalOffset.Y > 0)
                    u = System.Math.Min(u, System.Math.Max(0.0, (p.RoutingCost - dxz * h) / p.ExitLocalOffset.Y));
                else if (p.ExitLocalOffset.Y < 0)
                    d = System.Math.Min(d, System.Math.Max(0.0, (p.RoutingCost - dxz * h) / (-p.ExitLocalOffset.Y)));
            }

            if (double.IsPositiveInfinity(u)) u = h;
            if (double.IsPositiveInfinity(d)) d = h;
        }

        if (canUseFreefall && opt.EnableBallisticArcs)
        {
            h = System.Math.Min(h, System.Math.Max(0.1, opt.StepCost * opt.BallisticArcCostMultiplier));
            d = System.Math.Min(d, opt.FreefallStepCost);
        }
        else if (canUseFreefall && opt.AllowBackboardFreefall)
        {
            d = System.Math.Min(d, opt.FreefallStepCost);
        }

        return (h, u, d);
    }

    private static double ComputeMinHeuristic(GridCoord3D cell, GridCoord3D[] goals, double hHoriz, double hUp, double hDown, double teleporterCostCap)
    {
        double best = double.PositiveInfinity;
        for (int i = 0; i < goals.Length; i++)
        {
            var g = goals[i];
            if (cell == g) return 0.0;
            int dx = System.Math.Abs(cell.X - g.X);
            int dz = System.Math.Abs(cell.Z - g.Z);
            int dyUp = System.Math.Max(0, g.Y - cell.Y);
            int dyDown = System.Math.Max(0, cell.Y - g.Y);
            double raw = (dx + dz) * hHoriz + dyUp * hUp + dyDown * hDown;
            if (raw < best) best = raw;
        }
        return System.Math.Min(best, teleporterCostCap);
    }

    /// <summary>
    /// Retorna <c>true</c> se duas nets irmãs da mesma árvore RoundRobin já divergiram em algum divisor
    /// ancestral (profundidade &gt; prefixo comum), impedindo que ramos separados voltem a se fundir
    /// em uma mesma esteira FirstCompatible e destruam o balanceamento RoundRobin.
    /// </summary>
    private static bool AreDivergedSplitSiblings(string netIdA, int preSplitDepthA, string netIdB, int preSplitDepthB,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? plans = null)
    {
        plans ??= ActiveSplitPlans.Value;
        if (plans is null || plans.Count == 0) return false;
        if (!plans.TryGetValue(netIdA, out var planA) || !plans.TryGetValue(netIdB, out var planB))
            return false;
        if (!string.Equals(planA.GroupKey, planB.GroupKey, StringComparison.OrdinalIgnoreCase))
            return false;
        int lcp = planA.CommonPrefixDepth(planB);
        return preSplitDepthA > lcp || preSplitDepthB > lcp;
    }

    private static double ComputeCellCongestionCost(
        GridCoord3D cell,
        RouteNetRequest net,
        double volumeRate,
        bool isPacked,
        TransportPieceDef? candidatePiece,
        GridCoord3D? candidateOrigin,
        Direction3D? candidateHeading,
        int? candidateOutputIndex,
        bool candidateIsConfigured,
        bool isFreefall,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty,
        double presentFactor,
        RoutingOptions opt,
        out bool sharedCompatibleFlow,
        int candidatePreSplitDepth = 0,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans = null,
        bool? channelHasFilter = null,
        Dictionary<string, (int CorridorId, double CorridorRate)>? collectorCorridors = null)
    {
        sharedCompatibleFlow = false;
        int conflictingUsers = 0;
        int compatibleUsers = 0;
        int mixedCompatibleUsers = 0;
        double combinedLoose = isPacked ? 0.0 : volumeRate;
        double combinedPacked = isPacked ? volumeRate : 0.0;

        if (cellOccupancy.TryGetValue(cell, out var users))
        {
            foreach (var entry in users.Values)
            {
                if (string.Equals(entry.NetId, net.NetId, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool sameChannel = string.Equals(entry.ChannelId, net.EffectiveChannelId, StringComparison.OrdinalIgnoreCase);
                bool sameItem = string.Equals(entry.ItemId, net.ItemId, StringComparison.OrdinalIgnoreCase);
                bool divergedSiblings = sameItem && splitPlans is { Count: > 0 } && AreDivergedSplitSiblings(net.NetId, candidatePreSplitDepth, entry.NetId, entry.PreSplitDepth, splitPlans);
                bool flowRuleAllows = sameChannel && !divergedSiblings && ((opt.AllowSameItemSharing && sameItem) || opt.AllowMixedItemsOnLine);

                bool geometryMatches = true;
                if (isFreefall || entry.Segment.Kind == TransportSegmentKind.FreefallDrop)
                {
                    bool bothFreefall = isFreefall && entry.Segment.Kind == TransportSegmentKind.FreefallDrop;
                    bool bothImplicit = candidatePiece is null && entry.Segment.PieceId is null;
                    bool sameExplicitPiece = candidatePiece is not null && entry.Segment.PieceId is not null
                        && string.Equals(entry.Segment.PieceId, candidatePiece.Id, StringComparison.OrdinalIgnoreCase)
                        && entry.Segment.PieceOrigin == candidateOrigin
                        && entry.Segment.PieceHeading == candidateHeading;
                    geometryMatches = bothFreefall && (bothImplicit || sameExplicitPiece);
                }
                else if (candidateIsConfigured || entry.Segment.OutputIndex.HasValue)
                {
                    bool sameOutputIfPriority = candidatePiece?.Connections?.Distribution switch
                    {
                        OutputDistribution.FirstCompatible => entry.Segment.OutputIndex == candidateOutputIndex,
                        OutputDistribution.RoundRobinByFace when candidateOutputIndex.HasValue && entry.Segment.OutputIndex.HasValue =>
                            candidatePiece.Connections.Outputs[candidateOutputIndex.Value].Face != candidatePiece.Connections.Outputs[entry.Segment.OutputIndex.Value].Face ||
                            entry.Segment.OutputIndex == candidateOutputIndex,
                        _ => true
                    };
                    bool sameItemIfRoundRobin = (candidatePiece?.Connections is not { IsRoundRobinDistribution: true, EffectiveBranchCount: > 1 } &&
                        !(candidatePiece is { IsFilter: true, BufferCapacity: > 0 }))
                        || sameItem;
                    geometryMatches = candidateIsConfigured && entry.Segment.OutputIndex.HasValue
                        && sameOutputIfPriority
                        && sameItemIfRoundRobin
                        && string.Equals(entry.Segment.PieceId, candidatePiece?.Id, StringComparison.OrdinalIgnoreCase)
                        && entry.Segment.PieceOrigin == candidateOrigin
                        && entry.Segment.PieceHeading == candidateHeading;
                }

                if (flowRuleAllows && geometryMatches)
                {
                    compatibleUsers++;
                    if (!sameItem) mixedCompatibleUsers++;
                    if (entry.Packed) combinedPacked += entry.Rate;
                    else combinedLoose += entry.Rate;
                }
                else
                {
                    conflictingUsers++;
                }
            }
        }

        double combinedTotal = combinedLoose + combinedPacked;
        bool exceedsPieceRate = candidatePiece is not null && !candidatePiece.SupportsRates(combinedLoose, combinedPacked);
        double corridorOverflowPenalty = 0.0;
        if (combinedTotal > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9 || exceedsPieceRate)
        {
            conflictingUsers += System.Math.Max(1, compatibleUsers);
        }
        else
        {
            // Se esta net solta faz parte de um corredor coletor e está tentando fundir-se a outro
            // corredor solto cuja soma projetada excederia a peça, desencoraja o compartilhamento solto
            // para que o A* prefira empilhar antes da junção (sem criar conflito rígido se não couber).
            if (!isPacked && candidatePiece is { StackSize: <= 1 } && collectorCorridors is not null &&
                compatibleUsers > 0 && users is not null && collectorCorridors.TryGetValue(net.NetId, out var myCorr))
            {
                bool hasOtherCorridor = false;
                foreach (var entry in users.Values)
                {
                    if (string.Equals(entry.NetId, net.NetId, StringComparison.OrdinalIgnoreCase) || entry.Packed)
                        continue;
                    if (collectorCorridors.TryGetValue(entry.NetId, out var otherCorr) && otherCorr.CorridorId != myCorr.CorridorId)
                    {
                        hasOtherCorridor = true;
                        break;
                    }
                }
                if (hasOtherCorridor)
                {
                    var seenCorridors = new HashSet<int> { myCorr.CorridorId };
                    double projectedLoose = myCorr.CorridorRate;
                    foreach (var entry in users.Values)
                    {
                        if (string.Equals(entry.NetId, net.NetId, StringComparison.OrdinalIgnoreCase) || entry.Packed)
                            continue;
                        if (collectorCorridors.TryGetValue(entry.NetId, out var otherCorr) && seenCorridors.Add(otherCorr.CorridorId))
                            projectedLoose += otherCorr.CorridorRate;
                    }
                    if (!candidatePiece.SupportsRates(projectedLoose, combinedPacked))
                        corridorOverflowPenalty = 12.0;
                }
            }
            if (corridorOverflowPenalty <= 0.0 && conflictingUsers == 0 && compatibleUsers > 0 && mixedCompatibleUsers == 0)
                sharedCompatibleFlow = true;
        }

        // Penalidade suave para evitar mistura gratuita de itens diferentes na mesma esteira quando
        // não há filtro no catálogo (ainda permite mistura quando um corredor ou porta exige).
        double mixedPenalty = 0.0;
        if (mixedCompatibleUsers > 0 && candidateIsConfigured &&
            !(channelHasFilter ?? (opt.TransportPieces?.Any(p => p.IsFilter && string.Equals(p.ChannelId, net.EffectiveChannelId, StringComparison.OrdinalIgnoreCase)) ?? false)))
        {
            mixedPenalty = mixedCompatibleUsers * (12.0 + presentFactor * 0.35);
        }

        double history = historyPenalty.GetValueOrDefault(cell);
        return history + mixedPenalty + corridorOverflowPenalty + (conflictingUsers > 0 ? (60.0 + presentFactor) * conflictingUsers : 0.0);
    }

    private static bool IsCellCongested(Dictionary<string, NetOccupancyEntry> users, RoutingOptions opt) =>
        !IsCellCompatible(users, opt, out _);

    private static bool IsCellCompatible(
        Dictionary<string, NetOccupancyEntry> users, RoutingOptions opt, out TransportPieceDef? junction)
    {
        junction = null;
        if (users.Count <= 1) return true;

        var first = users.Values.First();
        bool mixed = users.Values.Any(e => e.ItemId != first.ItemId);
        if ((mixed && !opt.AllowMixedItemsOnLine) || (!mixed && !opt.AllowSameItemSharing && !opt.AllowMixedItemsOnLine))
            return false;
        if (users.Values.Any(e => e.ChannelId != first.ChannelId))
            return false;

        // Ramos já divergidos de uma mesma árvore RoundRobin nunca podem se fundir novamente na mesma célula.
        if (ActiveSplitPlans.Value is { Count: > 0 })
        {
            var entriesList = users.Values.ToArray();
            for (int a = 0; a < entriesList.Length; a++)
            {
                for (int b = a + 1; b < entriesList.Length; b++)
                {
                    if (AreDivergedSplitSiblings(entriesList[a].NetId, entriesList[a].PreSplitDepth,
                                                 entriesList[b].NetId, entriesList[b].PreSplitDepth))
                        return false;
                }
            }
        }

        double rate = users.Values.Sum(e => e.Rate);
        double packed = users.Values.Where(entry => entry.Packed).Sum(entry => entry.Rate);
        double loose = rate - packed;
        if (rate > opt.GetChannelRateCap(first.ChannelId) + 1e-9) return false;

        if (users.Values.All(e => e.Segment.Kind == TransportSegmentKind.FreefallDrop))
        {
            if (users.Values.All(e => e.Segment.PieceId is null))
                return true;
            if (users.Values.All(e => e.Segment.PieceId is not null
                && string.Equals(e.Segment.PieceId, first.Segment.PieceId, StringComparison.OrdinalIgnoreCase)
                && e.Segment.PieceOrigin == first.Segment.PieceOrigin
                && e.Segment.PieceHeading == first.Segment.PieceHeading))
            {
                var matchedDrop = (opt.TransportPieces ?? Array.Empty<TransportPieceDef>())
                    .FirstOrDefault(p => string.Equals(p.Id, first.Segment.PieceId, StringComparison.OrdinalIgnoreCase));
                return matchedDrop is null || matchedDrop.SupportsRates(loose, packed);
            }
            return false;
        }

        if (users.Values.Any(e => e.Segment.Kind is
            TransportSegmentKind.TeleportJump or TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc))
            return false;

        var catalog = opt.TransportPieces ?? Array.Empty<TransportPieceDef>();
        if (users.Values.Any(e => e.Segment.OutputIndex.HasValue))
        {
            if (!users.Values.All(e => e.Segment.OutputIndex.HasValue && e.Segment.PieceId == first.Segment.PieceId
                && e.Segment.PieceOrigin == first.Segment.PieceOrigin && e.Segment.PieceHeading == first.Segment.PieceHeading))
                return false;
            var matchedPiece = catalog.FirstOrDefault(p => p.Id == first.Segment.PieceId);
            if (matchedPiece is null || !matchedPiece.SupportsRates(loose, packed))
                return false;
            if (matchedPiece.Connections?.Distribution == OutputDistribution.FirstCompatible &&
                users.Values.Any(e => e.Segment.OutputIndex != first.Segment.OutputIndex))
                return false;
            if (matchedPiece.Connections?.Distribution == OutputDistribution.RoundRobinByFace)
            {
                if (mixed) return false;
                var usedFaceByOut = users.Values
                    .GroupBy(e => matchedPiece.Connections.Outputs[e.Segment.OutputIndex!.Value].Face);
                if (usedFaceByOut.Any(g => g.Select(e => e.Segment.OutputIndex!.Value).Distinct().Skip(1).Any()))
                    return false;
            }
            if ((matchedPiece.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 } ||
                 matchedPiece is { IsFilter: true, BufferCapacity: > 0 }) && mixed)
                return false;
            return true;
        }

        bool splits = users.Values.Select(e => e.Segment.OutgoingDirection).Distinct().Skip(1).Any();
        bool merges = users.Values.Select(e => e.Segment.IncomingDirection).Distinct().Skip(1).Any();

        if (!splits && !merges)
        {
            return users.Values.All(e => e.Segment.PieceId == first.Segment.PieceId && e.Segment.PieceOrigin == first.Segment.PieceOrigin
                && e.Segment.PieceHeading == first.Segment.PieceHeading)
                && catalog.Any(p => p.Id == first.Segment.PieceId && p.SupportsRates(loose, packed));
        }

        if (users.Values.Any(e => !catalog.Any(p => p.Id == e.Segment.PieceId && p.SweptLocalCells.Count == 1 &&
                p.ExitLocalOffset.ManhattanDistanceTo(GridCoord3D.Zero) == 1))) return false;
        bool connectsVertically = users.Values.Any(e => e.Segment.IncomingDirection.IsVertical() || e.Segment.OutgoingDirection.IsVertical());
        junction = catalog
            .Where(p => p.IsSingleCellJunction && p.ChannelId == first.ChannelId
                && (!connectsVertically || p.AllowsTurns)
                && (!splits || p.IsSplitter) && (!merges || p.IsMerger) && (!splits || !mixed || p.IsFilter)
                && p.SupportsRates(loose, packed))
            .MinBy(p => p.RoutingCost);
        return junction is not null;
    }

    /// <summary>
    /// Verifica sem alterar o mapa global se uma rota candidata causaria conflito em alguma célula ocupada.
    /// </summary>
    /// <summary>
    /// Reconstrói o mapa de nós divisores RoundRobin já ancorados pelas nets irmãs roteadas no mesmo grupo,
    /// permitindo compartilhamento exato de troncos e saídas balanceadas em árvores multi-nível (1→2, 1→4, 1→8...).
    /// </summary>
    private static (Dictionary<string, AssignedSplitterNode> Nodes, HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)> UsedSplitters)
        CollectAssignedSplitterNodes(
            IReadOnlyDictionary<string, TransportRoute> routedContext,
            IReadOnlyDictionary<string, RoundRobinFanoutGuide.NetSplitPlan> splitPlans,
            IReadOnlyDictionary<string, TransportPieceDef> pieceLookup,
            string groupKey,
            string excludeNetId)
    {
        var nodes = new Dictionary<string, AssignedSplitterNode>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();

        foreach (var (netId, route) in routedContext)
        {
            if (string.Equals(netId, excludeNetId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!splitPlans.TryGetValue(netId, out var plan) ||
                !string.Equals(plan.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase))
                continue;

            int depth = 0;
            (string Id, GridCoord3D Origin, Direction3D Heading)? lastInst = null;
            foreach (var seg in route.Cells)
            {
                if (depth >= plan.RequiredDepth) break;
                if (seg.PieceId is null || !seg.PieceOrigin.HasValue || !seg.PieceHeading.HasValue || !seg.OutputIndex.HasValue)
                    continue;
                if (!pieceLookup.TryGetValue(seg.PieceId, out var piece) ||
                    piece.Connections is not { HasUniformEqualSplit: true })
                    continue;

                var inst = (seg.PieceId, seg.PieceOrigin.Value, seg.PieceHeading.Value);
                if (lastInst == inst) continue;
                lastInst = inst;

                int[] ord = TransportTopology.OrderTransportOutputs(
                    new FactoryLayout(BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, GridCoord3D.One)), new Grid2DRuleset()),
                    piece, inst.Item3).ToArray();
                int slot = GetBranchSlot(piece, seg.OutputIndex.Value, ord);
                int baseOut = (slot - plan.BranchDigits[depth] + plan.Arity) % plan.Arity;
                nodes.TryAdd(plan.NodeKeyAt(depth), new AssignedSplitterNode(
                    inst.PieceId, inst.Item2, inst.Item3, baseOut, seg.PieceEntryCell, seg.PieceEntryDirection));
                used.Add(inst);
                depth++;
            }
        }

        return (nodes, used);
    }

    private static int GetBranchSlot(TransportPieceDef piece, int outputIndex, int[] orderedOutputs)
    {
        if (outputIndex < 0) return -1;
        var conn = piece.Connections!;
        if (conn.Distribution == OutputDistribution.RoundRobinByFace)
        {
            var seenFaces = new List<Direction3D>(conn.Outputs.Count);
            for (int i = 0; i < orderedOutputs.Length; i++)
            {
                var f = conn.Outputs[orderedOutputs[i]].Face;
                if (!seenFaces.Contains(f)) seenFaces.Add(f);
            }
            return seenFaces.IndexOf(conn.Outputs[outputIndex].Face);
        }
        return outputIndex;
    }

    private static bool WouldRouteIntroduceConflict(
        TransportRoute route,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        RoutingOptions opt)
    {
        var rrIds = ActiveRoundRobinPieceIds.Value;
        int rrDepthBefore = 0;
        (string Id, GridCoord3D Origin, Direction3D Heading)? activeRr = null;

        foreach (var seg in route.Cells)
        {
            if (seg.Kind == TransportSegmentKind.MachineBypass) continue;
            bool segIsRr = rrIds is not null && seg.PieceId is not null && seg.PieceOrigin.HasValue && seg.PieceHeading.HasValue &&
                rrIds.Contains(seg.PieceId);
            if (segIsRr)
            {
                var inst = (seg.PieceId!, seg.PieceOrigin!.Value, seg.PieceHeading!.Value);
                if (activeRr is not null && activeRr.Value != inst)
                    rrDepthBefore++;
                activeRr = inst;
            }
            else if (activeRr is not null)
            {
                rrDepthBefore++;
                activeRr = null;
            }

            if (!cellOccupancy.TryGetValue(seg.Cell, out var existing) || existing.Count == 0) continue;

            var trial = new Dictionary<string, NetOccupancyEntry>(existing, StringComparer.OrdinalIgnoreCase)
            {
                [route.NetId] = new NetOccupancyEntry(
                    route.NetId, route.ItemId, route.ChannelId, route.VolumeRate(seg),
                    (seg.UnitsPerVolume ?? route.SourceUnitsPerVolume) > 1, seg, rrDepthBefore)
            };
            if (IsCellCongested(trial, opt))
                return true;
        }
        return false;
    }

    private static int CountCongestedCells(Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy, RoutingOptions opt)
    {
        int count = 0;
        foreach (var users in cellOccupancy.Values)
            if (IsCellCongested(users, opt)) count++;
        return count;
    }

    private static void RegisterRouteOccupancy(TransportRoute route, Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy)
    {
        var rrIds = ActiveRoundRobinPieceIds.Value;
        int rrDepthBefore = 0;
        (string Id, GridCoord3D Origin, Direction3D Heading)? activeRr = null;

        foreach (var seg in route.Cells)
        {
            if (seg.Kind == TransportSegmentKind.MachineBypass) continue;
            bool segIsRr = rrIds is not null && seg.PieceId is not null && seg.PieceOrigin.HasValue && seg.PieceHeading.HasValue &&
                rrIds.Contains(seg.PieceId);
            if (segIsRr)
            {
                var inst = (seg.PieceId!, seg.PieceOrigin!.Value, seg.PieceHeading!.Value);
                if (activeRr is not null && activeRr.Value != inst)
                    rrDepthBefore++;
                activeRr = inst;
            }
            else if (activeRr is not null)
            {
                rrDepthBefore++;
                activeRr = null;
            }

            if (!cellOccupancy.TryGetValue(seg.Cell, out var map))
            {
                map = new Dictionary<string, NetOccupancyEntry>(StringComparer.OrdinalIgnoreCase);
                cellOccupancy[seg.Cell] = map;
            }
            map[route.NetId] = new NetOccupancyEntry(route.NetId, route.ItemId, route.ChannelId, route.VolumeRate(seg),
                (seg.UnitsPerVolume ?? route.SourceUnitsPerVolume) > 1, seg, rrDepthBefore);
        }
    }

    private static void UnregisterRouteOccupancy(TransportRoute route, Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy)
    {
        foreach (var seg in route.Cells)
        {
            if (cellOccupancy.TryGetValue(seg.Cell, out var map))
            {
                map.Remove(route.NetId);
                if (map.Count == 0) cellOccupancy.Remove(seg.Cell);
            }
        }
    }

    private static TransportRoute ReconstructRoute(
        RouteNetRequest net,
        SearchState goalState,
        Dictionary<SearchState, TransitionStep> cameFrom,
        double totalCost)
    {
        var steps = new List<(TransitionStep Step, int UnitsPerVolume)>();
        var cursor = goalState;
        while (cameFrom.TryGetValue(cursor, out var step))
        {
            steps.Add((step, cursor.UnitsPerVolume));
            cursor = step.PrevState;
        }
        steps.Reverse();

        var finalExitDir = net.TargetPort.WorldFace.Opposite();
        var cells = new List<TransportCell>();

        for (int i = 0; i < steps.Count; i++)
        {
            var (step, unitsPerVolume) = steps[i];
            var nextOutDir = i + 1 < steps.Count ? steps[i + 1].Step.MoveDirection : finalExitDir;
            GridCoord3D origin = step.PieceOrigin ?? (step.SegmentKind == TransportSegmentKind.TeleportJump ? step.SweptCells[0] : step.SweptCells[^1]);
            for (int cIdx = 0; cIdx < step.SweptCells.Count; cIdx++)
            {
                var outDir = cIdx == step.SweptCells.Count - 1 && step.SegmentKind != TransportSegmentKind.MachineBypass ? nextOutDir : step.MoveDirection;
                var kind = !step.OutputIndex.HasValue && step.SegmentKind == TransportSegmentKind.BeltOrPipe && step.MoveDirection != outDir
                    ? TransportSegmentKind.Turn : step.SegmentKind;
                cells.Add(new TransportCell(step.SweptCells[cIdx], step.MoveDirection, outDir, net.Channel, kind, step.PieceId,
                    net.CustomChannelId, origin, step.ObjectCount, step.PieceHeading,
                    step.OutputIndex, step.EntryCell, step.EntryDirection, step.MachineEntryPortId, step.MachineExitPortId,
                    unitsPerVolume == net.SourceUnitsPerVolume ? null : unitsPerVolume));
            }
        }

        return new TransportRoute(
            net.NetId, net.ItemId, net.Channel, net.RequiredRatePerSecond,
            net.SourcePort, net.TargetPort, cells, totalCost, customChannelId: net.CustomChannelId, package: net.Package);
    }

    private static void ExpandTeleporters(
        FactoryLayout layout,
        RouteNetRequest net,
        RoutingOptions opt,
        List<TransportPieceDef> teleporters,
        SearchState current,
        double currentG,
        List<GoalTarget> validGoals,
        Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy,
        Dictionary<GridCoord3D, double> historyPenalty,
        double presentFactor,
        PriorityQueue<SearchState, double> openSet,
        Dictionary<SearchState, double> gScore,
        Dictionary<SearchState, TransitionStep> cameFrom,
        HashSet<SearchState> closed,
        NavGrid? navGrid = null,
        Dictionary<string, RoundRobinFanoutGuide.NetSplitPlan>? splitPlans = null,
        bool channelHasFilter = false)
    {
        double volumeRate = net.VolumeRate(current.UnitsPerVolume);
        if (volumeRate > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9) return;

        var entryCell = current.Cell.Step(current.IncomingDir);
        if (current.MustTurn || !IsCellNavigable(layout, entryCell, navGrid)) return;

        double entryCongestion = ComputeCellCongestionCost(
            entryCell, net, volumeRate, current.UnitsPerVolume > 1,
            null, null, null, null, false, isFreefall: false,
            cellOccupancy, historyPenalty, presentFactor, opt, out _, candidatePreSplitDepth: current.SplitterDepth,
            splitPlans: splitPlans, channelHasFilter: channelHasFilter);

        foreach (var g in validGoals)
        {
            if (entryCell == g.Cell) continue;
            var nextState = new SearchState(g.Cell, g.ExitDir, UnitsPerVolume: current.UnitsPerVolume, SplitterDepth: current.SplitterDepth);
            if (closed.Contains(nextState)) continue;

            double goalCongestion = ComputeCellCongestionCost(
                g.Cell, net, volumeRate, current.UnitsPerVolume > 1,
                null, null, null, null, false, isFreefall: false,
                cellOccupancy, historyPenalty, presentFactor, opt, out _, candidatePreSplitDepth: current.SplitterDepth,
                splitPlans: splitPlans, channelHasFilter: channelHasFilter);

            for (int i = 0; i < teleporters.Count; i++)
            {
                var tp = teleporters[i];
                if (!tp.SupportsRates(current.UnitsPerVolume == 1 ? volumeRate : 0, current.UnitsPerVolume > 1 ? volumeRate : 0)) continue;
                double moveCost = tp.RoutingCost + tp.ObjectCount * opt.ObjectCapPenaltyWeight;
                double tentativeG = currentG + moveCost + entryCongestion + goalCongestion;

                if (!gScore.TryGetValue(nextState, out var knownG) || tentativeG < knownG - 1e-11)
                {
                    gScore[nextState] = tentativeG;
                    cameFrom[nextState] = new TransitionStep(current, new[] { entryCell, g.Cell }, g.ExitDir, TransportSegmentKind.TeleportJump, tp.Id, tp.ObjectCount);
                    openSet.Enqueue(nextState, tentativeG);
                }
            }
        }
    }
}
