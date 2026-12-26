using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Layout;

public sealed class FactoryLayout
{
    private readonly Dictionary<string, IPlaceable> _placeables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TransportRoute> _routes = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<GridCoord3D, List<string>> _placeableIndex = new();
    private readonly Dictionary<GridCoord3D, List<string>> _routeIndex = new();
    private readonly Dictionary<string, List<GridCoord3D>> _indexedVoxels = new(StringComparer.OrdinalIgnoreCase);

    public BuildSpace Space { get; private set; }
    public void UpdateSpace(BuildSpace space) => Space = space ?? throw new ArgumentNullException(nameof(space));
    public BoundingBox3D BuildArea => Space.OverallBounds;
    public GameRuleset Ruleset { get; }
    public PhysicsConfig Physics { get; set; }

    public IReadOnlyDictionary<string, IPlaceable> Placeables => _placeables;
    public IReadOnlyDictionary<string, TransportRoute> Routes => _routes;

    public int OccupiedPlaceableCells => _placeableIndex.Count;
    public int OccupiedRouteCells => _routeIndex.Count;

    public FactoryLayout(BoundingBox3D buildArea, GameRuleset ruleset, PhysicsConfig? physics = null)
        : this(BuildSpace.FromBox(buildArea), ruleset, physics)
    {
    }

    public FactoryLayout(BuildSpace space, GameRuleset ruleset, PhysicsConfig? physics = null)
    {
        Space = space ?? throw new ArgumentNullException(nameof(space));
        Ruleset = ruleset ?? throw new ArgumentNullException(nameof(ruleset));
        Physics = physics ?? PhysicsConfig.Default;
    }

    public void AddPlaceable(IPlaceable placeable)
    {
        ArgumentNullException.ThrowIfNull(placeable);
        if (_placeables.ContainsKey(placeable.InstanceId))
            throw new InvalidOperationException($"Já existe uma entidade com ID '{placeable.InstanceId}' neste layout.");

        _placeables[placeable.InstanceId] = placeable;
        IndexPlaceableVoxels(placeable);
    }

    public bool RemovePlaceable(string instanceId)
    {
        if (!_placeables.Remove(instanceId)) return false;
        UnindexPlaceableVoxels(instanceId);
        return true;
    }

    public void RefreshPlaceableIndex(string instanceId)
    {
        if (!_placeables.TryGetValue(instanceId, out var placeable))
            throw new KeyNotFoundException($"Entidade '{instanceId}' não encontrada no layout.");

        UnindexPlaceableVoxels(instanceId);
        IndexPlaceableVoxels(placeable);
    }

    public void SetRoute(TransportRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (_routes.ContainsKey(route.NetId))
            RemoveRoute(route.NetId);

        _routes[route.NetId] = route;
        foreach (var seg in route.Cells)
        {
            if (seg.Kind == TransportSegmentKind.MachineBypass) continue;
            if (!_routeIndex.TryGetValue(seg.Cell, out var list))
            {
                list = new List<string>(2);
                _routeIndex[seg.Cell] = list;
            }
            list.Add(route.NetId);
        }
    }

    internal void RefreshRouteEndpoints()
    {
        if (_routes.Count == 0) return;
        var currentPorts = _placeables.Values.SelectMany(entity => entity.GetExternalPorts())
            .Concat(Space.FixedAnchors.SelectMany(anchor => anchor.GetExternalPorts())).ToLookup(port => port.Key);
        foreach (var route in _routes.Values.ToArray())
        {
            var source = currentPorts[route.SourcePort.Key]
                .FirstOrDefault(port => port.Definition.Direction != PortDirection.Input, route.SourcePort);
            var target = currentPorts[route.TargetPort.Key]
                .FirstOrDefault(port => port.Definition.Direction != PortDirection.Output, route.TargetPort);
            if (source == route.SourcePort && target == route.TargetPort) continue;
            // A face continua no mesmo ponto. Somente os dados usados por esta ligação foram editados.
            _routes[route.NetId] = new TransportRoute(route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                source, target, route.Cells, route.TotalCost, route.IsDirectCoupling, route.CustomChannelId, route.PlacedObjectCount, route.Package);
        }
    }

    public bool RemoveRoute(string netId)
    {
        if (!_routes.Remove(netId, out var existing)) return false;
        foreach (var seg in existing.Cells)
        {
            if (_routeIndex.TryGetValue(seg.Cell, out var list))
            {
                list.Remove(netId);
                if (list.Count == 0) _routeIndex.Remove(seg.Cell);
            }
        }
        return true;
    }

    public void ClearRoutes()
    {
        _routes.Clear();
        _routeIndex.Clear();
    }

