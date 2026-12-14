using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

/// <summary>
/// Instância física de uma máquina posicionada na plot.
/// Suporta 1 ou várias receitas simultâneas (para máquinas Pass-Through compartilhadas).
/// </summary>
public sealed class MachineInstance : IPlaceable
{
    private readonly List<string> _assignedRecipeIds = new();

    public string InstanceId { get; }
    public MachineDef Definition { get; }
    public GridCoord3D Origin { get; private set; }
    public int RotationQuarterTurns { get; private set; }

    public IReadOnlyList<string> AssignedRecipeIds => _assignedRecipeIds;

    public string? AssignedRecipeId
    {
        get => _assignedRecipeIds.Count > 0 ? _assignedRecipeIds[0] : null;
        set
        {
            _assignedRecipeIds.Clear();
            if (!string.IsNullOrWhiteSpace(value))
                _assignedRecipeIds.Add(TagSet.NormalizeId(value));
        }
    }

    public bool HasCustomVoxelMask => Definition.HasCustomVoxelMask;

    public BoundingBox3D Bounds =>
        new(Origin, Definition.GetRotatedSize(RotationQuarterTurns));

    public MachineInstance(
        string instanceId,
        MachineDef definition,
        GridCoord3D origin,
        int rotationQuarterTurns = 0,
        string? assignedRecipeId = null,
        IEnumerable<string>? additionalRecipeIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(definition);

        InstanceId = instanceId.Trim();
        Definition = definition;
        Origin = origin;
        RotationQuarterTurns = GridTransform.NormalizeQuarterTurns(rotationQuarterTurns);

        if (!string.IsNullOrWhiteSpace(assignedRecipeId))
            _assignedRecipeIds.Add(TagSet.NormalizeId(assignedRecipeId));

        if (additionalRecipeIds is not null)
        {
            foreach (var rId in additionalRecipeIds)
                AssignAdditionalRecipe(rId);
        }
    }

    public void AssignAdditionalRecipe(string recipeId)
    {
        if (string.IsNullOrWhiteSpace(recipeId)) return;
        var norm = TagSet.NormalizeId(recipeId);
        if (!_assignedRecipeIds.Contains(norm, StringComparer.OrdinalIgnoreCase))
            _assignedRecipeIds.Add(norm);
    }

    public void MoveTo(GridCoord3D newOrigin) => Origin = newOrigin;

    public void Rotate(int deltaQuarterTurns) =>
        RotationQuarterTurns = GridTransform.NormalizeQuarterTurns(RotationQuarterTurns + deltaQuarterTurns);

    public IReadOnlyList<WorldPort> GetExternalPorts()
    {
        var result = new List<WorldPort>(Definition.Ports.Count);
        foreach (var port in Definition.Ports)
            result.Add(port.ToWorldPort(Origin, Definition.Size, RotationQuarterTurns));
        return result;
    }

    public IEnumerable<GridCoord3D> GetOccupiedWorldVoxels()
    {
        if (!Definition.HasCustomVoxelMask)
        {
            var b = Bounds;
            var max = b.MaxExclusive;
            for (int y = b.Min.Y; y < max.Y; y++)
                for (int z = b.Min.Z; z < max.Z; z++)
                    for (int x = b.Min.X; x < max.X; x++)
                        yield return new GridCoord3D(x, y, z);
            yield break;
        }

        foreach (var local in Definition.EnumerateLocalVoxels())
        {
            var rotated = GridTransform.RotateLocalCoordY(local, Definition.Size, RotationQuarterTurns);
            yield return Origin + rotated;
        }
    }
}