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

public sealed class Stage50T4ContainerMechanicsTests
{
    private static readonly GridCoord3D[] Box2x2x2 = TransportShape.Parse("2x2x2").ToArray();

    private static WorldPort PlaceMachinePort(
        FactoryLayout layout,
        string id,
        GridCoord3D origin,
        Direction3D face,
        PortDirection direction,
        string? bufferId = null,
        bool isBeltInput = true,
        double maxRate = double.PositiveInfinity)
    {
        var portDef = new PortDef(
            "p",
            GridCoord3D.Zero,
            face,
            direction,
            FlowChannel.Solid,
            maxRate,
            acceptsMultipleItems: true,
            isBeltInput: isBeltInput);
        var buffers = bufferId is null ? null : new[] { new MachineBuffer(bufferId, 100) };
        var paths = bufferId is null ? null : new[] { new MachinePortPath("p", BufferId: bufferId) };
        var machine = new MachineInstance(
            id,
            new MachineDef(id, GridCoord3D.One, ports: [portDef], buffers: buffers, inputPaths: paths),
            origin);
        layout.AddPlaceable(machine);
        return machine.GetExternalPorts().Single();
    }

    private static TransportCell[] BuildPieceCells(
        TransportPieceDef piece,
        GridCoord3D origin,
        Direction3D heading,
        int outputIndex,
        GridCoord3D entryCell,
        Direction3D entryDir,
        bool isSidePickup = false,
        string? filteredItemId = null)
    {
        var outPort = piece.Connections!.Outputs[outputIndex];
        var anchor = origin + TransportPieceDef.OrientOffset(outPort.Cell, heading);
        var outFace = TransportPieceDef.OrientFace(outPort.Face, heading);
        return piece.ProjectSweptCells(origin, heading)
            .OrderBy(c => c == anchor)
            .Select(c => new TransportCell(
                c,
                entryDir,
                outFace,
                piece.Channel,
                piece.SegmentKind,
                piece.Id,
                piece.CustomChannelId,
                origin,
                piece.ObjectCount,
                heading,
                outputIndex,
                entryCell,
                entryDir,
                IsSidePickup: isSidePickup,
                FilteredItemId: filteredItemId))
            .ToArray();
    }

