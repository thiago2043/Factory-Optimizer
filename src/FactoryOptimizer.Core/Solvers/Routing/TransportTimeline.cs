using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

public sealed record TransportDelivery(string RouteId, string ItemId, int Volumes, long Units)
{
    public bool ProducedByRecipe { get; init; }
}
public sealed record MachineBufferReading(string MachineId, bool WrongItemAtFront, int WaitingOutside, string Contents)
{
    public long WaitingUnitsOutside { get; init; }
}
public sealed record TransportTimelineResult(double Seconds, bool Truncated, bool MixedCapacityUnmeasured,
    int PeakTransportQueue, int PeakPackingQueue, IReadOnlyList<TransportDelivery> Deliveries,
    IReadOnlyList<MachineBufferReading> Machines);

/// <summary>Ensaia a movimentação dos volumes roteados e acompanha as unidades dentro de cada volume.</summary>
public static class TransportTimeline
{
    private const int MaxEvents = 100_000;

    private sealed class Timetable
    {
        private readonly Queue<double> _starts = new();
        public double AvailableAt { get; set; }
        public int PeakQueue { get; private set; }

        public void Reserve(double arrives, double starts)
        {
            while (_starts.TryPeek(out double time) && time <= arrives) _starts.Dequeue();
            if (starts > arrives) _starts.Enqueue(starts);
            PeakQueue = System.Math.Max(PeakQueue, _starts.Count);
        }
    }

    private sealed class DispatchState
    {
        public List<(Track Track, int Stage, int Length, int OutputIndex, Direction3D LocalFace)> Tracks { get; } = [];
        public int[] StartupIndices { get; set; } = [];
        public int[] CycleIndices { get; set; } = [];
        public int StartupPos { get; set; }
        public int CyclePos { get; set; }
    }

    private sealed class Lane(TransportPieceDef? piece, double capacity)
    {
        public TransportPieceDef? Piece { get; } = piece;
        public double Capacity { get; } = capacity;
        public Timetable Schedule { get; } = new();
        public double NextPacked { get; set; }
        public bool CarriesLoose { get; set; }
        public bool CarriesPackages { get; set; }
        public bool IsMixed => CarriesLoose && CarriesPackages;
        public Dictionary<string, PackingQueue> Packing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Queue<(string MaterialId, long Units)> Buffer { get; } = new();
        public long BufferedUnits { get; set; }
        public double BufferAvailableAt { get; set; }
        public bool BufferReleaseScheduled { get; set; }
        public string? ActiveFilterItemId { get; set; }
        public long FilterRetainedUnits { get; set; }
        public List<(Track Track, int Stage, int Length)> OutputTracks { get; } = new();
        public Dictionary<string, DispatchState> DispatchByMaterial { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int RoundRobinCursor { get; set; }
        public List<(int Position, Lane Tap, string MaterialId, List<Track> Outputs)> SidePickups { get; } = [];
        public int RelayLength { get; set; }
        public int RelayVolumes { get; set; }
        public Queue<Action<double>>? WaitingForRelay { get; set; }

        public (Track Track, int Stage, int Length)? SelectNextOutputTrack(string materialId)
        {
            if (!DispatchByMaterial.TryGetValue(materialId, out var state) || state.Tracks.Count == 0)
                return null;
            if (state.Tracks.Count == 1)
            {
                var only = state.Tracks[0];
                return (only.Track, only.Stage, only.Length);
            }
            if (state.StartupPos < state.StartupIndices.Length)
            {
                var picked = state.Tracks[state.StartupIndices[state.StartupPos++]];
                return (picked.Track, picked.Stage, picked.Length);
            }
            if (state.CycleIndices.Length > 0)
            {
                var picked = state.Tracks[state.CycleIndices[state.CyclePos % state.CycleIndices.Length]];
                state.CyclePos++;
                return (picked.Track, picked.Stage, picked.Length);
            }
            var next = state.Tracks[RoundRobinCursor % state.Tracks.Count];
            RoundRobinCursor = (RoundRobinCursor + 1) % state.Tracks.Count;
            return (next.Track, next.Stage, next.Length);
        }
    }

    private sealed class PackingQueue
    {
        public long Pending { get; set; }
        public Dictionary<Track, (int Stage, long Released)> Destinations { get; } = new();
    }

    private sealed class Track(TransportRoute route, IReadOnlyList<(Lane Lane, TransportCell Cell, int Length)> stages)
    {
        public TransportRoute Route { get; } = route;
        public IReadOnlyList<(Lane Lane, TransportCell Cell, int Length)> Stages { get; } = stages;
        public string MaterialId => Route.Package?.ItemId ?? Route.ItemId;
        public int Delivered { get; set; }
        public long DeliveredUnits { get; set; }
        public int Emitted { get; set; }
        public long EmittedUnits { get; set; }
        public bool ProducedByRecipe { get; set; }
        public bool HasRelayBuffers { get; set; }
    }

    private sealed class Packer(PackageContents contents, double cycleSeconds, Track[] outputTracks)
    {
        public PackageContents Contents { get; } = contents;
        public double CycleSeconds { get; } = cycleSeconds;
        public Track[] Outputs { get; } = outputTracks;
        public Timetable Schedule { get; } = new();
        public long PendingUnits { get; set; }
    }

    private sealed class Processor(RecipeDef recipe, MachineInstance machine, Track[] outputs, double speedBonus)
    {
        public RecipeDef Recipe { get; } = recipe;
        public Track[] Outputs { get; } = outputs;
        public double CycleSeconds { get; } = 1 / recipe.CyclesPerSecond(machine.Definition, speedBonus);
        public Timetable Schedule { get; } = new();
        public Dictionary<string, long> Stock { get; } = new();
    }

