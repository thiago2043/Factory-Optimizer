using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Tests;

public class Stage16ProjectIdentityTests
{
    [Fact]
    public void CreateNewProjectAndRename_TrackCustomIdentityAndUnsavedState()
    {
        var session = new FactorySession();
        Assert.True(session.IsBuiltInPreset);
        Assert.False(session.HasUnsavedChanges);

        session.CreateNewProject("Minha Fabrica FS", is3D: true, supportsFreefall: true, cloneCurrentCatalog: false);
        Assert.Equal("Minha Fabrica FS", session.ActiveProfileName);
        Assert.False(session.IsBuiltInPreset);
        Assert.Null(session.CurrentFilePath);
        Assert.True(session.HasUnsavedChanges);
        Assert.True(session.Ruleset.SupportsFreefall);
        Assert.Empty(session.Catalog.Items);

        session.UpsertItem(new ItemDef("Titanium", "Titânio"));
        Assert.True(session.HasUnsavedChanges);

        session.RenameProject("Fabrica T10 Final");
        Assert.Equal("Fabrica T10 Final", session.ActiveProfileName);
        Assert.False(session.IsBuiltInPreset);
        Assert.True(session.HasUnsavedChanges);
    }

    [Fact]
    public void CreateNewProjectWithCloneCatalog_DeepCopiesPresetWithoutMutatingOriginal()
    {
        var session = new FactorySession();
        var preset = BuiltinPresets.Create2DGearFactory();
        session.LoadPreset(preset);
        int presetItemCount = preset.Catalog.Items.Count;

        session.CreateNewProject("Fork Engrenagens", is3D: false, cloneCurrentCatalog: true);
        Assert.False(session.IsBuiltInPreset);
        Assert.Equal(presetItemCount, session.Catalog.Items.Count);

        session.UpsertItem(new ItemDef("Super Gear", "Super Engrenagem"));
        Assert.Equal(presetItemCount + 1, session.Catalog.Items.Count);
        Assert.Equal(presetItemCount, preset.Catalog.Items.Count);
    }

    [Fact]
    public void EditingAnOpenedPresetDoesNotChangeTheTemplate()
    {
        var session = new FactorySession();
        var preset = BuiltinPresets.Create2DGearFactory();
        session.LoadPreset(preset);
        session.UpsertItem(new ItemDef("extra"));
        session.LoadPreset(preset);
        Assert.False(session.Catalog.Items.ContainsKey("extra"));
    }

    [Fact]
    public void UndoAndRedoAfterASaveMakeTheProjectPendingAgain()
    {
        var session = new FactorySession();
        session.CreateNewProject("Projeto", is3D: false);
        session.UpsertMachine(new MachineDef("machine", GridCoord3D.One));
        Assert.True(session.TryPlaceManualMachine("machine", GridCoord3D.Zero));
        string tempFile = Path.Combine(Path.GetTempPath(), $"fopt_id_{Guid.NewGuid():N}.fopt.json");
        try
        {
            session.SaveProjectToFile(tempFile, announce: false);
            Assert.True(session.Undo());
            Assert.True(session.HasUnsavedChanges);
            session.SaveProjectToFile(tempFile, announce: false);
            Assert.True(session.Redo());
            Assert.True(session.HasUnsavedChanges);
            session.SaveProjectToFile(tempFile, announce: false);

            var restored = new FactorySession();
            restored.LoadProjectFromFile(tempFile);
            Assert.Single(restored.ActiveLayout!.Placeables);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void SaveAndLoadProject_ClearsUnsavedFlagAndPreservesCustomIdentity()
    {
        var session = new FactorySession();
        session.CreateNewProject("Projeto Salvo", is3D: true);
        session.UpsertItem(new ItemDef("Crystal", "Cristal", unitValue: 10));
        Assert.True(session.HasUnsavedChanges);

        string tempFile = Path.Combine(Path.GetTempPath(), $"fopt_id_{Guid.NewGuid():N}.fopt.json");
        try
        {
            session.SaveProjectToFile(tempFile);
            Assert.False(session.HasUnsavedChanges);
            Assert.False(session.IsBuiltInPreset);
            Assert.Equal(Path.GetFullPath(tempFile), session.CurrentFilePath);

            var restored = new FactorySession();
            restored.LoadProjectFromFile(tempFile);
            Assert.Equal("Projeto Salvo", restored.ActiveProfileName);
            Assert.False(restored.IsBuiltInPreset);
            Assert.False(restored.HasUnsavedChanges);
            Assert.Equal(Path.GetFullPath(tempFile), restored.CurrentFilePath);
            Assert.True(restored.Catalog.Items.ContainsKey("crystal"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AutoSaveKeepsTheExternalVersionWhenAnotherSessionHasSaved()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"fopt_id_{Guid.NewGuid():N}.fopt.json");
        try
        {
            var local = new FactorySession();
            local.CreateNewProject("Local");
            local.SaveProjectToFile(tempFile);

            var other = new FactorySession();
            other.LoadProjectFromFile(tempFile);
            other.UpsertItem(new ItemDef("external"));
            other.SaveProjectToFile(tempFile);

            local.UpsertItem(new ItemDef("local"));
            Assert.Throws<IOException>(() => local.SaveProjectToFile(tempFile, announce: false, checkForExternalChanges: true));
            Assert.True(local.HasUnsavedChanges);
            Assert.True(local.Catalog.Items.ContainsKey("local"));

            other.LoadProjectFromFile(tempFile);
            Assert.True(other.Catalog.Items.ContainsKey("external"));
            Assert.False(other.Catalog.Items.ContainsKey("local"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
