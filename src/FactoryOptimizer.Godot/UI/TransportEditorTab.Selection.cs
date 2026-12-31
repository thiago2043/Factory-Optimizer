using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Godot.UI;

public sealed partial class TransportEditorTab
{
    private sealed class TransportSelection
    {
        public TransportPieceDef[] Pieces { get; }
        public TransportPieceDef Lead => Pieces[0];
        public GridCoord3D[] Cells { get; }
        public TransportConnections? Connections { get; }
        public IReadOnlyDictionary<PaintTarget, string> Paint { get; }

        public TransportSelection(TransportPieceDef[] pieces)
        {
            Pieces = pieces;
            Cells = pieces.SelectMany(piece => piece.SweptLocalCells).Distinct().ToArray();
            Paint = pieces.SelectMany(piece => piece.Paint).DistinctBy(entry => entry.Key)
                .ToDictionary(entry => entry.Key, entry => entry.Value);
            var connections = pieces.Select(PortsOf).OfType<TransportConnections>().ToArray();
            if (connections.Length == 0) return;
            // As saídas de peças menores podem ficar atrás dos sólidos de outra peça na prévia.
            // Cada configuração física é validada com o corpo da própria peça ao salvar.
            var inputs = pieces.SelectMany(piece => PortsOf(piece)?.ResolveInputs(piece.SweptLocalCells.ToHashSet()).AsEnumerable() ?? [])
                .Distinct().ToArray();
            var outputs = connections.SelectMany(connection => connection.Outputs).DistinctBy(FaceOnly).ToArray();
            Connections = new TransportConnections([], outputs, connections[0].Distribution,
                inputs, BeltInputs: pieces.SelectMany(piece => piece.BeltInputs).Distinct().ToArray(),
                UseFixedLocalOutputPriority: connections[0].UseFixedLocalOutputPriority,
                RoundRobinSequence: connections[0].RoundRobinSequence,
                RoundRobinStartupSequence: connections[0].RoundRobinStartupSequence,
                InputInterferenceRules: connections[0].InputInterferenceRules,
                DirectInputBlocksExtendedSight: connections[0].DirectInputBlocksExtendedSight);
        }

        public IEnumerable<int> DropHeights() =>
            Pieces.SelectMany(piece => PortsOf(piece)?.Outputs ?? []).Select(port => port.MaxDropSightHeight ?? -1);

        public List<GridCoord3D> EditCells(TransportPieceDef original, IReadOnlyList<GridCoord3D> submitted) =>
            CatalogEdits.Set(Cells, submitted, original.SweptLocalCells).ToList();

