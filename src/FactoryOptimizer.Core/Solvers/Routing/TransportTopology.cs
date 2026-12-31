using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

public static class TransportTopology
{
    internal readonly record struct MachinePassage(string MachineId, WorldPort Input, WorldPort Output, bool Prioritized = false)
    {
        public IEnumerable<WorldPort> Ports => Input == Output ? [Input] : [Input, Output];
    }

    internal static Dictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> BuildPortLookup(FactoryLayout layout)
    {
        var map = new Dictionary<(GridCoord3D Cell, Direction3D Face), List<WorldPort>>();
        void Add(WorldPort p, GridCoord3D cell)
        {
            var key = (cell, p.WorldFace);
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<WorldPort>(1);
                map[key] = list;
            }
            list.Add(p);
        }

        foreach (var placeable in layout.Placeables.Values)
            foreach (var wp in placeable.GetExternalPorts())
            {
                Add(wp, wp.WorldCell);
                if (wp.Definition.Direction == PortDirection.Output) continue;
                var contact = InputContact(layout, wp);
                if (contact != wp.WorldCell)
                {
                    if (wp.WorldFace == Direction3D.Up)
                    {
                        for (var cur = wp.WorldCell.Step(Direction3D.Up); cur.Y <= contact.Y; cur = cur.Step(Direction3D.Up))
                            Add(wp, cur);
                    }
                    else
                    {
                        Add(wp, contact);
                    }
                }
            }

        foreach (var anchor in layout.Space.FixedAnchors)
            foreach (var wp in anchor.GetExternalPorts())
                Add(wp, wp.WorldCell);

        return map.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    // Só o próprio receptor pode cobrir a entrada. O caminho até a superfície ainda precisa estar livre.
    internal static GridCoord3D InputContact(FactoryLayout layout, WorldPort input)
    {
        var cell = input.WorldCell;
        var own = layout.GetPlaceableIdsAt(cell);
        if (own.Count == 0) return cell;
        while (layout.GetPlaceableIdsAt(cell.Step(input.WorldFace)).Contains(own[0]))
            cell = cell.Step(input.WorldFace);
        return cell;
    }

    // Permite contato em células intermediárias do próprio corpo da máquina ao longo da face Up
    // (ex.: queda dy=1 sobre esteira interna coberta por caixa sólida), mantendo DropAllowed em Accepts.
    internal static bool IsCoveredInputContact(FactoryLayout layout, WorldPort input, GridCoord3D targetCell)
    {
        if (input.WorldFace != Direction3D.Up) return false;
        if (targetCell.X != input.WorldCell.X || targetCell.Z != input.WorldCell.Z || targetCell.Y <= input.WorldCell.Y)
            return false;
        var own = layout.GetPlaceableIdsAt(input.WorldCell);
        if (own.Count == 0) return false;
        string ownId = own[0];
        for (int y = input.WorldCell.Y; y <= targetCell.Y; y++)
        {
            if (!layout.GetPlaceableIdsAt(new GridCoord3D(targetCell.X, y, targetCell.Z)).Contains(ownId))
                return false;
        }
        return true;
    }

