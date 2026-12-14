using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Tests;

public class FactorySnapshotExporterTests
{
    [Fact]
    public void Export_IncludesPlotRulesMachinesAndLayerMap()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 6, 10)));
        var rules = new Voxel3DRuleset("3D", maxHeightY: 6, supportsFreefall: true);
        var physics = new PhysicsConfig(FactoryRules:
        [
            new FactoryRule("@miner", GridCoord3D.Zero, "", false,
                FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
        ]);
        var layout = new FactoryLayout(space, rules, physics);
        var minerDef = new MachineDef("copper mine advanced", new GridCoord3D(5, 5, 5), tags: ["@miner"]);
        layout.AddPlaceable(new MachineInstance("mine#1", minerDef, new GridCoord3D(0, 0, 0)));

        string text = FactorySnapshotExporter.Export(layout);

        Assert.Contains("=== FACTORY SNAPSHOT ===", text);
        Assert.Contains("PLOT: 12x6x10", text);
        Assert.Contains("RequireAdjacentInput | subject='@miner'", text);
        Assert.Contains("copper mine advanced (5x5x5) x1", text);
        Assert.Contains("-- Y=0 (ocupacao=25/120", text);
        Assert.Contains("=== END SNAPSHOT ===", text);
    }
}