    /// <summary>Conta só as entregas da janela de medição, mantendo a fila inicial para comparação.</summary>
    public static (TransportTimelineResult Warmup, TransportTimelineResult Measured) MeasureProduction(
        FactoryLayout layout, FactoryCatalog catalog, double slowestCycle = 1)
    {
        double warmup = System.Math.Max(120, 2 * slowestCycle);
        double minWindow = System.Math.Max(300, 3 * slowestCycle);
        // Alinha a janela a um múltiplo inteiro do ciclo mais lento para comparar início e fim na mesma fase,
        // evitando falsos positivos de fila oscilante e erro de quantização na taxa medida.
        double window = double.IsFinite(slowestCycle) && slowestCycle >= 1e-6
            ? System.Math.Ceiling(minWindow / slowestCycle) * slowestCycle
            : minWindow;
        // As primeiras pilhas preenchem os ramais em sequência antes de alcançar o último consumidor.
        if (layout.Routes.Values.Any(r => r.IsSidePickup)) warmup += window;
        int entityCount = System.Math.Max(layout.Placeables.Count, layout.Routes.Count);
        int maxEvents = System.Math.Max(400_000, entityCount * 10_000);
        var before = Run(layout, catalog, warmup, maxEvents: maxEvents);
        var after = Run(layout, catalog, warmup + window, maxEvents: maxEvents);
        var initial = before.Deliveries.ToDictionary(d => d.RouteId, StringComparer.OrdinalIgnoreCase);
        var delivered = after.Deliveries.Select(d => initial.TryGetValue(d.RouteId, out var start)
            ? d with { Units = d.Units - start.Units, Volumes = d.Volumes - start.Volumes }
            : d).ToArray();
        return (before, after with { Seconds = after.Seconds - before.Seconds, Deliveries = delivered });
    }

    public static TransportTimelineResult Run(FactoryLayout layout, FactoryCatalog catalog, double seconds = 30,
        double globalSpeedBonus = 1, int maxEvents = MaxEvents)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (!double.IsFinite(globalSpeedBonus) || globalSpeedBonus <= 0)
            throw new ArgumentOutOfRangeException(nameof(globalSpeedBonus));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEvents);
        var lanes = new Dictionary<(string? Id, GridCoord3D Origin, Direction3D? Heading), Lane>();
        var portSchedules = new Dictionary<(GridCoord3D Cell, Direction3D Face, string Id), Timetable>();
        var tracks = new List<Track>();
        // Mantenha os vínculos de entrada mesmo se uma saída ficou inválida. Sem
        // esses vínculos, o simulador poderia tratar a máquina seguinte como fonte.
        var priorities = TransportTopology.ResolveOutputPriorities(layout, catalog.TransportPieces.Values.ToArray(), catalog.TransportPieces, catalog);
        var blocked = priorities.Conflicts.Select(conflict => conflict.NetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        blocked.UnionWith(priorities.MissingInputs.Select(issue => issue.NetId));
        blocked.UnionWith(layout.Routes.Values.Where(route => TransportTopology.ExcessiveDrops(layout, route,
            catalog.TransportPieces, priorities).Any()).Select(route => route.NetId));
        var layoutSegmentsByCell = layout.Routes.Values.SelectMany(r => r.Cells).ToLookup(c => c.Cell);
        IEnumerable<TransportCell> AllSegmentsAt(GridCoord3D cell) => layoutSegmentsByCell[cell];
        foreach (var route in layout.Routes.Values)
        {
            foreach (var seg in route.Cells)
            {
                if (seg.Kind == TransportSegmentKind.MachineBypass || seg.PieceId is not { } pid ||
                    !catalog.TransportPieces.TryGetValue(pid, out var pDef) ||
                    seg.PieceOrigin is not { } pOrig || seg.PieceHeading is not { } pHead)
                    continue;
                if (pDef is { IsFilter: true, BufferCapacity: > 0 } && seg.FilteredItemId is { } configuredItem &&
                    !string.Equals(configuredItem, route.ItemId, StringComparison.OrdinalIgnoreCase))
                {
                    blocked.Add(route.NetId);
                    break;
                }
                if (pDef.Connections is not null && seg.PieceEntryCell is { } entryCell && seg.PieceEntryDirection is { } entryDir &&
                    pDef.TryFindDeclaredInputIndex(pOrig, pHead, entryCell, entryDir.Opposite(), out int inIdx, out var inPort))
                {
                    if (TransportInputRules.IsInputBlockedByInterference(layout, pDef, pOrig, pHead, inIdx, AllSegmentsAt) ||
                        (pDef.Connections.DirectInputBlocksExtendedSight && entryDir.Opposite() == Direction3D.Down &&
                         (inPort.MaxVerticalSight ?? 1) >= 2 &&
                         !AllSegmentsAt(entryCell.Step(Direction3D.Down)).Any(s => s.PieceId is not null) &&
                         TransportInputRules.HasDirectContactSupply(layout, pDef, pOrig, pHead, AllSegmentsAt)))
                    {
                        blocked.Add(route.NetId);
                        break;
                    }
                }
            }
        }
        foreach (var route in layout.Routes.Values.Where(route => route.RequiredRatePerSecond > 0 && double.IsFinite(route.RequiredRatePerSecond)))
        {
            var tags = catalog.Items.GetValueOrDefault(route.ItemId)?.Tags ?? TagSet.Empty;
            if (!route.SourcePort.Definition.AllowsItem(PortDirection.Output, route.ChannelId, route.ItemId, tags) ||
                !route.TargetPort.Definition.AllowsItem(PortDirection.Input, route.ChannelId, route.ItemId, tags))
                continue;
            var stages = new List<(Lane, TransportCell, int)>();
            foreach (var group in route.Cells.GroupBy(cell => (cell.PieceId, cell.PieceOrigin ?? cell.Cell, cell.PieceHeading)))
            {
                var key = group.Key;
                if (!lanes.TryGetValue(key, out var lane))
                {
                    var piece = key.PieceId is { } id ? catalog.TransportPieces.GetValueOrDefault(id) : null;
                    double channelLimit = route.ChannelId == "solid" ? layout.Physics.MaxBeltRatePerSecond : double.PositiveInfinity;
                    lane = new Lane(piece, System.Math.Min(channelLimit, piece?.MaxRatePerSecond ?? double.PositiveInfinity));
                    lanes.Add(key, lane);
                }
                var cell = group.First();
                if (priorities.SkippedStages.Contains((route.NetId, cell))) continue;
                if (lane.Piece is { IsFilter: true, BufferCapacity: > 0 } && lane.ActiveFilterItemId is null &&
                    !string.IsNullOrWhiteSpace(cell.FilteredItemId))
                    lane.ActiveFilterItemId = cell.FilteredItemId;
                if ((cell.UnitsPerVolume ?? route.SourceUnitsPerVolume) == 1) lane.CarriesLoose = true;
                else lane.CarriesPackages = true;
                stages.Add((lane, cell, group.Count()));
            }
            var createdTrack = new Track(route, stages);
            tracks.Add(createdTrack);
            if (blocked.Contains(route.NetId)) continue;
            for (int si = 0; si < stages.Count; si++)
                stages[si].Item1.OutputTracks.Add((createdTrack, si, stages[si].Item3));
        }

        var packers = new Dictionary<Track, Packer>();
        var releaseTracks = CollectReleaseTracks(layout, catalog, tracks);
        var packedOutputs = releaseTracks.Values.SelectMany(destinations => destinations).ToHashSet();
        var incoming = tracks.ToLookup(track => track.Route.TargetPort.Key);
        // A retirada compartilha a pilha que já está na esteira. Emitir outra pilha
        // na porta de origem duplicaria a produção a cada consumidor acrescentado.
        var outgoing = tracks.Where(track => !track.Route.IsSidePickup && !blocked.Contains(track.Route.NetId))
            .ToLookup(track => track.Route.SourcePort.Key);
        var bufferInputs = new Dictionary<Track, (MachineBufferState State, string Buffer)>();
        var bufferMachines = new Dictionary<MachineBufferState, Track[]>();
        var statesById = new Dictionary<string, MachineBufferState>(StringComparer.OrdinalIgnoreCase);
        var processorInputs = new Dictionary<Track, (Processor Processor, string Ingredient)>();
        foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>())
        {
            var ports = machine.GetExternalPorts().Select(port => port.Key).ToArray();
            if (machine.Definition.Buffers.Count > 0)
            {
                var state = new MachineBufferState(machine, catalog);
                statesById.Add(machine.InstanceId, state);
                var machineOutput = ports.SelectMany(key => outgoing[key]).ToArray();
                packedOutputs.UnionWith(machineOutput.Where(track => state.ControlsOutput(track.Route.ItemId, track.Route.SourcePort.Definition.Id)));
                foreach (var key in ports)
                    if (machine.Definition.InputPaths.GetValueOrDefault(key.Id)?.BufferId is { } buffer)
                        foreach (var track in incoming[key])
                            bufferInputs.Add(track, (state, buffer));
                bufferMachines.Add(state, machineOutput);
            }
            foreach (string recipeId in machine.AssignedRecipeIds)
            {
                if (!catalog.Recipes.TryGetValue(recipeId, out var recipe)) continue;
                if (recipe.IsExtractionRecipe)
                    foreach (var track in ports.SelectMany(key => outgoing[key]))
                        if (recipe.Outputs.Keys.Any(item => MatchesOutput(track, recipe, item)))
                            track.ProducedByRecipe = true;

                if (recipe.Outputs.Count != 1 || recipe.Inputs.Count != 1)
                    continue;
                if (recipe.InputPositions.Count > 0) continue;
                var output = recipe.Outputs.Single();
                var contents = catalog.Items.GetValueOrDefault(output.Key)?.Package;
                if (contents is not null && output.Value == 1 && recipe.Inputs.GetValueOrDefault(contents.ItemId) == contents.Quantity)
                {
                    var outputTracks = ports.SelectMany(key => outgoing[key]).Where(track => track.Route.ItemId == output.Key).ToArray();
                    if (outputTracks.Length == 0) continue;
                    var packer = new Packer(contents, 1 / recipe.CyclesPerSecond(machine.Definition, globalSpeedBonus), outputTracks);
                    foreach (var source in ports.SelectMany(key => incoming[key]).Where(track => track.MaterialId == contents.ItemId))
                        packers.TryAdd(source, packer);
                    packedOutputs.UnionWith(outputTracks);
                }
            }
            foreach (string recipeId in machine.AssignedRecipeIds)
            {
                if (!catalog.Recipes.TryGetValue(recipeId, out var recipe) || recipe.InputPositions.Count > 0 ||
                    recipe.Inputs.Count == 0 || recipe.Inputs.Values.Concat(recipe.Outputs.Values)
                        .Any(qty => qty > int.MaxValue || qty != System.Math.Truncate(qty)))
                    continue;
                var feeds = ports.SelectMany(key => incoming[key]).Where(track => !packers.ContainsKey(track) && !bufferInputs.ContainsKey(track))
                    .Select(track => (Track: track, Ingredient: recipe.Inputs.Keys.FirstOrDefault(input =>
                        Matches(track.Route.ItemId, input) || Matches(track.MaterialId, input))))
                    .Where(feed => feed.Ingredient is not null).ToArray();
                if (feeds.Length == 0) continue;
                var outputs = ports.SelectMany(key => outgoing[key]).Where(track => !packedOutputs.Contains(track) &&
                    recipe.Outputs.Keys.Any(item => MatchesOutput(track, recipe, item))).ToArray();
                var processor = new Processor(recipe, machine, outputs, globalSpeedBonus);
                foreach (var feed in feeds)
                    processorInputs.TryAdd(feed.Track, (processor, feed.Ingredient!));
                packedOutputs.UnionWith(outputs);
            }
        }

