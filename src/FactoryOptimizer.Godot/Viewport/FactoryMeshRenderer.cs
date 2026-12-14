using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using Godot;

namespace FactoryOptimizer.Godot.Viewport;

/// <summary>
/// Renderizador 2D/3D GPU-instanced (MultiMeshInstance3D) com:
/// - Renderização real de máquinas com máscara de voxels (arcos, túneis e formatos em L);
/// - Raycast preciso voxel-a-voxel (clicar através de um túnel atinge a esteira abaixo);
/// - Arcos balísticos em destaque ciano-claro + setas direcionais + filtro de andares / Raio-X.
/// </summary>
public partial class FactoryMeshRenderer : Node3D
{
    private MeshInstance3D _gridFloorMesh = null!;
    private MeshInstance3D _gridLinesMesh = null!;

    private MultiMeshInstance3D _machinesMultiMesh = null!;
    private MultiMeshInstance3D _portsMultiMesh = null!;
    private MultiMeshInstance3D _routesMultiMesh = null!;
    private MultiMeshInstance3D _arrowsMultiMesh = null!;

    private MultiMeshInstance3D _xrayMachinesMultiMesh = null!;
    private MultiMeshInstance3D _xrayRoutesMultiMesh = null!;
    private MultiMeshInstance3D _blockedRegionsMm = null!;
    private MultiMeshInstance3D _platformsMm = null!;

    private Node3D _labelsContainer = null!;
    private MeshInstance3D _selectionHighlight = null!;

    public override void _Ready()
    {
        _gridFloorMesh = new MeshInstance3D { Name = "BuildAreaFloor" };
        AddChild(_gridFloorMesh);

        _gridLinesMesh = new MeshInstance3D { Name = "BuildAreaGridLines" };
        AddChild(_gridLinesMesh);

        var opaqueMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.55f,
            Metallic = 0.12f
        };

