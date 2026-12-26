using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Godot.UI;

/// <summary>Transfere somente as mudanças do formulário para cada cadastro selecionado.</summary>
internal static partial class CatalogEdits
{
    public static T Value<T>(T before, T after, T original) =>
        EqualityComparer<T>.Default.Equals(before, after) ? original : after;

    public static string Name(string before, string after, string original) =>
        Value(before, after, original);

    public static T[] Set<T>(IEnumerable<T> before, IEnumerable<T> after, IEnumerable<T> original, IEqualityComparer<T>? comparer = null)
    {
        var previous = before.ToHashSet(comparer);
        var next = after.ToHashSet(comparer);
        return original.Where(value => !previous.Contains(value) || next.Contains(value))
            .Concat(after.Where(value => !previous.Contains(value))).Distinct(comparer).ToArray();
    }

    public static Dictionary<TKey, T> Patch<TKey, T>(IReadOnlyDictionary<TKey, T> before, IReadOnlyDictionary<TKey, T> after,
        IReadOnlyDictionary<TKey, T> original, IEqualityComparer<TKey>? comparer = null) where TKey : notnull
    {
        var result = new Dictionary<TKey, T>(original, comparer);
        foreach (var key in before.Keys)
            if (!after.ContainsKey(key)) result.Remove(key);
        foreach (var (key, value) in after)
            if (!before.TryGetValue(key, out var old) || !EqualityComparer<T>.Default.Equals(old, value)) result[key] = value;
        return result;
    }

    private static Dictionary<string, T> Patch<T>(IReadOnlyDictionary<string, T> before, IReadOnlyDictionary<string, T> after,
        IReadOnlyDictionary<string, T> original) => Patch(before, after, original, StringComparer.OrdinalIgnoreCase);

    public static GridCoord3D Coordinates(GridCoord3D before, GridCoord3D after, GridCoord3D original) =>
        new(Value(before.X, after.X, original.X), Value(before.Y, after.Y, original.Y), Value(before.Z, after.Z, original.Z));

    public static ItemDef Item(ItemDef before, ItemDef after, ItemDef original)
    {
        var package = original.Package;
        if (before.Package != after.Package)
            package = after.Package is null || before.Package is null || package is null ? after.Package :
                new PackageContents(Value(before.Package.ItemId, after.Package.ItemId, package.ItemId),
                    Value(before.Package.Quantity, after.Package.Quantity, package.Quantity));
        return new ItemDef(original.Id, Name(before.DisplayName, after.DisplayName, original.DisplayName),
            Value(before.Channel, after.Channel, original.Channel), Value(before.UnitValue, after.UnitValue, original.UnitValue),
            Set(before.Tags.Values, after.Tags.Values, original.Tags.Values), Value(before.IsRawResource, after.IsRawResource, original.IsRawResource),
            Value(before.CustomChannelId, after.CustomChannelId, original.CustomChannelId), package,
            Patch(before.ResourceValues, after.ResourceValues, original.ResourceValues));
    }

    public static RecipeDef Recipe(RecipeDef before, RecipeDef after, RecipeDef original) =>
        new(original.Id, Value(before.DurationSeconds, after.DurationSeconds, original.DurationSeconds),
            Value(before.MachineReference, after.MachineReference, original.MachineReference),
            Patch(before.Inputs, after.Inputs, original.Inputs), Patch(before.Outputs, after.Outputs, original.Outputs),
            Name(before.DisplayName, after.DisplayName, original.DisplayName), 0,
            Set(before.Tags.Values, after.Tags.Values, original.Tags.Values),
            Patch(before.OperatingCosts, after.OperatingCosts, original.OperatingCosts),
            Patch(before.OperatingOutputs, after.OperatingOutputs, original.OperatingOutputs),
            before.InputPositions.SequenceEqual(after.InputPositions) ? original.InputPositions : after.InputPositions,
            Patch(before.OutputPorts, after.OutputPorts, original.OutputPorts),
            Value(before.PreserveStacks, after.PreserveStacks, original.PreserveStacks));

    private static TagFilter Filters(TagFilter before, TagFilter after, TagFilter original) => new(
        Set(before.Whitelist, after.Whitelist, original.Whitelist), Set(before.Blacklist, after.Blacklist, original.Blacklist));

    private static Dictionary<PaintTarget, string> OverlayPaint(IEnumerable<IReadOnlyDictionary<PaintTarget, string>> layers) =>
        layers.SelectMany(paint => paint).DistinctBy(entry => entry.Key).ToDictionary(entry => entry.Key, entry => entry.Value);

    public static IEnumerable<VoxelPaint> PaintDelta(IReadOnlyDictionary<PaintTarget, string> before,
        IReadOnlyDictionary<PaintTarget, string> after, IReadOnlyDictionary<PaintTarget, string> original,
        IReadOnlySet<GridCoord3D> occupied, IReadOnlySet<PaintTarget> edited)
    {
        var result = Patch(before, after, original);
        foreach (var target in edited)
            if (after.TryGetValue(target, out string? color)) result[target] = color;
            else result.Remove(target);
        return result.Where(entry => occupied.Contains(entry.Key.Cell)).Select(entry => new VoxelPaint(entry.Key, entry.Value));
    }
}