        foreach (var pickup in tracks.Where(t => t.Route.IsSidePickup && !blocked.Contains(t.Route.NetId)))
        {
            if (!bufferInputs.ContainsKey(pickup) || !SidePickupPlanner.IsConnected(layout, pickup.Route, catalog.TransportPieces)) continue;
            var inlet = pickup.Stages[0].Cell;
            if (inlet.PieceEntryCell is not { } entry || inlet.PieceEntryDirection is not { } direction) continue;
            var tap = pickup.Stages[0].Lane;
            if (tap.Piece is not { } tapPiece || inlet.PieceOrigin is not { } tapOrigin || inlet.PieceHeading is not { } tapHeading ||
                !tapPiece.TryFindInputPort(tapOrigin, tapHeading, entry, direction.Opposite(), requireBelt: false, out _, out var tapInPort))
                continue;
            IEnumerable<GridCoord3D> probes;
            if (direction.Opposite() == Direction3D.Down)
            {
                tapPiece.TryFindDeclaredInputIndex(tapOrigin, tapHeading, entry, Direction3D.Down, out int downIdx, out _);
                probes = TransportInputRules.EnumerateDownwardSupplyCells(layout, tapPiece, tapOrigin, tapHeading, tapInPort, downIdx, AllSegmentsAt)
                    .Select(s => s.SupplyCell)
                    .ToArray();
            }
            else
            {
                var horizProbes = new List<GridCoord3D>();
                int maxInDist = tapInPort.MaxHorizontalSight ?? 1;
                for (int dist = 1; dist <= maxInDist; dist++)
                {
                    if (dist > 1)
                    {
                        var mid = entry.Step(direction.Opposite(), dist - 1);
                        if (!layout.Space.Contains(mid) || layout.IsCellOccupiedByPlaceable(mid) ||
                            layout.Space.IsCellOccupiedByAnchor(mid) || layout.GetRouteIdsAt(mid).Count > 0)
                            break;
                    }
                    horizProbes.Add(entry.Step(direction.Opposite(), dist));
                }
                probes = horizProbes;
            }
            bool matchedSupply = false;
            foreach (var neighbor in probes)
            {
                if (matchedSupply) break;
                foreach (var supply in outgoing[pickup.Route.SourcePort.Key].Where(t => t.MaterialId == pickup.MaterialId))
                {
                    foreach (var cell in supply.Route.Cells.Where(c => c.Cell == neighbor))
                    {
                        var lane = lanes[(cell.PieceId, cell.PieceOrigin ?? cell.Cell, cell.PieceHeading)];
                        // Uma peça longa pode passar por mais de um ramal. A ordem segue a
                        // direção da correia mesmo se as máquinas forem cadastradas ao contrário.
                        var flow = cell.OutgoingDirection.ToUnitVector();
                        int position = neighbor.X * flow.X + neighbor.Z * flow.Z;
                        // As várias saídas do mesmo Limit/Filter/Elevator correspondem a uma única retirada da pilha.
                        var link = lane.SidePickups.FirstOrDefault(link => link.Tap == tap &&
                            string.Equals(link.MaterialId, pickup.MaterialId, StringComparison.OrdinalIgnoreCase));
                        if (link.Outputs is null) lane.SidePickups.Add((position, tap, pickup.MaterialId, [pickup]));
                        else if (!link.Outputs.Contains(pickup)) link.Outputs.Add(pickup);
                        matchedSupply = true;
                    }
                }
            }
        }

