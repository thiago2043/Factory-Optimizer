using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Tests;

internal static class TestTransportPieces
{
    public static TransportPieceDef Belt(double capacity = double.PositiveInfinity, bool allowsTurns = true) =>
        TransportPieceDef.CreateStraightBelt("test-belt", "Esteira de teste", FlowChannel.Solid, 1, capacity, allowsTurns: allowsTurns);

    public static TransportPieceDef Drop(int height = 1)
    {
        var cells = Enumerable.Range(1, height).Select(y => new GridCoord3D(0, -y, 0)).ToArray();
        return new TransportPieceDef("backboard_drop", "Anteparo de teste", FlowChannel.Solid, TransportSegmentKind.FreefallDrop,
            cells[^1], cells, maxRatePerSecond: 20);
    }
}