        var arrowMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };

        var xrayMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            Roughness = 0.85f,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
        };

        _machinesMultiMesh = CreateInstancedLayer("MachinesBatch", new BoxMesh { Size = Vector3.One }, opaqueMat);
        _portsMultiMesh    = CreateInstancedLayer("PortsBatch", new BoxMesh { Size = Vector3.One }, opaqueMat);
        _routesMultiMesh   = CreateInstancedLayer("RoutesBatch", new BoxMesh { Size = Vector3.One }, opaqueMat);

        var arrowMesh = new PrismMesh { Size = new Vector3(0.30f, 0.36f, 0.08f) };
        _arrowsMultiMesh = CreateInstancedLayer("ArrowsBatch", arrowMesh, arrowMat);

        _xrayMachinesMultiMesh = CreateInstancedLayer("XRayMachinesBatch", new BoxMesh { Size = Vector3.One }, xrayMat);
        _xrayRoutesMultiMesh   = CreateInstancedLayer("XRayRoutesBatch", new BoxMesh { Size = Vector3.One }, xrayMat);
        _blockedRegionsMm      = CreateInstancedLayer("BlockedRegionsBatch", new BoxMesh { Size = Vector3.One }, xrayMat);
        _platformsMm           = CreateInstancedLayer("PlatformsBatch", new BoxMesh { Size = Vector3.One }, xrayMat);

        _labelsContainer = new Node3D { Name = "MachineLabels3D" };
        AddChild(_labelsContainer);

        var highlightMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(1.0f, 0.85f, 0.15f, 0.34f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };
        _selectionHighlight = new MeshInstance3D
        {
            Name = "SelectionHighlight",
            Mesh = new BoxMesh { Size = Vector3.One },
            MaterialOverride = highlightMat,
            Visible = false
        };
        AddChild(_selectionHighlight);
    }

    private MultiMeshInstance3D CreateInstancedLayer(string name, Mesh mesh, Material material)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = mesh,
            InstanceCount = 0
        };

        var node = new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            MaterialOverride = material
        };
        AddChild(node);
        return node;
    }

    public void RenderLayout(
        BuildSpace buildSpace,
        FactoryLayout? layout,
        string? selectedEntityId,
        GridCoord3D? selectedRouteCell,
        ViewportRenderSettings settings,
        FactoryCatalog? catalog = null)
    {
        int gridY = settings.LayerMode is LayerViewMode.OnlyLayer or LayerViewMode.XRay
            ? settings.TargetLayerY
            : buildSpace.OverallBounds.Min.Y;

        RebuildGridFloor(buildSpace, gridY);
        RenderBlockedRegions(buildSpace);
        RenderPlatforms(buildSpace, settings);

        if (layout is null)
        {
            ClearAllBatches();
            return;
        }

        RenderMachinesPortsAndLabels(layout, selectedEntityId, settings, catalog);
        RenderRoutesAndArrows(layout, selectedEntityId, selectedRouteCell, settings, catalog);
    }

    public static ViewportPickResult PickAtScreenPos(
        Camera3D camera,
        Vector2 screenPos,
        FactoryLayout? layout,
        ViewportRenderSettings settings,
        FactoryCatalog? catalog = null)
    {
        if (layout is null)
            return ViewportPickResult.Empty;

        var rayOrigin = camera.ProjectRayOrigin(screenPos);
        var rayDir = camera.ProjectRayNormal(screenPos);

        string? closestEntity = null;
        float closestEntityDist = float.MaxValue;

        foreach (var placeable in layout.Placeables.Values.Concat(layout.Space.FixedAnchors.Cast<IPlaceable>()))
        {
            if (ClassifyBoxVisibility(placeable.Bounds, settings) == VisibilityKind.Hidden)
                continue;

            if (placeable.HasCustomVoxelMask)
            {
                foreach (var v in placeable.GetOccupiedWorldVoxels())
                {
                    if (ClassifyCellVisibility(v.Y, settings) == VisibilityKind.Hidden) continue;
                    float? hit = RayIntersectsAabb(rayOrigin, rayDir, new Vector3(v.X, v.Y, v.Z), new Vector3(v.X + 1, v.Y + 1, v.Z + 1));
                    if (hit.HasValue && hit.Value < closestEntityDist)
                    {
                        closestEntityDist = hit.Value;
                        closestEntity = placeable.InstanceId;
                    }
                }
            }
            else
            {
                var b = placeable.Bounds;
                float? hit = RayIntersectsAabb(rayOrigin, rayDir, new Vector3(b.Min.X, b.Min.Y, b.Min.Z), new Vector3(b.MaxExclusive.X, b.MaxExclusive.Y, b.MaxExclusive.Z));
                if (hit.HasValue && hit.Value < closestEntityDist)
                {
                    closestEntityDist = hit.Value;
                    closestEntity = placeable.InstanceId;
                }
            }
        }

        GridCoord3D? closestRouteCell = null;
        float closestRouteDist = float.MaxValue;

        foreach (var (cell, netIds) in layout.EnumerateRouteOccupancy())
        {
            if (netIds.Count == 0) continue;
            if (ClassifyCellVisibility(cell.Y, settings) == VisibilityKind.Hidden) continue;

            var min = new Vector3(cell.X + 0.04f, cell.Y + 0.02f, cell.Z + 0.04f);
            var max = new Vector3(cell.X + 0.96f, cell.Y + 0.94f, cell.Z + 0.96f);

            float? hit = RayIntersectsAabb(rayOrigin, rayDir, min, max);
            if (hit.HasValue && hit.Value < closestRouteDist)
            {
                closestRouteDist = hit.Value;
                closestRouteCell = cell;
            }
        }

        if (closestEntity is not null && closestEntityDist <= closestRouteDist + 0.05f)
            return new ViewportPickResult(closestEntity, null, Array.Empty<string>());

        if (closestRouteCell.HasValue)
            return new ViewportPickResult(null, closestRouteCell.Value, layout.GetRouteIdsAt(closestRouteCell.Value));

        return ViewportPickResult.Empty;
    }

    private enum VisibilityKind { Hidden = 0, Focused = 1, XRayGhost = 2 }

    private static VisibilityKind ClassifyBoxVisibility(BoundingBox3D bounds, ViewportRenderSettings s) => s.LayerMode switch
    {
        LayerViewMode.All => VisibilityKind.Focused,
        LayerViewMode.OnlyLayer => (s.TargetLayerY >= bounds.Min.Y && s.TargetLayerY < bounds.MaxExclusive.Y) ? VisibilityKind.Focused : VisibilityKind.Hidden,
        LayerViewMode.UpToLayer => bounds.Min.Y <= s.TargetLayerY ? VisibilityKind.Focused : VisibilityKind.Hidden,
        LayerViewMode.XRay => (s.TargetLayerY >= bounds.Min.Y && s.TargetLayerY < bounds.MaxExclusive.Y) ? VisibilityKind.Focused : VisibilityKind.XRayGhost,
        _ => VisibilityKind.Focused
    };

    private static VisibilityKind ClassifyCellVisibility(int y, ViewportRenderSettings s) => s.LayerMode switch
    {
        LayerViewMode.All => VisibilityKind.Focused,
        LayerViewMode.OnlyLayer => y == s.TargetLayerY ? VisibilityKind.Focused : VisibilityKind.Hidden,
        LayerViewMode.UpToLayer => y <= s.TargetLayerY ? VisibilityKind.Focused : VisibilityKind.Hidden,
        LayerViewMode.XRay => y == s.TargetLayerY ? VisibilityKind.Focused : VisibilityKind.XRayGhost,
        _ => VisibilityKind.Focused
    };

    private void ClearAllBatches()
    {
        _machinesMultiMesh.Multimesh.InstanceCount = 0;
        _portsMultiMesh.Multimesh.InstanceCount = 0;
        _routesMultiMesh.Multimesh.InstanceCount = 0;
        _arrowsMultiMesh.Multimesh.InstanceCount = 0;
        _xrayMachinesMultiMesh.Multimesh.InstanceCount = 0;
        _xrayRoutesMultiMesh.Multimesh.InstanceCount = 0;
        _selectionHighlight.Visible = false;
        ClearLabels();
    }

    private void ClearLabels()
    {
        foreach (Node child in _labelsContainer.GetChildren())
            child.QueueFree();
    }

    private void RebuildGridFloor(BuildSpace space, int floorY)
    {
        var floorMesh = new ImmediateMesh();
        var floorMat = new StandardMaterial3D
        {
            AlbedoColor = floorY == 0 ? new Color(0.10f, 0.13f, 0.19f, 1f) : new Color(0.10f, 0.18f, 0.28f, 0.35f),
            Transparency = floorY == 0 ? BaseMaterial3D.TransparencyEnum.Disabled : BaseMaterial3D.TransparencyEnum.Alpha,
            Roughness = 0.9f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        var lines = new ImmediateMesh();
        var lineMat = new StandardMaterial3D
        {
            AlbedoColor = floorY == 0 ? new Color(0.24f, 0.31f, 0.44f, 1f) : new Color(0.32f, 0.65f, 0.95f, 0.7f),
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
        };

        float fy = floorY - 0.02f;
        floorMesh.SurfaceBegin(Mesh.PrimitiveType.Triangles, floorMat);
        lines.SurfaceBegin(Mesh.PrimitiveType.Lines, lineMat);

        foreach (var reg in space.AllowedRegions)
        {
            float x0 = reg.Min.X, x1 = reg.MaxExclusive.X;
            float z0 = reg.Min.Z, z1 = reg.MaxExclusive.Z;

            floorMesh.SurfaceSetNormal(Vector3.Up);
            floorMesh.SurfaceAddVertex(new Vector3(x0, fy, z0));
            floorMesh.SurfaceAddVertex(new Vector3(x1, fy, z0));
            floorMesh.SurfaceAddVertex(new Vector3(x1, fy, z1));

            floorMesh.SurfaceSetNormal(Vector3.Up);
            floorMesh.SurfaceAddVertex(new Vector3(x0, fy, z0));
            floorMesh.SurfaceAddVertex(new Vector3(x1, fy, z1));
            floorMesh.SurfaceAddVertex(new Vector3(x0, fy, z1));

            for (int x = reg.Min.X; x <= reg.MaxExclusive.X; x++)
            {
                lines.SurfaceAddVertex(new Vector3(x, floorY + 0.005f, z0));
                lines.SurfaceAddVertex(new Vector3(x, floorY + 0.005f, z1));
            }
            for (int z = reg.Min.Z; z <= reg.MaxExclusive.Z; z++)
            {
                lines.SurfaceAddVertex(new Vector3(x0, floorY + 0.005f, z));
                lines.SurfaceAddVertex(new Vector3(x1, floorY + 0.005f, z));
            }
        }

        floorMesh.SurfaceEnd();
        lines.SurfaceEnd();

        _gridFloorMesh.Position = Vector3.Zero;
        _gridFloorMesh.Mesh = floorMesh;
        _gridLinesMesh.Mesh = lines;
    }

    private void RenderMachinesPortsAndLabels(FactoryLayout layout, string? selectedEntityId, ViewportRenderSettings settings,
        FactoryCatalog? catalog = null)
    {
        var focusedBoxes = new List<(Transform3D Transform, Color Color)>();
        var xrayBoxes = new List<(Transform3D Transform, Color Color)>();
        var visiblePorts = new List<WorldPort>();

        _selectionHighlight.Visible = false;
        ClearLabels();

        foreach (var p in layout.Placeables.Values.Concat(layout.Space.FixedAnchors.Cast<IPlaceable>()))
        {
            var boxVis = ClassifyBoxVisibility(p.Bounds, settings);
            if (boxVis == VisibilityKind.Hidden)
                continue;

            var baseCol = ColorForPlaceable(p, catalog);
            var machine = p as MachineInstance;
            var paint = machine is null ? null :
                (catalog?.Machines.GetValueOrDefault(machine.Definition.Id) ?? machine.Definition).Paint;

            if (machine is not null && paint is { Count: > 0 })
            {
                var byCell = paint.Where(entry => entry.Key.Face.HasValue).ToLookup(entry => entry.Key.Cell);
                var size = Vector3.One * 0.94f;
                var rotation = PaintRotation(machine.RotationQuarterTurns);
                foreach (var local in machine.Definition.EnumerateLocalVoxels())
                {
                    var v = machine.Origin + GridTransform.RotateLocalCoordY(local, machine.Definition.Size, machine.RotationQuarterTurns);
                    var visibility = ClassifyCellVisibility(v.Y, settings);
                    if (visibility == VisibilityKind.Hidden) continue;

                    bool focused = visibility == VisibilityKind.Focused;
                    var instances = focused ? focusedBoxes : xrayBoxes;
                    float alpha = focused ? 1 : 0.16f;
                    var center = new Vector3(v.X + 0.5f, v.Y + 0.5f, v.Z + 0.5f);
                    var color = VoxelPaintMesh.CubeColor(paint, local, baseCol);
                    instances.Add((new Transform3D(Basis.Identity.Scaled(size), center), new Color(color.R, color.G, color.B, alpha)));
                    VoxelPaintMesh.AddPatches(instances, byCell[local], center, size, rotation, alpha);
                }
            }
            else if (p.HasCustomVoxelMask)
            {
                // Renderiza cada voxel sólido real da máquina (arcos, pontes e formatos em L)
                foreach (var v in p.GetOccupiedWorldVoxels())
                {
                    var cellVis = ClassifyCellVisibility(v.Y, settings);
                    if (cellVis == VisibilityKind.Hidden) continue;

                    var tf = new Transform3D(
                        Basis.Identity.Scaled(new Vector3(0.94f, 0.94f, 0.94f)),
                        new Vector3(v.X + 0.5f, v.Y + 0.5f, v.Z + 0.5f));

                    if (cellVis == VisibilityKind.Focused)
                        focusedBoxes.Add((tf, baseCol));
                    else
                        xrayBoxes.Add((tf, new Color(baseCol.R, baseCol.G, baseCol.B, 0.16f)));
                }
            }
            else
            {
                var (center, scale) = GetMachineTransform(p.Bounds);
                var tf = new Transform3D(Basis.Identity.Scaled(scale), center);
                if (boxVis == VisibilityKind.Focused)
                    focusedBoxes.Add((tf, baseCol));
                else
                    xrayBoxes.Add((tf, new Color(baseCol.R, baseCol.G, baseCol.B, 0.16f)));
            }

            if (boxVis == VisibilityKind.Focused)
            {
                visiblePorts.AddRange(p.GetExternalPorts());

                var (center, _) = GetMachineTransform(p.Bounds);
                if (!string.IsNullOrEmpty(selectedEntityId) &&
                    string.Equals(p.InstanceId, selectedEntityId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectionHighlight.Visible = true;
                    _selectionHighlight.Position = center;
                    _selectionHighlight.Scale = new Vector3(p.Bounds.Size.X + 0.08f, p.Bounds.Size.Y + 0.08f, p.Bounds.Size.Z + 0.08f);
                }

                if (settings.ShowLabels)
                {
                    string labelText = p switch
                    {
                        FixedAnchor fa => $"[{fa.DisplayName}]",
                        MachineInstance mi => mi.AssignedRecipeIds.Count == 0
                            ? mi.Definition.DisplayName
                            : $"{mi.Definition.DisplayName}\n[{string.Join(" + ", mi.AssignedRecipeIds)}]",
                        _ => p.InstanceId
                    };

                    var lbl = new Label3D
                    {
                        Text = labelText,
                        Position = new Vector3(center.X, p.Bounds.MaxExclusive.Y + 0.42f, center.Z),
                        Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
                        FontSize = 32,
                        OutlineSize = 10,
                        PixelSize = 0.0075f,
                        Modulate = Colors.White,
                        OutlineModulate = new Color(0.04f, 0.06f, 0.10f, 0.95f),
                        NoDepthTest = true
                    };
                    _labelsContainer.AddChild(lbl);
                }
            }
        }

        _machinesMultiMesh.Multimesh.InstanceCount = focusedBoxes.Count;
        for (int i = 0; i < focusedBoxes.Count; i++)
        {
            _machinesMultiMesh.Multimesh.SetInstanceTransform(i, focusedBoxes[i].Transform);
            _machinesMultiMesh.Multimesh.SetInstanceColor(i, focusedBoxes[i].Color);
        }

        _xrayMachinesMultiMesh.Multimesh.InstanceCount = xrayBoxes.Count;
        for (int i = 0; i < xrayBoxes.Count; i++)
        {
            _xrayMachinesMultiMesh.Multimesh.SetInstanceTransform(i, xrayBoxes[i].Transform);
            _xrayMachinesMultiMesh.Multimesh.SetInstanceColor(i, xrayBoxes[i].Color);
        }

        _portsMultiMesh.Multimesh.InstanceCount = visiblePorts.Count;
        int portCursor = 0;
        foreach (var faceGroup in visiblePorts.GroupBy(p => (p.WorldCell, p.WorldFace)))
        {
            var groupList = faceGroup.ToList();
            int count = groupList.Count;
            var dirVec = faceGroup.Key.WorldFace.ToUnitVector();
            float cubeScale = count == 1 ? 0.24f : 0.15f;

            var (t1, t2) = faceGroup.Key.WorldFace switch
            {
                Direction3D.East or Direction3D.West   => (Vector3.Back, Vector3.Up),
                Direction3D.North or Direction3D.South => (Vector3.Right, Vector3.Up),
                _                                      => (Vector3.Right, Vector3.Back)
            };

            int cols = Mathf.CeilToInt(Mathf.Sqrt(count));
            int rows = Mathf.CeilToInt((float)count / cols);

            for (int k = 0; k < count; k++)
            {
                var port = groupList[k];
                int col = k % cols;
                int row = k / cols;
                float u = cols <= 1 ? 0f : ((float)col / (cols - 1) - 0.5f) * 0.46f;
                float v = rows <= 1 ? 0f : ((float)row / (rows - 1) - 0.5f) * 0.42f;

                var portCenter = new Vector3(
                    port.WorldCell.X + 0.5f + dirVec.X * 0.48f,
                    port.WorldCell.Y + 0.48f + dirVec.Y * 0.48f,
                    port.WorldCell.Z + 0.5f + dirVec.Z * 0.48f) + t1 * u + t2 * v;

                _portsMultiMesh.Multimesh.SetInstanceTransform(
                    portCursor,
                    new Transform3D(Basis.Identity.Scaled(new Vector3(cubeScale, cubeScale, cubeScale)), portCenter));
                _portsMultiMesh.Multimesh.SetInstanceColor(portCursor, ColorForPort(port.Definition, catalog));
                portCursor++;
            }
        }
    }

    private void RenderRoutesAndArrows(
        FactoryLayout layout,
        string? selectedEntityId,
        GridCoord3D? selectedRouteCell,
        ViewportRenderSettings settings,
        FactoryCatalog? catalog = null)
    {
        var uniqueCells = new Dictionary<GridCoord3D, TransportCell>();
        var outputArrows = new Dictionary<TransportPort, TransportCell>();
        foreach (var route in layout.Routes.Values)
        {
            foreach (var seg in route.Cells)
            {
                if (seg.Kind == TransportSegmentKind.MachineBypass) continue;
                if (!uniqueCells.TryGetValue(seg.Cell, out var existing) || seg.Kind == TransportSegmentKind.SplitterOrMerger)
                    uniqueCells[seg.Cell] = seg;

                // Rotas que compartilham a mesma peça podem sair por faces diferentes da mesma célula.
                if (settings.ShowDirectionArrows && seg.OutputIndex.HasValue && seg.PieceId is { } id &&
                    catalog?.TransportPieces.TryGetValue(id, out var piece) == true && piece.GetUsedOutput(seg) is { } port &&
                    ClassifyCellVisibility(seg.Cell.Y, settings) == VisibilityKind.Focused)
                    outputArrows.TryAdd(port, seg);
            }
        }

        var focusedSegs = new List<TransportCell>();
        var xraySegs = new List<TransportCell>();

        foreach (var seg in uniqueCells.Values)
        {
            var vis = ClassifyCellVisibility(seg.Cell.Y, settings);
            if (vis == VisibilityKind.Focused) focusedSegs.Add(seg);
            else if (vis == VisibilityKind.XRayGhost) xraySegs.Add(seg);
        }

        var paintByPiece = new Dictionary<string, ILookup<GridCoord3D, KeyValuePair<PaintTarget, string>>>(StringComparer.OrdinalIgnoreCase);
        var focusedInstances = new List<(Transform3D Transform, Color Color)>(focusedSegs.Count);
        TransportCell? selectedSeg = null;
        for (int i = 0; i < focusedSegs.Count; i++)
        {
            var seg = focusedSegs[i];
            var (center, scale) = GetRouteSegmentTransform(seg);
            AddPaintedSegment(focusedInstances, seg, center, scale, 1);

            if (string.IsNullOrEmpty(selectedEntityId) && selectedRouteCell.HasValue && seg.Cell == selectedRouteCell.Value)
                selectedSeg = seg;
        }
        if (selectedSeg is { } selSeg)
        {
            bool groupByPiece = selSeg.PieceId is not null && selSeg.PieceOrigin.HasValue && selSeg.PieceHeading.HasValue;
            Vector3 hMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 hMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int i = 0; i < focusedSegs.Count; i++)
            {
                var s = focusedSegs[i];
                bool match = groupByPiece
                    ? (string.Equals(s.PieceId, selSeg.PieceId, StringComparison.OrdinalIgnoreCase) &&
                       s.PieceOrigin == selSeg.PieceOrigin && s.PieceHeading == selSeg.PieceHeading)
                    : s.Cell == selSeg.Cell;
                if (!match) continue;
                var (c, sc) = GetRouteSegmentTransform(s);
                var half = sc * 0.5f;
                hMin = new Vector3(Mathf.Min(hMin.X, c.X - half.X), Mathf.Min(hMin.Y, c.Y - half.Y), Mathf.Min(hMin.Z, c.Z - half.Z));
                hMax = new Vector3(Mathf.Max(hMax.X, c.X + half.X), Mathf.Max(hMax.Y, c.Y + half.Y), Mathf.Max(hMax.Z, c.Z + half.Z));
            }
            if (float.IsFinite(hMin.X))
            {
                _selectionHighlight.Visible = true;
                _selectionHighlight.Position = (hMin + hMax) * 0.5f;
                _selectionHighlight.Scale = (hMax - hMin) + new Vector3(0.08f, 0.08f, 0.08f);
            }
        }
        _routesMultiMesh.Multimesh.InstanceCount = focusedInstances.Count;
        VoxelPaintMesh.Write(_routesMultiMesh.Multimesh, focusedInstances);

        if (settings.ShowDirectionArrows)
        {
            var legacy = focusedSegs.Where(seg => !seg.OutputIndex.HasValue).ToList();
            _arrowsMultiMesh.Multimesh.InstanceCount = legacy.Count + outputArrows.Count;
            int i = 0;
            foreach (var seg in legacy) DrawArrow(i++, seg, seg.OutgoingDirection);
            foreach (var (port, seg) in outputArrows) DrawArrow(i++, seg, port.Face);

            void DrawArrow(int index, TransportCell seg, Direction3D direction)
            {
                var basis = BuildArrowBasis(direction);
                Vector3 pos = seg.Kind == TransportSegmentKind.BallisticArc
                    ? new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.72f, seg.Cell.Z + 0.5f)
                    : (direction.IsVertical()
                        ? new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + (seg.Kind == TransportSegmentKind.FreefallDrop ? 0.55f : 0.98f), seg.Cell.Z + 0.5f)
                        : new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + (seg.Kind == TransportSegmentKind.SplitterOrMerger ? 0.98f : 0.95f), seg.Cell.Z + 0.5f));
                if (seg.OutputIndex.HasValue)
                {
                    var (x, y, z) = direction.ToUnitVector();
                    pos += new Vector3(x, y, z) * 0.18f;
                }

                _arrowsMultiMesh.Multimesh.SetInstanceTransform(index, new Transform3D(basis, pos));
                var arrowColor = seg.Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc
                    ? new Color(0.85f, 1.0f, 1.0f) : new Color(0.08f, 0.10f, 0.15f);
                if (TryGetPieceColor(seg, catalog, out var customColor))
                {
                    var linear = customColor.SrgbToLinear();
                    float luminance = 0.2126f * linear.R + 0.7152f * linear.G + 0.0722f * linear.B;
                    arrowColor = luminance < 0.179f ? Colors.White : Colors.Black;
                }
                _arrowsMultiMesh.Multimesh.SetInstanceColor(index, arrowColor);
            }
        }
        else
        {
            _arrowsMultiMesh.Multimesh.InstanceCount = 0;
        }

        var ghostInstances = new List<(Transform3D Transform, Color Color)>(xraySegs.Count);
        for (int i = 0; i < xraySegs.Count; i++)
        {
            var seg = xraySegs[i];
            var (center, scale) = GetRouteSegmentTransform(seg);
            AddPaintedSegment(ghostInstances, seg, center, scale, 0.14f);
        }
        _xrayRoutesMultiMesh.Multimesh.InstanceCount = ghostInstances.Count;
        VoxelPaintMesh.Write(_xrayRoutesMultiMesh.Multimesh, ghostInstances);

        void AddPaintedSegment(List<(Transform3D Transform, Color Color)> instances, TransportCell seg, Vector3 center, Vector3 size, float alpha)
        {
            var color = ColorForRouteSegment(seg, catalog);
            instances.Add((new Transform3D(Basis.Identity.Scaled(size), center), new Color(color.R, color.G, color.B, alpha)));
            if (seg.PieceId is not { } id || catalog?.TransportPieces.GetValueOrDefault(id) is not { Paint.Count: > 0 } piece)
                return;

            var (local, turns) = LocatePaintCell(seg, piece);
            if (!paintByPiece.TryGetValue(id, out var byCell))
                paintByPiece[id] = byCell = piece.Paint.Where(entry => entry.Key.Face.HasValue).ToLookup(entry => entry.Key.Cell);
            VoxelPaintMesh.AddPatches(instances, byCell[local], center, size, PaintRotation(turns), alpha);
        }
    }

    private static Basis PaintRotation(int quarterTurns) => new(Vector3.Up, -quarterTurns * Mathf.Pi / 2);

    private static (GridCoord3D Cell, int Turns) LocatePaintCell(TransportCell seg, TransportPieceDef piece)
    {
        if (piece.IsTeleporter)
            return (piece.SweptLocalCells[0], 0);
        if (seg.PieceOrigin is not { } origin || seg.PieceHeading is not { } heading)
            return (piece.ExitLocalOffset, 0);
        // As peças verticais legadas projetam a geometria com a orientação Norte.
        if (heading.IsVertical()) heading = Direction3D.North;
        int turns = (int)heading - (int)Direction3D.East;
        return (TransportPieceDef.OrientOffset(seg.Cell - origin, Direction3D.East.RotateClockwiseY(-turns)), turns);
    }

    private static Color ColorForPlaceable(IPlaceable p, FactoryCatalog? catalog) => p switch
    {
        FixedAnchor fa => fa.Kind switch
        {
            FixedAnchorKind.SellZone    => new Color(0.14f, 0.78f, 0.42f),
            FixedAnchorKind.InputSource => new Color(0.16f, 0.56f, 0.92f),
            _                           => new Color(0.55f, 0.18f, 0.22f)
        },
        MachineInstance m => (catalog?.Machines.GetValueOrDefault(m.Definition.Id) ?? m.Definition).ColorHex is { } hex
            ? Color.FromHtml(hex) : ColorFromKey(m.Definition.Id),
        _ => ColorFromKey(p.InstanceId)
    };

    private static (Vector3 Center, Vector3 Scale) GetMachineTransform(BoundingBox3D b)
    {
        var scale = new Vector3(
            Mathf.Max(0.2f, b.Size.X - 0.08f),
            Mathf.Max(0.2f, b.Size.Y - 0.06f),
            Mathf.Max(0.2f, b.Size.Z - 0.08f));

        var center = new Vector3(
            b.Min.X + b.Size.X * 0.5f,
            b.Min.Y + b.Size.Y * 0.5f,
            b.Min.Z + b.Size.Z * 0.5f);

        return (center, scale);
    }

    private static (Vector3 Center, Vector3 Scale) GetRouteSegmentTransform(TransportCell seg) => seg.Kind switch
    {
        TransportSegmentKind.FreefallDrop => (
            new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.5f, seg.Cell.Z + 0.5f),
            new Vector3(0.28f, 0.96f, 0.28f)),
        TransportSegmentKind.TeleportJump => (
            new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.46f, seg.Cell.Z + 0.5f),
            new Vector3(0.90f, 0.90f, 0.90f)),
        TransportSegmentKind.BallisticArc => (
            new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.5f, seg.Cell.Z + 0.5f),
            new Vector3(0.36f, 0.36f, 0.36f)),
        TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown => (
            new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.47f, seg.Cell.Z + 0.5f),
            new Vector3(0.92f, 0.92f, 0.92f)),
        TransportSegmentKind.SplitterOrMerger => (
            new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.47f, seg.Cell.Z + 0.5f),
            new Vector3(0.94f, 0.92f, 0.94f)),
        _ => (
            new Vector3(seg.Cell.X + 0.5f, seg.Cell.Y + 0.46f, seg.Cell.Z + 0.5f),
            new Vector3(0.92f, 0.88f, 0.92f))
    };

    private static Basis BuildArrowBasis(Direction3D dir)
    {
        var flatNorth = new Basis(Vector3.Right, -Mathf.Pi * 0.5f);
        return dir switch
        {
            Direction3D.North => flatNorth,
            Direction3D.South => new Basis(Vector3.Up, Mathf.Pi) * flatNorth,
            Direction3D.East  => new Basis(Vector3.Up, -Mathf.Pi * 0.5f) * flatNorth,
            Direction3D.West  => new Basis(Vector3.Up, Mathf.Pi * 0.5f) * flatNorth,
            Direction3D.Up    => Basis.Identity,
            Direction3D.Down  => new Basis(Vector3.Right, Mathf.Pi),
            _                 => flatNorth
        };
    }

    private static Color ColorFromKey(string key)
    {
        unchecked
        {
            int hash = 23;
            foreach (char c in key.ToLowerInvariant()) hash = hash * 31 + c;
            return Color.FromHsv((Mathf.Abs(hash) % 360) / 360f, 0.58f, 0.82f);
        }
    }

    private static Color ColorForPort(PortDef port, FactoryCatalog? catalog)
    {
        if (!string.IsNullOrEmpty(port.CustomChannelId) && TryGetCustomChannelColor(port.CustomChannelId, catalog, out var customCol)) return customCol;
        return port.Channel switch
    {
        FlowChannel.Fluid  => new Color(0.15f, 0.65f, 1.0f),
        FlowChannel.Gas    => new Color(0.60f, 0.92f, 1.0f),
        FlowChannel.Energy => new Color(1.0f, 0.88f, 0.15f),
        FlowChannel.Signal => new Color(0.95f, 0.35f, 0.85f),
        _ => port.CapturesAirborne
            ? new Color(0.25f, 0.96f, 0.78f)
            : (port.Direction == PortDirection.Output ? new Color(1.0f, 0.52f, 0.14f) : new Color(0.18f, 0.86f, 0.45f))
        };
    }

    private static Color ColorForRouteSegment(TransportCell seg, FactoryCatalog? catalog)
    {
        if (TryGetPieceColor(seg, catalog, out var pieceColor)) return pieceColor;
        if (!string.IsNullOrEmpty(seg.CustomChannelId) && seg.Kind == TransportSegmentKind.BeltOrPipe && TryGetCustomChannelColor(seg.CustomChannelId, catalog, out var customCol)) return customCol;
        if (seg.Kind == TransportSegmentKind.FreefallDrop) return new Color(0.25f, 0.95f, 0.95f);
        if (seg.Kind == TransportSegmentKind.BallisticArc) return new Color(0.45f, 1.0f, 0.86f);
        if (seg.Kind == TransportSegmentKind.TeleportJump) return new Color(0.88f, 0.28f, 0.98f);
        if (seg.Kind == TransportSegmentKind.SplitterOrMerger) return new Color(0.95f, 0.95f, 0.98f);
        if (seg.Kind is TransportSegmentKind.RampOrLiftUp or TransportSegmentKind.RampOrLiftDown) return new Color(0.68f, 0.42f, 0.96f);

        return seg.Channel switch
        {
            FlowChannel.Fluid  => new Color(0.14f, 0.58f, 0.95f),
            FlowChannel.Gas    => new Color(0.55f, 0.88f, 0.98f),
            FlowChannel.Energy => new Color(0.98f, 0.84f, 0.18f),
            FlowChannel.Signal => new Color(0.92f, 0.32f, 0.78f),
            _                  => new Color(0.88f, 0.68f, 0.20f)
        };
    }

    private static bool TryGetPieceColor(TransportCell seg, FactoryCatalog? catalog, out Color color)
    {
        if (seg.Kind != TransportSegmentKind.MachineBypass && seg.PieceId is { } id &&
            catalog?.TransportPieces.GetValueOrDefault(id) is { } piece)
        {
            if (piece.Paint.Count > 0 && piece.Paint.TryGetValue(new PaintTarget(LocatePaintCell(seg, piece).Cell), out var paint))
            {
                color = Color.FromHtml(paint);
                return true;
            }
            if (piece.ColorHex is { } hex)
            {
                color = Color.FromHtml(hex);
                return true;
            }
        }
        color = default;
        return false;
    }

    private static float? RayIntersectsAabb(Vector3 origin, Vector3 dir, Vector3 min, Vector3 max)
    {
        float tMin = 0f;
        float tMax = 1_000_000f;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = origin[axis];
            float d = dir[axis];

            if (Mathf.Abs(d) < 1e-6f)
            {
                if (o < min[axis] || o > max[axis]) return null;
            }
            else
            {
                float invD = 1f / d;
                float t1 = (min[axis] - o) * invD;
                float t2 = (max[axis] - o) * invD;
                if (t1 > t2) (t1, t2) = (t2, t1);

                tMin = Mathf.Max(tMin, t1);
                tMax = Mathf.Min(tMax, t2);
                if (tMin > tMax) return null;
            }
        }

        return tMin;
    }
    private void RenderBlockedRegions(BuildSpace space)
    {
        var list = space.BlockedRegions;
        _blockedRegionsMm.Visible = list.Count > 0;
        _blockedRegionsMm.Multimesh.InstanceCount = list.Count;
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            var center = new Vector3(b.Min.X + b.Size.X * 0.5f, b.Min.Y + b.Size.Y * 0.5f, b.Min.Z + b.Size.Z * 0.5f);
            var scale = new Vector3(Mathf.Max(0.1f, b.Size.X), Mathf.Max(0.1f, b.Size.Y), Mathf.Max(0.1f, b.Size.Z));
            _blockedRegionsMm.Multimesh.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(scale), center));
            _blockedRegionsMm.Multimesh.SetInstanceColor(i, new Color(0.88f, 0.18f, 0.22f, 0.24f));
        }
    }

    private static bool TryGetCustomChannelColor(string channelId, FactoryCatalog? catalog, out Color color)
    {
        color = Colors.White;
        if (catalog is null || !catalog.TryGetChannel(channelId, out var ch)) return false;
        var hex = ch.ColorHex.TrimStart('#');
        if (hex.Length < 6) return false;
        if (int.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out int r) &&
            int.TryParse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out int g) &&
            int.TryParse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out int b))
        {
            color = new Color(r / 255f, g / 255f, b / 255f);
            return true;
        }
        return false;
    }
    private void RenderPlatforms(BuildSpace space, ViewportRenderSettings settings)
    {
        var visible = new List<(PlatformFloor Plat, VisibilityKind Vis)>();
        foreach (var p in space.Platforms)
        {
            var vis = ClassifyCellVisibility(p.FloorY, settings);
            if (vis != VisibilityKind.Hidden)
                visible.Add((p, vis));
        }

        _platformsMm.Multimesh.InstanceCount = visible.Count;
        for (int i = 0; i < visible.Count; i++)
        {
            var (p, vis) = visible[i];
            var center = new Vector3(p.MinX + p.SizeX * 0.5f, p.FloorY - 0.04f, p.MinZ + p.SizeZ * 0.5f);
            var scale = new Vector3(p.SizeX, 0.08f, p.SizeZ);
            _platformsMm.Multimesh.SetInstanceTransform(i, new Transform3D(Basis.Identity.Scaled(scale), center));
            float alpha = vis == VisibilityKind.Focused ? 0.58f : 0.16f;
            _platformsMm.Multimesh.SetInstanceColor(i, new Color(0.32f, 0.56f, 0.82f, alpha));
        }
    }
}