        foreach (var (key, lane) in lanes)
        {
            if (lane.Piece is { StackSize: 1, TakeUnitsPerVolume: 0 } relay && lane.SidePickups.Count == 0 && lane.OutputTracks.Count > 0 &&
                lane.OutputTracks.All(output => output.Track.Route.IsSidePickup && output.Stage > 0))
                lane.RelayLength = relay.SweptLocalCells.Max(cell => cell.X) - relay.SweptLocalCells.Min(cell => cell.X) + 1;
            if (lane.SidePickups.Count > 1)
                lane.SidePickups.Sort((a, b) => a.Position.CompareTo(b.Position));
            foreach (var (_, tap, _, outputs) in lane.SidePickups)
            {
                if (outputs.Count < 2 || tap.Piece is not { } tapPiece ||
                    outputs[0].Stages[0].Cell.PieceHeading is not { } tapHeading) continue;
                var orderByPort = TransportTopology.OrderTransportOutputs(layout, tapPiece, tapHeading).ToList();
                outputs.Sort((a, b) => orderByPort.IndexOf(a.Stages[0].Cell.OutputIndex ?? 0)
                    .CompareTo(orderByPort.IndexOf(b.Stages[0].Cell.OutputIndex ?? 0)));
            }
            if (lane.Piece is not { Connections: { } laneConn } piece || key.Heading is not { } heading)
                continue;

            var outputOrder = TransportTopology.OrderTransportOutputs(layout, piece, heading).ToList();
            if (lane.OutputTracks.Count >= 2 && (piece.BufferCapacity > 0 || laneConn.IsRoundRobinDistribution))
            {
                var sorted = lane.OutputTracks.OrderBy(o => outputOrder.IndexOf(o.Track.Stages[o.Stage].Cell.OutputIndex ?? 0)).ToList();
                lane.OutputTracks.Clear();
                lane.OutputTracks.AddRange(sorted);
            }

            if (!laneConn.IsRoundRobinDistribution || lane.OutputTracks.Count == 0)
                continue;

            foreach (var matGroup in lane.OutputTracks.GroupBy(o => o.Track.MaterialId, StringComparer.OrdinalIgnoreCase))
            {
                var state = new DispatchState();
                var seenFaces = laneConn.Distribution == OutputDistribution.RoundRobinByFace
                    ? new HashSet<Direction3D>()
                    : null;

                foreach (var entry in matGroup)
                {
                    int outIdx = entry.Track.Stages[entry.Stage].Cell.OutputIndex ?? -1;
                    if (outIdx < 0 || outIdx >= laneConn.Outputs.Count) continue;
                    var localFace = laneConn.Outputs[outIdx].Face;
                    if (seenFaces is not null && !seenFaces.Add(localFace))
                        continue;
                    state.Tracks.Add((entry.Track, entry.Stage, entry.Length, outIdx, localFace));
                }

                if (state.Tracks.Count > 1 && laneConn.Distribution == OutputDistribution.RoundRobin &&
                    laneConn.RoundRobinSequence is { Count: > 0 } cycleSeq)
                {
                    var outToPos = new Dictionary<int, int>();
                    for (int i = 0; i < state.Tracks.Count; i++)
                        outToPos.TryAdd(state.Tracks[i].OutputIndex, i);
                    var activeOutIndices = outToPos.Keys.ToHashSet();
                    state.StartupIndices = TransportConnections.BuildFilteredSequence(laneConn.RoundRobinStartupSequence, activeOutIndices)
                        .Select(oi => outToPos[oi]).ToArray();
                    state.CycleIndices = TransportConnections.BuildFilteredSequence(cycleSeq, activeOutIndices)
                        .Select(oi => outToPos[oi]).ToArray();
                }

                lane.DispatchByMaterial[matGroup.Key] = state;
            }
        }
        var relays = tracks.Where(track => track.Route.IsSidePickup && track.Stages.Count > 1 &&
            !blocked.Contains(track.Route.NetId) && bufferInputs.ContainsKey(track)).ToArray();
        // Um ramal sem controle de fila também invalida a reserva das esteiras que ele compartilha.
        var unbuffered = new Queue<Track>(relays.Where(track => track.Stages.Skip(1).Any(stage => stage.Lane.RelayLength == 0)));
        while (unbuffered.TryDequeue(out var relayTrack))
        {
            foreach (var (lane, _, _) in relayTrack.Stages.Skip(1).Where(stage => stage.Lane.RelayLength > 0))
            {
                lane.RelayLength = 0;
                foreach (var output in lane.OutputTracks)
                    if (output.Track != relayTrack) unbuffered.Enqueue(output.Track);
            }
        }
        foreach (var track in relays)
            track.HasRelayBuffers = track.Stages.Skip(1).All(stage => stage.Lane.RelayLength > 0);

