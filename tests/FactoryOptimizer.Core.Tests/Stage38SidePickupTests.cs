using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage38SidePickupTests
{
    [Fact]
    public void OneLimitAlternatesBetweenAdjacentBuffersAndTakesOncePerStack()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        var belt = TransportPieceDef.CreateStraightBelt("belt", "Esteira", FlowChannel.Solid, 1, 4);
        catalog.RegisterTransportPiece(belt);
        var zero = GridCoord3D.Zero;
        var second = zero.Step(Direction3D.South);
        catalog.RegisterTransportPiece(new TransportPieceDef("tap", "Retirada dupla", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, zero, [zero, second], maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(zero, Direction3D.East), new(second, Direction3D.East)],
                Distribution: OutputDistribution.RoundRobin, InputPorts: [new(zero, Direction3D.West), new(second, Direction3D.West)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1));
        var machine = new MachineDef("assembler", GridCoord3D.One, ports:
        [
            new PortDef("in", zero, Direction3D.North, PortDirection.Input),
            new PortDef("out", zero, Direction3D.South, PortDirection.Output)
        ], buffers: [new MachineBuffer("slot", 1)], inputPaths: [new MachinePortPath("in", BufferId: "slot")]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, machine.Id,
            new Dictionary<string, double> { ["ore"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot", "ore")]));

        var layout = new FactoryLayout(new BoundingBox3D(zero, new(5, 1, 4)), new Grid2DRuleset());
        for (int x = 1; x <= 2; x++)
        {
            var placed = new MachineInstance($"assembler-{x}", machine, new(x, 0, 2), assignedRecipeId: "make");
            layout.AddPlaceable(placed);
            var sink = CreatePort($"sell-{x}", new(x, 0, 3), Direction3D.North, PortDirection.Input);
            layout.SetRoute(new TransportRoute($"sale-{x}", "product", FlowChannel.Solid, 1,
                placed.GetExternalPorts().Single(p => p.Definition.Id == "out"), sink, [], 0, isDirectCoupling: true));
        }
        var trunk = Enumerable.Range(1, 3).Select(x => new TransportCell(new(x, 0, 0), Direction3D.East, Direction3D.East,
            FlowChannel.Solid, belt.SegmentKind, belt.Id, PieceOrigin: new(x - 1, 0, 0), PieceHeading: Direction3D.East)).ToArray();
        layout.SetRoute(new TransportRoute("trunk", "ore", FlowChannel.Solid, 0.25,
            CreatePort("supply", zero, Direction3D.East, PortDirection.Output),
            CreatePort("end", new(4, 0, 0), Direction3D.West, PortDirection.Input),
            trunk, 3, package: new PackageContents("ore", 5)));

        Assert.Equal(2, SidePickupPlanner.Connect(layout, catalog, catalog.TransportPieces.Values, shareOutputs: true));
        var pickups = layout.Routes.Values.Where(r => r.IsSidePickup).ToArray();
        Assert.Single(pickups.Select(r => r.Cells[0].PieceOrigin).Distinct());
        Assert.Equal(2, pickups.Select(r => r.Cells[0].OutputIndex).Distinct().Count());
        Assert.Empty(LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog).Errors);
        var deliveries = TransportTimeline.Run(layout, catalog, 27).Deliveries.ToDictionary(d => d.RouteId);
        Assert.Equal(3, deliveries["sale-1"].Units);
        Assert.Equal(3, deliveries["sale-2"].Units);
        Assert.Equal(24, deliveries["trunk"].Units);

        static WorldPort CreatePort(string id, GridCoord3D cell, Direction3D face, PortDirection direction) =>
            new(new PortDef(id, GridCoord3D.Zero, face, direction), cell, face);
    }

    [Fact]
    public void RoutesOneSupplyLineToThreeBuffersAndCollectsProductsAtOneSellZone()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product", unitValue: 1));
        var zero = GridCoord3D.Zero;
        var belt = new TransportPieceDef("belt", "Esteira", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            zero, [zero], maxRatePerSecond: 4,
            connections: new TransportConnections([Direction3D.West, Direction3D.North, Direction3D.South],
                [new TransportPort(zero, Direction3D.East)]));
        catalog.RegisterTransportPiece(belt);
        catalog.RegisterTransportPiece(new TransportPieceDef("tap", "Retirada", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, zero, [zero], maxRatePerSecond: 2, routingCost: 10,
            connections: new TransportConnections([Direction3D.West], [new TransportPort(zero, Direction3D.East)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1));
        var source = new MachineDef("source", GridCoord3D.One,
            ports: [new PortDef("out", zero, Direction3D.East, PortDirection.Output)]);
        var receiver = new MachineDef("receiver", GridCoord3D.One, ports:
        [
            new PortDef("in", zero, Direction3D.North, PortDirection.Input),
            new PortDef("out", zero, Direction3D.South, PortDirection.Output)
        ], buffers: [new MachineBuffer("slot", 1)], inputPaths: [new MachinePortPath("in", BufferId: "slot")]);
        catalog.RegisterMachine(source);
        catalog.RegisterMachine(receiver);
        catalog.RegisterRecipe(new RecipeDef("extract", 1.0 / 3, source.Id, null,
            new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("make", 1, receiver.Id,
            new Dictionary<string, double> { ["ore"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot", "ore")]));

        var miners = new MachineInstance("source", source, zero, assignedRecipeId: "extract");
        var receivers = new MachineInstance[]
        {
            new("first", receiver, new(1, 0, 2), assignedRecipeId: "make"),
            new("second", receiver, new(2, 0, 2), assignedRecipeId: "make"),
            new("tail", receiver, new(5, 0, 0), rotationQuarterTurns: 3, assignedRecipeId: "make")
        };
        var store = new FixedAnchor("sale", "Venda", FixedAnchorKind.SellZone, new(6, 0, 0), new(1, 1, 4),
        [
            new PortDef("sell-direct", zero, Direction3D.West, PortDirection.Input),
            new PortDef("sell-line", new(0, 0, 3), Direction3D.West, PortDirection.Input)
        ]);
        var space = new BuildSpace([new BoundingBox3D(zero, new(7, 1, 4))], fixedAnchors: [store]);
        var layout = new FactoryLayout(space, new Grid2DRuleset());
        layout.AddPlaceable(miners);
        foreach (var receiverInstance in receivers) layout.AddPlaceable(receiverInstance);
        var placement = new PlacementResult(layout,
            new Dictionary<string, IReadOnlyList<MachineInstance>> { ["extract"] = [miners], ["make"] = receivers }, [], 0, 0, 0);
        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 3 }));

        using var run = new OptimizationRunControl();
        using var scope = OptimizationRunContext.Enter(run);
        var result = FlowPortMatcher.TryRouteThroughSidePickups(catalog, plan, placement,
            RoutingOptions.FromPhysics(layout.Physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() },
            new PathFinder3DRouter());

        Assert.True(result is not null, run.BuildLogText());
        Assert.Equal(2, result!.Routes.Values.Count(route => route.IsSidePickup));
        var sales = result.Routes.Values.Where(route => route.ItemId == "product").ToArray();
        Assert.Equal(3, sales.Length);
        Assert.All(sales, sale => Assert.True(store.Bounds.Contains(sale.TargetPort.WorldCell)));
        var routedSales = sales.Where(sale => !sale.IsDirectCoupling).ToArray();
        Assert.Equal(2, routedSales.Length);
        Assert.Equal(routedSales[0].Cells[^1].PieceOrigin, routedSales[1].Cells[^1].PieceOrigin);
        Assert.Empty(LayoutValidationPipeline.CreateDefault().Validate(result, catalog.TransportPieces.Values, catalog).Errors);
        var simulation = TransportTimeline.Run(result, catalog, 30);
        Assert.Equal(3, simulation.Deliveries.Count(delivery => delivery.ItemId == "product" && delivery.Units > 0));
    }

    [Fact]
    public void ElevatedPickupCanDropOntoARegisteredBeltAtTheBufferHeight()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        var trunk = TransportPieceDef.CreateStraightBelt("trunk", "Linha", FlowChannel.Solid, 1, 4);
        catalog.RegisterTransportPiece(trunk);
        var upper = GridCoord3D.Zero.Step(Direction3D.Up);
        catalog.RegisterTransportPiece(new TransportPieceDef("tap", "Retirada", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, upper, [GridCoord3D.Zero, upper], maxRatePerSecond: 2,
            connections: new TransportConnections([Direction3D.West],
                [new TransportPort(upper, Direction3D.East, MaxDropSightHeight: 1)],
                InputPorts: [new TransportPort(GridCoord3D.Zero, Direction3D.West)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1));
        var entry = new TransportPort(GridCoord3D.Zero, Direction3D.Up);
        catalog.RegisterTransportPiece(new TransportPieceDef("belt", "Esteira curta", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, GridCoord3D.Zero, [GridCoord3D.Zero], maxRatePerSecond: 4,
            connections: new TransportConnections([], [new TransportPort(GridCoord3D.Zero, Direction3D.East)],
                InputPorts: [entry], BeltInputs: [entry])));
        var machine = new MachineDef("assembler", GridCoord3D.One, ports:
        [
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, isBeltInput: true),
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)
        ], buffers: [new MachineBuffer("slot", 1)], inputPaths: [new MachinePortPath("in", BufferId: "slot")]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, machine.Id, new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["product"] = 1 }, inputPositions: [new RecipePosition("slot", "ore")]));
        var physics = PhysicsConfig.Default with { AllowBackboardFreefall = true, FactoryRules =
        [
            new FactoryRule("tap", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always)
        ] };
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(6, 2, 5)),
            new Voxel3DRuleset(supportsFreefall: true), physics);
        var placed = new MachineInstance("assembler", machine, new GridCoord3D(4, 0, 2), assignedRecipeId: "make");
        layout.AddPlaceable(placed);

        WorldPort Port(string id, GridCoord3D cell, Direction3D face, PortDirection direction) =>
            new(new PortDef(id, GridCoord3D.Zero, face, direction), cell, face);
        var main = Enumerable.Range(1, 3).Select(z => new TransportCell(new GridCoord3D(1, 0, z),
            Direction3D.South, Direction3D.South, FlowChannel.Solid, trunk.SegmentKind, trunk.Id,
            PieceOrigin: new GridCoord3D(1, 0, z - 1), PieceHeading: Direction3D.South)).ToArray();
        layout.SetRoute(new TransportRoute("main", "ore", FlowChannel.Solid, 0.25,
            Port("source", new(1, 0, 0), Direction3D.South, PortDirection.Output),
            Port("remainder", new(1, 0, 4), Direction3D.North, PortDirection.Input), main, 3,
            package: new PackageContents("ore", 5)));
        layout.SetRoute(new TransportRoute("sale", "product", FlowChannel.Solid, 1, placed.GetExternalPorts()[1],
            Port("sell", new(5, 0, 2), Direction3D.West, PortDirection.Input), [], 0, isDirectCoupling: true));

        Assert.Equal(1, SidePickupPlanner.Connect(layout, catalog, catalog.TransportPieces.Values));
        var route = layout.Routes["pickup-assembler-slot"];
        Assert.Equal(new[] { "tap", "belt" }, route.Cells.Select(c => c.PieceId).Distinct());
        Assert.Empty(LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog).Errors);
        var result = TransportTimeline.Run(layout, catalog, 30).Deliveries.ToDictionary(d => d.RouteId);
        Assert.True(result["sale"].Units > 0);
        Assert.True(result["main"].Units > result[route.NetId].Units);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(19)]
    public void FullPickupLeavesTheNextStackForDownstreamMachines(int size)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        var belt = TransportPieceDef.CreateStraightBelt("belt", "Esteira", FlowChannel.Solid, 1, 4);
        catalog.RegisterTransportPiece(belt);
        catalog.RegisterTransportPiece(new TransportPieceDef("tap", "Retirada", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, GridCoord3D.Zero, [GridCoord3D.Zero], maxRatePerSecond: 2,
            connections: new TransportConnections([Direction3D.West], [new TransportPort(GridCoord3D.Zero, Direction3D.East)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1));
        var machine = new MachineDef("assembler", GridCoord3D.One, ports:
        [
            new PortDef("in", GridCoord3D.Zero, Direction3D.North, PortDirection.Input),
            new PortDef("out", GridCoord3D.Zero, Direction3D.South, PortDirection.Output)
        ], buffers: [new MachineBuffer("slot", 1)], inputPaths: [new MachinePortPath("in", BufferId: "slot")]);
        catalog.RegisterMachine(machine);
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 4)), new Grid2DRuleset());
        var line = new List<TransportCell>();
        for (int x = 1; x <= 2; x++)
        {
            string name = x == 1 ? "slow" : "fast";
            catalog.RegisterRecipe(new RecipeDef(name, x == 1 ? 100 : 1, machine.Id,
                new Dictionary<string, double> { ["ore"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
                inputPositions: [new RecipePosition("slot", "ore")]));
            var placed = new MachineInstance(name, machine, new GridCoord3D(x, 0, 2), assignedRecipeId: name);
            layout.AddPlaceable(placed);
            var sink = new PortDef("sale", GridCoord3D.Zero, Direction3D.North, PortDirection.Input)
                .ToWorldPort(new GridCoord3D(x, 0, 3), GridCoord3D.One, 0);
            layout.SetRoute(new TransportRoute(name, "product", FlowChannel.Solid, 1, placed.GetExternalPorts()[1],
                sink, [], 0, isDirectCoupling: true));
            line.Add(new TransportCell(new GridCoord3D(x, 0, 0), Direction3D.East, Direction3D.East,
                FlowChannel.Solid, belt.SegmentKind, belt.Id, PieceOrigin: new GridCoord3D(x - 1, 0, 0),
                PieceHeading: Direction3D.East));
        }
        var source = new PortDef("supply", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, maxRatePerSecond: 0.25)
            .ToWorldPort(GridCoord3D.Zero, GridCoord3D.One, 0);
        var end = new PortDef("end", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)
            .ToWorldPort(new GridCoord3D(3, 0, 0), GridCoord3D.One, 0);
        layout.SetRoute(new TransportRoute("main", "ore", FlowChannel.Solid, 0.25, source, end, line, 2,
            package: size > 1 ? new PackageContents("ore", size) : null));
        Assert.Equal(2, SidePickupPlanner.Connect(layout, catalog, catalog.TransportPieces.Values));
        Assert.Equal(0, SidePickupPlanner.Connect(layout, catalog, catalog.TransportPieces.Values));

        var repo = new JsonProjectRepository();
        var restored = repo.Deserialize(repo.Serialize(new ProjectDocument("Teste", catalog, layout.Ruleset, layout.Space, layout)));
        layout = restored.Layout!;
        catalog = restored.Catalog;
        Assert.Equal(2, layout.Routes.Values.Count(route => route.IsSidePickup));
        var validator = LayoutValidationPipeline.CreateDefault();
        Assert.Empty(validator.Validate(layout, catalog.TransportPieces.Values, catalog).Errors);
        var result = TransportTimeline.Run(layout, catalog, 23);
        var deliveries = result.Deliveries.ToDictionary(delivery => delivery.RouteId);
        // Cinco pilhas. A primeira máquina recebe duas unidades e deixa uma no Limit ocupado.
        Assert.Equal(2, deliveries["pickup-slow-slot"].Units);
        Assert.Equal(1, result.Machines.Single(m => m.MachineId == "slow").WaitingOutside);
        Assert.Equal(size == 1 ? 2 : 5, deliveries["pickup-fast-slot"].Units);
        Assert.Equal(5L * size, deliveries["main"].Units + deliveries["pickup-fast-slot"].Units + 2 + 1);

        layout.RemoveRoute("main");
        Assert.Contains(validator.Validate(layout, catalog.TransportPieces.Values, catalog).Errors,
            issue => issue.Code == "SIDE_PICKUP_DISCONNECTED");
        Assert.All(TransportTimeline.Run(layout, catalog, 23).Deliveries, delivery => Assert.Equal(0, delivery.Units));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    public void DescendingRelayFeedsLowerBufferFromElevatedPickup(int relayCount)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        var trunk = TransportPieceDef.CreateStraightBelt("trunk", "Linha elevada", FlowChannel.Solid, 1, 4);
        catalog.RegisterTransportPiece(trunk);

        // Peça de retirada 2×2×2: entrada lateral em Y=0..1 e saída elevada em Y=1 com queda máxima 1.
        var tapCells = (from y in Enumerable.Range(0, 2)
            from z in Enumerable.Range(0, 2)
            from x in Enumerable.Range(1, 2)
            select new GridCoord3D(x, y, z)).ToArray();
        var tapInputs = (from y in Enumerable.Range(0, 2)
            from z in Enumerable.Range(0, 2)
            select new TransportPort(new GridCoord3D(1, y, z), Direction3D.West)).ToArray();
        var tapDef = new TransportPieceDef("tap", "Retirada 2x2x2", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(2, 1, 1), tapCells, maxRatePerSecond: 1.33,
            connections: new TransportConnections([],
                [
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1),
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1)
                ],
                InputPorts: tapInputs),
            bufferCapacity: 1, takeUnitsPerVolume: 1, tags: ["@container"]);
        catalog.RegisterTransportPiece(tapDef);

        // Rampa descendente 2×3×3: recebe por cima na ponta alta e emite horizontalmente em Y=0.
        var rampCells = (from y in Enumerable.Range(0, 3)
            from z in Enumerable.Range(0, 2)
            from x in Enumerable.Range(1, 3)
            select new GridCoord3D(x, y, z)).ToArray();
        var rampBeltInputs = new[]
        {
            new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.Up),
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.Up)
        };
        var rampDef = new TransportPieceDef("ramp", "Rampa descida 2x3x3", FlowChannel.Solid,
            TransportSegmentKind.RampOrLiftDown, new GridCoord3D(1, 0, 0), rampCells, maxRatePerSecond: 4,
            connections: new TransportConnections([],
                [
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
                    new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
                ],
                InputPorts: rampBeltInputs,
                BeltInputs: rampBeltInputs));
        catalog.RegisterTransportPiece(rampDef);

        var machine = new MachineDef("receiver", new GridCoord3D(1, 2, 2), ports:
        [
            new PortDef("in-0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, isBeltInput: true),
            new PortDef("in-1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input, isBeltInput: true),
            new PortDef("out", new GridCoord3D(0, 0, 0), Direction3D.East, PortDirection.Output)
        ], buffers: [new MachineBuffer("slot", 1)], inputPaths:
        [
            new MachinePortPath("in-0", BufferId: "slot"),
            new MachinePortPath("in-1", BufferId: "slot")
        ]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("make", 1, machine.Id,
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot", "ore")]));

        var physics = PhysicsConfig.Default with
        {
            AllowBackboardFreefall = true,
            FactoryRules =
            [
                new FactoryRule("@container", GridCoord3D.Zero, "", false,
                    FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always)
            ]
        };
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12 + relayCount, 5, 6)),
            new Voxel3DRuleset(supportsFreefall: true), physics);
        var placed = new MachineInstance("receiver", machine, new GridCoord3D(7, 0, 1), assignedRecipeId: "make");
        layout.AddPlaceable(placed);

        WorldPort Port(string id, GridCoord3D cell, Direction3D face, PortDirection direction) =>
            new(new PortDef(id, GridCoord3D.Zero, face, direction), cell, face);
        var main = Enumerable.Range(1, 3).Select(z => new TransportCell(new GridCoord3D(1, 2, z),
            Direction3D.South, Direction3D.South, FlowChannel.Solid, trunk.SegmentKind, trunk.Id,
            PieceOrigin: new GridCoord3D(1, 2, z - 1), PieceHeading: Direction3D.South)).ToArray();
        layout.SetRoute(new TransportRoute("main", "ore", FlowChannel.Solid, relayCount > 1 ? 3 : 0.25,
            Port("source", new(1, 2, 0), Direction3D.South, PortDirection.Output),
            Port("remainder", new(1, 2, 4), Direction3D.North, PortDirection.Input), main, 3,
            package: new PackageContents("ore", 5)));
        layout.SetRoute(new TransportRoute("sale", "product", FlowChannel.Solid, 1,
            placed.GetExternalPorts().Single(p => p.Definition.Id == "out"),
            Port("sell", new(8, 0, 1), Direction3D.West, PortDirection.Input), [], 0, isDirectCoupling: true));

        Assert.Equal(1, SidePickupPlanner.Connect(layout, catalog, catalog.TransportPieces.Values));
        var pickup = layout.Routes["pickup-receiver-slot"];
        Assert.Equal(new[] { "tap", "ramp" }, pickup.Cells.Select(c => c.PieceId).Distinct());
        if (relayCount > 0)
        {
            var west = new TransportPort(GridCoord3D.Zero, Direction3D.West);
            var relay = new TransportPieceDef("relay", "Esteira de ligação", FlowChannel.Solid,
                TransportSegmentKind.BeltOrPipe, GridCoord3D.Zero, [GridCoord3D.Zero], maxRatePerSecond: 4,
                connections: new TransportConnections([], [new(GridCoord3D.Zero, Direction3D.East)],
                    InputPorts: [west], BeltInputs: [west]));
            catalog.RegisterTransportPiece(relay);
            layout.RemoveRoute(pickup.NetId);
            layout.RemoveRoute("sale");
            layout.RemovePlaceable(placed.InstanceId);
            placed = new MachineInstance(placed.InstanceId, machine, placed.Origin.Step(Direction3D.East, relayCount), assignedRecipeId: "make");
            layout.AddPlaceable(placed);

            var target = placed.GetExternalPorts().Single(p => p.Definition.Id == pickup.TargetPort.Definition.Id);
            var relayCells = Enumerable.Range(0, relayCount).Select(offset =>
            {
                var coordinate = pickup.TargetPort.WorldCell.Step(Direction3D.East, offset);
                return new TransportCell(coordinate, Direction3D.East, Direction3D.East, FlowChannel.Solid,
                    relay.SegmentKind, relay.Id, PieceOrigin: coordinate, PieceHeading: Direction3D.East,
                    OutputIndex: 0, PieceEntryCell: coordinate, PieceEntryDirection: Direction3D.East);
            }).ToArray();
            var disconnected = new TransportRoute(pickup.NetId, pickup.ItemId, pickup.Channel, pickup.RequiredRatePerSecond,
                pickup.SourcePort, target, pickup.Cells, pickup.TotalCost);
            Assert.False(SidePickupPlanner.IsConnected(layout, disconnected, catalog.TransportPieces));
            pickup = new TransportRoute(pickup.NetId, pickup.ItemId, pickup.Channel, pickup.RequiredRatePerSecond,
                pickup.SourcePort, target, pickup.Cells.Concat(relayCells).ToArray(), pickup.TotalCost + relayCount * relay.RoutingCost);
            layout.SetRoute(pickup);

            var output = placed.GetExternalPorts().Single(p => p.Definition.Id == "out");
            var sink = Port("sell", output.ExternalNeighborCell, Direction3D.West, PortDirection.Input);
            layout.SetRoute(new TransportRoute("sale", "product", FlowChannel.Solid, 1, output, sink, [], 0, isDirectCoupling: true));
        }

        Assert.True(SidePickupPlanner.IsConnected(layout, pickup, catalog.TransportPieces));
        Assert.Empty(LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog).Errors);
        var sim = TransportTimeline.Run(layout, catalog, 30);
        Assert.True(sim.Deliveries.Single(d => d.RouteId == "sale").Units > 0);
        if (relayCount > 1)
        {
            var early = TransportTimeline.Run(layout, catalog, 15);
            long produced = sim.Deliveries.Single(d => d.RouteId == "sale").Units - early.Deliveries.Single(d => d.RouteId == "sale").Units;
            Assert.InRange(produced, 14, 15);
            Assert.InRange(sim.Machines.Single().WaitingUnitsOutside, 0, 1);
            Assert.True(sim.Deliveries.Single(d => d.RouteId == "main").Units > 0);
        }
    }

    private static (FactoryCatalog Catalog, BuildSpace Space, Voxel3DRuleset Ruleset, PhysicsConfig Physics) CreateDoubleTier3DBusFixture()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore0"));
        catalog.RegisterItem(new ItemDef("mid0"));
        catalog.RegisterItem(new ItemDef("ore1"));
        catalog.RegisterItem(new ItemDef("ingot1"));
        catalog.RegisterItem(new ItemDef("mid1"));
        catalog.RegisterItem(new ItemDef("product", unitValue: 100));

        // Peças de transporte sintéticas com mesma cinemática do barramento 3D duplo.
        static TransportPort[] FacePorts(IEnumerable<GridCoord3D> cells, Direction3D face) =>
            cells.Select(c => new TransportPort(c, face)).ToArray();

        TransportPort[] AllBeltInputs(IReadOnlyList<GridCoord3D> cells, IReadOnlyList<TransportPort>? excludedOutputs = null)
        {
            var list = new List<TransportPort>();
            var set = cells.ToHashSet();
            var excluded = excludedOutputs?.Select(o => (o.Cell, o.Face)).ToHashSet();
            foreach (var c in cells)
                foreach (var dir in new[] { Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West, Direction3D.Up, Direction3D.Down })
                    if (!set.Contains(c.Step(dir)) && excluded?.Contains((c, dir)) != true)
                        list.Add(new TransportPort(c, dir));
            return list.ToArray();
        }

        var belt1Cells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var belt1Outs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
        };
        var belt1Ins = AllBeltInputs(belt1Cells);
        catalog.RegisterTransportPiece(new TransportPieceDef("belt1", "Esteira curta", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(1, 0, 0), belt1Cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], belt1Outs, InputPorts: belt1Ins, BeltInputs: belt1Ins), bufferCapacity: 1));

        var belt3Cells = (from x in Enumerable.Range(1, 3) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, 0, z)).ToArray();
        var belt3Outs = new[]
        {
            new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
            new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East, MaxDropSightHeight: 9)
        };
        var belt3Ins = AllBeltInputs(belt3Cells);
        catalog.RegisterTransportPiece(new TransportPieceDef("belt3", "Esteira longa", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(3, 0, 0), belt3Cells, maxRatePerSecond: 4, routingCost: 1.5,
            connections: new TransportConnections([], belt3Outs, InputPorts: belt3Ins, BeltInputs: belt3Ins), bufferCapacity: 4));

        var rampCells = (from y in Enumerable.Range(0, 3) from x in Enumerable.Range(1, 3) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, y, z)).ToArray();
        var rampDownOuts = new[] { new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West) };
        var rampDownIns = AllBeltInputs(rampCells, rampDownOuts);
        catalog.RegisterTransportPiece(new TransportPieceDef("rampDown", "Rampa descida", FlowChannel.Solid,
            TransportSegmentKind.RampOrLiftDown, new GridCoord3D(1, 0, 0), rampCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([], rampDownOuts, InputPorts: rampDownIns, BeltInputs: rampDownIns), bufferCapacity: 4, tags: ["@rampa"]));

        var liftCells = (from y in Enumerable.Range(0, 3) from x in Enumerable.Range(1, 3) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, y, z)).ToArray();
        var rampUpOuts = new[] { new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.East), new TransportPort(new GridCoord3D(3, 2, 1), Direction3D.East) };
        var rampUpIns = AllBeltInputs(liftCells, rampUpOuts);
        catalog.RegisterTransportPiece(new TransportPieceDef("rampUp", "Rampa subida", FlowChannel.Solid,
            TransportSegmentKind.RampOrLiftUp, new GridCoord3D(3, 2, 0), liftCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([], rampUpOuts, InputPorts: rampUpIns, BeltInputs: rampUpIns), bufferCapacity: 4, tags: ["@rampa"]));

        var box2 = (from y in Enumerable.Range(0, 2) from x in Enumerable.Range(1, 2) from z in Enumerable.Range(0, 2) select new GridCoord3D(x, y, z)).ToArray();
        var box2WestIn = FacePorts(box2.Where(c => c.X == 1), Direction3D.West);
        var tapWestIn = FacePorts(box2.Where(c => c.X == 1 && c.Y == 0), Direction3D.West);
        var box2EastOut = new[]
        {
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1)
        };
        catalog.RegisterTransportPiece(new TransportPieceDef("tap", "Retirada", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(2, 1, 1), box2, maxRatePerSecond: 1.33, routingCost: 5,
            connections: new TransportConnections([], box2EastOut, Distribution: OutputDistribution.RoundRobin, InputPorts: tapWestIn),
            bufferCapacity: 1, takeUnitsPerVolume: 1, tags: ["@container"]));
        catalog.RegisterTransportPiece(new TransportPieceDef("pacer", "Empilhador", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(2, 1, 1), box2, maxRatePerSecond: 1.33, routingCost: 4,
            connections: new TransportConnections([], box2EastOut, Distribution: OutputDistribution.RoundRobin, InputPorts: box2WestIn),
            stackSize: 3, bufferCapacity: 100, tags: ["@container"]));

        static PortDef[] AllInputs(int sx, int sz, Func<GridCoord3D, Direction3D, bool>? exclude = null)
        {
            var ports = new List<PortDef>();
            int idx = 0;
            for (int x = 0; x < sx; x++)
                for (int z = 0; z < sz; z++)
                {
                    var cell = new GridCoord3D(x, 0, z);
                    void Add(Direction3D face)
                    {
                        if (exclude?.Invoke(cell, face) == true) return;
                        ports.Add(new PortDef($"in-{++idx}", cell, face, PortDirection.Input, isBeltInput: true));
                    }
                    if (x == 0) Add(Direction3D.West);
                    if (x == sx - 1) Add(Direction3D.East);
                    if (z == 0) Add(Direction3D.North);
                    if (z == sz - 1) Add(Direction3D.South);
                    Add(Direction3D.Up);
                    Add(Direction3D.Down);
                }
            return ports.ToArray();
        }

        // Consumidora 6×4×6 com duas filas de entrada (slot1 e slot2) e saída central East.
        var consPorts = new List<PortDef>
        {
            new("out-1", new GridCoord3D(5, 0, 2), Direction3D.East, PortDirection.Output),
            new("out-2", new GridCoord3D(5, 0, 3), Direction3D.East, PortDirection.Output)
        };
        var consPaths = new List<MachinePortPath>();
        int cid = 0;
        void AddConsPort(GridCoord3D c, Direction3D f, string buf)
        {
            string id = $"in-{++cid}";
            consPorts.Add(new PortDef(id, c, f, PortDirection.Input, isBeltInput: true));
            consPaths.Add(new MachinePortPath(id, BufferId: buf));
        }
        foreach (int z in new[] { 0, 1 })
        {
            AddConsPort(new(0, 0, z), Direction3D.West, "slot2");
            AddConsPort(new(1, 0, z), Direction3D.North, "slot2");
            AddConsPort(new(0, 0, z), Direction3D.North, "slot2");
            AddConsPort(new(0, 0, z), Direction3D.Up, "slot2");
            AddConsPort(new(1, 0, z), Direction3D.Up, "slot2");
        }
        foreach (int z in new[] { 4, 5 })
        {
            AddConsPort(new(0, 0, z), Direction3D.West, "slot1");
            AddConsPort(new(0, 0, z), Direction3D.South, "slot1");
            AddConsPort(new(1, 0, z), Direction3D.South, "slot1");
            AddConsPort(new(0, 0, z), Direction3D.Up, "slot1");
            AddConsPort(new(1, 0, z), Direction3D.Up, "slot1");
        }
        // Remove duplicatas de face mantendo só faces externas válidas.
        var distinctConsPorts = consPorts
            .Where(p => p.Direction == PortDirection.Output ||
                (p.Face == Direction3D.West && p.LocalOffset.X == 0) ||
                (p.Face == Direction3D.North && p.LocalOffset.Z == 0) ||
                (p.Face == Direction3D.South && p.LocalOffset.Z == 5) ||
                p.Face == Direction3D.Up)
            .ToArray();
        var distinctConsPaths = consPaths.Where(mp => distinctConsPorts.Any(p => p.Id == mp.InputPortId)).ToArray();

        catalog.RegisterMachine(new MachineDef("consumer", new GridCoord3D(6, 4, 6), speedMultiplier: 2,
            ports: distinctConsPorts, buffers: [new MachineBuffer("slot1", 1), new MachineBuffer("slot2", 1)], inputPaths: distinctConsPaths,
            outputPriority: ["out-1", "out-2"]));
        catalog.RegisterMachine(new MachineDef("ext0", new GridCoord3D(5, 5, 5), speedMultiplier: 2,
            ports: [new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)], tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("ext1", new GridCoord3D(5, 5, 5), speedMultiplier: 2,
            ports: [new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)], tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("proc0", new GridCoord3D(7, 2, 6),
            ports: AllInputs(7, 6).Concat([new PortDef("out-1", new(6, 0, 2), Direction3D.East, PortDirection.Output), new PortDef("out-2", new(6, 0, 3), Direction3D.East, PortDirection.Output)]).ToArray(),
            outputPriority: ["out-1", "out-2"]));
        catalog.RegisterMachine(new MachineDef("pre1", new GridCoord3D(5, 2, 3),
            ports: AllInputs(5, 3).Concat([new PortDef("out-1", new(4, 0, 1), Direction3D.East, PortDirection.Output), new PortDef("out-2", new(4, 0, 2), Direction3D.East, PortDirection.Output)]).ToArray(),
            outputPriority: ["out-1", "out-2"]));
        catalog.RegisterMachine(new MachineDef("proc1", new GridCoord3D(5, 3, 4),
            ports: AllInputs(5, 4).Concat([new PortDef("out-1", new(4, 0, 1), Direction3D.East, PortDirection.Output), new PortDef("out-2", new(4, 0, 2), Direction3D.East, PortDirection.Output)]).ToArray(),
            outputPriority: ["out-1", "out-2"]));

        catalog.RegisterRecipe(new RecipeDef("r_ext0", 10, "ext0", null, new Dictionary<string, double> { ["ore0"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_ext1", 10, "ext1", null, new Dictionary<string, double> { ["ore1"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_proc0", 0.01, "proc0", new Dictionary<string, double> { ["ore0"] = 1 }, new Dictionary<string, double> { ["mid0"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_pre1", 0.01, "pre1", new Dictionary<string, double> { ["ore1"] = 1 }, new Dictionary<string, double> { ["ingot1"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_proc1", 0.01, "proc1", new Dictionary<string, double> { ["ingot1"] = 1 }, new Dictionary<string, double> { ["mid1"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_cons_a", 11.0, "consumer", new Dictionary<string, double> { ["mid0"] = 1, ["mid1"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot1", "mid0"), new RecipePosition("slot2", "mid1")]));
        catalog.RegisterRecipe(new RecipeDef("r_cons_b", 11.0, "consumer", new Dictionary<string, double> { ["mid1"] = 1, ["mid0"] = 1 }, new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("slot1", "mid1"), new RecipePosition("slot2", "mid0")]));

        var sellPorts = (from x in Enumerable.Range(0, 3) from z in Enumerable.Range(0, 3)
            from face in new[] { Direction3D.North, Direction3D.South, Direction3D.West, Direction3D.East, Direction3D.Up }
            select new PortDef($"s-{x}-{z}-{face}", new GridCoord3D(x, 0, z), face, PortDirection.Input, isBeltInput: true)).ToArray();
        var sellAnchor = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone, GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            sellPorts, placementMode: AnchorPlacementMode.AutoPlaceFixedSize);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(18, 14, 30))], fixedAnchors: [sellAnchor]);
        var ruleset = new Voxel3DRuleset(supportsFreefall: true);
        var physics = PhysicsConfig.Default with
        {
            AllowBackboardFreefall = true,
            AllowDirectCoupling = true,
            FactoryRules =
            [
                new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferLeftOutput, FactoryRuleCondition.Always, Headings: [Direction3D.North, Direction3D.West]),
                new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferRightOutput, FactoryRuleCondition.Always, Headings: [Direction3D.East, Direction3D.South]),
                new FactoryRule("@container", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always),
                new FactoryRule("@miner", GridCoord3D.Zero, "*", false, FactoryRuleEffect.SetDropSightHeight, FactoryRuleCondition.Always, DropSightHeight: 1),
                new FactoryRule("@miner", GridCoord3D.Zero, "@rampa", false, FactoryRuleEffect.SetDropSightHeight, FactoryRuleCondition.Always, DropSightHeight: 2)
            ]
        };

        return (catalog, space, ruleset, physics);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void SidePickupBusPlacerBuildsValidDoubleTier3DBus()
    {
        var (catalog, space, ruleset, physics) = CreateDoubleTier3DBusFixture();

        // 6 extratores de cada cadeia -> 1.2/s (<= 1.33/s no empilhador) e 7 consumidoras (cap 1.273/s > 1.2/s, 6 cap = 1.091/s < 1.2/s).
        var solver = new SimplexProductionSolver();
        var basePlan = solver.Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 1.2 }));
        Assert.Equal(ProductionSolveStatus.Optimal, basePlan.Status);

        var allocs = basePlan.Allocations.Select(a => a.RecipeId switch
        {
            "r_ext0" or "r_ext1" => a with { RoundedMachines = 6 },
            "r_cons_a" or "r_cons_b" => a with { RoundedMachines = 7 },
            _ => a with { RoundedMachines = 1 }
        }).ToArray();
        var scaledPlan = new ProductionPlan(basePlan.Status, basePlan.Message, basePlan.SimplexIterations, allocs,
            basePlan.ExactMachinesByType, basePlan.RoundedMachinesByType, basePlan.RawMaterialRates, basePlan.SurplusRates,
            basePlan.FlowRequirements, basePlan.TotalPower, basePlan.TotalFootprintArea, basePlan.NetProfitPerSecond,
            dependencyFlows: basePlan.DependencyFlows, targetRates: basePlan.TargetRates);

        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };
        var placementOpts = new PlacementOptions { Physics = physics };
        var busPlan = SidePickupBusPlacer.TryBuild(catalog, scaledPlan, space, ruleset, placementOpts, routing);
        Assert.NotNull(busPlan);

        using var run = new OptimizationRunControl();
        using var scope = OptimizationRunContext.Enter(run);
        var routed = FlowPortMatcher.TryRouteThroughSidePickups(catalog, busPlan!.EffectivePlan, busPlan.Placement, routing,
            new PathFinder3DRouter(), busPlan);
        Assert.True(routed is not null, run.BuildLogText());
        Assert.Empty(LayoutValidationPipeline.CreateDefault().Validate(routed!, catalog.TransportPieces.Values, catalog).Errors);

        var (before, after) = TransportTimeline.MeasureProduction(routed!, catalog, 5.5);
        Assert.False(before.Truncated);
        Assert.False(after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        Assert.True(after.Machines.Sum(m => (long)m.WaitingOutside) <= before.Machines.Sum(m => (long)m.WaitingOutside) + 2);
        var sellPortsSet = routed!.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts()).Select(p => p.Key).ToHashSet();
        var saleRoutes = routed.Routes.Values.Where(r => sellPortsSet.Contains(r.TargetPort.Key)).Select(r => r.NetId).ToHashSet();
        Assert.Equal(7, after.Deliveries.Count(d => saleRoutes.Contains(d.RouteId) && d.Units > 0));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("product")]
    [InlineData("")]
    public void PlotProfitOptimizerSelectsSidePickupBusWithoutMinimums(string focusItemId)
    {
        var (catalog, space, ruleset, physics) = CreateDoubleTier3DBusFixture();
        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };
        var placementOpts = new PlacementOptions { UseRepeatableModules = true, Physics = physics };

        using var run = new OptimizationRunControl();
        using var scope = OptimizationRunContext.Enter(run);
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(focusItemId: string.IsNullOrEmpty(focusItemId) ? null : focusItemId),
            space,
            ruleset,
            placementOpts,
            routing,
            physics);

        Assert.True(report.IsFeasible, report.Message + "\n" + run.BuildLogText(100));
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, run.BuildLogText(100));
        var layout = report.Layout!;
        Assert.Contains(layout.Routes.Values, r => r.IsSidePickup);
        Assert.Equal(7, layout.Placeables.Values.OfType<MachineInstance>().Count(m => m.Definition.Id == "consumer"));
        Assert.Empty(LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog).Errors);

        var (before, after) = TransportTimeline.MeasureProduction(layout, catalog, 5.5);
        Assert.False(before.Truncated);
        Assert.False(after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        Assert.True(after.Machines.Sum(m => (long)m.WaitingOutside) <= before.Machines.Sum(m => (long)m.WaitingOutside) + 2);
        var sellPortsSet = layout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts()).Select(p => p.Key).ToHashSet();
        var saleRoutes = layout.Routes.Values.Where(r => sellPortsSet.Contains(r.TargetPort.Key)).Select(r => r.NetId).ToHashSet();
        Assert.Equal(7, after.Deliveries.Count(d => saleRoutes.Contains(d.RouteId) && d.Units > 0));
    }
}
