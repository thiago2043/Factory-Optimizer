using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Optimization;

public static partial class FlowPortMatcher
{
    /// <summary>
    /// Constrói deterministicamente todas as rotas do barramento 3D em cascata unificado
    /// (<c>cascaded_dual_unified</c>): vendas diretas compartilhadas, acoplamentos intermediários
    /// <c>C1 -&gt; C2</c>, cadeia <c>Pre2 -&gt; Final2</c>, três troncos <c>5×</c>-empilhados,
    /// retiradas laterais automáticas e coletores de baías puras pré-empilhados (zero chamadas A*).
    /// Totalmente genérico: não referencia nomes de itens, máquinas, receitas ou peças de jogo.
    /// </summary>
    private static FactoryLayout? TryRouteUnifiedCascadedDualBus(
        FactoryCatalog catalog,
        ProductionPlan plan,
        PlacementResult placement,
        RoutingOptions options,
        UnifiedCascadedDualBusSpec spec)
    {
        var registered = options.TransportPieces ?? [];
        var current = placement.Layout;
        var candidate = new FactoryLayout(current.Space, current.Ruleset, current.Physics);
        foreach (var entity in current.Placeables.Values) candidate.AddPlaceable(entity);

        var belt1 = spec.Belt1;
        var belt3 = spec.Belt3;
        var rampUp = spec.RampUp;
        var stackPacer = spec.StackPacer;
        int stackSize = stackPacer.StackSize;
        int beltW = spec.BeltW;
        int ox = spec.Plot.Min.X;
        int groundY = spec.GroundY;
        int deck1Y = spec.Deck1Y;
        int deck2Y = spec.Deck2Y;

        FlowChannel ResolveChannel(string itemId) =>
            catalog.Items.TryGetValue(itemId, out var def) ? def.Channel : FlowChannel.Solid;

        var soldCh = ResolveChannel(spec.SoldItemId);
        var interCh = ResolveChannel(spec.IntermediateItemId);
        var ch0 = ResolveChannel(spec.Chain0ItemId);
        var ch1 = ResolveChannel(spec.Chain1ItemId);
        var ch2 = ResolveChannel(spec.Chain2ItemId);
        var raw0Ch = ResolveChannel(spec.Raw0ItemId);
        var raw1Ch = ResolveChannel(spec.Raw1ItemId);
        var raw2Ch = ResolveChannel(spec.Raw2ItemId);

        var N = Direction3D.North;
        var S = Direction3D.South;
        var E = Direction3D.East;
        var W = Direction3D.West;
        var D = Direction3D.Down;
        GridCoord3D G(int x, int y, int z) => new(x, y, z);
        BoundingBox3D B(int x, int y, int z, int sx, int sy, int sz) => new(G(x, y, z), G(sx, sy, sz));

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

        bool AddPiece(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, TransportPieceDef piece, Direction3D heading,
            BoundingBox3D box, int unitsPerVol, bool allowShared, string logCtx)
        {
            if (!TryFindOrigin(piece, heading, box, out var origin))
            {
                OptimizationRunContext.Log($"UCASCADED bad box {logCtx} piece={piece.Id} h={heading} box={box}");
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
                OptimizationRunContext.Log($"UCASCADED bad entry {logCtx} piece={piece.Id} h={heading} orig={origin} cands=[{candsDesc}]");
                return false;
            }

            var swept = piece.ProjectSweptCells(origin, heading);
            foreach (var c in swept)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || (!allowShared && (lockedCells.Contains(c) || own.Contains(c))))
                {
                    OptimizationRunContext.Log($"UCASCADED blocked {logCtx} piece={piece.Id} h={heading} bad={c} box={box}");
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

        bool AddFlatRun(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, int startC, int endC, bool alongX, int fixedOther, int y,
            Direction3D heading, int unitsPerVol, bool allowShared, string logCtx, bool useOnlyBelt1 = false)
        {
            int stepDir = endC >= startC ? 1 : -1;
            int cur = startC;
            int rem = System.Math.Abs(endC - startC) + 1;
            while (rem > 0)
            {
                bool use3 = !useOnlyBelt1 && rem >= 3;
                var piece = use3 ? belt3 : belt1;
                int len = use3 ? 3 : 1;
                int minC = stepDir > 0 ? cur : cur - len + 1;
                var box = alongX
                    ? B(minC, y, fixedOther, len, 1, beltW)
                    : B(fixedOther, y, minC, beltW, 1, len);
                if (!AddPiece(cells, own, ref cost, ref cursor, piece, heading, box, unitsPerVol, allowShared, logCtx))
                    return false;
                rem -= len;
                cur += stepDir * len;
            }
            return true;
        }

        bool AddFreefall(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            ref CentralLChainCursor cursor, GridCoord3D startAir, int endY, FlowChannel channel,
            int unitsPerVol, bool allowShared, string logCtx)
        {
            if (!TrySelectMatchingExit(cells, ref cursor, p => p.ExternalNeighborCell == startAir, out var matched))
            {
                var candsDesc = string.Join(",", cursor.Candidates.Select(c => $"{c.Port.ExternalNeighborCell}({c.Port.WorldFace})"));
                OptimizationRunContext.Log($"UCASCADED drop miss {logCtx} startAir={startAir} cands=[{candsDesc}]");
                return false;
            }
            for (int y = startAir.Y; y >= endY; y--)
            {
                var air = G(startAir.X, y, startAir.Z);
                if (!candidate.Space.Contains(air) || candidate.IsCellOccupiedByPlaceable(air) ||
                    candidate.Space.IsCellOccupiedByAnchor(air) || (!allowShared && (lockedCells.Contains(air) || own.Contains(air))))
                {
                    OptimizationRunContext.Log($"UCASCADED blocked drop {logCtx} air={air}");
                    return false;
                }
                cells.Add(new TransportCell(air, y == startAir.Y ? matched.WorldFace : D, D,
                    channel, TransportSegmentKind.FreefallDrop, PieceId: null, UnitsPerVolume: unitsPerVol));
                own.Add(air);
            }
            cost += (startAir.Y - endY + 1) * 0.5;
            cursor = CentralLChainCursor.FromAirLanding(G(startAir.X, endY - 1, startAir.Z), D);
            return true;
        }

        void CommitRoute(TransportRoute route)
        {
            candidate.SetRoute(route);
            foreach (var c in route.Cells) lockedCells.Add(c.Cell);
        }

        void LockChain(List<TransportCell> chain)
        {
            foreach (var c in chain) lockedCells.Add(c.Cell);
        }

        WorldPort GetPrimaryOut(MachineInstance m)
        {
            var outs = m.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).ToArray();
            var ordered = TransportTopology.OrderMachineOutputs(candidate, m, outs).FirstOrDefault();
            return ordered.Definition is not null ? ordered : outs[0];
        }

        WorldPort? FindMachineInputByFace(MachineInstance m, Direction3D face, int minX, int maxX, int y)
        {
            var match = m.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output &&
                            p.WorldFace == face &&
                            p.WorldCell.Y == y &&
                            p.WorldCell.X >= minX && p.WorldCell.X <= maxX)
                .OrderBy(p => p.WorldCell.X)
                .FirstOrDefault();
            return match.Definition is not null ? match : null;
        }

