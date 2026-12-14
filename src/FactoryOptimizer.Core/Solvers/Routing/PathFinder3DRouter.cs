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
    private static volatile IReadOnlyDictionary<string, string> _lastGlobalDiag = new Dictionary<string, string>();
    public static IReadOnlyDictionary<string, string> LastNetDiagnostics =>
        LastDiagStore.Value ?? _lastGlobalDiag;

    private readonly record struct SearchState(
        GridCoord3D Cell, Direction3D IncomingDir, bool CanTurn = false, bool MustTurn = false, bool HorizontalTurnsOnly = false,
        int UnitsPerVolume = 1,
        int? MaxDropSightHeight = null,
        bool PassedSplitter = false)
    {
        public bool CanExitTowards(Direction3D direction) => direction == IncomingDir
            ? !MustTurn
            : CanTurn && direction != IncomingDir.Opposite() && (!HorizontalTurnsOnly || !direction.IsVertical());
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
        TransportCell Segment);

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
        GridCoord3D[] StepRel);

    private sealed class PreparedInputEntry
    {
        public readonly TransportPieceDef Piece;
        public readonly Direction3D Heading;
        public readonly GridCoord3D InputRel;
        public readonly GridCoord3D[] SweptRel;
        public readonly PreparedOutput[] Outputs;
        public readonly bool IsFirstCompat;
        public readonly bool HorizTurnsOnly;
        public readonly bool IsAirSegment;
        public readonly int StackSize;

        public PreparedInputEntry(
            TransportPieceDef piece, Direction3D heading, GridCoord3D inputRel,
            GridCoord3D[] sweptRel, PreparedOutput[] outputs,
            bool isFirstCompat, bool horizTurnsOnly, bool isAirSegment, int stackSize)
        {
            Piece = piece; Heading = heading; InputRel = inputRel;
            SweptRel = sweptRel; Outputs = outputs;
            IsFirstCompat = isFirstCompat; HorizTurnsOnly = horizTurnsOnly;
            IsAirSegment = isAirSegment; StackSize = stackSize;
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

    private static List<PreparedInputEntry>?[] BuildPreparedConfiguredPieces(
        FactoryLayout layout, List<TransportPieceDef> activePieces)
    {
        var allowedDirections = layout.Ruleset.GetAllowedTransportDirections();
        var byDir = new List<PreparedInputEntry>?[6];
        for (int pi = 0; pi < activePieces.Count; pi++)
        {
            var piece = activePieces[pi];
            if (piece.Connections is not { } settings) continue;
            var headings = piece.AllowedHeadings.Count > 0 ? piece.AllowedHeadings : HorizontalHeadings;
            bool isFirstCompat = settings.Distribution == OutputDistribution.FirstCompatible;
            bool horizTurnsOnly = piece.IsJunctionOnly && !piece.AllowsTurns;
            bool isAirSegment = piece.SegmentKind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc;

            foreach (var heading in headings)
            {
                var sweptRel = piece.ProjectSweptCells(GridCoord3D.Zero, heading).ToArray();
                var orderedOutIdx = TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray();
                var outList = new List<PreparedOutput>(orderedOutIdx.Length);
                for (int rank = 0; rank < orderedOutIdx.Length; rank++)
                {
                    int index = orderedOutIdx[rank];
                    var port = settings.Outputs[index];
                    var outDir = TransportPieceDef.OrientFace(port.Face, heading);
                    if (!allowedDirections.Contains(outDir)) continue;
                    var outRel = TransportPieceDef.OrientOffset(port.Cell, heading);
                    var stepRelList = new List<GridCoord3D>(sweptRel.Length + 1);
                    for (int si = 0; si < sweptRel.Length; si++)
                        if (sweptRel[si] != outRel) stepRelList.Add(sweptRel[si]);
                    stepRelList.Add(outRel);
                    outList.Add(new PreparedOutput(rank, index, outDir, outRel, port.MaxDropSightHeight, stepRelList.ToArray()));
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
                    bucket.Add(new PreparedInputEntry(piece, heading, inputRel, sweptRel, outputsArr,
                        isFirstCompat, horizTurnsOnly, isAirSegment, piece.StackSize));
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
        _lastGlobalDiag = diag;

        OptimizationRunContext.ThrowIfCancellationRequested();
        var swRoute = System.Diagnostics.Stopwatch.StartNew();
        var opt = options ?? new RoutingOptions();
        ActiveSourceNeighbors.Value = null;
        if (nets.Count == 0)
            return new RoutingResult(0, 0, Array.Empty<TransportRoute>(), Array.Empty<string>());
        ActiveNavGrid.Value = TryCreateNavGrid(layout);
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
            foreach (var entry in grp)
            {
                var gn = entry.Net;
                var tids = layout.GetPlaceableIdsAt(gn.TargetPort.WorldCell);
                if (tids.Count > 0) distinctOwners.Add(tids[0]);
                else if (layout.Space.FixedAnchors.FirstOrDefault(a => a.Bounds.Contains(gn.TargetPort.WorldCell)) is { } anc) distinctOwners.Add("A:" + anc.InstanceId);
                else distinctOwners.Add(gn.TargetPort.WorldCell.ToString());
            }
            if (distinctOwners.Count >= 2)
                fanoutMap[grp.Key] = (grp.Sum(x => x.Net.RequiredRatePerSecond), distinctOwners.Count);
        }
        ActiveFanoutGroups.Value = fanoutMap.Count > 0 ? fanoutMap : null;

        // Pass 1 sequencial com aborto imediato em falha estatica ou congestao irreversivel
        int pass1ConflictCap = System.Math.Max(36, orderedNets.Count);
        for (int ni = 0; ni < orderedNets.Count; ni++)
        {
            OptimizationRunContext.EnforceResourceGuard(allowGc: false);
            var net = orderedNets[ni];
            var route = RouteSingleNet(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag);
            if (route is null)
            {
                failedIds.Add(net.NetId);
                bool staticNow = diag.TryGetValue(net.NetId, out var dNow) && IsStaticUnroutableDiag(dNow);
                if (staticNow || failedIds.Count > 4)
                {
                    for (int ri = ni + 1; ri < orderedNets.Count; ri++)
                        failedIds.Add(orderedNets[ri].NetId);
                    OptimizationRunContext.Log($"FASTFAIL_ABORTED_PASS1 at={ni + 1}/{orderedNets.Count} static={staticNow} failed={failedIds.Count} ({swRoute.ElapsedMilliseconds}ms)");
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
                    if (curConf > pass1ConflictCap || (failedIds.Count > 0 && curConf > 24))
                    {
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
        bool pass1ExcessiveCongestion = failedIds.Count > 4
            || pass1Conflicts > System.Math.Max(36, orderedNets.Count)
            || (failedIds.Count > 0 && pass1Conflicts > 24);
        if (!pass1StaticFail && !pass1ExcessiveCongestion && (failedIds.Count > 0 || pass1Conflicts > 0))
        {
            var portfolioOrders = new List<List<RouteNetRequest>>(4);
            if (failedIds.Count > 0)
            {
                portfolioOrders.Add(orderedNets
                    .OrderByDescending(n => failedIds.Contains(n.NetId))
                    .ThenBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenBy(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)
                    .ToList());
            }
            if (runCtrl is not null && runCtrl.GetEffectiveWorkerTarget() > 1 && orderedNets.Count <= 48 && swRoute.ElapsedMilliseconds < 4000)
            {
                portfolioOrders.Add(orderedNets
                    .OrderBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenByDescending(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)
                    .ToList());
                portfolioOrders.Add(orderedNets
                    .OrderBy(n => n.RequiredRatePerSecond)
                    .ThenBy(n => n.SourcePort.WorldCell.Y)
                    .ThenBy(n => n.SourcePort.WorldCell.ManhattanDistanceTo(n.TargetPort.WorldCell))
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)
                    .ToList());
                portfolioOrders.Add(orderedNets
                    .OrderBy(n => n.TargetPort.WorldCell.ManhattanDistanceTo(n.SourcePort.WorldCell))
                    .ThenByDescending(n => n.SourcePort.WorldCell.Y)
                    .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)
                    .ToList());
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
                        var route = RouteSingleNet(layout, net, opt, rOcc, rHist, presentFactor, portLookup, pieceLookup, machinePriorityGuards, rDiag);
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
        bool hasExcessivePass1Failures = failedIds.Count > 4
            || conflicts > System.Math.Max(36, orderedNets.Count)
            || (failedIds.Count > 0 && conflicts > 24);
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

            if (collectiveRipUp)
            {
                foreach (var netId in congestedNetIds)
                {
                    if (routedMap.TryGetValue(netId, out var oldRoute))
                        UnregisterRouteOccupancy(oldRoute, cellOccupancy);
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

            var toReroute = passNets.Where(n => congestedNetIds.Contains(n.NetId)).ToList();
            foreach (var net in toReroute)
            {
                OptimizationRunContext.EnforceResourceGuard(allowGc: false);
                if (!collectiveRipUp && routedMap.TryGetValue(net.NetId, out var oldRoute))
                    UnregisterRouteOccupancy(oldRoute, cellOccupancy);

                var newRoute = RouteSingleNet(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag);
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
            else if (++stagnantIterations >= (conflicts <= 2 ? 5 : 3) || (stagnantIterations >= 2 && swRoute.ElapsedMilliseconds > 12000))
            {
                break;
            }
            if (iterations >= 10 && conflicts > 12)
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

                foreach (var netId in toReroute)
                {
                    UnregisterRouteOccupancy(routedMap[netId], cellOccupancy);
                    routedMap.Remove(netId);
                    failedIds.Remove(netId);
                    diag.Remove(netId);
                }

                foreach (var netId in toReroute.OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
                {
                    var net = netByIdRepair[netId];
                    var repaired = RouteSingleNet(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, forbiddenInstances);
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
            ActiveNavGrid.Value = null;
            ActiveFanoutGroups.Value = null;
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
        HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? forbiddenInstances = null)
    {
OptimizationRunContext.ThrowIfCancellationRequested();
        OptimizationRunContext.SetPhase($"Roteando {net.NetId} ({net.ItemId})...");
        if (net.SourcePortOptions is not { Count: > 0 } ports)
            return FindRouteFromSource(layout, net, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, forbiddenInstances);

        var catalog = opt.TransportPieces ?? Array.Empty<TransportPieceDef>();
        var selected = TransportTopology.FirstConnectedOutput(layout, ports, net, catalog, cell =>
            cellOccupancy.TryGetValue(cell, out var entries) ? entries.Values.Select(entry => entry.Segment) : [], portLookup, pieceLookup);
        foreach (var source in selected.HasValue ? [selected.Value] : ports)
        {
            var route = FindRouteFromSource(layout, net with { SourcePort = source }, opt, cellOccupancy, historyPenalty, presentFactor, portLookup, pieceLookup, machinePriorityGuards, diag, forbiddenInstances);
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
        HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? forbiddenInstances = null)
    {
        var tags = net.ItemTags ?? TagSet.Empty;
        if (!net.SourcePort.Definition.AllowsItem(PortDirection.Output, net.EffectiveChannelId, net.ItemId, tags) ||
            net.RequiredRatePerSecond > net.SourcePort.Definition.MaxRatePerSecond + 1e-9)
        {
            diag[net.NetId] = $"SOURCE_REJECT_OR_RATE(rate={net.RequiredRatePerSecond:0.##})";
            return null;
        }
        if (TransportTopology.IsSourceBlocked(layout, net.SourcePort, cell => cellOccupancy.TryGetValue(cell, out var users)
            ? users.Values.Select(entry => entry.Segment) : Array.Empty<TransportCell>(), evaluatingCandidate: true))
        {
            diag[net.NetId] = $"SOURCE_BLOCKED_BY_RULE({net.SourcePort.WorldCell})";
            return null;
        }

        bool sourceRequiresAdjacentInput = FactoryRuleEvaluator.SourceRequiresAdjacentInput(layout, net.SourcePort);

        var candidateTargets = (net.TargetPortOptions is { Count: > 0 } ? net.TargetPortOptions : [net.TargetPort])
            .Where(tp => tp.Definition.AllowsItem(PortDirection.Input, net.EffectiveChannelId, net.ItemId, tags))
            .Distinct()
            .ToList();
        if (candidateTargets.Count == 0)
        {
            diag[net.NetId] = "NO_COMPAT_TARGET_PORT";
            return null;
        }

        if (opt.AllowDirectCoupling)
        {
            foreach (var tp in candidateTargets)
            {
                if (net.SourcePort.IsDirectlyConnectedTo(tp) && net.RequiredRatePerSecond <= tp.Definition.MaxRatePerSecond + 1e-9)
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
            .Where(passage => passage.AcceptsItem(net.EffectiveChannelId, net.ItemId, tags))
            .GroupBy(passage => passage.Input)
            .SelectMany(group =>
            {
                var selected = group.First().Prioritized
                    ? TransportTopology.FirstConnectedOutput(layout, group.Select(passage => passage.Output), net, transportCatalog,
                        cell => cellOccupancy.TryGetValue(cell, out var entries) ? entries.Values.Select(entry => entry.Segment) : [], portLookup, pieceLookup)
                    : null;
                return group.Where(passage => !selected.HasValue || passage.Output == selected.Value);
            })
            .ToLookup(passage => passage.Input.ExternalNeighborCell);

        var validGoals = new List<GoalTarget>();
        foreach (var tp in candidateTargets)
        {
            var gCell = tp.ExternalNeighborCell;
            var gDir = tp.WorldFace.Opposite();
            bool navigable = IsCellNavigable(layout, gCell) || (opt.AllowDirectCoupling &&
                passages.SelectMany(g => g).Any(p => p.Output.WorldCell == gCell && p.Output.WorldFace == gDir));
            if (navigable)
                validGoals.Add(new GoalTarget(tp, gCell, gDir));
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
            p.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 }
            || p.StackSize > 1
            || p.TakeUnitsPerVolume > 0;

        static bool IsBulkyRampPiece(TransportPieceDef p) =>
            p.SegmentKind is TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown
            && p.Connections is not null && p.SweptLocalCells.Count >= 6;

        bool hasHeavyContainer = allActivePieces.Any(IsHeavyContainerPiece);
        bool hasBulkyRamp = allActivePieces.Any(IsBulkyRampPiece);

        bool requireRoundRobinSplit = false;
        double fanoutTotalRate = net.RequiredRatePerSecond;
        string? srcOwnerId = layout.GetPlaceableIdsAt(net.SourcePort.WorldCell).FirstOrDefault();
        if (srcOwnerId is not null &&
            ActiveFanoutGroups.Value is { } fg &&
            fg.TryGetValue((srcOwnerId, net.ItemId.ToLowerInvariant()), out var fInfo) &&
            fInfo.TargetCount >= 2 && !allActivePieces.Any(p => p.IsSingleCellJunction))
        {
            bool hasEligibleRr = allActivePieces.Any(p =>
                p.Connections is { Distribution: OutputDistribution.RoundRobin } rrConn &&
                rrConn.Outputs.Count >= fInfo.TargetCount &&
                (p.SupportsRates(fInfo.TotalRate, 0) || (p.StackSize > 1 && p.SupportsRates(0, fInfo.TotalRate / p.StackSize))));
            if (hasEligibleRr)
            {
                requireRoundRobinSplit = true;
                fanoutTotalRate = fInfo.TotalRate;
            }
        }

        if (requireRoundRobinSplit)
        {
            var splitPieces = (!needsUpward && hasBulkyRamp)
                ? allActivePieces.Where(p => !IsBulkyRampPiece(p)).ToList()
                : allActivePieces;
            var splitRoute = RunAStar(splitPieces, requireSplit: true);
            if (splitRoute is not null)
                return splitRoute;
            if (passages.Count == 0)
                return null;
        }

        bool triedUsableSimple = false;
        if (!needsUpward && net.SourceUnitsPerVolume == 1 && (hasHeavyContainer || hasBulkyRamp))
        {
            var simplePieces = allActivePieces.Where(p => !IsHeavyContainerPiece(p) && !IsBulkyRampPiece(p)).ToList();
            bool hasUsableSimple = simplePieces.Any(p =>
                p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc) &&
                p.SupportsRates(net.RequiredRatePerSecond, 0));
            if (hasUsableSimple)
            {
                triedUsableSimple = true;
                var simpleRoute = RunAStar(simplePieces, requireSplit: false);
                if (simpleRoute is not null)
                    return simpleRoute;
                if (diag.TryGetValue(net.NetId, out var sDiag) && IsStaticUnroutableDiag(sDiag))
                    return null;
            }
        }

        if (net.SourceUnitsPerVolume == 1 && hasHeavyContainer && (needsUpward || (hasBulkyRamp && presentFactor <= opt.BaseCongestionPenalty + 1e-6)))
        {
            var noContainerPieces = allActivePieces.Where(p => !IsHeavyContainerPiece(p)).ToList();
            bool hasUsable = noContainerPieces.Any(p =>
                p.SegmentKind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc) &&
                p.SupportsRates(net.RequiredRatePerSecond, 0));
            if (hasUsable)
            {
                var rampRoute = RunAStar(noContainerPieces, requireSplit: false);
                if (rampRoute is not null)
                    return rampRoute;
                if (triedUsableSimple && !needsUpward)
                    return null;
            }
        }

        if (triedUsableSimple && !needsUpward && !requireRoundRobinSplit)
            return null;

        return RunAStar(allActivePieces, requireSplit: false);

        TransportRoute? RunAStar(List<TransportPieceDef> activePieces, bool requireSplit)
        {
        bool hasUpwardPiece = activePieces.Any(p =>
            p.ExitLocalOffset.Y > 0 ||
            p.SweptLocalCells.Any(c => c.Y > 0) ||
            (p.Connections is { } pc && pc.Outputs.Any(o => o.Cell.Y > 0 || o.Face == Direction3D.Up)));
        if (needsUpward && !hasUpwardPiece && teleporterPieces.Count == 0 && passages.Count == 0)
        {
            diag[net.NetId] = $"GOAL_ABOVE_WITHOUT_UPWARD(srcY={startCell.Y}->minGoalY={goalCells.Min(g => g.Y)})";
            return null;
        }
        var allowedFlatLayers = (canUseFreefall && (!hasUpwardPiece || !needsUpward) && activePieces.Any(p => p.Connections is not null))
            ? new HashSet<int>((needsUpward ? goalCells : goalCells.Where(g => g.Y <= startCell.Y)).Select(g => g.Y).Append(layout.Space.OverallBounds.Min.Y).Append(layout.Space.OverallBounds.Min.Y + 1).Append(startCell.Y).Concat(requireSplit ? new[] { startCell.Y + 1 } : Array.Empty<int>()).Concat(layout.Space.Platforms.Select(p => p.FloorY)))
            : null;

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

        HashSet<GridCoord3D>? verticalFirstCompatGuards = null;
        if (layout.Ruleset.SupportsFreefall && cellOccupancy.Count > 0)
        {
            foreach (var (occCell, occUsers) in cellOccupancy)
            {
                if (occCell.Y <= layout.Space.OverallBounds.Min.Y) continue;
                foreach (var u in occUsers.Values)
                {
                    if (!u.Segment.OutputIndex.HasValue || u.Segment.PieceId is null || !u.Segment.PieceOrigin.HasValue || !u.Segment.PieceHeading.HasValue)
                        continue;
                    if (!pieceLookup.TryGetValue(u.Segment.PieceId, out var adjPiece) ||
                        adjPiece.Connections is not { Distribution: OutputDistribution.FirstCompatible } adjConn)
                        continue;

                    foreach (int hiIdx in TransportTopology.OrderTransportOutputs(layout, adjPiece, u.Segment.PieceHeading.Value))
                    {
                        if (hiIdx == u.Segment.OutputIndex.Value) break;
                        var hiOut = adjConn.Outputs[hiIdx];
                        if (hiOut.MaxDropSightHeight is not int hiSight || hiSight <= 0) continue;
                        var hiCell = u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(hiOut.Cell, u.Segment.PieceHeading.Value);
                        if (hiCell != occCell) continue;
                        var hiFace = TransportPieceDef.OrientFace(hiOut.Face, u.Segment.PieceHeading.Value);
                        if (hiFace == Direction3D.Up) continue;
                        var airCell = hiCell.Step(hiFace);
                        if (!IsCellNavigable(layout, airCell)) continue;
                        if (cellOccupancy.TryGetValue(airCell, out var au0) && au0.Values.Any(x => x.Segment.PieceId is not null))
                            continue;

                        for (int dy = 1; dy <= hiSight; dy++)
                        {
                            var dropCell = new GridCoord3D(airCell.X, airCell.Y - dy, airCell.Z);
                            if (!IsCellNavigable(layout, dropCell)) break;
                            verticalFirstCompatGuards ??= new HashSet<GridCoord3D>();
                            verticalFirstCompatGuards.Add(dropCell);
                            if (cellOccupancy.TryGetValue(dropCell, out var du) && du.Values.Any(x => x.Segment.PieceId is not null))
                                break;
                        }
                    }
                }
            }
        }

        bool hasBlockTransferRules = layout.Physics.FactoryRules is { Count: > 0 } fr &&
            fr.Any(r => r.Effect == FactoryRuleEffect.BlockTransfer);
        var navGrid = ActiveNavGrid.Value;
        var preparedByDir = activePieces.Any(p => p.Connections is not null)
            ? BuildPreparedConfiguredPieces(layout, activePieces)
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
                        ep.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 })
                    {
                        hasNearbySiblingRr = true;
                        break;
                    }
                }
                if (hasNearbySiblingRr) break;
            }
        }

        var openSet = new PriorityQueue<SearchState, double>();
        var gScore = new Dictionary<SearchState, double>();
        var cameFrom = new Dictionary<SearchState, TransitionStep>();
        var closed = new HashSet<SearchState>();

        var startState = new SearchState(net.SourcePort.WorldCell, initialDir, UnitsPerVolume: net.SourceUnitsPerVolume, MaxDropSightHeight: net.SourcePort.Definition.MaxDropSightHeight);
        gScore[startState] = 0;
        openSet.Enqueue(startState, ComputeMinHeuristic(startCell, goalCells, hHoriz, hUp, hDown, teleCapH));

        int expansions = 0; var swNet = System.Diagnostics.Stopwatch.StartNew();

        while (openSet.Count > 0 && expansions < opt.MaxNodeExpansionsPerNet)
        {
            if ((expansions & 511) == 0) OptimizationRunContext.EnforceResourceGuard(allowGc: false);
            var current = openSet.Dequeue();
            if (!closed.Add(current)) continue;

            if ((!requireSplit || current.PassedSplitter) && goalsByCell.Contains(current.Cell))
            {
                double arrivedVolRate = net.VolumeRate(current.UnitsPerVolume);
                foreach (var g in goalsByCell[current.Cell])
                {
                    if (current.CanExitTowards(g.ExitDir) && arrivedVolRate <= g.Port.Definition.MaxRatePerSecond + 1e-9 && !(current.IncomingDir == Direction3D.Down && current.MaxDropSightHeight is int remDropSight && current.Cell.Y - g.Port.WorldCell.Y > remDropSight))
                    {
                        if (swNet.ElapsedMilliseconds >= 2000)
                            OptimizationRunContext.Log($"SLOW_NET {net.NetId}({net.ItemId}) ok=True exp={expansions} closed={closed.Count} goals={goalCells.Length} pf={presentFactor:0.#} ({swNet.ElapsedMilliseconds}ms)");
                        return ReconstructRoute(net with { TargetPort = g.Port }, current, cameFrom, gScore[current]);
                    }
                }
            }

            expansions++;
            double currentG = gScore[current];

            foreach (var passage in passages[current.Cell])
            {
                if (!passage.SupportsRate(net.VolumeRate(current.UnitsPerVolume))) continue;
                var entryDirection = passage.Input.WorldFace.Opposite();
                if (!current.CanExitTowards(entryDirection) || (current == startState && !opt.AllowDirectCoupling)) continue;
                var next = new SearchState(passage.Output.WorldCell, passage.Output.WorldFace, UnitsPerVolume: current.UnitsPerVolume, MaxDropSightHeight: passage.Output.Definition.MaxDropSightHeight, PassedSplitter: current.PassedSplitter);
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
                    requireSplit, fanoutTotalRate, hasNearbySiblingRr);
            }

            if (canUseFreefall && (opt.EnableBallisticArcs || (opt.AllowBackboardFreefall && !hasRegisteredDropPiece))
                && current.Cell.Y > layout.Space.OverallBounds.Min.Y
                && !(current == startState && sourceRequiresAdjacentInput))
            {
                ExpandBallisticAndGravityDrops(
                    layout, net, opt, current, currentG, validGoals, goalsByCell, goalCells,
                    hHoriz, hUp, hDown, teleCapH, cellOccupancy, historyPenalty, presentFactor,
                    openSet, gScore, cameFrom, closed,
                    isAtSourcePort: current == startState,
                    allowGenericVerticalDrop: opt.AllowBackboardFreefall && !hasRegisteredDropPiece);
            }

            if (teleporterPieces.Count > 0)
            {
                ExpandTeleporters(
                    layout, net, opt, teleporterPieces, current, currentG, validGoals,
                    cellOccupancy, historyPenalty, presentFactor,
                    openSet, gScore, cameFrom, closed);
            }
        }

        diag[net.NetId] = expansions >= opt.MaxNodeExpansionsPerNet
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
            if (TransportTopology.IsSourceBlocked(layout, route.SourcePort, cell => occupied[cell]))
            {
                failedIds.Add(route.NetId);
                diag[route.NetId] = $"VAL_SOURCE_BLOCKED({route.SourcePort.WorldCell})";
            }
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
            bool blocked = TransportTopology.IsTransferBlocked(layout, id, origin, heading, cell => occupied[cell]);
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
                else if (settings.Distribution == OutputDistribution.FirstCompatible && !(usedRates.Count == 1 && usedRates.ContainsKey(connections[0])))
                {
                    valid = false;
                    failTag = $"VAL_FIRST_COMPAT({id}@{origin}h={heading}, used=[{string.Join(",", usedRates.Keys)}], expected={connections[0]}, conn=[{string.Join(",", connections)}])";
                }
                else if (settings.Distribution == OutputDistribution.RoundRobin)
                {
                    var byTarget = connectedTargets.GroupBy(t => t.TargetKey, StringComparer.OrdinalIgnoreCase).ToArray();
                    if (byTarget.Length > 1)
                    {
                        double totalRate = usedRates.Values.Sum();
                        bool balanced = byTarget.All(group =>
                        {
                            double expectedGroup = totalRate * group.Count() / connectedTargets.Length;
                            double actualGroup = group.Sum(t => usedRates.GetValueOrDefault(t.OutputIndex));
                            return System.Math.Abs(actualGroup - expectedGroup) <= 1e-6;
                        });
                        if (!balanced)
                        {
                            valid = false;
                            failTag = $"VAL_ROUND_ROBIN({id}@{origin}h={heading})";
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
        HashSet<SearchState> closed, HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>? forbiddenInstances = null, HashSet<GridCoord3D>? verticalFirstCompatGuards = null, bool hasBlockTransferRules = true, List<PreparedInputEntry>?[]? preparedByDir = null, NavGrid? navGrid = null, Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), int>? priorityCache = null, bool requireRoundRobinSplit = false, double fanoutTotalRate = 0.0, bool hasNearbySiblingRr = false)
    {
        var allowedDirections = layout.Ruleset.GetAllowedTransportDirections();
        bool atSourcePort = current.Cell == net.SourcePort.WorldCell;
        for (int pIdx = 0; pIdx < pieces.Count; pIdx++)
        {
            var piece = pieces[pIdx];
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
                    cellOccupancy, historyPenalty, presentFactor, openSet, gScore, cameFrom, closed);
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
                        cellOccupancy, historyPenalty, presentFactor, openSet, gScore, cameFrom, closed);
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
                if (!current.CanExitTowards(direction)) continue;

                var entry = current.Cell.Step(direction);
                if (allowedFlatLayers is not null && !allowedFlatLayers.Contains(entry.Y) &&
                    (navGrid is not null ? navGrid.IsNavigable(entry.Step(Direction3D.Down)) : IsCellNavigable(layout, entry.Step(Direction3D.Down))))
                    continue;
                if (!(navGrid is not null ? navGrid.IsNavigable(entry) : IsCellNavigable(layout, entry)))
                    continue;

                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var pe = entries[ei];
                    if (atSourcePort && sourceRequiresAdjacentInput && pe.IsAirSegment) continue;

                    var origin = entry - pe.InputRel;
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

                    if (hasBlockTransferRules && TransportTopology.IsTransferBlocked(layout, pe.Piece.Id, origin, pe.Heading, TransportAt, evaluatingCandidate: true))
                        continue;

                    int priority = -1;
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
                                if (pOut.MaxDropSightHeight is int maxH && maxH > 0 && canDropSight && pOut.OutputDir != Direction3D.Up &&
                                    nb.Y > minY && (navGrid is not null ? navGrid.IsNavigable(nb) : IsCellNavigable(layout, nb)))
                                {
                                    int limit = System.Math.Min(maxH, nb.Y - minY);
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
                            }

                            priority = mayConnect
                                ? TransportTopology.ConnectedOutputs(layout, pe.Piece, origin, pe.Heading, net, catalog, TransportAt, portLookup, pieceLookup).FirstOrDefault(-1)
                                : -1;
                            if (priorityCache is not null) priorityCache[pKey] = priority;
                        }
                    }

                    int unitsPerVolQuick = pe.StackSize > 1 ? pe.StackSize : current.UnitsPerVolume;
                    var outs = pe.Outputs;
                    for (int oi = 0; oi < outs.Length; oi++)
                    {
                        var po = outs[oi];
                        if (priority >= 0 && priority != po.OutputIndex) continue;

                        var outputCell = origin + po.OutputRel;
                        bool peIsRrSplit = pe.Piece.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 };
                        var quickState = new SearchState(outputCell, po.OutputDir, false, false,
                            HorizontalTurnsOnly: pe.HorizTurnsOnly,
                            UnitsPerVolume: unitsPerVolQuick,
                            MaxDropSightHeight: po.MaxDropSightHeight,
                            PassedSplitter: current.PassedSplitter || (requireRoundRobinSplit && peIsRrSplit));
                        if (closed.Contains(quickState)) continue;
                        if (gScore.TryGetValue(quickState, out var knownQuickG) && currentG + 0.099 >= knownQuickG) continue;

                        var sr = po.StepRel;
                        var stepCells = new List<GridCoord3D>(sr.Length);
                        for (int k = 0; k < sr.Length; k++)
                            stepCells.Add(origin + sr[k]);

                        TryEnqueuePieceTransition(layout, net, opt, pe.Piece, pieceLookup, machinePriorityGuards, higherPrioritySourcePorts,
                            current, currentG, po.OutputDir, stepCells, goalsByCell, goalCells,
                            hHoriz, hUp, hDown, teleCapH, cellOccupancy, historyPenalty, presentFactor,
                            openSet, gScore, cameFrom, closed, pe.Heading, origin, entry, direction, po.OutputIndex,
                            outputPriorityPenalty: po.Rank * 0.02, verticalFirstCompatGuards: verticalFirstCompatGuards, requireRoundRobinSplit: requireRoundRobinSplit, fanoutTotalRate: fanoutTotalRate, hasNearbySiblingRr: hasNearbySiblingRr);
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
        double outputPriorityPenalty = 0.0, HashSet<GridCoord3D>? verticalFirstCompatGuards = null, bool requireRoundRobinSplit = false, double fanoutTotalRate = 0.0, bool hasNearbySiblingRr = false)
    {
        var nextCell = swept[^1];
        bool atSource = current.Cell == net.SourcePort.WorldCell;
        if (atSource && !swept.Contains(net.SourcePort.ExternalNeighborCell)) return;

        var pieceOrigin = origin ?? current.Cell;
        var pieceHeading = heading ?? moveDir;

        // 1. Evita auto-interseção com qualquer passo anterior da mesma rota e captura de saída prioritária
        var ancCursor = current;
        var firstSc = swept[0];
        int ancDepth = 0;
        while (cameFrom.TryGetValue(ancCursor, out var ancStep) && ancDepth++ < 512)
        {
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

        if (cameFrom.TryGetValue(current, out var previous))
        {

            if (previous.OutputIndex is { } prevOutIdx &&
                previous.PieceId is { } prevPieceId &&
                previous.PieceOrigin is { } prevOrigin &&
                previous.PieceHeading is { } prevHeading &&
                pieceLookup.TryGetValue(prevPieceId, out var prevPiece) &&
                prevPiece.Connections is { Distribution: OutputDistribution.FirstCompatible } prevConn)
            {
                foreach (int hiIdx in TransportTopology.OrderTransportOutputs(layout, prevPiece, prevHeading))
                {
                    if (hiIdx == prevOutIdx) break;
                    var hiOut = prevConn.Outputs[hiIdx];
                    var hiCell = prevOrigin + TransportPieceDef.OrientOffset(hiOut.Cell, prevHeading);
                    var hiFace = TransportPieceDef.OrientFace(hiOut.Face, prevHeading);
                    var hiNeighbor = hiCell.Step(hiFace);
                    if (!swept.Contains(hiNeighbor)) continue;

                    bool wouldCapture = piece.Connections is not null
                        ? piece.AcceptsInputAt(pieceOrigin, pieceHeading, hiNeighbor, hiFace.Opposite())
                        : (entryCell ?? current.Cell.Step(moveDir)) == hiNeighbor && (entryDirection ?? moveDir) == hiFace;
                    if (wouldCapture) return;
                }
            }
            else if (requireRoundRobinSplit &&
                previous.OutputIndex is { } prevRrOutIdx &&
                previous.PieceId is { } prevRrId &&
                previous.PieceOrigin is { } prevRrOrigin &&
                previous.PieceHeading is { } prevRrHeading &&
                pieceLookup.TryGetValue(prevRrId, out var prevRrPiece) &&
                prevRrPiece.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 } prevRrConn)
            {
                for (int rrIdx = 0; rrIdx < prevRrConn.Outputs.Count; rrIdx++)
                {
                    if (rrIdx == prevRrOutIdx) continue;
                    var rrOut = prevRrConn.Outputs[rrIdx];
                    var rrCell = prevRrOrigin + TransportPieceDef.OrientOffset(rrOut.Cell, prevRrHeading);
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
                bool wouldCapture = piece.Connections is not null
                    ? piece.AcceptsInputAt(pieceOrigin, pieceHeading, hiNeighbor, hiSrc.WorldFace.Opposite())
                    : (entryCell ?? current.Cell.Step(moveDir)) == hiNeighbor && (entryDirection ?? moveDir) == hiSrc.WorldFace;
                if (wouldCapture) return;
            }
        }

        bool usesExplicitOutput = outputIndex.HasValue;
        int unitsPerVolume = piece.StackSize > 1 ? piece.StackSize : current.UnitsPerVolume;
        double volumeRate = net.VolumeRate(unitsPerVolume);
        if (volumeRate > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9 ||
            !piece.SupportsRates(unitsPerVolume == 1 ? volumeRate : 0, unitsPerVolume > 1 ? volumeRate : 0))
            return;

        bool canTurn = !usesExplicitOutput && (piece.AllowsTurns || piece.IsJunctionOnly || piece.SegmentKind is TransportSegmentKind.Turn or TransportSegmentKind.FreefallDrop);
        int? outputDropSight = outputIndex.HasValue && piece.Connections is not null
            ? piece.Connections.Outputs[outputIndex.Value].MaxDropSightHeight
            : null;
        bool isRoundRobinSplitter = piece.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 };
        if (requireRoundRobinSplit && isRoundRobinSplitter && fanoutTotalRate > 1e-9)
        {
            double grpRate = unitsPerVolume > 1 ? fanoutTotalRate / unitsPerVolume : fanoutTotalRate;
            if (!piece.SupportsRates(unitsPerVolume == 1 ? grpRate : 0, unitsPerVolume > 1 ? grpRate : 0))
                return;
        }
        bool nextPassedSplitter = current.PassedSplitter || (requireRoundRobinSplit && isRoundRobinSplitter);
        var nextState = new SearchState(nextCell, moveDir, canTurn, !usesExplicitOutput && piece.SegmentKind == TransportSegmentKind.Turn,
            HorizontalTurnsOnly: piece.IsJunctionOnly && !piece.AllowsTurns, UnitsPerVolume: unitsPerVolume,
            MaxDropSightHeight: outputDropSight, PassedSplitter: nextPassedSplitter);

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
                        if (g.AllPorts.Contains(net.SourcePort)) continue;
                        var expectedFace = c == g.TopOut.ExternalNeighborCell ? g.TopOut.WorldFace.Opposite() : Direction3D.Up;
                        if (!piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, expectedFace)) continue;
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
                        piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, Direction3D.Up) &&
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

                        if (adjConn.Distribution == OutputDistribution.FirstCompatible)
                        {
                            foreach (int hiIdx in TransportTopology.OrderTransportOutputs(layout, adjPiece, u.Segment.PieceHeading.Value))
                            {
                                if (hiIdx == u.Segment.OutputIndex.Value) break;
                                var hiOut = adjConn.Outputs[hiIdx];
                                var hiCell = u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(hiOut.Cell, u.Segment.PieceHeading.Value);
                                var hiFace = TransportPieceDef.OrientFace(hiOut.Face, u.Segment.PieceHeading.Value);
                                if (hiCell == adj && hiCell.Step(hiFace) == c &&
                                    piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, hiFace.Opposite()))
                                    return;
                            }
                        }
                        else if (adjConn.Distribution == OutputDistribution.RoundRobin && adjConn.Outputs.Count > 1)
                        {
                            for (int rrIdx = 0; rrIdx < adjConn.Outputs.Count; rrIdx++)
                            {
                                if (rrIdx == u.Segment.OutputIndex.Value) continue;
                                if (cameFrom.TryGetValue(current, out var prevStep) &&
                                    prevStep.PieceId == u.Segment.PieceId &&
                                    prevStep.PieceOrigin == u.Segment.PieceOrigin &&
                                    prevStep.PieceHeading == u.Segment.PieceHeading &&
                                    prevStep.OutputIndex == rrIdx)
                                    continue;
                                var rrOut = adjConn.Outputs[rrIdx];
                                var rrCell = u.Segment.PieceOrigin.Value + TransportPieceDef.OrientOffset(rrOut.Cell, u.Segment.PieceHeading.Value);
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
                    verticalFirstCompatGuards.Contains(c) &&
                    piece.AcceptsInputAt(pieceOrigin, pieceHeading, c, Direction3D.Up))
                    return;

                
            }
        }

        double totalCongestion = 0.0;
        bool allShared = true;
        for (int i = 0; i < swept.Count; i++)
        {
            var c = swept[i];
            if (!IsCellNavigable(layout, c))
                return;

            totalCongestion += ComputeCellCongestionCost(
                c, net, volumeRate, unitsPerVolume > 1,
                piece, pieceOrigin, pieceHeading, outputIndex, usesExplicitOutput, isFreefall: piece.SegmentKind == TransportSegmentKind.FreefallDrop,
                cellOccupancy, historyPenalty, presentFactor, opt, out bool shared);
            if (!shared) allShared = false;
        }

        double speed = System.Math.Max(0.1, opt.BeltSpeedCellsPerSecond);
        double transitPenalty = swept.Count * (volumeRate / speed) * opt.InTransitItemPenaltyWeight;
        double objectPenalty = piece.ObjectCount * opt.ObjectCapPenaltyWeight;
        double pieceDiscount = System.Math.Min(piece.RoutingCost * 0.45, opt.SameItemSharingDiscount);

        bool onSourceDeck = pieceOrigin.Y == net.SourcePort.WorldCell.Y;
        bool isFlatPiece = piece.IsFlatHorizontal;
        bool isElevatedHorizChain = piece.Connections is not null
            && isFlatPiece
            && pieceOrigin.Y > layout.Space.OverallBounds.Min.Y
            && !atSource
            && !onSourceDeck
            && !current.IncomingDir.IsVertical();
        double airBeltBias = isElevatedHorizChain
            ? 5.0 + pieceOrigin.Y * 0.5
            : (piece.Connections is not null && isFlatPiece && pieceOrigin.Y > layout.Space.OverallBounds.Min.Y ? (onSourceDeck ? 0.0 : 0.25) : 0.0);

        double collectorBonus = 0.0;
        if (!allShared && isFlatPiece && ActiveSourceNeighbors.Value is { Count: > 0 } srcMap)
        {
            int extraSources = 0;
            for (int si = 0; si < swept.Count; si++)
            {
                if (!srcMap.TryGetValue(swept[si], out var sList)) continue;
                for (int k = 0; k < sList.Count; k++)
                {
                    var s = sList[k];
                    if (string.Equals(s.NetId, net.NetId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(s.ChannelId, net.EffectiveChannelId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!opt.AllowMixedItemsOnLine && !(opt.AllowSameItemSharing && string.Equals(s.ItemId, net.ItemId, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    extraSources++;
                }
            }
            if (extraSources > 0)
                collectorBonus = System.Math.Min(piece.RoutingCost * 0.45, extraSources * 0.35);
        }

        bool rrSharedFreeBranch = false;
        double containerBias = 0.0;
        if (requireRoundRobinSplit && isRoundRobinSplitter)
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
        else if (!allShared)
        {
            if (isRoundRobinSplitter)
                containerBias = 14.0;
            else if (piece.StackSize > 1 || piece.TakeUnitsPerVolume > 0)
                containerBias = 8.0;
            else if (!isFlatPiece && piece.Connections is not null && piece.SweptLocalCells.Count >= 6)
                containerBias = 4.0;
        }
        double moveCost = piece.RoutingCost + containerBias + (allShared ? 0.0 : objectPenalty) + transitPenalty + outputPriorityPenalty + (allShared ? 0.0 : airBeltBias) - collectorBonus;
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
        bool allowGenericVerticalDrop)
    {
        double gravity = layout.Ruleset.Gravity;
        double volumeRate = net.VolumeRate(current.UnitsPerVolume);
        if (volumeRate > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9) return;
        int? dropSightLimit = current.MaxDropSightHeight;
        if (dropSightLimit == 0) return;

        if (!isAtSourcePort && opt.EnableBallisticArcs)
        {
            var airborneGoals = validGoals.Where(g => g.Port.Definition.CapturesAirborne).ToList();
            if (airborneGoals.Count > 0)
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
                            if (dropSightLimit is int arcGoalSight)
                            {
                                int portDrop = current.Cell.Y - g.Port.WorldCell.Y;
                                int effectiveArcDrop = g.ExitDir == Direction3D.Down ? (current.Cell.Y - landCell.Y) + 1 : (current.Cell.Y - landCell.Y);
                                if (System.Math.Max(portDrop, effectiveArcDrop) > arcGoalSight) continue;
                            }
                            swept.Remove(g.Cell);
                            swept.Add(g.Cell);

                            var nextState = new SearchState(landCell, heading, CanTurn: true, UnitsPerVolume: current.UnitsPerVolume, PassedSplitter: current.PassedSplitter);
                            if (closed.Contains(nextState)) continue;

                            double totalCongestion = 0.0;
                            bool navigable = true;
                            for (int i = 0; i < swept.Count; i++)
                            {
                                if (!IsCellNavigable(layout, swept[i])) { navigable = false; break; }
                                totalCongestion += ComputeCellCongestionCost(
                                    swept[i], net, volumeRate, current.UnitsPerVolume > 1,
                                    null, null, null, null, false, isFreefall: false,
                                    cellOccupancy, historyPenalty, presentFactor, opt, out _);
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
            if (!IsCellNavigable(layout, dropTopCell)) return;
            if (!isAtSourcePort && cameFrom.TryGetValue(current, out var prevDropStep) && prevDropStep.SweptCells.Contains(dropTopCell)) return;

            int maxDrop = dropTopCell.Y - layout.Space.OverallBounds.Min.Y;
            if (dropSightLimit is int vertSightCap)
                maxDrop = System.Math.Min(maxDrop, vertSightCap - 1);
            if (maxDrop < 0) return;
            var colSwept = new List<GridCoord3D>(maxDrop + 1);
            double colCongestion = 0.0;

            colSwept.Add(dropTopCell);
            colCongestion += ComputeCellCongestionCost(
                dropTopCell, net, volumeRate, current.UnitsPerVolume > 1,
                null, null, null, null, false, isFreefall: true,
                cellOccupancy, historyPenalty, presentFactor, opt, out _);

            int startDy = 0;
            for (int dy = startDy; dy <= maxDrop; dy++)
            {
                var cellBelow = new GridCoord3D(dropTopCell.X, dropTopCell.Y - dy, dropTopCell.Z);
                if (dy > 0)
                {
                    if (!IsCellNavigable(layout, cellBelow)) break;
                    colSwept.Add(cellBelow);
                    colCongestion += ComputeCellCongestionCost(
                        cellBelow, net, volumeRate, current.UnitsPerVolume > 1,
                        null, null, null, null, false, isFreefall: true,
                        cellOccupancy, historyPenalty, presentFactor, opt, out _);
                }

                var under = cellBelow.Step(Direction3D.Down);
                bool topFreefallGoalHere = goalsByCell.Contains(cellBelow) &&
                    goalsByCell[cellBelow].Any(g => g.ExitDir == Direction3D.Down);
                bool usefulLanding =
                    cellBelow.Y <= layout.Space.OverallBounds.Min.Y + 2 ||
                    topFreefallGoalHere ||
                    goalsByCell.Contains(under) ||
                    !IsCellNavigable(layout, under) ||
                    layout.Space.HasPlatformSupportAt(cellBelow) ||
                    cellOccupancy.ContainsKey(under);

                if (!usefulLanding) continue;

                var nextState = new SearchState(cellBelow, Direction3D.Down, CanTurn: false, UnitsPerVolume: current.UnitsPerVolume, MaxDropSightHeight: dropSightLimit is int sc ? System.Math.Max(0, sc - dy) : null, PassedSplitter: current.PassedSplitter);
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
                    int maxOutY = pc.Outputs.Max(o => o.Cell.Y + (o.Face == Direction3D.Up ? 1 : 0));
                    int minOutY = pc.Outputs.Min(o => o.Cell.Y - (o.Face == Direction3D.Down ? 1 : 0));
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
        out bool sharedCompatibleFlow)
    {
        sharedCompatibleFlow = false;
        int conflictingUsers = 0;
        int compatibleUsers = 0;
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
                bool flowRuleAllows = sameChannel && ((opt.AllowSameItemSharing && sameItem) || opt.AllowMixedItemsOnLine);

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
                    bool sameOutputIfPriority = candidatePiece?.Connections?.Distribution != OutputDistribution.FirstCompatible
                        || entry.Segment.OutputIndex == candidateOutputIndex;
                    bool sameItemIfRoundRobin = candidatePiece?.Connections is not { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 }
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
        if (combinedTotal > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9 || exceedsPieceRate)
            conflictingUsers += System.Math.Max(1, compatibleUsers);
        else if (conflictingUsers == 0 && compatibleUsers > 0)
            sharedCompatibleFlow = true;

        double history = historyPenalty.GetValueOrDefault(cell);
        return history + (conflictingUsers > 0 ? (60.0 + presentFactor) * conflictingUsers : 0.0);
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
            if (matchedPiece.Connections is { Distribution: OutputDistribution.RoundRobin, Outputs.Count: > 1 } && mixed)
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

    private static int CountCongestedCells(Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy, RoutingOptions opt)
    {
        int count = 0;
        foreach (var users in cellOccupancy.Values)
            if (IsCellCongested(users, opt)) count++;
        return count;
    }

    private static void RegisterRouteOccupancy(TransportRoute route, Dictionary<GridCoord3D, Dictionary<string, NetOccupancyEntry>> cellOccupancy)
    {
        foreach (var seg in route.Cells)
        {
            if (seg.Kind == TransportSegmentKind.MachineBypass) continue;
            if (!cellOccupancy.TryGetValue(seg.Cell, out var map))
            {
                map = new Dictionary<string, NetOccupancyEntry>(StringComparer.OrdinalIgnoreCase);
                cellOccupancy[seg.Cell] = map;
            }
            map[route.NetId] = new NetOccupancyEntry(route.NetId, route.ItemId, route.ChannelId, route.VolumeRate(seg),
                (seg.UnitsPerVolume ?? route.SourceUnitsPerVolume) > 1, seg);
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
        HashSet<SearchState> closed)
    {
        double volumeRate = net.VolumeRate(current.UnitsPerVolume);
        if (volumeRate > opt.GetChannelRateCap(net.EffectiveChannelId) + 1e-9) return;

        var entryCell = current.Cell.Step(current.IncomingDir);
        if (current.MustTurn || !IsCellNavigable(layout, entryCell)) return;

        double entryCongestion = ComputeCellCongestionCost(
            entryCell, net, volumeRate, current.UnitsPerVolume > 1,
            null, null, null, null, false, isFreefall: false,
            cellOccupancy, historyPenalty, presentFactor, opt, out _);

        foreach (var g in validGoals)
        {
            if (entryCell == g.Cell) continue;
            var nextState = new SearchState(g.Cell, g.ExitDir, UnitsPerVolume: current.UnitsPerVolume, PassedSplitter: current.PassedSplitter);
            if (closed.Contains(nextState)) continue;

            double goalCongestion = ComputeCellCongestionCost(
                g.Cell, net, volumeRate, current.UnitsPerVolume > 1,
                null, null, null, null, false, isFreefall: false,
                cellOccupancy, historyPenalty, presentFactor, opt, out _);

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