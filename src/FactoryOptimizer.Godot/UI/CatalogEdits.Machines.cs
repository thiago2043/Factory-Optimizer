using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Godot.UI;

internal static partial class CatalogEdits
{
    private readonly record struct PortLocation(GridCoord3D Cell, Direction3D Face, PortDirection Direction, string Channel);

    private static PortLocation Location(PortDef port) => new(port.LocalOffset, port.Face, port.Direction, port.ChannelId);

    public static MachineDef OverlayMachines(IReadOnlyList<MachineDef> machines)
    {
        var first = machines[0];
        var size = new GridCoord3D(machines.Max(m => m.Size.X), machines.Max(m => m.Size.Y), machines.Max(m => m.Size.Z));
        var cells = machines.SelectMany(m => m.EnumerateLocalVoxels()).ToHashSet();
        var ports = new List<PortDef>(first.Ports);
        var ids = ports.Select(port => port.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in machines.Skip(1))
        {
            var counts = ports.GroupBy(Location).ToDictionary(group => group.Key, group => group.Count());
            foreach (var group in machine.Ports.GroupBy(Location))
            foreach (var port in group.Skip(counts.GetValueOrDefault(group.Key)))
                ports.Add(Port(UniquePortId(port.Id, ids), port, port, port, true, true));
        }
        var order = first.OutputPriority.Count == 0 && first.OutputDistribution == OutputDistribution.RoundRobin
            ? ports.Where(port => port.Direction != PortDirection.Input).Select(port => port.Id)
            : first.OutputPriority;
        return new MachineDef(first.Id, size, first.DisplayName, first.SpeedMultiplier, ports: ports, buildCost: first.BuildCost,
            tags: first.Tags.Values, allowedRecipes: first.AllowedRecipes, isPassThrough: first.IsPassThrough,
            requiresFloorSupport: first.RequiresFloorSupport, occupiedLocalVoxels: Mask(size, cells), passThrough: first.PassThrough,
            purchasePrice: first.PurchasePrice, operatingCosts: first.OperatingCosts, maxCountPerPlot: first.MaxCountPerPlot,
            supportsMultiRecipePassThrough: first.SupportsMultiRecipePassThrough, objectCount: first.ObjectCount,
            buffers: first.Buffers.Values, inputPaths: first.InputPaths.Values, outputPriority: order, colorHex: first.ColorHex,
            paint: OverlayPaint(machines.Select(m => m.Paint)).Select(entry => new VoxelPaint(entry.Key, entry.Value)),
            outputDistribution: first.OutputDistribution);
    }

