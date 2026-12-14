using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Especificação formal de processamento por travessia (Pass-Through), ex.: T1 Cutter.
/// Registra as portas e a zona de processamento de uma máquina de travessia.
/// O sentido do transporte interno pode mudar entre a entrada e a saída.
/// </summary>
public sealed class PassThroughSpec
{
    public bool Enabled { get; }
    public string InputPortId { get; }
    public string OutputPortId { get; }
    public bool RequiresMultiInputSync { get; }
    public bool StoresItemsInternally { get; }
    public IReadOnlyList<GridCoord3D> ProcessLocalVoxels { get; }

    public PassThroughSpec(
        string inputPortId,
        string outputPortId,
        IEnumerable<GridCoord3D>? processLocalVoxels = null,
        bool requiresMultiInputSync = false,
        bool storesItemsInternally = false,
        bool enabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPortId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPortId);

        Enabled = enabled;
        InputPortId = TagSet.NormalizeId(inputPortId);
        OutputPortId = TagSet.NormalizeId(outputPortId);
        RequiresMultiInputSync = requiresMultiInputSync;
        StoresItemsInternally = storesItemsInternally;
        ProcessLocalVoxels = (processLocalVoxels ?? Array.Empty<GridCoord3D>()).Distinct().ToList();
    }
}
