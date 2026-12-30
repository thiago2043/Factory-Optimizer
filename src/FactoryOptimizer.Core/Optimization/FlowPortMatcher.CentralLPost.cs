using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public static partial class FlowPortMatcher
{
    /// <summary>
    /// Constrói deterministicamente todas as rotas do barramento centralizado em L com pós-processamento
    /// (<c>central_l_post</c>): 49 vendas (1 direta + 48 em quedas/esteiras compartilhadas), 2 acoplamentos
    /// empilhados entre processadores, 2 troncos empilhados terminando em árvores binárias de
    /// distribuição empilhada 1-&gt;2-&gt;4 para as 4 consumidoras finais, 2 desvios explícitos de
    /// retirada lateral, retiradas automáticas para os buffers restantes e 154 extratoras puras
    /// (77+77) pré-empilhadas em 12 empilhadores.
    /// </summary>
    private static FactoryLayout? TryRouteCentralLPostBus(
        FactoryCatalog catalog,
        PlacementResult placement,
        RoutingOptions options,
        IRoutingSolver router,
        CentralLPostBusSpec spec)
    {
        var registered = options.TransportPieces ?? [];
        var current = placement.Layout;
        var candidate = new FactoryLayout(current.Space, current.Ruleset, current.Physics);
        foreach (var entity in current.Placeables.Values) candidate.AddPlaceable(entity);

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

        int FindOutIdx(TransportPieceDef piece, Direction3D heading, BoundingBox3D box, Func<GridCoord3D, bool> exitPred)
        {
            if (!TryFindOrigin(piece, heading, box, out var orig)) return -1;
            for (int i = 0; i < piece.Connections!.Outputs.Count; i++)
            {
                var od = piece.Connections.Outputs[i];
                var exitLocal = od.Cell + (od.ExitOffset ?? GridCoord3D.Zero);
                if (exitPred(orig + TransportPieceDef.OrientOffset(exitLocal, heading)))
                    return i;
            }
            return -1;
        }

        bool TryCommitSiblingRoutes(IReadOnlyList<TransportRoute> routes, string logCtx)
        {
            var seen = new Dictionary<GridCoord3D, (string? PieceId, GridCoord3D? Origin, Direction3D? Heading, TransportSegmentKind Kind)>();
            foreach (var r in routes)
            {
                foreach (var c in r.Cells)
                {
                    var key = (c.PieceId, c.PieceOrigin, c.PieceHeading, c.Kind);
                    if (seen.TryGetValue(c.Cell, out var prev) && prev != key)
                    {
                        OptimizationRunContext.Log($"CENTRAL_L_POST sibling overlap {logCtx} cell={c.Cell} prev={prev} cur={key}");
                        return false;
                    }
                    seen[c.Cell] = key;
                }
            }
            foreach (var r in routes)
                CommitRoute(r);
            return true;
        }

        bool AddPiece(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, TransportPieceDef piece, Direction3D heading,
            BoundingBox3D box, int unitsPerVol, bool allowShared, string? logCtx = null,
            int? forcedOutIdx = null)
        {
            if (!TryFindOrigin(piece, heading, box, out var origin))
            {
                OptimizationRunContext.Log($"CENTRAL_L_POST bad box {logCtx} piece={piece.Id} h={heading} box={box}");
                return false;
            }

            if (forcedOutIdx is { } forcedCheck &&
                (forcedCheck < 0 || forcedCheck >= piece.Connections!.Outputs.Count))
            {
                OptimizationRunContext.Log($"CENTRAL_L_POST bad forcedOut {logCtx} piece={piece.Id} forced={forcedCheck}");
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
                OptimizationRunContext.Log($"CENTRAL_L_POST bad entry {logCtx} piece={piece.Id} h={heading} orig={origin} cands=[{candsDesc}]");
                return false;
            }

            var swept = piece.ProjectSweptCells(origin, heading);
            foreach (var c in swept)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || (!allowShared && (lockedCells.Contains(c) || own.Contains(c))))
                {
                    var occ = string.Join(",", candidate.GetPlaceableIdsAt(c).Concat(candidate.GetRouteIdsAt(c)));
                    OptimizationRunContext.Log($"CENTRAL_L_POST blocked {logCtx} piece={piece.Id} h={heading} bad={c} occ=[{occ}] box={box}");
                    return false;
                }
            }

            PatchPrevExit(cells, ref cursor, chosen.OutIdx);

            var orderedOutIndices = TransportTopology.OrderTransportOutputs(candidate, piece, heading).ToArray();
            int primaryOutIdx = forcedOutIdx ?? orderedOutIndices[0];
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

            var emitIndices = forcedOutIdx is { } forced ? new[] { forced } : orderedOutIndices;
            var nextCands = new List<(int OutIdx, WorldPort Port)>(emitIndices.Length);
            foreach (int oi in emitIndices)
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
                OptimizationRunContext.Log($"CENTRAL_L_POST bad join {logCtx} join={joinCoord} span={fullStart}..{fullEnd}");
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
                OptimizationRunContext.Log($"CENTRAL_L_POST drop miss {logCtx} startAir={startAir} cands=[{candsDesc}]");
                return false;
            }
            for (int y = startAir.Y; y >= endY; y--)
            {
                var air = new GridCoord3D(startAir.X, y, startAir.Z);
                if (!candidate.Space.Contains(air) || candidate.IsCellOccupiedByPlaceable(air) ||
                    candidate.Space.IsCellOccupiedByAnchor(air) || (!allowShared && (lockedCells.Contains(air) || own.Contains(air))))
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST blocked drop {logCtx} air={air}");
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

        List<TransportCell>? SliceFrom(List<TransportCell> chain, GridCoord3D joinCell, Direction3D inDir)
        {
            int idx = chain.FindIndex(c => c.Cell == joinCell);
            if (idx < 0)
            {
                OptimizationRunContext.Log($"CENTRAL_L_POST slice miss join={joinCell}");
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
            OptimizationRunContext.Log($"CENTRAL_L_POST merge miss {logCtx} cands=[{candsDesc}]");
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

        double consRate = spec.RecA.CyclesPerSecond(spec.ColA[0].Definition, 1) * spec.RecA.Outputs.Values.Max();
        if (spec.Post is { } outputStage && !RoutePostSales(outputStage)) return null;

        bool RoutePostSales(CentralLPostStage post)
        {
            string outItemId = post.OutputItem;
            var outChannel = ResolveChannel(outItemId);
            double postRate = post.Recipe.CyclesPerSecond(post.PostA[0].Definition, 1) * post.Recipe.Outputs.Values.Max();
            // =========================================================================================
            // 1. 49 rotas de saída das pós-processadoras para as 7 zonas de venda compartilhadas.
            // =========================================================================================
            bool AddDirectSale(MachineInstance m, FixedAnchor sellAnchor)
            {
                var outs = m.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
                var orderedOuts = TransportTopology.OrderMachineOutputs(candidate, m, outs).ToArray();
                var sellPorts = sellAnchor.GetExternalPorts()
                    .Where(p => p.Definition.Direction != PortDirection.Output).ToArray();
                foreach (var src in orderedOuts)
                {
                    var dst = sellPorts.FirstOrDefault(p => src.IsDirectlyConnectedTo(p));
                    if (dst.Definition is not null)
                    {
                        candidate.SetRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, postRate,
                            src, dst, Array.Empty<TransportCell>(), 0, isDirectCoupling: true));
                        return true;
                    }
                }
                OptimizationRunContext.Log($"CENTRAL_L_POST missing direct sell for {m.InstanceId}");
                return false;
            }

            bool AddDirectDropSale(MachineInstance m, FixedAnchor sellAnchor)
            {
                var src = GetPrimaryOut(m);
                var nb = src.ExternalNeighborCell;
                var sellPorts = sellAnchor.GetExternalPorts()
                    .Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == U).ToArray();
                var dst = sellPorts.FirstOrDefault(p => p.WorldCell.X == nb.X && p.WorldCell.Z == nb.Z && p.WorldCell.Y < nb.Y);
                if (dst.Definition is null)
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST missing drop sell for {m.InstanceId} nb={nb}");
                    return false;
                }
                var cs = new List<TransportCell>();
                var own = new HashSet<GridCoord3D>();
                double cost = 0;
                var cur = CentralLChainCursor.FromPort(src);
                if (!AddFreefall(cs, own, ref cost, ref cur, nb, dst.WorldCell.Y + 1, outChannel, 1, allowShared: true, $"sell-drop-{m.InstanceId}"))
                    return false;
                CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, postRate, src, dst, cs, cost));
                return true;
            }

            bool AddSharedDropSaleZ(MachineInstance m, FixedAnchor sellAnchor, int beltY, int fullStartDz, int fullEndDz, int fixedDx, Direction3D heading)
            {
                var src = GetPrimaryOut(m);
                var nb = src.ExternalNeighborCell;
                var cs = new List<TransportCell>();
                var own = new HashSet<GridCoord3D>();
                double cost = 0;
                var cur = CentralLChainCursor.FromPort(src);
                if (nb.Y > beltY)
                {
                    if (!AddFreefall(cs, own, ref cost, ref cur, nb, beltY + 1, outChannel, 1, allowShared: true, $"sell-z-d-{m.InstanceId}"))
                        return false;
                }
                if (!AddAlignedFlatRun(cs, own, ref cost, ref cur, oz + fullStartDz, oz + fullEndDz, nb.Z,
                        alongX: false, fixedOther: ox + fixedDx, y: beltY, heading, unitsPerVol: 1, allowShared: true, $"sell-z-{m.InstanceId}"))
                    return false;
                if (FindSellPortFromCursor(cs, ref cur, sellAnchor) is not { } dst)
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST bad sell-z end {m.InstanceId} exit={cur.Candidates[0].Port.ExternalNeighborCell}");
                    return false;
                }
                CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, postRate, src, dst, cs, cost));
                return true;
            }

            bool AddSharedDropSaleX(MachineInstance m, FixedAnchor sellAnchor, int beltY, int fullStartDx, int fullEndDx, int fixedDz, Direction3D heading)
            {
                var src = GetPrimaryOut(m);
                var nb = src.ExternalNeighborCell;
                var sellUp = sellAnchor.GetExternalPorts()
                    .FirstOrDefault(p => p.Definition.Direction != PortDirection.Output &&
                                         p.WorldFace == U && p.WorldCell.X == nb.X && p.WorldCell.Z == nb.Z && p.WorldCell.Y < nb.Y);
                if (sellUp.Definition is not null && nb.Y > sellUp.WorldCell.Y)
                    return AddDirectDropSale(m, sellAnchor);

                var cs = new List<TransportCell>();
                var own = new HashSet<GridCoord3D>();
                double cost = 0;
                var cur = CentralLChainCursor.FromPort(src);
                if (nb.Y > beltY)
                {
                    if (!AddFreefall(cs, own, ref cost, ref cur, nb, beltY + 1, outChannel, 1, allowShared: true, $"sell-x-d-{m.InstanceId}"))
                        return false;
                }
                if (!AddAlignedFlatRun(cs, own, ref cost, ref cur, ox + fullStartDx, ox + fullEndDx, nb.X,
                        alongX: true, fixedOther: oz + fixedDz, y: beltY, heading, unitsPerVol: 1, allowShared: true, $"sell-x-{m.InstanceId}"))
                    return false;
                if (FindSellPortFromCursor(cs, ref cur, sellAnchor) is not { } dst)
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST bad sell-x end {m.InstanceId} exit={cur.Candidates[0].Port.ExternalNeighborCell}");
                    return false;
                }
                CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, postRate, src, dst, cs, cost));
                return true;
            }

            // PostA (15): 14 direta, 3 e 10 queda direta, demais nos coletores X=0..1 Y=0.
            if (!AddDirectSale(post.PostA[14], post.SellA14) ||
                !AddDirectDropSale(post.PostA[3], post.SellAN) ||
                !AddDirectDropSale(post.PostA[10], post.SellAS))
                return false;
            for (int i = 0; i <= 2; i++)
                if (!AddSharedDropSaleZ(post.PostA[i], post.SellAN, oy, 6, 16, 0, S)) return false;
            for (int i = 4; i <= 6; i++)
                if (!AddSharedDropSaleZ(post.PostA[i], post.SellAN, oy, 31, 20, 0, N)) return false;
            for (int i = 7; i <= 9; i++)
                if (!AddSharedDropSaleZ(post.PostA[i], post.SellAS, oy, 34, 44, 0, S)) return false;
            for (int i = 11; i <= 13; i++)
                if (!AddSharedDropSaleZ(post.PostA[i], post.SellAS, oy, 59, 48, 0, N)) return false;

            // PostNE (3): coletor Z=28..29 Y=0 indo Oeste até SellNE (42..44,0,27..29).
            foreach (var mp in post.PostNE)
                if (!AddSharedDropSaleX(mp, post.SellNE, oy, 57, 45, 28, W)) return false;

            // PostNETop (1): esteira curta Sul para SellTop (48..50,11,20..22).
            {
                var m = post.PostNETop;
                var src = GetPrimaryOut(m);
                var cs = new List<TransportCell>();
                var own = new HashSet<GridCoord3D>();
                double cost = 0;
                var cur = CentralLChainCursor.FromPort(src);
                if (src.ExternalNeighborCell.X == ox + 52)
                {
                    if (!AddPiece(cs, own, ref cost, ref cur, belt1, W, B(52, oy + 11, 18, 1, 1, 2), 1, false, "sell-top-w2") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(51, oy + 11, 18, 1, 1, 2), 1, false, "sell-top-w1"))
                        return false;
                }
                if (!AddPiece(cs, own, ref cost, ref cur, belt1, S, B(50, oy + 11, 19, 2, 1, 1), 1, false, "sell-top-s") ||
                    FindSellPortFromCursor(cs, ref cur, post.SellTop) is not { } dstTop)
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST bad sell-top end {src.ExternalNeighborCell}");
                    return false;
                }
                CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, postRate, src, dstTop, cs, cost));
            }

            // Torre (30): coletores compartilhados em Y=4 (Oeste X=42..43, Leste X=58..59).
            for (int f = 0; f < 3; f++)
            {
                if (!AddDirectDropSale(post.TowerLeft[f][2], post.SellTW) ||
                    !AddDirectDropSale(post.TowerRight[f][2], post.SellTE))
                    return false;
                for (int k = 0; k <= 1; k++)
                {
                    if (!AddSharedDropSaleZ(post.TowerLeft[f][k], post.SellTW, d1, 2, 8, 42, S) ||
                        !AddSharedDropSaleZ(post.TowerRight[f][k], post.SellTE, d1, 0, 7, 58, S))
                        return false;
                }
                for (int k = 3; k <= 4; k++)
                {
                    if (!AddSharedDropSaleZ(post.TowerLeft[f][k], post.SellTW, d1, 19, 12, 42, N) ||
                        !AddSharedDropSaleZ(post.TowerRight[f][k], post.SellTE, d1, 17, 11, 58, N))
                        return false;
                }
            }
            return true;
        }

        // =========================================================================================
        // 2. Acoplamentos empilhados entre os 4 processadores centrais (Pre0->Final0, Pre1->Final1).
        // =========================================================================================
        var sampleExt0 = spec.MineGroups[CentralLPostMineGroup.C0_Z4_D1][0];
        var ext0Rec = catalog.Recipes[sampleExt0.AssignedRecipeIds[0]];
        double ext0Rate = ext0Rec.CyclesPerSecond(sampleExt0.Definition, 1) * ext0Rec.Outputs.Values.Max();
        var sampleExt1 = spec.MineGroups[CentralLPostMineGroup.C1_Z0E][0];
        var ext1Rec = catalog.Recipes[sampleExt1.AssignedRecipeIds[0]];
        double ext1Rate = ext1Rec.CyclesPerSecond(sampleExt1.Definition, 1) * ext1Rec.Outputs.Values.Max();
        double chain0Rate = 77 * ext0Rate;
        double chain1Rate = 77 * ext1Rate;

        var ch0 = ResolveChannel(spec.Item0);
        var ch1 = ResolveChannel(spec.Item1);
        var pkg0 = new PackageContents(spec.Item0, stackSize);
        var pkg1 = new PackageContents(spec.Item1, stackSize);

        string pre0OutItem = catalog.Recipes[spec.Pre0.AssignedRecipeIds[0]].Outputs.Keys.Single();
        var pre0Ch = ResolveChannel(pre0OutItem);
        var pkgPre0 = new PackageContents(pre0OutItem, stackSize);
        {
            var outs = spec.Pre0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
            var orderedOuts = TransportTopology.OrderMachineOutputs(candidate, spec.Pre0, outs).ToArray();
            var f0Ins = spec.Final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output).ToArray();
            WorldPort matchedSrc = default, matchedDst = default;
            foreach (var op in orderedOuts)
            {
                var ip = f0Ins.FirstOrDefault(p => op.IsDirectlyConnectedTo(p));
                if (ip.Definition is not null) { matchedSrc = op; matchedDst = ip; break; }
            }
            if (matchedSrc.Definition is null)
            {
                OptimizationRunContext.Log("CENTRAL_L_POST missing direct coupling Pre0->Final0");
                return null;
            }
            candidate.SetRoute(new TransportRoute("central-pre0-final0", pre0OutItem, pre0Ch, chain0Rate / stackSize,
                matchedSrc, matchedDst, Array.Empty<TransportCell>(), 0, isDirectCoupling: true, package: pkgPre0));
        }

        string pre1OutItem = catalog.Recipes[spec.Pre1.AssignedRecipeIds[0]].Outputs.Keys.Single();
        var pre1Ch = ResolveChannel(pre1OutItem);
        var pkgPre1 = new PackageContents(pre1OutItem, stackSize);
        {
            var src = GetPrimaryOut(spec.Pre1);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            if (src.ExternalNeighborCell.Z == oz + 20)
            {
                if (!AddPiece(cs, own, ref cost, ref cur, belt1, S, B(38, oy + 2, 20, 2, 1, 1), stackSize, false, "pre1-f1-s0"))
                    return null;
            }
            if (!AddPiece(cs, own, ref cost, ref cur, belt1, S, B(38, oy + 2, 21, 2, 1, 1), stackSize, false, "pre1-f1-s1") ||
                !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(38, oy + 2, 22, 2, 1, 1), stackSize, false, "pre1-f1-s2"))
                return null;
            if (!TrySelectMatchingExit(cs, ref cur, p => p.ExternalNeighborCell == G(39, oy + 2, 23), out _) ||
                FindMachineInput(spec.Final1, G(39, oy, 23), U) is not { } dstF1)
            {
                OptimizationRunContext.Log($"CENTRAL_L_POST missing Pre1->Final1 input at {G(39, oy, 23)}");
                return null;
            }
            CommitRoute(new TransportRoute("central-pre1-final1", pre1OutItem, pre1Ch, chain1Rate / stackSize,
                src, dstF1, cs, cost, package: pkgPre1));
        }

        // =========================================================================================
        // 3. Dois troncos empilhados (trunk-a Y=0..1 e trunk-b Y=2..3) com árvore binária 1->2->4
        //    em peças empilhadoras RoundRobin para as 4 consumidoras finais (NERN[3..4] e NERS[3..4]).
        // =========================================================================================
        var trunkASrc = GetPrimaryOut(spec.Final0);
        {
            var csPreA = new List<TransportCell>();
            var ownPreA = new HashSet<GridCoord3D>();
            double costPreA = 0;
            var curPreA = CentralLChainCursor.FromPort(trunkASrc);
            if (!AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, oz + 58, oz + 56, false, ox + 18, oy, N, stackSize, false, "ta-n0"))
                return null;
            for (int i = 8; i >= 0; i--)
            {
                int z = 2 + 6 * i;
                int xSouth = i % 2 == 0 ? 17 : 18;
                int xNorth = i % 2 == 0 ? 18 : 17;
                if (!AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, oz + z + 5, oz + z + 3, false, ox + xSouth, oy, N, stackSize, false, $"ta-c1s-{i}") ||
                    !AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, oz + z + 2, oz + z, false, ox + xNorth, oy, N, stackSize, false, $"ta-c1n-{i}"))
                    return null;
            }
            if (!AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, ox + 19, ox + 9, true, oz + 0, oy, W, stackSize, false, "ta-nw-w0") ||
                !AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, oz + 0, oz + 1, false, ox + 7, oy, S, stackSize, false, "ta-nw-s0", useOnlyBelt1: true) ||
                !AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, ox + 7, ox + 5, true, oz + 2, oy, W, stackSize, false, "ta-nw-w1") ||
                !AddPiece(csPreA, ownPreA, ref costPreA, ref curPreA, belt1, N, B(3, oy, 2, 2, 1, 1), stackSize, false, "ta-nw-n0") ||
                !AddPiece(csPreA, ownPreA, ref costPreA, ref curPreA, rampUp, E, B(4, oy, 0, 3, 3, 2), stackSize, false, "ta-nw-ru") ||
                !AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, ox + 7, ox + 26, true, oz + 0, oy + 3, E, stackSize, false, "ta-nw-e") ||
                !AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, oz + 0, oz + 9, false, ox + 27, oy + 3, S, stackSize, false, "ta-nw-s1") ||
                !AddFreefall(csPreA, ownPreA, ref costPreA, ref curPreA, G(27, oy + 3, 10), oy + 3, ch0, stackSize, false, "ta-d1") ||
                !AddPiece(csPreA, ownPreA, ref costPreA, ref curPreA, belt1, E, B(27, oy + 2, 10, 1, 1, 2), stackSize, false, "ta-e-d29a") ||
                !AddPiece(csPreA, ownPreA, ref costPreA, ref curPreA, belt1, E, B(28, oy + 2, 10, 1, 1, 2), stackSize, false, "ta-e-d29b") ||
                !AddFreefall(csPreA, ownPreA, ref costPreA, ref curPreA, G(29, oy + 2, 10), oy + 1, ch0, stackSize, false, "ta-d2") ||
                !AddPiece(csPreA, ownPreA, ref costPreA, ref curPreA, belt1, E, B(29, oy, 10, 1, 1, 2), stackSize, false, "ta-e-ne"))
                return null;
            for (int c = 0; c < 3; c++)
            {
                int x = 30 + 6 * c;
                int zWest = c % 2 == 0 ? 10 : 9;
                int zEast = c % 2 == 0 ? 9 : 10;
                if (!AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, ox + x, ox + x + 2, true, oz + zWest, oy, E, stackSize, false, $"ta-new-{c}") ||
                    !AddFlatRun(csPreA, ownPreA, ref costPreA, ref curPreA, ox + x + 3, ox + x + 5, true, oz + zEast, oy, E, stackSize, false, $"ta-nee-{c}"))
                    return null;
            }

            var stk1A = B(48, oy, 9, 2, 2, 2);
            var stk2Aa = B(53, oy, 8, 2, 2, 2);
            var stk2Ab = B(55, oy, 9, 2, 2, 2);
            int stk1A_oN = FindOutIdx(stackPacer, E, stk1A, p => p.Z == oz + 9);
            int stk1A_oS = FindOutIdx(stackPacer, E, stk1A, p => p.Z == oz + 10);
            int stk2Aa_oW = FindOutIdx(stackPacer, N, stk2Aa, p => p.X == ox + 53);
            int stk2Aa_oE = FindOutIdx(stackPacer, N, stk2Aa, p => p.X == ox + 54);
            int stk2Ab_oW = FindOutIdx(stackPacer, S, stk2Ab, p => p.X == ox + 55);
            int stk2Ab_oE = FindOutIdx(stackPacer, S, stk2Ab, p => p.X == ox + 56);
            if (stk1A_oN < 0 || stk1A_oS < 0 || stk2Aa_oW < 0 || stk2Aa_oE < 0 || stk2Ab_oW < 0 || stk2Ab_oE < 0)
            {
                OptimizationRunContext.Log("CENTRAL_L_POST bad trunk-a tail tree output indices");
                return null;
            }

            TransportRoute? BuildTrunkABranch(string suffix, bool branchNorth, bool isFirst, MachineInstance targetMachine, GridCoord3D expectedCell)
            {
                var cs = new List<TransportCell>(csPreA);
                var own = new HashSet<GridCoord3D>(ownPreA);
                double cost = costPreA;
                var cur = new CentralLChainCursor
                {
                    Candidates = new List<(int OutIdx, WorldPort Port)>(curPreA.Candidates),
                    PrevStartCellIdx = curPreA.PrevStartCellIdx,
                    PrevEndCellIdx = curPreA.PrevEndCellIdx
                };
                if (!AddPiece(cs, own, ref cost, ref cur, stackPacer, E, stk1A, stackSize, false, $"ta-stk1-{suffix}",
                        forcedOutIdx: branchNorth ? stk1A_oN : stk1A_oS))
                    return null;
                if (branchNorth)
                {
                    if (!AddFreefall(cs, own, ref cost, ref cur, G(50, oy + 1, 9), oy + 1, ch0, stackSize, false, $"ta-n-d0-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(50, oy, 8, 1, 1, 2), stackSize, false, $"ta-n1-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(51, oy, 9, 1, 1, 2), stackSize, false, $"ta-n2-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, N, B(52, oy, 10, 2, 1, 1), stackSize, false, $"ta-n3-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, stackPacer, N, stk2Aa, stackSize, false, $"ta-stk2a-{suffix}",
                            forcedOutIdx: isFirst ? stk2Aa_oW : stk2Aa_oE))
                        return null;
                }
                else
                {
                    if (!AddFreefall(cs, own, ref cost, ref cur, G(50, oy + 1, 10), oy + 1, ch0, stackSize, false, $"ta-s-d0-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(50, oy, 10, 1, 1, 2), stackSize, false, $"ta-s0-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt3, E, B(51, oy, 11, 3, 1, 2), stackSize, false, $"ta-s1-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt3, E, B(54, oy, 11, 3, 1, 2), stackSize, false, $"ta-s2-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(57, oy, 11, 1, 1, 2), stackSize, false, $"ta-s3-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, N, B(58, oy, 11, 2, 1, 1), stackSize, false, $"ta-s4-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, N, B(58, oy, 10, 2, 1, 1), stackSize, false, $"ta-s5-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(58, oy, 8, 1, 1, 2), stackSize, false, $"ta-s6-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(57, oy, 8, 1, 1, 2), stackSize, false, $"ta-s7-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(55, oy, 8, 2, 1, 1), stackSize, false, $"ta-s8-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, stackPacer, S, stk2Ab, stackSize, false, $"ta-stk2b-{suffix}",
                            forcedOutIdx: isFirst ? stk2Ab_oW : stk2Ab_oE))
                        return null;
                    if (isFirst)
                    {
                        if (!AddPiece(cs, own, ref cost, ref cur, belt1, W, B(55, oy + 1, 11, 1, 1, 2), stackSize, false, "ta-26-w1") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(54, oy + 1, 11, 1, 1, 2), stackSize, false, "ta-26-w2") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(52, oy + 1, 12, 2, 1, 1), stackSize, false, "ta-26-s1"))
                            return null;
                    }
                    else
                    {
                        if (!AddPiece(cs, own, ref cost, ref cur, belt1, E, B(56, oy + 1, 11, 1, 1, 2), stackSize, false, "ta-28-e1") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, E, B(57, oy + 1, 11, 1, 1, 2), stackSize, false, "ta-28-e2") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(58, oy + 1, 12, 2, 1, 1), stackSize, false, "ta-28-s1"))
                            return null;
                    }
                }
                if (FindBufPortFromCursor(cs, ref cur, targetMachine, spec.Item0) is not { } dst ||
                    dst.WorldCell != expectedCell || dst.WorldFace != U)
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST bad trunk-a-{suffix} tail exit={cur.Candidates[0].Port.ExternalNeighborCell} expected={expectedCell}");
                    return null;
                }
                return new TransportRoute($"trunk-a-{suffix}", spec.Item0, ch0, (chain0Rate / stackSize) * 0.25, trunkASrc, dst, cs, cost, package: pkg0);
            }

            if (BuildTrunkABranch("25", branchNorth: true, isFirst: true, spec.NERN[3], G(53, oy, 7)) is not { } ta25 ||
                BuildTrunkABranch("27", branchNorth: true, isFirst: false, spec.NERN[4], G(54, oy, 7)) is not { } ta27 ||
                BuildTrunkABranch("26", branchNorth: false, isFirst: true, spec.NERS[3], G(52, oy, 13)) is not { } ta26 ||
                BuildTrunkABranch("28", branchNorth: false, isFirst: false, spec.NERS[4], G(58, oy, 13)) is not { } ta28 ||
                !TryCommitSiblingRoutes([ta25, ta27, ta26, ta28], "trunk-a"))
                return null;
        }

        var trunkBSrc = GetPrimaryOut(spec.Final1);
        {
            var csPreB = new List<TransportCell>();
            var ownPreB = new HashSet<GridCoord3D>();
            double costPreB = 0;
            var curPreB = CentralLChainCursor.FromPort(trunkBSrc);
            if (!AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + 40, ox + 34, true, oz + 28, oy, W, stackSize, false, "tb-w0") ||
                !AddPiece(csPreB, ownPreB, ref costPreB, ref curPreB, rampUp, W, B(31, oy, 28, 3, 3, 2), stackSize, false, "tb-ru") ||
                !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + 30, ox + 29, true, oz + 28, oy + 3, W, stackSize, false, "tb-w1") ||
                !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, oz + 28, oz + 57, false, ox + 27, oy + 3, S, stackSize, false, "tb-s0") ||
                !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + 28, ox + 19, true, oz + 58, oy + 3, W, stackSize, false, "tb-w2") ||
                !AddFreefall(csPreB, ownPreB, ref costPreB, ref curPreB, G(18, oy + 3, 58), oy + 3, ch1, stackSize, false, "tb-d0") ||
                !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, oz + 58, oz + 56, false, ox + 18, oy + 2, N, stackSize, false, "tb-n0"))
                return null;
            for (int i = 8; i >= 0; i--)
            {
                int z = 2 + 6 * i;
                int xSouth = i % 2 == 0 ? 19 : 16;
                int xNorth = i % 2 == 0 ? 16 : 19;
                Direction3D jogDir = i % 2 == 0 ? W : E;
                int jogStart = i % 2 == 0 ? 20 : 16;
                int jogEnd = i % 2 == 0 ? 18 : 18;
                if (!AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, oz + z + 5, oz + z + 4, false, ox + xSouth, oy + 2, N, stackSize, false, $"tb-c1s-{i}", useOnlyBelt1: true) ||
                    !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + jogStart, ox + jogEnd, true, oz + z + 2, oy + 2, jogDir, stackSize, false, $"tb-c1j-{i}") ||
                    !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, oz + z + 3, oz + z, false, ox + xNorth, oy + 2, N, stackSize, false, $"tb-c1n-{i}"))
                    return null;
            }
            if (!AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + 16, ox + 27, true, oz + 0, oy + 2, E, stackSize, false, "tb-nw-e") ||
                !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, oz + 0, oz + 7, false, ox + 28, oy + 2, S, stackSize, false, "tb-nw-s"))
                return null;
            for (int c = 0; c < 3; c++)
            {
                int x = 30 + 6 * c;
                int zWest = c % 2 == 0 ? 8 : 11;
                int zEast = c % 2 == 0 ? 11 : 8;
                Direction3D jogDir = c % 2 == 0 ? S : N;
                int jogStart = c % 2 == 0 ? 8 : 12;
                int jogEnd = c % 2 == 0 ? 10 : 10;
                int startX = c == 0 ? x - 2 : x;
                if (!AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + startX, ox + x + 1, true, oz + zWest, oy + 2, E, stackSize, false, $"tb-new-{c}") ||
                    !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, oz + jogStart, oz + jogEnd, false, ox + x + 2, oy + 2, jogDir, stackSize, false, $"tb-nej-{c}") ||
                    !AddFlatRun(csPreB, ownPreB, ref costPreB, ref curPreB, ox + x + 2, ox + x + 5, true, oz + zEast, oy + 2, E, stackSize, false, $"tb-nee-{c}"))
                    return null;
            }
            if (!AddPiece(csPreB, ownPreB, ref costPreB, ref curPreB, belt3, E, B(48, oy + 2, 11, 3, 1, 2), stackSize, false, "tb-tail-e1") ||
                !AddPiece(csPreB, ownPreB, ref costPreB, ref curPreB, belt1, E, B(51, oy + 2, 11, 1, 1, 2), stackSize, false, "tb-tail-e2") ||
                !AddPiece(csPreB, ownPreB, ref costPreB, ref curPreB, belt1, N, B(52, oy + 2, 12, 2, 1, 1), stackSize, false, "tb-tail-n0"))
                return null;

            var stk1B = B(52, oy + 2, 10, 2, 2, 2);
            var stk2Ba = B(50, oy + 2, 8, 2, 2, 2);
            var stk2Bb = B(56, oy + 2, 8, 2, 2, 2);
            int stk1B_oW = FindOutIdx(stackPacer, N, stk1B, p => p.X == ox + 52);
            int stk1B_oE = FindOutIdx(stackPacer, N, stk1B, p => p.X == ox + 53);
            int stk2Ba_oN = FindOutIdx(stackPacer, W, stk2Ba, p => p.Z == oz + 8);
            int stk2Ba_oS = FindOutIdx(stackPacer, W, stk2Ba, p => p.Z == oz + 9);
            int stk2Bb_oN = FindOutIdx(stackPacer, E, stk2Bb, p => p.Z == oz + 8);
            int stk2Bb_oS = FindOutIdx(stackPacer, E, stk2Bb, p => p.Z == oz + 9);
            if (stk1B_oW < 0 || stk1B_oE < 0 || stk2Ba_oN < 0 || stk2Ba_oS < 0 || stk2Bb_oN < 0 || stk2Bb_oS < 0)
            {
                OptimizationRunContext.Log("CENTRAL_L_POST bad trunk-b tail tree output indices");
                return null;
            }

            TransportRoute? BuildTrunkBBranch(string suffix, bool branchWest, bool isNorth, MachineInstance targetMachine, GridCoord3D expectedCell)
            {
                var cs = new List<TransportCell>(csPreB);
                var own = new HashSet<GridCoord3D>(ownPreB);
                double cost = costPreB;
                var cur = new CentralLChainCursor
                {
                    Candidates = new List<(int OutIdx, WorldPort Port)>(curPreB.Candidates),
                    PrevStartCellIdx = curPreB.PrevStartCellIdx,
                    PrevEndCellIdx = curPreB.PrevEndCellIdx
                };
                if (!AddPiece(cs, own, ref cost, ref cur, stackPacer, N, stk1B, stackSize, false, $"tb-stk1-{suffix}",
                        forcedOutIdx: branchWest ? stk1B_oW : stk1B_oE))
                    return null;
                if (branchWest)
                {
                    if (!AddFreefall(cs, own, ref cost, ref cur, G(52, oy + 3, 9), oy + 3, ch1, stackSize, false, $"tb-w-d0-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(52, oy + 2, 8, 1, 1, 2), stackSize, false, $"tb-w0-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, stackPacer, W, stk2Ba, stackSize, false, $"tb-stk2a-{suffix}",
                            forcedOutIdx: isNorth ? stk2Ba_oN : stk2Ba_oS))
                        return null;
                    if (isNorth)
                    {
                        if (!AddFreefall(cs, own, ref cost, ref cur, G(49, oy + 3, 8), oy + 3, ch1, stackSize, false, "tb-25-d") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, N, B(48, oy + 2, 8, 2, 1, 1), stackSize, false, "tb-25-n"))
                            return null;
                    }
                    else
                    {
                        if (!AddPiece(cs, own, ref cost, ref cur, belt1, S, B(48, oy + 3, 9, 2, 1, 1), stackSize, false, "tb-26-s1") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt3, S, B(48, oy + 3, 10, 2, 1, 3), stackSize, false, "tb-26-s2"))
                            return null;
                    }
                }
                else
                {
                    if (!AddFreefall(cs, own, ref cost, ref cur, G(53, oy + 3, 9), oy + 3, ch1, stackSize, false, $"tb-e-d0-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, belt3, E, B(53, oy + 2, 8, 3, 1, 2), stackSize, false, $"tb-e3-{suffix}") ||
                        !AddPiece(cs, own, ref cost, ref cur, stackPacer, E, stk2Bb, stackSize, false, $"tb-stk2b-{suffix}",
                            forcedOutIdx: isNorth ? stk2Bb_oN : stk2Bb_oS))
                        return null;
                    if (isNorth)
                    {
                        if (!AddFreefall(cs, own, ref cost, ref cur, G(58, oy + 3, 8), oy + 3, ch1, stackSize, false, "tb-27-d") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, N, B(58, oy + 2, 8, 2, 1, 1), stackSize, false, "tb-27-n"))
                            return null;
                    }
                    else
                    {
                        if (!AddFreefall(cs, own, ref cost, ref cur, G(58, oy + 3, 9), oy + 3, ch1, stackSize, false, "tb-28-d") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(58, oy + 2, 9, 2, 1, 1), stackSize, false, "tb-28-s1") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(58, oy + 2, 10, 2, 1, 1), stackSize, false, "tb-28-s2") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(58, oy + 2, 11, 1, 1, 2), stackSize, false, "tb-28-w0") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(57, oy + 2, 11, 1, 1, 2), stackSize, false, "tb-28-w1") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, W, B(56, oy + 2, 11, 1, 1, 2), stackSize, false, "tb-28-w2") ||
                            !AddPiece(cs, own, ref cost, ref cur, belt1, S, B(54, oy + 2, 12, 2, 1, 1), stackSize, false, "tb-28-s3"))
                            return null;
                    }
                }
                if (FindBufPortFromCursor(cs, ref cur, targetMachine, spec.Item1) is not { } dst ||
                    dst.WorldCell != expectedCell || dst.WorldFace != U)
                {
                    OptimizationRunContext.Log($"CENTRAL_L_POST bad trunk-b-{suffix} tail exit={cur.Candidates[0].Port.ExternalNeighborCell} expected={expectedCell}");
                    return null;
                }
                return new TransportRoute($"trunk-b-{suffix}", spec.Item1, ch1, (chain1Rate / stackSize) * 0.25, trunkBSrc, dst, cs, cost, package: pkg1);
            }

            if (BuildTrunkBBranch("25", branchWest: true, isNorth: true, spec.NERN[3], G(48, oy, 7)) is not { } tb25 ||
                BuildTrunkBBranch("26", branchWest: true, isNorth: false, spec.NERS[3], G(48, oy, 13)) is not { } tb26 ||
                BuildTrunkBBranch("27", branchWest: false, isNorth: true, spec.NERN[4], G(58, oy, 7)) is not { } tb27 ||
                BuildTrunkBBranch("28", branchWest: false, isNorth: false, spec.NERS[4], G(54, oy, 13)) is not { } tb28 ||
                !TryCommitSiblingRoutes([tb25, tb26, tb27, tb28], "trunk-b"))
                return null;
        }

        if (spec.Post is { } inputStage && !RoutePostSupply(inputStage)) return null;

        bool RoutePostSupply(CentralLPostStage post)
        {
            string postInItem = spec.ConsumerOutputItem;
            var postInCh = ResolveChannel(postInItem);
            // =========================================================================================
            // 4. 4 redes de alimentação consumidoras duplas -> pós-processadoras (u=1).
            // =========================================================================================
            // 4a. Stream 0: ColA[0..8] -> PostA[13] (cauda em (6,0,59):East).
            {
                if (FindMachineInput(post.PostA[13], G(6, oy, 59), E) is not { } dstPA13) return false;
                var chain = new List<TransportCell>(); var co = new HashSet<GridCoord3D>(); double cc = 0;
                var cur = CentralLChainCursor.FromAirLanding(G(8, oy, 4), D);
                if (!AddFlatRun(chain, co, ref cc, ref cur, oz + 4, oz + 57, false, ox + 8, oy, S, 1, false, "st0-s") ||
                    !AddPiece(chain, co, ref cc, ref cur, belt1, W, B(8, oy, 58, 1, 1, 2), 1, false, "st0-turn") ||
                    !AddPiece(chain, co, ref cc, ref cur, belt1, W, B(7, oy, 58, 1, 1, 2), 1, false, "st0-w"))
                    return false;
                if (!BindMines(chain, spec.ColA, postInItem, postInCh, consRate, dstPA13))
                    return false;
                LockChain(chain);
            }

            // 4b. Stream 3: ColB[0] + NERN[0..4] -> T0R[0] (53,4,1):West.
            {
                if (FindMachineInput(post.TowerRight[0][0], G(53, d1, 1), W) is not { } dstT0R0) return false;
                var chain = new List<TransportCell>(); var co = new HashSet<GridCoord3D>(); double cc = 0;
                var cur = CentralLChainCursor.FromAirLanding(G(27, oy, 5), D);
                if (!AddFlatRun(chain, co, ref cc, ref cur, oz + 5, oz + 2, false, ox + 27, oy, N, 1, false, "st3-n0") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, ox + 27, ox + 55, true, oz + 0, oy, E, 1, false, "st3-e0") ||
                    !AddPiece(chain, co, ref cc, ref cur, rampUp, E, B(56, oy, 0, 3, 3, 2), 1, false, "st3-rua") ||
                    !AddPiece(chain, co, ref cc, ref cur, belt1, W, B(59, oy + 3, 0, 1, 1, 2), 1, false, "st3-w0") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, ox + 58, ox + 56, true, oz + 0, oy + 3, W, 1, false, "st3-w1") ||
                    !AddFreefall(chain, co, ref cc, ref cur, G(55, oy + 3, 1), oy + 2, postInCh, 1, false, "st3-d0") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, ox + 55, ox + 29, true, oz + 0, oy + 1, W, 1, false, "st3-w2") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, oz + 0, oz + 18, false, ox + 27, oy + 1, S, 1, false, "st3-s0") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, ox + 27, ox + 48, true, oz + 19, oy + 1, E, 1, false, "st3-e1") ||
                    !AddPiece(chain, co, ref cc, ref cur, rampUp, S, B(49, oy + 1, 20, 2, 3, 3), 1, false, "st3-rub") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, ox + 49, ox + 49, true, oz + 23, d1, E, 1, false, "st3-e2") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, oz + 24, oz + 2, false, ox + 50, d1, N, 1, false, "st3-n1") ||
                    !AddFlatRun(chain, co, ref cc, ref cur, ox + 50, ox + 52, true, oz + 0, d1, E, 1, false, "st3-e3", useOnlyBelt1: true))
                    return false;
                if (!BindMines(chain, spec.ColB.Take(1).Concat(spec.NERN), postInItem, postInCh, consRate, dstT0R0))
                    return false;
                LockChain(chain);
            }

            // 4c. Stream 2: ColB[3..8] -> T1R[0] (53,7,1):West.
            {
                if (FindMachineInput(post.TowerRight[1][0], G(53, oy + 7, 1), W) is not { } dstT1R0) return false;
                var main = new List<TransportCell>(); var mo = new HashSet<GridCoord3D>(); double mc = 0;
                var mCur = CentralLChainCursor.FromAirLanding(G(27, oy, 22), D);
                if (!AddFlatRun(main, mo, ref mc, ref mCur, oz + 22, oz + 27, false, ox + 27, oy, S, 1, false, "st2-s0") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, E, B(27, oy, 28, 1, 1, 2), 1, false, "st2-e-in") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, E, B(28, oy, 28, 3, 3, 2), 1, false, "st2-rua") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 31, ox + 47, true, oz + 28, oy + 3, E, 1, false, "st2-e0") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 29, oz + 25, false, ox + 48, oy + 3, N, 1, false, "st2-n0") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, N, B(47, oy + 3, 22, 2, 3, 3), 1, false, "st2-rub") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, E, B(47, oy + 6, 20, 3, 3, 2), 1, false, "st2-ruc") ||
                    !AddFreefall(main, mo, ref mc, ref mCur, G(50, oy + 9, 21), oy + 8, postInCh, 1, false, "st2-d0") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 21, oz + 2, false, ox + 50, oy + 7, N, 1, false, "st2-n1") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 50, ox + 52, true, oz + 0, oy + 7, E, 1, false, "st2-e1", useOnlyBelt1: true))
                    return false;

                var southBr = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
                var sCur = CentralLChainCursor.FromAirLanding(G(27, oy, 53), D);
                if (!AddFlatRun(southBr, so, ref sc, ref sCur, oz + 53, oz + 30, false, ox + 27, oy, N, 1, false, "st2-n-br") ||
                    !MergeInto(southBr, ref sCur, main, "st2-br->main"))
                    return false;

                if (!BindMines(main, [spec.ColB[3]], postInItem, postInCh, consRate, dstT1R0) ||
                    !BindMines(southBr, spec.ColB.Skip(4).Take(5), postInItem, postInCh, consRate, dstT1R0))
                    return false;
                LockChain(main); LockChain(southBr);
            }

            // 4d. Stream 1: ColB[1..2] + Dual29 + NERS[0..4] -> T2R[0] (53,10,1):West (passa em PostNE e PostNETop).
            {
                if (FindMachineInput(post.TowerRight[2][0], G(53, oy + 10, 1), W) is not { } dstT2R0) return false;
                var main = new List<TransportCell>(); var mo = new HashSet<GridCoord3D>(); double mc = 0;
                var mCur = CentralLChainCursor.FromAirLanding(G(27, oy, 10), D);
                if (!AddFlatRun(main, mo, ref mc, ref mCur, oz + 10, oz + 18, false, ox + 27, oy, S, 1, false, "st1-s0") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 27, ox + 57, true, oz + 19, oy, E, 1, false, "st1-e0") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 19, oz + 22, false, ox + 58, oy, S, 1, false, "st1-s1") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, W, B(58, oy, 23, 1, 1, 2), 1, false, "st1-w0") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 23, oz + 25, false, ox + 56, oy, S, 1, false, "st1-s2") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 56, ox + 57, true, oz + 26, oy, E, 1, false, "st1-e-in") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, N, B(58, oy, 25, 2, 3, 3), 1, false, "st1-rua") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 24, oz + 22, false, ox + 58, oy + 3, N, 1, false, "st1-n0") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 59, ox + 55, true, oz + 20, oy + 3, W, 1, false, "st1-w1") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, W, B(52, oy + 3, 20, 3, 3, 2), 1, false, "st1-rub") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 20, oz + 22, false, ox + 50, oy + 6, S, 1, false, "st1-s3") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 50, ox + 52, true, oz + 23, oy + 6, E, 1, false, "st1-e1") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, N, B(53, oy + 6, 24, 2, 1, 1), 1, false, "st1-n1z") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, N, B(53, oy + 6, 23, 2, 1, 1), 1, false, "st1-n1a") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, N, B(53, oy + 6, 22, 2, 1, 1), 1, false, "st1-n1b") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, W, B(52, oy + 6, 20, 3, 3, 2), 1, false, "st1-ruc") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, E, B(51, oy + 9, 20, 1, 1, 2), 1, false, "st1-turn") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, S, B(52, oy + 9, 21, 2, 1, 1), 1, false, "st1-s4") ||
                    !AddFreefall(main, mo, ref mc, ref mCur, G(52, oy + 9, 22), oy + 8, postInCh, 1, false, "st1-d0") ||
                    !AddPiece(main, mo, ref mc, ref mCur, belt1, S, B(51, oy + 7, 22, 2, 1, 1), 1, false, "st1-s5") ||
                    !AddPiece(main, mo, ref mc, ref mCur, rampUp, W, B(49, oy + 7, 23, 3, 3, 2), 1, false, "st1-rud") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 24, oz + 22, false, ox + 47, oy + 10, N, 1, false, "st1-n2", useOnlyBelt1: true) ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 47, ox + 49, true, oz + 20, oy + 10, E, 1, false, "st1-e2") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, oz + 21, oz + 2, false, ox + 50, oy + 10, N, 1, false, "st1-n3") ||
                    !AddFlatRun(main, mo, ref mc, ref mCur, ox + 50, ox + 52, true, oz + 0, oy + 10, E, 1, false, "st1-e3", useOnlyBelt1: true))
                    return false;

                var stream1Sources = spec.ColB.Skip(1).Take(2).Append(spec.Dual29).Concat(spec.NERS);
                if (!BindMines(main, stream1Sources, postInItem, postInCh, consRate, dstT2R0))
                    return false;
                LockChain(main);
            }
            return true;
        }

        // =========================================================================================
        // 5. 2 desvios explícitos de retirada lateral (Dual29 Item0 e Dual29 Item1).
        // =========================================================================================
        double tapRate = System.Math.Min(tap.MaxRatePerSecond, consRate);
        {
            // 5a. Dual29 Item0 a partir de trunk-a (27..28, 2, 10..11) -> limit S -> belt3/belt1 -> (30,0,26):Up.
            var targetCell = G(30, oy, 26);
            if (!TryFindOrigin(tap, S, B(27, oy + 2, 12, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt3, S, B(27, oy + 2, 14, 2, 1, 3), out var b3aOrigin) ||
                !TryFindOrigin(belt3, S, B(27, oy + 2, 17, 2, 1, 3), out var b3bOrigin) ||
                !TryFindOrigin(belt3, S, B(27, oy + 2, 20, 2, 1, 3), out var b3cOrigin) ||
                !TryFindOrigin(belt1, S, B(27, oy + 2, 23, 2, 1, 1), out var b1s1Origin) ||
                !TryFindOrigin(belt1, S, B(27, oy + 2, 24, 2, 1, 1), out var b1s2Origin) ||
                !TryFindOrigin(belt1, E, B(27, oy + 2, 25, 1, 1, 2), out var b1e1Origin) ||
                !TryFindOrigin(belt1, E, B(28, oy + 2, 25, 1, 1, 2), out var b1e2Origin) ||
                !TryFindOrigin(belt1, E, B(29, oy + 2, 25, 1, 1, 2), out var b1e3Origin) ||
                FindMachineInput(spec.Dual29, targetCell, U) is not { } dst)
            {
                OptimizationRunContext.Log("CENTRAL_L_POST Dual29 Item0 tap setup failed");
                return null;
            }
            int outWestIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, S)).X == ox + 27, -1);
            int outEastIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, S)).X == ox + 28, -1);
            var inWest = tap.LocalInputPorts.Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, S)).X == ox + 27);
            var inEast = tap.LocalInputPorts.Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, S)).X == ox + 28);
            if (outWestIdx < 0 || outEastIdx < 0 || inWest is not { } inW || inEast is not { } inE)
                return null;

            int b3SPrimary = TransportTopology.OrderTransportOutputs(candidate, belt3, S).First();
            int b1SPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, S).First();
            int b1EPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, E).First();
            double cost = tap.RoutingCost + belt3.RoutingCost * 3 + belt1.RoutingCost * 5;
            TransportCell[] BuildTail(GridCoord3D b3Entry) =>
                BuildPickupPieceSegments(belt3, b3aOrigin, S, b3SPrimary, b3Entry, D, sidePickup: false)
                    .Concat(BuildPickupPieceSegments(belt3, b3bOrigin, S, b3SPrimary, G(27, oy + 2, 17), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt3, b3cOrigin, S, b3SPrimary, G(27, oy + 2, 20), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1s1Origin, S, b1SPrimary, G(27, oy + 2, 23), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1s2Origin, S, b1SPrimary, G(27, oy + 2, 24), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1e1Origin, E, b1EPrimary, G(27, oy + 2, 25), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1e2Origin, E, b1EPrimary, G(28, oy + 2, 26), E, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1e3Origin, E, b1EPrimary, G(29, oy + 2, 26), E, sidePickup: false))
                    .ToArray();

            var rA = new TransportRoute("pickup-central-d29-a-a", spec.Item0, ch0, tapRate * 0.5, trunkASrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, S, outWestIdx, tapOrigin + TransportPieceDef.OrientOffset(inW.Cell, S), S, sidePickup: true)
                    .Concat(BuildTail(G(27, oy + 2, 14))).ToArray(), cost, customChannelId: tap.CustomChannelId);
            var rB = new TransportRoute("pickup-central-d29-a-b", spec.Item0, ch0, tapRate * 0.5, trunkASrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, S, outEastIdx, tapOrigin + TransportPieceDef.OrientOffset(inW.Cell, S), S, sidePickup: true)
                    .Concat(BuildTail(G(28, oy + 2, 14))).ToArray(), cost, customChannelId: tap.CustomChannelId);
            bool okA = SidePickupPlanner.IsConnected(candidate, rA, catalog.TransportPieces, out var fA);
            bool okB = SidePickupPlanner.IsConnected(candidate, rB, catalog.TransportPieces, out var fB);
            if (!okA || !okB)
            {
                OptimizationRunContext.Log($"CENTRAL_L_POST Dual29 Item0 disconnected: a={fA} b={fB}");
                return null;
            }
            CommitRoute(rA); CommitRoute(rB);
        }

        {
            // 5b. Dual29 Item1 a partir de trunk-b (34..40, 0, 28..29) -> limit N -> belt1 W -> (35,0,25):East.
            var targetCell = G(35, oy, 25);
            if (!TryFindOrigin(tap, N, B(36, oy, 26, 2, 2, 2), out var tapOrigin) ||
                !TryFindOrigin(belt1, W, B(37, oy, 24, 1, 1, 2), out var b1EOrigin) ||
                !TryFindOrigin(belt1, W, B(36, oy, 24, 1, 1, 2), out var b1WOrigin) ||
                FindMachineInput(spec.Dual29, targetCell, E) is not { } dst)
            {
                OptimizationRunContext.Log("CENTRAL_L_POST Dual29 Item1 tap setup failed");
                return null;
            }
            int outWestIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, N)).X == ox + 36, -1);
            int outEastIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                .FirstOrDefault(i => (tapOrigin + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, N)).X == ox + 37, -1);
            var inWest = tap.LocalInputPorts.Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, N)).X == ox + 36);
            var inEast = tap.LocalInputPorts.Select(p => (TransportPort?)p)
                .FirstOrDefault(p => (tapOrigin + TransportPieceDef.OrientOffset(p!.Value.Cell, N)).X == ox + 37);
            if (outWestIdx < 0 || outEastIdx < 0 || inWest is not { } inW || inEast is not { } inE)
                return null;

            int b1WPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, W).First();
            double cost = tap.RoutingCost + belt1.RoutingCost * 2;
            var rA = new TransportRoute("pickup-central-d29-b-a", spec.Item1, ch1, tapRate * 0.5, trunkBSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, N, outWestIdx, tapOrigin + TransportPieceDef.OrientOffset(inW.Cell, N), N, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1WOrigin, W, b1WPrimary, G(36, oy, 25), D, sidePickup: false))
                    .ToArray(), cost, customChannelId: tap.CustomChannelId);
            var rB = new TransportRoute("pickup-central-d29-b-b", spec.Item1, ch1, tapRate * 0.5, trunkBSrc, dst,
                BuildPickupPieceSegments(tap, tapOrigin, N, outEastIdx, tapOrigin + TransportPieceDef.OrientOffset(inE.Cell, N), N, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1EOrigin, W, b1WPrimary, G(37, oy, 25), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1WOrigin, W, b1WPrimary, G(36, oy, 25), W, sidePickup: false))
                    .ToArray(), cost + belt1.RoutingCost, customChannelId: tap.CustomChannelId);
            bool okA = SidePickupPlanner.IsConnected(candidate, rA, catalog.TransportPieces, out var fA);
            bool okB = SidePickupPlanner.IsConnected(candidate, rB, catalog.TransportPieces, out var fB);
            if (!okA || !okB)
            {
                OptimizationRunContext.Log($"CENTRAL_L_POST Dual29 Item1 disconnected: a={fA} b={fB}");
                return null;
            }
            CommitRoute(rA); CommitRoute(rB);
        }

        // =========================================================================================
        // 6. Retiradas laterais automáticas para todos os 107 buffers (29×2 duplos + 49 pós).
        //    Reserva temporariamente corredores das extratoras para impedir invasão lateral.
        // =========================================================================================
        var tempReserves = new List<string>();
        var raw0Ch = ResolveChannel(spec.Raw0);
        var raw1Ch = ResolveChannel(spec.Raw1);
        void AddTempReserve(string id, BoundingBox3D box, string itemId, FlowChannel ch)
        {
            var cells = new List<TransportCell>();
            for (int x = box.Min.X; x < box.MaxExclusive.X; x++)
                for (int y = box.Min.Y; y < box.MaxExclusive.Y; y++)
                    for (int z = box.Min.Z; z < box.MaxExclusive.Z; z++)
                    {
                        var c = new GridCoord3D(x, y, z);
                        if (candidate.Space.Contains(c) && !candidate.IsCellOccupiedByPlaceable(c) &&
                            !candidate.Space.IsCellOccupiedByAnchor(c) && candidate.GetRouteIdsAt(c).Count == 0)
                            cells.Add(new TransportCell(c, E, E, ch, TransportSegmentKind.BeltOrPipe, PieceId: null));
                    }
            if (cells.Count == 0) return;
            var dummyPort = new WorldPort(new PortDef("res", cells[0].Cell, E, PortDirection.Output, ch), cells[0].Cell, E);
            candidate.SetRoute(new TransportRoute(id, itemId, ch, 1, dummyPort, dummyPort, cells, 0));
            tempReserves.Add(id);
        }
        AddTempReserve("__clp_res_dhw", B(28, oy + 2, 30, 2, 1, 27), spec.Raw0, raw0Ch);
        AddTempReserve("__clp_res_thw", B(28, oy + 3, 18, 2, 1, 3), spec.Raw1, raw1Ch);
        AddTempReserve("__clp_res_c1z0_x8", B(8, oy + 1, 6, 2, 3, 23), spec.Raw1, raw1Ch);
        AddTempReserve("__clp_res_c1z0_x6", B(6, oy + 2, 5, 2, 2, 21), spec.Raw1, raw1Ch);
        AddTempReserve("__clp_res_nes", B(46, oy + 1, 20, 4, 3, 10), spec.Raw1, raw1Ch);

        int connectedPickups = SidePickupPlanner.Connect(candidate, catalog, registered);
        foreach (var id in tempReserves) candidate.RemoveRoute(id);

        var allDuals = spec.ColA.Concat(spec.ColB).Concat(spec.NERN).Concat(spec.NERS).Append(spec.Dual29).ToArray();
        var allPosts = spec.Post?.Machines ?? [];
        var usedTargets = candidate.Routes.Values.Select(r => r.TargetPort.Key).ToHashSet();
        var unserved = new List<string>();
        foreach (var m in allDuals.Concat(allPosts))
        {
            var rec = catalog.Recipes[m.AssignedRecipeIds[0]];
            foreach (var pos in rec.InputPositions)
            {
                var ports = m.GetExternalPorts()
                    .Where(p => m.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == pos.BufferId);
                if (!ports.Any(p => usedTargets.Contains(p.Key)))
                    unserved.Add($"{m.InstanceId}.{pos.BufferId}:{pos.ItemId}");
            }
        }
        OptimizationRunContext.Log($"CENTRAL_L_POST sidePickups={connectedPickups} unserved={unserved.Count}" +
            (unserved.Count > 0 ? " [" + string.Join(", ", unserved.Take(20)) + "]" : ""));
        if (unserved.Count > 0) return null;

        foreach (var r in candidate.Routes.Values)
            foreach (var c in r.Cells)
                lockedCells.Add(c.Cell);

        // =========================================================================================
        // 7. 154 extratoras puras (77 Chain0 -> Pre0 via 6 empilhadores; 77 Chain1 -> Pre1 via 6).
        // =========================================================================================
        var mg = spec.MineGroups;

        // 7a. Chain 0 (77 extratoras -> dHw X=28..29 Y=2 -> Pre0 (28,0,57):Up)
        {
            if (FindMachineInput(spec.Pre0, G(28, oy, 57), U) is not { } dstPre0) return null;
            var dHw = new List<TransportCell>(); var ho = new HashSet<GridCoord3D>(); double hc = 0;
            var hCur = CentralLChainCursor.FromAirLanding(G(29, oy + 2, 30), D);
            if (!AddFlatRun(dHw, ho, ref hc, ref hCur, oz + 30, oz + 56, false, ox + 28, oy + 2, S, stackSize, false, "dhw-s"))
                return null;
            LockChain(dHw);

            var deckChains = new Dictionary<(int C1, int Dy), List<TransportCell>>();
            foreach (var (c1, d1g, d2g) in new[]
            {
                (53, CentralLPostMineGroup.C0_Z4_D1, CentralLPostMineGroup.C0_Z4_D2),
                (41, CentralLPostMineGroup.C0_Z3_D1, CentralLPostMineGroup.C0_Z3_D2),
                (29, CentralLPostMineGroup.C0_Z2_D1, CentralLPostMineGroup.C0_Z2_D2)
            })
            {
                int c2 = c1 + 1;
                var drop = new List<TransportCell>(); var drO = new HashSet<GridCoord3D>(); double drC = 0;
                var drCur = CentralLChainCursor.FromAirLanding(G(29, oy + 13, c2), D);
                if (!AddFreefall(drop, drO, ref drC, ref drCur, G(29, oy + 13, c2), oy + 8, raw0Ch, stackSize, false, $"c0-{c1}-drop1") ||
                    !AddPiece(drop, drO, ref drC, ref drCur, belt1, W, B(29, oy + 7, c1, 1, 1, 2), stackSize, false, $"c0-{c1}-relay1") ||
                    !AddFreefall(drop, drO, ref drC, ref drCur, G(28, oy + 7, c2), oy + 7, raw0Ch, stackSize, false, $"c0-{c1}-dropm") ||
                    !AddPiece(drop, drO, ref drC, ref drCur, belt1, E, B(28, oy + 6, c1, 1, 1, 2), stackSize, false, $"c0-{c1}-relay2") ||
                    !AddFreefall(drop, drO, ref drC, ref drCur, G(29, oy + 6, c2), oy + 3, raw0Ch, stackSize, false, $"c0-{c1}-drop2") ||
                    !MergeInto(drop, ref drCur, dHw, $"c0-{c1}-drop->dhw"))
                    return null;
                LockChain(drop);

                foreach (var (dy, grp) in new[] { (d1, d1g), (d2, d2g) })
                {
                    var stk = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
                    var sCur = CentralLChainCursor.FromAirLanding(G(21, dy + 3, c2), D);
                    if (!AddPiece(stk, so, ref sc, ref sCur, belt1, E, B(21, dy + 3, c1, 1, 1, 2), 1, false, $"c0-{c1}-{dy}-b1") ||
                        !AddPiece(stk, so, ref sc, ref sCur, stackPacer, E, B(22, dy + 3, c1, 2, 2, 2), stackSize, false, $"c0-{c1}-{dy}-stk") ||
                        !AddFlatRun(stk, so, ref sc, ref sCur, ox + 24, ox + 28, true, oz + c1, dy + 4, E, stackSize, false, $"c0-{c1}-{dy}-e") ||
                        !MergeInto(stk, ref sCur, drop, $"c0-{c1}-{dy}->drop"))
                        return null;

                    var wBr = new List<TransportCell>(); var wo = new HashSet<GridCoord3D>(); double wc = 0;
                    var wCur = CentralLChainCursor.FromAirLanding(G(2, dy, c1), S);
                    if (!AddFlatRun(wBr, wo, ref wc, ref wCur, ox + 2, ox + 17, true, oz + c1, dy, E, 1, false, $"c0-{c1}-{dy}-we") ||
                        !AddPiece(wBr, wo, ref wc, ref wCur, rampUp, E, B(18, dy, c1, 3, 3, 2), 1, false, $"c0-{c1}-{dy}-re") ||
                        !MergeInto(wBr, ref wCur, stk, $"c0-{c1}-{dy}-w->stk"))
                        return null;

                    var eBr = new List<TransportCell>(); var eo = new HashSet<GridCoord3D>(); double ec = 0;
                    var eCur = CentralLChainCursor.FromAirLanding(G(27, dy, c1), S);
                    if (!AddFlatRun(eBr, eo, ref ec, ref eCur, ox + 27, ox + 25, true, oz + c1, dy, W, 1, false, $"c0-{c1}-{dy}-ew") ||
                        !AddPiece(eBr, eo, ref ec, ref eCur, rampUp, W, B(22, dy, c1, 3, 3, 2), 1, false, $"c0-{c1}-{dy}-rw") ||
                        !MergeInto(eBr, ref eCur, stk, $"c0-{c1}-{dy}-e->stk"))
                        return null;

                    if (!BindMines(wBr, mg[grp].Where(m => m.Origin.X <= ox + 15), spec.Raw0, raw0Ch, ext0Rate, dstPre0) ||
                        !BindMines(eBr, mg[grp].Where(m => m.Origin.X >= ox + 20), spec.Raw0, raw0Ch, ext0Rate, dstPre0))
                        return null;
                    LockChain(stk); LockChain(wBr); LockChain(eBr);
                    deckChains[(c1, dy)] = wBr;
                }
            }

            // C0_Z1 (5 extratoras) -> funde desempilhado em Z2_D1 (8..9,4,29) (12+5 = 17 <= 18).
            var z2d1 = deckChains[(29, d1)];
            var z1Main = new List<TransportCell>(); var zmO = new HashSet<GridCoord3D>(); double zmC = 0;
            var zmCur = CentralLChainCursor.FromAirLanding(G(6, oy + 2, 19), D);
            if (!AddFlatRun(z1Main, zmO, ref zmC, ref zmCur, ox + 6, ox + 6, true, oz + 18, oy + 2, E, 1, false, "c0z1-e") ||
                !AddFlatRun(z1Main, zmO, ref zmC, ref zmCur, oz + 18, oz + 24, false, ox + 7, oy + 2, S, 1, false, "c0z1-s") ||
                !AddFreefall(z1Main, zmO, ref zmC, ref zmCur, G(8, oy + 2, 25), oy + 2, raw0Ch, 1, false, "c0z1-d") ||
                !AddPiece(z1Main, zmO, ref zmC, ref zmCur, belt1, S, B(8, oy + 1, 25, 2, 1, 1), 1, false, "c0z1-b1") ||
                !AddPiece(z1Main, zmO, ref zmC, ref zmCur, rampUp, S, B(8, oy + 1, 26, 2, 3, 3), 1, false, "c0z1-ru") ||
                !MergeInto(z1Main, ref zmCur, z2d1, "c0z1->z2d1"))
                return null;

            var z1D1 = new List<TransportCell>(); var d1O = new HashSet<GridCoord3D>(); double d1C = 0;
            var d1Cur = CentralLChainCursor.FromAirLanding(G(2, d1, 17), S);
            if (!AddFlatRun(z1D1, d1O, ref d1C, ref d1Cur, ox + 2, ox + 5, true, oz + 17, d1, E, 1, false, "c0z1-d1e") ||
                !AddFreefall(z1D1, d1O, ref d1C, ref d1Cur, G(6, d1, 18), d1, raw0Ch, 1, false, "c0z1-d1d") ||
                !AddPiece(z1D1, d1O, ref d1C, ref d1Cur, belt1, S, B(6, oy + 3, 18, 2, 1, 1), 1, false, "c0z1-d1s") ||
                !AddFreefall(z1D1, d1O, ref d1C, ref d1Cur, G(6, oy + 3, 19), oy + 3, raw0Ch, 1, false, "c0z1-d1d2") ||
                !MergeInto(z1D1, ref d1Cur, z1Main, "c0z1-d1->main"))
                return null;

            var z1D2 = new List<TransportCell>(); var d2O = new HashSet<GridCoord3D>(); double d2C = 0;
            var d2Cur = CentralLChainCursor.FromAirLanding(G(2, d2, 17), S);
            if (!AddPiece(z1D2, d2O, ref d2C, ref d2Cur, belt1, E, B(2, d2, 17, 1, 1, 2), 1, false, "c0z1-d2e") ||
                !AddFreefall(z1D2, d2O, ref d2C, ref d2Cur, G(3, d2, 18), d1 + 1, raw0Ch, 1, false, "c0z1-d2d") ||
                !MergeInto(z1D2, ref d2Cur, z1D1, "c0z1-d2->d1"))
                return null;

            var m5 = mg[CentralLPostMineGroup.C0_Z1].First(m => m.Origin.X == ox + 5);
            var sr5 = GetPrimaryOut(m5);
            var z1X5 = new List<TransportCell>(); var x5O = new HashSet<GridCoord3D>(); double x5C = 0;
            var x5Cur = CentralLChainCursor.FromPort(sr5);
            if (!AddFreefall(z1X5, x5O, ref x5C, ref x5Cur, sr5.ExternalNeighborCell, d1, raw0Ch, 1, false, "c0z1-x5d") ||
                !MergeInto(z1X5, ref x5Cur, z1D1, "c0z1-x5->d1"))
                return null;
            candidate.SetRoute(new TransportRoute($"mine-{m5.InstanceId}", spec.Raw0, raw0Ch, ext0Rate, sr5, dstPre0, z1X5, x5C));

            if (!BindMines(z1D1, mg[CentralLPostMineGroup.C0_Z1].Where(m => m.Origin.X == ox && m.Origin.Y == d1), spec.Raw0, raw0Ch, ext0Rate, dstPre0) ||
                !BindMines(z1D2, mg[CentralLPostMineGroup.C0_Z1].Where(m => m.Origin.X == ox && m.Origin.Y == d2), spec.Raw0, raw0Ch, ext0Rate, dstPre0))
                return null;
            LockChain(z1Main); LockChain(z1D1); LockChain(z1D2); LockChain(z1X5);
        }

        // 7b. Chain 1 (77 extratoras -> tHw -> Pre1 (40,2,20):Up e C1_NES -> Pre1 (44,2,21):East)
        {
            if (FindMachineInput(spec.Pre1, G(40, oy + 2, 20), U) is not { } dstPre1U ||
                FindMachineInput(spec.Pre1, G(44, oy + 2, 21), E) is not { } dstPre1E)
                return null;

            var tHw = new List<TransportCell>(); var tho = new HashSet<GridCoord3D>(); double thc = 0;
            var thCur = CentralLChainCursor.FromAirLanding(G(29, oy + 3, 18), D);
            if (!AddPiece(tHw, tho, ref thc, ref thCur, belt1, S, B(28, oy + 3, 18, 2, 1, 1), stackSize, false, "thw-s") ||
                !AddFlatRun(tHw, tho, ref thc, ref thCur, ox + 28, ox + 39, true, oz + 19, oy + 3, E, stackSize, false, "thw-e"))
                return null;
            LockChain(tHw);

            // C1_Z0E (16) -> empilhador W (10..11,4..5,5..6) -> Y=1 Sul -> 3 rampas -> Y=10 Leste -> queda (29,10..4,18) -> tHw.
            var z0eLow = new List<TransportCell>(); var z0lO = new HashSet<GridCoord3D>(); double z0lC = 0;
            var z0lCur = CentralLChainCursor.FromAirLanding(G(8, oy + 5, 6), D);
            if (!AddFreefall(z0eLow, z0lO, ref z0lC, ref z0lCur, G(8, oy + 5, 6), oy + 2, raw1Ch, stackSize, false, "c1z0e-d") ||
                !AddFlatRun(z0eLow, z0lO, ref z0lC, ref z0lCur, oz + 6, oz + 13, false, ox + 8, oy + 1, S, stackSize, false, "c1z0e-s") ||
                !AddPiece(z0eLow, z0lO, ref z0lC, ref z0lCur, rampUp, S, B(8, oy + 1, 14, 2, 3, 3), stackSize, false, "c1z0e-rus") ||
                !AddPiece(z0eLow, z0lO, ref z0lC, ref z0lCur, rampUp, E, B(8, oy + 4, 17, 3, 3, 2), stackSize, false, "c1z0e-ru1") ||
                !AddPiece(z0eLow, z0lO, ref z0lC, ref z0lCur, belt1, W, B(11, oy + 7, 17, 1, 1, 2), stackSize, false, "c1z0e-turn1") ||
                !AddPiece(z0eLow, z0lO, ref z0lC, ref z0lCur, rampUp, W, B(8, oy + 7, 17, 3, 3, 2), stackSize, false, "c1z0e-ru2") ||
                !AddPiece(z0eLow, z0lO, ref z0lC, ref z0lCur, belt1, E, B(7, oy + 10, 17, 1, 1, 2), stackSize, false, "c1z0e-turn2") ||
                !AddFlatRun(z0eLow, z0lO, ref z0lC, ref z0lCur, ox + 8, ox + 28, true, oz + 17, oy + 10, E, stackSize, false, "c1z0e-e10") ||
                !AddFreefall(z0eLow, z0lO, ref z0lC, ref z0lCur, G(29, oy + 10, 18), oy + 4, raw1Ch, stackSize, false, "c1z0e-d3") ||
                !MergeInto(z0eLow, ref z0lCur, tHw, "c1z0e->thw"))
                return null;

            var z0eD1 = new List<TransportCell>(); var ze1O = new HashSet<GridCoord3D>(); double ze1C = 0;
            var ze1Cur = CentralLChainCursor.FromAirLanding(G(28, d1, 6), D);
            if (!AddFlatRun(z0eD1, ze1O, ref ze1C, ref ze1Cur, ox + 28, ox + 12, true, oz + 5, d1, W, 1, false, "c1z0e-d1w") ||
                !AddPiece(z0eD1, ze1O, ref ze1C, ref ze1Cur, stackPacer, W, B(10, d1, 5, 2, 2, 2), stackSize, false, "c1z0e-stk") ||
                !AddPiece(z0eD1, ze1O, ref ze1C, ref ze1Cur, belt1, W, B(9, oy + 5, 5, 1, 1, 2), stackSize, false, "c1z0e-b1") ||
                !MergeInto(z0eD1, ref ze1Cur, z0eLow, "c1z0e-d1->low"))
                return null;

            var z0eD2 = new List<TransportCell>(); var ze2O = new HashSet<GridCoord3D>(); double ze2C = 0;
            var ze2Cur = CentralLChainCursor.FromAirLanding(G(12, d2, 5), S);
            if (!AddFlatRun(z0eD2, ze2O, ref ze2C, ref ze2Cur, ox + 12, ox + 27, true, oz + 5, d2, E, 1, false, "c1z0e-d2e") ||
                !AddFreefall(z0eD2, ze2O, ref ze2C, ref ze2Cur, G(28, d2, 6), d1 + 1, raw1Ch, 1, false, "c1z0e-d2d") ||
                !MergeInto(z0eD2, ref ze2Cur, z0eD1, "c1z0e-d2->d1"))
                return null;

            if (!BindMines(z0eD1, mg[CentralLPostMineGroup.C1_Z0E].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(z0eD2, mg[CentralLPostMineGroup.C1_Z0E].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPre1U))
                return null;
            LockChain(z0eLow); LockChain(z0eD1); LockChain(z0eD2);

            // C1_Z0W (8) + C1_Z1X5 (3) = 11 -> empilhador N (8..9,2..3,10..11) -> funde em z0eLow (9,2,8).
            var z0wStk = new List<TransportCell>(); var zwSO = new HashSet<GridCoord3D>(); double zwSC = 0;
            var zwSCur = CentralLChainCursor.FromAirLanding(G(6, oy + 2, 12), S);
            if (!AddFlatRun(z0wStk, zwSO, ref zwSC, ref zwSCur, ox + 6, ox + 7, true, oz + 12, oy + 2, E, 1, false, "c1z0w-e-in", useOnlyBelt1: true) ||
                !AddPiece(z0wStk, zwSO, ref zwSC, ref zwSCur, belt1, N, B(8, oy + 2, 13, 2, 1, 1), 1, false, "c1z0w-n-in0") ||
                !AddPiece(z0wStk, zwSO, ref zwSC, ref zwSCur, belt1, N, B(8, oy + 2, 12, 2, 1, 1), 1, false, "c1z0w-n-in") ||
                !AddPiece(z0wStk, zwSO, ref zwSC, ref zwSCur, stackPacer, N, B(8, oy + 2, 10, 2, 2, 2), stackSize, false, "c1z0w-stk") ||
                !AddPiece(z0wStk, zwSO, ref zwSC, ref zwSCur, belt1, N, B(8, oy + 3, 9, 2, 1, 1), stackSize, false, "c1z0w-b1") ||
                !AddFreefall(z0wStk, zwSO, ref zwSC, ref zwSCur, G(8, oy + 3, 8), oy + 2, raw1Ch, stackSize, false, "c1z0w-d") ||
                !MergeInto(z0wStk, ref zwSCur, z0eLow, "c1z0w-stk->z0e"))
                return null;

            var z0wRun = new List<TransportCell>(); var zwRO = new HashSet<GridCoord3D>(); double zwRC = 0;
            var zwRCur = CentralLChainCursor.FromAirLanding(G(7, oy + 3, 5), D);
            if (!AddPiece(z0wRun, zwRO, ref zwRC, ref zwRCur, belt1, S, B(6, oy + 3, 5, 2, 1, 1), 1, false, "c1z0w-s0") ||
                !AddPiece(z0wRun, zwRO, ref zwRC, ref zwRCur, belt1, S, B(6, oy + 3, 6, 2, 1, 1), 1, false, "c1z0w-s1") ||
                !AddFreefall(z0wRun, zwRO, ref zwRC, ref zwRCur, G(6, oy + 3, 7), oy + 3, raw1Ch, 1, false, "c1z0w-d0") ||
                !AddFlatRun(z0wRun, zwRO, ref zwRC, ref zwRCur, oz + 7, oz + 11, false, ox + 6, oy + 2, S, 1, false, "c1z0w-s") ||
                !MergeInto(z0wRun, ref zwRCur, z0wStk, "c1z0w-run->stk"))
                return null;

            var z0wD1 = new List<TransportCell>(); var zw1O = new HashSet<GridCoord3D>(); double zw1C = 0;
            var zw1Cur = CentralLChainCursor.FromAirLanding(G(1, d1, 6), D);
            if (!AddFlatRun(z0wD1, zw1O, ref zw1C, ref zw1Cur, ox + 1, ox + 5, true, oz + 5, d1, E, 1, false, "c1z0w-d1e") ||
                !AddFreefall(z0wD1, zw1O, ref zw1C, ref zw1Cur, G(6, d1, 6), d1, raw1Ch, 1, false, "c1z0w-d1d") ||
                !MergeInto(z0wD1, ref zw1Cur, z0wRun, "c1z0w-d1->run"))
                return null;

            var z0wD2 = new List<TransportCell>(); var zw2O = new HashSet<GridCoord3D>(); double zw2C = 0;
            var zw2Cur = CentralLChainCursor.FromAirLanding(G(7, d2, 5), S);
            if (!AddFlatRun(z0wD2, zw2O, ref zw2C, ref zw2Cur, ox + 7, ox + 2, true, oz + 5, d2, W, 1, false, "c1z0w-d2w") ||
                !AddFreefall(z0wD2, zw2O, ref zw2C, ref zw2Cur, G(1, d2, 6), d1 + 1, raw1Ch, 1, false, "c1z0w-d2d") ||
                !MergeInto(z0wD2, ref zw2Cur, z0wD1, "c1z0w-d2->d1"))
                return null;

            var z1x5Low = new List<TransportCell>(); var x5LO = new HashSet<GridCoord3D>(); double x5LC = 0;
            var x5LCur = CentralLChainCursor.FromAirLanding(G(6, oy + 3, 17), D);
            if (!AddPiece(z1x5Low, x5LO, ref x5LC, ref x5LCur, belt1, N, B(6, oy + 3, 17, 2, 1, 1), 1, false, "c1z1x5-n0") ||
                !AddFreefall(z1x5Low, x5LO, ref x5LC, ref x5LCur, G(6, oy + 3, 16), oy + 3, raw1Ch, 1, false, "c1z1x5-d0") ||
                !AddFlatRun(z1x5Low, x5LO, ref x5LC, ref x5LCur, oz + 16, oz + 14, false, ox + 6, oy + 2, N, 1, false, "c1z1x5-n") ||
                !MergeInto(z1x5Low, ref x5LCur, z0wStk, "c1z1x5->stk"))
                return null;

            var z1x5High = new List<TransportCell>(); var x5HO = new HashSet<GridCoord3D>(); double x5HC = 0;
            var x5HCur = CentralLChainCursor.FromAirLanding(G(7, d2, 17), S);
            if (!AddPiece(z1x5High, x5HO, ref x5HC, ref x5HCur, belt1, W, B(7, d2, 17, 1, 1, 2), 1, false, "c1z1x5-hw") ||
                !AddFreefall(z1x5High, x5HO, ref x5HC, ref x5HCur, G(6, d2, 18), d2, raw1Ch, 1, false, "c1z1x5-hd1") ||
                !AddPiece(z1x5High, x5HO, ref x5HC, ref x5HCur, belt1, N, B(6, oy + 8, 18, 2, 1, 1), 1, false, "c1z1x5-hn") ||
                !AddFreefall(z1x5High, x5HO, ref x5HC, ref x5HCur, G(6, oy + 8, 17), oy + 4, raw1Ch, 1, false, "c1z1x5-hd2") ||
                !MergeInto(z1x5High, ref x5HCur, z1x5Low, "c1z1x5-h->low"))
                return null;

            if (!BindMines(z0wD1, mg[CentralLPostMineGroup.C1_Z0W].Where(m => m.Origin.Y == d1 && m.Origin.X == ox), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(z0wD2, mg[CentralLPostMineGroup.C1_Z0W].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(z1x5High, mg[CentralLPostMineGroup.C1_Z1X5].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPre1U))
                return null;

            foreach (var mDrop in mg[CentralLPostMineGroup.C1_Z0W].Where(m => m.Origin.Y == d1 && m.Origin.X == ox + 5))
            {
                var sr = GetPrimaryOut(mDrop);
                var dCells = new List<TransportCell>(); var dOwn = new HashSet<GridCoord3D>(); double dCost = 0;
                var dCur = CentralLChainCursor.FromPort(sr);
                if (!AddFreefall(dCells, dOwn, ref dCost, ref dCur, sr.ExternalNeighborCell, d1, raw1Ch, 1, false, $"c1z0w-x5d-{mDrop.InstanceId}") ||
                    !MergeInto(dCells, ref dCur, z0wRun, $"c1z0w-x5->{mDrop.InstanceId}"))
                    return null;
                candidate.SetRoute(new TransportRoute($"mine-{mDrop.InstanceId}", spec.Raw1, raw1Ch, ext1Rate, sr, dstPre1U, dCells, dCost));
                LockChain(dCells);
            }
            foreach (var mDrop in mg[CentralLPostMineGroup.C1_Z1X5].Where(m => m.Origin.Y == d1))
            {
                var sr = GetPrimaryOut(mDrop);
                var dCells = new List<TransportCell>(); var dOwn = new HashSet<GridCoord3D>(); double dCost = 0;
                var dCur = CentralLChainCursor.FromPort(sr);
                if (!AddFreefall(dCells, dOwn, ref dCost, ref dCur, sr.ExternalNeighborCell, d1, raw1Ch, 1, false, $"c1z1x5-d1-{mDrop.InstanceId}") ||
                    !MergeInto(dCells, ref dCur, z1x5Low, $"c1z1x5-d1->{mDrop.InstanceId}"))
                    return null;
                candidate.SetRoute(new TransportRoute($"mine-{mDrop.InstanceId}", spec.Raw1, raw1Ch, ext1Rate, sr, dstPre1U, dCells, dCost));
                LockChain(dCells);
            }
            LockChain(z0wStk); LockChain(z0wRun); LockChain(z0wD1); LockChain(z0wD2); LockChain(z1x5Low); LockChain(z1x5High);

            // C1_Z1 rest (16: X=10..25 D1+D2) -> empilhador E (22..23,7..8,17..18) -> funde em z0eLow (29,8,18).
            var z1Stk = new List<TransportCell>(); var z1sO = new HashSet<GridCoord3D>(); double z1sC = 0;
            var z1sCur = CentralLChainCursor.FromAirLanding(G(21, oy + 7, 18), D);
            if (!AddPiece(z1Stk, z1sO, ref z1sC, ref z1sCur, belt1, E, B(21, oy + 7, 17, 1, 1, 2), 1, false, "c1z1-b1") ||
                !AddPiece(z1Stk, z1sO, ref z1sC, ref z1sCur, stackPacer, E, B(22, oy + 7, 17, 2, 2, 2), stackSize, false, "c1z1-stk") ||
                !AddFlatRun(z1Stk, z1sO, ref z1sC, ref z1sCur, ox + 24, ox + 28, true, oz + 17, oy + 8, E, stackSize, false, "c1z1-e") ||
                !MergeInto(z1Stk, ref z1sCur, z0eLow, "c1z1->z0e"))
                return null;

            var z1W = new List<TransportCell>(); var z1wO = new HashSet<GridCoord3D>(); double z1wC = 0;
            var z1wCur = CentralLChainCursor.FromAirLanding(G(12, d1, 17), S);
            if (!AddFlatRun(z1W, z1wO, ref z1wC, ref z1wCur, ox + 12, ox + 17, true, oz + 17, d1, E, 1, false, "c1z1-we") ||
                !AddPiece(z1W, z1wO, ref z1wC, ref z1wCur, rampUp, E, B(18, d1, 17, 3, 3, 2), 1, false, "c1z1-re") ||
                !MergeInto(z1W, ref z1wCur, z1Stk, "c1z1-w->stk"))
                return null;

            var z1E = new List<TransportCell>(); var z1eO = new HashSet<GridCoord3D>(); double z1eC = 0;
            var z1eCur = CentralLChainCursor.FromAirLanding(G(27, d1, 17), S);
            if (!AddFlatRun(z1E, z1eO, ref z1eC, ref z1eCur, ox + 27, ox + 25, true, oz + 17, d1, W, 1, false, "c1z1-ew") ||
                !AddPiece(z1E, z1eO, ref z1eC, ref z1eCur, rampUp, W, B(22, d1, 17, 3, 3, 2), 1, false, "c1z1-rw") ||
                !MergeInto(z1E, ref z1eCur, z1Stk, "c1z1-e->stk"))
                return null;

            var z1D2W = new List<TransportCell>(); var z12wO = new HashSet<GridCoord3D>(); double z12wC = 0;
            var z12wCur = CentralLChainCursor.FromAirLanding(G(12, d2, 17), S);
            if (!AddFlatRun(z1D2W, z12wO, ref z12wC, ref z12wCur, ox + 12, ox + 15, true, oz + 17, d2, E, 1, false, "c1z1-d2w-e") ||
                !AddFreefall(z1D2W, z12wO, ref z12wC, ref z12wCur, G(16, d2, 18), d1 + 1, raw1Ch, 1, false, "c1z1-d2-d") ||
                !MergeInto(z1D2W, ref z12wCur, z1W, "c1z1-d2w->w"))
                return null;

            var z1D2E = new List<TransportCell>(); var z12eO = new HashSet<GridCoord3D>(); double z12eC = 0;
            var z12eCur = CentralLChainCursor.FromAirLanding(G(27, d2, 17), S);
            if (!AddFlatRun(z1D2E, z12eO, ref z12eC, ref z12eCur, ox + 27, ox + 17, true, oz + 17, d2, W, 1, false, "c1z1-d2e-w") ||
                !MergeInto(z1D2E, ref z12eCur, z1D2W, "c1z1-d2e->d2w"))
                return null;

            if (!BindMines(z1W, mg[CentralLPostMineGroup.C1_Z1_D1].Where(m => m.Origin.X <= ox + 15), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(z1E, mg[CentralLPostMineGroup.C1_Z1_D1].Where(m => m.Origin.X >= ox + 20), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(z1D2W, mg[CentralLPostMineGroup.C1_Z1_D2].Where(m => m.Origin.X == ox + 10), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(z1D2E, mg[CentralLPostMineGroup.C1_Z1_D2].Where(m => m.Origin.X >= ox + 15), spec.Raw1, raw1Ch, ext1Rate, dstPre1U))
                return null;
            LockChain(z1Stk); LockChain(z1W); LockChain(z1E); LockChain(z1D2W); LockChain(z1D2E);

            // C1_X0N (16: Z=0..15 D1+D2) -> empilhador S (35..36,4..5,18..19) -> degrau Y=5->4->3 -> tHw.
            var x0nD1 = new List<TransportCell>(); var xn1O = new HashSet<GridCoord3D>(); double xn1C = 0;
            var xn1Cur = CentralLChainCursor.FromAirLanding(G(35, d1, 1), D);
            if (!AddFlatRun(x0nD1, xn1O, ref xn1C, ref xn1Cur, oz + 1, oz + 17, false, ox + 35, d1, S, 1, false, "c1x0n-s") ||
                !AddPiece(x0nD1, xn1O, ref xn1C, ref xn1Cur, stackPacer, S, B(35, d1, 18, 2, 2, 2), stackSize, false, "c1x0n-stk") ||
                !AddPiece(x0nD1, xn1O, ref xn1C, ref xn1Cur, belt1, S, B(35, oy + 5, 20, 2, 1, 1), stackSize, false, "c1x0n-b1s") ||
                !AddFreefall(x0nD1, xn1O, ref xn1C, ref xn1Cur, G(35, oy + 5, 21), oy + 5, raw1Ch, stackSize, false, "c1x0n-d1") ||
                !AddPiece(x0nD1, xn1O, ref xn1C, ref xn1Cur, belt1, N, B(35, d1, 21, 2, 1, 1), stackSize, false, "c1x0n-b1n") ||
                !AddFreefall(x0nD1, xn1O, ref xn1C, ref xn1Cur, G(35, d1, 20), d1, raw1Ch, stackSize, false, "c1x0n-d2") ||
                !MergeInto(x0nD1, ref xn1Cur, tHw, "c1x0n->thw"))
                return null;

            var x0nD2 = new List<TransportCell>(); var xn2O = new HashSet<GridCoord3D>(); double xn2C = 0;
            var xn2Cur = CentralLChainCursor.FromAirLanding(G(35, d2, 17), E);
            if (!AddFlatRun(x0nD2, xn2O, ref xn2C, ref xn2Cur, oz + 17, oz + 2, false, ox + 35, d2, N, 1, false, "c1x0n-n") ||
                !AddFreefall(x0nD2, xn2O, ref xn2C, ref xn2Cur, G(35, d2, 1), d1 + 1, raw1Ch, 1, false, "c1x0n-d2d") ||
                !MergeInto(x0nD2, ref xn2Cur, x0nD1, "c1x0n-d2->d1"))
                return null;

            if (!BindMines(x0nD1, mg[CentralLPostMineGroup.C1_X0N].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(x0nD2, mg[CentralLPostMineGroup.C1_X0N].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPre1U))
                return null;
            LockChain(x0nD1); LockChain(x0nD2);

            // C1_X0S (8: Z=20..25 D1+D2) -> empilhador N (35..36,7..8,22..23) -> queda (35,8..6,20) -> funde empilhado em x0nD1.
            var x0sD2 = new List<TransportCell>(); var xs2O = new HashSet<GridCoord3D>(); double xs2C = 0;
            var xs2Cur = CentralLChainCursor.FromAirLanding(G(35, d2, 22), E);
            if (!AddFlatRun(x0sD2, xs2O, ref xs2C, ref xs2Cur, oz + 22, oz + 27, false, ox + 35, d2, S, 1, false, "c1x0s-d2s") ||
                !AddFreefall(x0sD2, xs2O, ref xs2C, ref xs2Cur, G(35, d2, 28), oy + 8, raw1Ch, 1, false, "c1x0s-d2d") ||
                !AddFlatRun(x0sD2, xs2O, ref xs2C, ref xs2Cur, oz + 28, oz + 24, false, ox + 35, oy + 7, N, 1, false, "c1x0s-n7", useOnlyBelt1: true) ||
                !AddPiece(x0sD2, xs2O, ref xs2C, ref xs2Cur, stackPacer, N, B(35, oy + 7, 22, 2, 2, 2), stackSize, false, "c1x0s-stk") ||
                !AddPiece(x0sD2, xs2O, ref xs2C, ref xs2Cur, belt1, N, B(35, oy + 8, 21, 2, 1, 1), stackSize, false, "c1x0s-b1") ||
                !AddFreefall(x0sD2, xs2O, ref xs2C, ref xs2Cur, G(35, oy + 8, 20), oy + 6, raw1Ch, stackSize, false, "c1x0s-d") ||
                !MergeInto(x0sD2, ref xs2Cur, x0nD1, "c1x0s->x0n"))
                return null;

            var x0sD1 = new List<TransportCell>(); var xs1O = new HashSet<GridCoord3D>(); double xs1C = 0;
            var xs1Cur = CentralLChainCursor.FromAirLanding(G(35, d1, 22), E);
            if (!AddFlatRun(x0sD1, xs1O, ref xs1C, ref xs1Cur, oz + 22, oz + 24, false, ox + 35, d1, S, 1, false, "c1x0s-d1s") ||
                !AddPiece(x0sD1, xs1O, ref xs1C, ref xs1Cur, rampUp, S, B(35, d1, 25, 2, 3, 3), 1, false, "c1x0s-ru") ||
                !MergeInto(x0sD1, ref xs1Cur, x0sD2, "c1x0s-d1->d2"))
                return null;

            if (!BindMines(x0sD2, mg[CentralLPostMineGroup.C1_X0S].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPre1U) ||
                !BindMines(x0sD1, mg[CentralLPostMineGroup.C1_X0S].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPre1U))
                return null;
            LockChain(x0sD2); LockChain(x0sD1);

            // C1_NES (10) -> empilhador N (48..49,1..2,24..25) -> Pre1 (44,2,21):East.
            var nesMain = new List<TransportCell>(); var nmO = new HashSet<GridCoord3D>(); double nmC = 0;
            var nmCur = CentralLChainCursor.FromAirLanding(G(48, oy + 1, 27), D);
            if (!AddPiece(nesMain, nmO, ref nmC, ref nmCur, belt1, N, B(48, oy + 1, 27, 2, 1, 1), 1, false, "nes-in0") ||
                !AddPiece(nesMain, nmO, ref nmC, ref nmCur, belt1, N, B(48, oy + 1, 26, 2, 1, 1), 1, false, "nes-in1") ||
                !AddPiece(nesMain, nmO, ref nmC, ref nmCur, stackPacer, N, B(48, oy + 1, 24, 2, 2, 2), stackSize, false, "nes-stk") ||
                !AddPiece(nesMain, nmO, ref nmC, ref nmCur, belt1, N, B(48, oy + 2, 23, 2, 1, 1), stackSize, false, "nes-n1") ||
                !AddPiece(nesMain, nmO, ref nmC, ref nmCur, belt1, N, B(47, oy + 2, 22, 2, 1, 1), stackSize, false, "nes-n2") ||
                !AddFlatRun(nesMain, nmO, ref nmC, ref nmCur, ox + 47, ox + 45, true, oz + 20, oy + 2, W, stackSize, false, "nes-w1"))
                return null;

            var nesE1 = new List<TransportCell>(); var ne1O = new HashSet<GridCoord3D>(); double ne1C = 0;
            var ne1Cur = CentralLChainCursor.FromAirLanding(G(53, d1, 22), E);
            if (!AddFlatRun(nesE1, ne1O, ref ne1C, ref ne1Cur, oz + 22, oz + 28, false, ox + 53, d1, S, 1, false, "nes-e1s") ||
                !AddFreefall(nesE1, ne1O, ref ne1C, ref ne1Cur, G(53, d1, 29), oy + 3, raw1Ch, 1, false, "nes-e1d") ||
                !AddFlatRun(nesE1, ne1O, ref ne1C, ref ne1Cur, ox + 53, ox + 50, true, oz + 28, oy + 2, W, 1, false, "nes-e1w") ||
                !AddPiece(nesE1, ne1O, ref ne1C, ref ne1Cur, belt1, N, B(48, oy + 2, 29, 2, 1, 1), 1, false, "nes-e1n0") ||
                !AddPiece(nesE1, ne1O, ref ne1C, ref ne1Cur, belt1, N, B(48, oy + 2, 28, 2, 1, 1), 1, false, "nes-e1n1") ||
                !AddFreefall(nesE1, ne1O, ref ne1C, ref ne1Cur, G(48, oy + 2, 27), oy + 2, raw1Ch, 1, false, "nes-e1d2") ||
                !MergeInto(nesE1, ref ne1Cur, nesMain, "nes-e1->main"))
                return null;

            var nesE2 = new List<TransportCell>(); var ne2O = new HashSet<GridCoord3D>(); double ne2C = 0;
            var ne2Cur = CentralLChainCursor.FromAirLanding(G(54, oy + 8, 22), D);
            if (!AddFlatRun(nesE2, ne2O, ref ne2C, ref ne2Cur, oz + 22, oz + 27, false, ox + 53, oy + 8, S, 1, false, "nes-e2s") ||
                !AddFreefall(nesE2, ne2O, ref ne2C, ref ne2Cur, G(53, oy + 8, 28), d1 + 1, raw1Ch, 1, false, "nes-e2d") ||
                !MergeInto(nesE2, ref ne2Cur, nesE1, "nes-e2->e1"))
                return null;

            var nesWN4 = new List<TransportCell>(); var n4O = new HashSet<GridCoord3D>(); double n4C = 0;
            var n4Cur = CentralLChainCursor.FromAirLanding(G(44, d1, 19), N);
            if (!AddFlatRun(nesWN4, n4O, ref n4C, ref n4Cur, ox + 44, ox + 46, true, oz + 18, d1, E, 1, false, "nes-wn4-e") ||
                !AddFreefall(nesWN4, n4O, ref n4C, ref n4Cur, G(47, d1, 19), d1, raw1Ch, 1, false, "nes-wn4-d") ||
                !AddPiece(nesWN4, n4O, ref n4C, ref n4Cur, belt1, W, B(47, oy + 3, 19, 1, 1, 2), 1, false, "nes-wn4-w0") ||
                !AddPiece(nesWN4, n4O, ref n4C, ref n4Cur, belt1, S, B(45, oy + 3, 20, 2, 1, 1), 1, false, "nes-wn4-s0") ||
                !AddPiece(nesWN4, n4O, ref n4C, ref n4Cur, belt1, E, B(45, oy + 3, 21, 1, 1, 2), 1, false, "nes-wn4-e0b") ||
                !AddFreefall(nesWN4, n4O, ref n4C, ref n4Cur, G(46, oy + 3, 22), oy + 2, raw1Ch, 1, false, "nes-wn4-d2") ||
                !AddFlatRun(nesWN4, n4O, ref n4C, ref n4Cur, oz + 22, oz + 25, false, ox + 46, oy + 1, S, 1, false, "nes-wn4-s2") ||
                !AddPiece(nesWN4, n4O, ref n4C, ref n4Cur, belt1, E, B(46, oy + 1, 26, 1, 1, 2), 1, false, "nes-wn4-e0") ||
                !AddPiece(nesWN4, n4O, ref n4C, ref n4Cur, belt1, E, B(47, oy + 1, 26, 1, 1, 2), 1, false, "nes-wn4-e1") ||
                !MergeInto(nesWN4, ref n4Cur, nesMain, "nes-wn4->main"))
                return null;

            var nesWSLow = new List<TransportCell>(); var nwsLO = new HashSet<GridCoord3D>(); double nwsLC = 0;
            var nwsLCur = CentralLChainCursor.FromAirLanding(G(47, oy + 2, 25), D);
            if (!AddPiece(nesWSLow, nwsLO, ref nwsLC, ref nwsLCur, belt1, S, B(46, oy + 2, 25, 2, 1, 1), 1, false, "nes-wsl-s") ||
                !AddPiece(nesWSLow, nwsLO, ref nwsLC, ref nwsLCur, belt1, E, B(46, oy + 2, 26, 1, 1, 2), 1, false, "nes-wsl-e") ||
                !AddFreefall(nesWSLow, nwsLO, ref nwsLC, ref nwsLCur, G(47, oy + 2, 27), oy + 2, raw1Ch, 1, false, "nes-wsl-d") ||
                !MergeInto(nesWSLow, ref nwsLCur, nesWN4, "nes-wsl->wn4"))
                return null;

            var nesWSD1 = new List<TransportCell>(); var nwsd1O = new HashSet<GridCoord3D>(); double nwsd1C = 0;
            var nwsd1Cur = CentralLChainCursor.FromAirLanding(G(47, d1, 27), E);
            if (!AddFreefall(nesWSD1, nwsd1O, ref nwsd1C, ref nwsd1Cur, G(47, d1, 27), d1, raw1Ch, 1, false, "nes-wsd1-d1") ||
                !AddPiece(nesWSD1, nwsd1O, ref nwsd1C, ref nwsd1Cur, belt1, N, B(46, oy + 3, 27, 2, 1, 1), 1, false, "nes-wsd1-n") ||
                !AddFreefall(nesWSD1, nwsd1O, ref nwsd1C, ref nwsd1Cur, G(46, oy + 3, 26), oy + 3, raw1Ch, 1, false, "nes-wsd1-d2") ||
                !MergeInto(nesWSD1, ref nwsd1Cur, nesWSLow, "nes-wsd1->wsl"))
                return null;

            var nesWSHigh = new List<TransportCell>(); var nwshO = new HashSet<GridCoord3D>(); double nwshC = 0;
            var nwshCur = CentralLChainCursor.FromAirLanding(G(47, d2, 27), E);
            if (!AddFlatRun(nesWSHigh, nwshO, ref nwshC, ref nwshCur, oz + 27, oz + 26, false, ox + 47, d2, N, 1, false, "nes-wsh-n", useOnlyBelt1: true) ||
                !AddFreefall(nesWSHigh, nwshO, ref nwshC, ref nwshCur, G(47, d2, 25), oy + 3, raw1Ch, 1, false, "nes-wsh-d") ||
                !MergeInto(nesWSHigh, ref nwshCur, nesWSLow, "nes-wsh->wsl"))
                return null;

            var nesWN9 = new List<TransportCell>(); var n9O = new HashSet<GridCoord3D>(); double n9C = 0;
            var n9Cur = CentralLChainCursor.FromAirLanding(G(47, d2, 22), E);
            if (!AddFlatRun(nesWN9, n9O, ref n9C, ref n9Cur, oz + 22, oz + 24, false, ox + 47, d2, S, 1, false, "nes-wn9-s") ||
                !MergeInto(nesWN9, ref n9Cur, nesWSHigh, "nes-wn9->wsh"))
                return null;

            if (!BindMines(nesE1, mg[CentralLPostMineGroup.C1_NES_E].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPre1E) ||
                !BindMines(nesWSD1, mg[CentralLPostMineGroup.C1_NES_W_S].Where(m => m.Origin.Y == d1), spec.Raw1, raw1Ch, ext1Rate, dstPre1E) ||
                !BindMines(nesWSHigh, mg[CentralLPostMineGroup.C1_NES_W_S].Where(m => m.Origin.Y == d2), spec.Raw1, raw1Ch, ext1Rate, dstPre1E) ||
                !BindMines(nesWN9, mg[CentralLPostMineGroup.C1_NES_W_N9], spec.Raw1, raw1Ch, ext1Rate, dstPre1E) ||
                !BindMines(nesWN4, mg[CentralLPostMineGroup.C1_NES_W_N4], spec.Raw1, raw1Ch, ext1Rate, dstPre1E))
                return null;

            foreach (var mDrop in mg[CentralLPostMineGroup.C1_NES_E].Where(m => m.Origin.Y == d2))
            {
                var sr = GetPrimaryOut(mDrop);
                var dCells = new List<TransportCell>(); var dOwn = new HashSet<GridCoord3D>(); double dCost = 0;
                var dCur = CentralLChainCursor.FromPort(sr);
                if (!AddFreefall(dCells, dOwn, ref dCost, ref dCur, sr.ExternalNeighborCell, d2, raw1Ch, 1, false, $"nes-e2d-{mDrop.InstanceId}") ||
                    !MergeInto(dCells, ref dCur, nesE2, $"nes-e2d->{mDrop.InstanceId}"))
                    return null;
                candidate.SetRoute(new TransportRoute($"mine-{mDrop.InstanceId}", spec.Raw1, raw1Ch, ext1Rate, sr, dstPre1E, dCells, dCost));
                LockChain(dCells);
            }
            LockChain(nesMain); LockChain(nesE1); LockChain(nesE2); LockChain(nesWSLow); LockChain(nesWSD1); LockChain(nesWSHigh); LockChain(nesWN9); LockChain(nesWN4);
        }

        if (spec.Post is null &&
            !RouteConsumerSales(candidate, catalog, allDuals, spec.ConsumerOutputItem, spec.SellTemplate, options, router))
            return null;

        OptimizationRunContext.Log($"CENTRAL_L_POST_ROUTED machines={candidate.Placeables.Count} anchors={candidate.Space.FixedAnchors.Count} routes={candidate.Routes.Count}");
        return candidate;
    }
}