    public static MachineDef Machine(MachineDef before, MachineDef after, MachineDef original,
        IReadOnlySet<string> dropEdits, IReadOnlySet<string> beltEdits, IReadOnlySet<string> addEdits,
        IReadOnlySet<string> copiedFields, IReadOnlySet<string> editedPaths, IReadOnlySet<string> recipeInputs,
        IReadOnlySet<PaintTarget> paintEdits)
    {
        var size = Coordinates(before.Size, after.Size, original.Size);
        var bounds = new BoundingBox3D(GridCoord3D.Zero, size);
        IEnumerable<GridCoord3D> originalCells = size != original.Size && !original.HasCustomVoxelMask
            ? Filled(size) : original.EnumerateLocalVoxels();
        var cells = Set(before.EnumerateLocalVoxels(), after.EnumerateLocalVoxels(), originalCells).Where(bounds.Contains).ToHashSet();
        if (cells.Count == 0) throw new ArgumentException($"'{original.DisplayName}' precisa manter pelo menos um bloco sólido.");

        var oldById = before.Ports.ToDictionary(port => port.Id);
        var oldLocal = MatchPorts(before, original).ToDictionary(match => match.Alias, match => match.Port);

        var ids = original.Ports.Select(port => port.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var portIds = new Dictionary<string, string>();
        var ports = new List<PortDef>();
        foreach (var changed in after.Ports)
        {
            if (!cells.Contains(changed.LocalOffset)) continue;
            bool known = oldById.TryGetValue(changed.Id, out var previous);
            if (known && oldLocal.TryGetValue(changed.Id, out var local))
            {
                portIds[changed.Id] = local.Id;
                bool beltEdited = beltEdits.Contains(changed.Id);
                ports.Add(copiedFields.Contains(changed.Id)
                    ? Port(local.Id, changed, changed, changed, true, true).WithBeltInput(beltEdited ? changed.IsBeltInput : local.IsBeltInput)
                    : Port(local.Id, previous!, changed, local, dropEdits.Contains(changed.Id), beltEdited));
            }
            else if (!known || addEdits.Contains(changed.Id))
            {
                string id = UniquePortId(changed.Id, ids);
                portIds[changed.Id] = id;
                ports.Add(Port(id, changed, changed, changed, true, true));
            }
        }
        // Sobrepor os modelos pode mudar a ordem da prévia. A ordem implícita de saídas pertence à peça.
        var originalOrder = original.Ports.Select((port, index) => (port.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index);
        ports = ports.OrderBy(port => originalOrder.GetValueOrDefault(port.Id, int.MaxValue)).ToList();
        var validIds = ports.Select(port => port.Id).ToHashSet();
        var order = before.OutputPriority.SequenceEqual(after.OutputPriority)
            ? original.OutputPriority.Where(validIds.Contains).ToArray()
            : after.OutputPriority.Where(portIds.ContainsKey).Select(id => portIds[id]).ToArray();

        var buffers = new Dictionary<string, MachineBuffer>(original.Buffers, StringComparer.OrdinalIgnoreCase);
        foreach (string removed in before.Buffers.Keys.Except(after.Buffers.Keys)) buffers.Remove(removed);
        foreach (var (id, buffer) in after.Buffers)
        {
            if (before.Buffers.TryGetValue(id, out var old) && old.Capacity == buffer.Capacity &&
                old.ReleasePortId == buffer.ReleasePortId && (old.InitialItems ?? []).SequenceEqual(buffer.InitialItems ?? []))
                continue;
            buffers[id] = buffer with { ReleasePortId = MapOutput(buffer.ReleasePortId) };
        }

        var paths = original.InputPaths.Values.Where(path => validIds.Contains(path.InputPortId))
            .ToDictionary(path => path.InputPortId, StringComparer.OrdinalIgnoreCase);
        foreach (string alias in before.InputPaths.Keys.Except(after.InputPaths.Keys))
            if (oldLocal.TryGetValue(alias, out var local)) paths.Remove(local.Id);
        foreach (string alias in recipeInputs)
            if (!after.InputPaths.ContainsKey(alias) && oldLocal.TryGetValue(alias, out var local) &&
                paths.TryGetValue(local.Id, out var path) && path.BufferId is null) paths.Remove(local.Id);
        foreach (var (alias, path) in after.InputPaths)
            if ((editedPaths.Contains(alias) || before.InputPaths.GetValueOrDefault(alias) != path) &&
                portIds.TryGetValue(alias, out string? localId))
                paths[localId] = path with { InputPortId = localId, OutputPortId = MapOutput(path.OutputPortId) };

        if (paths.Values.Any(path => path.UseOutputPriority) && order.Length == 0)
            order = ports.Where(port => port.Direction != PortDirection.Input).Select(port => port.Id).ToArray();
        var pass = original.PassThrough;
        bool isPassThrough = Value(before.IsPassThrough, after.IsPassThrough, original.IsPassThrough);
        if (!isPassThrough) pass = null;
        else if (pass is null || !validIds.Contains(pass.InputPortId) || !validIds.Contains(pass.OutputPortId))
        {
            var input = ports.FirstOrDefault(port => port.Direction != PortDirection.Output);
            var output = ports.FirstOrDefault(port => port.Direction != PortDirection.Input);
            pass = input is not null && output is not null ? new PassThroughSpec(input.Id, output.Id) : null;
        }

        return new MachineDef(original.Id, size, Name(before.DisplayName, after.DisplayName, original.DisplayName),
            Value(before.SpeedMultiplier, after.SpeedMultiplier, original.SpeedMultiplier), ports: ports,
            buildCost: Patch(before.BuildCost, after.BuildCost, original.BuildCost),
            tags: Set(before.Tags.Values, after.Tags.Values, original.Tags.Values),
            allowedRecipes: Filters(before.AllowedRecipes, after.AllowedRecipes, original.AllowedRecipes),
            isPassThrough: isPassThrough, requiresFloorSupport: Value(before.RequiresFloorSupport, after.RequiresFloorSupport, original.RequiresFloorSupport),
            occupiedLocalVoxels: Mask(size, cells), passThrough: pass, purchasePrice: Value(before.PurchasePrice, after.PurchasePrice, original.PurchasePrice),
            operatingCosts: Patch(before.OperatingCosts, after.OperatingCosts, original.OperatingCosts),
            maxCountPerPlot: Value(before.MaxCountPerPlot, after.MaxCountPerPlot, original.MaxCountPerPlot),
            supportsMultiRecipePassThrough: Value(before.SupportsMultiRecipePassThrough, after.SupportsMultiRecipePassThrough, original.SupportsMultiRecipePassThrough),
            objectCount: Value(before.ObjectCount, after.ObjectCount, original.ObjectCount), buffers: buffers.Values, inputPaths: paths.Values,
            outputPriority: order, colorHex: Value(before.ColorHex, after.ColorHex, original.ColorHex),
            paint: PaintDelta(before.Paint, after.Paint, original.Paint, cells, paintEdits),
            outputDistribution: Value(before.OutputDistribution, after.OutputDistribution, original.OutputDistribution));

        string? MapOutput(string? alias) => alias is null ? null : portIds.TryGetValue(alias, out string? id) ? id :
            throw new ArgumentException($"A saída '{alias}' não tem uma face correspondente em '{original.DisplayName}'.");
    }

    public static ILookup<string, int> MachineDropHeights(MachineDef overlay, IEnumerable<MachineDef> machines) =>
        machines.SelectMany(machine => MatchPorts(overlay, machine)).Where(match => match.Port.Direction != PortDirection.Input)
            .ToLookup(match => match.Alias, match => match.Port.MaxDropSightHeight ?? -1);

    private static IEnumerable<(string Alias, PortDef Port)> MatchPorts(MachineDef overlay, MachineDef machine)
    {
        // As peças podem dar nomes diferentes às portas na mesma face.
        var queues = machine.Ports.GroupBy(Location).ToDictionary(group => group.Key, group => new Queue<PortDef>(group));
        foreach (var port in overlay.Ports)
            if (queues.TryGetValue(Location(port), out var matches) && matches.TryDequeue(out var local))
                yield return (port.Id, local);
    }

    private static PortDef Port(string id, PortDef before, PortDef after, PortDef original, bool setDrop, bool setBelt) =>
        new(id, after.LocalOffset, after.Face, after.Direction, Value(before.Channel, after.Channel, original.Channel),
            Value(before.MaxRatePerSecond, after.MaxRatePerSecond, original.MaxRatePerSecond),
            Value(before.Required, after.Required, original.Required), Filters(before.ItemFilter, after.ItemFilter, original.ItemFilter),
            Value(before.CapturesAirborne, after.CapturesAirborne, original.CapturesAirborne),
            Value(before.CaptureHeight, after.CaptureHeight, original.CaptureHeight),
            Value(before.CustomChannelId, after.CustomChannelId, original.CustomChannelId),
            Value(before.AcceptsMultipleItems, after.AcceptsMultipleItems, original.AcceptsMultipleItems),
            setDrop ? after.MaxDropSightHeight : Value(before.MaxDropSightHeight, after.MaxDropSightHeight, original.MaxDropSightHeight),
            setBelt ? after.IsBeltInput : Value(before.IsBeltInput, after.IsBeltInput, original.IsBeltInput));

    private static string UniquePortId(string initial, HashSet<string> ids)
    {
        string id = initial;
        for (int index = 2; !ids.Add(id); index++) id = $"{initial}-{index}";
        return id;
    }

    private static IEnumerable<GridCoord3D>? Mask(GridCoord3D size, HashSet<GridCoord3D> cells) =>
        cells.Count == (long)size.X * size.Y * size.Z ? null : cells;

    private static IEnumerable<GridCoord3D> Filled(GridCoord3D size)
    {
        for (int y = 0; y < size.Y; y++)
        for (int z = 0; z < size.Z; z++)
        for (int x = 0; x < size.X; x++)
            yield return new GridCoord3D(x, y, z);
    }
}
