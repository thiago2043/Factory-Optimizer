using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

internal static class TransportTopology
{
    internal readonly record struct MachinePassage(string MachineId, WorldPort Input, WorldPort Output, bool Prioritized = false)
    {
        public IEnumerable<WorldPort> Ports => Input == Output ? [Input] : [Input, Output];
    }

    public static Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> BuildPortLookup(FactoryLayout layout)
    {
        var map = new Dictionary<(GridCoord3D Cell, Direction3D Face), List<WorldPort>>();
        void Add(WorldPort p)
        {
            var key = (p.WorldCell, p.WorldFace);
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<WorldPort>(1);
                map[key] = list;
            }
            list.Add(p);
        }

        foreach (var placeable in layout.Placeables.Values)
            foreach (var wp in placeable.GetExternalPorts())
                Add(wp);

        foreach (var anchor in layout.Space.FixedAnchors)
            foreach (var wp in anchor.GetExternalPorts())
                Add(wp);

        return map.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    public static IEnumerable<MachinePassage> MachinePassages(FactoryLayout layout)
    {
        foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>())
        {
            if (!machine.Definition.InputPaths.Values.Any(path => path.OutputPortId is not null || path.UseOutputPriority)) continue;
            var ports = machine.GetExternalPorts();
            foreach (var path in machine.Definition.InputPaths.Values)
            {
                if (!machine.Definition.IsBypassInput(path.InputPortId)) continue;
                var input = ports.First(port => port.Definition.Id == path.InputPortId && port.Definition.Direction != PortDirection.Output);
                if (path.OutputPortId is { } output)
                    yield return new MachinePassage(machine.InstanceId, input,
                        ports.First(port => port.Definition.Id == output && port.Definition.Direction != PortDirection.Input));
                else if (path.UseOutputPriority)
                    foreach (var port in OrderMachineOutputs(layout, machine, ports).Where(port => port.Definition.ChannelId == input.Definition.ChannelId))
                        yield return new MachinePassage(machine.InstanceId, input, port, Prioritized: machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible);
            }
        }
    }

    public static IEnumerable<WorldPort> OrderMachineOutputs(FactoryLayout? layout, MachineInstance machine, IEnumerable<WorldPort> ports)
    {
        var outputs = ports.Where(port => port.Definition.Direction != PortDirection.Input).ToLookup(port => port.Definition.Id);
        var heading = Direction3D.East.RotateClockwiseY(machine.RotationQuarterTurns);
        var baseOrder = machine.Definition.OutputPriority;
        if (baseOrder.Count == 0 && machine.Definition.OutputDistribution == OutputDistribution.RoundRobin)
            return ports.Where(port => port.Definition.Direction != PortDirection.Input);
        var order = baseOrder.Count > 1 && machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible &&
            FactoryRuleEvaluator.ReversesOutputPriority(layout, machine.Definition.Id, heading, machine.Definition.Tags)
            ? baseOrder.Reverse() : baseOrder;
        return order.SelectMany(id => outputs[id]);
    }

    public static IEnumerable<int> OrderTransportOutputs(FactoryLayout layout, TransportPieceDef piece, Direction3D heading)
    {
        var settings = piece.Connections!;
        var indices = Enumerable.Range(0, settings.Outputs.Count);
        return settings.Distribution == OutputDistribution.FirstCompatible && settings.Outputs.Count > 1 &&
            FactoryRuleEvaluator.ReversesOutputPriority(layout, piece.Id, heading) ? indices.Reverse() : indices;
    }

    public static bool AcceptsItem(this MachinePassage passage, string channelId, string itemId, TagSet tags) =>
        passage.Input.Definition.ChannelId == channelId &&
        passage.Input.Definition.ItemFilter.Allows(itemId, tags) && passage.Output.Definition.ItemFilter.Allows(itemId, tags);

    public static bool SupportsRate(this MachinePassage passage, double rate) =>
        rate <= System.Math.Min(passage.Input.Definition.MaxRatePerSecond, passage.Output.Definition.MaxRatePerSecond) + 1e-9;

    public static bool IsUsedBy(this MachinePassage passage, TransportCell cell) =>
        cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId == passage.MachineId &&
        (cell.MachineEntryPortId is null || cell.MachineEntryPortId == passage.Input.Definition.Id) &&
        (cell.MachineExitPortId is null || cell.MachineExitPortId == passage.Output.Definition.Id) &&
        cell.PieceEntryCell == passage.Input.WorldCell && cell.PieceEntryDirection == passage.Input.WorldFace.Opposite() &&
        cell.Cell == passage.Output.WorldCell && cell.OutgoingDirection == passage.Output.WorldFace;

    public static bool IsSourceBlocked(FactoryLayout layout, WorldPort source, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        bool evaluatingCandidate = false)
    {
        if (layout.Physics.FactoryRules is not { Count: > 0 }) return false;
        var elements = layout.GetPlaceableIdsAt(source.WorldCell).Select(id => layout.Placeables[id]);
        if (layout.Space.FindAnchorAt(source.WorldCell) is { } anchor)
            elements = elements.Append(anchor);
        return elements.Any(element => element.GetExternalPorts().Any(port => port.WorldCell == source.WorldCell &&
                port.WorldFace == source.WorldFace && port.Definition.Id == source.Definition.Id) &&
            IsTransferBlocked(layout, FactoryRuleEvaluator.SubjectId(element), element.Origin,
                Direction3D.East.RotateClockwiseY(element.RotationQuarterTurns), transportAt, evaluatingCandidate,
                element is MachineInstance mi ? mi.Definition.Tags : null,
                element is MachineInstance mi2 ? mi2.Definition.Size : (element is FixedAnchor fa ? fa.UnrotatedSize : null)));
    }

    public static bool IsTransferBlocked(FactoryLayout layout, string pieceId, GridCoord3D origin,
        Direction3D heading, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt, bool evaluatingCandidate = false,
        TagSet? tags = null, GridCoord3D? unrotatedSize = null) =>
        FactoryRuleEvaluator.FindViolation(layout, FactoryRuleEffect.BlockTransfer, pieceId, origin, heading,
            cell => transportAt(cell)
                .Where(segment => segment.PieceOrigin != origin || segment.PieceId != pieceId || segment.PieceHeading != heading)
                .Select(segment => segment.PieceId).OfType<string>(), evaluatingCandidate, subjectTags: tags, subjectUnrotatedSize: unrotatedSize) is not null;

    public static bool IsVerticalDropSightClear(FactoryLayout layout, GridCoord3D startCell, int targetY)
    {
        for (int y = startCell.Y; y > targetY; y--)
        {
            var air = new GridCoord3D(startCell.X, y, startCell.Z);
            if (!layout.Space.Contains(air) || layout.IsCellOccupiedByPlaceable(air) || layout.Space.IsCellOccupiedByAnchor(air))
                return false;
        }
        return true;
    }

    public static IEnumerable<int> ConnectedOutputs(FactoryLayout layout, TransportPieceDef piece,
        GridCoord3D origin, Direction3D heading, RouteNetRequest net, IReadOnlyList<TransportPieceDef> catalog,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null) =>
        ConnectedOutputTargets(layout, piece, origin, heading, net, catalog, transportAt, portLookup, pieceLookup)
            .Select(entry => entry.OutputIndex);

    public static IEnumerable<(int OutputIndex, string TargetKey)> ConnectedOutputTargets(FactoryLayout layout, TransportPieceDef piece,
        GridCoord3D origin, Direction3D heading, RouteNetRequest net, IReadOnlyList<TransportPieceDef> catalog,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null)
    {
        var outputs = piece.Connections!.Outputs;
        foreach (int i in OrderTransportOutputs(layout, piece, heading))
        {
            var cell = origin + TransportPieceDef.OrientOffset(outputs[i].Cell, heading);
            var direction = TransportPieceDef.OrientFace(outputs[i].Face, heading);
            if (HasCompatibleReceiverWithTarget(layout, cell, direction, net, catalog, neighbor => transportAt(neighbor).Where(segment =>
                segment.PieceId != piece.Id || segment.PieceOrigin != origin || segment.PieceHeading != heading),
                out string targetKey, portLookup, pieceLookup, outputs[i].MaxDropSightHeight))
                yield return (i, targetKey);
        }
    }

    public static WorldPort? FirstConnectedOutput(FactoryLayout layout, IEnumerable<WorldPort> outputs, RouteNetRequest net,
        IReadOnlyList<TransportPieceDef> catalog, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null)
    {
        foreach (var output in outputs)
            if (HasCompatibleReceiver(layout, output.WorldCell, output.WorldFace, net, catalog, transportAt, portLookup, pieceLookup,
                output.Definition.MaxDropSightHeight))
                return output;
        return null;
    }

    public static bool UsesLowerPriorityPassage(FactoryLayout layout, IEnumerable<MachinePassage> passages,
        TransportCell segment, RouteNetRequest net, IReadOnlyList<TransportPieceDef> catalog,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt)
    {
        var compatible = passages.Where(passage =>
            passage.AcceptsItem(net.EffectiveChannelId, net.ItemId, net.ItemTags ?? TagSet.Empty)).ToArray();
        return compatible.Where(passage => passage.IsUsedBy(segment)).Any(used =>
            FirstConnectedOutput(layout, compatible.Where(passage => passage.Input == used.Input).Select(passage => passage.Output),
                net, catalog, transportAt) is { } selected && used.Output != selected);
    }

    private static bool HasCompatibleReceiver(FactoryLayout layout, GridCoord3D cell, Direction3D direction, RouteNetRequest net,
        IReadOnlyList<TransportPieceDef> catalog, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null,
        int? maxDropSightHeight = null) =>
        HasCompatibleReceiverWithTarget(layout, cell, direction, net, catalog, transportAt, out _, portLookup, pieceLookup, maxDropSightHeight);

    private static bool HasCompatibleReceiverWithTarget(FactoryLayout layout, GridCoord3D cell, Direction3D direction, RouteNetRequest net,
        IReadOnlyList<TransportPieceDef> catalog, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        out string targetKey,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null,
        int? maxDropSightHeight = null)
    {
        targetKey = string.Empty;
        var neighbor = cell.Step(direction);
        var oppFace = direction.Opposite();
        var itemTags = net.ItemTags ?? TagSet.Empty;

        if (TryFindPortReceiverAt(neighbor, oppFace, out targetKey)) return true;

        bool physicalTransportAtNeighbor = false;
        foreach (var segment in transportAt(neighbor))
        {
            if (segment.PieceId is not null) physicalTransportAtNeighbor = true;
            if (ReceivesTransport(segment, neighbor, oppFace, direction, allowVirtualDrop: maxDropSightHeight is null))
            {
                targetKey = BuildTransportTargetKey(segment, neighbor);
                return true;
            }
        }

        if (maxDropSightHeight is int maxH && maxH > 0 && layout.Ruleset.SupportsFreefall && direction != Direction3D.Up)
        {
            if (!layout.Space.Contains(neighbor) || layout.IsCellOccupiedByPlaceable(neighbor) ||
                layout.Space.IsCellOccupiedByAnchor(neighbor) || physicalTransportAtNeighbor)
                return false;

            for (int dy = 1; dy <= maxH; dy++)
            {
                var dropCell = new GridCoord3D(neighbor.X, neighbor.Y - dy, neighbor.Z);
                if (!layout.Space.Contains(dropCell)) break;

                if (TryFindPortReceiverAt(dropCell, Direction3D.Up, out targetKey)) return true;

                if (transportAt(dropCell).Any(s => s.PieceId is null && s.Kind == TransportSegmentKind.FreefallDrop) &&
                    TryFindAirborneSideReceiverAt(dropCell, out targetKey))
                    return true;

                bool blockedByTransport = false;
                foreach (var segment in transportAt(dropCell))
                {
                    if (segment.PieceId is null) continue;
                    blockedByTransport = true;
                    if (ReceivesTransport(segment, dropCell, Direction3D.Up, Direction3D.Down, allowVirtualDrop: false))
                    {
                        targetKey = BuildTransportTargetKey(segment, dropCell);
                        return true;
                    }
                }

                if (blockedByTransport || layout.IsCellOccupiedByPlaceable(dropCell) || layout.Space.IsCellOccupiedByAnchor(dropCell))
                    break;
            }
        }

        return false;

        string BuildTransportTargetKey(TransportCell seg, GridCoord3D targetCell) =>
            seg.PieceId is not null && seg.PieceOrigin.HasValue && seg.PieceHeading.HasValue
                ? $"piece:{seg.PieceId}@{seg.PieceOrigin.Value}:{seg.PieceHeading.Value}"
                : $"transport:{seg.PieceId ?? "drop"}@{targetCell}";

        string BuildPortTargetKey(GridCoord3D targetCell, WorldPort port)
        {
            foreach (var pid in layout.GetPlaceableIdsAt(targetCell))
            {
                if (layout.Placeables[pid] is MachineInstance mi)
                {
                    if (mi.Definition.InputPaths.TryGetValue(port.Definition.Id, out var path) &&
                        !string.IsNullOrWhiteSpace(path.BufferId))
                        return $"machine:{mi.InstanceId}:buf:{path.BufferId}";
                    return $"machine:{mi.InstanceId}";
                }
                return $"placeable:{pid}";
            }
            if (layout.Space.FindAnchorAt(targetCell) is { } anchor)
                return $"anchor:{anchor.InstanceId}";
            return $"port:{targetCell}";
        }

        bool TryFindPortReceiverAt(GridCoord3D targetCell, Direction3D targetFace, out string key)
        {
            key = string.Empty;
            if (Accepts(net.TargetPort, targetCell, targetFace))
            {
                key = BuildPortTargetKey(targetCell, net.TargetPort);
                return true;
            }
            if (portLookup is not null)
            {
                if (portLookup.TryGetValue((targetCell, targetFace), out var ports))
                {
                    for (int i = 0; i < ports.Length; i++)
                    {
                        if (Accepts(ports[i], targetCell, targetFace))
                        {
                            key = BuildPortTargetKey(targetCell, ports[i]);
                            return true;
                        }
                    }
                }
                return false;
            }
            foreach (var pid in layout.GetPlaceableIdsAt(targetCell))
            {
                foreach (var p in layout.Placeables[pid].GetExternalPorts())
                {
                    if (Accepts(p, targetCell, targetFace))
                    {
                        key = BuildPortTargetKey(targetCell, p);
                        return true;
                    }
                }
            }
            if (layout.Space.FindAnchorAt(targetCell) is { } anc)
            {
                foreach (var p in anc.GetExternalPorts())
                {
                    if (Accepts(p, targetCell, targetFace))
                    {
                        key = $"anchor:{anc.InstanceId}";
                        return true;
                    }
                }
            }
            return false;
        }

        bool Accepts(WorldPort port, GridCoord3D targetCell, Direction3D targetFace) =>
            port.WorldCell == targetCell && port.WorldFace == targetFace
            && port.Definition.Direction != PortDirection.Output
            && port.Definition.ChannelId == net.EffectiveChannelId
            && port.Definition.ItemFilter.Allows(net.ItemId, itemTags);

        bool TryFindAirborneSideReceiverAt(GridCoord3D airCell, out string key)
        {
            key = string.Empty;
            ReadOnlySpan<Direction3D> horiz = [Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West];
            foreach (var d in horiz)
            {
                var adj = airCell.Step(d);
                var adjFace = d.Opposite();
                if (net.TargetPort.Definition.CapturesAirborne && Accepts(net.TargetPort, adj, adjFace))
                {
                    key = BuildPortTargetKey(adj, net.TargetPort);
                    return true;
                }
                if (portLookup is not null)
                {
                    if (portLookup.TryGetValue((adj, adjFace), out var adjPorts))
                    {
                        for (int i = 0; i < adjPorts.Length; i++)
                        {
                            if (adjPorts[i].Definition.CapturesAirborne && Accepts(adjPorts[i], adj, adjFace))
                            {
                                key = BuildPortTargetKey(adj, adjPorts[i]);
                                return true;
                            }
                        }
                    }
                    continue;
                }
                foreach (var pid in layout.GetPlaceableIdsAt(adj))
                {
                    foreach (var p in layout.Placeables[pid].GetExternalPorts())
                    {
                        if (p.Definition.CapturesAirborne && Accepts(p, adj, adjFace))
                        {
                            key = BuildPortTargetKey(adj, p);
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        bool ReceivesTransport(TransportCell segment, GridCoord3D targetCell, Direction3D targetFace, Direction3D enterDir, bool allowVirtualDrop)
        {
            if (segment.EffectiveChannelId != net.EffectiveChannelId) return false;
            if (segment.PieceId is null)
                return (allowVirtualDrop || segment.Kind == TransportSegmentKind.BallisticArc)
                    && segment.Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc
                    && layout.Ruleset.SupportsFreefall;
            TransportPieceDef? nextPiece = pieceLookup is not null
                ? pieceLookup.GetValueOrDefault(segment.PieceId)
                : catalog.FirstOrDefault(p => p.Id == segment.PieceId);
            if (nextPiece?.Connections is not null && segment.PieceHeading is { } orientation &&
                segment.PieceOrigin is { } nextOrigin)
                return nextPiece.AcceptsInputAt(nextOrigin, orientation, targetCell, targetFace);
            return segment.PieceEntryCell == targetCell && segment.PieceEntryDirection == enterDir;
        }
    }
}