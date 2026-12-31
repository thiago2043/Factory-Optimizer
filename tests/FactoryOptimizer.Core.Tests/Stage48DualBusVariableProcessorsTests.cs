using System.Diagnostics;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;
using Xunit.Abstractions;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Testes genéricos do barramento duplo 3D (plot única e <c>central_l</c> em L) com processadores
/// rápidos de dimensões e alturas variáveis (ex.: 2x2 e 2x6 além de 2x3 e 3x4).
/// </summary>
public sealed class Stage48DualBusVariableProcessorsTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public void CentralL_VariableFastProcessors_TitaniumGlassAndRenamedCustomChain(bool renameItems)
    {
        string raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json"));
        string focus = "titanium glass";
        if (renameItems)
        {
            raw = raw
                .Replace("\"sand\"", "\"recurso_a\"", StringComparison.Ordinal)
                .Replace("\"glass panes\"", "\"lamina_a\"", StringComparison.Ordinal)
                .Replace("\"glass\"", "\"intermed_a\"", StringComparison.Ordinal)
                .Replace("\"titanium ore\"", "\"recurso_b\"", StringComparison.Ordinal)
                .Replace("\"titanium ingot\"", "\"intermed_b\"", StringComparison.Ordinal)
                .Replace("\"titanium wire\"", "\"fio_b\"", StringComparison.Ordinal)
                .Replace("\"titanium glass\"", "\"produto_final_z\"", StringComparison.Ordinal);
            focus = "produto_final_z";
        }

        var project = new JsonProjectRepository().Deserialize(raw);
        var catalog = project.Catalog;
        var routing = RoutingOptions.FromPhysics(project.Physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray()
        };

        var sw = Stopwatch.StartNew();
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(
            catalog, new PlotProfitRequest(focusItemId: focus),
            project.BuildSpace, project.Ruleset, new PlacementOptions { UseRepeatableModules = true },
            routing, project.Physics);
        sw.Stop();

        output.WriteLine($"CentralL rename={renameItems}: {sw.ElapsedMilliseconds}ms, profit=${report.ActualNetProfitPerMinute:N0}/min, machines={report.Layout?.Placeables.Count}, msg={report.Message}");
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);
        Assert.NotNull(report.Layout);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(report.Layout!, catalog.TransportPieces.Values, catalog);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));
        Assert.Empty(validation.Errors);

        Assert.Equal(219, report.Layout!.Placeables.Count);
        var byDef = report.Layout.Placeables.Values.OfType<MachineInstance>()
            .GroupBy(m => m.Definition.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(90, byDef["sand mine advanced"]);
        Assert.Equal(90, byDef["titanium mine advanced"]);
        Assert.Equal(35, byDef["dual assembler advanced"]);
        Assert.True(report.ActualNetProfitPerMinute >= 86_000_000_000.0, $"Lucro abaixo do esperado: {report.ActualNetProfitPerMinute:N0}");

        var sellPorts = report.Layout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts()).Select(p => p.Key).ToHashSet();
        var sales = report.Layout.Routes.Values.Where(r => sellPorts.Contains(r.TargetPort.Key)).Select(r => r.NetId).ToHashSet();
        var (before, after) = TransportTimeline.MeasureProduction(report.Layout, catalog, 5.0);
        Assert.False(before.Truncated || after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        double ratePerMin = after.Deliveries.Where(d => sales.Contains(d.RouteId)).Sum(d => d.Units) / (after.Seconds / 60.0);
        output.WriteLine($"CentralL rename={renameItems} flow: waiting={before.Machines.Sum(m => m.WaitingUnitsOutside)}->{after.Machines.Sum(m => m.WaitingUnitsOutside)}, sell={ratePerMin:F2}/min");
        Assert.True(ratePerMin >= 1070.0, $"Taxa entregue abaixo de 1070/min: {ratePerMin:F2}/min");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void SinglePlot_VariableFastProcessors_TitaniumGlass()
    {
        var project = new JsonProjectRepository().Deserialize(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json")));
        var catalog = project.Catalog;
        var singleRegion = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30));
        var space = new BuildSpace([singleRegion], [], project.BuildSpace.FixedAnchors);
        var routing = RoutingOptions.FromPhysics(project.Physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray()
        };

        var sw = Stopwatch.StartNew();
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(
            catalog, new PlotProfitRequest(focusItemId: "titanium glass"),
            space, project.Ruleset, new PlacementOptions { UseRepeatableModules = true },
            routing, project.Physics);
        sw.Stop();

        output.WriteLine($"SinglePlot titanium glass: {sw.ElapsedMilliseconds}ms, profit=${report.ActualNetProfitPerMinute:N0}/min, machines={report.Layout?.Placeables.Count}, msg={report.Message}");
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);
        Assert.NotNull(report.Layout);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(report.Layout!, catalog.TransportPieces.Values, catalog);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));
        Assert.Empty(validation.Errors);

        Assert.Equal(69, report.Layout!.Placeables.Count);
        var byDef = report.Layout.Placeables.Values.OfType<MachineInstance>()
            .GroupBy(m => m.Definition.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(27, byDef["sand mine advanced"]);
        Assert.Equal(27, byDef["titanium mine advanced"]);
        Assert.Equal(11, byDef["dual assembler advanced"]);
        Assert.True(report.ActualNetProfitPerMinute >= 25_900_000_000.0, $"Lucro abaixo do esperado: {report.ActualNetProfitPerMinute:N0}");

        var sellPorts = report.Layout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts()).Select(p => p.Key).ToHashSet();
        var sales = report.Layout.Routes.Values.Where(r => sellPorts.Contains(r.TargetPort.Key)).Select(r => r.NetId).ToHashSet();
        var (before, after) = TransportTimeline.MeasureProduction(report.Layout, catalog, 5.0);
        Assert.False(before.Truncated || after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        double ratePerMin = after.Deliveries.Where(d => sales.Contains(d.RouteId)).Sum(d => d.Units) / (after.Seconds / 60.0);
        output.WriteLine($"SinglePlot titanium glass flow: waiting={before.Machines.Sum(m => m.WaitingUnitsOutside)}->{after.Machines.Sum(m => m.WaitingUnitsOutside)}, sell={ratePerMin:F2}/min");
        Assert.True(ratePerMin >= 320.0, $"Taxa entregue abaixo de 320/min: {ratePerMin:F2}/min");
    }
}