    private static TransportPieceDef CreateBelt1x1(string id = "belt1") =>
        new(
            id,
            id,
            FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0),
            [new GridCoord3D(1, 0, 0)],
            maxRatePerSecond: 20,
            connections: new TransportConnections(
                [],
                [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East)],
                OutputDistribution.FirstCompatible,
                InputPorts:
                [
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.South),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Up),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down)
                ],
                BeltInputs:
                [
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.South),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Up),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down)
                ]));

    private static string ResolveT4Path()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "FactoryOptimizer.Godot", "t4.fopt.json");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Não foi possível localizar src/FactoryOptimizer.Godot/t4.fopt.json.");
    }

    [Fact]
    public void FixedLocalOutputPriority_AndIgnoreGlobalRule_StayImmuneToRotation()
    {
        var outputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.North),
            new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.North)
        };
        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
        };

        var normal = new TransportPieceDef(
            "normal_box", "Normal", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            outputs[0].Cell, Box2x2x2,
            connections: new TransportConnections([], outputs, OutputDistribution.FirstCompatible, InputPorts: inputs));

        var fixedFlag = new TransportPieceDef(
            "fixed_box", "Fixed", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            outputs[0].Cell, Box2x2x2,
            connections: new TransportConnections([], outputs, OutputDistribution.FirstCompatible, InputPorts: inputs,
                UseFixedLocalOutputPriority: true));

        var ruleExempt = new TransportPieceDef(
            "exempt_box", "Exempt", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            outputs[0].Cell, Box2x2x2,
            connections: new TransportConnections([], outputs, OutputDistribution.FirstCompatible, InputPorts: inputs),
            tags: ["@box"]);

        var rules = new[]
        {
            new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferLeftOutput, FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
            new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferRightOutput, FactoryRuleCondition.Always, [Direction3D.East, Direction3D.South]),
            new FactoryRule("@box", GridCoord3D.Zero, "", false, FactoryRuleEffect.IgnoreGlobalOutputPriority, FactoryRuleCondition.Always)
        };

        var layout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 10, 20))),
            new Voxel3DRuleset("3D", 10, supportsFreefall: true),
            new PhysicsConfig(FactoryRules: rules));

        Assert.Equal([0, 1, 3, 2], TransportTopology.OrderTransportOutputs(layout, normal, Direction3D.East));
        Assert.Equal([1, 0, 2, 3], TransportTopology.OrderTransportOutputs(layout, normal, Direction3D.West));

        foreach (var heading in new[] { Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West })
        {
            Assert.Equal([0, 1, 2, 3], TransportTopology.OrderTransportOutputs(layout, fixedFlag, heading));
            Assert.Equal([0, 1, 2, 3], TransportTopology.OrderTransportOutputs(layout, ruleExempt, heading));
        }
    }

    [Fact]
    public void RoundRobinByFace_SplitterAndTripleSplitter_RespectWithinFacePriorityAndCrossFaceBalance()
    {
        var inputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
        };
        var splitter = new TransportPieceDef(
            "split2", "Split2", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 0), Box2x2x2, maxRatePerSecond: 20, isSplitter: true,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.North), // 0: N front
                    new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.North), // 1: N back
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.South), // 2: S front
                    new TransportPort(new GridCoord3D(1, 1, 1), Direction3D.South)  // 3: S back
                ],
                OutputDistribution.RoundRobinByFace,
                InputPorts: inputs,
                UseFixedLocalOutputPriority: true));

        var triple = new TransportPieceDef(
            "split3", "Split3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 0), Box2x2x2, maxRatePerSecond: 20, isSplitter: true,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.South),
                    new TransportPort(new GridCoord3D(1, 1, 1), Direction3D.South),
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East),
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East)
                ],
                OutputDistribution.RoundRobinByFace,
                InputPorts: inputs,
                UseFixedLocalOutputPriority: true));

        Assert.Equal(2, RoundRobinFanoutGuide.DetectRequiredRoundRobinArity([splitter], "solid"));
        Assert.Equal(3, RoundRobinFanoutGuide.DetectRequiredRoundRobinArity([triple], "solid"));
        Assert.True(RoundRobinFanoutGuide.TrySelectArityAndDepth([triple], 3, 3, out int tripleArity, out int tripleDepth));
        Assert.Equal(3, tripleArity);
        Assert.Equal(1, tripleDepth);

        var layout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 6, 12))),
            new Voxel3DRuleset("3D", 6, supportsFreefall: true));
        var origin = new GridCoord3D(2, 0, 4);
        var src = PlaceMachinePort(layout, "src", new GridCoord3D(2, 0, 4), Direction3D.East, PortDirection.Output);
        var nFront = PlaceMachinePort(layout, "nf", new GridCoord3D(4, 1, 3), Direction3D.South, PortDirection.Input);
        var nBack = PlaceMachinePort(layout, "nb", new GridCoord3D(3, 1, 3), Direction3D.South, PortDirection.Input);
        var sFront = PlaceMachinePort(layout, "sf", new GridCoord3D(4, 1, 6), Direction3D.North, PortDirection.Input);
        var portLookup = TransportTopology.BuildPortLookup(layout);

        // Bloquear apenas a saída traseira Norte NÃO deve rejeitar o splitter se a frontal Norte estiver livre.
        var blockedBack = new HashSet<GridCoord3D> { new(3, 1, 3) };
        Assert.True(RoundRobinFanoutGuide.AllOutputsHaveReachableExit(
            layout, splitter, origin, Direction3D.East, c => !blockedBack.Contains(c), portLookup));
        var blockedBothNorth = new HashSet<GridCoord3D> { new(3, 1, 3), new(4, 1, 3) };
        Assert.False(RoundRobinFanoutGuide.AllOutputsHaveReachableExit(
            layout, splitter, origin, Direction3D.East, c => !blockedBothNorth.Contains(c), portLookup));

        var connected = new[] { (0, "nf"), (1, "nb"), (2, "sf") };
        var shares = TransportTopology.ComputeExpectedOutputShares(splitter.Connections!, connected);
        Assert.Equal(2, shares.Count);
        Assert.Equal(0.5, shares["nf"], 6);
        Assert.Equal(0.5, shares["sf"], 6);
        Assert.False(shares.ContainsKey("nb"));

        var tripleShares = TransportTopology.ComputeExpectedOutputShares(
            triple.Connections!,
            [(0, "nf"), (1, "nb"), (2, "sf"), (4, "el"), (5, "er")]);
        Assert.Equal(3, tripleShares.Count);
        Assert.Equal(1.0 / 3.0, tripleShares["nf"], 6);
        Assert.Equal(1.0 / 3.0, tripleShares["sf"], 6);
        Assert.Equal(1.0 / 3.0, tripleShares["el"], 6);

        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterTransportPiece(splitter);

        var entry = new GridCoord3D(3, 0, 4);
        layout.SetRoute(new TransportRoute("r-nf", "ore", FlowChannel.Solid, 1, src, nFront,
            BuildPieceCells(splitter, origin, Direction3D.East, 0, entry, Direction3D.East), 1));
        layout.SetRoute(new TransportRoute("r-nb", "ore", FlowChannel.Solid, 1, src, nBack,
            BuildPieceCells(splitter, origin, Direction3D.East, 1, entry, Direction3D.East), 1));
        layout.SetRoute(new TransportRoute("r-sf", "ore", FlowChannel.Solid, 1, src, sFront,
            BuildPieceCells(splitter, origin, Direction3D.East, 2, entry, Direction3D.East), 1));

        var prio = TransportTopology.ResolveOutputPriorities(layout, [splitter], catalog.TransportPieces, catalog);
        Assert.Contains(prio.Conflicts, c => c.NetId == "r-nb");

        var timeline = TransportTimeline.Run(layout, catalog, seconds: 10);
        var byId = timeline.Deliveries.ToDictionary(d => d.RouteId);
        Assert.Equal(0, byId["r-nb"].Units);
        Assert.True(byId["r-nf"].Units > 0);
        Assert.True(System.Math.Abs(byId["r-nf"].Units - byId["r-sf"].Units) <= 1);
    }

    [Fact]
    public void WeightedRoundRobin_AndVerticalUpDownTransfer_MatchesExactStartupAndCycle()
    {
        var downOutputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down, MaxDropSightHeight: 1),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down, MaxDropSightHeight: 1),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down, MaxDropSightHeight: 1),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down, MaxDropSightHeight: 1)
        };
        var upOutputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.Up, BypassBeltInputRequirement: true),
            new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.Up, BypassBeltInputRequirement: true),
            new TransportPort(new GridCoord3D(1, 1, 1), Direction3D.Up, BypassBeltInputRequirement: true),
            new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.Up, BypassBeltInputRequirement: true)
        };
        var westInputs = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
        };
        var downInputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down, MaxVerticalSight: 2),
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down, MaxVerticalSight: 2),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down),
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down)
        };

        int[] startup = [0, 1, 2, 3, 0, 1];
        int[] cycle = [0, 1, 0, 1, 2, 3];

        var dropper = new TransportPieceDef(
            "dropper", "Dropper", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            downOutputs[0].Cell, Box2x2x2, maxRatePerSecond: 20,
            connections: new TransportConnections([], downOutputs, OutputDistribution.RoundRobin,
                InputPorts: westInputs, UseFixedLocalOutputPriority: true,
                RoundRobinSequence: cycle, RoundRobinStartupSequence: startup),
            tags: ["@box"]);

        var sideElev = new TransportPieceDef(
            "side_elev", "SideElev", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            upOutputs[0].Cell, Box2x2x2, maxRatePerSecond: 20,
            connections: new TransportConnections([], upOutputs, OutputDistribution.RoundRobin,
                InputPorts: westInputs, UseFixedLocalOutputPriority: true,
                RoundRobinSequence: cycle, RoundRobinStartupSequence: startup),
            tags: ["@box"]);

        var elev = new TransportPieceDef(
            "elev", "Elev", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            upOutputs[0].Cell, Box2x2x2, maxRatePerSecond: 20,
            connections: new TransportConnections([], upOutputs, OutputDistribution.RoundRobin,
                InputPorts: downInputs, UseFixedLocalOutputPriority: true,
                RoundRobinSequence: cycle, RoundRobinStartupSequence: startup,
                DirectInputBlocksExtendedSight: true),
            tags: ["@box"]);

        var elevTop = new TransportPieceDef(
            "elev_top", "ElevTop", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), Box2x2x2, maxRatePerSecond: 20,
            connections: new TransportConnections([],
                [
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East),
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East)
                ],
                OutputDistribution.RoundRobin, InputPorts: downInputs, UseFixedLocalOutputPriority: true,
                DirectInputBlocksExtendedSight: true),
            tags: ["@box"]);

        // Proporções 2:2:1:1 e parcial 2:1.
        var all4 = TransportTopology.ComputeExpectedOutputShares(dropper.Connections!, [(0, "fl"), (1, "fr"), (2, "bl"), (3, "br")]);
        Assert.Equal(1.0 / 3.0, all4["fl"], 6);
        Assert.Equal(1.0 / 3.0, all4["fr"], 6);
        Assert.Equal(1.0 / 6.0, all4["bl"], 6);
        Assert.Equal(1.0 / 6.0, all4["br"], 6);
        var partial = TransportTopology.ComputeExpectedOutputShares(dropper.Connections!, [(0, "fl"), (2, "bl")]);
        Assert.Equal(2.0 / 3.0, partial["fl"], 6);
        Assert.Equal(1.0 / 3.0, partial["bl"], 6);

        // Executa o dropper em 6, 12 e 18 volumes emitidos pela rota principal.
        var dropLayout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 6, 10))),
            new Voxel3DRuleset("3D", 6, supportsFreefall: true),
            new PhysicsConfig(BeltSpeedCellsPerSecond: 100));
        var dOrigin = new GridCoord3D(2, 2, 2);
        var dSrc = PlaceMachinePort(dropLayout, "src", new GridCoord3D(2, 2, 2), Direction3D.East, PortDirection.Output);
        var dFl = PlaceMachinePort(dropLayout, "fl", new GridCoord3D(4, 1, 3), Direction3D.Up, PortDirection.Input);
        var dFr = PlaceMachinePort(dropLayout, "fr", new GridCoord3D(4, 1, 2), Direction3D.Up, PortDirection.Input);
        var dBl = PlaceMachinePort(dropLayout, "bl", new GridCoord3D(3, 1, 3), Direction3D.Up, PortDirection.Input);
        var dBr = PlaceMachinePort(dropLayout, "br", new GridCoord3D(3, 1, 2), Direction3D.Up, PortDirection.Input);
        var dCatalog = new FactoryCatalog();
        dCatalog.RegisterItem(new ItemDef("ore"));
        dCatalog.RegisterTransportPiece(dropper);
        var dEntry = new GridCoord3D(3, 2, 2);
        dropLayout.SetRoute(new TransportRoute("fl", "ore", FlowChannel.Solid, 6, dSrc, dFl,
            BuildPieceCells(dropper, dOrigin, Direction3D.East, 0, dEntry, Direction3D.East), 1));
        dropLayout.SetRoute(new TransportRoute("fr", "ore", FlowChannel.Solid, 1e-6, dSrc, dFr,
            BuildPieceCells(dropper, dOrigin, Direction3D.East, 1, dEntry, Direction3D.East), 1));
        dropLayout.SetRoute(new TransportRoute("bl", "ore", FlowChannel.Solid, 1e-6, dSrc, dBl,
            BuildPieceCells(dropper, dOrigin, Direction3D.East, 2, dEntry, Direction3D.East), 1));
        dropLayout.SetRoute(new TransportRoute("br", "ore", FlowChannel.Solid, 1e-6, dSrc, dBr,
            BuildPieceCells(dropper, dOrigin, Direction3D.East, 3, dEntry, Direction3D.East), 1));

        foreach (var (secs, frontExpected, backExpected) in new[] { (1.15, 2L, 1L), (1.80, 4L, 1L), (2.15, 4L, 2L), (3.15, 6L, 3L) })
        {
            var sim = TransportTimeline.Run(dropLayout, dCatalog, seconds: secs).Deliveries.ToDictionary(d => d.RouteId);
            string diag = $"t={secs}: fl={sim["fl"].Units}, fr={sim["fr"].Units}, bl={sim["bl"].Units}, br={sim["br"].Units}";
            Assert.True(sim["fl"].Units == frontExpected, $"{diag} (expected fl={frontExpected})");
            Assert.True(sim["fr"].Units == frontExpected, $"{diag} (expected fr={frontExpected})");
            Assert.True(sim["bl"].Units == backExpected, $"{diag} (expected bl={backExpected})");
            Assert.True(sim["br"].Units == backExpected, $"{diag} (expected br={backExpected})");
        }

        // Pilha vertical side_elev -> elev -> elev_top sob RequireBeltInput em @box.
        var rules = new[]
        {
            new FactoryRule("@box", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always),
            new FactoryRule("@box", GridCoord3D.Zero, "", false, FactoryRuleEffect.IgnoreGlobalOutputPriority, FactoryRuleCondition.Always)
        };
        var vLayout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 10, 10))),
            new Voxel3DRuleset("3D", 10, supportsFreefall: true),
            new PhysicsConfig(FactoryRules: rules));
        var vOrigin = new GridCoord3D(2, 0, 2);
        var vSrc = PlaceMachinePort(vLayout, "vsrc", new GridCoord3D(2, 0, 2), Direction3D.East, PortDirection.Output);
        var vDst = PlaceMachinePort(vLayout, "vdst", new GridCoord3D(5, 5, 3), Direction3D.West, PortDirection.Input, isBeltInput: true);
        var vCatalog = new FactoryCatalog();
        vCatalog.RegisterItem(new ItemDef("ore"));
        vCatalog.RegisterTransportPiece(sideElev);
        vCatalog.RegisterTransportPiece(elev);
        vCatalog.RegisterTransportPiece(elevTop);

        var chainCells = BuildPieceCells(sideElev, vOrigin, Direction3D.East, 0, new GridCoord3D(3, 0, 2), Direction3D.East)
            .Concat(BuildPieceCells(elev, new GridCoord3D(2, 2, 2), Direction3D.East, 0, new GridCoord3D(4, 2, 3), Direction3D.Up))
            .Concat(BuildPieceCells(elevTop, new GridCoord3D(2, 4, 2), Direction3D.East, 0, new GridCoord3D(4, 4, 3), Direction3D.Up))
            .ToArray();
        vLayout.SetRoute(new TransportRoute("up-chain", "ore", FlowChannel.Solid, 1, vSrc, vDst, chainCells, 3));

        var val = LayoutValidationPipeline.CreateDefault().Validate(vLayout, vCatalog.TransportPieces.Values, vCatalog);
        Assert.DoesNotContain(val.Errors, e => e.Code is "BELT_INPUT_REQUIRED" or "OFFSET_EXIT_DISCONNECTED");
    }

    [Fact]
    public void BottomDownPickup_InterferenceBlocksFL_AndConditionalExtendedSight()
    {
        var downInputs = new[]
        {
            new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down, MaxVerticalSight: 2), // 0 = FL
            new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down, MaxVerticalSight: 2), // 1 = FR
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down),                      // 2 = BL
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down)                       // 3 = BR
        };
        var elevTop = new TransportPieceDef(
            "elev_top", "ElevTop", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), Box2x2x2, maxRatePerSecond: 10, bufferCapacity: 100,
            connections: new TransportConnections(
                [],
                [new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East)],
                OutputDistribution.FirstCompatible,
                InputPorts: downInputs,
                UseFixedLocalOutputPriority: true,
                InputInterferenceRules: [new InputInterferenceRule(0, Direction3D.Down, 3)],
                DirectInputBlocksExtendedSight: true));
        var belt = CreateBelt1x1();

        var layout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 10, 12))),
            new Voxel3DRuleset("3D", 10, supportsFreefall: true));
        var origin = new GridCoord3D(2, 2, 2);
        var heading = Direction3D.East;

        IEnumerable<TransportCell> MakeAt(Dictionary<GridCoord3D, TransportCell[]> map, GridCoord3D c) =>
            map.TryGetValue(c, out var arr) ? arr : [];

        static TransportCell Seg(string id, GridCoord3D pOrig, GridCoord3D cell, Direction3D outDir) =>
            new(cell, outDir, outDir, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, id, PieceOrigin: pOrig, PieceHeading: outDir);

        // 3 fontes individuais -> FL (0) bloqueada.
        var threeSingles = new Dictionary<GridCoord3D, TransportCell[]>
        {
            [new GridCoord3D(4, 1, 3)] = [Seg("b1", new(3, 1, 3), new(4, 1, 3), Direction3D.East)],
            [new GridCoord3D(4, 1, 2)] = [Seg("b2", new(3, 1, 2), new(4, 1, 2), Direction3D.East)],
            [new GridCoord3D(3, 1, 3)] = [Seg("b3", new(2, 1, 3), new(3, 1, 3), Direction3D.East)]
        };
        Assert.True(TransportInputRules.IsInputBlockedByInterference(layout, elevTop, origin, heading, 0, c => MakeAt(threeSingles, c)));

        // 4 fontes individuais -> FL (0) bloqueada.
        threeSingles[new GridCoord3D(3, 1, 2)] = [Seg("b4", new(2, 1, 2), new(3, 1, 2), Direction3D.East)];
        Assert.True(TransportInputRules.IsInputBlockedByInterference(layout, elevTop, origin, heading, 0, c => MakeAt(threeSingles, c)));

        // 2 fontes individuais + 1 fonte cobrindo 2 entradas -> FL (0) permitida.
        var twoPlusDouble = new Dictionary<GridCoord3D, TransportCell[]>
        {
            [new GridCoord3D(4, 1, 3)] = [Seg("b1", new(3, 1, 3), new(4, 1, 3), Direction3D.East)],
            [new GridCoord3D(4, 1, 2)] = [Seg("b2", new(3, 1, 2), new(4, 1, 2), Direction3D.East)],
            [new GridCoord3D(3, 1, 3)] = [Seg("b3", new(2, 1, 2), new(3, 1, 3), Direction3D.South)],
            [new GridCoord3D(3, 1, 2)] = [Seg("b3", new(2, 1, 2), new(3, 1, 2), Direction3D.South)]
        };
        Assert.False(TransportInputRules.IsInputBlockedByInterference(layout, elevTop, origin, heading, 0, c => MakeAt(twoPlusDouble, c)));

        // <= 2 entradas ocupadas -> FL (0) permitida.
        var onlyTwo = new Dictionary<GridCoord3D, TransportCell[]>
        {
            [new GridCoord3D(4, 1, 3)] = [Seg("b1", new(3, 1, 3), new(4, 1, 3), Direction3D.East)],
            [new GridCoord3D(3, 1, 2)] = [Seg("b2", new(2, 1, 2), new(3, 1, 2), Direction3D.East)]
        };
        Assert.False(TransportInputRules.IsInputBlockedByInterference(layout, elevTop, origin, heading, 0, c => MakeAt(onlyTwo, c)));

        // Alcance dist=2: sem contato direto, com esteira lateral em (5,1,3) apontando Oeste para baixo de FL (4,1,3).
        var sideFeedMap = new Dictionary<GridCoord3D, TransportCell[]>
        {
            [new GridCoord3D(5, 1, 3)] = [Seg("side", new(6, 1, 3), new(5, 1, 3), Direction3D.West)]
        };
        var flSupplies = TransportInputRules.EnumerateDownwardSupplyCells(layout, elevTop, origin, heading, downInputs[0], 0, c => MakeAt(sideFeedMap, c)).ToArray();
        Assert.Contains(flSupplies, s => s.SupplyCell == new GridCoord3D(4, 0, 3) && s.Distance == 2 && !s.FromSideFeed);
        Assert.Contains(flSupplies, s => s.SupplyCell == new GridCoord3D(5, 1, 3) && s.Distance == 2 && s.FromSideFeed);
        var blSupplies = TransportInputRules.EnumerateDownwardSupplyCells(layout, elevTop, origin, heading, downInputs[2], 2, c => MakeAt(sideFeedMap, c)).ToArray();
        Assert.DoesNotContain(blSupplies, s => s.Distance == 2);

        // Qualquer contato direto bloqueia dist=2 em todas as entradas.
        sideFeedMap[new GridCoord3D(3, 1, 2)] = [Seg("direct", new(2, 1, 2), new(3, 1, 2), Direction3D.East)];
        var flOverridden = TransportInputRules.EnumerateDownwardSupplyCells(layout, elevTop, origin, heading, downInputs[0], 0, c => MakeAt(sideFeedMap, c)).ToArray();
        Assert.DoesNotContain(flOverridden, s => s.Distance == 2);

        // SidePickupPlanner aceita coleta pela face Down diretamente sobre uma esteira.
        var spLayout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 10, 12))),
            new Voxel3DRuleset("3D", 10, supportsFreefall: true));
        var spSrc = PlaceMachinePort(spLayout, "src", new GridCoord3D(3, 1, 3), Direction3D.East, PortDirection.Output);
        var spSink = PlaceMachinePort(spLayout, "sink", new GridCoord3D(5, 1, 3), Direction3D.West, PortDirection.Input);
        var spTarget = PlaceMachinePort(spLayout, "dst", new GridCoord3D(5, 3, 3), Direction3D.West, PortDirection.Input, bufferId: "b1");
        spLayout.SetRoute(new TransportRoute("main", "ore", FlowChannel.Solid, 1, spSrc, spSink,
            [new TransportCell(new GridCoord3D(4, 1, 3), Direction3D.East, Direction3D.East, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, belt.Id, PieceOrigin: new(3, 1, 3), PieceHeading: Direction3D.East, OutputIndex: 0)], 1));
        var downPickup = new TransportRoute("down-pick", "ore", FlowChannel.Solid, 1, spSrc, spTarget,
            BuildPieceCells(elevTop, origin, Direction3D.East, 0, new GridCoord3D(4, 2, 3), Direction3D.Up, isSidePickup: true), 1);
        spLayout.SetRoute(downPickup);
        Assert.True(SidePickupPlanner.IsConnected(spLayout, downPickup, new Dictionary<string, TransportPieceDef> { [belt.Id] = belt, [elevTop.Id] = elevTop }, out _));

        // LayoutValidation emite EXTENDED_SIGHT_OVERRIDDEN quando há contato direto em BL e coleta dist=2 em FL.
        var directSrc = PlaceMachinePort(spLayout, "dsrc", new GridCoord3D(2, 1, 2), Direction3D.East, PortDirection.Output);
        spLayout.SetRoute(new TransportRoute("direct-under", "ore", FlowChannel.Solid, 1, directSrc, spSink,
            [new TransportCell(new GridCoord3D(3, 1, 2), Direction3D.East, Direction3D.East, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, belt.Id, PieceOrigin: new(2, 1, 2), PieceHeading: Direction3D.East, OutputIndex: 0)], 1));
        var overrideCheck = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 10, 12))),
            new Voxel3DRuleset("3D", 10, supportsFreefall: true));
        var oSrc = PlaceMachinePort(overrideCheck, "osrc", new GridCoord3D(2, 1, 2), Direction3D.East, PortDirection.Output);
        var oDst = PlaceMachinePort(overrideCheck, "odst", new GridCoord3D(5, 3, 3), Direction3D.West, PortDirection.Input);
        overrideCheck.SetRoute(new TransportRoute("under-br", "ore", FlowChannel.Solid, 1, oSrc, oDst,
            [new TransportCell(new GridCoord3D(3, 1, 2), Direction3D.East, Direction3D.East, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, belt.Id, PieceOrigin: new(2, 1, 2), PieceHeading: Direction3D.East, OutputIndex: 0)], 1));
        overrideCheck.SetRoute(new TransportRoute("far-fl", "ore", FlowChannel.Solid, 1, oSrc, oDst,
            BuildPieceCells(elevTop, origin, Direction3D.East, 0, new GridCoord3D(4, 2, 3), Direction3D.Up), 1));
        var valOver = LayoutValidationPipeline.CreateDefault().Validate(overrideCheck, [belt, elevTop]);
        Assert.Contains(valOver.Errors, e => e.Code == "EXTENDED_SIGHT_OVERRIDDEN");
    }

    [Fact]
    public void FilterContainer_AutoAndManualFilter_SelectiveMixedPickup_RetainsOneUnit_AndPersists()
    {
        var filterPiece = new TransportPieceDef(
            "flt", "Filter", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), Box2x2x2, maxRatePerSecond: 20, isFilter: true,
            bufferCapacity: 100, filterRetentionUnits: 1,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East),
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East)
                ],
                OutputDistribution.RoundRobin,
                InputPorts:
                [
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
                    new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
                ],
                UseFixedLocalOutputPriority: true));
        var belt = CreateBelt1x1();

        // 1) Inline solto: 5 unidades enviadas -> 4 entregues (1 retida).
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("item_a"));
        catalog.RegisterItem(new ItemDef("item_b"));
        catalog.RegisterItem(new ItemDef("pack_a", package: new PackageContents("item_a", 5)));
        catalog.RegisterTransportPiece(filterPiece);
        catalog.RegisterTransportPiece(belt);

        var looseLayout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 6, 10))),
            new Voxel3DRuleset("3D", 6, supportsFreefall: true),
            new PhysicsConfig(BeltSpeedCellsPerSecond: 100));
        var lSrc = PlaceMachinePort(looseLayout, "src", new GridCoord3D(1, 0, 2), Direction3D.East, PortDirection.Output);
        var lDst = PlaceMachinePort(looseLayout, "dst", new GridCoord3D(4, 1, 3), Direction3D.West, PortDirection.Input);
        looseLayout.SetRoute(new TransportRoute("inline-loose", "item_a", FlowChannel.Solid, 1, lSrc, lDst,
            BuildPieceCells(filterPiece, new GridCoord3D(1, 0, 2), Direction3D.East, 0, new GridCoord3D(2, 0, 2), Direction3D.East), 1));
        Assert.Equal(4, TransportTimeline.Run(looseLayout, catalog, seconds: 5.2).Deliveries.Single().Units);

        // 2) Inline empilhado (5 por pilha): 2 pilhas (10 un.) -> 9 entregues (1 retida).
        var packLayout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 6, 10))),
            new Voxel3DRuleset("3D", 6, supportsFreefall: true),
            new PhysicsConfig(BeltSpeedCellsPerSecond: 100));
        var pSrc = PlaceMachinePort(packLayout, "src", new GridCoord3D(1, 0, 2), Direction3D.East, PortDirection.Output);
        var pDst = PlaceMachinePort(packLayout, "dst", new GridCoord3D(4, 1, 3), Direction3D.West, PortDirection.Input);
        packLayout.SetRoute(new TransportRoute("inline-pack", "pack_a", FlowChannel.Solid, 1, pSrc, pDst,
            BuildPieceCells(filterPiece, new GridCoord3D(1, 0, 2), Direction3D.East, 0, new GridCoord3D(2, 0, 2), Direction3D.East), 1,
            package: new PackageContents("item_a", 5)));
        Assert.Equal(9, TransportTimeline.Run(packLayout, catalog, seconds: 2.2).Deliveries.Single().Units);

        // 3) Linha mista + filtro manual: item_b segue intacto na esteira; item_a retém 1 e divide resto em RoundRobin.
        var mixLayout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 8, 12))),
            new Voxel3DRuleset("3D", 8, supportsFreefall: true),
            new PhysicsConfig(AllowMixedItemsOnLine: true, BeltSpeedCellsPerSecond: 100));
        var mSrc = PlaceMachinePort(mixLayout, "msrc", new GridCoord3D(1, 0, 2), Direction3D.East, PortDirection.Output);
        var mEnd = PlaceMachinePort(mixLayout, "mend", new GridCoord3D(4, 0, 2), Direction3D.West, PortDirection.Input);
        var mOut0 = PlaceMachinePort(mixLayout, "mo0", new GridCoord3D(1, 1, 5), Direction3D.North, PortDirection.Input, bufferId: "b0");
        var mOut1 = PlaceMachinePort(mixLayout, "mo1", new GridCoord3D(2, 1, 5), Direction3D.North, PortDirection.Input, bufferId: "b1");
        mixLayout.SetRoute(new TransportRoute("main-a", "item_a", FlowChannel.Solid, 1, mSrc, mEnd,
            [new TransportCell(new GridCoord3D(2, 0, 2), Direction3D.East, Direction3D.East, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, belt.Id, PieceOrigin: new(1, 0, 2), PieceHeading: Direction3D.East, OutputIndex: 0)], 1));
        mixLayout.SetRoute(new TransportRoute("main-b", "item_b", FlowChannel.Solid, 1, mSrc, mEnd,
            [new TransportCell(new GridCoord3D(2, 0, 2), Direction3D.East, Direction3D.East, FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, belt.Id, PieceOrigin: new(1, 0, 2), PieceHeading: Direction3D.East, OutputIndex: 0)], 1));
        // Filter em heading South: entrada West -> North (Z=3, encosta em (2,0,2)), saídas East -> South (Z=4 -> mOut0=(1,1,5), mOut1=(2,1,5)).
        mixLayout.SetRoute(new TransportRoute("pick-0", "item_a", FlowChannel.Solid, 1, mSrc, mOut0,
            BuildPieceCells(filterPiece, new GridCoord3D(2, 0, 2), Direction3D.South, 0, new GridCoord3D(2, 0, 3), Direction3D.South, isSidePickup: true, filteredItemId: "item_a"), 1));
        mixLayout.SetRoute(new TransportRoute("pick-1", "item_a", FlowChannel.Solid, 1, mSrc, mOut1,
            BuildPieceCells(filterPiece, new GridCoord3D(2, 0, 2), Direction3D.South, 1, new GridCoord3D(2, 0, 3), Direction3D.South, isSidePickup: true, filteredItemId: "item_a"), 1));

        var mixSim = TransportTimeline.Run(mixLayout, catalog, seconds: 5.5).Deliveries.ToDictionary(d => d.RouteId);
        Assert.Equal(5, mixSim["main-b"].Units);
        Assert.Equal(0, mixSim["main-a"].Units);
        Assert.Equal(4, mixSim["pick-0"].Units + mixSim["pick-1"].Units);
        Assert.Equal(2, mixSim["pick-0"].Units);
        Assert.Equal(2, mixSim["pick-1"].Units);

        // 4) Persistência v7 + API da sessão (Undo/Redo + CascadeRenameItem).
        var repo = new JsonProjectRepository();
        string json = repo.Serialize(new ProjectDocument("Filtro", catalog, mixLayout.Ruleset, mixLayout.Space, mixLayout, mixLayout.Physics));
        Assert.Contains("\"schemaVersion\": 7", json);
        var loaded = repo.Deserialize(json);
        Assert.Equal(1, loaded.Catalog.TransportPieces["flt"].FilterRetentionUnits);
        Assert.Equal("item_a", loaded.Layout!.Routes["pick-0"].Cells[0].FilteredItemId);

        string tempFile = Path.Combine(Path.GetTempPath(), $"fopt-s50-{Guid.NewGuid():N}.fopt.json");
        try
        {
            repo.SaveToFile(tempFile, loaded);
            var session = new FactorySession();
            session.LoadProjectFromFile(tempFile);
            Assert.True(session.TrySetTransportFilteredItem(new GridCoord3D(2, 0, 3), "item_b"));
            Assert.Equal("item_b", session.GetTransportFilteredItemAt(new GridCoord3D(2, 0, 3), out bool isF));
            Assert.True(isF);
            Assert.True(session.Undo());
            Assert.Equal("item_a", session.GetTransportFilteredItemAt(new GridCoord3D(2, 0, 3), out _));
            Assert.True(session.Redo());
            Assert.Equal("item_b", session.GetTransportFilteredItemAt(new GridCoord3D(2, 0, 3), out _));
            session.UpsertItem(new ItemDef("item_b_renamed", "Item B Renamed"), previousId: "item_b");
            Assert.Equal("item_b_renamed", session.GetTransportFilteredItemAt(new GridCoord3D(2, 0, 3), out _));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void T4ProjectFile_LoadsValidatesAndRoundTripsAllNewContainerRules()
    {
        var repo = new JsonProjectRepository();
        var doc = repo.LoadFromFile(ResolveT4Path());

        Assert.Equal(104, doc.Catalog.Items.Count);
        Assert.Equal(66, doc.Catalog.Machines.Count);
        Assert.Equal(126, doc.Catalog.Recipes.Count);
        Assert.Equal(15, doc.Catalog.TransportPieces.Count);
        Assert.Equal(68, doc.Layout!.Placeables.Count);
        Assert.Equal(88, doc.Layout.Routes.Count);
        Assert.Equal(8, doc.Physics.FactoryRules!.Count);
        Assert.Contains(doc.Physics.FactoryRules, r =>
            r.SubjectId == "@container" && r.Effect == FactoryRuleEffect.IgnoreGlobalOutputPriority && r.Condition == FactoryRuleCondition.Always);

        var containers = doc.Catalog.TransportPieces.Values.Where(p => p.Tags.Values.Contains("@container")).ToArray();
        Assert.Equal(10, containers.Length);
        Assert.All(containers, c => Assert.True(c.Connections!.UseFixedLocalOutputPriority));

        Assert.Equal(OutputDistribution.RoundRobinByFace, doc.Catalog.TransportPieces["splitter container"].Connections!.Distribution);
        Assert.Equal(OutputDistribution.RoundRobinByFace, doc.Catalog.TransportPieces["triple splitter container"].Connections!.Distribution);

        foreach (string id in new[] { "dropper container", "side elevator container", "elevator container" })
        {
            var conn = doc.Catalog.TransportPieces[id].Connections!;
            Assert.Equal([0, 1, 2, 3, 0, 1], conn.RoundRobinStartupSequence);
            Assert.Equal([0, 1, 0, 1, 2, 3], conn.RoundRobinSequence);
            if (id != "dropper container")
                Assert.All(conn.Outputs, o => Assert.True(o.BypassBeltInputRequirement));
        }

        foreach (string id in new[] { "elevator container", "elevator top container" })
        {
            var conn = doc.Catalog.TransportPieces[id].Connections!;
            Assert.Equal(2, conn.InputPorts![0].MaxVerticalSight);
            Assert.Equal(2, conn.InputPorts[1].MaxVerticalSight);
            Assert.True(conn.DirectInputBlocksExtendedSight);
            var rule = Assert.Single(conn.InputInterferenceRules!);
            Assert.Equal(0, rule.BlockedInputIndex);
            Assert.Equal(Direction3D.Down, rule.InputFace);
            Assert.Equal(3, rule.MinDistinctSingleEntrySources);
        }

        Assert.Equal(1, doc.Catalog.TransportPieces["filter container"].FilterRetentionUnits);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(doc.Layout, doc.Catalog.TransportPieces.Values, doc.Catalog);
        Assert.True(validation.IsValid, string.Join(" | ", validation.Errors.Select(e => $"{e.Code}: {e.Message}")));

        string serialized = repo.Serialize(doc);
        Assert.Contains("\"schemaVersion\": 7", serialized);
        var roundTripped = repo.Deserialize(serialized);
        Assert.Equal(1, roundTripped.Catalog.TransportPieces["filter container"].FilterRetentionUnits);
        Assert.Equal([0, 1, 0, 1, 2, 3], roundTripped.Catalog.TransportPieces["dropper container"].Connections!.RoundRobinSequence);
        Assert.Equal(OutputDistribution.RoundRobinByFace, roundTripped.Catalog.TransportPieces["triple splitter container"].Connections!.Distribution);
    }
}
