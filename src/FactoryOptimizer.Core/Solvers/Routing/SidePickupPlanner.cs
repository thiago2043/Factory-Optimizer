using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

/// <summary>Encaixa retiradas laterais entre uma linha existente e as posições de uma receita.</summary>
internal static class SidePickupPlanner
{
    private readonly record struct Relay(TransportPieceDef Piece, GridCoord3D Origin, Direction3D Heading, int OutputIndex);
    private sealed record Receiver(MachineInstance Machine, RecipeDef Recipe, RecipePosition Position, WorldPort[] Ports)
    {
        public string RouteId => $"pickup-{Machine.InstanceId}-{Position.BufferId}";
    }

    // O ramal guarda só a peça de retirada. A linha principal já contabiliza a vazão
    // na saída do produtor e ocupa todas as células percorridas pela pilha.
    public static int Connect(FactoryLayout layout, FactoryCatalog catalog, IEnumerable<TransportPieceDef> pieces,
        bool shareOutputs = false) =>
        ConnectCore(layout, catalog, pieces, shareOutputs, targetPriorities: null, maxAdditions: int.MaxValue);

    /// <summary>
    /// Identifica buffers sub-alimentados na simulação temporal (entrega abaixo de 95% da taxa nominal
    /// e sem fila aguardando fora) e tenta anexar uma retirada lateral adicional (<c>-reforco</c>) em cada um.
    /// </summary>
    public static int TryReinforceBottlenecks(
        FactoryLayout layout,
        FactoryCatalog catalog,
        IEnumerable<TransportPieceDef> pieces,
        TransportTimelineResult afterReport,
        int maxAdditions = 4)
    {
        if (maxAdditions <= 0 || afterReport.Seconds <= 1e-6) return 0;

        var machineReadings = afterReport.Machines
            .ToDictionary(m => m.MachineId, StringComparer.OrdinalIgnoreCase);
        var deliveredByRoute = afterReport.Deliveries
            .ToDictionary(d => d.RouteId, d => d.Units, StringComparer.OrdinalIgnoreCase);

        var starved = new List<(string MachineId, string BufferId, double DeficitRatio)>();
        foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>())
        {
            if (machine.AssignedRecipeIds.Count != 1 ||
                !catalog.Recipes.TryGetValue(machine.AssignedRecipeIds[0], out var recipe) ||
                recipe.InputPositions.Count < 2)
                continue;

            // 1–4 unidades na fila de um buffer saudável de máquina com 2 entradas não devem impedir reforçar o buffer faminto.
            if (machineReadings.TryGetValue(machine.InstanceId, out var reading) &&
                reading.WaitingUnitsOutside > 4)
                continue;

            double cyclesPerSec = recipe.CyclesPerSecond(machine.Definition, 1);
            foreach (var pos in recipe.InputPositions)
            {
                double expectedRate = pos.Quantity * cyclesPerSec;
                if (expectedRate <= 1e-9) continue;

                var portKeys = machine.GetExternalPorts()
                    .Where(p => machine.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == pos.BufferId)
                    .Select(p => p.Key)
                    .ToHashSet();
                double deliveredUnits = layout.Routes.Values
                    .Where(r => portKeys.Contains(r.TargetPort.Key))
                    .Sum(r => deliveredByRoute.GetValueOrDefault(r.NetId, 0));
                double actualRate = deliveredUnits / afterReport.Seconds;
                if (actualRate < 0.95 * expectedRate)
                    starved.Add((machine.InstanceId, pos.BufferId, (expectedRate - actualRate) / expectedRate));
            }
        }

        if (starved.Count == 0) return 0;
        // Mantém todos os buffers famintos ordenados por déficit para que o limite maxAdditions conte apenas reforços efetivamente anexados.
        var targetPriorities = new Dictionary<(string MachineId, string BufferId), double>();
        foreach (var (machineId, bufferId, deficitRatio) in starved)
        {
            var key = (machineId, bufferId);
            if (!targetPriorities.TryGetValue(key, out double current) || deficitRatio > current)
                targetPriorities[key] = deficitRatio;
        }