        var events = new PriorityQueue<Action<double>, (double At, int Order)>();
        var releaseAvailableAt = new Dictionary<(string Machine, string Buffer), double>();
        var scheduledReleases = new HashSet<(string Machine, string Buffer)>();
        int order = 0;
        bool truncatedBatch = false;
        void Schedule(double time, Action<double> action)
        {
            if (time <= seconds) events.Enqueue(action, (time, order++));
        }

        void Enqueue(Track track, int stage, double time, long units)
        {
            if (blocked.Contains(track.Route.NetId)) return;
            Schedule(time, at => Move(track, stage, at, units));
        }

        double elapsed = 0;
        foreach (var track in tracks.Where(track => !track.Route.IsSidePickup && !packedOutputs.Contains(track)))
            Enqueue(track, -1, 1 / track.Route.RequiredRatePerSecond, track.Route.SourceUnitsPerVolume);
        foreach (var machine in bufferMachines.Keys)
        {
            StartMachine(machine, 0);
            foreach (var buffer in machine.Machine.Definition.Buffers.Values.Where(buffer => buffer.ReleasePortId is not null))
                ScheduleRelease(machine, buffer.Id, 0);
        }

        int processed = 0;
        while (processed < maxEvents && events.TryDequeue(out var transfer, out var priority))
        {
            processed++;
            elapsed = priority.At;
            transfer(elapsed);
            if (truncatedBatch) break;
        }

        void StartMachine(MachineBufferState state, double at)
        {
            if (state.TryStart() is not { } batch) return;
            var (recipe, cycles) = batch;
            Schedule(at + cycles / recipe.CyclesPerSecond(state.Machine.Definition, globalSpeedBonus), done =>
            {
                state.Finish();
                Produce(recipe, cycles, bufferMachines[state], done, state);
                StartMachine(state, done);
            });
        }

        void ScheduleRelease(MachineBufferState state, string buffer, double at)
        {
            if (state.Machine.Definition.Buffers[buffer].ReleasePortId is null) return;
            var key = (state.Machine.InstanceId, buffer);
            double time = System.Math.Max(at, releaseAvailableAt.GetValueOrDefault(key));
            if (time > seconds || !scheduledReleases.Add(key)) return;
            Schedule(time, released =>
            {
                scheduledReleases.Remove(key);
                bool transferred = state.TryRelease(buffer, (item, units) =>
                {
                    if (!releaseTracks.TryGetValue((key.InstanceId, buffer, item), out var outputs)) return false;
                    var output = outputs.MinBy(track => (double)track.EmittedUnits / track.Route.UnitsPerSecond)!;
                    if (output.Route.IsDirectCoupling && bufferInputs.TryGetValue(output, out var target))
                    {
                        if (!target.State.TryStore(target.Buffer, item, units)) return false;
                        Delivered(output, units);
                        StartMachine(target.State, released);
                        ScheduleRelease(target.State, target.Buffer, released);
                    }
                    else Emit(output, released, units);
                    double rate = System.Math.Min(output.Route.SourcePort.Definition.MaxRatePerSecond, output.Route.TargetPort.Definition.MaxRatePerSecond);
                    releaseAvailableAt[key] = released + 1 / rate;
                    return true;
                });
                if (transferred) ScheduleRelease(state, buffer, released);
            });
        }

        bool Matches(string concrete, string reference) => TagSet.MatchesReference(concrete,
            catalog.Items.GetValueOrDefault(concrete)?.Tags ?? TagSet.Empty, reference);

        bool MatchesOutput(Track track, RecipeDef recipe, string item) =>
            Matches(track.Route.ItemId, item) &&
            (recipe.GetOutputPort(track.Route.ItemId, catalog.Items.GetValueOrDefault(track.Route.ItemId)?.Tags ?? TagSet.Empty)
                is not { } port || track.Route.SourcePort.Definition.Id == port);

        void Emit(Track track, double at, long units)
        {
            track.EmittedUnits = SumUnits(track.EmittedUnits, units);
            var source = priorities.ChangedSources.GetValueOrDefault(track.Route.NetId, track.Route.SourcePort);
            Enqueue(track, 0, ReservePort(source, at), units);
        }

        double ReservePort(WorldPort port, double at)
        {
            if (!double.IsFinite(port.Definition.MaxRatePerSecond)) return at;
            if (!portSchedules.TryGetValue(port.Key, out var schedule))
                portSchedules.Add(port.Key, schedule = new Timetable());
            double begin = System.Math.Max(at, schedule.AvailableAt);
            schedule.Reserve(at, begin);
            schedule.AvailableAt = begin + 1 / port.Definition.MaxRatePerSecond;
            return begin;
        }

        long SumUnits(long current, long units)
        {
            if (units <= long.MaxValue - current) return current + units;
            truncatedBatch = true;
            return current;
        }

        void Produce(RecipeDef recipe, long cycles, Track[] exports, double at, MachineBufferState? state = null)
        {
            foreach (var (item, qty) in recipe.Outputs)
            {
                if (cycles > long.MaxValue / (long)qty)
                {
                    truncatedBatch = true;
                    continue;
                }
                long produced = cycles * (long)qty;
                var outputs = exports.Where(track => MatchesOutput(track, recipe, item)).ToArray();
                if (outputs.Length == 0)
                {
                    state?.HoldOutput(item, produced);
                    continue;
                }
                if (recipe.PreserveStacks)
                {
                    var output = outputs.MinBy(track => (double)track.EmittedUnits / track.Route.UnitsPerSecond)!;
                    output.ProducedByRecipe = true;
                    Emit(output, at, produced);
                    continue;
                }
                if (produced > maxEvents - events.Count)
                {
                    state?.HoldOutput(item, produced);
                    truncatedBatch = true;
                    continue;
                }
                for (long i = 0; i < produced; i++)
                {
                    var output = outputs.MinBy(track => (double)track.EmittedUnits / track.Route.UnitsPerSecond)!;
                    output.ProducedByRecipe = true;
                    Emit(output, at, output.MaterialId == output.Route.ItemId ? 1 : output.Route.SourceUnitsPerVolume);
                }
            }
        }