    internal static IEnumerable<MachinePassage> MachinePassages(FactoryLayout layout)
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
        bool ignoreGlobal = FactoryRuleEvaluator.IgnoresGlobalOutputPriority(layout, machine.Definition.Id, heading, machine.Definition.Tags);
        var order = !ignoreGlobal && baseOrder.Count > 1 && machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible &&
            FactoryRuleEvaluator.ReversesOutputPriority(layout, machine.Definition.Id, heading, machine.Definition.Tags)
            ? baseOrder.Reverse() : baseOrder;
        var ordered = order.SelectMany(id => outputs[id]);
        return !ignoreGlobal && baseOrder.Count > 1 && machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible
            ? FactoryRuleEvaluator.OrderByOutputSide(layout, machine.Definition.Id, machine.Definition.Tags, ordered,
                p => p.WorldFace, p => p.WorldCell)
            : ordered;
    }

    public static IEnumerable<int> OrderTransportOutputs(FactoryLayout layout, TransportPieceDef piece, Direction3D heading)
    {
        var settings = piece.Connections!;
        var indices = Enumerable.Range(0, settings.Outputs.Count);
        if (settings.Distribution is not (OutputDistribution.FirstCompatible or OutputDistribution.RoundRobinByFace) ||
            settings.Outputs.Count < 2)
            return indices;
        if (settings.UseFixedLocalOutputPriority ||
            FactoryRuleEvaluator.IgnoresGlobalOutputPriority(layout, piece.Id, heading, piece.Tags))
            return indices;
        if (FactoryRuleEvaluator.ReversesOutputPriority(layout, piece.Id, heading, piece.Tags)) indices = indices.Reverse();
        return FactoryRuleEvaluator.OrderByOutputSide(layout, piece.Id, piece.Tags, indices,
            i => TransportPieceDef.OrientFace(settings.Outputs[i].Face, heading),
            i => TransportPieceDef.OrientOffset(settings.Outputs[i].ExitCell, heading));
    }

    /// <summary>
    /// Seleciona apenas o primeiro destino válido de cada face local (na ordem já ordenada por prioridade).
    /// </summary>
    internal static (int OutputIndex, string TargetKey, Direction3D LocalFace)[] SelectFaceWinners(
        TransportConnections settings, IReadOnlyList<(int OutputIndex, string TargetKey)> connected)
    {
        var seenFaces = new HashSet<Direction3D>();
        var winners = new List<(int OutputIndex, string TargetKey, Direction3D LocalFace)>(connected.Count);
        for (int i = 0; i < connected.Count; i++)
        {
            var item = connected[i];
            var localFace = settings.Outputs[item.OutputIndex].Face;
            if (seenFaces.Add(localFace))
                winners.Add((item.OutputIndex, item.TargetKey, localFace));
        }
        return winners.ToArray();
    }

    /// <summary>
    /// Calcula a fração esperada de vazão por destino conectado conforme a política da peça
    /// (FirstCompatible, RoundRobin uniforme ou ponderado, e RoundRobinByFace).
    /// </summary>
    internal static Dictionary<string, double> ComputeExpectedOutputShares(
        TransportConnections settings, IReadOnlyList<(int OutputIndex, string TargetKey)> connected)
    {
        var shares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (connected.Count == 0) return shares;

        if (settings.Distribution == OutputDistribution.FirstCompatible)
        {
            shares[connected[0].TargetKey] = 1.0;
            return shares;
        }

        if (settings.Distribution == OutputDistribution.RoundRobinByFace)
        {
            var winners = SelectFaceWinners(settings, connected);
            if (winners.Length == 0) return shares;
            double share = 1.0 / winners.Length;
            for (int i = 0; i < winners.Length; i++)
                shares[winners[i].TargetKey] = shares.GetValueOrDefault(winners[i].TargetKey) + share;
            return shares;
        }

        double totalWeight = 0.0;
        for (int i = 0; i < connected.Count; i++)
            totalWeight += settings.GetOutputWeight(connected[i].OutputIndex);

        if (totalWeight <= 1e-12)
        {
            double equal = 1.0 / connected.Count;
            for (int i = 0; i < connected.Count; i++)
                shares[connected[i].TargetKey] = shares.GetValueOrDefault(connected[i].TargetKey) + equal;
            return shares;
        }

        for (int i = 0; i < connected.Count; i++)
        {
            var c = connected[i];
            double w = settings.GetOutputWeight(c.OutputIndex);
            if (w > 0)
                shares[c.TargetKey] = shares.GetValueOrDefault(c.TargetKey) + (w / totalWeight);
        }
        return shares;
    }

    internal sealed class OutputResolution
    {
        public List<(string NetId, GridCoord3D Cell, bool Machine)> Conflicts { get; } = [];
        public List<(string NetId, GridCoord3D Cell, bool RequiresBelt)> MissingInputs { get; } = [];
        public HashSet<(string NetId, TransportCell Stage)> SkippedStages { get; } = [];
        public Dictionary<(string NetId, string PieceId, GridCoord3D Origin, Direction3D Heading), int> ChangedExits { get; } = [];
        public Dictionary<string, WorldPort> ChangedSources { get; } = [];
    }

    // Uma rota salva pode continuar fisicamente conectada e perder a prioridade após uma
    // rotação, uma mudança de regra ou a colocação de outro receptor ao lado da saída.
    internal static OutputResolution ResolveOutputPriorities(
        FactoryLayout layout, IReadOnlyList<TransportPieceDef> pieces, IReadOnlyDictionary<string, TransportPieceDef> pieceLookup,
        FactoryCatalog? catalog, IEnumerable<MachinePassage>? passages = null)
    {
        var result = new OutputResolution();
        if (layout.Routes.Count == 0) return result;
        var machines = layout.Placeables.Values.OfType<MachineInstance>()
            .Where(m => m.Definition.OutputPriority.Count > 1 &&
                m.Definition.OutputDistribution == OutputDistribution.FirstCompatible).ToArray();
        bool beltRules = layout.Physics.FactoryRules?.Any(r => r.Effect == FactoryRuleEffect.RequireBeltInput) == true;
        int maxDropReceiveBonus = pieces.Select(p => p.MaxDropReceiveBonus).DefaultIfEmpty(0).Max();
        bool checkTransport = pieces.Any(p =>
            p.Connections is { Distribution: OutputDistribution.FirstCompatible or OutputDistribution.RoundRobinByFace, Outputs.Count: > 1 } ||
            p.Connections?.Outputs.Any(o => o.ExitOffset is not null || o.BypassBeltInputRequirement) == true ||
            p.MaxOutputHorizontalSight > 1 || p.MaxInputHorizontalSight > 1 || p.MaxDropReceiveBonus > 0);
        if (machines.Length == 0 && !checkTransport && !beltRules) return result;

        var placedOutputs = machines.SelectMany(machine => machine.GetExternalPorts()
            .Where(port => port.Definition.Direction != PortDirection.Input).Select(port => (port.Key, Machine: machine)))
            .ToLookup(entry => entry.Key, entry => entry.Machine);
        var occupied = layout.Routes.Values.SelectMany(route => route.Cells).ToLookup(segment => segment.Cell);
        var machinePassages = (passages ?? MachinePassages(layout)).ToLookup(p => p.MachineId);
        var ports = BuildPortLookup(layout);
        foreach (var route in layout.Routes.Values)
        {
            if (route.NetId.StartsWith("manual-transport:", StringComparison.OrdinalIgnoreCase))
            {
                // A seta de uma peça avulsa indica a preferência, sem inventar um destino.
                if (route.Cells.FirstOrDefault() is { PieceId: { } manualId, PieceOrigin: { } start, PieceHeading: { } facing } &&
                    pieceLookup.TryGetValue(manualId, out var manual) &&
                    manual.Connections is { Distribution: OutputDistribution.FirstCompatible, Outputs.Count: > 1 })
                    result.ChangedExits[(route.NetId, manualId, start, facing)] = OrderTransportOutputs(layout, manual, facing).First();
                continue;
            }
            var tags = catalog?.Items.GetValueOrDefault(route.ItemId)?.Tags ?? TagSet.Empty;
            var source = route.SourcePort;
            // Uma porta do catálogo pode ter sido editada depois que a rota foi salva.
            var destination = route.TargetPort;
            if (ports.TryGetValue((destination.WorldCell, destination.WorldFace), out var currentPorts))
                destination = currentPorts.FirstOrDefault(p => p.Definition.Id == route.TargetPort.Definition.Id, destination);
            var net = new RouteNetRequest(route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                source, destination, route.CustomChannelId, tags);
            bool sourceNeedsBelt = beltRules && !route.IsSidePickup && FactoryRuleEvaluator.SourceRequiresBeltInput(layout, source);
            if (route.IsWirelessLink)
            {
                if (sourceNeedsBelt) result.MissingInputs.Add((route.NetId, source.WorldCell, true));
                continue;
            }
            // Uma retirada lateral compartilha a origem da linha principal sem escolher outra saída dela.
            var machine = route.IsSidePickup ? null : placedOutputs[source.Key].FirstOrDefault();
            if (machine is not null && !machine.AssignedRecipeIds.Any(recipeId =>
                catalog is null || catalog.Recipes.GetValueOrDefault(recipeId)?.GetOutputPort(route.ItemId, tags) is not null))
            {
                var outputs = OrderMachineOutputs(layout, machine, machine.GetExternalPorts()).Where(port =>
                    port.Definition.ChannelId == route.ChannelId && port.Definition.ItemFilter.Allows(route.ItemId, tags));
                bool Receiver(WorldPort port, out string key) => HasCompatibleReceiverWithTarget(layout,
                    port.WorldCell, port.WorldFace, net, pieces, cell => occupied[cell], out key,
                    ports, pieceLookup, port.Definition.MaxDropSightHeight, sourceNeedsBelt,
                    FactoryRuleEvaluator.GetDropSightRules(layout, port), maxDropReceiveBonus: maxDropReceiveBonus);
                foreach (var output in outputs)
                {
                    if (!Receiver(output, out var target)) continue;
                    // Duas faces podem alimentar o mesmo buffer ou a mesma zona de venda.
                    if (output.Key != source.Key)
                    {
                        result.ChangedSources[route.NetId] = output;
                        if (!Receiver(source, out var previous) || previous != target)
                            result.Conflicts.Add((route.NetId, output.WorldCell, true));
                    }
                    break;
                }
            }

            var stages = route.Cells.DistinctBy(c => (c.PieceId, c.PieceOrigin ?? c.Cell, c.PieceHeading)).ToList();
            // Uma saída alcançando outra linha não confirma a rota gravada.
            bool ReachesNextStage(int index, string? target, bool allowAirStage = false)
            {
                if (target is null) return false;
                for (; index < stages.Count; index++)
                {
                    var next = stages[index];
                    if (next.PieceId is not { } nextId)
                    {
                        if (allowAirStage && target == BuildTransportTargetKey(next, next.Cell)) return true;
                        continue;
                    }
                    if (next.Kind == TransportSegmentKind.MachineBypass)
                        return machinePassages[nextId].Any(p => p.IsUsedBy(next) &&
                            target == BuildPortTargetKey(layout, p.Input.WorldCell, p.Input));
                    return target == BuildTransportTargetKey(next, next.Cell);
                }
                return target == BuildPortTargetKey(layout, destination.WorldCell, destination);
            }

            bool ReachesFromBeltSource(WorldPort output, int nextStage) =>
                HasCompatibleReceiverWithTarget(layout, output.WorldCell, output.WorldFace, net, pieces,
                    cell => occupied[cell], out var receiver, ports, pieceLookup, output.Definition.MaxDropSightHeight,
                    requiresBelt: true, dropRules: FactoryRuleEvaluator.GetDropSightRules(layout, output),
                    maxDropReceiveBonus: maxDropReceiveBonus) &&
                ReachesNextStage(nextStage, receiver);

            if (sourceNeedsBelt && !ReachesFromBeltSource(result.ChangedSources.GetValueOrDefault(route.NetId, source), 0))
                result.MissingInputs.Add((route.NetId, source.WorldCell, true));
            for (int i = 0; i < stages.Count; i++)
            {
                var segment = stages[i];
                if (segment.PieceId is not { } id) continue;
                if (segment.Kind == TransportSegmentKind.MachineBypass)
                {
                    if (UsesLowerPriorityPassage(layout, machinePassages[id].Where(p => p.Prioritized), segment, net, pieces, cell => occupied[cell]))
                        result.Conflicts.Add((route.NetId, segment.Cell, true));
                    if (beltRules)
                    {
                        var passage = machinePassages[id].FirstOrDefault(p => p.IsUsedBy(segment));
                        if (passage.Output.Definition is not null && FactoryRuleEvaluator.SourceRequiresBeltInput(layout, passage.Output) &&
                            !ReachesFromBeltSource(passage.Output, i + 1))
                            result.MissingInputs.Add((route.NetId, passage.Output.WorldCell, true));
                    }
                    continue;
                }
                if (segment.OutputIndex is not { } used || segment.PieceOrigin is not { } origin ||
                    segment.PieceHeading is not { } heading || !pieceLookup.TryGetValue(id, out var piece) ||
                    piece.Connections is not { } settings || used < 0 || used >= settings.Outputs.Count) continue;
                var savedExit = settings.Outputs[used];
                bool needsBelt = beltRules && !savedExit.BypassBeltInputRequirement &&
                    FactoryRuleEvaluator.RequiresBeltInput(layout, id, heading, piece.Tags);
                bool priority = settings is { Distribution: OutputDistribution.FirstCompatible, Outputs.Count: > 1 };
                bool facePriority = settings is { Distribution: OutputDistribution.RoundRobinByFace, Outputs.Count: > 1 };
                bool hasHorizGap = (savedExit.MaxHorizontalSight ?? 1) > 1;
                if (!priority && !facePriority && !needsBelt && savedExit.ExitOffset is null && !hasHorizGap) continue;
                // Numa emenda de esteiras largas, as duas saídas podem entregar ao
                // mesmo receptor. A troca de lado por si só não interrompe o fluxo.
                var connected = ConnectedOutputTargets(layout, piece, origin, heading, net, pieces,
                    cell => occupied[cell], ports, pieceLookup).ToArray();
                var scopedConnected = facePriority
                    ? connected.Where(c => settings.Outputs[c.OutputIndex].Face == savedExit.Face).ToArray()
                    : connected;
                bool checkLocalPriority = priority || facePriority;
                var selected = checkLocalPriority && scopedConnected.Length > 0 ? scopedConnected[0] : scopedConnected.FirstOrDefault(c => c.OutputIndex == used);
                bool reachesNext = (needsBelt || savedExit.ExitOffset is not null || hasHorizGap) &&
                    ReachesNextStage(i + 1, selected.TargetKey, allowAirStage: !needsBelt);
                if ((needsBelt || savedExit.ExitOffset is not null) && !reachesNext &&
                    (!checkLocalPriority || selected.TargetKey is null || selected.OutputIndex == used))
                    result.MissingInputs.Add((route.NetId, origin + TransportPieceDef.OrientOffset(savedExit.ExitCell, heading), needsBelt));
                if (!checkLocalPriority) continue;
                if (scopedConnected.Length == 0 || scopedConnected[0].OutputIndex == used) continue;
                int preferred = scopedConnected[0].OutputIndex;
                result.ChangedExits[(route.NetId, id, origin, heading)] = preferred;
                if (reachesNext) continue;
                if (scopedConnected.Any(c => c.OutputIndex == used && c.TargetKey == scopedConnected[0].TargetKey)) continue;

                // Na curva, a saída preferida pode desembocar mais adiante na própria linha.
                // Só encurte a simulação se não saltar nenhuma operação sobre o item.
                int next = stages.FindIndex(i + 1, s => s.PieceId is not null &&
                    BuildTransportTargetKey(s, s.Cell) == scopedConnected[0].TargetKey);
                if (next < 0 || stages.Skip(i + 1).Take(next - i - 1).Any(s =>
                    s.Kind == TransportSegmentKind.MachineBypass || s.PieceId is { } p &&
                    pieceLookup.GetValueOrDefault(p) is { StackSize: > 1 } or { TakeUnitsPerVolume: > 0 }))
                {
                    var exit = origin + TransportPieceDef.OrientOffset(piece.Connections.Outputs[preferred].ExitCell, heading);
                    result.Conflicts.Add((route.NetId, exit, false));
                    continue;
                }
                while (i + 1 < next) result.SkippedStages.Add((route.NetId, stages[++i]));
            }
        }
        return result;
    }

    internal static bool AcceptsItem(this MachinePassage passage, string channelId, string itemId, TagSet tags) =>
        passage.Input.Definition.ChannelId == channelId &&
        passage.Input.Definition.ItemFilter.Allows(itemId, tags) && passage.Output.Definition.ItemFilter.Allows(itemId, tags);

    internal static bool SupportsRate(this MachinePassage passage, double rate) =>
        rate <= System.Math.Min(passage.Input.Definition.MaxRatePerSecond, passage.Output.Definition.MaxRatePerSecond) + 1e-9;

    internal static bool IsUsedBy(this MachinePassage passage, TransportCell cell) =>
        cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId == passage.MachineId &&
        (cell.MachineEntryPortId is null || cell.MachineEntryPortId == passage.Input.Definition.Id) &&
        (cell.MachineExitPortId is null || cell.MachineExitPortId == passage.Output.Definition.Id) &&
        cell.PieceEntryCell == passage.Input.WorldCell && cell.PieceEntryDirection == passage.Input.WorldFace.Opposite() &&
        cell.Cell == passage.Output.WorldCell && cell.OutgoingDirection == passage.Output.WorldFace;

    internal static bool IsSourceBlocked(FactoryLayout layout, WorldPort source, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        bool evaluatingCandidate = false, IReadOnlyDictionary<string, TransportPieceDef>? pieces = null)
    {
        if (layout.Physics.FactoryRules is not { Count: > 0 }) return false;
        var elements = layout.GetPlaceableIdsAt(source.WorldCell).Select(id => layout.Placeables[id]);
        if (layout.Space.FindAnchorAt(source.WorldCell) is { } anchor)
            elements = elements.Append(anchor);
        return elements.Any(element => element.GetExternalPorts().Any(port => port.WorldCell == source.WorldCell &&
                port.WorldFace == source.WorldFace && port.Definition.Id == source.Definition.Id) &&
            IsTransferBlocked(layout, FactoryRuleEvaluator.SubjectId(element), element.Origin,
                Direction3D.East.RotateClockwiseY(element.RotationQuarterTurns), transportAt, evaluatingCandidate,
                FactoryRuleEvaluator.SubjectTags(element),
                element is MachineInstance mi2 ? mi2.Definition.Size : (element is FixedAnchor fa ? fa.UnrotatedSize : null),
                pieces));
    }

    internal static bool IsTransferBlocked(FactoryLayout layout, string pieceId, GridCoord3D origin,
        Direction3D heading, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt, bool evaluatingCandidate = false,
        TagSet? tags = null, GridCoord3D? unrotatedSize = null, IReadOnlyDictionary<string, TransportPieceDef>? pieces = null) =>
        FactoryRuleEvaluator.FindViolation(layout, FactoryRuleEffect.BlockTransfer, pieceId, origin, heading,
            cell => transportAt(cell)
                .Where(segment => segment.PieceOrigin != origin || segment.PieceId != pieceId || segment.PieceHeading != heading)
                .Select(segment => segment.PieceId).OfType<string>(), evaluatingCandidate,
            subjectTags: tags ?? pieces?.GetValueOrDefault(pieceId)?.Tags, subjectUnrotatedSize: unrotatedSize, pieces: pieces) is not null;

    internal static bool IsVerticalDropSightClear(FactoryLayout layout, GridCoord3D startCell, int targetY)
    {
        for (int y = startCell.Y; y > targetY; y--)
        {
            var air = new GridCoord3D(startCell.X, y, startCell.Z);
            if (!layout.Space.Contains(air) || layout.IsCellOccupiedByPlaceable(air) || layout.Space.IsCellOccupiedByAnchor(air))
                return false;
        }
        return true;
    }

    internal static IEnumerable<(GridCoord3D Exit, int Distance, int Height)> ExcessiveDrops(FactoryLayout layout,
        TransportRoute route, IReadOnlyDictionary<string, TransportPieceDef> pieces, OutputResolution resolution)
    {
        if (route.IsWirelessLink || route.NetId.StartsWith("manual-transport:", StringComparison.OrdinalIgnoreCase)) yield break;
        var cells = route.Cells;
        if (!route.IsSidePickup)
        {
            var source = resolution.ChangedSources.GetValueOrDefault(route.NetId, route.SourcePort);
            if (Check(source.WorldCell, source.WorldFace, source.Definition.MaxDropSightHeight,
                FactoryRuleEvaluator.GetDropSightRules(layout, source), 0) is { } excess)
                yield return excess;
        }
        for (int i = 0; i < cells.Count; i++)
        {
            var segment = cells[i];
            if (segment.Kind == TransportSegmentKind.MachineBypass && segment.PieceId is { } machineId &&
                layout.Placeables.TryGetValue(machineId, out var entity) && segment.MachineExitPortId is { } portId)
            {
                var port = entity.GetExternalPorts().FirstOrDefault(p => p.Definition.Id == portId);
                if (port.Definition is not null && Check(port.WorldCell, port.WorldFace, port.Definition.MaxDropSightHeight,
                    FactoryRuleEvaluator.GetDropSightRules(layout, port), i + 1) is { } machineDrop)
                    yield return machineDrop;
                continue;
            }
            if (segment is not { PieceId: { } id, PieceOrigin: { } origin, PieceHeading: { } heading, OutputIndex: { } index } ||
                !pieces.TryGetValue(id, out var piece) || piece.Connections is not { } conn ||
                index < 0 || index >= conn.Outputs.Count || piece.GetUsedOutput(segment) is null) continue;
            int used = resolution.ChangedExits.GetValueOrDefault((route.NetId, id, origin, heading), index);
            var portDef = conn.Outputs[used];
            var cell = origin + TransportPieceDef.OrientOffset(portDef.ExitCell, heading);
            var face = TransportPieceDef.OrientFace(portDef.Face, heading);
            // A saída real pode diferir da célula gravada como fim da instância.
            int next = i + 1;
            while (next < cells.Count && cells[next].PieceId == id && cells[next].PieceOrigin == origin && cells[next].PieceHeading == heading) next++;
            if (Check(cell, face, portDef.MaxDropSightHeight, FactoryRuleEvaluator.GetDropSightRules(layout, id, face,
                portDef.MaxDropSightHeight, piece.Tags), next) is { } transportDrop)
                yield return transportDrop;
            i = next - 1;
        }

        (GridCoord3D, int, int)? Check(GridCoord3D exit, Direction3D face, int? original,
            FactoryRuleEvaluator.DropSightRules? rules, int next)
        {
            if (original is null && rules is null) return null;
            bool inAir = false;
            while (next < cells.Count && (resolution.SkippedStages.Contains((route.NetId, cells[next])) ||
                cells[next].Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc))
            {
                // Um vão horizontal exclusivo de container não conta como queda vertical.
                inAir |= cells[next].Kind == TransportSegmentKind.BallisticArc ||
                    (cells[next].Kind == TransportSegmentKind.FreefallDrop && cells[next].OutgoingDirection.IsVertical());
                next++;
            }
            var target = route.TargetPort;
            var entry = target.WorldCell;
            bool receivesFromAbove = target.WorldFace == Direction3D.Up;
            int dropBonus = 0;
            var (id, tags) = FactoryRuleEvaluator.ElementAt(layout, entry);
            if (next < cells.Count)
            {
                var segment = cells[next];
                entry = segment.PieceEntryCell ?? segment.Cell;
                receivesFromAbove = segment.PieceEntryDirection == Direction3D.Down;
                if (segment.Kind == TransportSegmentKind.MachineBypass) (id, tags) = FactoryRuleEvaluator.ElementAt(layout, entry);
                else
                {
                    id = segment.PieceId;
                    var landPiece = id is not null ? pieces.GetValueOrDefault(id) : null;
                    tags = landPiece?.Tags;
                    if (landPiece?.Connections is not null && segment.PieceOrigin is { } lo &&
                        segment.PieceHeading is { } lh && segment.PieceEntryCell is { } le &&
                        segment.PieceEntryDirection is { } ld &&
                        landPiece.TryFindInputPort(lo, lh, le, ld.Opposite(), requireBelt: false, out _, out var landPort))
                    {
                        dropBonus = landPort.DropReceiveBonus;
                    }
                }
            }
            if (!inAir && !receivesFromAbove) return null;
            int distance = exit.Step(face).Y - entry.Y;
            if (distance <= 0) return null;
            int? limit = rules is null
                ? (original is int origH ? origH + dropBonus : null)
                : rules.ForReceiver(id, tags, dropBonus);
            return (limit is int height && distance > height) ? (exit, distance, height) : null;
        }
    }

    internal static IEnumerable<int> ConnectedOutputs(FactoryLayout layout, TransportPieceDef piece,
        GridCoord3D origin, Direction3D heading, RouteNetRequest net, IReadOnlyList<TransportPieceDef> catalog,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null) =>
        ConnectedOutputTargets(layout, piece, origin, heading, net, catalog, transportAt, portLookup, pieceLookup)
            .Select(entry => entry.OutputIndex);

    internal static IEnumerable<(int OutputIndex, string TargetKey)> ConnectedOutputTargets(FactoryLayout layout, TransportPieceDef piece,
        GridCoord3D origin, Direction3D heading, RouteNetRequest net, IReadOnlyList<TransportPieceDef> catalog,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null)
    {
        var outputs = piece.Connections!.Outputs;
        bool needsBelt = FactoryRuleEvaluator.RequiresBeltInput(layout, piece.Id, heading, piece.Tags);
        int maxDropReceiveBonus = pieceLookup is { Count: > 0 }
            ? pieceLookup.Values.Select(p => p.MaxDropReceiveBonus).DefaultIfEmpty(0).Max()
            : catalog.Select(p => p.MaxDropReceiveBonus).DefaultIfEmpty(0).Max();
        foreach (int i in OrderTransportOutputs(layout, piece, heading))
        {
            var cell = origin + TransportPieceDef.OrientOffset(outputs[i].ExitCell, heading);
            var direction = TransportPieceDef.OrientFace(outputs[i].Face, heading);
            bool portNeedsBelt = needsBelt && !outputs[i].BypassBeltInputRequirement;
            if (HasCompatibleReceiverWithTarget(layout, cell, direction, net, catalog, neighbor => transportAt(neighbor).Where(segment =>
                segment.PieceId != piece.Id || segment.PieceOrigin != origin || segment.PieceHeading != heading),
                out string targetKey, portLookup, pieceLookup, outputs[i].MaxDropSightHeight, portNeedsBelt,
                FactoryRuleEvaluator.GetDropSightRules(layout, piece.Id, direction, outputs[i].MaxDropSightHeight, piece.Tags),
                outputHorizontalSight: outputs[i].MaxHorizontalSight ?? 1, maxDropReceiveBonus: maxDropReceiveBonus))
                yield return (i, targetKey);
        }
    }

    internal static WorldPort? FirstConnectedOutput(FactoryLayout layout, IEnumerable<WorldPort> outputs, RouteNetRequest net,
        IReadOnlyList<TransportPieceDef> catalog, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null)
    {
        int maxDropReceiveBonus = pieceLookup is { Count: > 0 }
            ? pieceLookup.Values.Select(p => p.MaxDropReceiveBonus).DefaultIfEmpty(0).Max()
            : catalog.Select(p => p.MaxDropReceiveBonus).DefaultIfEmpty(0).Max();
        foreach (var output in outputs)
            if (HasCompatibleReceiverWithTarget(layout, output.WorldCell, output.WorldFace, net, catalog, transportAt, out _,
                portLookup, pieceLookup, output.Definition.MaxDropSightHeight, FactoryRuleEvaluator.SourceRequiresBeltInput(layout, output),
                FactoryRuleEvaluator.GetDropSightRules(layout, output), maxDropReceiveBonus: maxDropReceiveBonus))
                return output;
        return null;
    }

    /// <summary>
    /// Identifica pontos onde uma saída horizontal encontra um receptor em ΔY=0 e uma rampa diferente
    /// imediatamente abaixo em ΔY=-1, cuja prioridade no jogo depende da ordem de construção.
    /// </summary>
    internal static IEnumerable<(string NetId, GridCoord3D ExitCell, BuildGuidePieceKey Source,
        BuildGuidePieceKey SameLevel, BuildGuidePieceKey Below, BuildGuidePieceKey? RouteReceiver)>
        DetectAmbiguousBuildOrderReceivers(FactoryLayout layout, IReadOnlyDictionary<string, TransportPieceDef> pieceLookup)
    {
        if (!layout.Ruleset.SupportsFreefall || layout.Routes.Count == 0 || pieceLookup.Count == 0) yield break;
        var occupied = layout.Routes.Values.SelectMany(route => route.Cells).ToLookup(seg => seg.Cell);

        foreach (var route in layout.Routes.Values)
        {
            if (route.IsWirelessLink || route.IsDirectCoupling ||
                route.NetId.StartsWith("manual-transport:", StringComparison.OrdinalIgnoreCase))
                continue;

            var seenInst = new HashSet<(BuildGuidePieceKey Piece, int OutputIndex)>();
            for (int i = 0; i < route.Cells.Count; i++)
            {
                var seg = route.Cells[i];
                if (PlacedPiece(seg) is not { } source || seg.OutputIndex is not { } outIdx ||
                    !seenInst.Add((source, outIdx)) ||
                    !pieceLookup.TryGetValue(source.PieceId, out var piece) ||
                    piece.Connections is not { } conn ||
                    outIdx < 0 || outIdx >= conn.Outputs.Count)
                    continue;

                var port = conn.Outputs[outIdx];
                var face = TransportPieceDef.OrientFace(port.Face, source.Heading);
                if (face.IsVertical()) continue;

                var exitCell = source.Origin + TransportPieceDef.OrientOffset(port.ExitCell, source.Heading);
                var neighbor = exitCell.Step(face);
                var below = neighbor.Step(Direction3D.Down);
                if (!layout.Space.Contains(below) || !occupied.Contains(below)) continue;

                bool requiresBelt = FactoryRuleEvaluator.RequiresBeltInput(layout, piece.Id, source.Heading, piece.Tags);
                var direct = occupied[neighbor].Select(PlacedPiece).FirstOrDefault(other =>
                    other is { } candidate && candidate != source &&
                    pieceLookup.TryGetValue(candidate.PieceId, out var receiver) &&
                    receiver.ChannelId == route.ChannelId &&
                    receiver.AcceptsInputAt(candidate.Origin, candidate.Heading, neighbor, face.Opposite(), requiresBelt));
                if (direct is not { } sameLevel) continue;

                // A rota diz qual receptor deve receber, inclusive quando desce pelo vão.
                int next = i + 1;
                while (next < route.Cells.Count && (PlacedPiece(route.Cells[next]) == source ||
                    route.Cells[next].Kind == TransportSegmentKind.FreefallDrop))
                    next++;
                var routeReceiver = next < route.Cells.Count ? PlacedPiece(route.Cells[next]) : null;
                var sight = port.MaxDropSightHeight;
                var dropRules = FactoryRuleEvaluator.GetDropSightRules(layout, piece.Id, face, sight, piece.Tags);
                if ((dropRules is null ? sight : dropRules.SearchHeight) == 0) continue;

                foreach (var comp in occupied[below].Select(PlacedPiece).Distinct())
                {
                    if (comp is not { } lower || lower == source || lower == sameLevel)
                        continue;
                    if (!pieceLookup.TryGetValue(lower.PieceId, out var cDef) ||
                        cDef.SegmentKind is not (TransportSegmentKind.RampOrLiftDown or TransportSegmentKind.RampOrLiftUp) ||
                        cDef.ChannelId != route.ChannelId)
                        continue;
                    if (!cDef.TryFindInputPort(lower.Origin, lower.Heading, below, Direction3D.Up, requiresBelt,
                            out int depth, out var inPort))
                        continue;
                    int? limit = dropRules is null
                        ? (sight is int s ? s + inPort.DropReceiveBonus : null)
                        : dropRules.ForReceiver(cDef.Id, cDef.Tags, inPort.DropReceiveBonus);
                    if (limit is null || 1 + depth <= limit.Value)
                        yield return (route.NetId, exitCell, source, sameLevel, lower, routeReceiver);
                }
            }
        }

        static BuildGuidePieceKey? PlacedPiece(TransportCell cell) =>
            cell is { PieceId: { } id, PieceOrigin: { } origin, PieceHeading: { } heading } &&
            cell.Kind != TransportSegmentKind.MachineBypass
                ? new BuildGuidePieceKey(id, origin, heading)
                : null;
    }

    internal static bool UsesLowerPriorityPassage(FactoryLayout layout, IEnumerable<MachinePassage> passages,
        TransportCell segment, RouteNetRequest net, IReadOnlyList<TransportPieceDef> catalog,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt)
    {
        var compatible = passages.Where(passage =>
            passage.AcceptsItem(net.EffectiveChannelId, net.ItemId, net.ItemTags ?? TagSet.Empty)).ToArray();
        return compatible.Where(passage => passage.IsUsedBy(segment)).Any(used =>
            FirstConnectedOutput(layout, compatible.Where(passage => passage.Input == used.Input).Select(passage => passage.Output),
                net, catalog, transportAt) is { } selected && used.Output != selected);
    }

    private static string BuildTransportTargetKey(TransportCell seg, GridCoord3D targetCell) =>
        seg.PieceId is not null && seg.PieceOrigin.HasValue && seg.PieceHeading.HasValue
            ? $"piece:{seg.PieceId}@{seg.PieceOrigin.Value}:{seg.PieceHeading.Value}"
            : $"transport:{seg.PieceId ?? "drop"}@{targetCell}";

    private static string BuildPortTargetKey(FactoryLayout layout, GridCoord3D targetCell, WorldPort port)
    {
        foreach (var pid in layout.GetPlaceableIdsAt(targetCell))
        {
            if (layout.Placeables[pid] is MachineInstance mi)
            {
                if (mi.Definition.IsBypassInput(port.Definition.Id))
                    return $"machine:{mi.InstanceId}:pass:{port.Definition.Id}";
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

    private static bool HasCompatibleReceiverWithTarget(FactoryLayout layout, GridCoord3D cell, Direction3D direction, RouteNetRequest net,
        IReadOnlyList<TransportPieceDef> catalog, Func<GridCoord3D, IEnumerable<TransportCell>> transportAt,
        out string targetKey,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]>? portLookup = null,
        IReadOnlyDictionary<string, TransportPieceDef>? pieceLookup = null,
        int? maxDropSightHeight = null, bool requiresBelt = false, FactoryRuleEvaluator.DropSightRules? dropRules = null,
        int outputHorizontalSight = 1, int maxDropReceiveBonus = 0)
    {
        targetKey = string.Empty;
        var neighbor = cell.Step(direction);
        var oppFace = direction.Opposite();
        var itemTags = net.ItemTags ?? TagSet.Empty;
        if (requiresBelt) maxDropSightHeight ??= neighbor.Y - layout.Space.OverallBounds.Min.Y;
        int? searchHeight = dropRules is null ? maxDropSightHeight : dropRules.SearchHeight;
        if (requiresBelt) searchHeight ??= neighbor.Y - layout.Space.OverallBounds.Min.Y;

        if (TryFindPortReceiverAt(neighbor, oppFace, out targetKey)) return true;

        bool physicalTransportAtNeighbor = false;
        foreach (var segment in transportAt(neighbor))
        {
            if (segment.PieceId is not null) physicalTransportAtNeighbor = true;
            if (ReceivesTransport(segment, neighbor, oppFace, direction, allowVirtualDrop: maxDropSightHeight is null, horizontalDistance: 1))
            {
                targetKey = BuildTransportTargetKey(segment, neighbor);
                return true;
            }
        }

        if (searchHeight != 0 && layout.Ruleset.SupportsFreefall && !direction.IsVertical())
        {
            if (TryFindPortReceiverAt(neighbor, Direction3D.Up, out targetKey, coveredOnly: true)) return true;
            foreach (var segment in transportAt(neighbor))
                if (ReceivesTransport(segment, neighbor, Direction3D.Up, Direction3D.Down, allowVirtualDrop: false, coveredOnly: true))
                {
                    targetKey = BuildTransportTargetKey(segment, neighbor);
                    return true;
                }
        }
        bool neighborClearForSight = layout.Space.Contains(neighbor) &&
            !layout.IsCellOccupiedByPlaceable(neighbor) &&
            !layout.Space.IsCellOccupiedByAnchor(neighbor) &&
            !physicalTransportAtNeighbor;
        if (searchHeight is int maxH && maxH > 0 && layout.Ruleset.SupportsFreefall && direction != Direction3D.Up && neighborClearForSight)
        {
            int verticalLimit = System.Math.Min(maxH + maxDropReceiveBonus, neighbor.Y - layout.Space.OverallBounds.Min.Y);
            for (int dy = 1; dy <= verticalLimit; dy++)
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

        // Alcance horizontal com 1 bloco vazio (exclusivo de peças/portas com MaxHorizontalSight >= 2).
        if (!direction.IsVertical() && neighborClearForSight)
        {
            var farCell = neighbor.Step(direction);
            if (layout.Space.Contains(farCell))
            {
                if (outputHorizontalSight >= 2 && TryFindPortReceiverAt(farCell, oppFace, out targetKey))
                    return true;

                bool physicalTransportAtFar = false;
                foreach (var segment in transportAt(farCell))
                {
                    if (segment.PieceId is not null) physicalTransportAtFar = true;
                    if (segment.PieceId is not null &&
                        ReceivesTransport(segment, farCell, oppFace, direction, allowVirtualDrop: false, horizontalDistance: 2))
                    {
                        targetKey = BuildTransportTargetKey(segment, farCell);
                        return true;
                    }
                }

                if (outputHorizontalSight >= 2 && searchHeight != 0 && layout.Ruleset.SupportsFreefall)
                {
                    if (TryFindPortReceiverAt(farCell, Direction3D.Up, out targetKey, coveredOnly: true))
                        return true;
                    foreach (var segment in transportAt(farCell))
                        if (segment.PieceId is not null &&
                            ReceivesTransport(segment, farCell, Direction3D.Up, Direction3D.Down, allowVirtualDrop: false, coveredOnly: true))
                        {
                            targetKey = BuildTransportTargetKey(segment, farCell);
                            return true;
                        }

                    if (searchHeight is int farMaxH && farMaxH > 0 &&
                        !layout.IsCellOccupiedByPlaceable(farCell) &&
                        !layout.Space.IsCellOccupiedByAnchor(farCell) &&
                        !physicalTransportAtFar)
                    {
                        int farLimit = System.Math.Min(farMaxH + maxDropReceiveBonus, farCell.Y - layout.Space.OverallBounds.Min.Y);
                        for (int dy = 1; dy <= farLimit; dy++)
                        {
                            var dropFar = new GridCoord3D(farCell.X, farCell.Y - dy, farCell.Z);
                            if (!layout.Space.Contains(dropFar)) break;

                            if (TryFindPortReceiverAt(dropFar, Direction3D.Up, out targetKey)) return true;

                            bool blockedFar = false;
                            foreach (var segment in transportAt(dropFar))
                            {
                                if (segment.PieceId is null) continue;
                                blockedFar = true;
                                if (ReceivesTransport(segment, dropFar, Direction3D.Up, Direction3D.Down, allowVirtualDrop: false))
                                {
                                    targetKey = BuildTransportTargetKey(segment, dropFar);
                                    return true;
                                }
                            }

                            if (blockedFar || layout.IsCellOccupiedByPlaceable(dropFar) || layout.Space.IsCellOccupiedByAnchor(dropFar))
                                break;
                        }
                    }
                }
            }
        }

        return false;

        bool TryFindPortReceiverAt(GridCoord3D targetCell, Direction3D targetFace, out string key, bool coveredOnly = false)
        {
            key = string.Empty;
            if (Accepts(net.TargetPort, targetCell, targetFace, coveredOnly))
            {
                key = BuildPortTargetKey(layout, net.TargetPort.WorldCell, net.TargetPort);
                return true;
            }
            if (portLookup is not null)
            {
                if (portLookup.TryGetValue((targetCell, targetFace), out var ports))
                {
                    for (int i = 0; i < ports.Length; i++)
                    {
                        if (Accepts(ports[i], targetCell, targetFace, coveredOnly))
                        {
                            key = BuildPortTargetKey(layout, targetCell, ports[i]);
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
                    if (Accepts(p, targetCell, targetFace, coveredOnly))
                    {
                        key = BuildPortTargetKey(layout, targetCell, p);
                        return true;
                    }
                }
            }
            if (layout.Space.FindAnchorAt(targetCell) is { } anc)
            {
                foreach (var p in anc.GetExternalPorts())
                {
                    if (Accepts(p, targetCell, targetFace, coveredOnly))
                    {
                        key = $"anchor:{anc.InstanceId}";
                        return true;
                    }
                }
            }
            return false;
        }

        bool Accepts(WorldPort port, GridCoord3D targetCell, Direction3D targetFace, bool coveredOnly = false)
        {
            if (port.WorldFace != targetFace || port.Definition.Direction == PortDirection.Output ||
                (requiresBelt && !port.Definition.IsBeltInput) || port.Definition.ChannelId != net.EffectiveChannelId ||
                !port.Definition.ItemFilter.Allows(net.ItemId, itemTags) ||
                (coveredOnly && port.WorldCell == targetCell)) return false;
            if (port.WorldCell != targetCell &&
                InputContact(layout, port) != targetCell &&
                !IsCoveredInputContact(layout, port, targetCell)) return false;
            if (targetFace != Direction3D.Up && targetCell.Y == neighbor.Y) return true;
            var (id, tags) = FactoryRuleEvaluator.ElementAt(layout, port.WorldCell);
            return DropAllowed(neighbor.Y - port.WorldCell.Y, id, tags);
        }

        bool DropAllowed(int distance, string? id, TagSet? tags = null, int dropReceiveBonus = 0)
        {
            int? limit = dropRules is null
                ? (maxDropSightHeight is int baseH ? baseH + dropReceiveBonus : null)
                : dropRules.ForReceiver(id, tags, dropReceiveBonus);
            return limit is null || distance <= limit;
        }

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
                    key = BuildPortTargetKey(layout, adj, net.TargetPort);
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
                                key = BuildPortTargetKey(layout, adj, adjPorts[i]);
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
                            key = BuildPortTargetKey(layout, adj, p);
                            return true;
                        }
                    }
                }
                if (layout.Space.FindAnchorAt(adj) is { } anchor && anchor.GetExternalPorts()
                    .Any(p => p.Definition.CapturesAirborne && Accepts(p, adj, adjFace)))
                {
                    key = $"anchor:{anchor.InstanceId}";
                    return true;
                }
            }
            return false;
        }

        bool ReceivesTransport(TransportCell segment, GridCoord3D targetCell, Direction3D targetFace, Direction3D enterDir,
            bool allowVirtualDrop, bool coveredOnly = false, int horizontalDistance = 1)
        {
            if (segment.EffectiveChannelId != net.EffectiveChannelId) return false;
            if (segment.PieceId is null)
                return horizontalDistance == 1 && !requiresBelt && (allowVirtualDrop || segment.Kind == TransportSegmentKind.BallisticArc)
                    && segment.Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc
                    && layout.Ruleset.SupportsFreefall;
            TransportPieceDef? nextPiece = pieceLookup is not null
                ? pieceLookup.GetValueOrDefault(segment.PieceId)
                : catalog.FirstOrDefault(p => p.Id == segment.PieceId);
            if (nextPiece?.Connections is not null && segment.PieceHeading is { } orientation &&
                segment.PieceOrigin is { } nextOrigin)
            {
                if (!nextPiece.TryFindInputPort(nextOrigin, orientation, targetCell, targetFace, requiresBelt, out int depth, out var inPort))
                    return false;
                if (nextPiece.Connections.InputInterferenceRules is { Count: > 0 } &&
                    nextPiece.TryFindDeclaredInputIndex(nextOrigin, orientation, targetCell, targetFace, out int inIdx, out _) &&
                    TransportInputRules.IsInputBlockedByInterference(layout, nextPiece, nextOrigin, orientation, inIdx, transportAt))
                    return false;
                if (targetFace == Direction3D.Up)
                    return (!coveredOnly || depth > 0) && DropAllowed(neighbor.Y - targetCell.Y + depth, nextPiece.Id, nextPiece.Tags, inPort.DropReceiveBonus);
                int effHoriz = System.Math.Max(outputHorizontalSight, inPort.MaxHorizontalSight ?? 1);
                return horizontalDistance + depth <= effHoriz;
            }
            return horizontalDistance == 1 && !requiresBelt && !coveredOnly && segment.PieceEntryCell == targetCell && segment.PieceEntryDirection == enterDir &&
                (targetFace != Direction3D.Up || DropAllowed(neighbor.Y - targetCell.Y, segment.PieceId));
        }
    }
}