    /// <summary>Calcula o total de objetos construídos na plot (máquinas + peças de transporte deduplicadas).</summary>
    public int ComputeTotalPlacedObjects()
    {
        int machineObjects = 0;
        foreach (var plat in Space.Platforms) machineObjects += plat.ObjectCount;
        foreach (var p in _placeables.Values)
            machineObjects += p is MachineInstance m ? m.Definition.ObjectCount : 1;

        var segments = _routes.Values.SelectMany(route => route.Cells);
        if (segments.All(cell => cell.PieceObjectCount.HasValue))
            return machineObjects + TransportRoute.CountRegisteredObjects(segments);

        int rawTransportObjects = 0;
        int totalCellRefs = 0;
        foreach (var r in _routes.Values)
        {
            rawTransportObjects += r.PlacedObjectCount;
            totalCellRefs += r.Cells.Count;
        }

        if (rawTransportObjects == 0)
            return machineObjects;

        // Desconta duplicidade de objetos em troncos compartilhados (Splitters/Mergers/Sushi Belts)
        int effectiveTransportObjects = (totalCellRefs > _routeIndex.Count && totalCellRefs > 0)
            ? System.Math.Max(1, (int)System.Math.Round(rawTransportObjects * ((double)_routeIndex.Count / totalCellRefs)))
            : rawTransportObjects;

        return machineObjects + effectiveTransportObjects;
    }

    /// <summary>Calcula o número estimado de itens físicos vivos em trânsito sobre as esteiras (Lei de Little).</summary>
    public double ComputeEstimatedInTransitItems()
    {
        double speed = Physics.BeltSpeedCellsPerSecond > 1e-6 ? Physics.BeltSpeedCellsPerSecond : 4.0;
        double total = 0.0;
        foreach (var r in _routes.Values)
            total += r.EstimateInTransitItems(speed);
        return total;
    }

    public bool IsCellOccupiedByPlaceable(GridCoord3D cell) => _placeableIndex.ContainsKey(cell);
    public bool IsCellOccupiedByRoute(GridCoord3D cell) => _routeIndex.ContainsKey(cell);
    public bool IsCellOccupied(GridCoord3D cell) =>
        _placeableIndex.ContainsKey(cell) || _routeIndex.ContainsKey(cell) || Space.IsCellOccupiedByAnchor(cell);

    public IReadOnlyList<string> GetPlaceableIdsAt(GridCoord3D cell) =>
        _placeableIndex.TryGetValue(cell, out var list) ? list : Array.Empty<string>();

    public IReadOnlyList<string> GetRouteIdsAt(GridCoord3D cell) =>
        _routeIndex.TryGetValue(cell, out var list) ? list : Array.Empty<string>();

    public IEnumerable<KeyValuePair<GridCoord3D, IReadOnlyList<string>>> EnumeratePlaceableOccupancy()
    {
        foreach (var (cell, ids) in _placeableIndex)
            yield return new KeyValuePair<GridCoord3D, IReadOnlyList<string>>(cell, ids);
    }

    public IEnumerable<KeyValuePair<GridCoord3D, IReadOnlyList<string>>> EnumerateRouteOccupancy()
    {
        foreach (var (cell, ids) in _routeIndex)
            yield return new KeyValuePair<GridCoord3D, IReadOnlyList<string>>(cell, ids);
    }

    public BoundingBox3D? ComputeUsedBoundingBox()
    {
        BoundingBox3D? union = null;
        foreach (var placeable in _placeables.Values)
            union = union.HasValue ? union.Value.Union(placeable.Bounds) : placeable.Bounds;
        foreach (var anchor in Space.FixedAnchors)
            union = union.HasValue ? union.Value.Union(anchor.Bounds) : anchor.Bounds;
        foreach (var cell in _routeIndex.Keys)
        {
            var cellBox = new BoundingBox3D(cell, GridCoord3D.One);
            union = union.HasValue ? union.Value.Union(cellBox) : cellBox;
        }
        return union;
    }

    private void IndexPlaceableVoxels(IPlaceable placeable)
    {
        var voxels = placeable.GetOccupiedWorldVoxels().ToList();
        _indexedVoxels[placeable.InstanceId] = voxels;

        foreach (var cell in voxels)
        {
            if (!_placeableIndex.TryGetValue(cell, out var list))
            {
                list = new List<string>(1);
                _placeableIndex[cell] = list;
            }
            list.Add(placeable.InstanceId);
        }
    }

    private void UnindexPlaceableVoxels(string instanceId)
    {
        if (!_indexedVoxels.Remove(instanceId, out var oldVoxels))
            return;

        foreach (var cell in oldVoxels)
        {
            if (_placeableIndex.TryGetValue(cell, out var list))
            {
                list.Remove(instanceId);
                if (list.Count == 0) _placeableIndex.Remove(cell);
            }
        }
    }
}