        void Process(Processor processor, string ingredient, long units, double at)
        {
            var recipe = processor.Recipe;
            processor.Stock[ingredient] = SumUnits(processor.Stock.GetValueOrDefault(ingredient), units);
            long cycles = recipe.Inputs.Min(input => processor.Stock.GetValueOrDefault(input.Key) / (long)input.Value);
            if (cycles == 0) return;

            double begin = System.Math.Max(at, processor.Schedule.AvailableAt);
            double done = begin + cycles * processor.CycleSeconds;
            processor.Schedule.Reserve(at, begin);
            processor.Schedule.AvailableAt = done;
            foreach (var (input, qty) in recipe.Inputs) processor.Stock[input] -= cycles * (long)qty;
            if (recipe.PreserveStacks || cycles == 1)
            {
                Schedule(done, time => Produce(recipe, cycles, processor.Outputs, time));
                return;
            }
            for (long i = 1; i <= cycles && begin + i * processor.CycleSeconds <= seconds; i++)
            {
                if (events.Count >= maxEvents) { truncatedBatch = true; break; }
                Schedule(begin + i * processor.CycleSeconds, time => Produce(recipe, 1, processor.Outputs, time));
            }
        }

        void Move(Track track, int stage, double at, long units)
        {
            if (stage == -1)
            {
                track.Emitted++;
                Emit(track, at, units);
                Enqueue(track, -1, (track.Emitted + 1) / track.Route.RequiredRatePerSecond, units);
            }
            else if (stage == track.Stages.Count)
            {
                double arrival = ReservePort(track.Route.TargetPort, at);
                if (arrival > at) Schedule(arrival, time => Arrive(track, time, units));
                else Arrive(track, at, units);
            }
            else
            {
                var (lane, cell, _) = track.Stages[stage];
                if (cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId is { } machineId &&
                    statesById.TryGetValue(machineId, out var state) && cell.MachineEntryPortId is { } inputPort &&
                    state.Machine.Definition.InputPaths.GetValueOrDefault(inputPort) is { TakeUnitsPerVolume: > 0, BufferId: { } buffer } tap)
                {
                    long taken = System.Math.Min(units, tap.TakeUnitsPerVolume);
                    if (state.TryStore(buffer, track.MaterialId, taken))
                    {
                        units -= taken;
                        StartMachine(state, at);
                    }
                    ScheduleRelease(state, buffer, at);
                    if (units == 0) return;
                }

                if (lane.Piece is { BufferCapacity: > 0, TakeUnitsPerVolume: > 0 } limitPiece)
                {
                    long space = limitPiece.BufferCapacity - lane.BufferedUnits;
                    long taken = System.Math.Min(units, System.Math.Min(limitPiece.TakeUnitsPerVolume, System.Math.Max(0L, space)));
                    if (taken > 0)
                    {
                        lane.Buffer.Enqueue((track.MaterialId, taken));
                        lane.BufferedUnits = SumUnits(lane.BufferedUnits, taken);
                        units -= taken;
                        ScheduleLaneBufferRelease(lane, at);
                    }
                    if (units == 0) return;
                    var (_, _, passLen) = track.Stages[stage];
                    double passTransit = passLen / System.Math.Max(0.1, layout.Physics.BeltSpeedCellsPerSecond);
                    Enqueue(track, stage + 1, at + passTransit, units);
                    return;
                }

                if (lane.Piece?.StackSize is not > 1)
                {
                    MoveThroughLane(track, stage, at, units);
                    return;
                }
                if (!lane.Packing.TryGetValue(track.MaterialId, out var packing))
                    lane.Packing.Add(track.MaterialId, packing = new PackingQueue());
                packing.Destinations.TryAdd(track, (stage, 0));
                packing.Pending = SumUnits(packing.Pending, units);
                int size = lane.Piece.StackSize;
                while (packing.Pending >= size)
                {
                    if (events.Count >= maxEvents) { truncatedBatch = true; break; }
                    packing.Pending -= size;
                    var destination = packing.Destinations.MinBy(pair => (double)pair.Value.Released / pair.Key.Route.UnitsPerSecond);
                    packing.Destinations[destination.Key] = (destination.Value.Stage, SumUnits(destination.Value.Released, size));
                    if (!MoveThroughLane(destination.Key, destination.Value.Stage, at, size)) break;
                }
            }
        }

        void Arrive(Track track, double at, long units, Action<double>? onAccepted = null)
        {
            if (bufferInputs.TryGetValue(track, out var input))
            {
                bool expectsLegacy = track.MaterialId != track.Route.ItemId && input.State.ExpectsItem(input.Buffer, track.Route.ItemId);
                input.State.Receive(input.Buffer, expectsLegacy ? track.Route.ItemId : track.MaterialId, expectsLegacy ? 1 : units,
                    () =>
                    {
                        if (onAccepted is not null) onAccepted(elapsed);
                        else if (track.Route.IsSidePickup) track.Stages[0].Lane.BufferedUnits -= units;
                        Delivered(track, units);
                    });
                StartMachine(input.State, at);
                ScheduleRelease(input.State, input.Buffer, at);
                return;
            }
            Delivered(track, units);
            if (processorInputs.TryGetValue(track, out var processor))
                Process(processor.Processor, processor.Ingredient,
                    track.MaterialId != track.Route.ItemId && Matches(track.Route.ItemId, processor.Ingredient) ? 1 : units, at);
            if (!packers.TryGetValue(track, out var packer)) return;
            packer.PendingUnits = SumUnits(packer.PendingUnits, units);
            while (packer.PendingUnits >= packer.Contents.Quantity)
            {
                if (events.Count >= maxEvents) { truncatedBatch = true; break; }
                packer.PendingUnits -= packer.Contents.Quantity;
                double begin = System.Math.Max(at, packer.Schedule.AvailableAt);
                packer.Schedule.Reserve(at, begin);
                packer.Schedule.AvailableAt = begin + packer.CycleSeconds;
                if (packer.Schedule.AvailableAt > seconds) break;
                var next = packer.Outputs.MinBy(output => (double)output.EmittedUnits / output.Route.UnitsPerSecond)!;
                next.ProducedByRecipe = true;
                Emit(next, packer.Schedule.AvailableAt, packer.Contents.Quantity);
            }
        }

