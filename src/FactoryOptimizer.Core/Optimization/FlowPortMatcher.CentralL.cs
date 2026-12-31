using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public static partial class FlowPortMatcher
{
    private struct CentralLChainCursor
    {
        public List<(int OutIdx, WorldPort Port)> Candidates;
        public int PrevStartCellIdx;
        public int PrevEndCellIdx;

        public static CentralLChainCursor FromPort(WorldPort port, int outIdx = -1) => new()
        {
            Candidates = [(outIdx, port)],
            PrevStartCellIdx = -1,
            PrevEndCellIdx = -1
        };

        public static CentralLChainCursor FromAirLanding(GridCoord3D nextCell, Direction3D incomingTravelDir)
        {
            var face = incomingTravelDir;
            var worldCell = nextCell.Step(face.Opposite());
            var dummyPort = new WorldPort(
                new PortDef("air", worldCell, face, PortDirection.Output, FlowChannel.Solid),
                worldCell, face);
            return FromPort(dummyPort, outIdx: -1);
        }
    }

    /// <summary>
    /// Constrói deterministicamente todas as rotas do barramento centralizado em L (<c>central_l</c>):
    /// 35 vendas (7 diretas + 28 em esteiras compartilhadas), 1 ou 2 acoplamentos empilhados (variantes 1+2 e 2+2),
    /// 2 troncos empilhados terminando na mesma consumidora, 68 retiradas laterais e 180 extratoras
    /// puras (90+90) pré-empilhadas em 15 empilhadores sem mistura de volumes nem rampas de descida.
    /// </summary>
    private static FactoryLayout? TryRouteCentralLBus(
        FactoryCatalog catalog,
        ProductionPlan plan,
        PlacementResult placement,
        RoutingOptions options,
        SidePickupBusPlan busPlan,
        CentralLBusSpec spec)
    {
        var registered = options.TransportPieces ?? [];
        var current = placement.Layout;
        var candidate = new FactoryLayout(current.Space, current.Ruleset, current.Physics);
        foreach (var entity in current.Placeables.Values) candidate.AddPlaceable(entity);

        string outItemId = spec.RecA.Outputs.Keys.Single();
        var outItemDef = catalog.Items.GetValueOrDefault(outItemId);
        var outChannel = outItemDef?.Channel ?? FlowChannel.Solid;

        FlowChannel ResolveChannel(string itemId) =>
            catalog.Items.TryGetValue(itemId, out var def) ? def.Channel : FlowChannel.Solid;

        var (belt1, belt3, rampUp, stackPacer, tap) = spec.Transport;
        int stackSize = stackPacer.StackSize;
        var lockedCells = new HashSet<GridCoord3D>();

        bool TryFindOrigin(TransportPieceDef piece, Direction3D heading, BoundingBox3D targetBox, out GridCoord3D origin)
        {
            origin = default;
            var sampleWorld = piece.ProjectSweptCells(GridCoord3D.Zero, heading);
            var minSample = new GridCoord3D(
                sampleWorld.Min(c => c.X), sampleWorld.Min(c => c.Y), sampleWorld.Min(c => c.Z));
            var sizeSample = new GridCoord3D(
                sampleWorld.Max(c => c.X) - minSample.X + 1,
                sampleWorld.Max(c => c.Y) - minSample.Y + 1,
                sampleWorld.Max(c => c.Z) - minSample.Z + 1);
            if (sizeSample != targetBox.Size) return false;
            origin = targetBox.Min - minSample;
            return piece.ProjectSweptCells(origin, heading).All(targetBox.Contains);
        }

        void PatchPrevExit(List<TransportCell> cells, ref CentralLChainCursor cursor, int outIdx)
        {
            if (cursor.PrevStartCellIdx < 0 || outIdx < 0 || cursor.Candidates[0].OutIdx == outIdx) return;
            for (int k = cursor.PrevStartCellIdx; k < cursor.PrevEndCellIdx; k++)
                cells[k] = cells[k] with { OutputIndex = outIdx };
        }

        bool TrySelectMatchingExit(
            List<TransportCell> cells, ref CentralLChainCursor cursor,
            Func<WorldPort, bool> predicate, out WorldPort matched)
        {
            foreach (var (outIdx, port) in cursor.Candidates)
            {
                if (!predicate(port)) continue;
                PatchPrevExit(cells, ref cursor, outIdx);
                matched = port;
                return true;
            }
            matched = default;
            return false;
        }

        // Adiciona peça resolvendo automaticamente qual saída ordenada da peça anterior alcança a entrada atual.
        bool AddPiece(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, TransportPieceDef piece, Direction3D heading,
            BoundingBox3D box, int unitsPerVol, bool allowShared, string? logCtx = null)
        {
            if (!TryFindOrigin(piece, heading, box, out var origin))
            {
                OptimizationRunContext.Log($"CENTRAL_L bad box {logCtx} piece={piece.Id} h={heading} box={box}");
                return false;
            }

            (int OutIdx, WorldPort Port)? matchedPrev = null;
            foreach (var cand in cursor.Candidates)
            {
                if (piece.AcceptsInputAt(origin, heading, cand.Port.ExternalNeighborCell,
                        cand.Port.WorldFace.Opposite(), requireBelt: false))
                {
                    matchedPrev = cand;
                    break;
                }
            }
            if (matchedPrev is not { } chosen)
            {
                var candsDesc = string.Join(",", cursor.Candidates.Select(c => $"{c.Port.ExternalNeighborCell}({c.Port.WorldFace})"));
                OptimizationRunContext.Log($"CENTRAL_L bad entry {logCtx} piece={piece.Id} h={heading} orig={origin} cands=[{candsDesc}]");
                return false;
            }

            var swept = piece.ProjectSweptCells(origin, heading);
            foreach (var c in swept)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || (!allowShared && (lockedCells.Contains(c) || own.Contains(c))))
                {
                    OptimizationRunContext.Log($"CENTRAL_L blocked {logCtx} piece={piece.Id} h={heading} bad={c} box={box}");
                    return false;
                }
            }

            PatchPrevExit(cells, ref cursor, chosen.OutIdx);

            var orderedOutIndices = TransportTopology.OrderTransportOutputs(candidate, piece, heading).ToArray();
            int primaryOutIdx = orderedOutIndices[0];
            var primaryOutDef = piece.Connections!.Outputs[primaryOutIdx];
            var anchorWorldCell = origin + TransportPieceDef.OrientOffset(primaryOutDef.Cell, heading);
            var entryCell = chosen.Port.ExternalNeighborCell;
            var entryDir = chosen.Port.WorldFace;
            var primaryWorldFace = TransportPieceDef.OrientFace(primaryOutDef.Face, heading);

            int startIdx = cells.Count;
            foreach (var c in swept.OrderBy(c => c == anchorWorldCell))
            {
                cells.Add(new TransportCell(c, entryDir, primaryWorldFace, piece.Channel, piece.SegmentKind,
                    piece.Id, piece.CustomChannelId, origin, piece.ObjectCount, heading, primaryOutIdx,
                    entryCell, entryDir, UnitsPerVolume: unitsPerVol));
                own.Add(c);
            }
            cost += piece.RoutingCost;

            var nextCands = new List<(int OutIdx, WorldPort Port)>(orderedOutIndices.Length);
            foreach (int oi in orderedOutIndices)
            {
                var od = piece.Connections.Outputs[oi];
                var exitLocalCell = od.Cell + (od.ExitOffset ?? GridCoord3D.Zero);
                var exitWorldCell = origin + TransportPieceDef.OrientOffset(exitLocalCell, heading);
                var outWorldFace = TransportPieceDef.OrientFace(od.Face, heading);
                var wp = new WorldPort(new PortDef("out", exitLocalCell, od.Face, PortDirection.Output,
                    piece.Channel, customChannelId: piece.CustomChannelId), exitWorldCell, outWorldFace);
                nextCands.Add((oi, wp));
            }

            cursor = new CentralLChainCursor
            {
                Candidates = nextCands,
                PrevStartCellIdx = startIdx,
                PrevEndCellIdx = cells.Count
            };
            return true;
        }

        bool AddAlignedFlatRun(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, int fullStart, int fullEnd, int joinCoord,
            bool alongX, int fixedOther, int y, Direction3D heading, int unitsPerVol,
            bool allowShared, string? logCtx = null, bool useOnlyBelt1 = false)
        {
            int stepDir = fullEnd >= fullStart ? 1 : -1;
            int cur = fullStart;
            int rem = System.Math.Abs(fullEnd - fullStart) + 1;
            var tiles = new List<(TransportPieceDef Piece, BoundingBox3D Box, int MinC, int MaxC)>();
            while (rem > 0)
            {
                bool use3 = !useOnlyBelt1 && rem >= 3;
                var piece = use3 ? belt3 : belt1;
                int len = use3 ? 3 : 1;
                int minC = stepDir > 0 ? cur : cur - len + 1;
                int maxC = minC + len - 1;
                var box = alongX
                    ? new BoundingBox3D(new GridCoord3D(minC, y, fixedOther), new GridCoord3D(len, 1, 2))
                    : new BoundingBox3D(new GridCoord3D(fixedOther, y, minC), new GridCoord3D(2, 1, len));
                tiles.Add((piece, box, minC, maxC));
                rem -= len;
                cur += stepDir * len;
            }
            int startIdx = tiles.FindIndex(t => joinCoord >= t.MinC && joinCoord <= t.MaxC);
            if (startIdx < 0)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad join {logCtx} join={joinCoord} span={fullStart}..{fullEnd}");
                return false;
            }
            for (int i = startIdx; i < tiles.Count; i++)
            {
                var tile = tiles[i];
                if (!AddPiece(cells, own, ref cost, ref cursor, tile.Piece, heading, tile.Box,
                        unitsPerVol, allowShared, logCtx))
                    return false;
            }
            return true;
        }

        bool AddFlatRun(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, int startC, int endC, bool alongX, int fixedOther, int y,
            Direction3D heading, int unitsPerVol, bool allowShared, string? logCtx = null, bool useOnlyBelt1 = false) =>
            AddAlignedFlatRun(cells, own, ref cost, ref cursor, startC, endC, startC, alongX, fixedOther, y,
                heading, unitsPerVol, allowShared, logCtx, useOnlyBelt1);

        bool AddFreefall(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, GridCoord3D startAir, int endY, FlowChannel channel,
            int unitsPerVol, bool allowShared, string? logCtx = null)
        {
            if (!TrySelectMatchingExit(cells, ref cursor, p => p.ExternalNeighborCell == startAir, out var matched))
            {
                var candsDesc = string.Join(",", cursor.Candidates.Select(c => $"{c.Port.ExternalNeighborCell}({c.Port.WorldFace})"));
                OptimizationRunContext.Log($"CENTRAL_L drop miss {logCtx} startAir={startAir} cands=[{candsDesc}]");
                return false;
            }
            for (int y = startAir.Y; y >= endY; y--)
            {
                var air = new GridCoord3D(startAir.X, y, startAir.Z);
                if (!candidate.Space.Contains(air) || candidate.IsCellOccupiedByPlaceable(air) ||
                    candidate.Space.IsCellOccupiedByAnchor(air) || (!allowShared && (lockedCells.Contains(air) || own.Contains(air))))
                {
                    OptimizationRunContext.Log($"CENTRAL_L blocked drop {logCtx} air={air}");
                    return false;
                }
                cells.Add(new TransportCell(air, y == startAir.Y ? matched.WorldFace : Direction3D.Down, Direction3D.Down,
                    channel, TransportSegmentKind.FreefallDrop, PieceId: null, UnitsPerVolume: unitsPerVol));
                own.Add(air);
            }
            cost += (startAir.Y - endY + 1) * 0.5;
            cursor = CentralLChainCursor.FromAirLanding(new GridCoord3D(startAir.X, endY - 1, startAir.Z), Direction3D.Down);
            return true;
        }

        void CommitRoute(TransportRoute route)
        {
            candidate.SetRoute(route);
            foreach (var c in route.Cells) lockedCells.Add(c.Cell);
        }

        WorldPort GetPrimaryOut(MachineInstance m)
        {
            var outs = m.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
            var ordered = TransportTopology.OrderMachineOutputs(candidate, m, outs).FirstOrDefault();
            return ordered.Definition is not null ? ordered : outs[0];
        }

        WorldPort? FindMachineInput(MachineInstance m, GridCoord3D cell, Direction3D face)
        {
            var match = m.GetExternalPorts().FirstOrDefault(p =>
                p.Definition.Direction != PortDirection.Output && p.WorldCell == cell && p.WorldFace == face);
            return match.Definition is not null ? match : null;
        }

        WorldPort? FindBufPortFromCursor(List<TransportCell> cells, ref CentralLChainCursor cursor, MachineInstance m, string itemId)
        {
            var rec = catalog.Recipes[m.AssignedRecipeIds[0]];
            var pos = rec.InputPositions.FirstOrDefault(p => string.Equals(p.ItemId, itemId, StringComparison.OrdinalIgnoreCase));
            if (pos is null) return null;
            var ports = m.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output &&
                            m.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == pos.BufferId)
                .ToArray();
            foreach (var (outIdx, exit) in cursor.Candidates)
            {
                var nb = exit.ExternalNeighborCell;
                var face = exit.WorldFace.Opposite();
                var direct = ports.FirstOrDefault(p => p.WorldCell == nb && p.WorldFace == face);
                if (direct.Definition is not null)
                {
                    PatchPrevExit(cells, ref cursor, outIdx);
                    return direct;
                }
                var vertical = ports
                    .Where(p => p.WorldFace == Direction3D.Up && p.WorldCell.X == nb.X && p.WorldCell.Z == nb.Z && p.WorldCell.Y < nb.Y)
                    .OrderByDescending(p => p.WorldCell.Y)
                    .FirstOrDefault();
                if (vertical.Definition is not null)
                {
                    PatchPrevExit(cells, ref cursor, outIdx);
                    return vertical;
                }
            }
            return null;
        }

        WorldPort? FindSellPortFromCursor(List<TransportCell> cells, ref CentralLChainCursor cursor, FixedAnchor sellAnchor)
        {
            var sellPorts = sellAnchor.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output).ToArray();
            foreach (var (outIdx, exit) in cursor.Candidates)
            {
                var nb = exit.ExternalNeighborCell;
                var face = exit.WorldFace.Opposite();
                var match = sellPorts.FirstOrDefault(p => p.WorldCell == nb && p.WorldFace == face);
                if (match.Definition is not null)
                {
                    PatchPrevExit(cells, ref cursor, outIdx);
                    return match;
                }
            }
            return null;
        }

        int ox = spec.Bar.Min.X;
        int oy = spec.Bar.Min.Y;
        int oz = spec.Bar.Min.Z;
        int d1 = oy + 4;
        int d2 = oy + 9;
        var D = Direction3D.Down;
        var N = Direction3D.North;
        var S = Direction3D.South;
        var E = Direction3D.East;
        var W = Direction3D.West;
        var U = Direction3D.Up;

        GridCoord3D G(int dx, int y, int dz) => new(ox + dx, y, oz + dz);
        BoundingBox3D B(int dx, int y, int dz, int sx, int sy, int sz) => new(G(dx, y, dz), new GridCoord3D(sx, sy, sz));

        static int C1Ax(int z) => z switch
        {
            2 or 3 => 11,
            40 or 41 => 12,
            37 or 38 or 43 or 44 => 10,
            36 or 39 or 42 or 45 => 11,
            >= 58 => 11,
            _ => (z % 6) switch { 4 or 5 => 11, 1 or 2 => 9, _ => 10 }
        };

        // Traça o corredor 1 em trechos retos Norte segundo C1Ax(z), usando a saída compatível da peça anterior.
        bool AddC1AxNorthRun(
            List<TransportCell> cs, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, int zStart, int zEnd, int y, int unitsPerVol, string logCtx)
        {
            int z = zStart;
            while (z >= zEnd)
            {
                int x = C1Ax(z);
                int z2 = z;
                while (z2 - 1 >= zEnd && C1Ax(z2 - 1) == x) z2--;
                if (!AddFlatRun(cs, own, ref cost, ref cursor, oz + z, oz + z2, false, ox + x, y, N,
                        unitsPerVol, false, $"{logCtx}-N{z}_{z2}"))
                    return false;
                z = z2 - 1;
            }
            return true;
        }

        double consRate = spec.RecA.CyclesPerSecond(spec.ColA[0].Definition, 1) * spec.RecA.Outputs.Values.Max();
        var allSellAnchors = candidate.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).ToArray();

        bool AddDirectSale(MachineInstance m)
        {
            var outs = m.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
            var orderedOuts = TransportTopology.OrderMachineOutputs(candidate, m, outs).ToArray();
            var sellPorts = allSellAnchors.SelectMany(a => a.GetExternalPorts())
                .Where(p => p.Definition.Direction != PortDirection.Output).ToArray();
            foreach (var src in orderedOuts)
            {
                var dst = sellPorts.FirstOrDefault(p => src.IsDirectlyConnectedTo(p));
                if (dst.Definition is not null)
                {
                    candidate.SetRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate,
                        src, dst, Array.Empty<TransportCell>(), 0, isDirectCoupling: true));
                    return true;
                }
            }
            OptimizationRunContext.Log($"CENTRAL_L missing direct sell for {m.InstanceId}");
            return false;
        }

        bool AddSharedSaleZ(MachineInstance m, FixedAnchor sellAnchor, int fullStartDz, int fullEndDz, int fixedDx, Direction3D heading)
        {
            var src = GetPrimaryOut(m);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cursor = CentralLChainCursor.FromPort(src);
            if (!AddAlignedFlatRun(cells, own, ref cost, ref cursor, oz + fullStartDz, oz + fullEndDz, src.ExternalNeighborCell.Z,
                    alongX: false, fixedOther: ox + fixedDx, y: src.WorldCell.Y, heading,
                    unitsPerVol: 1, allowShared: true, logCtx: $"sale-{m.InstanceId}"))
                return false;
            if (FindSellPortFromCursor(cells, ref cursor, sellAnchor) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad sell end {m.InstanceId} exit={cursor.Candidates[0].Port.ExternalNeighborCell}");
                return false;
            }
            CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate, src, dst, cells, cost));
            return true;
        }

        bool AddSharedSaleX(MachineInstance m, FixedAnchor sellAnchor, int fullStartDx, int fullEndDx, int fixedDz, Direction3D heading)
        {
            var src = GetPrimaryOut(m);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cursor = CentralLChainCursor.FromPort(src);
            if (!AddAlignedFlatRun(cells, own, ref cost, ref cursor, ox + fullStartDx, ox + fullEndDx, src.ExternalNeighborCell.X,
                    alongX: true, fixedOther: oz + fixedDz, y: src.WorldCell.Y, heading,
                    unitsPerVol: 1, allowShared: true, logCtx: $"sale-{m.InstanceId}"))
                return false;
            if (FindSellPortFromCursor(cells, ref cursor, sellAnchor) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad sell end {m.InstanceId} exit={cursor.Candidates[0].Port.ExternalNeighborCell}");
                return false;
            }
            CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate, src, dst, cells, cost));
            return true;
        }

        bool AddCornerSale(
            MachineInstance m, FixedAnchor sellAnchor,
            int leg1Start, int leg1End, bool leg1AlongX, int leg1Other, Direction3D leg1Heading,
            int leg2Start, int leg2End, bool leg2AlongX, int leg2Other, Direction3D leg2Heading)
        {
            var src = GetPrimaryOut(m);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cursor = CentralLChainCursor.FromPort(src);
            int join1 = leg1AlongX ? src.ExternalNeighborCell.X : src.ExternalNeighborCell.Z;
            int full1Start = leg1AlongX ? ox + leg1Start : oz + leg1Start;
            int full1End = leg1AlongX ? ox + leg1End : oz + leg1End;
            int fixed1 = leg1AlongX ? oz + leg1Other : ox + leg1Other;
            if (!AddAlignedFlatRun(cs, own, ref cost, ref cursor, full1Start, full1End, join1, leg1AlongX, fixed1, oy,
                    leg1Heading, 1, true, $"sale-{m.InstanceId}-l1"))
                return false;
            int join2 = leg2AlongX ? cursor.Candidates[0].Port.ExternalNeighborCell.X : cursor.Candidates[0].Port.ExternalNeighborCell.Z;
            int full2Start = leg2AlongX ? ox + leg2Start : oz + leg2Start;
            int full2End = leg2AlongX ? ox + leg2End : oz + leg2End;
            int fixed2 = leg2AlongX ? oz + leg2Other : ox + leg2Other;
            if (!AddAlignedFlatRun(cs, own, ref cost, ref cursor, full2Start, full2End, join2, leg2AlongX, fixed2, oy,
                    leg2Heading, 1, true, $"sale-{m.InstanceId}-l2"))
                return false;
            if (FindSellPortFromCursor(cs, ref cursor, sellAnchor) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad corner sell end {m.InstanceId} exit={cursor.Candidates[0].Port.ExternalNeighborCell}");
                return false;
            }
            CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate, src, dst, cs, cost));
            return true;
        }

        // 1. 35 vendas (7 diretas + 28 compartilhadas/curvas).
        foreach (var m in new[] { spec.ColA[6], spec.ColB[1], spec.ColB[2], spec.ColB[7], spec.Q0, spec.Q1, spec.ColC[0] })
            if (!AddDirectSale(m)) return null;

        for (int i = 0; i <= 5; i++)
            if (!AddSharedSaleZ(spec.ColA[i], spec.SellA, 3, 37, 0, S)) return null;
        for (int i = 7; i <= 9; i++)
            if (!AddSharedSaleZ(spec.ColA[i], spec.SellA, 57, 41, 0, N)) return null;

        if (!AddSharedSaleZ(spec.ColB[0], spec.SellB1, 6, 11, 20, S)) return null;
        if (!AddSharedSaleX(spec.ColC[1], spec.SellQ0, 28, 26, 11, W)) return null;
        if (!AddSharedSaleX(spec.ColC[2], spec.SellQ1, 28, 26, 16, W)) return null;
        if (!AddCornerSale(spec.ColC[3], spec.SellC3, 28, 27, true, 23, W, 24, 25, false, 25, S)) return null;

        foreach (var (idx, needsJog, jogDz) in new[] { (3, true, 24), (4, true, 30), (5, false, 0), (6, false, 0) })
        {
            var m = spec.ColB[idx];
            var src = GetPrimaryOut(m);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cursor = CentralLChainCursor.FromPort(src);
            if (needsJog)
            {
                if (!AddPiece(cs, own, ref cost, ref cursor, belt1, E, B(20, oy, jogDz, 1, 1, 2),
                        1, true, $"sale-b{idx}-jog"))
                    return null;
            }
            int joinZ = cursor.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddAlignedFlatRun(cs, own, ref cost, ref cursor, oz + 25, oz + 45, joinZ, false, ox + 21, oy, S,
                    1, true, $"sale-b{idx}"))
                return null;
            if (FindSellPortFromCursor(cs, ref cursor, spec.SellBS) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad sale end b{idx} exit={cursor.Candidates[0].Port.ExternalNeighborCell}");
                return null;
            }
            CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate, src, dst, cs, cost));
        }

        if (!AddSharedSaleZ(spec.ColB[8], spec.SellBS, 54, 49, 20, N)) return null;
        if (!AddSharedSaleX(spec.F, spec.SellBS, 26, 23, 47, W)) return null;
        if (!AddSharedSaleX(spec.G, spec.SellBS, 26, 23, 47, W)) return null;

        foreach (var m in new[] { spec.ColD[0], spec.ColD[1], spec.ColE[0], spec.ColE[1] })
            if (!AddCornerSale(m, spec.SellNEE, 11, 2, false, 46, N, 46, 56, true, 0, E)) return null;
        foreach (var m in new[] { spec.ColD[2], spec.ColD[3], spec.ColE[2], spec.ColE[3] })
            if (!AddCornerSale(m, spec.SellNES, 17, 25, false, 46, S, 46, 53, true, 26, E)) return null;

        // Taxas reais por cadeia derivadas do catálogo (90 extratoras em cada).
        var sampleExt0 = spec.MineGroups[CentralLMineGroup.C0_Z1][0];
        var ext0Rec = catalog.Recipes[sampleExt0.AssignedRecipeIds[0]];
        double ext0Rate = ext0Rec.CyclesPerSecond(sampleExt0.Definition, 1) * ext0Rec.Outputs.Values.Max();
        var sampleExt1 = spec.MineGroups[CentralLMineGroup.C1_Z0W][0];
        var ext1Rec = catalog.Recipes[sampleExt1.AssignedRecipeIds[0]];
        double ext1Rate = ext1Rec.CyclesPerSecond(sampleExt1.Definition, 1) * ext1Rec.Outputs.Values.Max();
        double chain0Rate = 90 * ext0Rate;
        double chain1Rate = 90 * ext1Rate;

        // 2. Acoplamento empilhado Pre1 -> Final1 (u=stackSize; entrada coberta direta em Final1 (33,0,28):Up).
        var ch0 = ResolveChannel(spec.Item0);
        var ch1 = ResolveChannel(spec.Item1);
        var pkg0 = new PackageContents(spec.Item0, stackSize);
        var pkg1 = new PackageContents(spec.Item1, stackSize);
        string pre1OutItem = catalog.Recipes[spec.Pre1.AssignedRecipeIds[0]].Outputs.Keys.Single();
        var pre1Ch = ResolveChannel(pre1OutItem);
        var pkgPre1 = new PackageContents(pre1OutItem, stackSize);
        {
            var src = GetPrimaryOut(spec.Pre1);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            if (!AddFlatRun(cs, own, ref cost, ref cur, ox + 39, ox + 34, true, oz + 28, oy + 2, W, stackSize, false, "pre1-f1"))
                return null;
            var dstOpt = FindMachineInput(spec.Final1, G(33, oy, 29), U)
                ?? FindMachineInput(spec.Final1, G(33, oy, 28), U);
            if (dstOpt is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L missing Final1 input at {G(33, oy, 28)}..{G(33, oy, 29)}");
                return null;
            }
            var dropCell = G(33, oy + 2, dst.WorldCell.Z - oz);
            if (dropCell.Y >= spec.Final1.Bounds.MaxExclusive.Y)
            {
                if (!AddFreefall(cs, own, ref cost, ref cur, dropCell, spec.Final1.Bounds.MaxExclusive.Y, pre1Ch, stackSize, false, "pre1-f1-drop"))
                    return null;
            }
            else if (!TrySelectMatchingExit(cs, ref cur, p => p.ExternalNeighborCell == dropCell, out _))
            {
                OptimizationRunContext.Log($"CENTRAL_L missing Pre1->Final1 exit at {dropCell}");
                return null;
            }
            CommitRoute(new TransportRoute("central-pre1-final1", pre1OutItem, pre1Ch, chain1Rate / stackSize,
                src, dst, cs, cost, package: pkgPre1));
        }

        // 2b. Acoplamento empilhado Pre0 -> Final0 na variante 2+2 (u=stackSize; entrada direta em Final0 (25,0,33):Up).
        bool hasPre0 = spec.Pre0 is not null;
        if (hasPre0)
        {
            string pre0OutItem = catalog.Recipes[spec.Pre0!.AssignedRecipeIds[0]].Outputs.Keys.Single();
            var pre0Ch = ResolveChannel(pre0OutItem);
            var pkgPre0 = new PackageContents(pre0OutItem, stackSize);
            // Seleciona explicitamente a saída secundária (Z=36) para deixar (24,2,37) livre à retirada de F.
            var pre0Outs = spec.Pre0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
            var pre0Src = TransportTopology.OrderMachineOutputs(candidate, spec.Pre0, pre0Outs)
                .FirstOrDefault(p => p.ExternalNeighborCell == G(24, oy + 2, 36));
            if (pre0Src.Definition is null)
            {
                OptimizationRunContext.Log($"CENTRAL_L missing Pre0 West output at {G(24, oy + 2, 36)}");
                return null;
            }
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(pre0Src);
            if (!AddPiece(cs, own, ref cost, ref cur, belt1, N, B(23, oy + 2, 36, 2, 1, 1), stackSize, false, "p0f0-n1") ||
                !AddPiece(cs, own, ref cost, ref cur, belt1, N, B(23, oy + 2, 35, 2, 1, 1), stackSize, false, "p0f0-n2") ||
                !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(24, oy + 2, 33, 1, 1, 2), stackSize, false, "p0f0-e1"))
                return null;
            var dstOpt = FindMachineInput(spec.Final0, G(25, oy, 34), U)
                ?? FindMachineInput(spec.Final0, G(25, oy, 33), U);
            if (dstOpt is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L missing Final0 input at {G(25, oy, 33)}..{G(25, oy, 34)}");
                return null;
            }
            var dropCell = G(25, oy + 2, dst.WorldCell.Z - oz);
            if (dropCell.Y >= spec.Final0.Bounds.MaxExclusive.Y)
            {
                if (!AddFreefall(cs, own, ref cost, ref cur, dropCell, spec.Final0.Bounds.MaxExclusive.Y, pre0Ch, stackSize, false, "p0f0-drop"))
                    return null;
            }
            else if (!TrySelectMatchingExit(cs, ref cur, p => p.ExternalNeighborCell == dropCell, out _))
            {
                OptimizationRunContext.Log($"CENTRAL_L missing Pre0->Final0 exit at {dropCell}");
                return null;
            }
            CommitRoute(new TransportRoute("central-pre0-final0", pre0OutItem, pre0Ch, chain0Rate / stackSize,
                pre0Src, dst, cs, cost, package: pkgPre0));
        }

        // 3. Dois troncos empilhados (u=stackSize), ambos terminando em ColE[0] com caudas trocadas.
        WorldPort trunkASrc;
        if (hasPre0)
        {
            // Usa a saída Oeste secundária (Z=32) de Final0 para subir direto pela rampa em X=23..24.
            var final0Outs = spec.Final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
            trunkASrc = TransportTopology.OrderMachineOutputs(candidate, spec.Final0, final0Outs)
                .FirstOrDefault(p => p.ExternalNeighborCell == G(24, oy, 32));
            if (trunkASrc.Definition is null)
            {
                OptimizationRunContext.Log($"CENTRAL_L missing Final0 West output at {G(24, oy, 32)}");
                return null;
            }
        }
        else
        {
            trunkASrc = GetPrimaryOut(spec.Final0);
        }
        // 3a. trunk-a: Final0 -> SW/C1(Y=2) -> drop Y=1->Y=0 -> Corredor 2(Y=0) -> ColE[0](Y=0, Item0).
        {
            var src = trunkASrc;
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            bool headOk = hasPre0
                ? AddPiece(cs, own, ref cost, ref cur, rampUp, N, B(23, oy, 30, 2, 3, 3), stackSize, false, "f0ta-ru") &&
                  AddPiece(cs, own, ref cost, ref cur, belt1, E, B(23, oy + 3, 28, 1, 1, 2), stackSize, false, "f0ta-e0") &&
                  AddPiece(cs, own, ref cost, ref cur, belt1, E, B(24, oy + 3, 28, 1, 1, 2), stackSize, false, "f0ta-e1") &&
                  AddFreefall(cs, own, ref cost, ref cur, G(25, oy + 3, 29), oy + 3, ch0, stackSize, false, "f0ta-d0") &&
                  AddFlatRun(cs, own, ref cost, ref cur, ox + 25, ox + 23, true, oz + 28, oy + 2, W, stackSize, false, "ta-w0")
                : AddFlatRun(cs, own, ref cost, ref cur, ox + 26, ox + 23, true, oz + 28, oy + 2, W, stackSize, false, "ta-w0");
            if (!headOk ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 28, oz + 57, false, ox + 21, oy + 2, S, stackSize, false, "ta-s0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 22, ox + 13, true, oz + 58, oy + 2, W, stackSize, false, "ta-w1") ||
                !AddC1AxNorthRun(cs, own, ref cost, ref cur, 59, 2, oy + 2, stackSize, "ta-c1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 11, ox + 34, true, oz + 0, oy + 2, E, stackSize, false, "ta-e0") ||
                !AddFreefall(cs, own, ref cost, ref cur, G(35, oy + 2, 1), oy + 2, ch0, stackSize, false, "ta-d0a") ||
                !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(35, oy + 1, 1, 2, 1, 1), stackSize, false, "ta-s0b") ||
                !AddFreefall(cs, own, ref cost, ref cur, G(36, oy + 1, 2), oy + 1, ch0, stackSize, false, "ta-d0b") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 2, oz + 5, false, ox + 36, oy, S, stackSize, false, "ta-c2s0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 6, oz + 11, false, ox + 37, oy, S, stackSize, false, "ta-c2s1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 12, oz + 17, false, ox + 36, oy, S, stackSize, false, "ta-c2s2") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 18, oz + 23, false, ox + 37, oy, S, stackSize, false, "ta-c2s3") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 24, oz + 25, false, ox + 36, oy, S, stackSize, false, "ta-c2s4") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 26, oz + 27, false, ox + 37, oy, S, stackSize, false, "ta-c2s5") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 37, ox + 57, true, oz + 28, oy, E, stackSize, false, "ta-e1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 29, oz + 5, false, ox + 58, oy, N, stackSize, false, "ta-n1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 59, ox + 54, true, oz + 3, oy, W, stackSize, false, "ta-w2"))
                return null;
            if (FindBufPortFromCursor(cs, ref cur, spec.ColE[0], spec.Item0) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad trunk-a tail exit={cur.Candidates[0].Port.ExternalNeighborCell}");
                return null;
            }
            CommitRoute(new TransportRoute("trunk-a", spec.Item0, ch0, chain0Rate / stackSize, src, dst, cs, cost, package: pkg0));
        }

        // 3b. trunk-b: Final1(rot=0, saída Leste em Z=26..27) -> Corredor 2(Y=2) -> C1(Y=0) -> SW(Y=1) -> rampa -> ColE[0](Y=1, Item1).
        var final1Outs = spec.Final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
        var trunkBSrc = TransportTopology.OrderMachineOutputs(candidate, spec.Final1, final1Outs)
            .FirstOrDefault(p => p.ExternalNeighborCell == G(34, oy, 27) || p.ExternalNeighborCell == G(34, oy, 26));
        if (trunkBSrc.Definition is null)
        {
            OptimizationRunContext.Log($"CENTRAL_L missing Final1 East output at {G(34, oy, 26)}..{G(34, oy, 27)}");
            return null;
        }
        {
            var src = trunkBSrc;
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            if (!AddPiece(cs, own, ref cost, ref cur, rampUp, E, B(34, oy, 26, 3, 3, 2), stackSize, false, "tb-ru1") ||
                !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(37, oy + 3, 26, 1, 1, 2), stackSize, false, "tb-e0a") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 27, oz + 26, false, ox + 38, oy + 3, N, stackSize, false, "tb-n0a") ||
                !AddFreefall(cs, own, ref cost, ref cur, G(38, oy + 3, 25), oy + 3, ch1, stackSize, false, "tb-d0a") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 25, oz + 24, false, ox + 38, oy + 2, N, stackSize, false, "tb-c2n0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 39, ox + 37, true, oz + 22, oy + 2, W, stackSize, false, "tb-c2w0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 23, oz + 18, false, ox + 35, oy + 2, N, stackSize, false, "tb-c2n1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 35, ox + 37, true, oz + 16, oy + 2, E, stackSize, false, "tb-c2e0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 17, oz + 12, false, ox + 38, oy + 2, N, stackSize, false, "tb-c2n2") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 39, ox + 37, true, oz + 10, oy + 2, W, stackSize, false, "tb-c2w1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 11, oz + 6, false, ox + 35, oy + 2, N, stackSize, false, "tb-c2n3") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 35, ox + 37, true, oz + 4, oy + 2, E, stackSize, false, "tb-c2e1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 5, oz + 2, false, ox + 38, oy + 2, N, stackSize, false, "tb-c2n4") ||
                !AddFreefall(cs, own, ref cost, ref cur, G(38, oy + 2, 1), oy + 1, ch1, stackSize, false, "tb-d0b") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 39, ox + 12, true, oz + 0, oy, W, stackSize, false, "tb-w0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 0, oz + 32, false, ox + 10, oy, S, stackSize, false, "tb-c1s0") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 33, oz + 44, false, ox + 11, oy, S, stackSize, false, "tb-c1s1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 45, oz + 57, false, ox + 10, oy, S, stackSize, false, "tb-c1s2") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 10, ox + 22, true, oz + 58, oy, E, stackSize, false, "tb-e1") ||
                !AddPiece(cs, own, ref cost, ref cur, rampUp, E, B(23, oy, 58, 3, 3, 2), stackSize, false, "tb-ru") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 26, ox + 28, true, oz + 58, oy + 3, E, stackSize, false, "tb-e2") ||
                !AddFreefall(cs, own, ref cost, ref cur, G(29, oy + 3, 59), oy + 2, ch1, stackSize, false, "tb-d1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 29, ox + 28, true, oz + 58, oy + 1, W, stackSize, false, "tb-w1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 59, oz + 57, false, ox + 26, oy + 1, N, stackSize, false, "tb-n1") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 27, ox + 23, true, oz + 55, oy + 1, W, stackSize, false, "tb-w2") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 56, oz + 30, false, ox + 21, oy + 1, N, stackSize, false, "tb-n2") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 21, ox + 25, true, oz + 28, oy + 1, E, stackSize, false, "tb-e3") ||
                !(hasPre0
                    ? AddFreefall(cs, own, ref cost, ref cur, G(26, oy + 1, 29), oy + 1, ch1, stackSize, false, "tb-d2") &&
                      AddFlatRun(cs, own, ref cost, ref cur, oz + 29, oz + 28, false, ox + 26, oy, N, stackSize, false, "tb-n3")
                    : AddFlatRun(cs, own, ref cost, ref cur, oz + 28, oz + 31, false, ox + 26, oy + 1, S, stackSize, false, "tb-s1") &&
                      AddFlatRun(cs, own, ref cost, ref cur, ox + 26, ox + 27, true, oz + 32, oy + 1, E, stackSize, false, "tb-e4") &&
                      AddFlatRun(cs, own, ref cost, ref cur, oz + 32, oz + 35, false, ox + 28, oy + 1, S, stackSize, false, "tb-s2") &&
                      AddFlatRun(cs, own, ref cost, ref cur, ox + 29, ox + 25, true, oz + 36, oy + 1, W, stackSize, false, "tb-w3") &&
                      AddFreefall(cs, own, ref cost, ref cur, G(24, oy + 1, 37), oy + 1, ch1, stackSize, false, "tb-d2") &&
                      AddFlatRun(cs, own, ref cost, ref cur, oz + 37, oz + 31, false, ox + 23, oy, N, stackSize, false, "tb-n3") &&
                      AddFlatRun(cs, own, ref cost, ref cur, ox + 23, ox + 25, true, oz + 29, oy, E, stackSize, false, "tb-e5a") &&
                      AddFlatRun(cs, own, ref cost, ref cur, oz + 30, oz + 28, false, ox + 26, oy, N, stackSize, false, "tb-n3b")) ||
                !AddPiece(cs, own, ref cost, ref cur, rampUp, E, B(26, oy, 26, 3, 3, 2), stackSize, false, "tb-ru2") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 29, ox + 31, true, oz + 26, oy + 3, E, stackSize, false, "tb-e5b") ||
                !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(32, oy + 3, 27, 2, 1, 1), stackSize, false, "tb-s3") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 32, ox + 39, true, oz + 28, oy + 3, E, stackSize, false, "tb-e5c") ||
                !AddFreefall(cs, own, ref cost, ref cur, G(40, oy + 3, 29), oy + 2, ch1, stackSize, false, "tb-d3") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 40, ox + 57, true, oz + 28, oy + 1, E, stackSize, false, "tb-e5d") ||
                !AddFlatRun(cs, own, ref cost, ref cur, oz + 29, oz + 8, false, ox + 58, oy + 1, N, stackSize, false, "tb-n4") ||
                !AddFlatRun(cs, own, ref cost, ref cur, ox + 59, ox + 54, true, oz + 6, oy + 1, W, stackSize, false, "tb-w4"))
                return null;
            if (FindBufPortFromCursor(cs, ref cur, spec.ColE[0], spec.Item1) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L bad trunk-b tail exit={cur.Candidates[0].Port.ExternalNeighborCell}");
                return null;
            }
            CommitRoute(new TransportRoute("trunk-b", spec.Item1, ch1, chain1Rate / stackSize, src, dst, cs, cost, package: pkg1));
        }

        // Retiradas laterais explícitas para aumentar a captura na cauda dos dois troncos no corredor leste (X=54..57).
        IEnumerable<TransportCell> BuildPickupPieceSegments(
            TransportPieceDef piece, GridCoord3D origin, Direction3D heading,
            int outIdx, GridCoord3D entry, Direction3D incoming, bool sidePickup)
        {
            var output = piece.Connections!.Outputs[outIdx];
            var anchor = origin + TransportPieceDef.OrientOffset(output.Cell, heading);
            return piece.ProjectSweptCells(origin, heading).OrderBy(c => c == anchor).Select(c =>
                new TransportCell(c, incoming, TransportPieceDef.OrientFace(output.Face, heading), piece.Channel,
                    piece.SegmentKind, piece.Id, piece.CustomChannelId, origin, piece.ObjectCount,
                    heading, outIdx, entry, incoming, IsSidePickup: sidePickup));
        }

        bool AddDirectBelt1Tap(
            string routeId, string itemId, FlowChannel ch, WorldPort trunkSrc,
            MachineInstance targetMachine, GridCoord3D targetCell, Direction3D targetFace,
            int tapY, int tapDz, int beltDz, double rate)
        {
            if (!TryFindOrigin(tap, W, B(56, tapY, tapDz, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt1, W, B(54, tapY, beltDz, 1, 1, 2), out var b1Origin) ||
                FindMachineInput(targetMachine, targetCell, targetFace) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L direct tap setup failed {routeId}");
                return false;
            }
            int tapOutIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == oz + tapDz + 1, -1);
            var inPortMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, W)).Z == oz + tapDz + 1);
            if (tapOutIdx < 0 || inPortMatch is not { } inPort)
            {
                OptimizationRunContext.Log($"CENTRAL_L direct tap ports missing {routeId}");
                return false;
            }
            var tapEntry = tapOrigin + TransportPieceDef.OrientOffset(inPort.Cell, W);
            var tapIncoming = TransportPieceDef.OrientFace(inPort.Face, W).Opposite();
            int b1PrimaryOut = TransportTopology.OrderTransportOutputs(candidate, belt1, W).First();
            var segs = BuildPickupPieceSegments(tap, tapOrigin, W, tapOutIdx, tapEntry, tapIncoming, sidePickup: true)
                .Concat(BuildPickupPieceSegments(belt1, b1Origin, W, b1PrimaryOut, G(54, tapY, beltDz + 1), D, sidePickup: false))
                .ToArray();
            var route = new TransportRoute(routeId, itemId, ch, rate, trunkSrc, dst, segs,
                tap.RoutingCost + belt1.RoutingCost, customChannelId: tap.CustomChannelId);
            if (!SidePickupPlanner.IsConnected(candidate, route, catalog.TransportPieces, out var fail))
            {
                OptimizationRunContext.Log($"CENTRAL_L direct tap disconnected {routeId}: {fail}");
                return false;
            }
            CommitRoute(route);
            return true;
        }

        bool AddSplitNorthBelt1Tap(
            string routeBaseId, string itemId, FlowChannel ch, WorldPort trunkSrc,
            MachineInstance targetMachine, GridCoord3D targetCell, Direction3D targetFace,
            int tapY, int tapDz, int beltDz, double totalRate)
        {
            if (!TryFindOrigin(tap, W, B(56, tapY, tapDz, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt1, N, B(54, tapY, tapDz, 2, 1, 1), out var b1N1Origin) ||
                !TryFindOrigin(belt1, N, B(54, tapY, tapDz + 1, 2, 1, 1), out var b1N2Origin) ||
                !TryFindOrigin(belt1, W, B(54, tapY, beltDz, 1, 1, 2), out var b1Origin) ||
                FindMachineInput(targetMachine, targetCell, targetFace) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L split tap setup failed {routeBaseId}");
                return false;
            }
            int outNorthIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == oz + tapDz, -1);
            int outSouthIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == oz + tapDz + 1, -1);
            var inNorthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, W)).Z == oz + tapDz);
            var inSouthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, W)).Z == oz + tapDz + 1);
            if (outNorthIdx < 0 || outSouthIdx < 0 || inNorthMatch is not { } inNorth || inSouthMatch is not { } inSouth)
            {
                OptimizationRunContext.Log($"CENTRAL_L split tap ports missing {routeBaseId}");
                return false;
            }
            var inNorthEntry = tapOrigin + TransportPieceDef.OrientOffset(inNorth.Cell, W);
            var inSouthEntry = tapOrigin + TransportPieceDef.OrientOffset(inSouth.Cell, W);
            int b1NPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, N).First();
            int b1WPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, W).First();
            double halfRate = totalRate * 0.5;
            double splitCost = tap.RoutingCost + belt1.RoutingCost * 2;

            var routeA = new TransportRoute($"{routeBaseId}-a", itemId, ch, halfRate, trunkSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, W, outNorthIdx, inNorthEntry, W, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1N1Origin, N, b1NPrimary, G(55, tapY, tapDz), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1Origin, W, b1WPrimary, G(54, tapY, beltDz + 1), N, sidePickup: false))
                    .ToArray(),
                splitCost, customChannelId: tap.CustomChannelId);
            var routeB = new TransportRoute($"{routeBaseId}-b", itemId, ch, halfRate, trunkSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, W, outSouthIdx, inSouthEntry, W, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1N2Origin, N, b1NPrimary, G(55, tapY, tapDz + 1), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1N1Origin, N, b1NPrimary, G(54, tapY, tapDz), N, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1Origin, W, b1WPrimary, G(54, tapY, beltDz + 1), N, sidePickup: false))
                    .ToArray(),
                splitCost + belt1.RoutingCost, customChannelId: tap.CustomChannelId);

            bool okA = SidePickupPlanner.IsConnected(candidate, routeA, catalog.TransportPieces, out var failA);
            bool okB = SidePickupPlanner.IsConnected(candidate, routeB, catalog.TransportPieces, out var failB);
            if (!okA || !okB)
            {
                OptimizationRunContext.Log($"CENTRAL_L split tap disconnected {routeBaseId}: a={failA} b={failB}");
                return false;
            }
            CommitRoute(routeA);
            CommitRoute(routeB);
            return true;
        }

        bool AddSplitSouthBelt1Tap(
            string routeBaseId, string itemId, FlowChannel ch, WorldPort trunkSrc,
            MachineInstance targetMachine, GridCoord3D targetCell, Direction3D targetFace,
            int tapY, int tapDz, int beltDz, double totalRate)
        {
            if (!TryFindOrigin(tap, W, B(56, tapY, tapDz, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt1, S, B(54, tapY, tapDz, 2, 1, 1), out var b1S1Origin) ||
                !TryFindOrigin(belt1, S, B(54, tapY, tapDz + 1, 2, 1, 1), out var b1S2Origin) ||
                !TryFindOrigin(belt1, W, B(54, tapY, beltDz, 1, 1, 2), out var b1Origin) ||
                FindMachineInput(targetMachine, targetCell, targetFace) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L split south tap setup failed {routeBaseId}");
                return false;
            }
            int outNorthIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == oz + tapDz, -1);
            int outSouthIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == oz + tapDz + 1, -1);
            var inNorthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, W)).Z == oz + tapDz);
            var inSouthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, W)).Z == oz + tapDz + 1);
            if (outNorthIdx < 0 || outSouthIdx < 0 || inNorthMatch is not { } inNorth || inSouthMatch is not { } inSouth)
            {
                OptimizationRunContext.Log($"CENTRAL_L split south tap ports missing {routeBaseId}");
                return false;
            }
            var inNorthEntry = tapOrigin + TransportPieceDef.OrientOffset(inNorth.Cell, W);
            var inSouthEntry = tapOrigin + TransportPieceDef.OrientOffset(inSouth.Cell, W);
            int b1SPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, S).First();
            int b1WPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, W).First();
            double halfRate = totalRate * 0.5;
            double splitCost = tap.RoutingCost + belt1.RoutingCost * 2;

            var routeA = new TransportRoute($"{routeBaseId}-a", itemId, ch, halfRate, trunkSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, W, outNorthIdx, inNorthEntry, W, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1S1Origin, S, b1SPrimary, G(55, tapY, tapDz), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1S2Origin, S, b1SPrimary, G(54, tapY, tapDz + 1), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1Origin, W, b1WPrimary, G(54, tapY, beltDz), S, sidePickup: false))
                    .ToArray(),
                splitCost + belt1.RoutingCost, customChannelId: tap.CustomChannelId);
            var routeB = new TransportRoute($"{routeBaseId}-b", itemId, ch, halfRate, trunkSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, W, outSouthIdx, inSouthEntry, W, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1S2Origin, S, b1SPrimary, G(55, tapY, tapDz + 1), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1Origin, W, b1WPrimary, G(54, tapY, beltDz), S, sidePickup: false))
                    .ToArray(),
                splitCost, customChannelId: tap.CustomChannelId);

            bool okA = SidePickupPlanner.IsConnected(candidate, routeA, catalog.TransportPieces, out var failA);
            bool okB = SidePickupPlanner.IsConnected(candidate, routeB, catalog.TransportPieces, out var failB);
            if (!okA || !okB)
            {
                OptimizationRunContext.Log($"CENTRAL_L split south tap disconnected {routeBaseId}: a={failA} b={failB}");
                return false;
            }
            CommitRoute(routeA);
            CommitRoute(routeB);
            return true;
        }

        // Adiciona uma segunda retirada de Item1 para a consumidora F a partir do trecho vertical
        // do tronco secundário no corredor sul, eliminando o sub-abastecimento que sobrecarrega a cauda.
        bool AddConsumerFSecondItem1Tap(double totalRate)
        {
            const string routeBaseId = "pickup-central-f-b2";
            var targetCell = G(28, oy, 41);
            if (!TryFindOrigin(tap, E, B(25, oy, 34, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt1, E, B(27, oy, 34, 1, 1, 2), out var b1Origin) ||
                !TryFindOrigin(belt3, S, B(28, oy, 35, 2, 1, 3), out var b3aOrigin) ||
                !TryFindOrigin(belt3, S, B(28, oy, 38, 2, 1, 3), out var b3bOrigin) ||
                FindMachineInput(spec.F, targetCell, N) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L consumer-f tap setup failed {routeBaseId}");
                return false;
            }

            var tapBoxCells = tap.ProjectSweptCells(tapOrigin, E)
                .Concat(belt1.ProjectSweptCells(b1Origin, E))
                .Concat(belt3.ProjectSweptCells(b3aOrigin, S))
                .Concat(belt3.ProjectSweptCells(b3bOrigin, S));
            foreach (var c in tapBoxCells)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || candidate.GetRouteIdsAt(c).Count > 0)
                {
                    OptimizationRunContext.Log($"CENTRAL_L consumer-f tap blocked at {c}");
                    return false;
                }
            }

            int outNorthIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, E)).Z == oz + 34, -1);
            int outSouthIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, E)).Z == oz + 35, -1);
            var inNorthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, E)).Z == oz + 34);
            var inSouthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, E)).Z == oz + 35);
            if (outNorthIdx < 0 || outSouthIdx < 0 || inNorthMatch is not { } inNorth || inSouthMatch is not { } inSouth)
            {
                OptimizationRunContext.Log($"CENTRAL_L consumer-f tap ports missing {routeBaseId}");
                return false;
            }

            var inNorthEntry = tapOrigin + TransportPieceDef.OrientOffset(inNorth.Cell, E);
            var inSouthEntry = tapOrigin + TransportPieceDef.OrientOffset(inSouth.Cell, E);
            int b1EPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, E).First();
            int b3SPrimary = TransportTopology.OrderTransportOutputs(candidate, belt3, S).First();
            double halfRate = totalRate * 0.5;
            double splitCost = tap.RoutingCost + belt1.RoutingCost + belt3.RoutingCost * 2;

            TransportCell[] BuildTail(GridCoord3D b1Entry) =>
                BuildPickupPieceSegments(belt1, b1Origin, E, b1EPrimary, b1Entry, D, sidePickup: false)
                    .Concat(BuildPickupPieceSegments(belt3, b3aOrigin, S, b3SPrimary, G(28, oy, 35), E, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt3, b3bOrigin, S, b3SPrimary, G(28, oy, 38), S, sidePickup: false))
                    .ToArray();

            var routeA = new TransportRoute($"{routeBaseId}-a", spec.Item1, ch1, halfRate, trunkBSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, E, outNorthIdx, inNorthEntry, E, sidePickup: true)
                    .Concat(BuildTail(G(27, oy, 34)))
                    .ToArray(),
                splitCost, customChannelId: tap.CustomChannelId);
            var routeB = new TransportRoute($"{routeBaseId}-b", spec.Item1, ch1, halfRate, trunkBSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, E, outSouthIdx, inSouthEntry, E, sidePickup: true)
                    .Concat(BuildTail(G(27, oy, 35)))
                    .ToArray(),
                splitCost, customChannelId: tap.CustomChannelId);

            bool okA = SidePickupPlanner.IsConnected(candidate, routeA, catalog.TransportPieces, out var failA);
            bool okB = SidePickupPlanner.IsConnected(candidate, routeB, catalog.TransportPieces, out var failB);
            if (!okA || !okB)
            {
                OptimizationRunContext.Log($"CENTRAL_L consumer-f tap disconnected {routeBaseId}: a={failA} b={failB}");
                return false;
            }
            CommitRoute(routeA);
            CommitRoute(routeB);
            return true;
        }

        // Na variante 2+2, retira Item1 para F diretamente do trecho vertical de trunk-b (X=21..22, Y=1)
        // usando apenas a saída Sul (Z=38) para não tocar Pre0 em Z=35..37.
        bool AddConsumerFDirectItem1Tap(double rate)
        {
            const string routeId = "pickup-central-f-b1";
            if (!TryFindOrigin(tap, E, B(23, oy + 1, 37, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt3, E, B(25, oy + 1, 38, 3, 1, 2), out var b3Origin) ||
                !TryFindOrigin(belt1, S, B(28, oy + 1, 39, 2, 1, 1), out var b1aOrigin) ||
                !TryFindOrigin(belt1, S, B(28, oy + 1, 40, 2, 1, 1), out var b1bOrigin) ||
                FindMachineInput(spec.F, G(28, oy, 41), U) is not { } dst)
            {
                OptimizationRunContext.Log($"CENTRAL_L consumer-f direct tap setup failed {routeId}");
                return false;
            }

            var tapBoxCells = tap.ProjectSweptCells(tapOrigin, E)
                .Concat(belt3.ProjectSweptCells(b3Origin, E))
                .Concat(belt1.ProjectSweptCells(b1aOrigin, S))
                .Concat(belt1.ProjectSweptCells(b1bOrigin, S));
            foreach (var c in tapBoxCells)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || candidate.GetRouteIdsAt(c).Count > 0)
                {
                    OptimizationRunContext.Log($"CENTRAL_L consumer-f direct tap blocked at {c}");
                    return false;
                }
            }

            int outSouthIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, E)).Z == oz + 38, -1);
            var inSouthMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, E)).Z == oz + 38);
            if (outSouthIdx < 0 || inSouthMatch is not { } inSouth)
            {
                OptimizationRunContext.Log($"CENTRAL_L consumer-f direct tap ports missing {routeId}");
                return false;
            }

            var inSouthEntry = tapOrigin + TransportPieceDef.OrientOffset(inSouth.Cell, E);
            int b3EPrimary = TransportTopology.OrderTransportOutputs(candidate, belt3, E).First();
            int b1SPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, S).First();
            var segs = BuildPickupPieceSegments(tap, tapOrigin, E, outSouthIdx, inSouthEntry, E, sidePickup: true)
                .Concat(BuildPickupPieceSegments(belt3, b3Origin, E, b3EPrimary, G(25, oy + 1, 38), D, sidePickup: false))
                .Concat(BuildPickupPieceSegments(belt1, b1aOrigin, S, b1SPrimary, G(28, oy + 1, 39), E, sidePickup: false))
                .Concat(BuildPickupPieceSegments(belt1, b1bOrigin, S, b1SPrimary, G(28, oy + 1, 40), S, sidePickup: false))
                .ToArray();
            var route = new TransportRoute(routeId, spec.Item1, ch1, rate, trunkBSrc, dst, segs,
                tap.RoutingCost + belt3.RoutingCost + belt1.RoutingCost * 2, customChannelId: tap.CustomChannelId);
            if (!SidePickupPlanner.IsConnected(candidate, route, catalog.TransportPieces, out var fail))
            {
                OptimizationRunContext.Log($"CENTRAL_L consumer-f direct tap disconnected {routeId}: {fail}");
                return false;
            }
            CommitRoute(route);
            return true;
        }

        double tapRate = System.Math.Min(tap.MaxRatePerSecond, consRate);
        if (!AddDirectBelt1Tap("pickup-central-e1-a1", spec.Item0, ch0, trunkASrc, spec.ColE[1], G(53, oy, 13), E, oy, 12, 12, tapRate) ||
            !AddSplitSouthBelt1Tap("pickup-central-e1-a2", spec.Item0, ch0, trunkASrc, spec.ColE[1], G(53, oy, 13), E, oy, 10, 12, tapRate) ||
            !AddDirectBelt1Tap("pickup-central-e2-a1", spec.Item0, ch0, trunkASrc, spec.ColE[2], G(53, oy, 15), E, oy, 14, 14, tapRate) ||
            !AddSplitNorthBelt1Tap("pickup-central-e2-a2", spec.Item0, ch0, trunkASrc, spec.ColE[2], G(53, oy, 15), E, oy, 16, 14, tapRate) ||
            !AddDirectBelt1Tap("pickup-central-e2-b1", spec.Item1, ch1, trunkBSrc, spec.ColE[2], G(53, oy, 19), U, oy + 1, 18, 18, tapRate) ||
            !AddSplitNorthBelt1Tap("pickup-central-e2-b2", spec.Item1, ch1, trunkBSrc, spec.ColE[2], G(53, oy, 19), U, oy + 1, 20, 18, tapRate) ||
            !AddSplitNorthBelt1Tap("pickup-central-e3-a1", spec.Item0, ch0, trunkASrc, spec.ColE[3], G(53, oy, 21), E, oy, 22, 20, tapRate))
            return null;

        if (hasPre0 && !AddConsumerFDirectItem1Tap(tapRate))
            return null;

        // Reserva provisoriamente a faixa horizontal da rodovia superior de Chain0 em Y=3
        // para que o encaixe lateral de uma consumidora ao sul não invada o corredor dos minérios.
        const string tempDhwReserveId = "__central_l_reserve_dhw";
        var raw0ChReserve = ResolveChannel(spec.Raw0);
        var dhwReserveCells = new List<TransportCell>(18);
        if (hasPre0)
        {
            for (int dx = 21; dx <= 24; dx++)
                for (int dz = 36; dz <= 37; dz++)
                    dhwReserveCells.Add(new TransportCell(G(dx, oy + 3, dz), E, E, raw0ChReserve,
                        TransportSegmentKind.BeltOrPipe, PieceId: null));
            for (int dx = 23; dx <= 26; dx++)
                for (int dz = 30; dz <= 31; dz++)
                    dhwReserveCells.Add(new TransportCell(G(dx, oy + 3, dz), W, W, raw0ChReserve,
                        TransportSegmentKind.BeltOrPipe, PieceId: null));
            // Protege a queda livre de pickup-central-f-b1 em (25,2,38) para que F-slot1 fique em Z=39..40.
            dhwReserveCells.Add(new TransportCell(G(25, oy + 2, 38), E, D, ch1,
                TransportSegmentKind.FreefallDrop, PieceId: null));
        }
        else
        {
            for (int dx = 21; dx <= 27; dx++)
                for (int dz = 37; dz <= 38; dz++)
                    dhwReserveCells.Add(new TransportCell(G(dx, oy + 3, dz), E, E, raw0ChReserve,
                        TransportSegmentKind.BeltOrPipe, PieceId: null));
        }
        var dummyPort = new WorldPort(
            new PortDef("reserve", G(21, oy + 3, hasPre0 ? 36 : 37), E, PortDirection.Output, raw0ChReserve),
            G(21, oy + 3, hasPre0 ? 36 : 37), E);
        candidate.SetRoute(new TransportRoute(tempDhwReserveId, spec.Raw0, raw0ChReserve, 1,
            dummyPort, dummyPort, dhwReserveCells, 0));

        // 4. Retiradas laterais automáticas (espera exatamente 68 buffers: 35 × 2 − 2 caudas em ColE[0]).
        int connectedPickups = SidePickupPlanner.Connect(candidate, catalog, registered);
        candidate.RemoveRoute(tempDhwReserveId);
        var allConsumers = spec.ColA.Concat(spec.ColB).Append(spec.Q0).Append(spec.Q1)
            .Concat(spec.ColC).Concat(spec.ColD).Concat(spec.ColE).Append(spec.F).Append(spec.G)
            .ToArray();
        var usedTargets = candidate.Routes.Values.Select(r => r.TargetPort.Key).ToHashSet();
        var unserved = new List<string>();
        foreach (var cons in allConsumers)
        {
            var rec = catalog.Recipes[cons.AssignedRecipeIds[0]];
            foreach (var pos in rec.InputPositions)
            {
                var ports = cons.GetExternalPorts()
                    .Where(p => cons.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == pos.BufferId);
                if (!ports.Any(p => usedTargets.Contains(p.Key)))
                    unserved.Add($"{cons.InstanceId}.{pos.BufferId}:{pos.ItemId}");
            }
        }
        OptimizationRunContext.Log($"CENTRAL_L sidePickups={connectedPickups} unserved={unserved.Count}" +
            (unserved.Count > 0 ? " [" + string.Join(", ", unserved) + "]" : ""));
        if (unserved.Count > 0) return null;

        if (!hasPre0 && !AddConsumerFSecondItem1Tap(tapRate))
            return null;

        foreach (var r in candidate.Routes.Values)
            foreach (var c in r.Cells)
                lockedCells.Add(c.Cell);

        // 5. 180 extratoras em cadeias puras pré-empilhadas (7 empilhadores Chain0 + 8 empilhadores Chain1).
        var raw0Ch = ResolveChannel(spec.Raw0);
        var raw1Ch = ResolveChannel(spec.Raw1);

        List<TransportCell>? SliceFrom(List<TransportCell> chain, GridCoord3D joinCell, Direction3D inDir)
        {
            int idx = chain.FindIndex(c => c.Cell == joinCell);
            if (idx < 0)
            {
                OptimizationRunContext.Log($"CENTRAL_L slice miss join={joinCell}");
                return null;
            }
            var c0 = chain[idx];
            int startIdx = c0.PieceId is null
                ? idx
                : chain.FindIndex(c => c.PieceOrigin == c0.PieceOrigin && c.PieceId == c0.PieceId);
            var res = new List<TransportCell>(chain.Count - startIdx);
            for (int k = startIdx; k < chain.Count; k++)
            {
                var c = chain[k];
                if (c0.PieceId is null && k == idx)
                {
                    res.Add(c with { IncomingDirection = inDir });
                }
                else if (c0.PieceId is not null && c.PieceOrigin == c0.PieceOrigin && c.PieceId == c0.PieceId)
                {
                    res.Add(c with
                    {
                        IncomingDirection = inDir,
                        PieceEntryCell = joinCell,
                        PieceEntryDirection = inDir
                    });
                }
                else
                {
                    res.Add(c);
                }
            }
            return res;
        }

        bool MergeInto(List<TransportCell> branch, ref CentralLChainCursor cur, List<TransportCell> target, string logCtx)
        {
            foreach (var (outIdx, port) in cur.Candidates)
            {
                var joinCell = port.ExternalNeighborCell;
                var inDir = port.WorldFace;
                int idx = target.FindIndex(c => c.Cell == joinCell);
                if (idx < 0) continue;
                var c0 = target[idx];
                if (c0.PieceId is not null && c0.PieceOrigin is { } orig && c0.PieceHeading is { } heading &&
                    catalog.TransportPieces.TryGetValue(c0.PieceId, out var pDef) &&
                    !pDef.AcceptsInputAt(orig, heading, joinCell, inDir.Opposite(), requireBelt: false))
                    continue;
                PatchPrevExit(branch, ref cur, outIdx);
                var tail = SliceFrom(target, joinCell, inDir);
                if (tail is null) return false;
                branch.AddRange(tail);
                return true;
            }
            var candsDesc = string.Join(",", cur.Candidates.Select(c => $"{c.Port.ExternalNeighborCell}({c.Port.WorldFace})"));
            OptimizationRunContext.Log($"CENTRAL_L merge miss {logCtx} cands=[{candsDesc}]");
            return false;
        }

        bool BindMines(
            List<TransportCell> chain, IEnumerable<MachineInstance> mines,
            string itemId, FlowChannel ch, double rate, WorldPort dst)
        {
            foreach (var m in mines)
            {
                var sr = GetPrimaryOut(m);
                var nb = sr.ExternalNeighborCell;
                var routeCells = SliceFrom(chain, nb, sr.WorldFace);
                if (routeCells is null) return false;
                candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", itemId, ch, rate, sr, dst, routeCells, 1.0));
            }
            return true;
        }

        void LockChain(List<TransportCell> chain)
        {
            foreach (var c in chain) lockedCells.Add(c.Cell);
        }

        var mg = spec.MineGroups;

        // === Cadeia 0 (90 extratoras -> 7 empilhadores -> Pre0 na variante 2+2 ou Final0 na 1+2) ===
        var dstChain0Hw = hasPre0
            ? FindMachineInput(spec.Pre0!, G(25, oy + 2, 37), U)
            : FindMachineInput(spec.Final0, G(26, oy + 2, 36), U);
        if (dstChain0Hw is not { } dstChain0) return null;

        // 5a. Rodovia empilhada Chain0 (Y=3) + baías Z4, Z3, Z2 (72 extratoras, 6 empilhadores)
        var dHwS = new List<TransportCell>();
        var dHwN = new List<TransportCell>();
        {
            var hso = new HashSet<GridCoord3D>(); double hsc = 0;
            var hsCur = CentralLChainCursor.FromAirLanding(G(21, oy + 3, 54), D);
            bool hwSOk = hasPre0
                ? AddFlatRun(dHwS, hso, ref hsc, ref hsCur, oz + 54, oz + 38, false, ox + 21, oy + 3, N, stackSize, false, "dhw-n") &&
                  AddFlatRun(dHwS, hso, ref hsc, ref hsCur, ox + 21, ox + 24, true, oz + 36, oy + 3, E, stackSize, false, "dhw-e")
                : AddFlatRun(dHwS, hso, ref hsc, ref hsCur, oz + 54, oz + 39, false, ox + 21, oy + 3, N, stackSize, false, "dhw-n") &&
                  AddFlatRun(dHwS, hso, ref hsc, ref hsCur, ox + 21, ox + 25, true, oz + 37, oy + 3, E, stackSize, false, "dhw-e") &&
                  AddFlatRun(dHwS, hso, ref hsc, ref hsCur, oz + 38, oz + 37, false, ox + 26, oy + 3, N, stackSize, false, "dhw-n2");
            if (!hwSOk) return null;

            var hno = new HashSet<GridCoord3D>(); double hnc = 0;
            var hnCur = CentralLChainCursor.FromAirLanding(G(21, oy + 3, 30), D);
            if (!AddFlatRun(dHwN, hno, ref hnc, ref hnCur, oz + 30, oz + (hasPre0 ? 35 : 36), false, ox + 21, oy + 3, S, stackSize, false, "dhwn-s") ||
                !MergeInto(dHwN, ref hnCur, dHwS, "dhwn->dhws"))
                return null;

            LockChain(dHwS); LockChain(dHwN);

            foreach (var (gW, gE, c1, useNorth) in new[]
            {
                (CentralLMineGroup.C0_Z4W, CentralLMineGroup.C0_Z4E, 53, false),
                (CentralLMineGroup.C0_Z3W, CentralLMineGroup.C0_Z3E, 41, false),
                (CentralLMineGroup.C0_Z2W, CentralLMineGroup.C0_Z2E, 29, true)
            })
            {
                int c2 = c1 + 1;
                var hw = useNorth ? dHwN : dHwS;
                var wBr = new List<TransportCell>(); var wo = new HashSet<GridCoord3D>(); double wc = 0;
                var wCur = CentralLChainCursor.FromAirLanding(G(1, d1, c2), D);
                if (!AddFlatRun(wBr, wo, ref wc, ref wCur, ox + 1, ox + 17, true, oz + c1, d1, E, 1, false, $"c0z{c1}-we") ||
                    !AddPiece(wBr, wo, ref wc, ref wCur, stackPacer, E, B(18, d1, c1, 2, 2, 2), stackSize, false, $"c0z{c1}-wstk") ||
                    !AddPiece(wBr, wo, ref wc, ref wCur, belt1, E, B(20, oy + 5, c1, 1, 1, 2), stackSize, false, $"c0z{c1}-wb1") ||
                    !AddFreefall(wBr, wo, ref wc, ref wCur, G(21, oy + 5, c2), d1, raw0Ch, stackSize, false, $"c0z{c1}-wd") ||
                    !MergeInto(wBr, ref wCur, hw, $"c0z{c1}-w->hw"))
                    return null;

                var w9 = new List<TransportCell>(); var w9o = new HashSet<GridCoord3D>(); double w9c = 0;
                var w9Cur = CentralLChainCursor.FromAirLanding(G(17, d2, c1), S);
                if (!AddFlatRun(w9, w9o, ref w9c, ref w9Cur, ox + 17, ox + 2, true, oz + c1, d2, W, 1, false, $"c0z{c1}-w9") ||
                    !AddFreefall(w9, w9o, ref w9c, ref w9Cur, G(1, d2, c2), d1 + 1, raw0Ch, 1, false, $"c0z{c1}-w9d") ||
                    !MergeInto(w9, ref w9Cur, wBr, $"c0z{c1}-w9->w"))
                    return null;

                var e7 = new List<TransportCell>(); var e7o = new HashSet<GridCoord3D>(); double e7c = 0;
                var e7Cur = CentralLChainCursor.FromAirLanding(G(28, oy + 7, c2), D);
                if (!AddFlatRun(e7, e7o, ref e7c, ref e7Cur, ox + 28, ox + 24, true, oz + c1, oy + 7, W, 1, false, $"c0z{c1}-e7w") ||
                    !AddPiece(e7, e7o, ref e7c, ref e7Cur, stackPacer, W, B(22, oy + 7, c1, 2, 2, 2), stackSize, false, $"c0z{c1}-estk") ||
                    !AddPiece(e7, e7o, ref e7c, ref e7Cur, belt1, W, B(21, oy + 8, c1, 1, 1, 2), stackSize, false, $"c0z{c1}-eb1") ||
                    !AddFreefall(e7, e7o, ref e7c, ref e7Cur, G(20, oy + 8, c2), oy + 6, raw0Ch, stackSize, false, $"c0z{c1}-ed") ||
                    !MergeInto(e7, ref e7Cur, wBr, $"c0z{c1}-e7->w"))
                    return null;

                var e9 = new List<TransportCell>(); var e9o = new HashSet<GridCoord3D>(); double e9c = 0;
                var e9Cur = CentralLChainCursor.FromAirLanding(G(22, d2, c1), S);
                if (!AddFlatRun(e9, e9o, ref e9c, ref e9Cur, ox + 22, ox + 27, true, oz + c1, d2, E, 1, false, $"c0z{c1}-e9") ||
                    !AddFreefall(e9, e9o, ref e9c, ref e9Cur, G(28, d2, c2), oy + 8, raw0Ch, 1, false, $"c0z{c1}-e9d") ||
                    !MergeInto(e9, ref e9Cur, e7, $"c0z{c1}-e9->e7"))
                    return null;

                var eR1 = new List<TransportCell>(); var r1o = new HashSet<GridCoord3D>(); double r1c = 0;
                var r1Cur = CentralLChainCursor.FromAirLanding(G(22, d1, c1), S);
                if (!AddPiece(eR1, r1o, ref r1c, ref r1Cur, rampUp, E, B(22, d1, c1, 3, 3, 2), 1, false, $"c0z{c1}-r1") ||
                    !MergeInto(eR1, ref r1Cur, e7, $"c0z{c1}-r1->e7"))
                    return null;

                var eR2 = new List<TransportCell>(); var r2o = new HashSet<GridCoord3D>(); double r2c = 0;
                var r2Cur = CentralLChainCursor.FromAirLanding(G(27, d1, c1), S);
                if (!AddPiece(eR2, r2o, ref r2c, ref r2Cur, rampUp, W, B(25, d1, c1, 3, 3, 2), 1, false, $"c0z{c1}-r2") ||
                    !MergeInto(eR2, ref r2Cur, e7, $"c0z{c1}-r2->e7"))
                    return null;

                if (!BindMines(wBr, mg[gW].Where(m => m.Origin.Y == d1), spec.Raw0, raw0Ch, ext0Rate, dstChain0) ||
                    !BindMines(w9, mg[gW].Where(m => m.Origin.Y == d2), spec.Raw0, raw0Ch, ext0Rate, dstChain0) ||
                    !BindMines(e9, mg[gE].Where(m => m.Origin.Y == d2), spec.Raw0, raw0Ch, ext0Rate, dstChain0) ||
                    !BindMines(eR1, mg[gE].Where(m => m.Origin.Y == d1 && m.Origin.X == ox + 20), spec.Raw0, raw0Ch, ext0Rate, dstChain0) ||
                    !BindMines(eR2, mg[gE].Where(m => m.Origin.Y == d1 && m.Origin.X == ox + 25), spec.Raw0, raw0Ch, ext0Rate, dstChain0))
                    return null;
                LockChain(wBr); LockChain(w9); LockChain(e7); LockChain(e9); LockChain(eR1); LockChain(eR2);
            }
        }

        // 5b. C0_Z1 (18 extratoras -> empilhador (26,2,20) -> dHwN em 2+2 ou Final0 (26,2,30):Up em 1+2)
        {
            var dstC0Z1 = hasPre0 ? dstChain0 : FindMachineInput(spec.Final0, G(26, oy + 2, 30), U) ?? default;
            if (dstC0Z1.Definition is null) return null;
            var main = new List<TransportCell>(); var mo = new HashSet<GridCoord3D>(); double mc = 0;
            var mCur = CentralLChainCursor.FromAirLanding(G(26, oy + 2, 18), D);
            if (!AddFlatRun(main, mo, ref mc, ref mCur, oz + 18, oz + 19, false, ox + 26, oy + 2, S, 1, false, "c0z1-s0") ||
                !AddPiece(main, mo, ref mc, ref mCur, stackPacer, S, B(26, oy + 2, 20, 2, 2, 2), stackSize, false, "c0z1-stk") ||
                !AddFlatRun(main, mo, ref mc, ref mCur, oz + 22, oz + 29, false, ox + 26, oy + 3, S, stackSize, false, "c0z1-s1"))
                return null;
            if (hasPre0)
            {
                if (!AddPiece(main, mo, ref mc, ref mCur, belt1, W, B(26, oy + 3, 30, 1, 1, 2), stackSize, false, "c0z1-w0") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt3, W, B(23, oy + 3, 30, 3, 1, 2), stackSize, false, "c0z1-w1") ||
                    !MergeInto(main, ref mCur, dHwN, "c0z1->dhwn"))
                    return null;
            }

            // Constrói y4R antes de y4L para que y4L se funda diretamente na queda aérea (26, d1, 18).
            var y4R = new List<TransportCell>(); var y4Ro = new HashSet<GridCoord3D>(); double y4Rc = 0;
            var rCur = CentralLChainCursor.FromAirLanding(G(28, d1, 18), D);
            if (!AddFlatRun(y4R, y4Ro, ref y4Rc, ref rCur, ox + 28, ox + 27, true, oz + 17, d1, W, 1, false, "c0z1-y4r") ||
                !AddFreefall(y4R, y4Ro, ref y4Rc, ref rCur, G(26, d1, 18), oy + 3, raw0Ch, 1, false, "c0z1-y4rd") ||
                !MergeInto(y4R, ref rCur, main, "c0z1-y4r->main"))
                return null;

            var y4L = new List<TransportCell>(); var y4Lo = new HashSet<GridCoord3D>(); double y4Lc = 0;
            var lCur = CentralLChainCursor.FromAirLanding(G(12, d1, 17), S);
            if (!AddFlatRun(y4L, y4Lo, ref y4Lc, ref lCur, ox + 12, ox + 25, true, oz + 17, d1, E, 1, false, "c0z1-y4l") ||
                !MergeInto(y4L, ref lCur, y4R, "c0z1-y4l->y4r"))
                return null;

            var y9 = new List<TransportCell>(); var y9o = new HashSet<GridCoord3D>(); double y9c = 0;
            var uCur = CentralLChainCursor.FromAirLanding(G(7, d2, 17), S);
            if (!AddFlatRun(y9, y9o, ref y9c, ref uCur, ox + 7, ox + 27, true, oz + 17, d2, E, 1, false, "c0z1-y9") ||
                !AddFreefall(y9, y9o, ref y9c, ref uCur, G(28, d2, 18), d1 + 1, raw0Ch, 1, false, "c0z1-y9d") ||
                !MergeInto(y9, ref uCur, y4R, "c0z1-y9->y4r"))
                return null;

            if (!BindMines(y9, mg[CentralLMineGroup.C0_Z1].Where(m => m.Origin.Y == d2), spec.Raw0, raw0Ch, ext0Rate, dstC0Z1) ||
                !BindMines(y4L, mg[CentralLMineGroup.C0_Z1].Where(m => m.Origin.Y == d1 && m.Origin.X < ox + 25), spec.Raw0, raw0Ch, ext0Rate, dstC0Z1) ||
                !BindMines(y4R, mg[CentralLMineGroup.C0_Z1].Where(m => m.Origin.Y == d1 && m.Origin.X >= ox + 25), spec.Raw0, raw0Ch, ext0Rate, dstC0Z1))
                return null;
            LockChain(main); LockChain(y4R); LockChain(y4L); LockChain(y9);
        }

        // === Cadeia 1 (90 extratoras -> 8 empilhadores -> Pre1) ===
        // 5c. Rodovia empilhada T_HW_Y3 (Y=3 -> Pre1 (44,2,27):Up)
        var tHwY3 = new List<TransportCell>();
        {
            var ho = new HashSet<GridCoord3D>(); double hc = 0;
            var hCur = CentralLChainCursor.FromAirLanding(G(C1Ax(18), oy + 3, 18), D);
            if (!AddC1AxNorthRun(tHwY3, ho, ref hc, ref hCur, 18, 2, oy + 3, stackSize, "thw-c1") ||
                !AddFlatRun(tHwY3, ho, ref hc, ref hCur, ox + 11, ox + 45, true, oz + 0, oy + 3, E, stackSize, false, "thw-e") ||
                !AddFlatRun(tHwY3, ho, ref hc, ref hCur, oz + 0, oz + 25, false, ox + 46, oy + 3, S, stackSize, false, "thw-s") ||
                !AddFlatRun(tHwY3, ho, ref hc, ref hCur, ox + 47, ox + 45, true, oz + 26, oy + 3, W, stackSize, false, "thw-w"))
                return null;
            LockChain(tHwY3);
        }

        if (FindMachineInput(spec.Pre1, G(44, oy + 2, 27), U) is not { } dstPreU ||
            FindMachineInput(spec.Pre1, G(44, oy + 2, 27), E) is not { } dstPreE)
            return null;

        // C1_Z1 (6 -> T_HW_Y3; ramo y9 explícito para respeitar visão de queda=1 da extratora)
        {
            var cs = new List<TransportCell>(); var co = new HashSet<GridCoord3D>(); double cc = 0;
            var cCur = CentralLChainCursor.FromAirLanding(G(2, d1, 17), S);
            if (!AddFlatRun(cs, co, ref cc, ref cCur, ox + 2, ox + 7, true, oz + 17, d1, E, 1, false, "c1z1-e") ||
                !AddPiece(cs, co, ref cc, ref cCur, stackPacer, E, B(8, d1, 17, 2, 2, 2), stackSize, false, "c1z1-stk") ||
                !AddPiece(cs, co, ref cc, ref cCur, belt1, E, B(10, oy + 5, 17, 1, 1, 2), stackSize, false, "c1z1-b1") ||
                !AddFreefall(cs, co, ref cc, ref cCur, G(11, oy + 5, 18), d1, raw1Ch, stackSize, false, "c1z1-d") ||
                !MergeInto(cs, ref cCur, tHwY3, "c1z1->hw"))
                return null;

            var y9 = new List<TransportCell>(); var y9o = new HashSet<GridCoord3D>(); double y9c = 0;
            var y9Cur = CentralLChainCursor.FromAirLanding(G(2, d2, 17), S);
            if (!AddPiece(y9, y9o, ref y9c, ref y9Cur, belt1, E, B(2, d2, 17, 1, 1, 2), 1, false, "c1z1-y9e") ||
                !AddFreefall(y9, y9o, ref y9c, ref y9Cur, G(3, d2, 18), d1 + 1, raw1Ch, 1, false, "c1z1-y9d") ||
                !MergeInto(y9, ref y9Cur, cs, "c1z1-y9->cs"))
                return null;

            if (!BindMines(cs, mg[CentralLMineGroup.C1_Z1].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(y9, mg[CentralLMineGroup.C1_Z1].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPreU))
                return null;
            LockChain(cs); LockChain(y9);
        }

        // C1_Z0W (10 -> T_HW_Y3)
        {
            var cs = new List<TransportCell>(); var co = new HashSet<GridCoord3D>(); double cc = 0;
            var cCur = CentralLChainCursor.FromAirLanding(G(1, d1, 6), D);
            if (!AddFlatRun(cs, co, ref cc, ref cCur, ox + 1, ox + 7, true, oz + 5, d1, E, 1, false, "c1z0w-e") ||
                !AddPiece(cs, co, ref cc, ref cCur, stackPacer, E, B(8, d1, 5, 2, 2, 2), stackSize, false, "c1z0w-stk") ||
                !AddPiece(cs, co, ref cc, ref cCur, belt1, E, B(10, oy + 5, 5, 1, 1, 2), stackSize, false, "c1z0w-b1") ||
                !AddFreefall(cs, co, ref cc, ref cCur, G(11, oy + 5, 6), d1, raw1Ch, stackSize, false, "c1z0w-d") ||
                !MergeInto(cs, ref cCur, tHwY3, "c1z0w->hw"))
                return null;

            var uBr = new List<TransportCell>(); var uo = new HashSet<GridCoord3D>(); double uc = 0;
            var uCur = CentralLChainCursor.FromAirLanding(G(12, d2, 5), S);
            if (!AddFlatRun(uBr, uo, ref uc, ref uCur, ox + 12, ox + 2, true, oz + 5, d2, W, 1, false, "c1z0w-w9") ||
                !AddFreefall(uBr, uo, ref uc, ref uCur, G(1, d2, 6), d1 + 1, raw1Ch, 1, false, "c1z0w-w9d") ||
                !MergeInto(uBr, ref uCur, cs, "c1z0w-y9->cs") ||
                !BindMines(cs, mg[CentralLMineGroup.C1_Z0W].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(uBr, mg[CentralLMineGroup.C1_Z0W].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPreU))
                return null;
            LockChain(cs); LockChain(uBr);
        }

        // C1_Z0E (14 -> T_HW_Y3)
        {
            var main = new List<TransportCell>(); var mo = new HashSet<GridCoord3D>(); double mc = 0;
            var mCur = CentralLChainCursor.FromAirLanding(G(20, oy + 2, 6), D);
            if (!AddFlatRun(main, mo, ref mc, ref mCur, oz + 6, oz + 4, false, ox + 20, oy + 2, N, 1, false, "c1z0e-n0") ||
                !AddPiece(main, mo, ref mc, ref mCur, stackPacer, N, B(20, oy + 2, 2, 2, 2, 2), stackSize, false, "c1z0e-stk") ||
                !MergeInto(main, ref mCur, tHwY3, "c1z0e->hw"))
                return null;

            var y4L = new List<TransportCell>(); var lo = new HashSet<GridCoord3D>(); double lc = 0;
            var lCur = CentralLChainCursor.FromAirLanding(G(12, d1, 5), S);
            if (!AddFlatRun(y4L, lo, ref lc, ref lCur, ox + 12, ox + 19, true, oz + 5, d1, E, 1, false, "c1z0e-l") ||
                !AddFreefall(y4L, lo, ref lc, ref lCur, G(20, d1, 6), oy + 3, raw1Ch, 1, false, "c1z0e-ld") ||
                !MergeInto(y4L, ref lCur, main, "c1z0e-l->main"))
                return null;

            var y4R = new List<TransportCell>(); var ro = new HashSet<GridCoord3D>(); double rc = 0;
            var rCur = CentralLChainCursor.FromAirLanding(G(28, d1, 6), D);
            if (!AddFlatRun(y4R, ro, ref rc, ref rCur, ox + 28, ox + 22, true, oz + 5, d1, W, 1, false, "c1z0e-r") ||
                !AddFreefall(y4R, ro, ref rc, ref rCur, G(21, d1, 6), oy + 3, raw1Ch, 1, false, "c1z0e-rd") ||
                !MergeInto(y4R, ref rCur, main, "c1z0e-r->main"))
                return null;

            var y9 = new List<TransportCell>(); var uo = new HashSet<GridCoord3D>(); double uc = 0;
            var uCur = CentralLChainCursor.FromAirLanding(G(17, d2, 5), S);
            if (!AddFlatRun(y9, uo, ref uc, ref uCur, ox + 17, ox + 27, true, oz + 5, d2, E, 1, false, "c1z0e-y9") ||
                !AddFreefall(y9, uo, ref uc, ref uCur, G(28, d2, 6), d1 + 1, raw1Ch, 1, false, "c1z0e-y9d") ||
                !MergeInto(y9, ref uCur, y4R, "c1z0e-y9->r"))
                return null;

            if (!BindMines(y9, mg[CentralLMineGroup.C1_Z0E].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(y4L, mg[CentralLMineGroup.C1_Z0E].Where(m => m.Origin.Y == d1 && m.Origin.X <= ox + 15), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(y4R, mg[CentralLMineGroup.C1_Z0E].Where(m => m.Origin.Y == d1 && m.Origin.X >= ox + 20), spec.Raw1, raw1Ch, ext1Rate, dstPreU))
                return null;
            LockChain(main); LockChain(y4L); LockChain(y4R); LockChain(y9);
        }

        // C1_X0D1 (12 -> T_HW_Y3) e C1_X0D2 (12, espelho em +5 Y -> captura de C1_X0D1 em (35,7,0), sem ocupar Y=0..3)
        var x0d1Stk = new List<TransportCell>();
        {
            var so = new HashSet<GridCoord3D>(); double sc = 0;
            var sCur = CentralLChainCursor.FromAirLanding(G(35, oy + 7, 5), S);
            if (!AddFlatRun(x0d1Stk, so, ref sc, ref sCur, oz + 5, oz + 4, false, ox + 35, oy + 7, N, 1, false, "x0d1-n", useOnlyBelt1: true) ||
                !AddPiece(x0d1Stk, so, ref sc, ref sCur, stackPacer, N, B(35, oy + 7, 2, 2, 2, 2), stackSize, false, "x0d1-stk") ||
                !AddPiece(x0d1Stk, so, ref sc, ref sCur, belt1, N, B(35, oy + 8, 1, 2, 1, 1), stackSize, false, "x0d1-b1") ||
                !AddFreefall(x0d1Stk, so, ref sc, ref sCur, G(35, oy + 8, 0), oy + 8, raw1Ch, stackSize, false, "x0d1-d0") ||
                !AddPiece(x0d1Stk, so, ref sc, ref sCur, belt1, S, B(35, oy + 7, 0, 2, 1, 1), stackSize, false, "x0d1-catch") ||
                !AddFreefall(x0d1Stk, so, ref sc, ref sCur, G(35, oy + 7, 1), d1, raw1Ch, stackSize, false, "x0d1-d1") ||
                !MergeInto(x0d1Stk, ref sCur, tHwY3, "x0d1->hw"))
                return null;

            var r1 = new List<TransportCell>(); var r1o = new HashSet<GridCoord3D>(); double r1c = 0;
            var r1Cur = CentralLChainCursor.FromAirLanding(G(35, d1, 2), E);
            if (!AddPiece(r1, r1o, ref r1c, ref r1Cur, rampUp, S, B(35, d1, 2, 2, 3, 3), 1, false, "x0d1-r1") ||
                !MergeInto(r1, ref r1Cur, x0d1Stk, "x0d1-r1->stk"))
                return null;

            var r2 = new List<TransportCell>(); var r2o = new HashSet<GridCoord3D>(); double r2c = 0;
            var r2Cur = CentralLChainCursor.FromAirLanding(G(35, d1, 27), E);
            if (!AddFlatRun(r2, r2o, ref r2c, ref r2Cur, oz + 27, oz + 8, false, ox + 35, d1, N, 1, false, "x0d1-n4") ||
                !AddPiece(r2, r2o, ref r2c, ref r2Cur, rampUp, N, B(35, d1, 5, 2, 3, 3), 1, false, "x0d1-r2") ||
                !MergeInto(r2, ref r2Cur, x0d1Stk, "x0d1-r2->stk"))
                return null;

            if (!BindMines(r1, mg[CentralLMineGroup.C1_X0D1].Where(m => m.Origin.Z == oz), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(r2, mg[CentralLMineGroup.C1_X0D1].Where(m => m.Origin.Z > oz), spec.Raw1, raw1Ch, ext1Rate, dstPreU))
                return null;
            LockChain(x0d1Stk); LockChain(r1); LockChain(r2);
        }

        // C1_X0D2 (12 em Y=9..13 -> espelho +5 Y fundido na queda (35,8,0) de C1_X0D1 -> T_HW_Y3)
        {
            var stk2 = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
            var s2Cur = CentralLChainCursor.FromAirLanding(G(35, oy + 12, 5), S);
            if (!AddFlatRun(stk2, so, ref sc, ref s2Cur, oz + 5, oz + 4, false, ox + 35, oy + 12, N, 1, false, "x0d2-n", useOnlyBelt1: true) ||
                !AddPiece(stk2, so, ref sc, ref s2Cur, stackPacer, N, B(35, oy + 12, 2, 2, 2, 2), stackSize, false, "x0d2-stk") ||
                !AddPiece(stk2, so, ref sc, ref s2Cur, belt1, N, B(35, oy + 13, 1, 2, 1, 1), stackSize, false, "x0d2-b1") ||
                !AddFreefall(stk2, so, ref sc, ref s2Cur, G(35, oy + 13, 0), oy + 9, raw1Ch, stackSize, false, "x0d2-d") ||
                !MergeInto(stk2, ref s2Cur, x0d1Stk, "x0d2->x0d1"))
                return null;

            var r1 = new List<TransportCell>(); var r1o = new HashSet<GridCoord3D>(); double r1c = 0;
            var r1Cur = CentralLChainCursor.FromAirLanding(G(35, d2, 2), E);
            if (!AddPiece(r1, r1o, ref r1c, ref r1Cur, rampUp, S, B(35, d2, 2, 2, 3, 3), 1, false, "x0d2-r1") ||
                !MergeInto(r1, ref r1Cur, stk2, "x0d2-r1->stk2"))
                return null;

            var r2 = new List<TransportCell>(); var r2o = new HashSet<GridCoord3D>(); double r2c = 0;
            var r2Cur = CentralLChainCursor.FromAirLanding(G(35, d2, 27), E);
            if (!AddFlatRun(r2, r2o, ref r2c, ref r2Cur, oz + 27, oz + 8, false, ox + 35, d2, N, 1, false, "x0d2-n4") ||
                !AddPiece(r2, r2o, ref r2c, ref r2Cur, rampUp, N, B(35, d2, 5, 2, 3, 3), 1, false, "x0d2-r2") ||
                !MergeInto(r2, ref r2Cur, stk2, "x0d2-r2->stk2"))
                return null;

            if (!BindMines(r1, mg[CentralLMineGroup.C1_X0D2].Where(m => m.Origin.Z == oz), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(r2, mg[CentralLMineGroup.C1_X0D2].Where(m => m.Origin.Z > oz), spec.Raw1, raw1Ch, ext1Rate, dstPreU))
                return null;
            LockChain(stk2); LockChain(r1); LockChain(r2);
        }

        // C1_X1D1 (12 -> Pre1 (44,2,27):East)
        {
            var cs = new List<TransportCell>(); var co = new HashSet<GridCoord3D>(); double cc = 0;
            var cCur = CentralLChainCursor.FromAirLanding(G(47, d1, 27), E);
            if (!AddFlatRun(cs, co, ref cc, ref cCur, oz + 27, oz + 2, false, ox + 47, d1, N, 1, false, "x1d1-n") ||
                !AddPiece(cs, co, ref cc, ref cCur, belt1, E, B(47, d1, 0, 1, 1, 2), 1, false, "x1d1-e") ||
                !AddFreefall(cs, co, ref cc, ref cCur, G(48, d1, 1), oy + 2, raw1Ch, 1, false, "x1d1-d") ||
                !AddPiece(cs, co, ref cc, ref cCur, belt1, W, B(48, oy + 1, 0, 1, 1, 2), 1, false, "x1d1-w") ||
                !AddFlatRun(cs, co, ref cc, ref cCur, oz + 0, oz + 23, false, ox + 46, oy + 1, S, 1, false, "x1d1-s") ||
                !AddPiece(cs, co, ref cc, ref cCur, stackPacer, S, B(46, oy + 1, 24, 2, 2, 2), stackSize, false, "x1d1-stk") ||
                !AddFlatRun(cs, co, ref cc, ref cCur, ox + 47, ox + 45, true, oz + 26, oy + 2, W, stackSize, false, "x1d1-w2") ||
                !BindMines(cs, mg[CentralLMineGroup.C1_X1D1], spec.Raw1, raw1Ch, ext1Rate, dstPreE))
                return null;
            LockChain(cs);
        }

        // C1_E (12) -> T_E_stk (encurtado para fundir em (46..47,3,27)) + C1_X1D2 (12) -> T_HW_Y3
        var tEStk = new List<TransportCell>();
        {
            var eo = new HashSet<GridCoord3D>(); double ec = 0;
            var eCur = CentralLChainCursor.FromAirLanding(G(58, oy + 2, 28), S);
            if (!AddFlatRun(tEStk, eo, ref ec, ref eCur, ox + 58, ox + 51, true, oz + 28, oy + 2, W, 1, false, "te-w") ||
                !AddPiece(tEStk, eo, ref ec, ref eCur, stackPacer, W, B(49, oy + 2, 28, 2, 2, 2), stackSize, false, "te-stk") ||
                !AddPiece(tEStk, eo, ref ec, ref eCur, belt1, W, B(48, oy + 3, 28, 1, 1, 2), stackSize, false, "te-w3") ||
                !AddFlatRun(tEStk, eo, ref ec, ref eCur, oz + 29, oz + 28, false, ox + 46, oy + 3, N, stackSize, false, "te-n3") ||
                !MergeInto(tEStk, ref eCur, tHwY3, "te->hw"))
                return null;
            LockChain(tEStk);
        }

        // C1_ELow (6 em X=55, Y=3) -> belt3+belt1 East sob X=55..57 -> Y=2 South (58..59, 2, 2..27) -> T_E_stk
        {
            var s2 = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
            var s2Cur = CentralLChainCursor.FromAirLanding(G(58, oy + 2, 2), E);
            if (!AddFlatRun(s2, so, ref sc, ref s2Cur, oz + 2, oz + 27, false, ox + 58, oy + 2, S, 1, false, "cel-s") ||
                !MergeInto(s2, ref s2Cur, tEStk, "cel-s->te"))
                return null;

            (int z, int fz)[] lowRows = [(2, 1), (7, 6), (12, 11), (17, 16), (22, 22), (27, 26)];
            var lowMines = mg[CentralLMineGroup.C1_ELow].OrderBy(m => m.Origin.Z).ToArray();
            if (lowMines.Length != 6) return null;
            for (int i = 0; i < 6; i++)
            {
                var (z, fz) = lowRows[i];
                var m = lowMines[i];
                var sr = GetPrimaryOut(m);
                var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                var bCur = CentralLChainCursor.FromPort(sr);
                if (!AddFreefall(br, bo, ref bc, ref bCur, sr.ExternalNeighborCell, oy + 3, raw1Ch, 1, false, $"cel-d{i}") ||
                    !AddPiece(br, bo, ref bc, ref bCur, belt3, E, B(54, oy + 2, fz, 3, 1, 2), 1, false, $"cel-b{i}") ||
                    !AddPiece(br, bo, ref bc, ref bCur, belt1, E, B(57, oy + 2, fz, 1, 1, 2), 1, false, $"cel-b1-{i}") ||
                    !MergeInto(br, ref bCur, s2, $"cel-b{i}->s2"))
                    return null;
                candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", spec.Raw1, raw1Ch, ext1Rate, sr, dstPreU, br, bc));
                LockChain(br);
            }
            LockChain(s2);
        }

        // C1_EHigh (6 em X=55, Y=9) -> queda 1 bloco -> Y=8 South (54..55, 8, 2..27) -> T_E_stk
        {
            var s8 = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
            var s8Cur = CentralLChainCursor.FromAirLanding(G(54, oy + 8, 2), D);
            if (!AddFlatRun(s8, so, ref sc, ref s8Cur, oz + 2, oz + 27, false, ox + 54, oy + 8, S, 1, false, "ceh-s") ||
                !AddFreefall(s8, so, ref sc, ref s8Cur, G(54, oy + 8, 28), oy + 3, raw1Ch, 1, false, "ceh-d") ||
                !MergeInto(s8, ref s8Cur, tEStk, "ceh->te"))
                return null;

            foreach (var m in mg[CentralLMineGroup.C1_EHigh])
            {
                var sr = GetPrimaryOut(m);
                var nb = sr.ExternalNeighborCell;
                var pre = new List<TransportCell>(); var po = new HashSet<GridCoord3D>(); double pc = 0;
                var pCur = CentralLChainCursor.FromPort(sr);
                if (!AddFreefall(pre, po, ref pc, ref pCur, nb, oy + 9, raw1Ch, 1, true, $"ceh-md-{m.InstanceId}"))
                    return null;
                var tail = SliceFrom(s8, new GridCoord3D(nb.X, oy + 8, nb.Z), D);
                if (tail is null) return null;
                pre.AddRange(tail);
                candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", spec.Raw1, raw1Ch, ext1Rate, sr, dstPreU, pre, 1.0));
            }
            LockChain(s8);
        }

        // C1_X1D2 (12 -> empilhador (47,6,25) -> T_E_stk (47,3,28))
        {
            var main = new List<TransportCell>(); var mo = new HashSet<GridCoord3D>(); double mc = 0;
            var mCur = CentralLChainCursor.FromAirLanding(G(47, oy + 7, 13), D);
            if (!AddFlatRun(main, mo, ref mc, ref mCur, oz + 13, oz + 23, false, ox + 47, oy + 7, S, 1, false, "x1d2-s7") ||
                !AddFreefall(main, mo, ref mc, ref mCur, G(47, oy + 7, 24), oy + 7, raw1Ch, 1, false, "x1d2-d1") ||
                !AddPiece(main, mo, ref mc, ref mCur, belt1, S, B(47, oy + 6, 24, 2, 1, 1), 1, false, "x1d2-b1a") ||
                !AddPiece(main, mo, ref mc, ref mCur, stackPacer, S, B(47, oy + 6, 25, 2, 2, 2), stackSize, false, "x1d2-stk") ||
                !AddPiece(main, mo, ref mc, ref mCur, belt1, S, B(47, oy + 7, 27, 2, 1, 1), stackSize, false, "x1d2-b1b") ||
                !AddFreefall(main, mo, ref mc, ref mCur, G(47, oy + 7, 28), d1, raw1Ch, stackSize, false, "x1d2-d2") ||
                !MergeInto(main, ref mCur, tEStk, "x1d2->te"))
                return null;

            var n9 = new List<TransportCell>(); var no = new HashSet<GridCoord3D>(); double nc = 0;
            var n9Cur = CentralLChainCursor.FromAirLanding(G(47, d2, 2), E);
            if (!AddFlatRun(n9, no, ref nc, ref n9Cur, oz + 2, oz + 12, false, ox + 47, d2, S, 1, false, "x1d2-n9") ||
                !AddFreefall(n9, no, ref nc, ref n9Cur, G(47, d2, 13), oy + 8, raw1Ch, 1, false, "x1d2-n9d") ||
                !MergeInto(n9, ref n9Cur, main, "x1d2-n9->main"))
                return null;

            var s9 = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
            var s9Cur = CentralLChainCursor.FromAirLanding(G(47, d2, 27), E);
            if (!AddFlatRun(s9, so, ref sc, ref s9Cur, oz + 27, oz + 14, false, ox + 47, d2, N, 1, false, "x1d2-s9") ||
                !MergeInto(s9, ref s9Cur, n9, "x1d2-s9->n9"))
                return null;

            if (!BindMines(n9, mg[CentralLMineGroup.C1_X1D2].Where(m => m.Origin.Z <= oz + 10), spec.Raw1, raw1Ch, ext1Rate, dstPreU) ||
                !BindMines(s9, mg[CentralLMineGroup.C1_X1D2].Where(m => m.Origin.Z >= oz + 15), spec.Raw1, raw1Ch, ext1Rate, dstPreU))
                return null;
            LockChain(main); LockChain(n9); LockChain(s9);
        }

        OptimizationRunContext.Log($"CENTRAL_L_ROUTED machines={candidate.Placeables.Count} anchors={candidate.Space.FixedAnchors.Count} routes={candidate.Routes.Count}");
        return candidate;
    }
}
