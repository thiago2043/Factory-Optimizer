using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using Godot;

namespace FactoryOptimizer.Godot.UI;

public sealed partial class PlotAndPhysicsTab
{
    private FactoryCatalog? _terrainCatalog;
    private BuildSpace? _terrainSpace;
    private Button _platformSave = null!;
    private FixedAnchor[] _anchorSelection = [];
    private HashSet<TransportPort> _initialAnchorFaces = [];

    private static TransportPort AnchorFace(PortDef port) => new(port.LocalOffset, port.Face);

    private static bool HasAnchorFace(TransportPort face, GridCoord3D size) =>
        new BoundingBox3D(GridCoord3D.Zero, size).Contains(face.Cell) && face.CellOnBoxFace(size) == face.Cell;

    private IEnumerable<GridCoord3D> AnchorSizes(GridCoord3D formSize) =>
        _anchorSelection.Length > 1
            ? _anchorSelection.Select(anchor => CatalogEdits.Coordinates(_loadedAnchor!.UnrotatedSize, formSize, anchor.UnrotatedSize))
            : [formSize];

    private PortDef[] EditedAnchorPorts(FixedAnchor original, GridCoord3D size)
    {
        var submitted = _anchorDraftPorts.Select(AnchorFace).ToHashSet();
        var kept = original.Ports.Where(port => port.Direction != PortDirection.Output &&
            (!_initialAnchorFaces.Contains(AnchorFace(port)) || submitted.Contains(AnchorFace(port))));
        var added = _anchorDraftPorts.Where(port => !_initialAnchorFaces.Contains(AnchorFace(port)) && HasAnchorFace(AnchorFace(port), size));
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return kept.Concat(added).Select(port =>
        {
            string id = port.Id;
            for (int suffix = 2; !ids.Add(id); suffix++) id = $"{port.Id}-{suffix}";
            return id == port.Id ? port : new PortDef(id, port.LocalOffset, port.Face, port.Direction, port.Channel,
                port.MaxRatePerSecond, port.Required, port.ItemFilter, port.CapturesAirborne, port.CaptureHeight,
                port.CustomChannelId, port.AcceptsMultipleItems, port.MaxDropSightHeight, port.IsBeltInput);
        }).ToArray();
    }

    private static void BindTerrainSelection(ItemList list, Action<int> load) =>
        CatalogEditorTabs.BindStandardSelection(list, () => load(list.GetSelectedItems().FirstOrDefault(-1)));

    private static HashSet<string> SelectedIds(ItemList list) =>
        list.GetSelectedItems().Select(index => list.GetItemMetadata(index).AsString()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void SaveTerrain(string description, BoundingBox3D[]? regions = null, BoundingBox3D[]? blocks = null,
        FixedAnchor[]? anchors = null, PlatformFloor[]? platforms = null)
    {
        var space = _session.BuildSpace;
        _session.ReplaceTerrainBatch(new BuildSpace(regions ?? space.AllowedRegions, blocks ?? space.BlockedRegions,
            anchors ?? space.FixedAnchors, platforms ?? space.Platforms), description);
    }

    private void EditBoxes(IReadOnlyList<BoundingBox3D> boxes, int[] selected, bool blocked)
    {
        try
        {
            var old = boxes[selected[0]];
            var entered = ReadRegionBox();
            var delta = entered.Min - old.Min;
            var updated = boxes.Select((box, index) => !selected.Contains(index) ? box :
                new BoundingBox3D(box.Min + delta, CatalogEdits.Coordinates(old.Size, entered.Size, box.Size))).ToArray();
            if (blocked) SaveTerrain("Editar zonas bloqueadas", blocks: updated);
            else SaveTerrain("Editar regiões permitidas", regions: updated);
        }
        catch (ArgumentException ex) { _reportError(ex.Message); }
    }

    private void LoadPlatformSelection(int index)
    {
        _platformSave.Text = index < 0 ? "+ Add Plataforma" : "Salvar plataforma(s)";
        if (index < 0) return;
        var platform = _session.BuildSpace.Platforms[index];
        _numbers[_platY].Load(platform.FloorY);
        _numbers[_platX].Load(platform.MinX);
        _numbers[_platZ].Load(platform.MinZ);
        _numbers[_platSX].Load(platform.SizeX);
        _numbers[_platSZ].Load(platform.SizeZ);
    }
}
