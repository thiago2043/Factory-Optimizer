using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Commands;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testes de regressão para estabilidade de elevação no roteador 3D, preferência por queda livre
/// sobre rampas/chutes, empilhamento antecipado em coletores e capacidade padrão do histórico Undo.
/// </summary>
public sealed class Stage41RouterElevationPackingAndHistoryTests
{
    private sealed class CounterCommand : ICommand
    {
        private readonly Action _execute;
        private readonly Action _undo;

        public string Description { get; }

        public CounterCommand(string description, Action execute, Action undo)
        {
            Description = description;
            _execute = execute;
            _undo = undo;
        }

        public void Execute() => _execute();
        public void Undo() => _undo();
    }

    private static TransportPieceDef CreateBelt2x1()
    {
        var cells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down)
        };
        var outputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
        };
        return new TransportPieceDef("esteira 2x1", "esteira 2x1", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), cells, maxRatePerSecond: 4.0, routingCost: 1.0, bufferCapacity: 1,
            connections: new TransportConnections([], outputs, InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef CreateBelt2x3()
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= 3; x++)
        for (int z = 0; z <= 1; z++)
            cells.Add(new GridCoord3D(x, 0, z));

        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down),
            new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East),
            new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.Down)
        };
        var outputs = new[]
        {
            new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
            new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
        };
        return new TransportPieceDef("esteira 2x3", "esteira 2x3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(3, 0, 0), cells, maxRatePerSecond: 4.0, routingCost: 1.0, bufferCapacity: 4,
            connections: new TransportConnections([], outputs, InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef CreateRamp(bool upward)
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= 3; x++)
        for (int y = 0; y <= 2; y++)
        for (int z = 0; z <= 1; z++)
            cells.Add(new GridCoord3D(x, y, z));

        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.East),
            new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.Up)
        };
        var outputs = upward
            ? new[]
            {
                new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.East, MaxDropSightHeight: 9, ExitOffset: new GridCoord3D(0, 1, 0)),
                new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.East, MaxDropSightHeight: 9, ExitOffset: new GridCoord3D(0, 1, 0))
            }
            : new[]
            {
                new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West, MaxDropSightHeight: 9),
                new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West, MaxDropSightHeight: 9)
            };

        string id = upward ? "rampa subida 2x3x3" : "rampa descida 2x3x3";
        var kind = upward ? TransportSegmentKind.RampOrLiftUp : TransportSegmentKind.RampOrLiftDown;
        var exit = upward ? new GridCoord3D(3, 2, 0) : new GridCoord3D(1, 0, 0);
        return new TransportPieceDef(id, id, FlowChannel.Solid, kind, exit, cells,
            maxRatePerSecond: 4.0, routingCost: 1.0, bufferCapacity: 4,
            connections: new TransportConnections([], outputs, InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef CreateSmallChute()
    {
        var cells = new[]
        {
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1),
            new GridCoord3D(2, 0, 0), new GridCoord3D(2, 0, 1)
        };
        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.East),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.South),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down)
        };
        var outputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down, MaxDropSightHeight: 9),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down, MaxDropSightHeight: 9)
        };
        return new TransportPieceDef("small chute", "small chute", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 0, 1), cells, maxRatePerSecond: 4.0, routingCost: 1.0, bufferCapacity: 1,
            connections: new TransportConnections([], outputs, InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef CreateStackContainer()
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= 2; x++)
        for (int y = 0; y <= 1; y++)
        for (int z = 0; z <= 1; z++)
            cells.Add(new GridCoord3D(x, y, z));

        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 1, 1), Direction3D.West)
        };
        var outputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1)
        };
        return new TransportPieceDef("stack container", "stack container", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), cells, maxRatePerSecond: 1.33, routingCost: 1.0,
            stackSize: 5, bufferCapacity: 100,
            connections: new TransportConnections([], outputs, OutputDistribution.RoundRobin, InputPorts: inputs));
    }

    [Fact]
    public void ElevatedFlatRoute_StaysOnElevationWithoutRampsOrChutes()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 10, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(2, 1, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dst", new GridCoord3D(2, 1, 2),
            ports: [new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input)]);

        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 3, 2));
        var dst = new MachineInstance("dst#1", dstDef, new GridCoord3D(15, 3, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var pieces = new[] { CreateBelt2x1(), CreateBelt2x3(), CreateRamp(true), CreateRamp(false), CreateSmallChute() };
        var net = new RouteNetRequest("elev-flat", "plate", FlowChannel.Solid, 1.0,
            src.GetExternalPorts().Single(), dst.GetExternalPorts().Single());

        var result = new PathFinder3DRouter().RouteAll(layout, [net], new RoutingOptions
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true
        });

        Assert.Empty(result.FailedNetIds);
        Assert.Equal(0, result.RemainingConflicts);
        var route = Assert.Single(result.Routes);
        Assert.DoesNotContain(route.Cells, c => c.PieceId is "rampa subida 2x3x3" or "rampa descida 2x3x3" or "small chute");
        Assert.All(route.Cells, c => Assert.Equal(3, c.Cell.Y));
    }

    [Fact]
    public void OneBlockDrop_PrefersFreefallOverSmallChuteOrDownRamp()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 10, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(2, 1, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dst", new GridCoord3D(2, 1, 2),
            ports: [new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input)]);

        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 4, 2));
        var dst = new MachineInstance("dst#1", dstDef, new GridCoord3D(10, 3, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var pieces = new[] { CreateBelt2x1(), CreateBelt2x3(), CreateRamp(false), CreateSmallChute() };
        var net = new RouteNetRequest("drop-1", "plate", FlowChannel.Solid, 1.0,
            src.GetExternalPorts().Single(), dst.GetExternalPorts().Single());

        var result = new PathFinder3DRouter().RouteAll(layout, [net], new RoutingOptions
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true
        });

        Assert.Empty(result.FailedNetIds);
        Assert.Equal(0, result.RemainingConflicts);
        var route = Assert.Single(result.Routes);
        Assert.DoesNotContain(route.Cells, c => c.PieceId is "small chute" or "rampa descida 2x3x3");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ActivePackCollectors_StacksEarlyWithoutOverloadingLooseBelts()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(24, 10, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var minerEastDef = new MachineDef("miner-e", new GridCoord3D(2, 2, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var minerWestDef = new MachineDef("miner-w", new GridCoord3D(2, 2, 2),
            ports: [new PortDef("out", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Output)]);
        var dstDef = new MachineDef("consumer", new GridCoord3D(3, 4, 4),
            ports:
            [
                new PortDef("in0", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input),
                new PortDef("in1", new GridCoord3D(0, 0, 2), Direction3D.West, PortDirection.Input)
            ]);

        var dst = new MachineInstance("consumer#1", dstDef, new GridCoord3D(19, 3, 1));
        layout.AddPlaceable(dst);
        var dstPorts = dst.GetExternalPorts().ToArray();

        var nets = new List<RouteNetRequest>();
        int idx = 1;
        // Duas baias de 6 mineradoras (12 * 0,4/s = 4,8/s > 4,0/s solto).
        foreach (int bayBaseX in new[] { 0, 8 })
        {
            for (int row = 0; row < 3; row++)
            {
                int z = row * 2;
                var mEast = new MachineInstance($"m-e-{idx}", minerEastDef, new GridCoord3D(bayBaseX, 4, z));
                layout.AddPlaceable(mEast);
                nets.Add(new RouteNetRequest($"ore-{idx}", "ore", FlowChannel.Solid, 0.4,
                    mEast.GetExternalPorts().Single(), dstPorts[0], TargetPortOptions: dstPorts, PreferPackedDelivery: true));
                idx++;

                var mWest = new MachineInstance($"m-w-{idx}", minerWestDef, new GridCoord3D(bayBaseX + 4, 4, z));
                layout.AddPlaceable(mWest);
                nets.Add(new RouteNetRequest($"ore-{idx}", "ore", FlowChannel.Solid, 0.4,
                    mWest.GetExternalPorts().Single(), dstPorts[0], TargetPortOptions: dstPorts, PreferPackedDelivery: true));
                idx++;
            }
        }

        var pieces = new[] { CreateBelt2x1(), CreateBelt2x3(), CreateRamp(true), CreateSmallChute(), CreateStackContainer() };
        var result = new PathFinder3DRouter().RouteAll(layout, nets, new RoutingOptions
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true
        });

        Assert.Empty(result.FailedNetIds);
        Assert.Equal(0, result.RemainingConflicts);
        Assert.Equal(nets.Count, result.Routes.Count);

        foreach (var r in result.Routes) layout.SetRoute(r);
        var report = LayoutValidationPipeline.CreateDefault().Validate(layout, pieces);
        Assert.True(report.IsValid, string.Join(" | ", report.Errors.Select(e => $"{e.Code}: {e.Message}")));

        var stackOriginsX = result.Routes
            .SelectMany(r => r.Cells)
            .Where(c => c.PieceId == "stack container" && c.PieceOrigin.HasValue)
            .Select(c => c.PieceOrigin!.Value.X)
            .Distinct()
            .ToArray();
        Assert.NotEmpty(stackOriginsX);
        Assert.Contains(stackOriginsX, x => x < 17);

        var looseByPiece = result.Routes
            .SelectMany(r => r.Cells.Select(c => (r, c)))
            .Where(x => x.c.PieceId is not null && (x.c.UnitsPerVolume ?? x.r.SourceUnitsPerVolume) == 1)
            .GroupBy(x => (x.c.PieceId, x.c.PieceOrigin, x.c.PieceHeading))
            .Select(g => g.DistinctBy(x => x.r.NetId).Sum(x => x.r.RequiredRatePerSecond));
        Assert.All(looseByPiece, rate => Assert.True(rate <= 3.0 + 1e-6, $"Esteira solta excedeu 3.0/s: {rate}"));
    }

    [Fact]
    public void CommandHistory_DefaultCapacitySupportsLargeUndoAndExplicitCapStillEvicts()
    {
        Assert.True(CommandHistory.DefaultMaxCapacity >= 50_000);
        var session = new FactorySession();
        Assert.Equal(CommandHistory.DefaultMaxCapacity, session.History.MaxCapacity);

        int value = 0;
        var large = new CommandHistory();
        for (int i = 0; i < 1500; i++)
            large.Execute(new CounterCommand($"inc-{i}", () => value++, () => value--));

        Assert.Equal(1500, value);
        Assert.Equal(1500, large.UndoCount);
        for (int i = 0; i < 1500; i++)
            Assert.True(large.Undo());

        Assert.Equal(0, value);
        Assert.Equal(1500, large.RedoCount);

        int boundedVal = 0;
        var bounded = new CommandHistory(3);
        for (int i = 0; i < 4; i++)
            bounded.Execute(new CounterCommand($"b-{i}", () => boundedVal++, () => boundedVal--));

        Assert.Equal(3, bounded.UndoCount);
        Assert.True(bounded.Undo());
        Assert.True(bounded.Undo());
        Assert.True(bounded.Undo());
        Assert.False(bounded.Undo());
        Assert.Equal(1, boundedVal);
    }
}
