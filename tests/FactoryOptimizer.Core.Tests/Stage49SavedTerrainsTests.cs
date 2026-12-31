using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage49SavedTerrainsTests
{
    private static BuildSpace CreateLShapedSpaceWithFeatures(bool includeAutoCopies)
    {
        var allowed = new[]
        {
            new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(30, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(0, 0, 30), new GridCoord3D(30, 14, 30))
        };
        var blocked = new[]
        {
            new BoundingBox3D(new GridCoord3D(10, 0, 10), new GridCoord3D(2, 3, 2))
        };
        var platforms = new[]
        {
            new PlatformFloor("plat-a", floorY: 4, minX: 2, minZ: 2, sizeX: 8, sizeZ: 6, objectCount: 2)
        };

        var anchors = new List<FixedAnchor>
        {
            new(
                "manual-dock",
                "Doca Manual",
                FixedAnchorKind.SellZone,
                new GridCoord3D(4, 0, 20),
                new GridCoord3D(3, 1, 2),
                rotationQuarterTurns: 2,
                placementMode: AnchorPlacementMode.Fixed)
        };

        if (includeAutoCopies)
        {
            anchors.Add(new FixedAnchor(
                "auto-zone-modulo-1#auto1",
                "Zona Auto #1",
                FixedAnchorKind.SellZone,
                new GridCoord3D(18, 0, 7),
                new GridCoord3D(3, 1, 3),
                rotationQuarterTurns: 1,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize));
            anchors.Add(new FixedAnchor(
                "auto-zone#auto2",
                "Zona Auto #2",
                FixedAnchorKind.SellZone,
                new GridCoord3D(40, 2, 12),
                new GridCoord3D(3, 1, 3),
                rotationQuarterTurns: 3,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize));
        }

        return new BuildSpace(allowed, blocked, anchors, platforms);
    }

    [Fact]
    public void SavedTerrain_CaptureAndApply_CollapsesAutoAnchorsAndPreservesManualAnchors()
    {
        var source = CreateLShapedSpaceWithFeatures(includeAutoCopies: true);

        var withAnchors = SavedTerrain.CaptureFrom("Plot L Completa", source, includeAnchors: true);
        Assert.Equal("Plot L Completa", withAnchors.Name);
        Assert.True(withAnchors.IncludeAnchors);
        Assert.Equal(2, withAnchors.Space.FixedAnchors.Count);

        var manual = Assert.Single(withAnchors.Space.FixedAnchors, a => !a.IsAutoPlaced);
        Assert.Equal("manual-dock", manual.InstanceId);
        Assert.Equal(new GridCoord3D(4, 0, 20), manual.Origin);
        Assert.Equal(2, manual.RotationQuarterTurns);

        var auto = Assert.Single(withAnchors.Space.FixedAnchors, a => a.IsAutoPlaced);
        Assert.Equal("auto-zone", auto.InstanceId);
        Assert.Equal("Zona Auto", auto.DisplayName);
        Assert.Equal(new GridCoord3D(0, 0, 0), auto.Origin);
        Assert.Equal(0, auto.RotationQuarterTurns);
        Assert.True(withAnchors.MatchesGeometry(source));
        Assert.Contains("3 reg.", withAnchors.DescribeSummary());
        Assert.Contains("1 bloq.", withAnchors.DescribeSummary());
        Assert.Contains("1 plat.", withAnchors.DescribeSummary());
        Assert.Contains("2 ânc.", withAnchors.DescribeSummary());

        var geometryOnly = SavedTerrain.CaptureFrom("Plot L Geometria", source, includeAnchors: false);
        Assert.Empty(geometryOnly.Space.FixedAnchors);
        Assert.True(geometryOnly.MatchesGeometry(source));

        var current = new BuildSpace(
            [new BoundingBox3D(new GridCoord3D(2, 0, 2), new GridCoord3D(20, 8, 20))],
            fixedAnchors:
            [
                new FixedAnchor("manual-in", "Entrada Manual", FixedAnchorKind.InputSource, new GridCoord3D(3, 0, 3), new GridCoord3D(2, 1, 2)),
                new FixedAnchor("sell-auto#auto1", "Venda Auto #1", FixedAnchorKind.SellZone, new GridCoord3D(8, 0, 8), new GridCoord3D(3, 1, 2), rotationQuarterTurns: 2, placementMode: AnchorPlacementMode.AutoPlaceFixedSize),
                new FixedAnchor("sell-auto-modulo-2#auto2", "Venda Auto #2", FixedAnchorKind.SellZone, new GridCoord3D(12, 0, 10), new GridCoord3D(3, 1, 2), rotationQuarterTurns: 1, placementMode: AnchorPlacementMode.AutoPlaceFixedSize)
            ]);

        var applied = geometryOnly.ApplyTo(current);
        Assert.Equal(3, applied.AllowedRegions.Count);
        Assert.Single(applied.BlockedRegions);
        Assert.Single(applied.Platforms);
        Assert.Equal(2, applied.FixedAnchors.Count);
        Assert.Contains(applied.FixedAnchors, a => a.InstanceId == "manual-in" && a.Origin == new GridCoord3D(3, 0, 3));
        var collapsedCurrent = Assert.Single(applied.FixedAnchors, a => a.IsAutoPlaced);
        Assert.Equal("sell-auto", collapsedCurrent.InstanceId);
        Assert.Equal(new GridCoord3D(0, 0, 0), collapsedCurrent.Origin);
        Assert.Equal(0, collapsedCurrent.RotationQuarterTurns);
    }

    [Fact]
    public void FactorySession_SavedTerrains_SaveApplyUndoRedoAndDelete()
    {
        var session = new FactorySession();
        session.CreateNewProject("Projeto Terrenos", is3D: false);
        Assert.False(session.Ruleset.Is3D);

        var targetSpace = CreateLShapedSpaceWithFeatures(includeAutoCopies: false);
        var saved = SavedTerrain.CaptureFrom("Terreno L 3D", targetSpace, includeAnchors: false);

        session.UpsertSavedTerrain(saved);
        Assert.Single(session.SavedTerrains);
        Assert.True(session.ApplySavedTerrainByName("terreno l 3d"));
        Assert.True(session.Ruleset.Is3D);
        Assert.Equal(14, Assert.IsType<Voxel3DRuleset>(session.Ruleset).MaxHeightY);
        Assert.Equal(3, session.BuildSpace.AllowedRegions.Count);
        Assert.Equal("Terreno L 3D", session.ActiveTerrainName);

        Assert.True(session.Undo());
        Assert.False(session.Ruleset.Is3D);
        Assert.Single(session.BuildSpace.AllowedRegions);

        Assert.True(session.Redo());
        Assert.True(session.Ruleset.Is3D);
        Assert.Equal(3, session.BuildSpace.AllowedRegions.Count);

        session.ResizePrimaryPlot(25, 10, 25);
        Assert.Null(session.ActiveTerrainName);

        var captured = session.SaveCurrentTerrain("Terreno Custom", includeAnchors: false);
        Assert.Equal("Terreno Custom", session.ActiveTerrainName);
        Assert.Equal(2, session.SavedTerrains.Count);
        Assert.True(captured.MatchesGeometry(session.BuildSpace));

        Assert.True(session.DeleteSavedTerrain("TERRENO CUSTOM"));
        Assert.Null(session.ActiveTerrainName);
        Assert.Single(session.SavedTerrains);
        Assert.False(session.DeleteSavedTerrain("inexistente"));
    }

    [Fact]
    public void ProjectRepository_RoundTripsSavedTerrains_AndKeepsLegacyCompatibility()
    {
        var repo = new JsonProjectRepository();
        var catalog = new FactoryCatalog();
        var space = CreateLShapedSpaceWithFeatures(includeAutoCopies: true);
        var terrains = new[]
        {
            SavedTerrain.CaptureFrom("Geometria L", space, includeAnchors: false),
            SavedTerrain.CaptureFrom("L com Ancoras", space, includeAnchors: true)
        };

        var doc = new ProjectDocument(
            "Projeto Teste",
            catalog,
            new Voxel3DRuleset("3D", 14, supportsFreefall: true),
            space,
            physics: PhysicsConfig.Default)
        {
            SavedTerrains = terrains
        };

        string json = repo.Serialize(doc);
        var loaded = repo.Deserialize(json);
        Assert.Equal(2, loaded.SavedTerrains.Count);
        Assert.Equal("Geometria L", loaded.SavedTerrains[0].Name);
        Assert.False(loaded.SavedTerrains[0].IncludeAnchors);
        Assert.True(loaded.SavedTerrains[0].MatchesGeometry(space));
        Assert.Equal("L com Ancoras", loaded.SavedTerrains[1].Name);
        Assert.True(loaded.SavedTerrains[1].IncludeAnchors);
        Assert.True(loaded.SavedTerrains[1].MatchesGeometry(space));

        var legacyDoc = new ProjectDocument(
            "Legado",
            catalog,
            new Grid2DRuleset("2D"),
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 1, 12))));
        string legacyJson = repo.Serialize(legacyDoc);
        Assert.DoesNotContain("\"savedTerrains\"", legacyJson);

        var loadedLegacy = repo.Deserialize(legacyJson);
        Assert.Empty(loadedLegacy.SavedTerrains);
    }

    [Fact]
    public void TerrainLibraryRepository_SaveAndLoadFile_RoundTripsAtomically()
    {
        var repo = new JsonTerrainLibraryRepository();
        string tempDir = Path.Combine(Path.GetTempPath(), $"fopt-terrains-{Guid.NewGuid():N}");
        string filePath = Path.Combine(tempDir, "terrains.json");

        try
        {
            Assert.Empty(repo.LoadFromFile(filePath));

            var space = CreateLShapedSpaceWithFeatures(includeAutoCopies: true);
            var first = SavedTerrain.CaptureFrom("Plot Base", BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 8, 20))));
            var duplicateNewer = SavedTerrain.CaptureFrom("plot base", space, includeAnchors: true);

            repo.SaveToFile(filePath, [first, duplicateNewer]);
            Assert.True(File.Exists(filePath));
            Assert.Empty(Directory.GetFiles(tempDir, ".terrains-*.tmp"));

            var loaded = repo.LoadFromFile(filePath);
            var only = Assert.Single(loaded);
            Assert.Equal("plot base", only.Name);
            Assert.True(only.IncludeAnchors);
            Assert.True(only.MatchesGeometry(space));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
