using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

public interface IPlaceable
{
    string InstanceId { get; }
    GridCoord3D Origin { get; }
    int RotationQuarterTurns { get; }
    BoundingBox3D Bounds { get; }

    bool HasCustomVoxelMask => false;

    IReadOnlyList<WorldPort> GetExternalPorts();

    /// <summary>Enumera todos os voxels globais efetivamente sólidos ocupados por esta entidade.</summary>
    IEnumerable<GridCoord3D> GetOccupiedWorldVoxels()
    {
        var b = Bounds;
        var max = b.MaxExclusive;
        for (int y = b.Min.Y; y < max.Y; y++)
            for (int z = b.Min.Z; z < max.Z; z++)
                for (int x = b.Min.X; x < max.X; x++)
                    yield return new GridCoord3D(x, y, z);
    }
}