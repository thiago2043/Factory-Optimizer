using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage32FreeModeFastFailAndFlatLayersTests
{
    private sealed class CountingRouter : IRoutingSolver
    {
        public int CallCount { get; private set; }
        public RoutingResult RouteAll(FactoryLayout layout, IReadOnlyList<RouteNetRequest> nets, RoutingOptions? options = null)
        {
            CallCount++;
            return new RoutingResult(0, 0, Array.Empty<TransportRoute>(), Array.Empty<string>());
        }
    }

    [Fact]
    public void RouteProduction_WithAbortOnUnpairedNotes_SkipsRouterWhenFlowHasNoSourceAnchor()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("plate", "Plate"));
        catalog.RegisterItem(new ItemDef("gear", "Gear"));
        var asmDef = new MachineDef("asm", new GridCoord3D(2, 2, 2),
            ports:
            [
                new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
                new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)
            ]);
        catalog.RegisterMachine(asmDef);
        catalog.RegisterRecipe(new RecipeDef("make-gear", 1.0, "asm",
            new Dictionary<string, double> { ["plate"] = 1.0 },
            new Dictionary<string, double> { ["gear"] = 1.0 }));

        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["gear"] = 1.0 }));
        Assert.True(plan.IsMathematicallyOptimal);

        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 4, 10)));
        var layout = new FactoryLayout(space, new Voxel3DRuleset("3D", maxHeightY: 4, supportsFreefall: true, requireGroundOrSupport: false));
        var inst = new MachineInstance("make-gear#1", asmDef, new GridCoord3D(4, 0, 4), 0, "make-gear");
        layout.AddPlaceable(inst);

        var counter = new CountingRouter();
        var (_, notes) = FlowPortMatcher.RouteProduction(
            catalog, plan,
            new Dictionary<string, IReadOnlyList<MachineInstance>> { ["make-gear"] = [inst] },
            layout, new RoutingOptions(), counter, includeSurplus: false, abortOnUnpairedNotes: true);

        Assert.NotEmpty(notes);
        Assert.Equal(0, counter.CallCount);
    }

    [Fact]
    public void MultiHeightTargetMachine_WithGroundInputAndUpperInputs_RoutesFlatWithoutClimbing()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 10, 8)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);
        var layout = new FactoryLayout(space, rules, new PhysicsConfig(AllowDirectCoupling: false));

        var srcDef = new MachineDef("src", new GridCoord3D(2, 2, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]);
        var dstDef = new MachineDef("dual-asm", new GridCoord3D(3, 4, 3),
            ports:
            [
                new PortDef("in-y0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input),
                new PortDef("in-y1", new GridCoord3D(0, 1, 0), Direction3D.West, PortDirection.Input),
                new PortDef("in-y2", new GridCoord3D(0, 2, 0), Direction3D.West, PortDirection.Input),
                new PortDef("in-y3", new GridCoord3D(0, 3, 0), Direction3D.West, PortDirection.Input)
            ]);

        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(1, 0, 2));
        var dst = new MachineInstance("dst#1", dstDef, new GridCoord3D(10, 0, 2));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dst);

        var belt = new TransportPieceDef("belt", "belt", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), [new GridCoord3D(1, 0, 0)], maxRatePerSecond: 4.0, routingCost: 1.0,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East)], AllExternalInputs: true));

        var containerCells = new List<GridCoord3D>();
        for (int x = 1; x <= 2; x++)
        for (int y = 0; y <= 1; y++)
        for (int z = 0; z <= 1; z++)
            containerCells.Add(new GridCoord3D(x, y, z));
        var container = new TransportPieceDef("stack", "stack", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 0), containerCells, maxRatePerSecond: 1.33, routingCost: 1.0, stackSize: 5, bufferCapacity: 100,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East)], OutputDistribution.RoundRobin, AllExternalInputs: true));

        var dstPorts = dst.GetExternalPorts().ToArray();
        var net = new RouteNetRequest("net-flat", "plate", FlowChannel.Solid, 1.0,
            src.GetExternalPorts().Single(), dstPorts[0], TargetPortOptions: dstPorts);

        var result = new PathFinder3DRouter().RouteAll(layout, [net], new RoutingOptions { TransportPieces = [belt, container] });
        Assert.Empty(result.FailedNetIds);
        var route = Assert.Single(result.Routes);
        Assert.All(route.Cells, c => Assert.Equal(0, c.Cell.Y));
    }
}