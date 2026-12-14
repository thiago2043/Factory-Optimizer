using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Commands;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage22ManualTransportEditTests
{
    private static TransportPieceDef MakeBelt2x3()
    {
        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        return new TransportPieceDef(
            "esteira 2x3", "Esteira 2x3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            right.Cell, TransportShape.Parse("3x1x2"),
            connections: new TransportConnections([], [right, left], AllExternalInputs: true));
    }

    [Fact]
    public void ManualTransport_AnchorPlacement_AndUndoRedo_PreserveExactFootprint()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 8, 20)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 8, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules);
        var belt = MakeBelt2x3();

        var (originEast, cellsEast) = FactorySession.ComputeAnchoredTransportCells(belt, new GridCoord3D(4, 0, 5), Direction3D.East);
        Assert.Equal(6, cellsEast.Count);
        Assert.Equal(4, cellsEast.Min(c => c.X));
        Assert.Equal(6, cellsEast.Max(c => c.X));
        Assert.Equal(5, cellsEast.Min(c => c.Z));
        Assert.Equal(6, cellsEast.Max(c => c.Z));

        var routeEast = FactorySession.BuildManualTransportRoute("manual-transport:belt#1", "wood", belt, originEast, Direction3D.East, cellsEast);
        var cmdAdd = new ReplaceRoutesCommand(layout, Array.Empty<TransportRoute>(), [routeEast], "Inserir");
        cmdAdd.Execute();
        Assert.True(layout.IsCellOccupiedByRoute(new GridCoord3D(4, 0, 5)));
        Assert.True(layout.IsCellOccupiedByRoute(new GridCoord3D(6, 0, 6)));

        var val = LayoutValidationPipeline.CreateDefault().Validate(layout, [belt]);
        Assert.True(val.IsValid, string.Join("; ", val.Errors.Select(e => e.Message)));

        // Rotaciona para Sul mantendo canto minimo ancorado em (4, 0, 5)
        var (originSouth, cellsSouth) = FactorySession.ComputeAnchoredTransportCells(belt, new GridCoord3D(4, 0, 5), Direction3D.South);
        Assert.Equal(4, cellsSouth.Min(c => c.X));
        Assert.Equal(5, cellsSouth.Max(c => c.X));
        Assert.Equal(5, cellsSouth.Min(c => c.Z));
        Assert.Equal(7, cellsSouth.Max(c => c.Z));

        var routeSouth = FactorySession.BuildManualTransportRoute("manual-transport:belt#1", "wood", belt, originSouth, Direction3D.South, cellsSouth);
        var cmdRot = new ReplaceRoutesCommand(layout, [routeEast], [routeSouth], "Girar");
        cmdRot.Execute();
        Assert.True(layout.IsCellOccupiedByRoute(new GridCoord3D(5, 0, 7)));
        Assert.False(layout.IsCellOccupiedByRoute(new GridCoord3D(6, 0, 5)));

        // Undo volta para Leste; Undo novamente limpa a plot
        cmdRot.Undo();
        Assert.True(layout.IsCellOccupiedByRoute(new GridCoord3D(6, 0, 5)));
        Assert.False(layout.IsCellOccupiedByRoute(new GridCoord3D(5, 0, 7)));

        cmdAdd.Undo();
        Assert.Equal(0, layout.OccupiedRouteCells);
    }
}