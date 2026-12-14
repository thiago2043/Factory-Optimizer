using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class Stage12GenericBuilderTests
{
    [Fact]
    public void GenericCostsOperatingExpensesAndZeroOutputSinkRecipe_RoundTripCleanly()
    {
        var session = new FactorySession();
        session.CreateNewProject("Jogo 100% Generico", is3D: true);

        session.UpsertItem(new ItemDef("Coal", "Carvão", FlowChannel.Solid, unitValue: 2));

        // Máquina com 0 portas, 0 energia, 0 dinheiro e múltiplos custos/gastos customizados
        var freeDecor = new MachineDef("Decor Block", GridCoord3D.One, ports: Array.Empty<PortDef>());
        Assert.Empty(freeDecor.Ports);
        Assert.Equal(0.0, freeDecor.PowerUsage);
        Assert.Equal(0.0, freeDecor.PurchasePrice);
        Assert.Empty(freeDecor.BuildCost);
        Assert.Empty(freeDecor.OperatingCosts);

        var generator = new MachineDef(
            "Steam Generator",
            new GridCoord3D(2, 2, 2),
            ports: new[]
            {
                new PortDef("coal-in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid)
            },
            buildCost: new Dictionary<string, double> { ["steel"] = 10, ["copper"] = 4 },
            operatingCosts: new Dictionary<string, double> { ["water"] = 5.0, ["pollution"] = 2.0 });

        // Receita sem saídas de item (gerador/incinerador que produz recurso operacional)
        var burnCoal = new RecipeDef(
            "burn-coal",
            durationSeconds: 1.0,
            machineReference: "steam generator",
            inputs: new Dictionary<string, double> { ["coal"] = 1 },
            outputs: null,
            operatingOutputs: new Dictionary<string, double> { ["power"] = 50.0 });

        Assert.True(burnCoal.IsSinkRecipe);
        Assert.Empty(burnCoal.Outputs);
        Assert.Equal(50.0, burnCoal.OperatingOutputs["power"]);

        var customTunnel = TransportPieceDef.CreateTunnelBridge(
            "underground_mk1", "Túnel Mk1", FlowChannel.Solid, jumpForwardSteps: 3, maxRatePerSecond: 30.0,
            buildCost: new Dictionary<string, double> { ["steel"] = 4 });

        session.UpsertMachine(freeDecor);
        session.UpsertMachine(generator);
        session.UpsertRecipe(burnCoal);
        session.UpsertTransportPiece(customTunnel);

        var repo = new JsonProjectRepository();
        string json = repo.Serialize(new ProjectDocument(session.ActiveProfileName, session.Catalog, session.Ruleset, session.BuildSpace, session.ActiveLayout));
        var loaded = repo.Deserialize(json);

        Assert.Empty(loaded.Catalog.Machines["decor block"].Ports);
        Assert.Equal(5.0, loaded.Catalog.Machines["steam generator"].OperatingCosts["water"]);
        Assert.Equal(10.0, loaded.Catalog.Machines["steam generator"].BuildCost["steel"]);
        Assert.True(loaded.Catalog.Recipes["burn-coal"].IsSinkRecipe);
        Assert.Equal(50.0, loaded.Catalog.Recipes["burn-coal"].OperatingOutputs["power"]);
        Assert.True(loaded.Catalog.TransportPieces.ContainsKey("underground_mk1"));
        Assert.Equal(30.0, loaded.Catalog.TransportPieces["underground_mk1"].MaxRatePerSecond);
    }

    [Fact]
    public void MultiplePortsOnSameFace_RouteAndValidateWithoutCollisionsOrFalseErrors()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 6)));
        var layout = new FactoryLayout(space, new Grid2DRuleset("MultiPort Face Test"));

        // Máquina com ENTRADA e SAÍDA na MESMA face Leste do mesmo voxel!
        var dualFaceMachine = new MachineDef("DualFace Processor", new GridCoord3D(2, 1, 2), ports: new[]
        {
            new PortDef("in-east",  new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out-east", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        });

        // Máquina vizinha acoplada diretamente com as portas espelhadas na MESMA face Oeste!
        var mirrorNeighbor = new MachineDef("Mirror Feeder", new GridCoord3D(2, 1, 2), ports: new[]
        {
            new PortDef("out-west", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Output, FlowChannel.Solid, required: true),
            new PortDef("in-west",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true)
        });

        layout.AddPlaceable(new MachineInstance("proc-1", dualFaceMachine, new GridCoord3D(2, 0, 2)));
        layout.AddPlaceable(new MachineInstance("feed-1", mirrorNeighbor,  new GridCoord3D(4, 0, 2)));

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.True(report.IsValid);
        Assert.Empty(report.Warnings); // Ambas as portas na mesma face foram conectadas sem sobrescrever!
    }

    [Fact]
    public void CustomTunnelTransportPiece_JumpsCleanlyOverSolidWallObstacle()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 5)));
        var layout = new FactoryLayout(space, new Grid2DRuleset("Tunnel Jump Test"));

        var srcDef = new MachineDef("Src", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        });
        var dstDef = new MachineDef("Dst", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid)
        });
        // Parede fechando 100% da largura Z=0..4 em X=4..5 -> impossível passar com esteira normal em 2D!
        var wallDef = new MachineDef("Full Wall", new GridCoord3D(2, 1, 5));

        var src  = new MachineInstance("src-1",  srcDef,  new GridCoord3D(1, 0, 2));
        var wall = new MachineInstance("wall-1", wallDef, new GridCoord3D(4, 0, 0));
        var dst  = new MachineInstance("dst-1",  dstDef,  new GridCoord3D(8, 0, 2));

        layout.AddPlaceable(src);
        layout.AddPlaceable(wall);
        layout.AddPlaceable(dst);

        var pieces = new[]
        {
            new TransportPieceDef("belt_1x1", "Belt 1x1", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
                new GridCoord3D(1, 0, 0), new[] { new GridCoord3D(1, 0, 0) }, 20.0, 1.0),
            TransportPieceDef.CreateTunnelBridge("tunnel_3", "Túnel 3", FlowChannel.Solid, jumpForwardSteps: 3, maxRatePerSecond: 20.0, routingCost: 3.0)
        };

        var net = new RouteNetRequest("jump-wall", "ore", FlowChannel.Solid, 10.0,
            src.GetExternalPorts()[0], dst.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions { TransportPieces = pieces });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        Assert.Contains(result.Routes[0].Cells, c => c.PieceId == "tunnel_3");

        layout.SetRoute(result.Routes[0]);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }
}