        void Delivered(Track track, long units)
        {
            track.Delivered++;
            track.DeliveredUnits = SumUnits(track.DeliveredUnits, units);
        }

        void MovePickupRelay(Track track, int stage, double at, long units, Action<double> releasePrevious)
        {
            if (stage == track.Stages.Count)
            {
                Schedule(ReservePort(track.Route.TargetPort, at), now => Arrive(track, now, units, releasePrevious));
                return;
            }

            var lane = track.Stages[stage].Lane;
            if (lane.RelayVolumes >= lane.RelayLength)
                (lane.WaitingForRelay ??= new()).Enqueue(Admit);
            else
                Admit(at);

            void Admit(double admittedAt)
            {
                lane.RelayVolumes++;
                MoveThroughLane(track, stage, admittedAt, units,
                    next => MovePickupRelay(track, stage + 1, next, units, Release));
                releasePrevious(admittedAt);
            }

            void Release(double releasedAt)
            {
                lane.RelayVolumes--;
                if (lane.WaitingForRelay?.TryDequeue(out var admit) == true)
                    admit(releasedAt);
            }
        }

        bool MoveThroughLane(Track track, int stage, double at, long units, Action<double>? onExit = null)
        {
            var (lane, cell, length) = track.Stages[stage];
            bool packed = units > 1;
            if (packed) lane.CarriesPackages = true;
            else lane.CarriesLoose = true;
            double limit = System.Math.Min(lane.Capacity,
                lane.IsMixed ? lane.Piece?.MaxMixedRatePerSecond ?? double.PositiveInfinity : double.PositiveInfinity);
            double begin = System.Math.Max(at, lane.Schedule.AvailableAt);
            if (packed) begin = System.Math.Max(begin, lane.NextPacked);
            lane.Schedule.Reserve(at, begin);
            lane.Schedule.AvailableAt = begin + 1 / limit;
            if (packed && lane.Piece?.MaxPackedRatePerSecond is { } packedLimit)
                lane.NextPacked = begin + 1 / packedLimit;
            int travelCells = onExit is not null ? lane.RelayLength : length;
            double transit = cell.Kind == TransportSegmentKind.TeleportJump ? 0
                : travelCells / System.Math.Max(0.1, layout.Physics.BeltSpeedCellsPerSecond);
            if (onExit is not null)
                Schedule(begin + transit, onExit);
            else if (lane.SidePickups.Count == 0)
            {
                if (lane.Piece is { IsFilter: true, BufferCapacity: > 0 } filterPiece)
                {
                    lane.ActiveFilterItemId ??= track.MaterialId;
                    if (!string.Equals(track.MaterialId, lane.ActiveFilterItemId, StringComparison.OrdinalIgnoreCase))
                        return begin + transit <= seconds;
                    long needRetain = System.Math.Max(0L, filterPiece.EffectiveFilterRetentionUnits - lane.FilterRetainedUnits);
                    long retainNow = System.Math.Min(units, needRetain);
                    lane.FilterRetainedUnits += retainNow;
                    units -= retainNow;
                    if (units == 0)
                        return begin + transit <= seconds;
                }

                if (lane.Piece is { StackSize: 1, TakeUnitsPerVolume: 0, Connections.IsRoundRobinDistribution: true } &&
                    lane.SelectNextOutputTrack(track.MaterialId) is { } chosen)
                {
                    Enqueue(chosen.Track, chosen.Stage + 1, begin + transit, units);
                }
                else
                {
                    Enqueue(track, stage + 1, begin + transit, units);
                }
            }
            else
                Schedule(begin + transit, time =>
                {
                    foreach (var (_, tap, material, outputs) in lane.SidePickups)
                    {
                        if (tap.Piece is not { } piece) continue;
                        bool isFilterTap = piece is { IsFilter: true, BufferCapacity: > 0 };
                        if (isFilterTap)
                        {
                            // Auto-configura com o primeiro item que passar pela linha se não houver filtro manual.
                            tap.ActiveFilterItemId ??= track.MaterialId;
                            if (!string.Equals(tap.ActiveFilterItemId, track.MaterialId, StringComparison.OrdinalIgnoreCase))
                                continue;
                        }
                        // A esteira pode receber o mesmo material de vários produtores.
                        if (!string.Equals(material, track.MaterialId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        long taken;
                        long forwardUnits;
                        if (piece.TakeUnitsPerVolume > 0)
                        {
                            long free = piece.BufferCapacity - tap.BufferedUnits;
                            taken = System.Math.Min(units, System.Math.Min(free, piece.TakeUnitsPerVolume));
                            forwardUnits = taken;
                        }
                        else if (isFilterTap)
                        {
                            // Retém 1 unidade (auto ou manual) e envia todo o restante do volume filtrado.
                            long free = piece.BufferCapacity - tap.BufferedUnits - tap.FilterRetainedUnits;
                            if (free <= 0) continue;
                            taken = System.Math.Min(units, free);
                            long needRetain = System.Math.Max(0L, piece.EffectiveFilterRetentionUnits - tap.FilterRetainedUnits);
                            long retainNow = System.Math.Min(taken, needRetain);
                            tap.FilterRetainedUnits += retainNow;
                            forwardUnits = taken - retainNow;
                        }
                        else if (piece.BufferCapacity > 0)
                        {
                            long free = piece.BufferCapacity - tap.BufferedUnits;
                            taken = System.Math.Min(units, free);
                            forwardUnits = taken;
                        }
                        else
                        {
                            continue;
                        }

                        if (taken <= 0) continue;
                        units -= taken;
                        if (forwardUnits <= 0)
                        {
                            if (units == 0) return;
                            continue;
                        }

                        Track pickup;
                        if (piece.Connections?.IsRoundRobinDistribution == true &&
                            tap.SelectNextOutputTrack(material) is { } selectedOut)
                        {
                            pickup = selectedOut.Track;
                        }
                        else
                        {
                            pickup = outputs[0];
                        }

                        tap.BufferedUnits += forwardUnits;
                        double ready = System.Math.Max(time, tap.BufferAvailableAt) + 1 / tap.Capacity;
                        tap.BufferAvailableAt = ready;
                        pickup.ProducedByRecipe = track.ProducedByRecipe;
                        // Se a esteira aceitar o volume, o Limit/Filter libera espaço. Um ramal cheio repassa o bloqueio até a retirada.
                        if (pickup.HasRelayBuffers)
                            Schedule(ready, now => MovePickupRelay(pickup, 1, now, forwardUnits, _ => tap.BufferedUnits -= forwardUnits));
                        else
                            Enqueue(pickup, 1, ready, forwardUnits);
                        if (units == 0) return;
                    }
                    Enqueue(track, stage + 1, time, units);
                });
            return begin + transit <= seconds;
        }

        void ScheduleLaneBufferRelease(Lane lane, double at)
        {
            if (lane.BufferReleaseScheduled || lane.Buffer.Count == 0) return;
            double releaseTime = System.Math.Max(at, lane.BufferAvailableAt);
            if (releaseTime > seconds) return;
            lane.BufferReleaseScheduled = true;
            Schedule(releaseTime, now =>
            {
                lane.BufferReleaseScheduled = false;
                if (lane.Buffer.Count == 0) return;
                var (mat, qty) = lane.Buffer.Dequeue();
                lane.BufferedUnits = System.Math.Max(0L, lane.BufferedUnits - qty);

                var candidates = lane.OutputTracks
                    .Where(o => string.Equals(o.Track.MaterialId, mat, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (candidates.Count == 0)
                    candidates = lane.OutputTracks;

                if (candidates.Count > 0)
                {
                    (Track Track, int Stage, int Length) chosen;
                    if (lane.Piece?.Connections?.IsRoundRobinDistribution == true &&
                        lane.SelectNextOutputTrack(mat) is { } selectedTrack)
                    {
                        chosen = selectedTrack;
                    }
                    else
                    {
                        chosen = candidates[0];
                    }
                    double transit = chosen.Length / System.Math.Max(0.1, layout.Physics.BeltSpeedCellsPerSecond);
                    Enqueue(chosen.Track, chosen.Stage + 1, now + transit, qty);
                }

                lane.BufferAvailableAt = now + (double.IsFinite(lane.Capacity) && lane.Capacity > 0 ? 1.0 / lane.Capacity : 0.0);
                if (lane.Buffer.Count > 0)
                    ScheduleLaneBufferRelease(lane, lane.BufferAvailableAt);
            });
        }

        bool truncated = events.Count > 0 || truncatedBatch;
        var deliveries = tracks.Select(track => new TransportDelivery(track.Route.NetId, track.Route.ItemId, track.Delivered, track.DeliveredUnits)
            { ProducedByRecipe = track.ProducedByRecipe }).ToArray();
        return new TransportTimelineResult(truncated ? elapsed : seconds, truncated,
            lanes.Values.Any(lane => lane.IsMixed && lane.Piece?.MaxMixedRatePerSecond is null),
            lanes.Values.Select(lane => lane.Schedule.PeakQueue).Concat(portSchedules.Values.Select(port => port.PeakQueue)).DefaultIfEmpty(0).Max(),
            packers.Values.Select(packer => packer.Schedule.PeakQueue).DefaultIfEmpty(0).Max(),
            deliveries, bufferMachines.Keys.Select(state => new MachineBufferReading(state.Machine.InstanceId,
                state.BlockedByWrongItem, state.PendingOutside, state.Contents)
            {
                WaitingUnitsOutside = state.PendingUnitsOutside
            }).ToArray());
    }

    private static Dictionary<(string Machine, string Buffer, string Item), Track[]> CollectReleaseTracks(
        FactoryLayout layout, FactoryCatalog catalog, List<Track> tracks)
    {
        var releases = new Dictionary<(string Machine, string Buffer, string Item), Track[]>();
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        var items = tracks.Select(track => track.MaterialId).Concat(machines.SelectMany(machine => machine.Definition.Buffers.Values
            .SelectMany(buffer => buffer.InitialItems ?? []).Select(item => item.ItemId))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var bySource = tracks.Where(track => !track.Route.IsSidePickup).ToLookup(track => track.Route.SourcePort.Key);
        foreach (var machine in machines)
        foreach (var buffer in machine.Definition.Buffers.Values.Where(buffer => buffer.ReleasePortId is not null))
        {
            var output = machine.GetExternalPorts().Single(port => port.Definition.Id == buffer.ReleasePortId &&
                port.Definition.Direction != PortDirection.Input);
            var releasePorts = machine.Definition.OutputDistribution == OutputDistribution.RoundRobin
                ? TransportTopology.OrderMachineOutputs(layout, machine, machine.GetExternalPorts()).ToArray()
                : Array.Empty<WorldPort>();
            if (releasePorts.Length == 0) releasePorts = [output];
            var neighbor = output.ExternalNeighborCell;
            bool requiresBelt = FactoryRuleEvaluator.SourceRequiresBeltInput(layout, output);
            var ports = layout.GetPlaceableIdsAt(neighbor).SelectMany(id => layout.Placeables[id].GetExternalPorts())
                .Concat(layout.Space.FindAnchorAt(neighbor)?.GetExternalPorts() ?? [])
                .Where(port => port.Definition.Direction != PortDirection.Output && (!requiresBelt || port.Definition.IsBeltInput) &&
                    output.IsDirectlyConnectedTo(port)).ToArray();
            foreach (string item in items)
            {
                var planned = releasePorts.SelectMany(o => bySource[o.Key]).Where(track => track.Route.ItemId == item).Distinct().ToArray();
                var key = (machine.InstanceId, buffer.Id, item);
                if (planned.Length > 0) { releases.Add(key, planned); continue; }
                if (!layout.Physics.AllowDirectCoupling || !catalog.Items.TryGetValue(item, out var definition) ||
                    definition.ChannelId != output.Definition.ChannelId || !output.Definition.ItemFilter.Allows(item, definition.Tags)) continue;
                var receiverIndex = Array.FindIndex(ports, port => port.Definition.ItemFilter.Allows(item, definition.Tags));
                if (receiverIndex < 0) continue;
                var route = new TransportRoute($"retirada-{machine.InstanceId}-{buffer.Id}-{item}", item, definition.Channel, 1,
                    output, ports[receiverIndex], [], 0, isDirectCoupling: true, customChannelId: definition.CustomChannelId);
                var track = new Track(route, []);
                tracks.Add(track);
                releases.Add(key, [track]);
            }
        }
        return releases;
    }

}
