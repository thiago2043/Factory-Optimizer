using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Tests;

public class VoxelPaintTests
{
    [Fact]
    public void ProjectKeepsAllThreePaintLayersOnMachinesAndTransport()
    {
        var catalog = new FactoryCatalog();
        var machinePaint = PaintAt(GridCoord3D.Zero);
        var beltCell = new GridCoord3D(1, 0, 0);
        var transportPaint = PaintAt(beltCell);
        catalog.RegisterMachine(new MachineDef("press", GridCoord3D.One, paint: machinePaint));
        catalog.RegisterTransportPiece(new TransportPieceDef("belt", "Esteira", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, beltCell, [beltCell], paint: transportPaint));

        var bounds = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 3, 4));
        var repository = new JsonProjectRepository();
        var restored = repository.Deserialize(repository.Serialize(new ProjectDocument("Cores", catalog, new Voxel3DRuleset(), bounds)));

        var machine = restored.Catalog.Machines["press"];
        var transport = restored.Catalog.TransportPieces["belt"];
        Assert.Equal(3, machine.Paint.Count);
        Assert.Equal(3, transport.Paint.Count);
        Assert.All(machinePaint, entry => Assert.Equal(entry.ColorHex, machine.Paint[entry.Target]));
        Assert.All(transportPaint, entry => Assert.Equal(entry.ColorHex, transport.Paint[entry.Target]));
    }

    [Fact]
    public void PaintingRejectsEmptyVoxelsAndOutOfRangePixels()
    {
        var cell = GridCoord3D.Zero;
        Assert.Throws<ArgumentException>(() => new MachineDef("press", new GridCoord3D(2, 1, 1),
            occupiedLocalVoxels: [cell], paint: PaintAt(new GridCoord3D(1, 0, 0))));
        Assert.Throws<ArgumentException>(() => new MachineDef("press", GridCoord3D.One,
            paint: [new VoxelPaint(new PaintTarget(cell, Direction3D.Up, U: PaintTarget.PixelsPerFace, V: 0), "#A52E19")]));
        Assert.Throws<ArgumentException>(() => new MachineDef("press", GridCoord3D.One,
            paint: [new VoxelPaint(new PaintTarget(cell, U: 0, V: 0), "#A52E19")]));
    }

    private static VoxelPaint[] PaintAt(GridCoord3D cell) =>
    [
        new(new PaintTarget(cell), "#142230"),
        new(new PaintTarget(cell, Direction3D.Up), "#C95438"),
        new(new PaintTarget(cell, Direction3D.Up, U: 7, V: 0), "#146FDE")
    ];
}