        WorldPort? FindMachineInputFromCursor(List<TransportCell> cells, ref CentralLChainCursor cursor, MachineInstance m)
        {
            var inputs = m.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output).ToArray();
            foreach (var (outIdx, exit) in cursor.Candidates)
            {
                var nb = exit.ExternalNeighborCell;
                var face = exit.WorldFace.Opposite();
                var match = inputs.FirstOrDefault(p => p.WorldCell == nb && p.WorldFace == face);
                if (match.Definition is not null)
                {
                    PatchPrevExit(cells, ref cursor, outIdx);
                    return match;
                }
            }
            return null;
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
            }
            return null;
        }

        List<TransportCell>? SliceFrom(List<TransportCell> chain, GridCoord3D joinCell, Direction3D inDir)
        {
            int idx = chain.FindIndex(c => c.Cell == joinCell);
            if (idx < 0)
            {
                OptimizationRunContext.Log($"UCASCADED slice miss join={joinCell}");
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
            OptimizationRunContext.Log($"UCASCADED merge miss {logCtx} cands=[{candsDesc}]");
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
                if (routeCells is null)
                {
                    OptimizationRunContext.Log($"UCASCADED mine bind miss {m.InstanceId} nb={nb}");
                    return false;
                }
                candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", itemId, ch, rate, sr, dst, routeCells, 1.0));
            }
            return true;
        }

        double cons2Rate = spec.Rec2A.CyclesPerSecond(spec.C2_0[0].Definition, 1) * spec.Rec2A.Inputs[spec.IntermediateItemId];
        double soldRate = spec.Rec2A.CyclesPerSecond(spec.C2_0[0].Definition, 1) * spec.Rec2A.Outputs[spec.SoldItemId];
        int totalPairs = spec.C2_0.Length + spec.C2_1.Length + spec.C2_2.Length;
        double totalTrunkItemRate = totalPairs * cons2Rate;
        double trunkVolRate = totalTrunkItemRate / stackSize;

        double ResolveMineRate(string recipeId)
        {
            if (!catalog.Recipes.TryGetValue(recipeId, out var r)) return 0.2;
            var sample = candidate.Placeables.Values.OfType<MachineInstance>()
                .FirstOrDefault(m => m.AssignedRecipeIds.Contains(recipeId, StringComparer.OrdinalIgnoreCase));
            return sample is null ? 0.2 : r.CyclesPerSecond(sample.Definition, 1) * r.Outputs.Values.Max();
        }

        // 1. Vendas diretas (C2_0 -> Sell0, C2_1 -> Sell1, C2_2 -> Sell1).
        bool AddDirectSale(MachineInstance c2, FixedAnchor sell)
        {
            foreach (var op in c2.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input))
            {
                foreach (var sp in sell.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output))
                {
                    if (!op.IsDirectlyConnectedTo(sp)) continue;
                    CommitRoute(new TransportRoute($"sell-{c2.InstanceId}", spec.SoldItemId, soldCh, soldRate,
                        op, sp, [], 0.0, isDirectCoupling: true));
                    return true;
                }
            }
            OptimizationRunContext.Log($"UCASCADED direct sell miss {c2.InstanceId} -> {sell.InstanceId}");
            return false;
        }
        for (int c = 0; c < spec.C2_0.Length; c++)
            if (!AddDirectSale(spec.C2_0[c], spec.Sell0[c]) || !AddDirectSale(spec.C2_1[c], spec.Sell1[c]))
                return null;
        for (int c = 0; c < spec.C2_2.Length; c++)
            if (!AddDirectSale(spec.C2_2[c], spec.Sell1[c]))
                return null;

        // 2. Rotas intermediárias C1 -> C2 (flat Y=0 na Banda A e queda livre Y=4->0 na Fileira 2).
        for (int c = 0; c < spec.C1_0.Length; c++)
        {
            int x = spec.C1_0[c].Origin.X;
            var src = GetPrimaryOut(spec.C1_0[c]);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            if (!AddPiece(cells, own, ref cost, ref cur, belt1, N, B(x + 2, groundY, spec.C1_0Z - 1, 2, 1, 1), 1, false, $"c10-{c}-n0"))
                return null;
            int ex = cur.Candidates[0].Port.ExternalNeighborCell.X;
            if (!AddFlatRun(cells, own, ref cost, ref cur, ex, x + 2, true, spec.C1_0Z - 3, groundY, W, 1, false, $"c10-{c}-w") ||
                !AddPiece(cells, own, ref cost, ref cur, belt3, N, B(x, groundY, spec.C1_0Z - 4, 2, 1, 3), 1, false, $"c10-{c}-b3") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, N, B(x, groundY, spec.C1_0Z - 5, 2, 1, 1), 1, false, $"c10-{c}-n1") ||
                FindBufPortFromCursor(cells, ref cur, spec.C2_0[c], spec.IntermediateItemId) is not { } dst)
                return null;
            CommitRoute(new TransportRoute($"inter-{spec.C1_0[c].InstanceId}", spec.IntermediateItemId, interCh, cons2Rate,
                src, dst, cells, cost));
        }

        for (int c = 0; c < spec.C1_1.Length; c++)
        {
            int x = spec.C1_1[c].Origin.X;
            int outZ = spec.C1_1Z + spec.WC;
            var src = GetPrimaryOut(spec.C1_1[c]);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            if (!AddPiece(cells, own, ref cost, ref cur, belt1, S, B(x + 2, groundY, outZ, 2, 1, 1), 1, false, $"c11-{c}-s0"))
                return null;
            int ex = cur.Candidates[0].Port.ExternalNeighborCell.X;
            if (!AddFlatRun(cells, own, ref cost, ref cur, ex, x + 2, true, outZ + 1, groundY, W, 1, false, $"c11-{c}-w") ||
                !AddPiece(cells, own, ref cost, ref cur, belt3, S, B(x, groundY, outZ + 1, 2, 1, 3), 1, false, $"c11-{c}-b3") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, S, B(x, groundY, outZ + 4, 2, 1, 1), 1, false, $"c11-{c}-s1") ||
                FindBufPortFromCursor(cells, ref cur, spec.C2_1[c], spec.IntermediateItemId) is not { } dst)
                return null;
            CommitRoute(new TransportRoute($"inter-{spec.C1_1[c].InstanceId}", spec.IntermediateItemId, interCh, cons2Rate,
                src, dst, cells, cost));
        }

        for (int c = 0; c < spec.C1_2.Length; c++)
        {
            int x = spec.C1_2[c].Origin.X;
            int dropZ = spec.C1_2Z + spec.WC;
            var src = GetPrimaryOut(spec.C1_2[c]);
            int px = src.ExternalNeighborCell.X;
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            if (!AddFreefall(cells, own, ref cost, ref cur, G(px, deck1Y, dropZ), groundY + 1, interCh, 1, false, $"c12-{c}-drop") ||
                !AddFlatRun(cells, own, ref cost, ref cur, px, x + 2, true, dropZ - 1, groundY, W, 1, false, $"c12-{c}-w", useOnlyBelt1: true) ||
                !AddPiece(cells, own, ref cost, ref cur, belt3, N, B(x, groundY, dropZ - 2, 2, 1, 3), 1, false, $"c12-{c}-b3") ||
                FindBufPortFromCursor(cells, ref cur, spec.C2_2[c], spec.IntermediateItemId) is not { } dst)
                return null;
            CommitRoute(new TransportRoute($"inter-{spec.C1_2[c].InstanceId}", spec.IntermediateItemId, interCh, cons2Rate,
                src, dst, cells, cost));
        }

        // 3. Acoplamento Pre2Stages -> Final2 (5× empilhado).
        var chain2StageList = spec.Pre2Stages.Append(spec.Final2).ToArray();
        for (int i = 0; i < chain2StageList.Length - 1; i++)
        {
            var up = chain2StageList[i];
            var down = chain2StageList[i + 1];
            string stageItem = catalog.Recipes[up.AssignedRecipeIds[0]].Outputs.Keys.First();
            var stageCh = ResolveChannel(stageItem);
            bool directDone = false;
            foreach (var op in up.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input))
            {
                foreach (var ip in down.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output))
                {
                    if (!op.IsDirectlyConnectedTo(ip)) continue;
                    CommitRoute(new TransportRoute($"chain2-stage-{i}", stageItem, stageCh, trunkVolRate,
                        op, ip, [], 0.0, isDirectCoupling: true));
                    directDone = true;
                    break;
                }
                if (directDone) break;
            }
            if (directDone) continue;

            var src = GetPrimaryOut(up);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(src);
            int bridgeX = src.ExternalNeighborCell.X - (src.ExternalNeighborCell.X == down.Origin.X ? 0 : 1);
            bridgeX = System.Math.Clamp(bridgeX, down.Origin.X, down.Bounds.MaxExclusive.X - beltW);
            if (!AddFlatRun(cells, own, ref cost, ref cur, up.Origin.Z - 1, down.Bounds.MaxExclusive.Z, false, bridgeX, groundY, N,
                    stackSize, false, $"chain2-bridge-{i}", useOnlyBelt1: true) ||
                FindMachineInputFromCursor(cells, ref cur, down) is not { } dst)
                return null;
            CommitRoute(new TransportRoute($"chain2-stage-{i}", stageItem, stageCh, trunkVolRate,
                src, dst, cells, cost));
        }

        // 4. Três troncos 5×-empilhados (Chain0 -> C1_1[^1], Chain1 -> C1_0[^1], Chain2 -> C2_2[0]).
        int c1SpineZMin = spec.C1CorrZ + spec.CorrDepth;
        int c1SpineZMax = c1SpineZMin + beltW - 1;
        int c2_0SpineZMin = spec.C2_0CorrZ + spec.CorrDepth;
        int c2_1SpineZMin = spec.C2_1CorrZ;
        bool hasDeepC2_2Corr = spec.C2_2CorrZ + spec.CorrDepth + 1 + beltW <= spec.Plot.MaxExclusive.Z;
        int c2_2SpineZMin = spec.C2_2CorrZ + spec.CorrDepth + (hasDeepC2_2Corr ? 1 : 0);
        int c2_2SpineZMax = c2_2SpineZMin + beltW - 1;
        int final1Y = spec.Final1.Origin.Y;
        int finalProcZ = spec.Final0.Origin.Z;
        int finalProcMaxZ = spec.Final0.Bounds.MaxExclusive.Z;
        int final1MaxZ = spec.Final1.Bounds.MaxExclusive.Z;
        int rampUpLen = spec.RampUp.SweptLocalCells.Max(c => c.X) - spec.RampUp.SweptLocalCells.Min(c => c.X) + 1;

        var f0Out = GetPrimaryOut(spec.Final0);
        int f0OutMinX = spec.Final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
        var f1Out = GetPrimaryOut(spec.Final1);
        int f1OutMinX = spec.Final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
        var f2Out = GetPrimaryOut(spec.Final2);
        int f2OutMinX = spec.Final2.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.X);
        var rampUpNorthHeading = Direction3D.East.RotateClockwiseY((int)N - (int)rampUp.Connections!.Outputs[0].Face);

        // 4a. Trunk 0 (Chain0: Final0 -> C1_1[^1])
        {
            var tail = spec.C1_1[^1];
            int tailXMin = tail.Origin.X + 4;
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(f0Out);
            if (!AddFlatRun(cells, own, ref cost, ref cur, finalProcZ - 1, spec.C1_2CorrZ + 2, false, f0OutMinX, deck1Y, N, stackSize, false, "t0-n0", useOnlyBelt1: true) ||
                !AddFlatRun(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell.X, ox + 3, true, spec.C1_2CorrZ, deck1Y, W, stackSize, false, "t0-w0"))
                return null;
            int dropZ0 = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFreefall(cells, own, ref cost, ref cur, G(ox + 2, deck1Y, dropZ0), groundY + 1, ch0, stackSize, false, "t0-drop") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, W, B(ox + 2, groundY, spec.C1_2CorrZ, 1, 1, beltW), stackSize, false, "t0-land-w"))
                return null;
            int landZ0 = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddPiece(cells, own, ref cost, ref cur, belt1, N, B(ox, groundY, landZ0, beltW, 1, 1), stackSize, false, "t0-land") ||
                !AddFlatRun(cells, own, ref cost, ref cur, landZ0 - 1, c1SpineZMax + 1, false, ox, groundY, N, stackSize, false, "t0-n1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, ox, tailXMin - 1, true, c1SpineZMin, groundY, E, stackSize, false, "t0-e0"))
                return null;
            int turnZ0 = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells, own, ref cost, ref cur, turnZ0, c1SpineZMax, false, tailXMin, groundY, S, stackSize, false, "t0-s0", useOnlyBelt1: true) ||
                !AddFlatRun(cells, own, ref cost, ref cur, c1SpineZMax + 1, spec.C1_1Z - 1, false, tailXMin, groundY, S, stackSize, false, "t0-s1") ||
                FindBufPortFromCursor(cells, ref cur, tail, spec.Chain0ItemId) is not { } dst0)
                return null;
            CommitRoute(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}", spec.Chain0ItemId, ch0, trunkVolRate,
                f0Out, dst0, cells, cost));
        }

        // 4b. Trunk 1 (Chain1: Final1 -> C1_1[^1], compartilhando a mesma máquina-cauda com Trunk 0)
        {
            var tail = spec.C1_1[^1];
            int tail1XMin = tail.Origin.X;
            int spineEndX = tail.Bounds.MaxExclusive.X - 1;
            int dropZ1 = spec.C1_2CorrZ + beltW; // Z=47 (Sul da queda Y=4->0 de Trunk 0 em Z=45..46)
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(f1Out);
            if (!AddFlatRun(cells, own, ref cost, ref cur, finalProcZ - 1, spec.C1_2CorrZ + 2, false, f1OutMinX, final1Y, N, stackSize, false, "t1-n0", useOnlyBelt1: true) ||
                !AddFlatRun(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell.X, ox + 2, true, spec.C1_2CorrZ, final1Y, W, stackSize, false, "t1-w0"))
                return null;
            int turnZ1 = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells, own, ref cost, ref cur, turnZ1, spec.C1_2CorrZ + 1, false, ox, final1Y, S, stackSize, false, "t1-s0", useOnlyBelt1: true))
                return null;
            int dropX1 = cur.Candidates[0].Port.ExternalNeighborCell.X;
            if (!AddFreefall(cells, own, ref cost, ref cur, G(dropX1, final1Y, dropZ1), groundY + 4, ch1, stackSize, false, "t1-drop0") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, N, B(ox, groundY + 3, dropZ1, beltW, 1, 1), stackSize, false, "t1-land0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, dropZ1 - 1, c1SpineZMax + 1, false, ox, groundY + 3, N, stackSize, false, "t1-n1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell.X, ox + 1, true, c1SpineZMin, groundY + 3, E, stackSize, false, "t1-e0", useOnlyBelt1: true))
                return null;
            int dropZ1Mid = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFreefall(cells, own, ref cost, ref cur, G(ox + 2, groundY + 3, dropZ1Mid), groundY + 2, ch1, stackSize, false, "t1-drop1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, ox + 2, spineEndX, true, c1SpineZMin, groundY + 1, E, stackSize, false, "t1-e1"))
                return null;
            int dropZ1End = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells, own, ref cost, ref cur, dropZ1End, c1SpineZMax + 1, false, spineEndX + 1, groundY + 1, S, stackSize, false, "t1-u-s0", useOnlyBelt1: true))
                return null;
            int uStartX = cur.Candidates[0].Port.ExternalNeighborCell.X;
            if (!AddFlatRun(cells, own, ref cost, ref cur, uStartX, tail1XMin + beltW, true, c1SpineZMax + 2, groundY + 1, W, stackSize, false, "t1-u-w"))
                return null;
            int retExitZ = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFreefall(cells, own, ref cost, ref cur, G(tail1XMin + beltW - 1, groundY + 1, retExitZ), groundY + 1, ch1, stackSize, false, "t1-u-drop2") ||
                !AddFlatRun(cells, own, ref cost, ref cur, retExitZ, spec.C1_1Z - 1, false, tail1XMin, groundY, S, stackSize, false, "t1-u-s", useOnlyBelt1: true) ||
                FindBufPortFromCursor(cells, ref cur, tail, spec.Chain1ItemId) is not { } dst1)
                return null;
            CommitRoute(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}", spec.Chain1ItemId, ch1, trunkVolRate,
                f1Out, dst1, cells, cost));
        }

        // 4c. Trunk 2 (Chain2: Final2 -> C2_0@Y=1 -> C2_1@Y=1 -> C2_2@Y=1 -> C2_2[0])
        {
            var tail = spec.C2_2[0];
            int tail2XMin = tail.Origin.X + 4;
            int eastTurnX = spec.Plot.Min.X + spec.WestHW + spec.C2_0.Length * spec.DC;
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(f2Out);
            if (!AddPiece(cells, own, ref cost, ref cur, rampUp, rampUpNorthHeading, B(f2OutMinX, groundY, spec.Final2.Origin.Z - rampUpLen, beltW, 3, rampUpLen), stackSize, false, "t2-up"))
                return null;
            int upExitY = cur.Candidates[0].Port.ExternalNeighborCell.Y;
            if (upExitY > groundY + 1)
            {
                // Aterrissa no topo da rampa e cai livremente até Y=1 (evita atraso de queda longa em Y=2).
                if (!AddPiece(cells, own, ref cost, ref cur, belt1, N, B(f2OutMinX, upExitY, spec.Final2.Origin.Z - rampUpLen - 1, beltW, 1, 1), stackSize, false, "t2-up-land") ||
                    !AddFreefall(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell, groundY + 2, ch2, stackSize, false, "t2-up-drop") ||
                    !AddPiece(cells, own, ref cost, ref cur, belt1, N, B(f2OutMinX, groundY + 1, c2_0SpineZMin + beltW, beltW, 1, 1), stackSize, false, "t2-n0"))
                    return null;
            }
            else if (!AddFlatRun(cells, own, ref cost, ref cur, spec.Final2.Origin.Z - rampUpLen - 1, c2_0SpineZMin + beltW, false, f2OutMinX, groundY + 1, N, stackSize, false, "t2-n0", useOnlyBelt1: true))
            {
                return null;
            }
            if (!AddFlatRun(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell.X, ox + 2, true, c2_0SpineZMin, groundY + 1, W, stackSize, false, "t2-w0"))
                return null;
            int turnZ2a = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells, own, ref cost, ref cur, turnZ2a, c2_0SpineZMin + 1, false, ox, groundY + 1, S, stackSize, false, "t2-s0", useOnlyBelt1: true) ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_0SpineZMin + beltW, c2_1SpineZMin - 1, false, ox, groundY + 1, S, stackSize, false, "t2-s1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell.X, eastTurnX - 1, true, c2_1SpineZMin, groundY + 1, E, stackSize, false, "t2-e0"))
                return null;
            int turnZ2b = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells, own, ref cost, ref cur, turnZ2b, c2_1SpineZMin + 1, false, eastTurnX, groundY + 1, S, stackSize, false, "t2-s2", useOnlyBelt1: true) ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_1SpineZMin + beltW, c2_2SpineZMin - 1, false, eastTurnX, groundY + 1, S, stackSize, false, "t2-s3") ||
                !AddFlatRun(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell.X, tail2XMin + beltW, true, c2_2SpineZMin, groundY + 1, W, stackSize, false, "t2-w1"))
                return null;
            int turnZ2c = cur.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells, own, ref cost, ref cur, turnZ2c, c2_2SpineZMin, false, tail2XMin, groundY + 1, N, stackSize, false, "t2-n1", useOnlyBelt1: true) ||
                !AddFreefall(cells, own, ref cost, ref cur, G(cur.Candidates[0].Port.ExternalNeighborCell.X, groundY + 1, c2_2SpineZMin - 1), groundY + 1, ch2, stackSize, false, "t2-tail-drop") ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_2SpineZMin - 1, spec.C2_2Z + spec.WC, false, tail2XMin, groundY, N, stackSize, false, "t2-tail-n2") ||
                FindBufPortFromCursor(cells, ref cur, tail, spec.Chain2ItemId) is not { } dst2)
                return null;
            CommitRoute(new TransportRoute($"trunk-{spec.Chain2FinalRecipeId}", spec.Chain2ItemId, ch2, trunkVolRate,
                f2Out, dst2, cells, cost));
        }

        // 4d. Retiradas laterais explícitas em C2_2[1..^1] com 2º tap nas 3 máquinas anteriores à cauda
        // para absorver rajadas de pilhas quando o container de retirada possui BufferCapacity = 1.
        if (hasDeepC2_2Corr && spec.C2_2.Length >= 2)
        {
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

            bool AreCellsFree(IEnumerable<GridCoord3D> swept) =>
                swept.All(c => candidate.Space.Contains(c) &&
                               !candidate.IsCellOccupiedByPlaceable(c) &&
                               !candidate.Space.IsCellOccupiedByAnchor(c) &&
                               !lockedCells.Contains(c));

            var tap = spec.Tap;
            double c2TapRate = System.Math.Min(tap.MaxRatePerSecond, cons2Rate);
            int b1NPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, N).First();
            int b1WPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, W).First();
            int tapNPrimary = TransportTopology.OrderTransportOutputs(candidate, tap, N).First();

            for (int c = 1; c < spec.C2_2.Length; c++)
            {
                var cons = spec.C2_2[c];
                var c2Rec = catalog.Recipes[cons.AssignedRecipeIds[0]];
                var c2Pos = c2Rec.InputPositions.FirstOrDefault(p =>
                    string.Equals(p.ItemId, spec.Chain2ItemId, StringComparison.OrdinalIgnoreCase));
                if (c2Pos is null) return null;
                var c2BufPorts = cons.GetExternalPorts()
                    .Where(p => p.Definition.Direction != PortDirection.Output &&
                                p.WorldFace == S &&
                                p.WorldCell.Y == groundY &&
                                cons.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == c2Pos.BufferId)
                    .OrderBy(p => p.WorldCell.X)
                    .ToArray();
                if (c2BufPorts.Length == 0) return null;
                int slotX = c2BufPorts[0].WorldCell.X;

                if (!TryFindOrigin(belt1, N, B(slotX, groundY, c2_2SpineZMin - 4, beltW, 1, 1), out var b1N54Orig) ||
                    !TryFindOrigin(belt1, N, B(slotX, groundY + 1, c2_2SpineZMin - 3, beltW, 1, 1), out var b1N55Orig) ||
                    !TryFindOrigin(tap, N, B(slotX, groundY + 1, c2_2SpineZMin - 2, beltW, 2, 2), out var tap1Orig))
                    return null;

                var b1N54Exit = b1N54Orig + TransportPieceDef.OrientOffset(belt1.Connections!.Outputs[b1NPrimary].ExitCell, N);
                var dstOpt = c2BufPorts.FirstOrDefault(p => p.WorldCell == b1N54Exit.Step(N));
                if (dstOpt.Definition is null) return null;

                var tapInMatch = tap.LocalInputPorts
                    .Select(p => (TransportPort?)p)
                    .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, N) == S);
                if (tapInMatch is not { } tapIn) return null;

                var tap1Entry = tap1Orig + TransportPieceDef.OrientOffset(tapIn.Cell, N);
                var tap1OutExit = tap1Orig + TransportPieceDef.OrientOffset(tap.Connections!.Outputs[tapNPrimary].ExitCell, N);
                var b1N55Exit = b1N55Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1NPrimary].ExitCell, N);

                if (!AreCellsFree(tap.ProjectSweptCells(tap1Orig, N)) ||
                    !AreCellsFree(belt1.ProjectSweptCells(b1N55Orig, N)) ||
                    !AreCellsFree(belt1.ProjectSweptCells(b1N54Orig, N)))
                {
                    OptimizationRunContext.Log($"UCASCADED c2_2 tap1 blocked c={c}");
                    return null;
                }

                var route1 = new TransportRoute(
                    $"pickup-{cons.InstanceId}-{c2Pos.BufferId}",
                    spec.Chain2ItemId, ch2, c2TapRate, f2Out, dstOpt,
                    BuildPickupPieceSegments(tap, tap1Orig, N, tapNPrimary, tap1Entry, N, sidePickup: true)
                        .Concat(BuildPickupPieceSegments(belt1, b1N55Orig, N, b1NPrimary, G(tap1OutExit.X, groundY + 1, c2_2SpineZMin - 3), D, sidePickup: false))
                        .Concat(BuildPickupPieceSegments(belt1, b1N54Orig, N, b1NPrimary, G(b1N55Exit.X, groundY, c2_2SpineZMin - 4), D, sidePickup: false))
                        .ToArray(),
                    tap.RoutingCost + 2 * belt1.RoutingCost,
                    customChannelId: tap.CustomChannelId);
                if (!SidePickupPlanner.IsConnected(candidate, route1, catalog.TransportPieces, out var fail1))
                {
                    OptimizationRunContext.Log($"UCASCADED c2_2 tap1 fail c={c} code={fail1}");
                    return null;
                }
                CommitRoute(route1);

                if (c <= 3 && c < spec.C2_2.Length - 1)
                {
                    if (!TryFindOrigin(tap, N, B(slotX + beltW, groundY + 1, c2_2SpineZMin - 2, beltW, 2, 2), out var tap2Orig) ||
                        !TryFindOrigin(belt1, W, B(slotX + beltW, groundY + 1, c2_2SpineZMin - 4, 1, 1, beltW), out var b1W1Orig) ||
                        !TryFindOrigin(belt1, W, B(slotX + beltW + 1, groundY + 1, c2_2SpineZMin - 4, 1, 1, beltW), out var b1W2Orig))
                        return null;

                    int wOutZ = (b1W1Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1WPrimary].ExitCell, W)).Z;
                    if (wOutZ != c2_2SpineZMin - 3)
                    {
                        OptimizationRunContext.Log($"UCASCADED c2_2 tap2 bad wOutZ={wOutZ} expected={c2_2SpineZMin - 3}");
                        return null;
                    }

                    if (!AreCellsFree(tap.ProjectSweptCells(tap2Orig, N)) ||
                        !AreCellsFree(belt1.ProjectSweptCells(b1W1Orig, W)) ||
                        !AreCellsFree(belt1.ProjectSweptCells(b1W2Orig, W)))
                    {
                        OptimizationRunContext.Log($"UCASCADED c2_2 tap2 blocked c={c}");
                        return null;
                    }

                    int outWIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                        .FirstOrDefault(i => (tap2Orig + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, N)).X == slotX + beltW, -1);
                    int outEIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                        .FirstOrDefault(i => (tap2Orig + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, N)).X == slotX + beltW + 1, -1);
                    if (outWIdx < 0 || outEIdx < 0)
                    {
                        OptimizationRunContext.Log($"UCASCADED c2_2 tap2 missing outputs c={c}");
                        return null;
                    }

                    var inWMatch = tap.LocalInputPorts
                        .Select(p => (TransportPort?)p)
                        .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, N) == S &&
                                             (tap2Orig + TransportPieceDef.OrientOffset(p.Value.Cell, N)).X == slotX + beltW);
                    var inEMatch = tap.LocalInputPorts
                        .Select(p => (TransportPort?)p)
                        .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, N) == S &&
                                             (tap2Orig + TransportPieceDef.OrientOffset(p.Value.Cell, N)).X == slotX + beltW + 1);
                    var inWEntry = tap2Orig + TransportPieceDef.OrientOffset((inWMatch ?? tapIn).Cell, N);
                    var inEEntry = tap2Orig + TransportPieceDef.OrientOffset((inEMatch ?? tapIn).Cell, N);

                    double halfRate = c2TapRate * 0.5;
                    double cost2A = tap.RoutingCost + 3 * belt1.RoutingCost;
                    var route2a = new TransportRoute(
                        $"pickup-{cons.InstanceId}-{c2Pos.BufferId}-t2a",
                        spec.Chain2ItemId, ch2, halfRate, f2Out, dstOpt,
                        BuildPickupPieceSegments(tap, tap2Orig, N, outWIdx, inWEntry, N, sidePickup: true)
                            .Concat(BuildPickupPieceSegments(belt1, b1W1Orig, W, b1WPrimary, G(slotX + beltW, groundY + 1, wOutZ), D, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1N55Orig, N, b1NPrimary, G(slotX + beltW - 1, groundY + 1, wOutZ), W, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1N54Orig, N, b1NPrimary, G(b1N55Exit.X, groundY, c2_2SpineZMin - 4), D, sidePickup: false))
                            .ToArray(),
                        cost2A,
                        customChannelId: tap.CustomChannelId);
                    var route2b = new TransportRoute(
                        $"pickup-{cons.InstanceId}-{c2Pos.BufferId}-t2b",
                        spec.Chain2ItemId, ch2, halfRate, f2Out, dstOpt,
                        BuildPickupPieceSegments(tap, tap2Orig, N, outEIdx, inEEntry, N, sidePickup: true)
                            .Concat(BuildPickupPieceSegments(belt1, b1W2Orig, W, b1WPrimary, G(slotX + beltW + 1, groundY + 1, wOutZ), D, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1W1Orig, W, b1WPrimary, G(slotX + beltW, groundY + 1, wOutZ), W, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1N55Orig, N, b1NPrimary, G(slotX + beltW - 1, groundY + 1, wOutZ), W, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1N54Orig, N, b1NPrimary, G(b1N55Exit.X, groundY, c2_2SpineZMin - 4), D, sidePickup: false))
                            .ToArray(),
                        cost2A + belt1.RoutingCost,
                        customChannelId: tap.CustomChannelId);
                    bool ok2a = SidePickupPlanner.IsConnected(candidate, route2a, catalog.TransportPieces, out var fail2a);
                    bool ok2b = SidePickupPlanner.IsConnected(candidate, route2b, catalog.TransportPieces, out var fail2b);
                    if (!ok2a || !ok2b)
                    {
                        OptimizationRunContext.Log($"UCASCADED c2_2 tap2 fail c={c} a={fail2a} b={fail2b}");
                        return null;
                    }
                    CommitRoute(route2a);
                    CommitRoute(route2b);
                }
            }
        }

        // 5. Retiradas laterais automáticas (espera 0 buffers sem atendimento em todos os 6 grupos de consumidoras).
        int connectedPickups = SidePickupPlanner.Connect(candidate, catalog, registered);
        var allConsumers = spec.C1_0.Concat(spec.C1_1).Concat(spec.C1_2)
            .Concat(spec.C2_0).Concat(spec.C2_1).Concat(spec.C2_2)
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
        OptimizationRunContext.Log($"UCASCADED sidePickups={connectedPickups} unserved={unserved.Count}" +
            (unserved.Count > 0 ? " [" + string.Join(", ", unserved.Take(8)) + "]" : ""));
        if (unserved.Count > 0) return null;

        foreach (var r in candidate.Routes.Values)
            foreach (var c in r.Cells)
                lockedCells.Add(c.Cell);

        // 6. Coletores de baías puras pré-empilhados para Chain0, Chain1 e Chain2.
        int BayAisleX(int bayIndex) => ox + bayIndex * spec.BayW + spec.ExtW;

        // 6a. Chain0 (Deck 1 -> c0Hw@Y=5 -> Final0 South input)
        if (spec.Chain0D1Bays.Count > 0)
        {
            int f0InMinX = spec.Final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == S).Min(p => p.WorldCell.X);
            if (FindMachineInputByFace(spec.Final0, S, f0InMinX, f0InMinX + beltW - 1, deck1Y) is not { } dstF0)
                return null;
            int shaftX = spec.Final0.Origin.X - beltW;
            int firstAx0 = BayAisleX(spec.Chain0D1Bays[0].BayIndex);
            var c0Stem = new List<TransportCell>(); var c0StemO = new HashSet<GridCoord3D>(); double c0StemC = 0;
            var stemCur = CentralLChainCursor.FromAirLanding(G(f0InMinX, deck1Y, finalProcMaxZ), D);
            if (!AddPiece(c0Stem, c0StemO, ref c0StemC, ref stemCur, belt1, N, B(f0InMinX, deck1Y, finalProcMaxZ, beltW, 1, 1), stackSize, false, "c0-entry"))
                return null;
            LockChain(c0Stem);

            var c0Hw = new List<TransportCell>(); var c0HwO = new HashSet<GridCoord3D>(); double c0HwC = 0;
            var hwCur = CentralLChainCursor.FromAirLanding(G(firstAx0, deck1Y + 1, spec.C1_2CorrZ), D);
            if (!AddFlatRun(c0Hw, c0HwO, ref c0HwC, ref hwCur, firstAx0, shaftX - 1, true, spec.C1_2CorrZ, deck1Y + 1, E, stackSize, false, "c0hw-e0") ||
                !AddFlatRun(c0Hw, c0HwO, ref c0HwC, ref hwCur, curZ(hwCur, spec.C1_2CorrZ), spec.C1_2CorrZ + 1, false, shaftX, deck1Y + 1, S, stackSize, false, "c0hw-s0", useOnlyBelt1: true) ||
                !AddFlatRun(c0Hw, c0HwO, ref c0HwC, ref hwCur, spec.C1_2CorrZ + beltW, finalProcMaxZ, false, shaftX, deck1Y + 1, S, stackSize, false, "c0hw-s1") ||
                !AddFlatRun(c0Hw, c0HwO, ref c0HwC, ref hwCur, shaftX, f0InMinX - 1, true, finalProcMaxZ + 1, deck1Y + 1, E, stackSize, false, "c0hw-e1") ||
                !AddFlatRun(c0Hw, c0HwO, ref c0HwC, ref hwCur, curZ(hwCur, finalProcMaxZ + 2), finalProcMaxZ + 1, false, f0InMinX, deck1Y + 1, N, stackSize, false, "c0hw-n0", useOnlyBelt1: true) ||
                !AddFreefall(c0Hw, c0HwO, ref c0HwC, ref hwCur, G(hwCur.Candidates[0].Port.ExternalNeighborCell.X, deck1Y + 1, finalProcMaxZ), deck1Y + 1, raw0Ch, stackSize, false, "c0hw-drop") ||
                !MergeInto(c0Hw, ref hwCur, c0Stem, "c0hw->entry"))
                return null;
            LockChain(c0Hw);

            int d1StackZ = spec.Plot.Min.Z + spec.D1Rows * spec.ExtD - 2;
            foreach (var (bayIdx, mines) in spec.Chain0D1Bays)
            {
                int ax = BayAisleX(bayIdx);
                int minOutZ = mines.Min(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                var bay = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                var bCur = CentralLChainCursor.FromAirLanding(G(ax, deck1Y, minOutZ), E);
                if (!AddFlatRun(bay, bo, ref bc, ref bCur, minOutZ, d1StackZ - 1, false, ax, deck1Y, S, 1, false, $"c0b{bayIdx}-s") ||
                    !AddPiece(bay, bo, ref bc, ref bCur, stackPacer, S, B(ax, deck1Y, d1StackZ, beltW, 2, 2), stackSize, false, $"c0b{bayIdx}-stk") ||
                    !MergeInto(bay, ref bCur, c0Hw, $"c0b{bayIdx}->hw"))
                    return null;
                double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);
                if (!BindMines(bay, mines, spec.Raw0ItemId, raw0Ch, rate, dstF0))
                    return null;
                LockChain(bay);
            }
        }

        // 6b. Chain1 (Deck 2 Norte -> c1NHw@Y=8 e Deck 2 Sul -> c1SUnstacked@Y=6 -> stackPacer -> Y=7 -> Final1 South input)
        int d2NorthDropZ = spec.Plot.Min.Z + spec.D2NorthRows * spec.ExtD;
        int c2D2NHwZ = System.Math.Max(d2NorthDropZ, spec.Sell1Z + beltW);
        int c1NHwZ = c2D2NHwZ + beltW;
        if (spec.Chain1D2NBays.Count > 0 || spec.Chain1D2SBays.Count > 0)
        {
            int f1InMinX = spec.Final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == S).Min(p => p.WorldCell.X);
            if (FindMachineInputByFace(spec.Final1, S, f1InMinX, f1InMinX + beltW - 1, final1Y) is not { } dstF1)
                return null;

            var c1Entry = new List<TransportCell>(); var c1EO = new HashSet<GridCoord3D>(); double c1EC = 0;
            var eCur = CentralLChainCursor.FromAirLanding(G(f1InMinX, final1Y, final1MaxZ + 1), D);
            if (!AddPiece(c1Entry, c1EO, ref c1EC, ref eCur, belt1, N, B(f1InMinX, final1Y, final1MaxZ + 1, beltW, 1, 1), stackSize, false, "c1-e1") ||
                !AddPiece(c1Entry, c1EO, ref c1EC, ref eCur, belt1, N, B(f1InMinX, final1Y, final1MaxZ, beltW, 1, 1), stackSize, false, "c1-e0"))
                return null;
            LockChain(c1Entry);

            if (spec.Chain1D2NBays.Count > 0)
            {
                int firstAx1N = BayAisleX(spec.Chain1D2NBays[0].BayIndex);
                var c1NHw = new List<TransportCell>(); var ho = new HashSet<GridCoord3D>(); double hc = 0;
                var hCur = CentralLChainCursor.FromAirLanding(G(firstAx1N, deck2Y - 1, c1NHwZ), D);
                if (!AddFlatRun(c1NHw, ho, ref hc, ref hCur, firstAx1N, f1InMinX - 1, true, c1NHwZ, deck2Y - 1, E, stackSize, false, "c1nhw-e") ||
                    !AddFlatRun(c1NHw, ho, ref hc, ref hCur, curZ(hCur, c1NHwZ), final1MaxZ - 1, false, f1InMinX, deck2Y - 1, S, stackSize, false, "c1nhw-s", useOnlyBelt1: true) ||
                    !AddFreefall(c1NHw, ho, ref hc, ref hCur, G(hCur.Candidates[0].Port.ExternalNeighborCell.X, deck2Y - 1, final1MaxZ), final1Y + 1, raw1Ch, stackSize, false, "c1nhw-drop") ||
                    !MergeInto(c1NHw, ref hCur, c1Entry, "c1nhw->entry"))
                    return null;
                LockChain(c1NHw);

                int d2StackZ = d2NorthDropZ - 2;
                foreach (var (bayIdx, mines) in spec.Chain1D2NBays)
                {
                    int ax = BayAisleX(bayIdx);
                    int minOutZ = mines.Min(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                    var bay = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                    var bCur = CentralLChainCursor.FromAirLanding(G(ax, deck2Y, minOutZ), E);
                    if (!AddFlatRun(bay, bo, ref bc, ref bCur, minOutZ, d2StackZ - 1, false, ax, deck2Y, S, 1, false, $"c1nb{bayIdx}-s") ||
                        !AddPiece(bay, bo, ref bc, ref bCur, stackPacer, S, B(ax, deck2Y, d2StackZ, beltW, 2, 2), stackSize, false, $"c1nb{bayIdx}-stk") ||
                        !AddPiece(bay, bo, ref bc, ref bCur, belt1, S, B(ax, deck2Y + 1, d2NorthDropZ, beltW, 1, 1), stackSize, false, $"c1nb{bayIdx}-b1") ||
                        !AddFreefall(bay, bo, ref bc, ref bCur, G(bCur.Candidates[0].Port.ExternalNeighborCell.X, deck2Y + 1, d2NorthDropZ + 1), deck2Y, raw1Ch, stackSize, false, $"c1nb{bayIdx}-drop") ||
                        !AddFlatRun(bay, bo, ref bc, ref bCur, d2NorthDropZ + 1, c1NHwZ - 1, false, ax, deck2Y - 1, S, stackSize, false, $"c1nb{bayIdx}-run", useOnlyBelt1: true) ||
                        !MergeInto(bay, ref bCur, c1NHw, $"c1nb{bayIdx}->hw"))
                        return null;
                    double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);
                    if (!BindMines(bay, mines, spec.Raw1ItemId, raw1Ch, rate, dstF1))
                        return null;
                    LockChain(bay);
                }
            }

            if (spec.Chain1D2SBays.Count > 0)
            {
                int firstAx1S = BayAisleX(spec.Chain1D2SBays[0].BayIndex);
                int lastBay1S = spec.Chain1D2SBays[^1].BayIndex;
                int c1SStackX = BayAisleX(lastBay1S) + beltW + 2;
                int c1SColZ = final1MaxZ + 1; // Z=56..57
                var c1S = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
                var sCur = CentralLChainCursor.FromAirLanding(G(firstAx1S, final1Y, c1SColZ + 1), N);
                if (!AddFlatRun(c1S, so, ref sc, ref sCur, firstAx1S, c1SStackX - 1, true, c1SColZ, final1Y, E, 1, false, "c1s-e0") ||
                    !AddPiece(c1S, so, ref sc, ref sCur, stackPacer, E, B(c1SStackX, final1Y, c1SColZ, 2, 2, beltW), stackSize, false, "c1s-stk") ||
                    !AddFlatRun(c1S, so, ref sc, ref sCur, c1SStackX + 2, f1InMinX - 1, true, c1SColZ, final1Y + 1, E, stackSize, false, "c1s-e1") ||
                    !AddFlatRun(c1S, so, ref sc, ref sCur, curZ(sCur, c1SColZ + 1), c1SColZ + 1, false, f1InMinX, final1Y + 1, N, stackSize, false, "c1s-n0", useOnlyBelt1: true) ||
                    !AddFreefall(c1S, so, ref sc, ref sCur, G(sCur.Candidates[0].Port.ExternalNeighborCell.X, final1Y + 1, c1SColZ), final1Y + 1, raw1Ch, stackSize, false, "c1s-drop") ||
                    !MergeInto(c1S, ref sCur, c1Entry, "c1s->entry"))
                    return null;
                LockChain(c1S);

                int c1SMaxOutZ = spec.Plot.MaxExclusive.Z - 3; // Z=57
                foreach (var (bayIdx, mines) in spec.Chain1D2SBays)
                {
                    int ax = BayAisleX(bayIdx);
                    int minOutZ = mines.Min(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                    var bay = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                    var bCur = CentralLChainCursor.FromAirLanding(G(ax, deck2Y, minOutZ), E);
                    if (!AddFlatRun(bay, bo, ref bc, ref bCur, minOutZ, c1SMaxOutZ, false, ax, deck2Y, S, 1, false, $"c1sb{bayIdx}-s") ||
                        !AddFreefall(bay, bo, ref bc, ref bCur, G(bCur.Candidates[0].Port.ExternalNeighborCell.X, deck2Y, c1SMaxOutZ + 1), final1Y + 1, raw1Ch, 1, false, $"c1sb{bayIdx}-drop") ||
                        !AddPiece(bay, bo, ref bc, ref bCur, belt1, N, B(ax, final1Y, c1SMaxOutZ + 1, beltW, 1, 1), 1, false, $"c1sb{bayIdx}-catch") ||
                        !MergeInto(bay, ref bCur, c1S, $"c1sb{bayIdx}->c1s"))
                        return null;
                    double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);
                    if (!BindMines(bay, mines, spec.Raw1ItemId, raw1Ch, rate, dstF1))
                        return null;
                    LockChain(bay);
                }
            }
        }

        // 6c. Chain2 (Deck 1 + Deck 2 Norte + Deck 2 Sul -> c2GroundHw@Y=0 -> Pre2[0] ou Final2)
        if (spec.Chain2D1Bays.Count > 0 || spec.Chain2D2NBays.Count > 0 || spec.Chain2D2SBays.Count > 0)
        {
            var c2EntryMachine = spec.Pre2Stages.Count > 0 ? spec.Pre2Stages[0] : spec.Final2;
            int c2InMinX = c2EntryMachine.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == S)
                .Min(p => p.WorldCell.X);
            if (FindMachineInputByFace(c2EntryMachine, S, c2InMinX, c2InMinX + beltW - 1, groundY) is not { } dstC2)
                return null;

            int c2DropX = c2InMinX + 1;
            int c2EntryMaxZ = c2EntryMachine.Bounds.MaxExclusive.Z;
            int c2HwStartZ = spec.Plot.MaxExclusive.Z - 1;
            var c2GroundHw = new List<TransportCell>(); var go = new HashSet<GridCoord3D>(); double gc = 0;
            var gCur = CentralLChainCursor.FromAirLanding(G(c2DropX, groundY, c2HwStartZ), D);
            if (!AddFlatRun(c2GroundHw, go, ref gc, ref gCur, c2HwStartZ, c2EntryMaxZ, false, c2InMinX, groundY, N, stackSize, false, "c2ghw-n"))
                return null;
            LockChain(c2GroundHw);

            if (spec.Chain2D1Bays.Count > 0)
            {
                int firstAx2D1 = BayAisleX(spec.Chain2D1Bays[0].BayIndex);
                var c2D1Hw = new List<TransportCell>(); var ho = new HashSet<GridCoord3D>(); double hc = 0;
                var hCur = CentralLChainCursor.FromAirLanding(G(firstAx2D1, deck1Y + 1, spec.C1_2CorrZ), D);
                if (!AddFlatRun(c2D1Hw, ho, ref hc, ref hCur, firstAx2D1, c2DropX - 1, true, spec.C1_2CorrZ, deck1Y + 1, E, stackSize, false, "c2d1hw-e") ||
                    !AddFreefall(c2D1Hw, ho, ref hc, ref hCur, G(c2DropX, deck1Y + 1, hCur.Candidates[0].Port.ExternalNeighborCell.Z), groundY + 1, raw2Ch, stackSize, false, "c2d1hw-drop") ||
                    !MergeInto(c2D1Hw, ref hCur, c2GroundHw, "c2d1hw->ghw"))
                    return null;
                LockChain(c2D1Hw);

                int d1StackZ = spec.Plot.Min.Z + spec.D1Rows * spec.ExtD - 2;
                foreach (var (bayIdx, mines) in spec.Chain2D1Bays)
                {
                    int ax = BayAisleX(bayIdx);
                    int minOutZ = mines.Min(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                    var bay = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                    var bCur = CentralLChainCursor.FromAirLanding(G(ax, deck1Y, minOutZ), E);
                    if (!AddFlatRun(bay, bo, ref bc, ref bCur, minOutZ, d1StackZ - 1, false, ax, deck1Y, S, 1, false, $"c2d1b{bayIdx}-s") ||
                        !AddPiece(bay, bo, ref bc, ref bCur, stackPacer, S, B(ax, deck1Y, d1StackZ, beltW, 2, 2), stackSize, false, $"c2d1b{bayIdx}-stk") ||
                        !MergeInto(bay, ref bCur, c2D1Hw, $"c2d1b{bayIdx}->hw"))
                        return null;
                    double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);
                    if (!BindMines(bay, mines, spec.Raw2ItemId, raw2Ch, rate, dstC2))
                        return null;
                    LockChain(bay);
                }
            }

            if (spec.Chain2D2NBays.Count > 0)
            {
                int firstAx2N = BayAisleX(spec.Chain2D2NBays[0].BayIndex);
                var c2D2NHw = new List<TransportCell>(); var ho = new HashSet<GridCoord3D>(); double hc = 0;
                var hCur = CentralLChainCursor.FromAirLanding(G(firstAx2N, deck2Y - 1, c2D2NHwZ), D);
                if (!AddFlatRun(c2D2NHw, ho, ref hc, ref hCur, firstAx2N, c2DropX - 1, true, c2D2NHwZ, deck2Y - 1, E, stackSize, false, "c2d2nhw-e") ||
                    !AddFreefall(c2D2NHw, ho, ref hc, ref hCur, G(c2DropX, deck2Y - 1, hCur.Candidates[0].Port.ExternalNeighborCell.Z), groundY + 1, raw2Ch, stackSize, false, "c2d2nhw-drop") ||
                    !MergeInto(c2D2NHw, ref hCur, c2GroundHw, "c2d2nhw->ghw"))
                    return null;
                LockChain(c2D2NHw);

                int d2StackZ = d2NorthDropZ - 2;
                foreach (var (bayIdx, mines) in spec.Chain2D2NBays)
                {
                    int ax = BayAisleX(bayIdx);
                    int minOutZ = mines.Min(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                    var bay = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                    var bCur = CentralLChainCursor.FromAirLanding(G(ax, deck2Y, minOutZ), E);
                    if (!AddFlatRun(bay, bo, ref bc, ref bCur, minOutZ, d2StackZ - 1, false, ax, deck2Y, S, 1, false, $"c2nb{bayIdx}-s") ||
                        !AddPiece(bay, bo, ref bc, ref bCur, stackPacer, S, B(ax, deck2Y, d2StackZ, beltW, 2, 2), stackSize, false, $"c2nb{bayIdx}-stk") ||
                        !AddPiece(bay, bo, ref bc, ref bCur, belt1, S, B(ax, deck2Y + 1, d2NorthDropZ, beltW, 1, 1), stackSize, false, $"c2nb{bayIdx}-b1") ||
                        !AddFreefall(bay, bo, ref bc, ref bCur, G(bCur.Candidates[0].Port.ExternalNeighborCell.X, deck2Y + 1, d2NorthDropZ + 1), deck2Y, raw2Ch, stackSize, false, $"c2nb{bayIdx}-drop"))
                        return null;
                    if (c2D2NHwZ > d2NorthDropZ + 1 &&
                        !AddFlatRun(bay, bo, ref bc, ref bCur, d2NorthDropZ + 1, c2D2NHwZ - 1, false, ax, deck2Y - 1, S, stackSize, false, $"c2nb{bayIdx}-run", useOnlyBelt1: true))
                        return null;
                    if (!MergeInto(bay, ref bCur, c2D2NHw, $"c2nb{bayIdx}->hw"))
                        return null;
                    double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);
                    if (!BindMines(bay, mines, spec.Raw2ItemId, raw2Ch, rate, dstC2))
                        return null;
                    LockChain(bay);
                }
            }

            if (spec.Chain2D2SBays.Count > 0)
            {
                int firstAx2S = BayAisleX(spec.Chain2D2SBays[0].BayIndex);
                int c2SStackX = c2DropX - 3;
                int c2SColZ = spec.Plot.MaxExclusive.Z - beltW; // Z=58..59
                var c2S = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
                var sCur = CentralLChainCursor.FromAirLanding(G(firstAx2S, final1Y, c2SColZ + 1), D);
                if (!AddFlatRun(c2S, so, ref sc, ref sCur, firstAx2S, c2SStackX - 1, true, c2SColZ, final1Y, E, 1, false, "c2s-e0") ||
                    !AddPiece(c2S, so, ref sc, ref sCur, stackPacer, E, B(c2SStackX, final1Y, c2SColZ, 2, 2, beltW), stackSize, false, "c2s-stk") ||
                    !AddPiece(c2S, so, ref sc, ref sCur, belt1, E, B(c2SStackX + 2, final1Y + 1, c2SColZ, 1, 1, beltW), stackSize, false, "c2s-e1") ||
                    !AddFreefall(c2S, so, ref sc, ref sCur, G(c2DropX, final1Y + 1, sCur.Candidates[0].Port.ExternalNeighborCell.Z), groundY + 1, raw2Ch, stackSize, false, "c2s-drop") ||
                    !MergeInto(c2S, ref sCur, c2GroundHw, "c2s->ghw"))
                    return null;
                LockChain(c2S);

                int c2SEndZ = c2SColZ; // Z=58 (sai em Z=59 -> cai direto em c2S@Y=6,Z=58..59)
                foreach (var (bayIdx, mines) in spec.Chain2D2SBays)
                {
                    int ax = BayAisleX(bayIdx);
                    int minOutZ = mines.Min(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                    var bay = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                    var bCur = CentralLChainCursor.FromAirLanding(G(ax, deck2Y, minOutZ), E);
                    if (!AddFlatRun(bay, bo, ref bc, ref bCur, minOutZ, c2SEndZ, false, ax, deck2Y, S, 1, false, $"c2sb{bayIdx}-s") ||
                        !AddFreefall(bay, bo, ref bc, ref bCur, G(bCur.Candidates[0].Port.ExternalNeighborCell.X, deck2Y, c2SEndZ + 1), final1Y + 1, raw2Ch, 1, false, $"c2sb{bayIdx}-drop") ||
                        !MergeInto(bay, ref bCur, c2S, $"c2sb{bayIdx}->c2s"))
                        return null;
                    double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);
                    if (!BindMines(bay, mines, spec.Raw2ItemId, raw2Ch, rate, dstC2))
                        return null;
                    LockChain(bay);
                }
            }
        }

        OptimizationRunContext.Log($"UCASCADED_ROUTED machines={candidate.Placeables.Count} anchors={candidate.Space.FixedAnchors.Count} routes={candidate.Routes.Count}");
        return candidate;

        static int curZ(CentralLChainCursor cursor, int fallback) =>
            cursor.Candidates.Count > 0 ? cursor.Candidates[0].Port.ExternalNeighborCell.Z : fallback;
    }
}
