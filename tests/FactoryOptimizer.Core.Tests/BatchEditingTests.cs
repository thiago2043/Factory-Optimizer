using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Tests;

public sealed class BatchEditingTests
{
    [Fact]
    public void ExistingRouteUsesSavedMachineDropHeightImmediatelyAndAfterLoading()
    {
        var session = NewProject();
        session.UpsertItem(new ItemDef("ore"));
        session.UpsertMachine(Source(9));
        var receiver = new MachineDef("receiver", GridCoord3D.One,
            ports: [new PortDef("in", GridCoord3D.Zero, Direction3D.Up, PortDirection.Input)]);
        session.UpsertMachine(receiver);
        var output = new MachineInstance("sender-1", session.Catalog.Machines["sender"], new GridCoord3D(0, 3, 0));
        var input = new MachineInstance("receiver-1", receiver, new GridCoord3D(1, 0, 0));
        session.ActiveLayout!.AddPlaceable(output);
        session.ActiveLayout.AddPlaceable(input);
        var route = new TransportRoute("fall", "ore", FlowChannel.Solid, 1, output.GetExternalPorts().Single(),
            input.GetExternalPorts().Single(),
            [new TransportCell(new GridCoord3D(1, 2, 0), Direction3D.Down, Direction3D.Down, FlowChannel.Solid, TransportSegmentKind.FreefallDrop)],
            1);
        session.ActiveLayout.SetRoute(route);

        session.UpsertMachine(Source(1), "sender");
        Assert.Equal(1, session.ActiveLayout.Routes["fall"].SourcePort.Definition.MaxDropSightHeight);
        Assert.Contains(session.LatestValidation!.Errors, error => error.Code == "OUTPUT_DROP_SIGHT_EXCEEDED");
        session.ReplaceCatalogBatch([Source(9)]);
        Assert.Equal(9, session.ActiveLayout.Routes["fall"].SourcePort.Definition.MaxDropSightHeight);
        Assert.DoesNotContain(session.LatestValidation!.Errors, error => error.Code == "OUTPUT_DROP_SIGHT_EXCEEDED");
        Assert.True(session.Undo());
        Assert.Equal(1, session.ActiveLayout.Routes["fall"].SourcePort.Definition.MaxDropSightHeight);

        // Arquivos antigos podiam trazer a saída atual no catálogo e uma cópia antiga na rota.
        session.ActiveLayout.SetRoute(route);
        var repository = new JsonProjectRepository();
        var saved = new ProjectDocument("Mapa", session.Catalog, session.Ruleset, session.BuildSpace, session.ActiveLayout, session.Physics);
        var reopened = repository.Deserialize(repository.Serialize(saved));
        Assert.Equal(1, reopened.Layout!.Routes["fall"].SourcePort.Definition.MaxDropSightHeight);
        Assert.Equal(route.Cells, reopened.Layout.Routes["fall"].Cells);

        static MachineDef Source(int height) => new("sender", GridCoord3D.One,
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, maxDropSightHeight: height)]);
    }

    [Fact]
    public void BatchSightPreservesPortsAndCanBeUndoneAsOneEdit()
    {
        var session = NewProject();
        string[] ids = ["cutter", "press"];
        foreach (string id in ids) session.UpsertMachine(Machine(id, 1));
        static MachineDef Machine(string id, int height) => new(id, GridCoord3D.One, tags: ["@process"], ports:
            [
                new PortDef("in", GridCoord3D.Zero, Direction3D.Up, PortDirection.Input, isBeltInput: true),
                new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, maxDropSightHeight: height)
            ]);
        var installed = new MachineInstance("placed", session.Catalog.Machines["cutter"], GridCoord3D.Zero);
        session.ActiveLayout!.AddPlaceable(installed);

        session.ReplaceCatalogBatch(ids.Select(id => Machine(id, 2)).ToArray());
        Assert.All(session.Catalog.Machines.Values, machine =>
        {
            Assert.True(machine.Ports[0].IsBeltInput);
            Assert.Equal(2, machine.Ports[1].MaxDropSightHeight);
            Assert.Contains("@process", machine.Tags.Values);
        });
        Assert.Equal(2, ((MachineInstance)session.ActiveLayout.Placeables["placed"]).Definition.Ports[1].MaxDropSightHeight);
        Assert.Equal(1, session.History.UndoCount);
        Assert.True(session.Undo());
        Assert.All(session.Catalog.Machines.Values, machine => Assert.Equal(1, machine.Ports[1].MaxDropSightHeight));
        Assert.True(session.Redo());
        var repository = new JsonProjectRepository();
        var document = new ProjectDocument("Teste", session.Catalog, session.Ruleset, session.BuildSpace, session.ActiveLayout, session.Physics);
        var reopened = repository.Deserialize(repository.Serialize(document));
        Assert.All(reopened.Catalog.Machines.Values, machine => Assert.Equal(2, machine.Ports[1].MaxDropSightHeight));
    }

    [Fact]
    public void InvalidRuleSelectionAndLaterIndividualSaveKeepCurrentValues()
    {
        var session = NewProject();
        session.UpsertItem(new ItemDef("ore", tags: ["@raw"]));
        session.UpsertItem(new ItemDef("plate"));
        session.ReplaceCatalogBatch([new ItemDef("ore", tags: ["@raw", "@tier3"]), new ItemDef("plate", tags: ["@tier3"])]);
        Assert.Contains("@raw", session.Catalog.Items["ore"].Tags.Values);
        Assert.Contains("@tier3", session.Catalog.Items["plate"].Tags.Values);
        session.UpsertItem(new ItemDef("ore", unitValue: 20));
        Assert.False(session.Undo());
        Assert.Equal(20, session.Catalog.Items["ore"].UnitValue);
        Assert.Contains("@tier3", session.Catalog.Items["plate"].Tags.Values);

        FactoryRule[] rules =
        [
            new("@miner", GridCoord3D.Zero, "*", false, FactoryRuleEffect.SetDropSightHeight, FactoryRuleCondition.Always, DropSightHeight: 1),
            new("@container", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always)
        ];
        session.ConfigurePhysics(session.Physics with { FactoryRules = rules });
        Assert.Throws<ArgumentException>(() => session.ReplaceRulesBatch(new Dictionary<int, FactoryRule> { [2] = rules[0] }));
        Assert.Same(rules, session.Physics.FactoryRules);
        session.ReplaceRulesBatch(rules.Select((rule, index) => (rule, index))
            .ToDictionary(entry => entry.index, entry => entry.rule with { SubjectId = "@shared" }));
        Assert.All(session.Physics.FactoryRules!, rule => Assert.Equal("@shared", rule.SubjectId));
        Assert.Equal(FactoryRuleEffect.RequireBeltInput, session.Physics.FactoryRules![1].Effect);
        Assert.True(session.Undo());
        Assert.Same(rules, session.Physics.FactoryRules);
    }

    [Fact]
    public void MapMovementUsesFinalPositionsAndRejectsCollisionsForTheWholeGroup()
    {
        var session = NewProject();
        var def = new MachineDef("machine", GridCoord3D.One);
        session.UpsertMachine(def);
        var a = new MachineInstance("a", def, new GridCoord3D(1, 0, 0));
        var b = new MachineInstance("b", def, new GridCoord3D(2, 0, 0));
        session.ActiveLayout!.AddPlaceable(a);
        session.ActiveLayout.AddPlaceable(b);
        session.ActiveLayout.AddPlaceable(new MachineInstance("other", def, new GridCoord3D(4, 0, 0)));
        (MapBatchKind, int)[] both = [(MapBatchKind.Machine, 0), (MapBatchKind.Machine, 1)];

        session.MoveMapInBatch(both, new GridCoord3D(1, 0, 0));
        Assert.Equal(2, a.Origin.X);
        Assert.Equal(3, b.Origin.X);
        Assert.Throws<ArgumentException>(() => session.MoveMapInBatch(both, new GridCoord3D(1, 0, 0)));
        Assert.Equal(2, a.Origin.X);
        Assert.Equal(3, b.Origin.X);
        Assert.True(session.Undo());
        Assert.Equal(1, a.Origin.X);
        Assert.Equal(2, b.Origin.X);

        session.SelectMapElement("a", toggle: true);
        session.SelectMapElement("b", toggle: true);
        Assert.Equal(2, session.SelectedMapEntities.Count);
        Assert.True(session.TryMoveSelected(new GridCoord3D(1, 0, 0)));
        Assert.Equal(2, a.Origin.X);
        Assert.Equal(3, b.Origin.X);
        Assert.True(session.TryRotateSelected());
        Assert.Equal(1, a.RotationQuarterTurns);
        Assert.Equal(1, b.RotationQuarterTurns);
        Assert.True(session.TryRemoveSelected());
        Assert.Empty(session.SelectedMapEntities);
        Assert.Single(session.ActiveLayout.Placeables);
        Assert.True(session.Undo());
        Assert.Equal(3, session.ActiveLayout.Placeables.Count);
    }

    [Fact]
    public void TerrainMovementPreservesSizesAndCostsAndValidatesBeforeChangingSpace()
    {
        var session = NewProject();
        var region = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 8, 8));
        var block = new BoundingBox3D(new GridCoord3D(3, 0, 4), GridCoord3D.One);
        var platform = new PlatformFloor("deck", 2, 1, 1, 4, 3, buildCost: new Dictionary<string, double> { ["money"] = 7 });
        var space = new BuildSpace([region], [block], platforms: [platform]);
        session.ConfigureEnvironment(space, session.Ruleset);
        (MapBatchKind, int)[] selection = [(MapBatchKind.Region, 0), (MapBatchKind.BlockedRegion, 0), (MapBatchKind.Platform, 0)];
        Assert.Throws<ArgumentOutOfRangeException>(() => session.MoveMapInBatch(selection, new GridCoord3D(1, -2, 1)));
        Assert.Same(space, session.BuildSpace);

        var offset = new GridCoord3D(1, 0, 2);
        session.MoveMapInBatch(selection, offset);
        Assert.Equal(region.Translated(offset), Assert.Single(session.BuildSpace.AllowedRegions));
        Assert.Equal(block.Translated(offset), Assert.Single(session.BuildSpace.BlockedRegions));
        var moved = Assert.Single(session.BuildSpace.Platforms);
        Assert.Equal((2, 3, 4, 3), (moved.MinX, moved.MinZ, moved.SizeX, moved.SizeZ));
        Assert.Equal(7, moved.BuildCost["money"]);
        Assert.True(session.Undo());
        Assert.Same(space, session.BuildSpace);
    }

    private static FactorySession NewProject()
    {
        var session = new FactorySession();
        session.CreateNewProject();
        return session;
    }
}
