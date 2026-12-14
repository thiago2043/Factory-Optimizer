using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Tests;

public class GeometryTests
{
    [Fact]
    public void FourClockwiseRotations_ReturnToOriginalPortPositionAndFace()
    {
        var size = new GridCoord3D(3, 2, 2);
        var origin = new GridCoord3D(10, 1, 5);
        var port = new PortDef("entrada", new GridCoord3D(0, 0, 0), Direction3D.North, PortDirection.Input);

        var initial = port.ToWorldPort(origin, size, 0);
        var fullTurn = port.ToWorldPort(origin, size, 4);

        Assert.Equal(initial.WorldCell, fullTurn.WorldCell);
        Assert.Equal(initial.WorldFace, fullTurn.WorldFace);
    }

    [Fact]
    public void QuarterTurnRotation_TransformsLocalPortAccurately()
    {
        // MÃ¡quina 3x1x2 na origem (0,0,0); porta no canto Noroeste (0,0,0) apontando para Norte
        var size = new GridCoord3D(3, 1, 2);
        var port = new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.North, PortDirection.Input);

        // ApÃ³s girar 90Â° horÃ¡rio, tamanho vira 2x1x3, canto Noroeste vira Nordeste (1,0,0) e face vira Leste
        var rotated = port.ToWorldPort(GridCoord3D.Zero, size, 1);

        Assert.Equal(new GridCoord3D(1, 0, 0), rotated.WorldCell);
        Assert.Equal(Direction3D.East, rotated.WorldFace);
        Assert.Equal(new GridCoord3D(2, 0, 0), rotated.ExternalNeighborCell);
    }

    [Fact]
    public void BoundingBoxes_TouchingFaceToFace_DoNotIntersect()
    {
        var boxA = new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(2, 1, 2));
        var boxB = new BoundingBox3D(new GridCoord3D(2, 0, 0), new GridCoord3D(2, 1, 2));
        var boxOverlap = new BoundingBox3D(new GridCoord3D(1, 0, 0), new GridCoord3D(2, 1, 2));

        Assert.False(boxA.Intersects(boxB));
        Assert.True(boxA.Intersects(boxOverlap));
    }
}