        public TransportConnections? Apply(TransportPieceDef original, TransportConnections? submitted,
            IReadOnlySet<GridCoord3D> cells, int? commonHeight, GridCoord3D? commonOffset,
            IReadOnlySet<TransportPort> beltEdits)
        {
            if (submitted is null || original.IsTeleporter) return null;
            var baseline = Connections;
            var local = PortsOf(original);
            var oldOutputs = (baseline?.Outputs ?? []).ToDictionary(FaceOnly);
            var newOutputs = submitted.Outputs.ToDictionary(FaceOnly);
            var outputs = new Dictionary<TransportPort, TransportPort>();
            foreach (var output in local?.Outputs ?? [])
            {
                var key = FaceOnly(output);
                if (!key.IsExternalTo(cells) || oldOutputs.ContainsKey(key) && !newOutputs.ContainsKey(key)) continue;
                if (oldOutputs.TryGetValue(key, out var old) && newOutputs.TryGetValue(key, out var edited))
                    outputs.Add(key, output with
                    {
                        MaxDropSightHeight = commonHeight.HasValue && edited.MaxDropSightHeight == Height(commonHeight.Value) ? edited.MaxDropSightHeight :
                            CatalogEdits.Value(old.MaxDropSightHeight, edited.MaxDropSightHeight, output.MaxDropSightHeight),
                        ExitOffset = commonOffset.HasValue && edited.ExitOffset == Offset(commonOffset.Value) ? edited.ExitOffset :
                            CatalogEdits.Value(old.ExitOffset, edited.ExitOffset, output.ExitOffset),
                        MaxHorizontalSight = CatalogEdits.Value(old.MaxHorizontalSight, edited.MaxHorizontalSight, output.MaxHorizontalSight),
                        MaxVerticalSight = CatalogEdits.Value(old.MaxVerticalSight, edited.MaxVerticalSight, output.MaxVerticalSight),
                        DropReceiveBonus = CatalogEdits.Value(old.DropReceiveBonus, edited.DropReceiveBonus, output.DropReceiveBonus),
                        BypassBeltInputRequirement = CatalogEdits.Value(old.BypassBeltInputRequirement, edited.BypassBeltInputRequirement, output.BypassBeltInputRequirement)
                    });
                else outputs.Add(key, output);
            }
            foreach (var (key, output) in newOutputs)
                if (!oldOutputs.ContainsKey(key) && key.IsExternalTo(cells)) outputs[key] = output;

            var oldInputs = baseline?.InputPorts ?? [];
            var entered = submitted.InputPorts ?? [];
            var localInputs = local?.ResolveInputs(cells) ?? new HashSet<TransportPort>();
            bool automaticInputs = submitted.AllExternalInputs || submitted.InputFaces.Count > 0;
            var inputs = CatalogEdits.Set(oldInputs, entered, localInputs).Where(port => cells.Contains(port.Cell)).ToArray();
            bool entriesChanged = automaticInputs || !localInputs.SetEquals(inputs);
            if (automaticInputs)
                inputs = entered.Where(port => cells.Contains(port.Cell) &&
                    (!oldInputs.Contains(port) || localInputs.Contains(port))).ToArray();

            var belts = CatalogEdits.Set(baseline?.BeltInputs ?? [], submitted.BeltInputs ?? [], original.BeltInputs).ToHashSet();
            foreach (var port in beltEdits)
                if (submitted.BeltInputs?.Contains(port) == true) belts.Add(port);
                else belts.Remove(port);
            var distribution = baseline is null ? submitted.Distribution :
                CatalogEdits.Value(baseline.Distribution, submitted.Distribution, local?.Distribution ?? baseline.Distribution);
            bool reordered = !oldOutputs.Keys.Where(newOutputs.ContainsKey).SequenceEqual(newOutputs.Keys.Where(oldOutputs.ContainsKey));
            var ordered = reordered
                ? newOutputs.Keys.Where(outputs.ContainsKey).Concat(outputs.Keys.Where(key => !newOutputs.ContainsKey(key)))
                    .Select(key => outputs[key]).ToArray()
                : outputs.Values.ToArray();
            if (original.Connections is null && ((local is null && ordered.Length == 0 && inputs.Length == 0) ||
                local is not null && local.Outputs.SequenceEqual(ordered) && !entriesChanged &&
                original.BeltInputs.SetEquals(belts) && local.Distribution == distribution))
                return null;

            var connections = new TransportConnections(automaticInputs ? submitted.InputFaces : entriesChanged ? [] : local?.InputFaces ?? [],
                ordered, distribution, entriesChanged ? inputs : local?.InputPorts, submitted.AllExternalInputs ||
                (!entriesChanged && local?.AllExternalInputs == true),
                UseFixedLocalOutputPriority: baseline is null ? submitted.UseFixedLocalOutputPriority :
                    CatalogEdits.Value(baseline.UseFixedLocalOutputPriority, submitted.UseFixedLocalOutputPriority, local?.UseFixedLocalOutputPriority ?? false),
                RoundRobinSequence: baseline is null ? submitted.RoundRobinSequence :
                    (baseline.RoundRobinSequence?.SequenceEqual(submitted.RoundRobinSequence ?? []) == true ? local?.RoundRobinSequence : submitted.RoundRobinSequence),
                RoundRobinStartupSequence: baseline is null ? submitted.RoundRobinStartupSequence :
                    (baseline.RoundRobinStartupSequence?.SequenceEqual(submitted.RoundRobinStartupSequence ?? []) == true ? local?.RoundRobinStartupSequence : submitted.RoundRobinStartupSequence),
                InputInterferenceRules: baseline is null ? submitted.InputInterferenceRules :
                    (baseline.InputInterferenceRules?.SequenceEqual(submitted.InputInterferenceRules ?? []) == true ? local?.InputInterferenceRules : submitted.InputInterferenceRules),
                DirectInputBlocksExtendedSight: baseline is null ? submitted.DirectInputBlocksExtendedSight :
                    CatalogEdits.Value(baseline.DirectInputBlocksExtendedSight, submitted.DirectInputBlocksExtendedSight, local?.DirectInputBlocksExtendedSight ?? false));
            var validInputKeys = connections.ResolveInputs(cells).Select(p => (p.Cell, p.Face)).ToHashSet();
            return connections with { BeltInputs = belts.Where(b => validInputKeys.Contains((b.Cell, b.Face))).ToArray() };
        }

        private static int? Height(int value) => value >= 0 ? value : null;
        private static GridCoord3D? Offset(GridCoord3D value) => value == GridCoord3D.Zero ? null : value;
        private static TransportPort FaceOnly(TransportPort port) => new(port.Cell, port.Face);

        private static TransportConnections? PortsOf(TransportPieceDef piece)
        {
            if (piece.IsTeleporter || piece.Connections is not null) return piece.Connections;
            var ports = ReadOffsetConnections(piece.SweptLocalCells, piece.ExitLocalOffset);
            return ports.Outputs.Count != 0 && ports.InputPorts?.Count > 0 ? ports : null;
        }
    }
}