        return ConnectCore(layout, catalog, pieces, shareOutputs: false,
            targetPriorities: targetPriorities, maxAdditions: maxAdditions, suffix: "-reforco");
    }

    private static int ConnectCore(
        FactoryLayout layout,
        FactoryCatalog catalog,
        IEnumerable<TransportPieceDef> pieces,
        bool shareOutputs,
        IReadOnlyDictionary<(string MachineId, string BufferId), double>? targetPriorities,
        int maxAdditions,
        string suffix = "")
    {
        var registered = pieces.ToArray();
        var taps = registered.Where(p => p.TakeUnitsPerVolume > 0 && p.Connections is not null).ToArray();
        if (taps.Length == 0) return 0;
        var relays = registered.Where(p => IsRelay(p) && p.Connections is not null && p.BeltInputs.Count > 0)
            .OrderBy(p => IsBelt(p) ? 0 : 1).ThenBy(p => p.SweptLocalCells.Count).ThenBy(p => p.RoutingCost).ToArray();
        var lines = layout.Routes.Values.Where(r => !r.IsSidePickup)
            .SelectMany(r => r.Cells.Select((c, i) => (r, c, i)))
            .Where(u => u.c.PieceId is { } id && catalog.TransportPieces.TryGetValue(id, out var p) && (IsBelt(p) || IsDescendingRamp(p)))
            .ToLookup(u => u.c.Cell);
        if (lines.Count == 0) return 0;
        var pieceLookup = catalog.TransportPieces;
        var used = layout.Routes.Values.Select(r => r.TargetPort.Key).ToHashSet();
        bool reinforceMode = targetPriorities is not null;
        int count = 0;
        var receivers = layout.Placeables.Values.OfType<MachineInstance>()
            .Where(m => m.AssignedRecipeIds.Count == 1)
            .SelectMany(m => catalog.Recipes.GetValueOrDefault(m.AssignedRecipeIds[0]) is { } recipe
                ? recipe.InputPositions.Select(position => new Receiver(m, recipe, position,
                    m.GetExternalPorts().Where(p => m.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId ==
                        position.BufferId).ToArray()))
                : [])
            .Where(r => r.Ports.Length > 0).ToArray();
        if (reinforceMode)
        {
            receivers = receivers
                .Where(r => targetPriorities!.ContainsKey((r.Machine.InstanceId, r.Position.BufferId)))
                .OrderByDescending(r => targetPriorities![(r.Machine.InstanceId, r.Position.BufferId)])
                .ToArray();
        }
        foreach (var receiver in receivers)
        {
            if (count >= maxAdditions) break;
            if (!reinforceMode && receiver.Ports.Any(p => used.Contains(p.Key)))
            {
                continue;
            }

            var candidatePorts = reinforceMode
                ? receiver.Ports.Where(p => !used.Contains(p.Key)).ToArray()
                : receiver.Ports;
            if (candidatePorts.Length == 0) continue;

            var routes = TryConnect(candidatePorts, receiver.Ports, receiver.Position);
            if (routes is null) continue;
            foreach (var route in routes)
            {
                if (!IsConnected(layout, route, pieceLookup)) continue;
                if (reinforceMode)
                {
                    var beforePrio = TransportTopology.ResolveOutputPriorities(layout, registered, pieceLookup, catalog);
                    layout.SetRoute(route);
                    var afterPrio = TransportTopology.ResolveOutputPriorities(layout, registered, pieceLookup, catalog);
                    if (afterPrio.Conflicts.Count > beforePrio.Conflicts.Count ||
                        afterPrio.MissingInputs.Count > beforePrio.MissingInputs.Count)
                    {
                        layout.RemoveRoute(route.NetId);
                        continue;
                    }
                }
                else
                {
                    layout.SetRoute(route);
                }
                used.Add(route.TargetPort.Key);
                count++;
            }

            TransportRoute[]? TryConnect(WorldPort[] targets, WorldPort[] allBufferPorts, RecipePosition position)
            {
                TransportRoute[]? best = null;
                int bestSpill = int.MaxValue;
                int bestDistPenalty = int.MaxValue;
                int bestVerticalGap = int.MaxValue;
                int bestStraightPenalty = int.MaxValue;
                int firstContact = int.MaxValue;
                var mBounds = receiver.Machine.Bounds;
                int SpillOutsideMachine(IEnumerable<GridCoord3D> segCells, Direction3D pickupFace)
                {
                    bool checkX = pickupFace is Direction3D.North or Direction3D.South;
                    return segCells.Count(c => checkX
                        ? (c.X < mBounds.Min.X || c.X >= mBounds.MaxExclusive.X)
                        : (c.Z < mBounds.Min.Z || c.Z >= mBounds.MaxExclusive.Z));
                }
                // Usa todas as portas do buffer para validar saídas alternadas no reforço, mesmo se uma porta já estiver conectada.
                foreach (var target in targets)
                    Consider(target, target, allBufferPorts);
                if (best is not null && bestSpill == 0 && bestDistPenalty == 0 &&
                    bestVerticalGap == 0 && bestStraightPenalty == 0) return best;

                // Quando o receptor fica um nível abaixo, uma única esteira ou rampa descendente pode receber a queda e alimentar o buffer.
                foreach (var bridge in relays)
                {
                    foreach (var target in targets.Where(t => t.Definition.ChannelId == bridge.ChannelId))
                    foreach (var (output, index) in bridge.Connections!.Outputs.Select((port, i) => (port, i)))
                    foreach (var (origin, heading) in Placements(layout, target, bridge, output))
                    {
                        if (!AllowsHeading(bridge, heading) || !IsFree(bridge.ProjectSweptCells(origin, heading))) continue;
                        var relay = new Relay(bridge, origin, heading, index);
                        var entries = RelayInputs(relay).ToArray();
                        foreach (var entry in entries)
                            Consider(target, entry, entries, relay);
                    }
                    if (best is not null && bestSpill == 0 && bestDistPenalty == 0 &&
                        bestVerticalGap == 0 && bestStraightPenalty == 0) break;
                }
                return best;

                void Consider(WorldPort target, WorldPort inlet, WorldPort[] alternateInlets, Relay? relay = null)
                {
                    var bridgeCells = relay is { } bridge ? bridge.Piece.ProjectSweptCells(bridge.Origin, bridge.Heading) : null;
                    foreach (var piece in taps.Where(p => p.ChannelId == target.Definition.ChannelId))
                    foreach (var (output, index) in piece.Connections!.Outputs.Select((port, i) => (port, i)))
                    foreach (var (origin, heading) in Placements(layout, inlet, piece, output, relay?.Piece))
                    {
                        if (!AllowsHeading(piece, heading)) continue;
                        bool needsBelt = FactoryRuleEvaluator.RequiresBeltInput(layout, piece.Id, heading, piece.Tags);
                        if (needsBelt && !inlet.Definition.IsBeltInput) continue;
                        bool needsStraight = FactoryRuleEvaluator.RequiresStraightSidePickup(layout, piece.Id, heading, piece.Tags);
                        // As saídas alternadas alimentam o mesmo buffer, diretamente ou através da mesma esteira.
                        IEnumerable<WorldPort> Receivers(TransportPort port) => alternateInlets.Where(t =>
                            (!needsBelt || t.Definition.IsBeltInput) && Reaches(layout, origin, heading, piece, port, t, relay?.Piece));
                        bool dedicated = piece.Connections.Outputs.All(o => Receivers(o).Any());
                        bool canShare = shareOutputs && relay is null && piece.Connections.Distribution == OutputDistribution.RoundRobin &&
                            piece.Connections.Outputs.Count > 1;
                        if (!dedicated && !canShare) continue;
                        var cells = piece.ProjectSweptCells(origin, heading);
                        if (!IsFree(cells) || (bridgeCells is not null && cells.Any(bridgeCells.Contains))) continue;
                        foreach (var input in piece.LocalInputPorts.OrderBy(p => p.Cell.X).ThenBy(p => p.Cell.Z))
                        {
                            var face = TransportPieceDef.OrientFace(input.Face, heading);
                            if (face.IsVertical()) continue;
                            var entry = origin + TransportPieceDef.OrientOffset(input.Cell, heading);
                            int maxInDist = input.MaxHorizontalSight ?? 1;
                            for (int dist = 1; dist <= maxInDist; dist++)
                            {
                                var probe = entry.Step(face, dist);
                                if (dist > 1)
                                {
                                    var mid = entry.Step(face, dist - 1);
                                    if (!IsClearGapCell(layout, mid)) break;
                                }
                                foreach (var (line, belt, contact) in lines[probe])
                                {
                                    if (!IsValidSupplyCell(line, belt, face, pieceLookup, out bool rampStepOk) || !rampStepOk ||
                                        line.ChannelId != piece.ChannelId || !catalog.Items.TryGetValue(line.ItemId, out var item) ||
                                        !TagSet.MatchesReference(item.Id, item.Tags, position.ItemId) ||
                                        !target.Definition.AllowsItem(PortDirection.Input, line.ChannelId, item.Id, item.Tags)) continue;
                                    if (needsStraight && !HasValidSidePickupContinuation(layout, line, belt, pieceLookup)) continue;
                                    int spill = SpillOutsideMachine(bridgeCells is not null ? cells.Concat(bridgeCells) : cells, face);
                                    int distPenalty = dist - 1;
                                    // Prioriza troncos no mesmo nível do receptor e com continuação reta para evitar quedas desnecessárias e travamentos.
                                    int verticalGap = System.Math.Abs(probe.Y - target.WorldCell.Y);
                                    int straightPenalty = HasValidSidePickupContinuation(layout, line, belt, pieceLookup) ? 0 : 1;
                                    if (piece.Connections.Distribution == OutputDistribution.FirstCompatible &&
                                        TransportTopology.OrderTransportOutputs(layout, piece, heading).FirstOrDefault(i =>
                                            Receivers(piece.Connections.Outputs[i]).Any(t => t.Definition.AllowsItem(
                                                PortDirection.Input, line.ChannelId, item.Id, item.Tags)), -1) != index) continue;

                                    if (relay is { } link &&
                                        link.Piece.Connections!.Distribution == OutputDistribution.FirstCompatible &&
                                        link.Piece.Connections.Outputs.Count > 1)
                                    {
                                        var relayOrder = TransportTopology.OrderTransportOutputs(layout, link.Piece, link.Heading).ToArray();
                                        if (relayOrder.Length > 0 && relayOrder[0] != link.OutputIndex)
                                        {
                                            bool higherCaptured = false;
                                            var machineInputs = receiver.Machine.GetExternalPorts()
                                                .Where(p => p.Definition.Direction != PortDirection.Output &&
                                                            p.Definition.AllowsItem(PortDirection.Input, line.ChannelId, item.Id, item.Tags))
                                                .ToArray();
                                            foreach (int prioIdx in relayOrder)
                                            {
                                                if (prioIdx == link.OutputIndex) break;
                                                var prioOut = link.Piece.Connections.Outputs[prioIdx];
                                                if (machineInputs.Any(p => Reaches(layout, link.Origin, link.Heading, link.Piece, prioOut, p)))
                                                {
                                                    higherCaptured = true;
                                                    break;
                                                }
                                                var prioFace = TransportPieceDef.OrientFace(prioOut.Face, link.Heading);
                                                var prioNeighbor = (link.Origin + TransportPieceDef.OrientOffset(prioOut.ExitCell, link.Heading)).Step(prioFace);
                                                if (layout.GetRouteIdsAt(prioNeighbor).Count > 0 ||
                                                    layout.Space.IsCellOccupiedByAnchor(prioNeighbor) ||
                                                    layout.IsCellOccupiedByPlaceable(prioNeighbor))
                                                {
                                                    higherCaptured = true;
                                                    break;
                                                }
                                            }
                                            if (higherCaptured) continue;
                                        }
                                    }

                                    var matches = new List<(int Index, Receiver Receiver, WorldPort Port)> { (index, receiver, target) };
                                    if (!dedicated)
                                    {
                                        // Cada saída alternada precisa de um buffer válido para o mesmo item.
                                        // Mantém o Limit único nas duas rotas, com a mesma entrada e o mesmo tronco.
                                        for (int outputIndex = 0; outputIndex < piece.Connections.Outputs.Count; outputIndex++)
                                        {
                                            if (outputIndex == index) continue;
                                            var outputPort = piece.Connections.Outputs[outputIndex];
                                            var match = receivers
                                                .Where(r => !matches.Any(m => m.Receiver == r) &&
                                                    !r.Ports.Any(p => used.Contains(p.Key)) &&
                                                    TagSet.MatchesReference(item.Id, item.Tags, r.Position.ItemId))
                                                .SelectMany(r => r.Ports
                                                    .Where(p => p.Definition.AllowsItem(PortDirection.Input, line.ChannelId, item.Id, item.Tags) &&
                                                        (!needsBelt || p.Definition.IsBeltInput) &&
                                                        Reaches(layout, origin, heading, piece, outputPort, p))
                                                    .Select(p => (r, p)))
                                                .FirstOrDefault();
                                            if (match.r is null) break;
                                            matches.Add((outputIndex, match.r, match.p));
                                        }
                                        if (matches.Count != piece.Connections.Outputs.Count) continue;
                                    }
                                    if ((-matches.Count, spill, distPenalty, verticalGap, straightPenalty, contact)
                                        .CompareTo((-(best?.Length ?? 0), bestSpill, bestDistPenalty, bestVerticalGap, bestStraightPenalty, firstContact)) >= 0)
                                        continue;
                                    if (matches.Sum(m => m.Receiver.Position.Quantity *
                                            m.Receiver.Recipe.CyclesPerSecond(m.Receiver.Machine.Definition, 1)) >
                                        piece.MaxRatePerSecond + 1e-9 && matches.Count > 1) continue;
                                    bestSpill = spill;
                                    bestDistPenalty = distPenalty;
                                    bestVerticalGap = verticalGap;
                                    bestStraightPenalty = straightPenalty;
                                    firstContact = contact;
                                    best = matches.Select(match =>
                                    {
                                        var segments = BuildSegments(piece, origin, heading, match.Index, entry, face.Opposite(), sidePickup: true);
                                        if (relay is { } link)
                                            segments = segments.Concat(BuildSegments(link.Piece, link.Origin, link.Heading,
                                                link.OutputIndex, inlet.WorldCell, inlet.WorldFace.Opposite(), sidePickup: false));
                                        double rate = System.Math.Min(piece.MaxRatePerSecond, match.Receiver.Position.Quantity *
                                            match.Receiver.Recipe.CyclesPerSecond(match.Receiver.Machine.Definition, 1));
                                        string routeId = match.Receiver.RouteId;
                                        if (!string.IsNullOrEmpty(suffix))
                                        {
                                            int n = 1;
                                            do { routeId = n == 1 ? $"{match.Receiver.RouteId}{suffix}" : $"{match.Receiver.RouteId}{suffix}{n}"; n++; }
                                            while (layout.Routes.ContainsKey(routeId));
                                        }
                                        return new TransportRoute(routeId, item.Id, piece.Channel, rate, line.SourcePort, match.Port,
                                            segments.ToArray(), piece.RoutingCost + (relay?.Piece.RoutingCost ?? 0), customChannelId: piece.CustomChannelId);
                                    }).ToArray();
                                }
                            }
                        }
                    }
                }
            }
        }
        return count;

        bool IsFree(IEnumerable<GridCoord3D> cells) => cells.All(c => layout.Space.Contains(c) &&
            !layout.IsCellOccupiedByPlaceable(c) && !layout.Space.IsCellOccupiedByAnchor(c) && layout.GetRouteIdsAt(c).Count == 0);
    }

    private static IEnumerable<TransportCell> BuildSegments(TransportPieceDef piece, GridCoord3D origin,
        Direction3D heading, int index, GridCoord3D entry, Direction3D incoming, bool sidePickup)
    {
        var output = piece.Connections!.Outputs[index];
        var anchor = origin + TransportPieceDef.OrientOffset(output.Cell, heading);
        return piece.ProjectSweptCells(origin, heading).OrderBy(c => c == anchor).Select(c =>
            new TransportCell(c, incoming, TransportPieceDef.OrientFace(output.Face, heading), piece.Channel,
                piece.SegmentKind, piece.Id, piece.CustomChannelId, origin, piece.ObjectCount,
                heading, index, entry, incoming, IsSidePickup: sidePickup));
    }

    private static IEnumerable<WorldPort> RelayInputs(Relay relay)
    {
        var swept = relay.Piece.SweptLocalCells.ToHashSet();
        foreach (var input in relay.Piece.BeltInputs)
        {
            // Em relés inclinados com caixa cheia, entradas Up internas ficam cobertas pelo próprio corpo da peça.
            if (swept.Contains(input.Cell.Step(input.Face))) continue;
            var cell = relay.Origin + TransportPieceDef.OrientOffset(input.Cell, relay.Heading);
            var face = TransportPieceDef.OrientFace(input.Face, relay.Heading);
            yield return new WorldPort(new PortDef("belt", input.Cell, input.Face, PortDirection.Input,
                relay.Piece.Channel, customChannelId: relay.Piece.CustomChannelId, isBeltInput: true), cell, face);
        }
    }

    private static bool AllowsHeading(TransportPieceDef piece, Direction3D heading) =>
        piece.AllowedHeadings.Count == 0 || piece.AllowedHeadings.Contains(heading);

    // O ramal não adiciona blocos de queda à correia principal. A posição da
    // retirada vem da face de destino e do espaço livre até a altura da saída.
    private static IEnumerable<(GridCoord3D Origin, Direction3D Heading)> Placements(
        FactoryLayout layout, WorldPort target, TransportPieceDef piece, TransportPort port, TransportPieceDef? receiverPiece = null)
    {
        if (port.Face.IsVertical()) yield break;
        var contact = TransportTopology.InputContact(layout, target);
        int maxHoriz = port.MaxHorizontalSight ?? 1;
        if (!target.WorldFace.IsVertical())
        {
            var heading = Direction3D.East.RotateClockwiseY((int)target.WorldFace.Opposite() - (int)port.Face);
            var outFace = TransportPieceDef.OrientFace(port.Face, heading);
            for (int dist = 1; dist <= maxHoriz; dist++)
            {
                if (dist > 1 && !IsClearGapCell(layout, contact.Step(target.WorldFace, dist - 1))) break;
                yield return (contact.Step(target.WorldFace, dist) - TransportPieceDef.OrientOffset(port.ExitCell, heading), heading);
            }
            yield break;
        }
        if (target.WorldFace != Direction3D.Up || !layout.Ruleset.SupportsFreefall || !layout.Physics.AllowBackboardFreefall)
            yield break;
        var (id, tags) = receiverPiece is null ? FactoryRuleEvaluator.ElementAt(layout, target.WorldCell) :
            (receiverPiece.Id, receiverPiece.Tags);
        int space = layout.Space.OverallBounds.MaxExclusive.Y - target.WorldCell.Y - 1;
        var ownIds = layout.GetPlaceableIdsAt(target.WorldCell);
        string? ownId = ownIds.Count > 0 ? ownIds[0] : null;
        for (int turn = 0; turn < 4; turn++)
        {
            var heading = Direction3D.East.RotateClockwiseY(turn);
            var face = TransportPieceDef.OrientFace(port.Face, heading);
            var rules = FactoryRuleEvaluator.GetDropSightRules(layout, piece.Id, face, port.MaxDropSightHeight, piece.Tags);
            int? limit = rules is null ? port.MaxDropSightHeight : rules.ForReceiver(id, tags);
            int max = System.Math.Min(space, limit ?? space);
            for (int dy = 1; dy <= max; dy++)
            {
                var air = target.WorldCell.Step(Direction3D.Up, dy);
                if (!layout.Space.Contains(air)) break;
                bool occupiedByOther = layout.Space.IsCellOccupiedByAnchor(air) ||
                    layout.GetRouteIdsAt(air).Count > 0 ||
                    layout.GetPlaceableIdsAt(air).Any(pid => ownId is null || !string.Equals(pid, ownId, StringComparison.OrdinalIgnoreCase));
                if (occupiedByOther) break;
                for (int dist = 1; dist <= maxHoriz; dist++)
                {
                    if (dist > 1 && !IsClearGapCell(layout, air.Step(face.Opposite(), dist - 1))) break;
                    var exit = air.Step(face.Opposite(), dist);
                    yield return (exit - TransportPieceDef.OrientOffset(port.ExitCell, heading), heading);
                }
            }
        }
    }

    private static bool Reaches(FactoryLayout layout, GridCoord3D origin, Direction3D heading, TransportPieceDef piece,
        TransportPort port, WorldPort target, TransportPieceDef? receiverPiece = null) =>
        Placements(layout, target, piece, port, receiverPiece).Contains((origin, heading));

    private static bool IsBelt(TransportPieceDef piece) =>
        piece.IsFlatHorizontal && !piece.IsTeleporter && piece.TakeUnitsPerVolume == 0 && piece.StackSize == 1;

    private static bool IsDescendingRamp(TransportPieceDef piece) =>
        piece.SegmentKind == TransportSegmentKind.RampOrLiftDown && !piece.IsTeleporter && !piece.IsJunctionOnly &&
        piece.TakeUnitsPerVolume == 0 && piece.StackSize == 1;

    private static bool IsRelay(TransportPieceDef piece) =>
        IsBelt(piece) || (!piece.IsTeleporter && !piece.IsJunctionOnly &&
            piece.TakeUnitsPerVolume == 0 && piece.StackSize == 1 &&
            piece.Connections is { Outputs.Count: > 0 } && piece.BeltInputs.Count > 0 &&
            piece.Connections.Outputs.All(o => !o.Face.IsVertical() && o.Cell.Y == 0));

    private static bool IsLateral(TransportCell belt, Direction3D face) =>
        !face.IsVertical() && !belt.OutgoingDirection.IsVertical() &&
        belt.OutgoingDirection != face && belt.OutgoingDirection != face.Opposite();

    private static bool IsClearGapCell(FactoryLayout layout, GridCoord3D cell) =>
        layout.Space.Contains(cell) &&
        !layout.IsCellOccupiedByPlaceable(cell) &&
        !layout.Space.IsCellOccupiedByAnchor(cell) &&
        layout.GetRouteIdsAt(cell).Count == 0;

    private static bool IsValidSupplyCell(TransportRoute line, TransportCell supply, Direction3D pickupFace,
        IReadOnlyDictionary<string, TransportPieceDef> pieces, out bool onSolidRampStep)
    {
        onSolidRampStep = true;
        if (supply.PieceId is not { } id || !pieces.TryGetValue(id, out var piece)) return false;
        if (IsBelt(piece)) return IsLateral(supply, pickupFace);
        if (!IsDescendingRamp(piece)) return false;
        if (!IsLateral(supply, pickupFace)) return false;
        if (piece.Connections is null || supply.PieceOrigin is not { } origin || supply.PieceHeading is not { } heading)
            return false;
        // Só captura dos degraus diagonais com porta declarada, nunca do triângulo de ar vazio da rampa.
        var inverse = Direction3D.East.RotateClockwiseY((int)Direction3D.East - (int)heading);
        var local = TransportPieceDef.OrientOffset(supply.Cell - origin, inverse);
        onSolidRampStep = piece.HasDeclaredPortAtLocal(local);
        return onSolidRampStep;
    }

    /// <summary>
    /// Verifica se uma retirada lateral com retenção limitada (ex.: Limit Container) em uma esteira plana
    /// possui continuação em linha reta à frente ou descarrega diretamente na entrada frontal de um receptor,
    /// evitando o travamento do excedente. Rampas descendentes permitem passagem livre.
    /// </summary>
    internal static bool HasValidSidePickupContinuation(
        FactoryLayout layout, TransportRoute line, TransportCell supplyCell,
        IReadOnlyDictionary<string, TransportPieceDef> pieces)
    {
        if (supplyCell.PieceId is { } pid && pieces.TryGetValue(pid, out var supplyPiece) && IsDescendingRamp(supplyPiece))
            return true;

        var flow = supplyCell.OutgoingDirection;
        if (flow.IsVertical()) return false;
        var ahead = supplyCell.Cell.Step(flow);

        // Continuação em linha reta na mesma esteira ou em outra esteira alinhada no mesmo sentido.
        bool continuesStraight = line.Cells.Any(c =>
            c.Cell == ahead &&
            c.PieceId is not null &&
            c.Kind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc) &&
            c.OutgoingDirection == flow);
        if (continuesStraight) return true;

        // Esteira curta apontando diretamente para uma porta receptora (ex.: SellZone ou máquina).
        return line.TargetPort.WorldCell == ahead && line.TargetPort.WorldFace == flow.Opposite();
    }

    public static bool IsConnected(FactoryLayout layout, TransportRoute route, IReadOnlyDictionary<string, TransportPieceDef> pieces) =>
        IsConnected(layout, route, pieces, out _);

    public static bool IsConnected(FactoryLayout layout, TransportRoute route,
        IReadOnlyDictionary<string, TransportPieceDef> pieces, out string? failureCode)
    {
        failureCode = null;
        if (route.Cells.Count == 0) { failureCode = "SIDE_PICKUP_DISCONNECTED"; return false; }
        var cell = route.Cells[0];
        if (cell.PieceId is not { } id || !pieces.TryGetValue(id, out var tap) ||
            tap.TakeUnitsPerVolume <= 0 || tap.Connections is null ||
            cell.PieceOrigin is not { } origin || cell.PieceHeading is not { } heading ||
            cell.PieceEntryCell is not { } entry || cell.PieceEntryDirection is not { } direction ||
            !tap.TryFindInputPort(origin, heading, entry, direction.Opposite(), requireBelt: false, out _, out var inPort) ||
            cell.OutputIndex is not { } index || index < 0 || index >= tap.Connections.Outputs.Count)
        {
            failureCode = "SIDE_PICKUP_DISCONNECTED";
            return false;
        }
        var tapCells = route.Cells.TakeWhile(c => c.IsSidePickup && c.PieceId == id &&
            c.PieceOrigin == origin && c.PieceHeading == heading).ToArray();
        if (!tap.ProjectSweptCells(origin, heading).ToHashSet().SetEquals(tapCells.Select(c => c.Cell)))
        {
            failureCode = "SIDE_PICKUP_DISCONNECTED";
            return false;
        }

        var output = tap.Connections.Outputs[index];
        var target = layout.GetPlaceableIdsAt(route.TargetPort.WorldCell).Select(key => layout.Placeables[key]).OfType<MachineInstance>()
            .SelectMany(m => m.GetExternalPorts().Where(p => m.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId is not null))
            .FirstOrDefault(p => p.Key == route.TargetPort.Key);
        if (target.Definition is null) { failureCode = "SIDE_PICKUP_DISCONNECTED"; return false; }
        if (tapCells.Length == route.Cells.Count)
        {
            if ((FactoryRuleEvaluator.RequiresBeltInput(layout, tap.Id, heading, tap.Tags) && !target.Definition.IsBeltInput) ||
                !Reaches(layout, origin, heading, tap, output, target))
            {
                failureCode = "SIDE_PICKUP_DISCONNECTED";
                return false;
            }
        }
        else
        {
            var previousPiece = tap;
            var previousOrigin = origin;
            var previousHeading = heading;
            var previousOutput = output;
            int offset = tapCells.Length;
            while (offset < route.Cells.Count)
            {
                var bridge = route.Cells[offset];
                if (bridge.IsSidePickup || bridge.PieceId is not { } bridgeId || !pieces.TryGetValue(bridgeId, out var piece) ||
                    !IsRelay(piece) || piece.Connections is null || bridge.PieceOrigin is not { } bridgeOrigin ||
                    bridge.PieceHeading is not { } bridgeHeading || bridge.OutputIndex is not { } exit ||
                    exit < 0 || exit >= piece.Connections.Outputs.Count ||
                    bridge.PieceEntryCell is not { } inletCell || bridge.PieceEntryDirection is not { } incoming ||
                    !piece.AcceptsInputAt(bridgeOrigin, bridgeHeading, inletCell, incoming.Opposite(), requireBelt: true))
                {
                    failureCode = "SIDE_PICKUP_DISCONNECTED";
                    return false;
                }

                var bridgeCells = route.Cells.Skip(offset).TakeWhile(c => !c.IsSidePickup && c.PieceId == bridgeId &&
                    c.PieceOrigin == bridgeOrigin && c.PieceHeading == bridgeHeading).ToArray();
                if (!piece.ProjectSweptCells(bridgeOrigin, bridgeHeading).ToHashSet().SetEquals(bridgeCells.Select(c => c.Cell)))
                {
                    failureCode = "SIDE_PICKUP_DISCONNECTED";
                    return false;
                }

                // A próxima esteira precisa receber de fato a saída da peça anterior, inclusive nas curvas e quedas.
                var inlet = RelayInputs(new Relay(piece, bridgeOrigin, bridgeHeading, exit))
                    .FirstOrDefault(p => p.WorldCell == inletCell && p.WorldFace == incoming.Opposite());
                if (inlet.Definition is null || !Reaches(layout, previousOrigin, previousHeading, previousPiece, previousOutput, inlet, piece))
                {
                    failureCode = "SIDE_PICKUP_DISCONNECTED";
                    return false;
                }

                previousPiece = piece;
                previousOrigin = bridgeOrigin;
                previousHeading = bridgeHeading;
                previousOutput = piece.Connections.Outputs[exit];
                offset += bridgeCells.Length;
            }

            if (!Reaches(layout, previousOrigin, previousHeading, previousPiece, previousOutput, target))
            {
                failureCode = "SIDE_PICKUP_DISCONNECTED";
                return false;
            }
        }

        bool needsStraight = FactoryRuleEvaluator.RequiresStraightSidePickup(layout, tap.Id, heading, tap.Tags);
        int maxInDist = inPort.MaxHorizontalSight ?? 1;
        bool foundGeometry = false;
        for (int dist = 1; dist <= maxInDist; dist++)
        {
            if (dist > 1 && !IsClearGapCell(layout, entry.Step(direction.Opposite(), dist - 1))) break;
            var neighbor = entry.Step(direction.Opposite(), dist);
            foreach (var line in layout.GetRouteIdsAt(neighbor).Select(key => layout.Routes[key]))
            {
                if (line.IsSidePickup || line.SourcePort.Key != route.SourcePort.Key ||
                    line.ItemId != route.ItemId || line.ChannelId != route.ChannelId) continue;
                foreach (var c in line.Cells.Where(c => c.Cell == neighbor))
                {
                    if (!IsValidSupplyCell(line, c, direction, pieces, out bool rampStepOk) || !rampStepOk) continue;
                    foundGeometry = true;
                    if (!needsStraight || HasValidSidePickupContinuation(layout, line, c, pieces))
                        return true;
                }
            }
        }

        failureCode = foundGeometry && needsStraight
            ? "SIDE_PICKUP_REQUIRES_STRAIGHT_CONTINUATION"
            : "SIDE_PICKUP_DISCONNECTED";
        return false;
    }
}
