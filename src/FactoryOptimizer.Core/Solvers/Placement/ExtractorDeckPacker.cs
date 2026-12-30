using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>Pose calculada para uma máquina extratora dentro de uma cobertura de decks.</summary>
internal readonly record struct ExtractorSlot(GridCoord3D Origin, int Rotation, int DeckIndex);

/// <summary>
/// Grupo coeso de extratoras que compartilham a mesma esteira coletora reta em um deck.
/// Todos os campos são calculados a partir das dimensões reais do catálogo e do terreno.
/// </summary>
internal sealed record ExtractorBayGroup(
    int RegionIndex,
    int DeckIndex,
    bool IsStaggeredPerimeter,
    bool BeltAxisAlongX,
    int BeltFixedCoord,
    int BeltRangeMin,
    int BeltRangeMax,
    int BeltY,
    Direction3D BeltFlowHeading,
    int BeltWidth,
    IReadOnlyList<ExtractorSlot> Slots);

/// <summary>Plano completo de empacotamento de extratoras em múltiplos decks.</summary>
internal sealed record ExtractorCanopyPlan(
    IReadOnlyList<ExtractorBayGroup> Groups,
    int TotalCapacity);

/// <summary>
/// Empacotador geométrico genérico de extratoras em múltiplos decks 3D, reutilizável em terrenos
/// retangulares e multi-região (ex.: plots em L). Avalia ambas as orientações de baía (eixo X e Z)
/// e suporta faixas perimetrais escalonadas com queda de 1 bloco quando permitido pelas regras físicas.
/// </summary>
internal static class ExtractorDeckPacker
{
    public static ExtractorCanopyPlan Pack(
        BuildSpace space,
        MachineDef extDef,
        TransportPieceDef flatBelt,
        int deck1Y,
        int deckCount,
        bool allowDropOne,
        int? perimeterDeck1Y = null,
        IReadOnlySet<GridCoord3D>? blockedCells = null)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(extDef);
        ArgumentNullException.ThrowIfNull(flatBelt);

        if (deckCount < 1)
            return new ExtractorCanopyPlan([], 0);

        int beltW = SpanAlong(flatBelt.SweptLocalCells, axisX: false);
        if (beltW < 1) beltW = 1;

        var outPort = extDef.Ports.FirstOrDefault(p => p.Direction != PortDirection.Input);
        if (outPort is null)
            return new ExtractorCanopyPlan([], 0);

        var regions = SidePickupBusPlacer.DecomposeIntoDisjointBoxes(space);
        var allGroups = new List<ExtractorBayGroup>();
        var occupied = new HashSet<GridCoord3D>();
        if (blockedCells is not null)
            occupied.UnionWith(blockedCells);

        for (int ri = 0; ri < regions.Count; ri++)
        {
            var box = regions[ri];
            var planX = PackBox(space, box, ri, extDef, outPort, beltW, deck1Y, deckCount, allowDropOne, perimeterDeck1Y, axisAlongX: false, occupied);
            var planZ = PackBox(space, box, ri, extDef, outPort, beltW, deck1Y, deckCount, allowDropOne, perimeterDeck1Y, axisAlongX: true, occupied);

            var chosen = planX.TotalCapacity > planZ.TotalCapacity
                ? planX
                : planZ.TotalCapacity > planX.TotalCapacity
                    ? planZ
                    : (planX.Groups.Count <= planZ.Groups.Count ? planX : planZ);

            allGroups.AddRange(chosen.Groups);
            foreach (var g in chosen.Groups)
                foreach (var slot in g.Slots)
                    AddBoxCells(occupied, slot.Origin, GridTransform.RotateSizeY(extDef.Size, slot.Rotation));
        }

