using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class PersistenceAndCrudTests
{
    [Fact]
    public void SessionCrudAndNativeRepository_RoundTripsFullProjectAndOptimizes()
    {
        var session = new FactorySession();
        session.CreateNewProject("Projeto Teste 3D", is3D: true);

        session.UpsertItem(new ItemDef("Madeira", "Madeira", FlowChannel.Solid, unitValue: 2, tags: new[] { "@wood" }, isRawResource: true));
        session.UpsertItem(new ItemDef("Tabua", "Tábua", FlowChannel.Solid, unitValue: 8));

        session.UpsertMachine(new MachineDef(
            "Serra T1",
            new GridCoord3D(3, 1, 1),
            "Serra Pass-Through",
            speedMultiplier: 2.0,
            powerUsage: 6,
            ports: new[]
            {
                new PortDef("in", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, FlowChannel.Solid, required: true),
                new PortDef("out", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
            },
            tags: new[] { "@cutter" },
            isPassThrough: true));

        session.UpsertRecipe(new RecipeDef(
            "Cortar Tabua",
            durationSeconds: 2.0,
            machineReference: "@cutter",
            inputs: new Dictionary<string, double> { ["@wood"] = 1 },
            outputs: new Dictionary<string, double> { ["tabua"] = 2 }));

        // A receita consome uma matéria-prima externa, que precisa de uma fonte física.
        session.ConfigurePhysics(session.Physics with { AllowDirectCoupling = true });
        for (int index = 0; index < 2; index++)
        {
            session.UpsertFixedAnchor(new FixedAnchor($"source-{index}", "Fonte", FixedAnchorKind.InputSource,
                new GridCoord3D(0, 0, index * 4), GridCoord3D.One,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize));
        }

        // Otimiza o projeto criado do zero via CRUD
        var report = session.ComputeOptimizationSnapshot("tabua", 4.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);
        Assert.True(report.IsFullyValid, string.Join(" | ", report.UnpairedFlowNotes
            .Concat(report.Routing?.FailedNetIds ?? [])
            .Concat(report.Validation?.Errors.Select(issue => issue.Message) ?? [])));
        Assert.Equal(2, session.ActiveLayout!.Placeables.Count);

        // Salva em arquivo temporário via JsonProjectRepository e carrega em uma nova sessão
        string tempFile = Path.Combine(Path.GetTempPath(), $"fopt_test_{Guid.NewGuid():N}.fopt.json");
        try
        {
            session.SaveProjectToFile(tempFile);

            var loadedSession = new FactorySession();
            loadedSession.LoadProjectFromFile(tempFile);

            Assert.Equal("Projeto Teste 3D", loadedSession.ActiveProfileName);
            Assert.True(loadedSession.Catalog.Items["madeira"].IsRawResource);
            Assert.True(loadedSession.Catalog.Machines["serra t1"].IsPassThrough);
            Assert.Equal(2, loadedSession.Catalog.Machines["serra t1"].Ports.Count);
            Assert.Equal(2, loadedSession.ActiveLayout!.Placeables.Count);
            Assert.True(loadedSession.LatestValidation!.IsValid);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}