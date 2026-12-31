using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Solvers.Routing;

/// <summary>
/// Regras físicas genéricas de entrada para peças de transporte com múltiplas portas declaradas:
/// bloqueio condicional por interferência de fontes individuais e alcance vertical estendido (dist = 2).
/// </summary>
internal static class TransportInputRules
{
    private static readonly Direction3D[] HorizontalDirections =
    [
        Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West
    ];

    /// <summary>
    /// Retorna <c>true</c> se a entrada declarada <paramref name="inputIndex"/> estiver bloqueada
    /// por alguma <see cref="InputInterferenceRule"/> considerando os transmissores físicos adjacentes.
    /// </summary>
    public static bool IsInputBlockedByInterference(
        FactoryLayout layout,
        TransportPieceDef piece,
        GridCoord3D origin,
        Direction3D heading,
        int inputIndex,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt)
    {
        if (inputIndex < 0 || piece.Connections?.InputInterferenceRules is not { Count: > 0 } rules)
            return false;

        IReadOnlyList<TransportPort> declared = piece.Connections.InputPorts is { Count: > 0 } ip
            ? ip
            : piece.LocalInputPorts.ToArray();

        for (int r = 0; r < rules.Count; r++)
        {
            var rule = rules[r];
            if (rule.BlockedInputIndex != inputIndex) continue;

            var touchedInputsBySource = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D? Heading), HashSet<int>>();
            for (int i = 0; i < declared.Count; i++)
            {
                var port = declared[i];
                if (port.Face != rule.InputFace) continue;

                var worldCell = origin + TransportPieceDef.OrientOffset(port.Cell, heading);
                var worldFace = TransportPieceDef.OrientFace(port.Face, heading);
                var adj = worldCell.Step(worldFace);

                foreach (var seg in transportAt(adj))
                {
                    if (seg.PieceId is null) continue;
                    var segOrigin = seg.PieceOrigin ?? seg.Cell;
                    if (string.Equals(seg.PieceId, piece.Id, StringComparison.OrdinalIgnoreCase) &&
                        segOrigin == origin && seg.PieceHeading == heading)
                        continue;

                    var sourceKey = (seg.PieceId, segOrigin, seg.PieceHeading);
                    if (!touchedInputsBySource.TryGetValue(sourceKey, out var inputs))
                    {
                        inputs = [];
                        touchedInputsBySource[sourceKey] = inputs;
                    }
                    inputs.Add(i);
                }
            }

            int singleEntrySources = 0;
            foreach (var inputs in touchedInputsBySource.Values)
            {
                if (inputs.Count == 1)
                    singleEntrySources++;
            }

            if (singleEntrySources >= rule.MinDistinctSingleEntrySources)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Indica se qualquer entrada não bloqueada da peça possui contato direto (dist = 1)
    /// com outro transportador físico ou com uma saída compatível de máquina/âncora.
    /// </summary>
    public static bool HasDirectContactSupply(
        FactoryLayout layout,
        TransportPieceDef piece,
        GridCoord3D origin,
        Direction3D heading,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt)
    {
        if (piece.Connections is null) return false;

        IReadOnlyList<TransportPort> declared = piece.Connections.InputPorts is { Count: > 0 } ip
            ? ip
            : piece.LocalInputPorts.ToArray();

        for (int i = 0; i < declared.Count; i++)
        {
            if (IsInputBlockedByInterference(layout, piece, origin, heading, i, transportAt))
                continue;

            var port = declared[i];
            var worldCell = origin + TransportPieceDef.OrientOffset(port.Cell, heading);
            var worldFace = TransportPieceDef.OrientFace(port.Face, heading);
            var adj = worldCell.Step(worldFace);

            foreach (var seg in transportAt(adj))
            {
                if (seg.PieceId is null) continue;
                var segOrigin = seg.PieceOrigin ?? seg.Cell;
                if (string.Equals(seg.PieceId, piece.Id, StringComparison.OrdinalIgnoreCase) &&
                    segOrigin == origin && seg.PieceHeading == heading)
                    continue;
                return true;
            }

            var expectedOutFace = worldFace.Opposite();
            foreach (var placeableId in layout.GetPlaceableIdsAt(adj))
            {
                if (layout.Placeables[placeableId].GetExternalPorts()
                    .Any(p => p.WorldCell == adj && p.WorldFace == expectedOutFace && p.Definition.Direction != Domain.PortDirection.Input))
                    return true;
            }

            if (layout.Space.FindAnchorAt(adj) is { } anchor &&
                anchor.GetExternalPorts().Any(p => p.WorldCell == adj && p.WorldFace == expectedOutFace && p.Definition.Direction != Domain.PortDirection.Input))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Enumera as células de origem válidas para uma entrada voltada para baixo (<see cref="Direction3D.Down"/>),
    /// aplicando regras de interferência e alcance condicional de 1 bloco de distância (<c>dist = 2</c>).
    /// </summary>
    public static IEnumerable<(GridCoord3D SupplyCell, int Distance, bool FromSideFeed)> EnumerateDownwardSupplyCells(
        FactoryLayout layout,
        TransportPieceDef piece,
        GridCoord3D origin,
        Direction3D heading,
        TransportPort inputPort,
        int inputIndex,
        Func<GridCoord3D, IEnumerable<TransportCell>> transportAt)
    {
        if (TransportPieceDef.OrientFace(inputPort.Face, heading) != Direction3D.Down)
            yield break;

        if (IsInputBlockedByInterference(layout, piece, origin, heading, inputIndex, transportAt))
            yield break;

        var entry = origin + TransportPieceDef.OrientOffset(inputPort.Cell, heading);
        var below1 = entry.Step(Direction3D.Down);
        if (layout.Space.Contains(below1))
            yield return (below1, 1, false);

        if ((inputPort.MaxVerticalSight ?? 1) < 2)
            yield break;

        if (piece.Connections?.DirectInputBlocksExtendedSight == true &&
            HasDirectContactSupply(layout, piece, origin, heading, transportAt))
            yield break;

        bool below1Clear = layout.Space.Contains(below1) &&
            !layout.IsCellOccupiedByPlaceable(below1) &&
            !layout.Space.IsCellOccupiedByAnchor(below1) &&
            !transportAt(below1).Any(s => s.PieceId is not null);
        if (!below1Clear)
            yield break;

        // (a) Alcance vertical direto 2 blocos abaixo (Y - 2).
        var below2 = below1.Step(Direction3D.Down);
        if (layout.Space.Contains(below2))
            yield return (below2, 2, false);

        // (b) Esteira lateral em Y - 1 apontando para o espaço vazio sob a entrada.
        for (int i = 0; i < HorizontalDirections.Length; i++)
        {
            var dir = HorizontalDirections[i];
            var side = below1.Step(dir);
            if (!layout.Space.Contains(side)) continue;
            if (transportAt(side).Any(s => s.PieceId is not null && s.OutgoingDirection == dir.Opposite()))
                yield return (side, 2, true);
        }
    }

    internal static IEnumerable<TransportCell> SegmentsFromLayout(FactoryLayout layout, GridCoord3D cell)
    {
        var routeIds = layout.GetRouteIdsAt(cell);
        for (int i = 0; i < routeIds.Count; i++)
        {
            if (!layout.Routes.TryGetValue(routeIds[i], out var route)) continue;
            for (int j = 0; j < route.Cells.Count; j++)
            {
                if (route.Cells[j].Cell == cell)
                    yield return route.Cells[j];
            }
        }
    }
}
