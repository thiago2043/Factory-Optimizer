using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

public sealed record TransportBomEntry(
    string PieceId,
    string DisplayName,
    int Quantity,
    int TotalObjects);

/// <summary>
/// Lista de Materiais (BOM) de Transporte e Estrutura calculada sobre o layout físico real.
/// Contabiliza esteiras curtas/longas, rampas, teleporters pareados, splitters/filtros e plataformas 3D.
/// </summary>
public sealed class TransportBillOfMaterials
{
    public IReadOnlyList<TransportBomEntry> Pieces { get; }
    public int PlatformCount { get; }
    public int TeleportPairCount { get; }
    public int SplitterMergerCount { get; }
    public int FilterSplitterCount { get; }
    public IReadOnlyDictionary<string, double> TotalBuildCosts { get; }

    public TransportBillOfMaterials(
        IReadOnlyList<TransportBomEntry> pieces,
        int platformCount,
        int teleportPairCount,
        int splitterMergerCount,
        int filterSplitterCount,
        IReadOnlyDictionary<string, double> totalBuildCosts)
    {
        Pieces = pieces;
        PlatformCount = platformCount;
        TeleportPairCount = teleportPairCount;
        SplitterMergerCount = splitterMergerCount;
        FilterSplitterCount = filterSplitterCount;
        TotalBuildCosts = totalBuildCosts;
    }

    public static TransportBillOfMaterials Compute(FactoryLayout layout, FactoryCatalog? catalog = null,
        IReadOnlyList<TransportPieceDef>? transportPieces = null, IReadOnlyDictionary<string, int>? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var definitions = transportPieces?.ToDictionary(piece => piece.Id, StringComparer.OrdinalIgnoreCase) ?? catalog?.TransportPieces;

        var cellCountsByPiece = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var visitedCells = new HashSet<GridCoord3D>();
        int teleportPairs = 0;
        int splitters = 0;
        int filters = 0;

        var segments = layout.Routes.Values.SelectMany(route => route.Cells).Where(cell => cell.Kind != TransportSegmentKind.MachineBypass);
        bool exactPieces = segments.All(cell => cell.PieceObjectCount.HasValue);
        if (exactPieces)
        {
            var pieces = segments.Where(c => c.PieceId is not null && c.PieceOrigin.HasValue)
                .DistinctBy(c => (c.PieceId, c.PieceOrigin, c.PieceHeading));
            foreach (var piece in pieces)
            {
                string id = piece.PieceId!;
                cellCountsByPiece[id] = cellCountsByPiece.GetValueOrDefault(id) + 1;
                if (piece.Kind == TransportSegmentKind.TeleportJump) teleportPairs++;
                if (piece.Kind == TransportSegmentKind.SplitterOrMerger)
                {
                    if (definitions?.GetValueOrDefault(id)?.IsFilter == true) filters++;
                    else splitters++;
                }
            }
        }
        else
        {
            foreach (var route in layout.Routes.Values)
            {
                teleportPairs += route.TeleportCount;
                foreach (var seg in route.Cells)
                {
                    if (seg.Kind == TransportSegmentKind.MachineBypass) continue;
                    if (!visitedCells.Add(seg.Cell)) continue;
                    string key = string.IsNullOrEmpty(seg.PieceId) ? seg.Kind.ToString().ToLowerInvariant() : seg.PieceId;
                    cellCountsByPiece[key] = cellCountsByPiece.GetValueOrDefault(key) + 1;
                }
            }

            foreach (var (_, routeIds) in layout.EnumerateRouteOccupancy())
            {
                if (routeIds.Count <= 1) continue;
                var distinctItems = routeIds
                    .Where(layout.Routes.ContainsKey)
                    .Select(id => layout.Routes[id].ItemId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();

                if (distinctItems > 1) filters++;
                else splitters++;
            }
        }

        var entries = new List<TransportBomEntry>();
        var totalCosts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var owned = inventory is null ? null : new Dictionary<string, int>(inventory, StringComparer.OrdinalIgnoreCase);
        void AddCost(string id, IReadOnlyDictionary<string, double> map, int qty)
        {
            id = TagSet.NormalizeId(id);
            if (owned is not null && owned.TryGetValue(id, out int available) && catalog?.Machines.ContainsKey(id) != true)
            {
                int used = System.Math.Min(qty, available);
                owned[id] -= used;
                qty -= used;
            }
            foreach (var (res, amount) in map)
                totalCosts[res] = totalCosts.GetValueOrDefault(res) + amount * qty;
        }

        foreach (var (pieceId, cellCount) in cellCountsByPiece.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (definitions is not null && definitions.TryGetValue(pieceId, out var def))
            {
                int qty = exactPieces ? cellCount : def.IsTeleporter
                    ? System.Math.Max(1, (int)System.Math.Ceiling(cellCount / 2.0))
                    : System.Math.Max(1, (int)System.Math.Ceiling((double)cellCount / System.Math.Max(1, def.SweptLocalCells.Count)));

                entries.Add(new TransportBomEntry(def.Id, def.DisplayName, qty, qty * def.ObjectCount));
                AddCost(def.Id, def.BuildCost, qty);
            }
            else
            {
                entries.Add(new TransportBomEntry(pieceId, pieceId, cellCount, cellCount));
            }
        }

        if (!exactPieces && splitters > 0)
        {
            var spDef = definitions?.Values.FirstOrDefault(p => (p.IsSplitter || p.IsMerger) && !p.IsFilter);
            if (spDef is not null)
            {
                entries.Add(new TransportBomEntry(spDef.Id, spDef.DisplayName, splitters, splitters * spDef.ObjectCount));
                AddCost(spDef.Id, spDef.BuildCost, splitters);
            }
        }

        if (!exactPieces && filters > 0)
        {
            var fltDef = definitions?.Values.FirstOrDefault(p => p.IsFilter);
            if (fltDef is not null)
            {
                entries.Add(new TransportBomEntry(fltDef.Id, fltDef.DisplayName, filters, filters * fltDef.ObjectCount));
                AddCost(fltDef.Id, fltDef.BuildCost, filters);
            }
        }

        int platformObjects = 0;
        foreach (var plat in layout.Space.Platforms)
        {
            platformObjects += plat.ObjectCount;
            AddCost(plat.Id, plat.BuildCost, 1);
        }
        if (layout.Space.Platforms.Count > 0)
            entries.Add(new TransportBomEntry("platform_floor", "Plataforma 3D", layout.Space.Platforms.Count, platformObjects));

        foreach (var anchor in layout.Space.FixedAnchors.Where(anchor => anchor.PurchasePrice > 0))
        {
            AddCost(anchor.InstanceId, new Dictionary<string, double> { ["money"] = anchor.PurchasePrice }, 1);
            entries.Add(new TransportBomEntry(anchor.InstanceId, anchor.DisplayName, 1, 1));
        }

        return new TransportBillOfMaterials(entries, layout.Space.Platforms.Count, teleportPairs, splitters, filters, totalCosts);
    }
}