        int total = allGroups.Sum(g => g.Slots.Count);
        return new ExtractorCanopyPlan(allGroups, total);
    }

    private static ExtractorCanopyPlan PackBox(
        BuildSpace space,
        BoundingBox3D box,
        int regionIndex,
        MachineDef extDef,
        PortDef outPort,
        int beltW,
        int deck1Y,
        int deckCount,
        bool allowDropOne,
        int? perimeterDeck1Y,
        bool axisAlongX,
        HashSet<GridCoord3D> alreadyOccupied)
    {
        // Quando axisAlongX == false, as esteiras coletoras correm em Z e as baías avançam em X.
        // Quando axisAlongX == true, as esteiras coletoras correm em X e as baías avançam em Z.
        var dirPos = axisAlongX ? Direction3D.South : Direction3D.East;
        var dirNeg = axisAlongX ? Direction3D.North : Direction3D.West;
        var beltFlowHeading = axisAlongX ? Direction3D.East : Direction3D.South;

        int? rotFacePos = FindRotationForWorldFace(outPort.Face, dirPos);
        int? rotFaceNeg = FindRotationForWorldFace(outPort.Face, dirNeg);
        if (rotFacePos is null || rotFaceNeg is null)
            return new ExtractorCanopyPlan([], 0);

        var sizePos = GridTransform.RotateSizeY(extDef.Size, rotFacePos.Value);
        var sizeNeg = GridTransform.RotateSizeY(extDef.Size, rotFaceNeg.Value);
        if (sizePos != sizeNeg)
            return new ExtractorCanopyPlan([], 0);

        int extCross = axisAlongX ? sizePos.Z : sizePos.X;
        int extAlong = axisAlongX ? sizePos.X : sizePos.Z;
        int extH = sizePos.Y;

        int crossMin = axisAlongX ? box.Min.Z : box.Min.X;
        int crossMax = axisAlongX ? box.MaxExclusive.Z : box.MaxExclusive.X;
        int alongMin = axisAlongX ? box.Min.X : box.Min.Z;
        int alongMax = axisAlongX ? box.MaxExclusive.X : box.MaxExclusive.Z;

        int crossSpan = crossMax - crossMin;
        int alongSpan = alongMax - alongMin;
        int rowsAlong = alongSpan / extAlong;
        if (rowsAlong < 1 || crossSpan < extCross + 1)
            return new ExtractorCanopyPlan([], 0);

        int bayWidth = 2 * extCross + beltW;
        int fullBays = crossSpan / bayWidth;
        int rem = crossSpan - fullBays * bayWidth;

        var localOccupied = new HashSet<GridCoord3D>(alreadyOccupied);
        var groups = new List<ExtractorBayGroup>();

        for (int deck = 0; deck < deckCount; deck++)
        {
            int deckY = deck1Y + deck * extH;
            if (deckY + extH > box.MaxExclusive.Y) break;

            // Baías duplas completas: duas fileiras frente a frente alimentando uma esteira central.
            for (int b = 0; b < fullBays; b++)
            {
                int bayStart = crossMin + b * bayWidth;
                int beltFixed = bayStart + extCross;
                var slots = new List<ExtractorSlot>();

                for (int r = 0; r < rowsAlong; r++)
                {
                    int alongPos = alongMin + r * extAlong;
                    TryPlaceSlot(space, extDef, sizePos, deckY, deck, axisAlongX, bayStart, alongPos, rotFacePos.Value, localOccupied, slots);
                    TryPlaceSlot(space, extDef, sizePos, deckY, deck, axisAlongX, bayStart + extCross + beltW, alongPos, rotFaceNeg.Value, localOccupied, slots);
                }

                if (slots.Count > 0)
                {
                    groups.Add(new ExtractorBayGroup(
                        regionIndex,
                        deck,
                        IsStaggeredPerimeter: false,
                        BeltAxisAlongX: axisAlongX,
                        BeltFixedCoord: beltFixed,
                        BeltRangeMin: alongMin,
                        BeltRangeMax: alongMin + rowsAlong * extAlong - 1,
                        BeltY: deckY,
                        BeltFlowHeading: beltFlowHeading,
                        BeltWidth: beltW,
                        Slots: slots));
                }
            }

            // Faixa perimetral remanescente.
            int remStart = crossMin + fullBays * bayWidth;
            if (rem >= extCross + beltW)
            {
                var slots = new List<ExtractorSlot>();
                for (int r = 0; r < rowsAlong; r++)
                {
                    int alongPos = alongMin + r * extAlong;
                    TryPlaceSlot(space, extDef, sizePos, deckY, deck, axisAlongX, remStart, alongPos, rotFacePos.Value, localOccupied, slots);
                }

                if (slots.Count > 0)
                {
                    groups.Add(new ExtractorBayGroup(
                        regionIndex,
                        deck,
                        IsStaggeredPerimeter: false,
                        BeltAxisAlongX: axisAlongX,
                        BeltFixedCoord: remStart + extCross,
                        BeltRangeMin: alongMin,
                        BeltRangeMax: alongMin + rowsAlong * extAlong - 1,
                        BeltY: deckY,
                        BeltFlowHeading: beltFlowHeading,
                        BeltWidth: beltW,
                        Slots: slots));
                }
            }
            else if (allowDropOne && fullBays >= 1 && rem >= extCross + 1 && perimeterDeck1Y is { } pBaseY)
            {
                // Faixa escalonada perimetral: solta dy=1 voltada para a última baía dupla.
                int perimY = deck == 0 ? pBaseY : deckY;
                int beltY = perimY - 1;
                if (beltY < box.Min.Y || perimY + extH > box.MaxExclusive.Y)
                    continue;
                // Evita sobrepor o topo do deck 0 perimetral com a base do deck 1.
                if (deck == 0 && deckCount >= 2 && pBaseY + extH > deck1Y + extH)
                    continue;

                int machineCross = crossMax - extCross;
                int beltFixed = deck == 0
                    ? machineCross - beltW
                    : machineCross - 1;
                if (beltFixed < crossMin || beltFixed + beltW > crossMax)
                    continue;

                // Valida que a faixa da esteira coletora escalonada não colide com máquinas já existentes (fora da própria baía).
                bool beltBlocked = false;
                for (int a = alongMin; a < alongMin + rowsAlong * extAlong && !beltBlocked; a++)
                    for (int w = 0; w < beltW && !beltBlocked; w++)
                    {
                        var c = axisAlongX
                            ? new GridCoord3D(a, beltY, beltFixed + w)
                            : new GridCoord3D(beltFixed + w, beltY, a);
                        if (!space.Contains(c) || space.IsCellOccupiedByAnchor(c) || localOccupied.Contains(c))
                            beltBlocked = true;
                    }
                if (beltBlocked) continue;

                var slots = new List<ExtractorSlot>();
                for (int r = 0; r < rowsAlong; r++)
                {
                    int alongPos = alongMin + r * extAlong;
                    TryPlaceSlot(space, extDef, sizePos, perimY, deck, axisAlongX, machineCross, alongPos, rotFaceNeg.Value, localOccupied, slots);
                }

                if (slots.Count > 0)
                {
                    groups.Add(new ExtractorBayGroup(
                        regionIndex,
                        deck,
                        IsStaggeredPerimeter: true,
                        BeltAxisAlongX: axisAlongX,
                        BeltFixedCoord: beltFixed,
                        BeltRangeMin: alongMin,
                        BeltRangeMax: alongMin + rowsAlong * extAlong - 1,
                        BeltY: beltY,
                        BeltFlowHeading: beltFlowHeading,
                        BeltWidth: beltW,
                        Slots: slots));
                }
            }
        }

        int total = groups.Sum(g => g.Slots.Count);
        return new ExtractorCanopyPlan(groups, total);
    }

    private static void TryPlaceSlot(
        BuildSpace space,
        MachineDef extDef,
        GridCoord3D size,
        int y,
        int deck,
        bool axisAlongX,
        int crossCoord,
        int alongCoord,
        int rotation,
        HashSet<GridCoord3D> occupied,
        List<ExtractorSlot> slots)
    {
        var origin = axisAlongX
            ? new GridCoord3D(alongCoord, y, crossCoord)
            : new GridCoord3D(crossCoord, y, alongCoord);
        var bounds = new BoundingBox3D(origin, size);
        if (!space.Contains(bounds) || space.IntersectsAnyAnchor(bounds))
            return;

        for (int py = bounds.Min.Y; py < bounds.MaxExclusive.Y; py++)
            for (int pz = bounds.Min.Z; pz < bounds.MaxExclusive.Z; pz++)
                for (int px = bounds.Min.X; px < bounds.MaxExclusive.X; px++)
                    if (occupied.Contains(new GridCoord3D(px, py, pz)))
                        return;

        AddBoxCells(occupied, origin, size);
        slots.Add(new ExtractorSlot(origin, rotation, deck));
    }

    private static void AddBoxCells(HashSet<GridCoord3D> set, GridCoord3D origin, GridCoord3D size)
    {
        for (int y = origin.Y; y < origin.Y + size.Y; y++)
            for (int z = origin.Z; z < origin.Z + size.Z; z++)
                for (int x = origin.X; x < origin.X + size.X; x++)
                    set.Add(new GridCoord3D(x, y, z));
    }

    private static int? FindRotationForWorldFace(Direction3D localFace, Direction3D desiredWorldFace)
    {
        for (int rot = 0; rot < 4; rot++)
            if (localFace.RotateClockwiseY(rot) == desiredWorldFace)
                return rot;
        return null;
    }

    private static int SpanAlong(IReadOnlyList<GridCoord3D> cells, bool axisX) =>
        axisX
            ? cells.Max(c => c.X) - cells.Min(c => c.X) + 1
            : cells.Max(c => c.Z) - cells.Min(c => c.Z) + 1;
}
