using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Solvers.Routing;

public sealed record TransportDelivery(string RouteId, string ItemId, int Volumes, long Units);
public sealed record MachineBufferReading(string MachineId, bool WrongItemAtFront, int WaitingOutside, string Contents);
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
        public List<(Track Track, int Stage, int Length)> OutputTracks { get; } = new();
        public int RoundRobinCursor { get; set; }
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
    }

    private sealed class Packer(PackageContents contents, double cycleSeconds, Track[] outputTracks)
    {
        public PackageContents Contents { get; } = contents;
        public double CycleSeconds { get; } = cycleSeconds;
        public Track[] Outputs { get; } = outputTracks;
        public Timetable Schedule { get; } = new();
        public long PendingUnits { get; set; }
    }

    private sealed class Processor(RecipeDef recipe, MachineInstance machine, Track[] outputs)
    {
        public RecipeDef Recipe { get; } = recipe;
        public Track[] Outputs { get; } = outputs;
        public double CycleSeconds { get; } = 1 / recipe.CyclesPerSecond(machine.Definition);
        public Timetable Schedule { get; } = new();
        public Dictionary<string, long> Stock { get; } = new();
    }

    public static TransportTimelineResult Run(FactoryLayout layout, FactoryCatalog catalog, double seconds = 30)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        var lanes = new Dictionary<(string? Id, GridCoord3D Origin, Direction3D? Heading), Lane>();
        var portSchedules = new Dictionary<(GridCoord3D Cell, Direction3D Face, string Id), Timetable>();
        var tracks = new List<Track>();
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
                if ((cell.UnitsPerVolume ?? route.SourceUnitsPerVolume) == 1) lane.CarriesLoose = true;
                else lane.CarriesPackages = true;
                stages.Add((lane, cell, group.Count()));
            }
            var createdTrack = new Track(route, stages);
            tracks.Add(createdTrack);
            for (int si = 0; si < stages.Count; si++)
                stages[si].Item1.OutputTracks.Add((createdTrack, si, stages[si].Item3));
        }

        var packers = new Dictionary<Track, Packer>();
        var releaseTracks = CollectReleaseTracks(layout, catalog, tracks);
        var packedOutputs = releaseTracks.Values.SelectMany(destinations => destinations).ToHashSet();
        var incoming = tracks.ToLookup(track => track.Route.TargetPort.Key);
        var outgoing = tracks.ToLookup(track => track.Route.SourcePort.Key);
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
                if (!catalog.Recipes.TryGetValue(recipeId, out var recipe) || recipe.Outputs.Count != 1 || recipe.Inputs.Count != 1)
                    continue;
                if (recipe.InputPositions.Count > 0) continue;
                var output = recipe.Outputs.Single();
                var contents = catalog.Items.GetValueOrDefault(output.Key)?.Package;
                if (contents is not null && output.Value == 1 && recipe.Inputs.GetValueOrDefault(contents.ItemId) == contents.Quantity)
                {
                    var outputTracks = ports.SelectMany(key => outgoing[key]).Where(track => track.Route.ItemId == output.Key).ToArray();
                    if (outputTracks.Length == 0) continue;
                    var packer = new Packer(contents, 1 / recipe.CyclesPerSecond(machine.Definition), outputTracks);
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
                var processor = new Processor(recipe, machine, outputs);
                foreach (var feed in feeds)
                    processorInputs.TryAdd(feed.Track, (processor, feed.Ingredient!));
                packedOutputs.UnionWith(outputs);
            }
        }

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
            Schedule(time, at => Move(track, stage, at, units));
        }

        foreach (var track in tracks.Where(track => !packedOutputs.Contains(track)))
            Enqueue(track, -1, 1 / track.Route.RequiredRatePerSecond, track.Route.SourceUnitsPerVolume);
        foreach (var machine in bufferMachines.Keys)
        {
            StartMachine(machine, 0);
            foreach (var buffer in machine.Machine.Definition.Buffers.Values.Where(buffer => buffer.ReleasePortId is not null))
                ScheduleRelease(machine, buffer.Id, 0);
        }

        int processed = 0;
        double elapsed = 0;
        while (processed < MaxEvents && events.TryDequeue(out var transfer, out var priority))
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
            Schedule(at + cycles / recipe.CyclesPerSecond(state.Machine.Definition), done =>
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
            Enqueue(track, 0, ReservePort(track.Route.SourcePort, at), units);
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
                    Emit(output, at, produced);
                    continue;
                }
                if (produced > MaxEvents - events.Count)
                {
                    state?.HoldOutput(item, produced);
                    truncatedBatch = true;
                    continue;
                }
                for (long i = 0; i < produced; i++)
                {
                    var output = outputs.MinBy(track => (double)track.EmittedUnits / track.Route.UnitsPerSecond)!;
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
                if (events.Count >= MaxEvents) { truncatedBatch = true; break; }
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
                    if (events.Count >= MaxEvents) { truncatedBatch = true; break; }
                    packing.Pending -= size;
                    var destination = packing.Destinations.MinBy(pair => (double)pair.Value.Released / pair.Key.Route.UnitsPerSecond);
                    packing.Destinations[destination.Key] = (destination.Value.Stage, SumUnits(destination.Value.Released, size));
                    if (!MoveThroughLane(destination.Key, destination.Value.Stage, at, size)) break;
                }
            }
        }

        void Arrive(Track track, double at, long units)
        {
            if (bufferInputs.TryGetValue(track, out var input))
            {
                bool expectsLegacy = track.MaterialId != track.Route.ItemId && input.State.ExpectsItem(input.Buffer, track.Route.ItemId);
                input.State.Receive(input.Buffer, expectsLegacy ? track.Route.ItemId : track.MaterialId, expectsLegacy ? 1 : units,
                    () => Delivered(track, units));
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
                if (events.Count >= MaxEvents) { truncatedBatch = true; break; }
                packer.PendingUnits -= packer.Contents.Quantity;
                double begin = System.Math.Max(at, packer.Schedule.AvailableAt);
                packer.Schedule.Reserve(at, begin);
                packer.Schedule.AvailableAt = begin + packer.CycleSeconds;
                if (packer.Schedule.AvailableAt > seconds) break;
                var next = packer.Outputs.MinBy(output => (double)output.EmittedUnits / output.Route.UnitsPerSecond)!;
                Emit(next, packer.Schedule.AvailableAt, packer.Contents.Quantity);
            }
        }

        void Delivered(Track track, long units)
        {
            track.Delivered++;
            track.DeliveredUnits = SumUnits(track.DeliveredUnits, units);
        }

        bool MoveThroughLane(Track track, int stage, double at, long units)
        {
            var (lane, _, length) = track.Stages[stage];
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
            double transit = length / System.Math.Max(0.1, layout.Physics.BeltSpeedCellsPerSecond);
            Enqueue(track, stage + 1, begin + transit, units);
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
                    .OrderBy(o => o.Track.Stages[o.Stage].Cell.OutputIndex ?? 0)
                    .ToList();
                if (candidates.Count == 0)
                    candidates = lane.OutputTracks.OrderBy(o => o.Track.Stages[o.Stage].Cell.OutputIndex ?? 0).ToList();

                if (candidates.Count > 0)
                {
                    (Track Track, int Stage, int Length) chosen;
                    if (lane.Piece?.Connections?.Distribution == OutputDistribution.RoundRobin)
                    {
                        int idx = lane.RoundRobinCursor % candidates.Count;
                        lane.RoundRobinCursor++;
                        chosen = candidates[idx];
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
        var deliveries = tracks.Select(track => new TransportDelivery(track.Route.NetId, track.Route.ItemId, track.Delivered, track.DeliveredUnits)).ToArray();
        return new TransportTimelineResult(truncated ? elapsed : seconds, truncated,
            lanes.Values.Any(lane => lane.IsMixed && lane.Piece?.MaxMixedRatePerSecond is null),
            lanes.Values.Select(lane => lane.Schedule.PeakQueue).Concat(portSchedules.Values.Select(port => port.PeakQueue)).DefaultIfEmpty(0).Max(),
            packers.Values.Select(packer => packer.Schedule.PeakQueue).DefaultIfEmpty(0).Max(),
            deliveries, bufferMachines.Keys.Select(state => new MachineBufferReading(state.Machine.InstanceId,
                state.BlockedByWrongItem, state.PendingOutside, state.Contents)).ToArray());
    }

    private static Dictionary<(string Machine, string Buffer, string Item), Track[]> CollectReleaseTracks(
        FactoryLayout layout, FactoryCatalog catalog, List<Track> tracks)
    {
        var releases = new Dictionary<(string Machine, string Buffer, string Item), Track[]>();
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        var items = tracks.Select(track => track.MaterialId).Concat(machines.SelectMany(machine => machine.Definition.Buffers.Values
            .SelectMany(buffer => buffer.InitialItems ?? []).Select(item => item.ItemId))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var bySource = tracks.ToLookup(track => track.Route.SourcePort.Key);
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
            var ports = layout.GetPlaceableIdsAt(neighbor).SelectMany(id => layout.Placeables[id].GetExternalPorts())
                .Concat(layout.Space.FindAnchorAt(neighbor)?.GetExternalPorts() ?? [])
                .Where(port => port.Definition.Direction != PortDirection.Output && output.IsDirectlyConnectedTo(port)).ToArray();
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
