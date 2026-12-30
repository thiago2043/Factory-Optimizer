using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testa todas as mecânicas genéricas de containers, rampas, quedas, alcance horizontal
/// e orientações fixas demonstradas nos vídeos do jogo.
/// </summary>
public sealed class Stage42RampAndContainerMechanicsTests
{
    private static PhysicsConfig BasePhysics(params FactoryRule[] extraRules) =>
        new(EnableBallisticArcs: false, AllowDirectCoupling: false, AllowBackboardFreefall: true,
            FactoryRules:
            [
                new FactoryRule("@container", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always),
                .. extraRules
            ]);

    private static FactoryLayout NewLayout(int sx, int sy, int sz, params FactoryRule[] extraRules) =>
        new(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(sx, sy, sz)),
            new Voxel3DRuleset("3D", maxHeightY: sy, supportsFreefall: true, requireGroundOrSupport: false),
            BasePhysics(extraRules));

    private static TransportPieceDef Belt1(string id = "belt1")
    {
        var cell = new GridCoord3D(1, 0, 0);
        var inputs = new[]
        {
            new TransportPort(cell, Direction3D.West),
            new TransportPort(cell, Direction3D.North),
            new TransportPort(cell, Direction3D.South),
            new TransportPort(cell, Direction3D.Up),
            new TransportPort(cell, Direction3D.Down)
        };
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            cell, [cell], maxRatePerSecond: 4, routingCost: 1, bufferCapacity: 4,
            connections: new TransportConnections([], [new TransportPort(cell, Direction3D.East, 9)],
                OutputDistribution.FirstCompatible, InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef Belt3(string id = "belt3")
    {
        var cells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(2, 0, 0), new GridCoord3D(3, 0, 0) };
        var inputs = new List<TransportPort>();
        foreach (var c in cells)
        {
            inputs.Add(new TransportPort(c, Direction3D.Up));
            inputs.Add(new TransportPort(c, Direction3D.North));
            inputs.Add(new TransportPort(c, Direction3D.South));
        }
        inputs.Add(new TransportPort(cells[0], Direction3D.West));
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            cells[2], cells, maxRatePerSecond: 4, routingCost: 1, bufferCapacity: 4,
            connections: new TransportConnections([], [new TransportPort(cells[2], Direction3D.East, 9)],
                OutputDistribution.FirstCompatible, InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef Container(string id = "limit", int bufferCap = 1, int take = 1, int horizontalSight = 2)
    {
        var cells = new[]
        {
            new GridCoord3D(1, 0, 0),
            new GridCoord3D(1, 1, 0)
        };
        return new TransportPieceDef(id, id, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            cells[1], cells, maxRatePerSecond: 4, routingCost: 1,
            bufferCapacity: bufferCap, takeUnitsPerVolume: take, tags: ["@container"],
            connections: new TransportConnections([],
                [new TransportPort(cells[1], Direction3D.East, MaxDropSightHeight: 1, MaxHorizontalSight: horizontalSight)],
                OutputDistribution.RoundRobin,
                InputPorts: [new TransportPort(cells[0], Direction3D.West, MaxHorizontalSight: horizontalSight)]));
    }

    private static TransportPieceDef Ramp(bool upward)
    {
        var cells = new List<GridCoord3D>();
        for (int x = 1; x <= 3; x++)
        for (int y = 0; y <= 2; y++)
            cells.Add(new GridCoord3D(x, y, 0));

        var inputs = new List<TransportPort>
        {
            new(new GridCoord3D(1, 0, 0), Direction3D.West),
            new(new GridCoord3D(1, 0, 0), Direction3D.North),
            new(new GridCoord3D(1, 0, 0), Direction3D.South),
            new(new GridCoord3D(1, 0, 0), Direction3D.Up),
            new(new GridCoord3D(2, 1, 0), Direction3D.North),
            new(new GridCoord3D(2, 1, 0), Direction3D.South),
            new(new GridCoord3D(2, 1, 0), Direction3D.Up),
            new(new GridCoord3D(2, 1, 0), upward ? Direction3D.West : Direction3D.East),
            new(new GridCoord3D(3, 2, 0), Direction3D.East),
            new(new GridCoord3D(3, 2, 0), Direction3D.North),
            new(new GridCoord3D(3, 2, 0), Direction3D.South),
            new(new GridCoord3D(3, 2, 0), Direction3D.Up, DropReceiveBonus: upward ? 0 : 1)
        };
        var outputs = upward
            ? new[] { new TransportPort(new GridCoord3D(3, 2, 0), Direction3D.East, 9, new GridCoord3D(0, 1, 0)) }
            : new[] { new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West, 9) };
        string id = upward ? "rampa subida" : "rampa descida";
        return new TransportPieceDef(id, id, FlowChannel.Solid,
            upward ? TransportSegmentKind.RampOrLiftUp : TransportSegmentKind.RampOrLiftDown,
            outputs[0].Cell, cells, maxRatePerSecond: 4, routingCost: 1, tags: ["@rampa"],
            connections: new TransportConnections([], outputs, OutputDistribution.FirstCompatible,
                InputPorts: inputs, BeltInputs: inputs));
    }

    private static TransportPieceDef SmallChute()
    {
        var cells = new[]
        {
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1),
            new GridCoord3D(2, 0, 0), new GridCoord3D(2, 0, 1)
        };
        var inputs = cells.SelectMany(c => new[]
        {
            new TransportPort(c, Direction3D.Up),
            new TransportPort(c, Direction3D.North),
            new TransportPort(c, Direction3D.South),
            new TransportPort(c, Direction3D.West),
            new TransportPort(c, Direction3D.East)
        }.Where(p => p.IsExternalTo(cells.ToHashSet()))).ToArray();
        return new TransportPieceDef("small chute", "small chute", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 1), cells, maxRatePerSecond: 4, routingCost: 1,
            allowedHeadings: [Direction3D.East],
            connections: new TransportConnections([],
                [
                    new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down, 9),
                    new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down, 9)
                ],
                OutputDistribution.FirstCompatible, InputPorts: inputs, BeltInputs: inputs));
    }

    private static WorldPort PlaceMachine(FactoryLayout layout, string id, GridCoord3D pos,
        Direction3D face, PortDirection dir, bool isBeltInput = false, IEnumerable<string>? tags = null)
    {
        var def = new MachineDef(id, GridCoord3D.One, tags: tags,
            ports: [new PortDef("p", GridCoord3D.Zero, face, dir, isBeltInput: isBeltInput)]);
        var inst = new MachineInstance(id, def, pos);
        layout.AddPlaceable(inst);
        return inst.GetExternalPorts().Single();
    }

    [Fact]
    public void SmallChute_AllowedHeadings_EnforcedInValidationAndManualPlacement()
    {
        var chute = SmallChute();
        var session = new FactorySession();
        session.ConfigureEnvironment(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 8, 10)),
            new Voxel3DRuleset("3D", 8, supportsFreefall: true, requireGroundOrSupport: false));
        session.UpsertTransportPiece(chute);

        Assert.True(session.TryPlaceManualTransport(chute.Id, new GridCoord3D(2, 2, 2), Direction3D.South));
        var placedRoute = Assert.Single(session.ActiveLayout!.Routes.Values);
        Assert.Equal(Direction3D.East, placedRoute.Cells[0].PieceHeading);

        // Validador rejeita uma rota gravada com orientação proibida.
        var badLayout = NewLayout(10, 8, 10);
        var badCells = chute.ProjectSweptCells(new GridCoord3D(2, 2, 2), Direction3D.South)
            .Select(c => new TransportCell(c, Direction3D.South, Direction3D.Down, FlowChannel.Solid,
                chute.SegmentKind, chute.Id, PieceOrigin: new GridCoord3D(2, 2, 2), PieceHeading: Direction3D.South, OutputIndex: 0))
            .ToArray();
        var src = PlaceMachine(badLayout, "src", new GridCoord3D(2, 3, 2), Direction3D.Down, PortDirection.Output);
        var dst = PlaceMachine(badLayout, "dst", new GridCoord3D(2, 1, 2), Direction3D.Up, PortDirection.Input);
        badLayout.SetRoute(new TransportRoute("bad", "ore", FlowChannel.Solid, 1, src, dst, badCells, 1));
        var report = LayoutValidationPipeline.CreateDefault().Validate(badLayout, [chute]);
        Assert.Contains(report.Errors, e => e.Code == "TRANSPORT_HEADING_FORBIDDEN");
    }

    [Theory]
    [InlineData(false, 2, true)]
    [InlineData(false, 3, false)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, false)]
    public void MinerDropSight_RampDownAllows2Blocks_RampUpAllowsOnly1Block(bool upward, int dropHeight, bool expectedOk)
    {
        var minerRuleGeneral = new FactoryRule("@miner", GridCoord3D.Zero, "*", false, FactoryRuleEffect.SetDropSightHeight,
            FactoryRuleCondition.Always, DropSightHeight: 1);
        var minerRuleDown = new FactoryRule("@miner", GridCoord3D.Zero, "rampa descida", false, FactoryRuleEffect.SetDropSightHeight,
            FactoryRuleCondition.Always, DropSightHeight: 2);
        var layout = NewLayout(8, 10, 3, minerRuleGeneral, minerRuleDown);

        var ramp = Ramp(upward);
        // Saída horizontal da mineradora em X=4 aponta para Oeste acima do degrau superior (3, 2, 1) -> queda exata = dropHeight.
        var src = PlaceMachine(layout, "miner", new GridCoord3D(4, 2 + dropHeight, 1), Direction3D.West, PortDirection.Output, tags: ["@miner"]);
        var dst = upward
            ? PlaceMachine(layout, "sink", new GridCoord3D(4, 3, 1), Direction3D.West, PortDirection.Input)
            : PlaceMachine(layout, "sink", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Input);

        var result = new PathFinder3DRouter().RouteAll(layout,
            [new RouteNetRequest("ore", "ore", FlowChannel.Solid, 1, src, dst)],
            new RoutingOptions { TransportPieces = [ramp], EnableBallisticArcs = false, MaxNegotiationIterations = 2 });

        Assert.True(expectedOk == result.CongestionResolved,
            $"upward={upward} dropHeight={dropHeight} expected={expectedOk} actual={result.CongestionResolved} " +
            (result.Routes.Count > 0 ? string.Join(" -> ", result.Routes[0].Cells.Select(c => $"{c.PieceId ?? "air"}@{c.Cell}({c.PieceOrigin}/{c.IncomingDirection}->{c.OutgoingDirection})")) : ""));
    }

    [Theory]
    [InlineData(false, 10, true)]
    [InlineData(false, 11, false)]
    [InlineData(true, 9, true)]
    [InlineData(true, 10, false)]
    public void BeltDropSight_RampDownTopAllows10Blocks_RampUpAllowsOnly9Blocks(bool upward, int dropHeight, bool expectedOk)
    {
        var layout = NewLayout(10, 16, 3);
        var ramp = Ramp(upward);
        var belt = Belt1();

        // Verifica queda direta única de uma esteira (visão=9) no degrau superior (3, 2, 1) da rampa em (0, 0, 1).
        var beltSrc = new TransportCell(new GridCoord3D(2, 2 + dropHeight, 1), Direction3D.East, Direction3D.East,
            FlowChannel.Solid, belt.SegmentKind, belt.Id, PieceOrigin: new GridCoord3D(1, 2 + dropHeight, 1),
            PieceHeading: Direction3D.East, OutputIndex: 0);
        var rampCells = ramp.ProjectSweptCells(new GridCoord3D(0, 0, 1), Direction3D.East)
            .Select(c => new TransportCell(c, Direction3D.Down, upward ? Direction3D.East : Direction3D.West,
                FlowChannel.Solid, ramp.SegmentKind, ramp.Id, PieceOrigin: new GridCoord3D(0, 0, 1),
                PieceHeading: Direction3D.East, OutputIndex: 0))
            .ToArray();
        var dummySrc = new WorldPort(new PortDef("o", GridCoord3D.Zero, Direction3D.East, PortDirection.Output),
            new GridCoord3D(0, 2 + dropHeight, 1), Direction3D.East);
        var dummyDst = new WorldPort(new PortDef("i", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
            new GridCoord3D(4, 0, 1), Direction3D.West);
        var net = new RouteNetRequest("ore", "ore", FlowChannel.Solid, 1, dummySrc, dummyDst);

        var connected = TransportTopology.ConnectedOutputs(layout, belt,
            new GridCoord3D(1, 2 + dropHeight, 1), Direction3D.East, net, [belt, ramp],
            c => c == beltSrc.Cell ? [beltSrc] : rampCells.Where(rc => rc.Cell == c));

        Assert.Equal(expectedOk, connected.Any());
    }

    [Fact]
    public void ContainerHorizontalSight_AllowsOneEmptyCellToAndFromBelt_ForbidsInvalidPairs_AndRespectsOcclusion()
    {
        var belt = Belt1();
        var box = Container();

        // 1. Esteira -> vazio -> Container (aceito)
        var layout1 = NewLayout(8, 5, 3);
        var s1 = PlaceMachine(layout1, "s", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output);
        var d1 = PlaceMachine(layout1, "d", new GridCoord3D(4, 1, 1), Direction3D.West, PortDirection.Input, isBeltInput: true);
        // Bloqueia célula de entrada imediata para obrigar salto horizontal de 1 bloco vazio em (2,0,1).
        var r1 = new PathFinder3DRouter().RouteAll(layout1,
            [new RouteNetRequest("n", "ore", FlowChannel.Solid, 1, s1, d1)],
            new RoutingOptions { TransportPieces = [belt, box], EnableBallisticArcs = false, MaxNegotiationIterations = 2 });
        Assert.True(r1.CongestionResolved);
        var rt1 = Assert.Single(r1.Routes);
        Assert.Contains(rt1.Cells, c => c.PieceId == "limit");

        // 2. Container -> vazio -> Máquina com esteira (ΔX=+2, ΔY=0, aceito)
        var layout2 = NewLayout(8, 5, 3);
        var s2 = PlaceMachine(layout2, "s", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output);
        var d2 = PlaceMachine(layout2, "d", new GridCoord3D(3, 1, 1), Direction3D.West, PortDirection.Input, isBeltInput: true);
        var r2 = new PathFinder3DRouter().RouteAll(layout2,
            [new RouteNetRequest("n", "ore", FlowChannel.Solid, 1, s2, d2)],
            new RoutingOptions { TransportPieces = [box], EnableBallisticArcs = false, MaxNegotiationIterations = 2 });
        Assert.True(r2.CongestionResolved);

        // 3. Container -> vazio -> Máquina SEM esteira (rejeitado)
        var layout3 = NewLayout(8, 5, 3);
        var s3 = PlaceMachine(layout3, "s", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output);
        var d3 = PlaceMachine(layout3, "d", new GridCoord3D(3, 1, 1), Direction3D.West, PortDirection.Input, isBeltInput: false);
        var r3 = new PathFinder3DRouter().RouteAll(layout3,
            [new RouteNetRequest("n", "ore", FlowChannel.Solid, 1, s3, d3)],
            new RoutingOptions { TransportPieces = [box], EnableBallisticArcs = false, MaxNegotiationIterations = 2 });
        Assert.False(r3.CongestionResolved);

        // 4. Esteira -> vazio -> Esteira (apenas esteiras, sem container: rejeitado)
        var layout4 = NewLayout(8, 5, 3);
        var s4 = PlaceMachine(layout4, "s", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output);
        var d4 = PlaceMachine(layout4, "d", new GridCoord3D(3, 0, 1), Direction3D.West, PortDirection.Input, isBeltInput: true);
        layout4.AddPlaceable(new MachineInstance("wall", new MachineDef("wall", GridCoord3D.One), new GridCoord3D(2, 1, 1)));
        var beltNoDrop = new TransportPieceDef("b-flat", "b-flat", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), [new GridCoord3D(1, 0, 0)], maxRatePerSecond: 4,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, 0)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)],
                BeltInputs: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)]));
        var boxSeg = new TransportCell(new GridCoord3D(1, 1, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            box.SegmentKind, box.Id, PieceOrigin: new GridCoord3D(0, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        var beltFar = new TransportCell(new GridCoord3D(3, 0, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            beltNoDrop.SegmentKind, beltNoDrop.Id, PieceOrigin: new GridCoord3D(2, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        var dummyNet = new RouteNetRequest("t", "ore", FlowChannel.Solid, 1, s4, d4);

        // Oclusão: parede em (2, 1, 1) bloqueia Container -> vazio -> Esteira em (3, 1, 1)
        var wallLayout = NewLayout(8, 5, 3);
        var sw = PlaceMachine(wallLayout, "s", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output);
        var dw = PlaceMachine(wallLayout, "d", new GridCoord3D(3, 1, 1), Direction3D.West, PortDirection.Input, isBeltInput: true);
        wallLayout.AddPlaceable(new MachineInstance("wall", new MachineDef("wall", GridCoord3D.One), new GridCoord3D(2, 1, 1)));
        var rw = new PathFinder3DRouter().RouteAll(wallLayout,
            [new RouteNetRequest("n", "ore", FlowChannel.Solid, 1, sw, dw)],
            new RoutingOptions { TransportPieces = [box], EnableBallisticArcs = false, MaxNegotiationIterations = 2 });
        Assert.False(rw.CongestionResolved);

        // Esteira -> vazio -> Esteira em ConnectedOutputs = vazio!
        var beltToBeltLayout = NewLayout(8, 5, 3);
        var bNet = new RouteNetRequest("b", "ore", FlowChannel.Solid, 1,
            new WorldPort(new PortDef("o", GridCoord3D.Zero, Direction3D.East, PortDirection.Output), GridCoord3D.Zero, Direction3D.East),
            new WorldPort(new PortDef("i", GridCoord3D.Zero, Direction3D.West, PortDirection.Input), new GridCoord3D(5, 0, 1), Direction3D.West));
        var beltAt1 = new TransportCell(new GridCoord3D(1, 0, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            beltNoDrop.SegmentKind, beltNoDrop.Id, PieceOrigin: new GridCoord3D(0, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        var beltAt3 = new TransportCell(new GridCoord3D(3, 0, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            beltNoDrop.SegmentKind, beltNoDrop.Id, PieceOrigin: new GridCoord3D(2, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        Assert.Empty(TransportTopology.ConnectedOutputs(beltToBeltLayout, beltNoDrop, new GridCoord3D(0, 0, 1), Direction3D.East,
            bNet, [beltNoDrop], c => c == beltAt1.Cell ? [beltAt1] : c == beltAt3.Cell ? [beltAt3] : []));

        // Container -> Container = vazio! (RequireBeltInput)
        var c2c = NewLayout(8, 5, 3);
        var box2 = new TransportCell(new GridCoord3D(2, 0, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            box.SegmentKind, box.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        Assert.Empty(TransportTopology.ConnectedOutputs(c2c, box, new GridCoord3D(0, 0, 1), Direction3D.East,
            dummyNet, [box], c => c == box2.Cell ? [box2] : []));
        _ = beltFar;
        _ = boxSeg;
    }

    [Fact]
    public void ContainerToRamp_ReachesMiddleStepOnRampUp_WhileFlatBeltDoesNot()
    {
        var rampUp = Ramp(upward: true);
        var box = Container();
        var beltNoDrop = new TransportPieceDef("b-flat", "b-flat", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), [new GridCoord3D(1, 0, 0)], maxRatePerSecond: 4,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, 0)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)],
                BeltInputs: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West)]));
        var layout = NewLayout(10, 6, 3);
        var dummy = new RouteNetRequest("r", "ore", FlowChannel.Solid, 1,
            new WorldPort(new PortDef("o", GridCoord3D.Zero, Direction3D.East, PortDirection.Output), GridCoord3D.Zero, Direction3D.East),
            new WorldPort(new PortDef("i", GridCoord3D.Zero, Direction3D.West, PortDirection.Input), new GridCoord3D(8, 0, 1), Direction3D.West));

        // Rampa de subida com origem em (1, 0, 1) -> caixa ocupada em X=2..4, Y=0..2, degrau do meio em (3, 1, 1) face West.
        var rampSeg = new TransportCell(new GridCoord3D(2, 1, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
            rampUp.SegmentKind, rampUp.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);

        // Container em (0, 0, 1) -> saída em (1, 1, 1) East -> neighbor=(2,1,1), depth=1 até (3,1,1) West -> 1+1 <= 2 (ACEITO).
        Assert.NotEmpty(TransportTopology.ConnectedOutputs(layout, box, new GridCoord3D(0, 0, 1), Direction3D.East,
            dummy, [box, rampUp], c => c == rampSeg.Cell ? [rampSeg] : []));

        // Esteira plana sem queda em (0, 1, 1) -> saída em (1, 1, 1) East -> neighbor=(2,1,1), depth=1 até (3,1,1) West -> 1+1 > 1 (REJEITADO).
        Assert.Empty(TransportTopology.ConnectedOutputs(layout, beltNoDrop, new GridCoord3D(0, 1, 1), Direction3D.East,
            dummy, [beltNoDrop, rampUp], c => c == rampSeg.Cell ? [rampSeg] : []));
    }

    [Fact]
    public void LimitContainer_RequiresStraightContinuationOnFlatBelt_AllowsDescendingRamp_RejectsIsolatedShortBelt()
    {
        var straightRule = new FactoryRule("@container", GridCoord3D.Zero, "", false,
            FactoryRuleEffect.RequireStraightSidePickup, FactoryRuleCondition.Always);
        var belt1 = Belt1();
        var belt3 = Belt3();
        var rampDown = Ramp(upward: false);
        var limit = Container();

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterTransportPiece(belt1);
        catalog.RegisterTransportPiece(belt3);
        catalog.RegisterTransportPiece(rampDown);
        catalog.RegisterTransportPiece(limit);

        // Caso A: esteira 2x1 isolada em (2, 0, 1) sem continuação -> REJEITA.
        var layShort = NewLayout(8, 5, 5, straightRule);
        var sA = PlaceMachine(layShort, "s", new GridCoord3D(1, 0, 1), Direction3D.East, PortDirection.Output);
        var dA = PlaceMachine(layShort, "d", new GridCoord3D(2, 0, 0), Direction3D.South, PortDirection.Input);
        var lineShort = new TransportRoute("main", "ore", FlowChannel.Solid, 1, sA, dA,
            [new TransportCell(new GridCoord3D(2, 0, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
                belt1.SegmentKind, belt1.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0)], 1);
        Assert.False(SidePickupPlanner.HasValidSidePickupContinuation(layShort, lineShort, lineShort.Cells[0], catalog.TransportPieces));

        // Caso B: esteira 2x3 reta (2,0,1)->(3,0,1)->(4,0,1) -> ACEITA na célula (2,0,1) e (3,0,1), REJEITA na ponta (4,0,1).
        var layLong = NewLayout(8, 5, 5, straightRule);
        var sB = PlaceMachine(layLong, "s", new GridCoord3D(1, 0, 1), Direction3D.East, PortDirection.Output);
        var dB = PlaceMachine(layLong, "d", new GridCoord3D(6, 0, 1), Direction3D.West, PortDirection.Input);
        var longCells = belt3.ProjectSweptCells(new GridCoord3D(1, 0, 1), Direction3D.East)
            .Select(c => new TransportCell(c, Direction3D.East, Direction3D.East, FlowChannel.Solid,
                belt3.SegmentKind, belt3.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0))
            .ToArray();
        var lineLong = new TransportRoute("main", "ore", FlowChannel.Solid, 1, sB, dB, longCells, 1);
        Assert.True(SidePickupPlanner.HasValidSidePickupContinuation(layLong, lineLong, longCells[0], catalog.TransportPieces));
        Assert.True(SidePickupPlanner.HasValidSidePickupContinuation(layLong, lineLong, longCells[1], catalog.TransportPieces));
        Assert.False(SidePickupPlanner.HasValidSidePickupContinuation(layLong, lineLong, longCells[2], catalog.TransportPieces));

        // Caso C: rampa descendente -> sempre permite passagem livre.
        var rampSeg = new TransportCell(new GridCoord3D(3, 1, 1), Direction3D.West, Direction3D.West, FlowChannel.Solid,
            rampDown.SegmentKind, rampDown.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        Assert.True(SidePickupPlanner.HasValidSidePickupContinuation(layLong, lineLong, rampSeg, catalog.TransportPieces));
    }

    [Fact]
    public void RampDownAboveRampUp_BlockTransferAndAmbiguousReceiverWarning()
    {
        var blockRule = new FactoryRule("rampa subida", new GridCoord3D(1, 3, 0), "rampa descida", true,
            FactoryRuleEffect.BlockTransfer, FactoryRuleCondition.RelativeElement);
        var layout = NewLayout(10, 10, 4, blockRule);
        var rampUp = Ramp(upward: true);
        var rampDown = Ramp(upward: false);
        var belt = Belt1();
        var pieces = new[] { rampUp, rampDown, belt }.ToDictionary(p => p.Id);

        // Regra espacial: rampa descida em (1, 3, 0) relativo à origem (0, 0, 1) da rampa subida -> (1, 3, 1).
        var downCell = new TransportCell(new GridCoord3D(1, 3, 1), Direction3D.West, Direction3D.West, FlowChannel.Solid,
            rampDown.SegmentKind, rampDown.Id, PieceOrigin: new GridCoord3D(0, 3, 1), PieceHeading: Direction3D.East);
        Assert.True(TransportTopology.IsTransferBlocked(layout, rampUp.Id, new GridCoord3D(0, 0, 1), Direction3D.East,
            c => c == downCell.Cell ? [downCell] : [], pieces: pieces));

        // Aviso AMBIGUOUS_RECEIVER_BUILD_ORDER: esteira sai de (1,1,1) para East -> belt em (2,1,1) E rampa em (2,0,1).
        var src = PlaceMachine(layout, "s", new GridCoord3D(0, 1, 1), Direction3D.East, PortDirection.Output);
        var dst = PlaceMachine(layout, "d", new GridCoord3D(3, 1, 1), Direction3D.West, PortDirection.Input);
        var routeA = new TransportRoute("a", "ore", FlowChannel.Solid, 1, src, dst,
            [
                new TransportCell(new GridCoord3D(1, 1, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
                    belt.SegmentKind, belt.Id, PieceOrigin: new GridCoord3D(0, 1, 1), PieceHeading: Direction3D.East, OutputIndex: 0),
                new TransportCell(new GridCoord3D(2, 1, 1), Direction3D.East, Direction3D.East, FlowChannel.Solid,
                    belt.SegmentKind, belt.Id, PieceOrigin: new GridCoord3D(1, 1, 1), PieceHeading: Direction3D.East, OutputIndex: 0)
            ], 2);
        var src2 = PlaceMachine(layout, "s2", new GridCoord3D(2, 1, 0), Direction3D.South, PortDirection.Output);
        var dst2 = PlaceMachine(layout, "d2", new GridCoord3D(1, 0, 1), Direction3D.East, PortDirection.Input);
        var routeB = new TransportRoute("b", "ore", FlowChannel.Solid, 1, src2, dst2,
            rampDown.ProjectSweptCells(new GridCoord3D(1, 0, 1), Direction3D.East)
                .Select(c => new TransportCell(c, Direction3D.Down, Direction3D.West, FlowChannel.Solid,
                    rampDown.SegmentKind, rampDown.Id, PieceOrigin: new GridCoord3D(1, 0, 1), PieceHeading: Direction3D.East, OutputIndex: 0))
                .ToArray(), 1);
        layout.SetRoute(routeA);
        layout.SetRoute(routeB);

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout, [belt, rampDown]);
        Assert.Contains(report.Warnings, w => w.Code == "AMBIGUOUS_RECEIVER_BUILD_ORDER");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildGuide_ShowsTheReceiverUsedByTheRouteOncePerPhysicalExit(bool usesLowerReceiver)
    {
        var layout = NewLayout(8, 6, 5);
        var catalog = new FactoryCatalog();
        var belt = Belt1();
        var ramp = Ramp(upward: false);
        catalog.RegisterTransportPiece(belt);
        catalog.RegisterTransportPiece(ramp);

        var source = PlaceMachine(layout, "source", new GridCoord3D(0, 1, 1), Direction3D.East, PortDirection.Output);
        var straightTarget = PlaceMachine(layout, "straight", new GridCoord3D(3, 1, 1), Direction3D.West, PortDirection.Input);
        var lowTarget = PlaceMachine(layout, "low", new GridCoord3D(2, 0, 3), Direction3D.North, PortDirection.Input);
        var sourceCell = new GridCoord3D(1, 1, 1);
        var directCell = new GridCoord3D(2, 1, 1);
        var emitter = new TransportCell(sourceCell, Direction3D.East, Direction3D.East, FlowChannel.Solid,
            belt.SegmentKind, belt.Id, PieceOrigin: new GridCoord3D(0, 1, 1), PieceHeading: Direction3D.East, OutputIndex: 0);
        var sameLevel = emitter with { Cell = directCell, PieceOrigin = sourceCell };
        var lower = new TransportCell(new GridCoord3D(2, 0, 1), Direction3D.Down, Direction3D.South, FlowChannel.Solid,
            ramp.SegmentKind, ramp.Id, PieceOrigin: new GridCoord3D(2, 0, 0), PieceHeading: Direction3D.South);
        var fall = new TransportCell(directCell, Direction3D.East, Direction3D.Down, FlowChannel.Solid, TransportSegmentKind.FreefallDrop);

        TransportRoute MakeRoute(string id, bool drop) => new(id, "ore", FlowChannel.Solid, 1, source,
            drop ? lowTarget : straightTarget, drop ? [emitter, fall, lower] : [emitter, sameLevel], 1);

        // A outra peça existe no mapa, mas a sua rota manual não determina o destino da emissora.
        layout.SetRoute(new TransportRoute("manual-transport:other", "ore", FlowChannel.Solid, 0, source,
            usesLowerReceiver ? straightTarget : lowTarget, usesLowerReceiver ? [sameLevel] : [lower], 0));
        layout.SetRoute(MakeRoute("shared-a", usesLowerReceiver));
        layout.SetRoute(MakeRoute("shared-b", usesLowerReceiver));

        var plan = BuildGuidePlanner.Create(layout, catalog);
        var hint = Assert.Single(plan.OrderHints);
        Assert.Equal(sourceCell, hint.ExitCell);
        Assert.Equal(emitter.PieceOrigin!.Value, hint.Source.Key.Origin);
        Assert.Equal(sameLevel.PieceOrigin!.Value, hint.SameLevelReceiver.Key.Origin);
        Assert.Equal(lower.PieceOrigin!.Value, hint.LowerReceiver.Key.Origin);
        Assert.Equal((usesLowerReceiver ? lower : sameLevel).PieceId, hint.FirstReceiver?.Key.PieceId);
        Assert.Equal((usesLowerReceiver ? sameLevel : lower).PieceId, hint.LaterReceiver?.Key.PieceId);
        Assert.Equal(3, plan.Steps.Sum(s => s.TransportPieces.Count));

        layout.SetRoute(MakeRoute("shared-c", !usesLowerReceiver));
        var conflicting = Assert.Single(BuildGuidePlanner.Create(layout, catalog).OrderHints);
        Assert.Null(conflicting.FirstReceiver);
        Assert.Null(conflicting.LaterReceiver);

        // Com a queda desativada, a rampa abaixo deixa de disputar essa saída.
        layout.Physics = BasePhysics(new FactoryRule(belt.Id, GridCoord3D.Zero, "*", false,
            FactoryRuleEffect.SetDropSightHeight, FactoryRuleCondition.Always, DropSightHeight: 0));
        Assert.Empty(BuildGuidePlanner.Create(layout, catalog).OrderHints);
    }

    [Fact]
    public void JsonProjectRepository_RoundTripsNewPortFieldsAndRuleEffect()
    {
        var catalog = new FactoryCatalog();
        var box = Container();
        var rampDown = Ramp(upward: false);
        catalog.RegisterTransportPiece(box);
        catalog.RegisterTransportPiece(rampDown);

        var rule = new FactoryRule("@container", GridCoord3D.Zero, "", false,
            FactoryRuleEffect.RequireStraightSidePickup, FactoryRuleCondition.Always);
        var layout = NewLayout(8, 6, 4, rule);

        var repo = new JsonProjectRepository();
        var reloaded = repo.Deserialize(repo.Serialize(
            new ProjectDocument("stage42", catalog, layout.Ruleset, layout.Space, layout, layout.Physics)));

        var reloadedBox = reloaded.Catalog.TransportPieces[box.Id];
        Assert.Equal(2, reloadedBox.Connections!.Outputs[0].MaxHorizontalSight);
        Assert.Equal(2, reloadedBox.Connections.InputPorts![0].MaxHorizontalSight);

        var reloadedRamp = reloaded.Catalog.TransportPieces[rampDown.Id];
        Assert.Equal(1, reloadedRamp.Connections!.InputPorts!.Single(p => p.Cell == new GridCoord3D(3, 2, 0) && p.Face == Direction3D.Up).DropReceiveBonus);
        Assert.Contains(reloaded.Physics.FactoryRules!, r => r.Effect == FactoryRuleEffect.RequireStraightSidePickup);
    }

    [Fact]
    public void MachineBufferReading_TracksWaitingUnitsOutsideSeparatelyFromVolumeCount()
    {
        var layout = NewLayout(3, 2, 1);
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore"));
        catalog.RegisterItem(new ItemDef("ingot", "Ingot"));

        var cell = new GridCoord3D(1, 0, 0);
        var stackPorts = new[] { new TransportPort(cell, Direction3D.West) };
        var stack = new TransportPieceDef("stack5", "Stack 5", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            cell, [cell], maxRatePerSecond: 4, routingCost: 1, bufferCapacity: 100, stackSize: 5,
            connections: new TransportConnections([], [new TransportPort(cell, Direction3D.East, 1)],
                InputPorts: stackPorts, BeltInputs: stackPorts),
            tags: ["@container"]);
        catalog.RegisterTransportPiece(stack);

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var sinkDef = new MachineDef("sink", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("in-w", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, isBeltInput: true)],
            buffers: [new MachineBuffer("in", 1)],
            inputPaths: [new MachinePortPath("in-w", BufferId: "in")]);
        catalog.RegisterMachine(srcDef);
        catalog.RegisterMachine(sinkDef);
        catalog.RegisterRecipe(new RecipeDef("r_src", 0.5, "src", null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_sink", 100, "sink",
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["ingot"] = 1 },
            inputPositions: [new RecipePosition("in", "ore")]));

        var src = new MachineInstance("src#1", srcDef, GridCoord3D.Zero, 0, "r_src");
        var sink = new MachineInstance("sink#1", sinkDef, new GridCoord3D(2, 0, 0), 0, "r_sink");
        layout.AddPlaceable(src);
        layout.AddPlaceable(sink);

        var route = new TransportRoute("r1", "ore", FlowChannel.Solid, 2.0,
            src.GetExternalPorts().Single(), sink.GetExternalPorts().Single(),
            [new TransportCell(cell, Direction3D.West, Direction3D.East, FlowChannel.Solid,
                TransportSegmentKind.BeltOrPipe, stack.Id, null, GridCoord3D.Zero, 1,
                Direction3D.East, 0, cell, Direction3D.West)],
            totalCost: 1);
        layout.SetRoute(route);

        var result = TransportTimeline.Run(layout, catalog, seconds: 15, maxEvents: 10_000);
        var reading = Assert.Single(result.Machines, m => m.MachineId == sink.InstanceId);
        Assert.False(result.Truncated);
        Assert.True(reading.WaitingOutside >= 2, $"Esperava >= 2 volumes em espera, obteve {reading.WaitingOutside}.");
        Assert.Equal(reading.WaitingOutside * 5L, reading.WaitingUnitsOutside);
    }
}
