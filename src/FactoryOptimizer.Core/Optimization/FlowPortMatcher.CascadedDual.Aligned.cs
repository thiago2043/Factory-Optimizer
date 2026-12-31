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
    /// rotacionado em 90° e alinhado às baías (<c>cascaded_dual_unified_aligned</c>):
    /// vendas diretas compartilhadas, acoplamentos <c>C1 -&gt; C2</c>, cadeia <c>Pre2 -&gt; Final2</c>,
    /// três troncos <c>5×</c>-empilhados, retiradas laterais e coletores das baías puras de 12 fileiras.
    /// Totalmente genérico: não referencia nomes de itens, máquinas, receitas ou peças de jogo.
    /// </summary>
    private static FactoryLayout? TryRouteUnifiedCascadedDualAlignedBus(
        FactoryCatalog catalog,
        ProductionPlan plan,
        PlacementResult placement,
        RoutingOptions options,
        UnifiedCascadedDualAlignedBusSpec spec)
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
        int oz = spec.Plot.Min.Z;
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
                OptimizationRunContext.Log($"UACASCADED bad box {logCtx} piece={piece.Id} h={heading} box={box}");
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
                OptimizationRunContext.Log($"UACASCADED bad entry {logCtx} piece={piece.Id} h={heading} orig={origin} cands=[{candsDesc}]");
                return false;
            }

            var swept = piece.ProjectSweptCells(origin, heading);
            foreach (var c in swept)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || (!allowShared && (lockedCells.Contains(c) || own.Contains(c))))
                {
                    OptimizationRunContext.Log($"UACASCADED blocked {logCtx} piece={piece.Id} h={heading} bad={c} box={box}");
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
                OptimizationRunContext.Log($"UACASCADED drop miss {logCtx} startAir={startAir} cands=[{candsDesc}]");
                return false;
            }
            for (int y = startAir.Y; y >= endY; y--)
            {
                var air = G(startAir.X, y, startAir.Z);
                if (!candidate.Space.Contains(air) || candidate.IsCellOccupiedByPlaceable(air) ||
                    candidate.Space.IsCellOccupiedByAnchor(air) || (!allowShared && (lockedCells.Contains(air) || own.Contains(air))))
                {
                    OptimizationRunContext.Log($"UACASCADED blocked drop {logCtx} air={air}");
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

        WorldPort? FindMachineInputByFace(MachineInstance m, Direction3D face, int minZ, int maxZ, int y)
        {
            var match = m.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output &&
                            p.WorldFace == face &&
                            p.WorldCell.Y == y &&
                            p.WorldCell.Z >= minZ && p.WorldCell.Z <= maxZ)
                .OrderBy(p => p.WorldCell.Z)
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
                if (face == W || face == E || face == N || face == S)
                {
                    var covered = inputs.FirstOrDefault(p =>
                        p.WorldFace == Direction3D.Up &&
                        TransportTopology.IsCoveredInputContact(candidate, p, nb));
                    if (covered.Definition is not null)
                    {
                        PatchPrevExit(cells, ref cursor, outIdx);
                        return covered;
                    }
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
                var covered = ports.FirstOrDefault(p =>
                    p.WorldFace == Direction3D.Up &&
                    TransportTopology.IsCoveredInputContact(candidate, p, nb));
                if (covered.Definition is not null)
                {
                    PatchPrevExit(cells, ref cursor, outIdx);
                    return covered;
                }
            }
            return null;
        }

        List<TransportCell>? SliceFrom(List<TransportCell> chain, GridCoord3D joinCell, Direction3D inDir, int? overrideUnitsPerVol = null)
        {
            int idx = chain.FindIndex(c => c.Cell == joinCell);
            if (idx < 0)
            {
                OptimizationRunContext.Log($"UACASCADED slice miss join={joinCell}");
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
                int? u = overrideUnitsPerVol ?? c.UnitsPerVolume;
                if (c0.PieceId is null && k == idx)
                {
                    res.Add(c with { IncomingDirection = inDir, UnitsPerVolume = u });
                }
                else if (c0.PieceId is not null && c.PieceOrigin == c0.PieceOrigin && c.PieceId == c0.PieceId)
                {
                    res.Add(c with
                    {
                        IncomingDirection = inDir,
                        PieceEntryCell = joinCell,
                        PieceEntryDirection = inDir,
                        UnitsPerVolume = u
                    });
                }
                else
                {
                    res.Add(overrideUnitsPerVol.HasValue ? c with { UnitsPerVolume = overrideUnitsPerVol } : c);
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
                // Nunca fundir diretamente numa célula de queda livre no ar (ex.: d1-drop),
                // pois peças como stack container exigem entrada física marcada como esteira.
                if (c0.PieceId is null) continue;
                if (c0.PieceOrigin is { } orig && c0.PieceHeading is { } heading &&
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
            OptimizationRunContext.Log($"UACASCADED merge miss {logCtx} cands=[{candsDesc}]");
            return false;
        }

        bool BindMines(
            List<TransportCell> chain, IEnumerable<MachineInstance> mines,
            string itemId, FlowChannel ch, double rate, WorldPort dst, int? overrideUnitsPerVol = null)
        {
            foreach (var m in mines)
            {
                var sr = GetPrimaryOut(m);
                var nb = sr.ExternalNeighborCell;
                var routeCells = SliceFrom(chain, nb, sr.WorldFace, overrideUnitsPerVol);
                if (routeCells is null)
                {
                    OptimizationRunContext.Log($"UACASCADED mine bind miss {m.InstanceId} nb={nb}");
                    return false;
                }
                candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", itemId, ch, rate, sr, dst, routeCells, 1.0));
            }
            return true;
        }

        Direction3D HeadingForOutput(TransportPieceDef piece, Direction3D desiredFace) =>
            Direction3D.East.RotateClockwiseY((int)desiredFace - (int)piece.Connections!.Outputs[0].Face);

        var rampUpN = HeadingForOutput(rampUp, N);
        var rampUpS = HeadingForOutput(rampUp, S);
        var rampUpE = HeadingForOutput(rampUp, E);
        var rampUpW = HeadingForOutput(rampUp, W);
        int rampUpLen = rampUp.SweptLocalCells.Max(c => c.X) - rampUp.SweptLocalCells.Min(c => c.X) + 1;

        double cons2Rate = spec.Rec2A.CyclesPerSecond(spec.C2_0[0].Definition, 1) * spec.Rec2A.Inputs[spec.IntermediateItemId];
        double soldRate = spec.Rec2A.CyclesPerSecond(spec.C2_0[0].Definition, 1) * spec.Rec2A.Outputs[spec.SoldItemId];
        int totalPairs = spec.C2_0.Length + spec.C2_1.Length + spec.C2_2.Length;
        double trunkVolRate = totalPairs * cons2Rate / stackSize;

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
            OptimizationRunContext.Log($"UACASCADED direct sell miss {c2.InstanceId} -> {sell.InstanceId}");
            return false;
        }
        for (int r = 0; r < spec.Rows; r++)
        {
            if (!AddDirectSale(spec.C2_0[r], spec.Sell0[r]) ||
                !AddDirectSale(spec.C2_1[r], spec.Sell1[r]) ||
                !AddDirectSale(spec.C2_2[r], spec.Sell1[r]))
                return null;
        }

        // 2. Rotas intermediárias C1 -> C2 (planas em Y=0 nas colunas Oeste/Central e queda reta em X=59 na coluna Leste).
        for (int r = 0; r < spec.Rows; r++)
        {
            int z = spec.C1_0[r].Origin.Z;
            var src0 = GetPrimaryOut(spec.C1_0[r]);
            var cells0 = new List<TransportCell>();
            var own0 = new HashSet<GridCoord3D>();
            double cost0 = 0;
            var cur0 = CentralLChainCursor.FromPort(src0);
            if (!AddPiece(cells0, own0, ref cost0, ref cur0, belt1, W, B(spec.C1_0X - 1, groundY, z + 2, 1, 1, beltW), 1, false, $"c10-{r}-w0"))
                return null;
            int ez0 = cur0.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells0, own0, ref cost0, ref cur0, ez0, z + 2, false, spec.C1_0X - 3, groundY, N, 1, false, $"c10-{r}-n") ||
                !AddPiece(cells0, own0, ref cost0, ref cur0, belt3, W, B(spec.C1_0X - 4, groundY, z, 3, 1, beltW), 1, false, $"c10-{r}-b3") ||
                !AddPiece(cells0, own0, ref cost0, ref cur0, belt1, W, B(spec.C1_0X - 5, groundY, z, 1, 1, beltW), 1, false, $"c10-{r}-w1") ||
                FindBufPortFromCursor(cells0, ref cur0, spec.C2_0[r], spec.IntermediateItemId) is not { } dst0)
                return null;
            CommitRoute(new TransportRoute($"inter-{spec.C1_0[r].InstanceId}", spec.IntermediateItemId, interCh, cons2Rate,
                src0, dst0, cells0, cost0));

            var src1 = GetPrimaryOut(spec.C1_1[r]);
            var cells1 = new List<TransportCell>();
            var own1 = new HashSet<GridCoord3D>();
            double cost1 = 0;
            var cur1 = CentralLChainCursor.FromPort(src1);
            if (!AddPiece(cells1, own1, ref cost1, ref cur1, belt1, E, B(spec.C2_1CorrX, groundY, z + 2, 1, 1, beltW), 1, false, $"c11-{r}-e0"))
                return null;
            int ez1 = cur1.Candidates[0].Port.ExternalNeighborCell.Z;
            if (!AddFlatRun(cells1, own1, ref cost1, ref cur1, ez1, z + 2, false, spec.C2_1CorrX + 1, groundY, N, 1, false, $"c11-{r}-n") ||
                !AddPiece(cells1, own1, ref cost1, ref cur1, belt3, E, B(spec.C2_1CorrX + 1, groundY, z, 3, 1, beltW), 1, false, $"c11-{r}-b3") ||
                !AddPiece(cells1, own1, ref cost1, ref cur1, belt1, E, B(spec.C2_1CorrX + 4, groundY, z, 1, 1, beltW), 1, false, $"c11-{r}-e1") ||
                FindBufPortFromCursor(cells1, ref cur1, spec.C2_1[r], spec.IntermediateItemId) is not { } dst1)
                return null;
            CommitRoute(new TransportRoute($"inter-{spec.C1_1[r].InstanceId}", spec.IntermediateItemId, interCh, cons2Rate,
                src1, dst1, cells1, cost1));

            var src2 = GetPrimaryOut(spec.C1_2[r]);
            int dropX = src2.ExternalNeighborCell.X;
            int pz = src2.ExternalNeighborCell.Z;
            var cells2 = new List<TransportCell>();
            var own2 = new HashSet<GridCoord3D>();
            double cost2 = 0;
            var cur2 = CentralLChainCursor.FromPort(src2);
            if (!AddFreefall(cells2, own2, ref cost2, ref cur2, G(dropX, deck1Y, pz), deck1Y, interCh, 1, false, $"c12-{r}-drop") ||
                !AddFlatRun(cells2, own2, ref cost2, ref cur2, dropX, spec.C2_2CorrX, true, z + 4, deck1Y - 1, W, 1, false, $"c12-{r}-w") ||
                FindBufPortFromCursor(cells2, ref cur2, spec.C2_2[r], spec.IntermediateItemId) is not { } dst2)
                return null;
            CommitRoute(new TransportRoute($"inter-{spec.C1_2[r].InstanceId}", spec.IntermediateItemId, interCh, cons2Rate,
                src2, dst2, cells2, cost2));
        }

        // 3. Acoplamento Pre2Stages -> Final2 (5× empilhado em Y=0, Z=1..2).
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
            int bridgeZ = System.Math.Clamp(src.ExternalNeighborCell.Z - (src.ExternalNeighborCell.Z == down.Origin.Z + 1 ? 0 : 1), oz, oz + 1);
            if (!AddFlatRun(cells, own, ref cost, ref cur, up.Origin.X - 1, down.Bounds.MaxExclusive.X, true, bridgeZ, groundY, W,
                    stackSize, false, $"chain2-bridge-{i}") ||
                FindMachineInputFromCursor(cells, ref cur, down) is not { } dst)
                return null;
            CommitRoute(new TransportRoute($"chain2-stage-{i}", stageItem, stageCh, trunkVolRate,
                src, dst, cells, cost));
        }

        // 4. Três troncos 5×-empilhados.
        int c2_0SpineX = spec.C2_0CorrX + spec.CorrDepth;       // X = 12..13
        int c1SpineX = spec.C1CorrX + spec.CorrDepth;           // X = 23..24
        int c2_1SpineX = spec.C2_1CorrX;                        // X = 34..35
        int c2_2SpineX = spec.C2_2CorrX + spec.CorrDepth + 1;   // X = 57..58
        int southHWZ = spec.Plot.MaxExclusive.Z - spec.SouthHW; // Z = 58..59
        int f0Y = spec.Final0.Origin.Y;                         // Y = 4
        int f1Y = spec.Final1.Origin.Y;                         // Y = 6

        var f0Out = spec.Final0.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Input && p.WorldFace == W)
            .OrderByDescending(p => p.WorldCell.Z)
            .First();
        int f0OutMinZ = spec.Final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.Z);
        var f1Out = spec.Final1.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Input && p.WorldFace == W)
            .OrderByDescending(p => p.WorldCell.Z)
            .First();
        int f1OutMinZ = spec.Final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.Z);
        var f2Out = GetPrimaryOut(spec.Final2);
        int f2OutMinZ = spec.Final2.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input).Min(p => p.WorldCell.Z);

        // 4a. Trunk 0 (Chain0: Final0 -> C1_2Corr@Y=4 -> SouthHW@Y=3 -> C1Corr@Y=0 -> árvore 6 vias balanceada em C1_0[0..2] e C1_1[0..2])
        {
            int z0 = spec.C1_0[0].Origin.Z; // Z=4..5
            int z1 = spec.C1_0[1].Origin.Z; // Z=10..11
            int z2 = spec.C1_0[2].Origin.Z; // Z=16..17
            int westX = spec.C1_0X + spec.WC; // X=20
            int eastX = spec.C1_1X - 1;       // X=27
            double branchRate = trunkVolRate / 6.0;
            var routes = new List<TransportRoute>(6);

            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(f0Out);
            // Começa em f0OutMinZ+1 (Z=3) para alinhar com a saída preferencial West (PreferLeftOutput).
            if (!AddFlatRun(cells, own, ref cost, ref cur, f0OutMinZ + 1, southHWZ - 1, false, spec.C1_2CorrX, f0Y, S, stackSize, false, "t0-s0") ||
                !AddFreefall(cells, own, ref cost, ref cur, G(spec.C1_2CorrX, f0Y, southHWZ), groundY + 4, ch0, stackSize, false, "t0-drop0") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, W, B(spec.C1_2CorrX, groundY + 3, southHWZ, 1, 1, beltW), stackSize, false, "t0-w1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, spec.C1_2CorrX - 1, c1SpineX, true, southHWZ, groundY + 3, W, stackSize, false, "t0-w2") ||
                !AddFreefall(cells, own, ref cost, ref cur, G(c1SpineX - 1, groundY + 3, southHWZ + 1), groundY + 1, ch0, stackSize, false, "t0-drop1") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, E, B(c1SpineX - 1, groundY, southHWZ, 1, 1, beltW), stackSize, false, "t0-land1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, southHWZ + 1, z1 + 4, false, c1SpineX, groundY, N, stackSize, false, "t0-n0") ||
                !AddPiece(cells, own, ref cost, ref cur, stackPacer, N, B(c1SpineX, groundY, z1 + 2, beltW, 2, 2), stackSize, false, "t0-split0"))
                return null;

            // Sub-árvore Oeste: split0 -> belt1(W) -> TripleSplitter(W) -> C1_0[0], C1_0[1], C1_0[2].
            var wCells = new List<TransportCell>(cells);
            var wOwn = new HashSet<GridCoord3D>(own);
            double wCost = cost;
            var wCur = cur;
            if (!AddFreefall(wCells, wOwn, ref wCost, ref wCur, G(c1SpineX, groundY + 1, z1 + 1), groundY + 1, ch0, stackSize, false, "t0-w-drop") ||
                !AddPiece(wCells, wOwn, ref wCost, ref wCur, belt1, W, B(c1SpineX, groundY, z1, 1, 1, beltW), stackSize, false, "t0-in-w") ||
                !AddPiece(wCells, wOwn, ref wCost, ref wCur, spec.TripleSplitter, W, B(westX + 1, groundY, z1, beltW, 2, 2), stackSize, false, "t0-w-tsplit"))
                return null;
            {
                var bc = new List<TransportCell>(wCells); var bo = new HashSet<GridCoord3D>(wOwn); double bcost = wCost; var bcur = wCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(westX + 1, groundY + 1, z1 - 1), groundY + 1, ch0, stackSize, false, "t0-w0-drop") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, z1 - 1, z0 + beltW, false, westX + 1, groundY, N, stackSize, false, "t0-w0-n") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, westX + 1, westX, true, z0, groundY, W, stackSize, false, "t0-w0-w", useOnlyBelt1: true) ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_0[0], spec.Chain0ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}-w0", spec.Chain0ItemId, ch0, branchRate, f0Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(wCells); var bo = new HashSet<GridCoord3D>(wOwn); double bcost = wCost; var bcur = wCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(westX, groundY + 1, z1), groundY + 1, ch0, stackSize, false, "t0-w1-drop") ||
                    !AddPiece(bc, bo, ref bcost, ref bcur, belt1, W, B(westX, groundY, z1, 1, 1, beltW), stackSize, false, "t0-w1-b") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_0[1], spec.Chain0ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}-w1", spec.Chain0ItemId, ch0, branchRate, f0Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(wCells); var bo = new HashSet<GridCoord3D>(wOwn); double bcost = wCost; var bcur = wCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(westX + 1, groundY + 1, z1 + beltW), groundY + 1, ch0, stackSize, false, "t0-w2-drop") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, z1 + beltW, z2 - 1, false, westX + 1, groundY, S, stackSize, false, "t0-w2-s") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, westX + 1, westX, true, z2, groundY, W, stackSize, false, "t0-w2-w", useOnlyBelt1: true) ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_0[2], spec.Chain0ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}-w2", spec.Chain0ItemId, ch0, branchRate, f0Out, dst, bc, bcost));
            }

            // Sub-árvore Leste: split0 -> belt1(E) -> TripleSplitter(E) -> C1_1[0], C1_1[1], C1_1[2].
            var eCells = new List<TransportCell>(cells);
            var eOwn = new HashSet<GridCoord3D>(own);
            double eCost = cost;
            var eCur = cur;
            if (!AddFreefall(eCells, eOwn, ref eCost, ref eCur, G(c1SpineX + 1, groundY + 1, z1 + 1), groundY + 1, ch0, stackSize, false, "t0-e-drop") ||
                !AddPiece(eCells, eOwn, ref eCost, ref eCur, belt1, E, B(c1SpineX + 1, groundY, z1, 1, 1, beltW), stackSize, false, "t0-in-e") ||
                !AddPiece(eCells, eOwn, ref eCost, ref eCur, spec.TripleSplitter, E, B(c1SpineX + 2, groundY, z1, beltW, 2, 2), stackSize, false, "t0-e-tsplit"))
                return null;
            {
                var bc = new List<TransportCell>(eCells); var bo = new HashSet<GridCoord3D>(eOwn); double bcost = eCost; var bcur = eCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(c1SpineX + 3, groundY + 1, z1 - 1), groundY + 1, ch0, stackSize, false, "t0-e0-drop") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, z1 - 1, z0 + beltW, false, c1SpineX + 2, groundY, N, stackSize, false, "t0-e0-n") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, c1SpineX + 2, eastX, true, z0, groundY, E, stackSize, false, "t0-e0-e") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_1[0], spec.Chain0ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}-e0", spec.Chain0ItemId, ch0, branchRate, f0Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(eCells); var bo = new HashSet<GridCoord3D>(eOwn); double bcost = eCost; var bcur = eCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(eastX, groundY + 1, z1 + 1), groundY + 1, ch0, stackSize, false, "t0-e1-drop") ||
                    !AddPiece(bc, bo, ref bcost, ref bcur, belt1, E, B(eastX, groundY, z1, 1, 1, beltW), stackSize, false, "t0-e1-b") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_1[1], spec.Chain0ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}-e1", spec.Chain0ItemId, ch0, branchRate, f0Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(eCells); var bo = new HashSet<GridCoord3D>(eOwn); double bcost = eCost; var bcur = eCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(c1SpineX + 3, groundY + 1, z1 + beltW), groundY + 1, ch0, stackSize, false, "t0-e2-drop") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, z1 + beltW, z2 - 1, false, c1SpineX + 2, groundY, S, stackSize, false, "t0-e2-s") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, c1SpineX + 2, eastX, true, z2, groundY, E, stackSize, false, "t0-e2-e") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_1[2], spec.Chain0ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain0FinalRecipeId}-e2", spec.Chain0ItemId, ch0, branchRate, f0Out, dst, bc, bcost));
            }

            foreach (var r in routes) CommitRoute(r);
        }

        // 4b. Trunk 1 (Chain1: Final1 -> C1_2Corr@Y=6 -> SouthHW@Y=2 -> C1Corr@Y=1 -> árvore 6 vias balanceada em C1_0[0..2] e C1_1[0..2])
        {
            int z0 = spec.C1_0[0].Origin.Z + spec.DC - beltW; // Z=8..9
            int z1 = spec.C1_0[1].Origin.Z + spec.DC - beltW; // Z=14..15
            int z2 = spec.C1_0[2].Origin.Z + spec.DC - beltW; // Z=20..21
            int westX = spec.C1_0X + spec.WC; // X=20
            int eastX = spec.C1_1X - 1;       // X=27
            int t1Y = groundY + 1;            // Y=1
            int t1TopY = groundY + 2;         // Y=2
            double branchRate = trunkVolRate / 6.0;
            var routes = new List<TransportRoute>(6);

            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(f1Out);
            if (!AddFlatRun(cells, own, ref cost, ref cur, f1OutMinZ + 1, southHWZ - 1, false, spec.C1_2CorrX, f1Y, S, stackSize, false, "t1-s0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, spec.C1_2CorrX, spec.C1_2CorrX + 1, true, southHWZ, f1Y, E, stackSize, false, "t1-e0", useOnlyBelt1: true) ||
                !AddFreefall(cells, own, ref cost, ref cur, G(spec.C1_2CorrX + beltW, f1Y, southHWZ + 1), groundY + 3, ch1, stackSize, false, "t1-drop1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, spec.C1_2CorrX + beltW, c1SpineX + 3, true, southHWZ, groundY + 2, W, stackSize, false, "t1-w1") ||
                !AddFreefall(cells, own, ref cost, ref cur, G(c1SpineX + 2, groundY + 2, southHWZ + 1), groundY + 2, ch1, stackSize, false, "t1-drop2") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, W, B(c1SpineX + 2, t1Y, southHWZ, 1, 1, beltW), stackSize, false, "t1-w2") ||
                !AddFlatRun(cells, own, ref cost, ref cur, southHWZ + 1, z1 + 4, false, c1SpineX, t1Y, N, stackSize, false, "t1-n0") ||
                !AddPiece(cells, own, ref cost, ref cur, stackPacer, N, B(c1SpineX, t1Y, z1 + 2, beltW, 2, 2), stackSize, false, "t1-split0"))
                return null;

            // Sub-árvore Oeste em Y=1..2 (sem queda livre nas faces N/S -> entrega horizontal em Y=2 sobre portas Up com dy=2).
            var wCells = new List<TransportCell>(cells);
            var wOwn = new HashSet<GridCoord3D>(own);
            double wCost = cost;
            var wCur = cur;
            if (!AddFreefall(wCells, wOwn, ref wCost, ref wCur, G(c1SpineX, t1TopY, z1 + 1), t1TopY, ch1, stackSize, false, "t1-w-drop") ||
                !AddPiece(wCells, wOwn, ref wCost, ref wCur, belt1, W, B(c1SpineX, t1Y, z1, 1, 1, beltW), stackSize, false, "t1-in-w") ||
                !AddPiece(wCells, wOwn, ref wCost, ref wCur, spec.TripleSplitter, W, B(westX + 1, t1Y, z1, beltW, 2, 2), stackSize, false, "t1-w-tsplit"))
                return null;
            {
                var bc = new List<TransportCell>(wCells); var bo = new HashSet<GridCoord3D>(wOwn); double bcost = wCost; var bcur = wCur;
                if (!AddFlatRun(bc, bo, ref bcost, ref bcur, z1 - 1, z0 + beltW, false, westX + 1, t1TopY, N, stackSize, false, "t1-w0-n") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, westX + 1, westX, true, z0, t1TopY, W, stackSize, false, "t1-w0-w", useOnlyBelt1: true) ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_0[0], spec.Chain1ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}-w0", spec.Chain1ItemId, ch1, branchRate, f1Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(wCells); var bo = new HashSet<GridCoord3D>(wOwn); double bcost = wCost; var bcur = wCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(westX, t1TopY, z1), t1TopY, ch1, stackSize, false, "t1-w1-drop") ||
                    !AddPiece(bc, bo, ref bcost, ref bcur, belt1, W, B(westX, t1Y, z1, 1, 1, beltW), stackSize, false, "t1-w1-b") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_0[1], spec.Chain1ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}-w1", spec.Chain1ItemId, ch1, branchRate, f1Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(wCells); var bo = new HashSet<GridCoord3D>(wOwn); double bcost = wCost; var bcur = wCur;
                if (!AddFlatRun(bc, bo, ref bcost, ref bcur, z1 + beltW, z2 - 1, false, westX + 1, t1TopY, S, stackSize, false, "t1-w2-s") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, westX + 1, westX, true, z2, t1TopY, W, stackSize, false, "t1-w2-w", useOnlyBelt1: true) ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_0[2], spec.Chain1ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}-w2", spec.Chain1ItemId, ch1, branchRate, f1Out, dst, bc, bcost));
            }

            // Sub-árvore Leste em Y=1..2.
            var eCells = new List<TransportCell>(cells);
            var eOwn = new HashSet<GridCoord3D>(own);
            double eCost = cost;
            var eCur = cur;
            if (!AddFreefall(eCells, eOwn, ref eCost, ref eCur, G(c1SpineX + 1, t1TopY, z1 + 1), t1TopY, ch1, stackSize, false, "t1-e-drop") ||
                !AddPiece(eCells, eOwn, ref eCost, ref eCur, belt1, E, B(c1SpineX + 1, t1Y, z1, 1, 1, beltW), stackSize, false, "t1-in-e") ||
                !AddPiece(eCells, eOwn, ref eCost, ref eCur, spec.TripleSplitter, E, B(c1SpineX + 2, t1Y, z1, beltW, 2, 2), stackSize, false, "t1-e-tsplit"))
                return null;
            {
                var bc = new List<TransportCell>(eCells); var bo = new HashSet<GridCoord3D>(eOwn); double bcost = eCost; var bcur = eCur;
                if (!AddFlatRun(bc, bo, ref bcost, ref bcur, z1 - 1, z0 + beltW, false, c1SpineX + 2, t1TopY, N, stackSize, false, "t1-e0-n") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, c1SpineX + 2, eastX, true, z0, t1TopY, E, stackSize, false, "t1-e0-e") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_1[0], spec.Chain1ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}-e0", spec.Chain1ItemId, ch1, branchRate, f1Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(eCells); var bo = new HashSet<GridCoord3D>(eOwn); double bcost = eCost; var bcur = eCur;
                if (!AddFreefall(bc, bo, ref bcost, ref bcur, G(eastX, t1TopY, z1 + 1), t1TopY, ch1, stackSize, false, "t1-e1-drop") ||
                    !AddPiece(bc, bo, ref bcost, ref bcur, belt1, E, B(eastX, t1Y, z1, 1, 1, beltW), stackSize, false, "t1-e1-b") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_1[1], spec.Chain1ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}-e1", spec.Chain1ItemId, ch1, branchRate, f1Out, dst, bc, bcost));
            }
            {
                var bc = new List<TransportCell>(eCells); var bo = new HashSet<GridCoord3D>(eOwn); double bcost = eCost; var bcur = eCur;
                if (!AddFlatRun(bc, bo, ref bcost, ref bcur, z1 + beltW, z2 - 1, false, c1SpineX + 2, t1TopY, S, stackSize, false, "t1-e2-s") ||
                    !AddFlatRun(bc, bo, ref bcost, ref bcur, c1SpineX + 2, eastX, true, z2, t1TopY, E, stackSize, false, "t1-e2-e") ||
                    FindBufPortFromCursor(bc, ref bcur, spec.C1_1[2], spec.Chain1ItemId) is not { } dst)
                    return null;
                routes.Add(new TransportRoute($"trunk-{spec.Chain1FinalRecipeId}-e2", spec.Chain1ItemId, ch1, branchRate, f1Out, dst, bc, bcost));
            }

            foreach (var r in routes) CommitRoute(r);
        }

        // 4c. Trunk 2 (Chain2: Final2 -> t2-up(W) -> X=0..1@Y=1 -> SouthHW@Y=1 -> C2_0Corr@Y=1 -> NorthHW@Y=1,Z=0..1 -> C2_1Corr@Y=1 -> SouthHW@Y=0 -> C2_2Corr@Y=0 -> C2_2[0])
        {
            var tail = spec.C2_2[0];
            int tailZ = tail.Origin.Z; // Z=4..5
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            var cur = CentralLChainCursor.FromPort(f2Out);
            if (!AddPiece(cells, own, ref cost, ref cur, rampUp, rampUpW, B(spec.Final2.Origin.X - rampUpLen, groundY, f2OutMinZ, rampUpLen, 3, beltW), stackSize, false, "t2-up"))
                return null;
            int upExitY = cur.Candidates[0].Port.ExternalNeighborCell.Y;
            if (!AddPiece(cells, own, ref cost, ref cur, belt1, W, B(spec.Final2.Origin.X - rampUpLen - 1, upExitY, f2OutMinZ, 1, 1, beltW), stackSize, false, "t2-up-land") ||
                !AddFreefall(cells, own, ref cost, ref cur, cur.Candidates[0].Port.ExternalNeighborCell, groundY + 2, ch2, stackSize, false, "t2-up-drop") ||
                !AddPiece(cells, own, ref cost, ref cur, belt1, W, B(ox + beltW, groundY + 1, f2OutMinZ, 1, 1, beltW), stackSize, false, "t2-w0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, f2OutMinZ + 1, southHWZ - 1, false, ox, groundY + 1, S, stackSize, false, "t2-s0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, ox, c2_0SpineX - 1, true, southHWZ, groundY + 1, E, stackSize, false, "t2-e0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, southHWZ + 1, oz + beltW, false, c2_0SpineX, groundY + 1, N, stackSize, false, "t2-n0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_0SpineX, c2_1SpineX - 1, true, oz, groundY + 1, E, stackSize, false, "t2-e1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, oz + 1, southHWZ - 1, false, c2_1SpineX, groundY + 1, S, stackSize, false, "t2-s1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_1SpineX, c2_1SpineX + 1, true, southHWZ, groundY + 1, E, stackSize, false, "t2-e2a", useOnlyBelt1: true) ||
                !AddFreefall(cells, own, ref cost, ref cur, G(c2_1SpineX + beltW, groundY + 1, southHWZ + 1), groundY + 1, ch2, stackSize, false, "t2-drop0") ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_1SpineX + beltW, c2_2SpineX - 1, true, southHWZ, groundY, E, stackSize, false, "t2-e2b") ||
                !AddFlatRun(cells, own, ref cost, ref cur, southHWZ + 1, tailZ + beltW, false, c2_2SpineX, groundY, N, stackSize, false, "t2-n1") ||
                !AddFlatRun(cells, own, ref cost, ref cur, c2_2SpineX, spec.C2_2X + spec.WC, true, tailZ, groundY, W, stackSize, false, "t2-tail-w", useOnlyBelt1: true) ||
                FindBufPortFromCursor(cells, ref cur, tail, spec.Chain2ItemId) is not { } dst2)
                return null;
            CommitRoute(new TransportRoute($"trunk-{spec.Chain2FinalRecipeId}", spec.Chain2ItemId, ch2, trunkVolRate,
                f2Out, dst2, cells, cost));
        }

        // Helpers compartilhados pelas retiradas laterais explícitas (4d e 4e).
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
        int b1WPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, W).First();
        int b1NPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, N).First();
        int b1SPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, S).First();
        int b1EPrimary = TransportTopology.OrderTransportOutputs(candidate, belt1, E).First();

        // 4d. Retiradas laterais explícitas em C2_2[1..^1] (Y=0..1, dy=1) com 2º tap em C2_2[1..5]
        // para absorver rajadas de pilhas quando BufferCapacity = 1.
        if (spec.C2_2.Length >= 2)
        {
            double c2TapRate = System.Math.Min(tap.MaxRatePerSecond, cons2Rate);
            int tapWPrimary = TransportTopology.OrderTransportOutputs(candidate, tap, W).First();
            int tapX = c2_2SpineX - 2;  // X = 56..57
            int b1W1X = c2_2SpineX - 3; // X = 55
            int b1W0X = c2_2SpineX - 4; // X = 54

            for (int r = 1; r < spec.C2_2.Length; r++)
            {
                var cons = spec.C2_2[r];
                var c2Rec = catalog.Recipes[cons.AssignedRecipeIds[0]];
                var c2Pos = c2Rec.InputPositions.FirstOrDefault(p =>
                    string.Equals(p.ItemId, spec.Chain2ItemId, StringComparison.OrdinalIgnoreCase));
                if (c2Pos is null) return null;
                var c2BufPorts = cons.GetExternalPorts()
                    .Where(p => p.Definition.Direction != PortDirection.Output &&
                                p.WorldFace == E &&
                                p.WorldCell.Y == groundY &&
                                cons.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == c2Pos.BufferId)
                    .OrderBy(p => p.WorldCell.Z)
                    .ToArray();
                if (c2BufPorts.Length == 0) return null;
                int slotZ = c2BufPorts[0].WorldCell.Z;

                if (!TryFindOrigin(belt1, W, B(b1W0X, groundY, slotZ, 1, 1, beltW), out var b1W0Orig) ||
                    !TryFindOrigin(belt1, W, B(b1W1X, groundY, slotZ, 1, 1, beltW), out var b1W1Orig) ||
                    !TryFindOrigin(tap, W, B(tapX, groundY, slotZ, 2, 2, beltW), out var tap1Orig))
                    return null;

                var b1W0Exit = b1W0Orig + TransportPieceDef.OrientOffset(belt1.Connections!.Outputs[b1WPrimary].ExitCell, W);
                var dstOpt = c2BufPorts.FirstOrDefault(p => p.WorldCell == b1W0Exit.Step(W));
                if (dstOpt.Definition is null) return null;

                var tapInMatch = tap.LocalInputPorts
                    .Select(p => (TransportPort?)p)
                    .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, W) == E);
                if (tapInMatch is not { } tapIn) return null;

                var tap1Entry = tap1Orig + TransportPieceDef.OrientOffset(tapIn.Cell, W);
                var tap1OutExit = tap1Orig + TransportPieceDef.OrientOffset(tap.Connections!.Outputs[tapWPrimary].ExitCell, W);
                var b1W1Exit = b1W1Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1WPrimary].ExitCell, W);

                if (!AreCellsFree(tap.ProjectSweptCells(tap1Orig, W)) ||
                    !AreCellsFree(belt1.ProjectSweptCells(b1W1Orig, W)) ||
                    !AreCellsFree(belt1.ProjectSweptCells(b1W0Orig, W)))
                {
                    OptimizationRunContext.Log($"UACASCADED c2_2 tap1 blocked r={r}");
                    return null;
                }

                var route1 = new TransportRoute(
                    $"pickup-{cons.InstanceId}-{c2Pos.BufferId}",
                    spec.Chain2ItemId, ch2, c2TapRate, f2Out, dstOpt,
                    BuildPickupPieceSegments(tap, tap1Orig, W, tapWPrimary, tap1Entry, W, sidePickup: true)
                        .Concat(BuildPickupPieceSegments(belt1, b1W1Orig, W, b1WPrimary, G(b1W1X, groundY, tap1OutExit.Z), D, sidePickup: false))
                        .Concat(BuildPickupPieceSegments(belt1, b1W0Orig, W, b1WPrimary, G(b1W0X, groundY, b1W1Exit.Z), W, sidePickup: false))
                        .ToArray(),
                    tap.RoutingCost + 2 * belt1.RoutingCost,
                    customChannelId: tap.CustomChannelId);
                if (!SidePickupPlanner.IsConnected(candidate, route1, catalog.TransportPieces, out var fail1))
                {
                    OptimizationRunContext.Log($"UACASCADED c2_2 tap1 fail r={r} code={fail1}");
                    return null;
                }
                CommitRoute(route1);

                if (r <= 5 && r < spec.C2_2.Length - 1)
                {
                    if (!TryFindOrigin(tap, W, B(tapX, groundY, slotZ + beltW, 2, 2, beltW), out var tap2Orig) ||
                        !TryFindOrigin(belt1, N, B(b1W0X, groundY, slotZ + beltW, beltW, 1, 1), out var b1N1Orig) ||
                        !TryFindOrigin(belt1, N, B(b1W0X, groundY, slotZ + beltW + 1, beltW, 1, 1), out var b1N2Orig))
                        return null;

                    int nOutX = (b1N1Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1NPrimary].ExitCell, N)).X;
                    if (nOutX != b1W0X)
                    {
                        OptimizationRunContext.Log($"UACASCADED c2_2 tap2 bad nOutX={nOutX} expected={b1W0X}");
                        return null;
                    }

                    if (!AreCellsFree(tap.ProjectSweptCells(tap2Orig, W)) ||
                        !AreCellsFree(belt1.ProjectSweptCells(b1N1Orig, N)) ||
                        !AreCellsFree(belt1.ProjectSweptCells(b1N2Orig, N)))
                    {
                        OptimizationRunContext.Log($"UACASCADED c2_2 tap2 blocked r={r}");
                        return null;
                    }

                    int outNIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                        .FirstOrDefault(i => (tap2Orig + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == slotZ + beltW, -1);
                    int outSIdx = Enumerable.Range(0, tap.Connections.Outputs.Count)
                        .FirstOrDefault(i => (tap2Orig + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, W)).Z == slotZ + beltW + 1, -1);
                    if (outNIdx < 0 || outSIdx < 0)
                    {
                        OptimizationRunContext.Log($"UACASCADED c2_2 tap2 missing outputs r={r}");
                        return null;
                    }

                    var inNMatch = tap.LocalInputPorts
                        .Select(p => (TransportPort?)p)
                        .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, W) == E &&
                                             (tap2Orig + TransportPieceDef.OrientOffset(p.Value.Cell, W)).Z == slotZ + beltW);
                    var inSMatch = tap.LocalInputPorts
                        .Select(p => (TransportPort?)p)
                        .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, W) == E &&
                                             (tap2Orig + TransportPieceDef.OrientOffset(p.Value.Cell, W)).Z == slotZ + beltW + 1);
                    var inNEntry = tap2Orig + TransportPieceDef.OrientOffset((inNMatch ?? tapIn).Cell, W);
                    var inSEntry = tap2Orig + TransportPieceDef.OrientOffset((inSMatch ?? tapIn).Cell, W);

                    double halfRate = c2TapRate * 0.5;
                    double cost2A = tap.RoutingCost + 2 * belt1.RoutingCost;
                    var route2a = new TransportRoute(
                        $"pickup-{cons.InstanceId}-{c2Pos.BufferId}-t2a",
                        spec.Chain2ItemId, ch2, halfRate, f2Out, dstOpt,
                        BuildPickupPieceSegments(tap, tap2Orig, W, outNIdx, inNEntry, W, sidePickup: true)
                            .Concat(BuildPickupPieceSegments(belt1, b1N1Orig, N, b1NPrimary, G(b1W1X, groundY, slotZ + beltW), D, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1W0Orig, W, b1WPrimary, G(b1W0X, groundY, slotZ + beltW - 1), N, sidePickup: false))
                            .ToArray(),
                        cost2A,
                        customChannelId: tap.CustomChannelId);
                    var route2b = new TransportRoute(
                        $"pickup-{cons.InstanceId}-{c2Pos.BufferId}-t2b",
                        spec.Chain2ItemId, ch2, halfRate, f2Out, dstOpt,
                        BuildPickupPieceSegments(tap, tap2Orig, W, outSIdx, inSEntry, W, sidePickup: true)
                            .Concat(BuildPickupPieceSegments(belt1, b1N2Orig, N, b1NPrimary, G(b1W1X, groundY, slotZ + beltW + 1), D, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1N1Orig, N, b1NPrimary, G(b1W0X, groundY, slotZ + beltW), N, sidePickup: false))
                            .Concat(BuildPickupPieceSegments(belt1, b1W0Orig, W, b1WPrimary, G(b1W0X, groundY, slotZ + beltW - 1), N, sidePickup: false))
                            .ToArray(),
                        cost2A + belt1.RoutingCost,
                        customChannelId: tap.CustomChannelId);
                    bool ok2a = SidePickupPlanner.IsConnected(candidate, route2a, catalog.TransportPieces, out var fail2a);
                    bool ok2b = SidePickupPlanner.IsConnected(candidate, route2b, catalog.TransportPieces, out var fail2b);
                    if (!ok2a || !ok2b)
                    {
                        OptimizationRunContext.Log($"UACASCADED c2_2 tap2 fail r={r} a={fail2a} b={fail2b}");
                        return null;
                    }
                    CommitRoute(route2a);
                    CommitRoute(route2b);
                }
            }
        }

        // 4e. Retirada lateral explícita para C1_2[^1] (slot1 em Z=58..59) lendo t1-s0 em Z=55..56:
        // a saída Z=55 não alcança o Up de C1_2[^1] (dy=3 > maxDropSightHeight=1), então 100% sai em Z=56
        // e desce em degraus dy=1 (b1W0 -> b1S1 -> b1E0 -> b1E1 -> Up em (53,4,59)).
        if (spec.C1_2.Length > 0)
        {
            var lastC12 = spec.C1_2[^1];
            int lastZ = lastC12.Origin.Z; // Z = 54
            var c1Rec = catalog.Recipes[lastC12.AssignedRecipeIds[0]];
            var c1Pos = c1Rec.InputPositions.FirstOrDefault(p =>
                string.Equals(p.ItemId, spec.Chain1ItemId, StringComparison.OrdinalIgnoreCase));
            if (c1Pos is null) return null;

            int tapLastX = spec.C1_2CorrX + beltW; // X = 50..51
            if (!TryFindOrigin(tap, E, B(tapLastX, f1Y, lastZ + 1, 2, 2, beltW), out var tapOrig) ||
                !TryFindOrigin(belt1, W, B(tapLastX + 2, f1Y, lastZ + 2, 1, 1, beltW), out var b1W0Orig) ||
                !TryFindOrigin(belt1, S, B(tapLastX + 1, f1Y - 1, lastZ + 3, beltW, 1, 1), out var b1S1Orig) ||
                !TryFindOrigin(belt1, E, B(tapLastX + 1, f1Y - 1, lastZ + 4, 1, 1, beltW), out var b1E0Orig) ||
                !TryFindOrigin(belt1, E, B(tapLastX + 2, f1Y - 1, lastZ + 4, 1, 1, beltW), out var b1E1Orig))
                return null;

            var b1W0Exit = b1W0Orig + TransportPieceDef.OrientOffset(belt1.Connections!.Outputs[b1WPrimary].ExitCell, W);
            var b1S1Exit = b1S1Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1SPrimary].ExitCell, S);
            var b1E0Exit = b1E0Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1EPrimary].ExitCell, E);
            var b1E1Exit = b1E1Orig + TransportPieceDef.OrientOffset(belt1.Connections.Outputs[b1EPrimary].ExitCell, E);
            if (b1W0Exit.Z != lastZ + 3 || b1S1Exit.X != tapLastX + 1)
            {
                OptimizationRunContext.Log($"UACASCADED c1_2 last bad exits w0={b1W0Exit} s1={b1S1Exit}");
                return null;
            }

            var dstLast = lastC12.GetExternalPorts()
                .FirstOrDefault(p => p.Definition.Direction != PortDirection.Output &&
                                     p.WorldFace == Direction3D.Up &&
                                     p.WorldCell == G(spec.C1_2X, deck1Y, b1E1Exit.Z) &&
                                     lastC12.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == c1Pos.BufferId);
            if (dstLast.Definition is null)
            {
                OptimizationRunContext.Log($"UACASCADED c1_2 last missing Up port at {(spec.C1_2X, deck1Y, b1E1Exit.Z)}");
                return null;
            }

            int tapOutSIdx = Enumerable.Range(0, tap.Connections!.Outputs.Count)
                .FirstOrDefault(i => (tapOrig + TransportPieceDef.OrientOffset(tap.Connections.Outputs[i].ExitCell, E)).Z == lastZ + 2, -1);
            var tapInSMatch = tap.LocalInputPorts
                .Select(p => (TransportPort?)p)
                .FirstOrDefault(p => TransportPieceDef.OrientFace(p!.Value.Face, E) == W &&
                                     (tapOrig + TransportPieceDef.OrientOffset(p.Value.Cell, E)).Z == lastZ + 2);
            if (tapOutSIdx < 0 || tapInSMatch is not { } tapInS)
            {
                OptimizationRunContext.Log("UACASCADED c1_2 last missing tap S port");
                return null;
            }
            var tapInSEntry = tapOrig + TransportPieceDef.OrientOffset(tapInS.Cell, E);

            if (!AreCellsFree(tap.ProjectSweptCells(tapOrig, E)) ||
                !AreCellsFree(belt1.ProjectSweptCells(b1W0Orig, W)) ||
                !AreCellsFree(belt1.ProjectSweptCells(b1S1Orig, S)) ||
                !AreCellsFree(belt1.ProjectSweptCells(b1E0Orig, E)) ||
                !AreCellsFree(belt1.ProjectSweptCells(b1E1Orig, E)))
            {
                OptimizationRunContext.Log("UACASCADED c1_2 last blocked");
                return null;
            }

            double c1TapRate = System.Math.Min(tap.MaxRatePerSecond, cons2Rate);
            var routeLast = new TransportRoute(
                $"pickup-{lastC12.InstanceId}-{c1Pos.BufferId}",
                spec.Chain1ItemId, ch1, c1TapRate, f1Out, dstLast,
                BuildPickupPieceSegments(tap, tapOrig, E, tapOutSIdx, tapInSEntry, E, sidePickup: true)
                    .Concat(BuildPickupPieceSegments(belt1, b1W0Orig, W, b1WPrimary, G(tapLastX + 2, f1Y, lastZ + 2), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1S1Orig, S, b1SPrimary, G(tapLastX + 1, f1Y - 1, b1W0Exit.Z), D, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1E0Orig, E, b1EPrimary, G(b1S1Exit.X, f1Y - 1, lastZ + 4), S, sidePickup: false))
                    .Concat(BuildPickupPieceSegments(belt1, b1E1Orig, E, b1EPrimary, G(tapLastX + 2, f1Y - 1, b1E0Exit.Z), E, sidePickup: false))
                    .ToArray(),
                tap.RoutingCost + 4 * belt1.RoutingCost,
                customChannelId: tap.CustomChannelId);
            if (!SidePickupPlanner.IsConnected(candidate, routeLast, catalog.TransportPieces, out var failLast))
            {
                OptimizationRunContext.Log($"UACASCADED c1_2 last fail code={failLast}");
                return null;
            }
            CommitRoute(routeLast);
        }

        // 5. Retiradas laterais automáticas (espera 0 buffers sem atendimento em todos os 6 grupos).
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
        OptimizationRunContext.Log($"UACASCADED sidePickups={connectedPickups} unserved={unserved.Count}" +
            (unserved.Count > 0 ? " [" + string.Join(", ", unserved.Take(8)) + "]" : ""));
        if (unserved.Count > 0) return null;

        foreach (var r in candidate.Routes.Values)
            foreach (var c in r.Cells)
                lockedCells.Add(c.Cell);

        // 6. Coletores das 9 baías puras de até 12 fileiras.
        int BayAisleX(int bayIndex) => ox + bayIndex * spec.BayW + spec.ExtW;

        bool BuildBayCollector(
            int bayIndex, int deckY, IReadOnlyList<MachineInstance> mines,
            string rawItemId, FlowChannel rawCh, WorldPort dst,
            bool isDeck1, List<TransportCell> targetHw, int targetHwY, string tag)
        {
            if (mines.Count == 0) return true;
            int ax = BayAisleX(bayIndex);
            double rate = ResolveMineRate(mines[0].AssignedRecipeIds[0]);

            var row0Mines = mines.Where(m => m.Origin.Z == oz).ToArray();
            var row1Mines = mines.Where(m => m.Origin.Z == oz + spec.ExtD).ToArray();
            var upperMines = mines.Where(m => m.Origin.Z >= oz + 2 * spec.ExtD).ToArray();

            var topExit = new List<TransportCell>();
            var topO = new HashSet<GridCoord3D>();
            double topC = 0;

            if (isDeck1)
            {
                // Deck 1: saída East (ax, deckY+1, 2..3) -> queda livre em (ax+1, deckY+1..deckY, 3) sobre targetHw@Y=3,Z=2..3.
                var tCur = CentralLChainCursor.FromAirLanding(G(ax, deckY + 1, oz + 3), N);
                if (!AddPiece(topExit, topO, ref topC, ref tCur, belt1, E, B(ax, deckY + 1, oz + 2, 1, 1, beltW), stackSize, false, $"{tag}-d1-exit") ||
                    !AddFreefall(topExit, topO, ref topC, ref tCur, G(ax + 1, deckY + 1, oz + 3), targetHwY + 1, rawCh, stackSize, false, $"{tag}-d1-drop") ||
                    !MergeInto(topExit, ref tCur, targetHw, $"{tag}-d1->hw"))
                    return false;
            }
            else
            {
                // Deck 2: belt3(N) em Z=1..3, Y=deckY+1 -> queda livre em (ax, deckY+1..targetHwY+1, 0) sobre Z=0..1.
                var tCur = CentralLChainCursor.FromAirLanding(G(ax, deckY + 1, oz + 3), N);
                if (!AddPiece(topExit, topO, ref topC, ref tCur, belt3, N, B(ax, deckY + 1, oz + 1, beltW, 1, 3), stackSize, false, $"{tag}-d2-exit") ||
                    !AddFreefall(topExit, topO, ref topC, ref tCur, G(ax, deckY + 1, oz), targetHwY + 1, rawCh, stackSize, false, $"{tag}-d2-drop") ||
                    !MergeInto(topExit, ref tCur, targetHw, $"{tag}-d2->hw"))
                    return false;
            }
            LockChain(topExit);

            if (row1Mines.Length > 0)
            {
                var r1 = new List<TransportCell>(); var r1o = new HashSet<GridCoord3D>(); double r1c = 0;
                int r1StartZ = row1Mines.Max(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                var r1Cur = CentralLChainCursor.FromAirLanding(G(ax, deckY, r1StartZ), E);
                if (!AddFlatRun(r1, r1o, ref r1c, ref r1Cur, r1StartZ, oz + 6, false, ax, deckY, N, 1, false, $"{tag}-r1-n", useOnlyBelt1: true) ||
                    !AddPiece(r1, r1o, ref r1c, ref r1Cur, stackPacer, N, B(ax, deckY, oz + 4, beltW, 2, 2), stackSize, false, $"{tag}-r1-stk") ||
                    !MergeInto(r1, ref r1Cur, topExit, $"{tag}-r1->top"))
                    return false;
                if (!BindMines(r1, row1Mines, rawItemId, rawCh, rate, dst))
                    return false;
                LockChain(r1);
            }

            if (upperMines.Length > 0)
            {
                var up = new List<TransportCell>(); var upo = new HashSet<GridCoord3D>(); double upc = 0;
                int upStartZ = upperMines.Max(m => GetPrimaryOut(m).ExternalNeighborCell.Z);
                int stkZ = oz + 2 * spec.ExtD; // Z = 10..11
                var uCur = CentralLChainCursor.FromAirLanding(G(ax, deckY, upStartZ), E);
                if (!AddFlatRun(up, upo, ref upc, ref uCur, upStartZ, stkZ + 2, false, ax, deckY, N, 1, false, $"{tag}-up-n") ||
                    !AddPiece(up, upo, ref upc, ref uCur, stackPacer, N, B(ax, deckY, stkZ, beltW, 2, 2), stackSize, false, $"{tag}-up-stk") ||
                    !AddPiece(up, upo, ref upc, ref uCur, rampUp, rampUpN, B(ax, deckY + 1, oz + 7, beltW, 3, rampUpLen), stackSize, false, $"{tag}-up-ramp"))
                    return false;
                int upExitY = uCur.Candidates[0].Port.ExternalNeighborCell.Y;
                if (!AddPiece(up, upo, ref upc, ref uCur, belt3, N, B(ax, upExitY, oz + 4, beltW, 1, 3), stackSize, false, $"{tag}-up-b3") ||
                    !AddFreefall(up, upo, ref upc, ref uCur, G(ax, upExitY, oz + 3), deckY + 2, rawCh, stackSize, false, $"{tag}-up-drop") ||
                    !MergeInto(up, ref uCur, topExit, $"{tag}-up->top"))
                    return false;
                if (!BindMines(up, upperMines, rawItemId, rawCh, rate, dst))
                    return false;
                LockChain(up);
            }

            if (row0Mines.Length > 0)
            {
                if (isDeck1)
                {
                    foreach (var m in row0Mines)
                    {
                        var sr = GetPrimaryOut(m);
                        var dropCell = sr.ExternalNeighborCell;
                        var r0 = new List<TransportCell>(); var r0o = new HashSet<GridCoord3D>(); double r0c = 0;
                        var r0Cur = CentralLChainCursor.FromPort(sr);
                        if (!AddFreefall(r0, r0o, ref r0c, ref r0Cur, dropCell, targetHwY + 1, rawCh, 1, false, $"{tag}-r0-{m.InstanceId}") ||
                            !MergeInto(r0, ref r0Cur, targetHw, $"{tag}-r0->hw"))
                            return false;
                        // Mantém UnitsPerVolume=1 nos segmentos da mina solta para validação fiel de taxa mista.
                        var fixedTail = r0.Select(c => c with { UnitsPerVolume = 1 }).ToList();
                        candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", rawItemId, rawCh, rate, sr, dst, fixedTail, 1.0));
                        LockChain(r0.Take(1).ToList());
                    }
                }
                else
                {
                    var r0 = new List<TransportCell>(); var r0o = new HashSet<GridCoord3D>(); double r0c = 0;
                    var r0Cur = CentralLChainCursor.FromAirLanding(G(ax, deckY, oz + 2), E);
                    if (!AddPiece(r0, r0o, ref r0c, ref r0Cur, belt1, N, B(ax, deckY, oz + 2, beltW, 1, 1), 1, false, $"{tag}-r0-n") ||
                        !AddFreefall(r0, r0o, ref r0c, ref r0Cur, G(ax, deckY, oz + 1), targetHwY + 1, rawCh, 1, false, $"{tag}-r0-drop") ||
                        !MergeInto(r0, ref r0Cur, targetHw, $"{tag}-r0->hw"))
                        return false;
                    if (!BindMines(r0, row0Mines, rawItemId, rawCh, rate, dst, overrideUnitsPerVol: 1))
                        return false;
                    LockChain(r0.TakeWhile(c => c.Cell.Y > targetHwY).ToList());
                }
            }

            return true;
        }

        // 6a. Chain0 (Baías 1, 2, 3 Deck 1 -> iceHw@Y=3,Z=2..3 -> rampUp(N) em X=57..58,Z=3..5,Y=2..4 -> Final0)
        if (spec.Chain0Bays.Count > 0)
        {
            int f0InMinZ = spec.Final0.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == E).Min(p => p.WorldCell.Z);
            if (FindMachineInputByFace(spec.Final0, E, f0InMinZ, f0InMinZ + beltW - 1, f0Y) is not { } dstF0)
                return null;

            int iceStartX = BayAisleX(spec.Chain0Bays[0].BayIndex);
            int iceRampX = spec.Final0.Bounds.MaxExclusive.X; // X = 57..58
            var iceHw = new List<TransportCell>(); var io = new HashSet<GridCoord3D>(); double ic = 0;
            var iCur = CentralLChainCursor.FromAirLanding(G(iceStartX, groundY + 3, oz + beltW + 1), D);
            if (!AddFlatRun(iceHw, io, ref ic, ref iCur, iceStartX, iceRampX - 3, true, oz + beltW, groundY + 3, E, stackSize, false, "icehw-e") ||
                !AddFlatRun(iceHw, io, ref ic, ref iCur, oz + beltW, oz + beltW + 2, false, iceRampX - 2, groundY + 3, S, stackSize, false, "icehw-s", useOnlyBelt1: true) ||
                !AddFreefall(iceHw, io, ref ic, ref iCur, G(iceRampX - 2, groundY + 3, oz + 5), groundY + 3, raw0Ch, stackSize, false, "icehw-drop") ||
                !AddFlatRun(iceHw, io, ref ic, ref iCur, iceRampX - 2, iceRampX - 1, true, oz + 4, groundY + 2, E, stackSize, false, "icehw-e1", useOnlyBelt1: true) ||
                !AddPiece(iceHw, io, ref ic, ref iCur, rampUp, rampUpN, B(iceRampX, groundY + 2, oz + 3, beltW, 3, rampUpLen), stackSize, false, "icehw-up"))
                return null;
            int iceUpExitY = iCur.Candidates[0].Port.ExternalNeighborCell.Y;
            if (!AddFreefall(iceHw, io, ref ic, ref iCur, G(iceRampX, iceUpExitY, f0InMinZ), iceUpExitY, raw0Ch, stackSize, false, "icehw-land-drop") ||
                !AddPiece(iceHw, io, ref ic, ref iCur, belt1, W, B(iceRampX, f0Y, f0InMinZ - 1, 1, 1, beltW), stackSize, false, "icehw-w"))
                return null;
            LockChain(iceHw);

            foreach (var (bayIdx, dY, mines) in spec.Chain0Bays)
            {
                if (!BuildBayCollector(bayIdx, dY, mines, spec.Raw0ItemId, raw0Ch, dstF0,
                        isDeck1: true, iceHw, groundY + 3, $"c0b{bayIdx}"))
                    return null;
            }
        }

        // 6b. Chain1 (Baías 2, 3 Deck 2 -> lavaHw@Y=3,Z=0..1 -> rampUp(S) -> Final1; Baía 4 Deck 2 -> Y=8 -> Final1)
        if (spec.Chain1Bays.Count > 0)
        {
            int f1InMinZ = spec.Final1.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == E).Min(p => p.WorldCell.Z);
            if (FindMachineInputByFace(spec.Final1, E, f1InMinZ, f1InMinZ + beltW - 1, f1Y) is not { } dstF1)
                return null;

            int f1EntryX = spec.Final1.Bounds.MaxExclusive.X; // X = 57
            var f1Stem = new List<TransportCell>(); var so = new HashSet<GridCoord3D>(); double sc = 0;
            var sCur = CentralLChainCursor.FromAirLanding(G(f1EntryX, f1Y, f1InMinZ + 1), W);
            if (!AddPiece(f1Stem, so, ref sc, ref sCur, belt1, W, B(f1EntryX, f1Y, f1InMinZ, 1, 1, beltW), stackSize, false, "c1-stem"))
                return null;
            LockChain(f1Stem);

            var deck2WestBays = spec.Chain1Bays.Where(b => b.BayIndex < spec.Bays - 1).ToArray();
            if (deck2WestBays.Length > 0)
            {
                int lavaStartX = BayAisleX(deck2WestBays[0].BayIndex);
                int lavaRampX = spec.Plot.MaxExclusive.X - beltW; // X = 58..59
                var lavaHw = new List<TransportCell>(); var lo = new HashSet<GridCoord3D>(); double lc = 0;
                var lCur = CentralLChainCursor.FromAirLanding(G(lavaStartX, groundY + 3, oz), D);
                if (!AddFlatRun(lavaHw, lo, ref lc, ref lCur, lavaStartX, lavaRampX - 1, true, oz, groundY + 3, E, stackSize, false, "lavahw-e") ||
                    !AddPiece(lavaHw, lo, ref lc, ref lCur, rampUp, rampUpS, B(lavaRampX, groundY + 3, oz, beltW, 3, rampUpLen), stackSize, false, "lavahw-up") ||
                    !AddPiece(lavaHw, lo, ref lc, ref lCur, belt1, N, B(lavaRampX, f1Y, f1InMinZ + 1, beltW, 1, 1), stackSize, false, "lavahw-n") ||
                    !AddPiece(lavaHw, lo, ref lc, ref lCur, belt1, W, B(lavaRampX, f1Y, f1InMinZ - 1, 1, 1, beltW), stackSize, false, "lavahw-w") ||
                    !MergeInto(lavaHw, ref lCur, f1Stem, "lavahw->stem"))
                    return null;
                LockChain(lavaHw);

                foreach (var (bayIdx, dY, mines) in deck2WestBays)
                {
                    if (!BuildBayCollector(bayIdx, dY, mines, spec.Raw1ItemId, raw1Ch, dstF1,
                            isDeck1: false, lavaHw, groundY + 3, $"c1b{bayIdx}"))
                        return null;
                }
            }

            var bay4Entry = spec.Chain1Bays.FirstOrDefault(b => b.BayIndex == spec.Bays - 1);
            if (bay4Entry.Mines is { Count: > 0 })
            {
                int b4Ax = BayAisleX(bay4Entry.BayIndex);
                int b4Y = deck2Y - 1; // Y = 8
                var b4Hw = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bc = 0;
                var bCur = CentralLChainCursor.FromAirLanding(G(b4Ax, b4Y, oz), D);
                if (!AddFlatRun(b4Hw, bo, ref bc, ref bCur, b4Ax, f1EntryX - 1, true, oz, b4Y, E, stackSize, false, "c1b4hw-e") ||
                    !AddFlatRun(b4Hw, bo, ref bc, ref bCur, oz, f1InMinZ, false, f1EntryX, b4Y, S, stackSize, false, "c1b4hw-s", useOnlyBelt1: true) ||
                    !AddFreefall(b4Hw, bo, ref bc, ref bCur, G(f1EntryX, b4Y, f1InMinZ + 1), f1Y + 1, raw1Ch, stackSize, false, "c1b4hw-drop") ||
                    !MergeInto(b4Hw, ref bCur, f1Stem, "c1b4hw->stem"))
                    return null;
                LockChain(b4Hw);

                if (!BuildBayCollector(bay4Entry.BayIndex, bay4Entry.DeckY, bay4Entry.Mines, spec.Raw1ItemId, raw1Ch, dstF1,
                        isDeck1: false, b4Hw, b4Y, $"c1b{bay4Entry.BayIndex}"))
                    return null;
            }
        }

        // 6c. Chain2 (Baía 0 Deck 1 + Baía 0 Deck 2 + Baía 1 Deck 2 -> c2RawHw@Y=2,Z=0..1 -> Pre2[0] ou Final2)
        if (spec.Chain2Bays.Count > 0)
        {
            var c2Entry = spec.Pre2Stages.Count > 0 ? spec.Pre2Stages[0] : spec.Final2;
            int c2InMinZ = c2Entry.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == E)
                .Min(p => p.WorldCell.Z);
            if (FindMachineInputByFace(c2Entry, E, c2InMinZ, c2InMinZ + beltW - 1, groundY) is not { } dstC2)
                return null;

            int bay0Ax = BayAisleX(0);
            int bay1Ax = BayAisleX(1);
            int c2DropX = c2Entry.Bounds.MaxExclusive.X; // X = 41
            var c2RawHw = new List<TransportCell>(); var ro = new HashSet<GridCoord3D>(); double rc = 0;
            // Começa 1 célula a Oeste do corredor da Baía 1 para não disputar (17, 3, 1) com a queda da fileira 0.
            var rCur = CentralLChainCursor.FromAirLanding(G(bay1Ax - 1, groundY + 2, oz), D);
            if (!AddFlatRun(c2RawHw, ro, ref rc, ref rCur, bay1Ax - 1, c2DropX - 1, true, oz, groundY + 2, E, stackSize, false, "c2rawhw-e") ||
                !AddFreefall(c2RawHw, ro, ref rc, ref rCur, G(c2DropX, groundY + 2, oz + 1), groundY + 1, raw2Ch, stackSize, false, "c2rawhw-drop") ||
                !AddPiece(c2RawHw, ro, ref rc, ref rCur, belt1, W, B(c2DropX, groundY, c2InMinZ, 1, 1, beltW), stackSize, false, "c2rawhw-entry"))
                return null;
            LockChain(c2RawHw);

            var bay0D2Hw = new List<TransportCell>(); var d2o = new HashSet<GridCoord3D>(); double d2c = 0;
            var d2Cur = CentralLChainCursor.FromAirLanding(G(bay0Ax, groundY + 3, oz), D);
            if (!AddFlatRun(bay0D2Hw, d2o, ref d2c, ref d2Cur, bay0Ax, bay1Ax - 2, true, oz, groundY + 3, E, stackSize, false, "c2b0d2-e") ||
                !AddFreefall(bay0D2Hw, d2o, ref d2c, ref d2Cur, G(bay1Ax - 1, groundY + 3, oz + 1), groundY + 3, raw2Ch, stackSize, false, "c2b0d2-drop") ||
                !MergeInto(bay0D2Hw, ref d2Cur, c2RawHw, "c2b0d2->rawhw"))
                return null;
            LockChain(bay0D2Hw);

            var bay0D1Hw = new List<TransportCell>(); var d1o = new HashSet<GridCoord3D>(); double d1c = 0;
            var d1Cur = CentralLChainCursor.FromAirLanding(G(bay0Ax, groundY + 3, oz + beltW + 1), D);
            if (!AddFlatRun(bay0D1Hw, d1o, ref d1c, ref d1Cur, bay0Ax, spec.Final2.Bounds.MaxExclusive.X - 1, true, oz + beltW, groundY + 3, E, stackSize, false, "c2b0d1-e") ||
                !AddFlatRun(bay0D1Hw, d1o, ref d1c, ref d1Cur, oz + beltW + 1, oz + beltW, false, spec.Final2.Bounds.MaxExclusive.X, groundY + 3, N, stackSize, false, "c2b0d1-n", useOnlyBelt1: true) ||
                !MergeInto(bay0D1Hw, ref d1Cur, bay0D2Hw, "c2b0d1->b0d2"))
                return null;
            LockChain(bay0D1Hw);

            foreach (var (bayIdx, dY, mines) in spec.Chain2Bays)
            {
                bool isD1 = dY == deck1Y;
                var hw = bayIdx == 0 ? (isD1 ? bay0D1Hw : bay0D2Hw) : c2RawHw;
                int hwY = bayIdx == 0 ? groundY + 3 : groundY + 2;
                if (!BuildBayCollector(bayIdx, dY, mines, spec.Raw2ItemId, raw2Ch, dstC2,
                        isDeck1: isD1, hw, hwY, $"c2b{bayIdx}y{dY}"))
                    return null;
            }
        }

        OptimizationRunContext.Log($"UCASCADED_ALIGNED_ROUTED machines={candidate.Placeables.Count} anchors={candidate.Space.FixedAnchors.Count} routes={candidate.Routes.Count}");
        return candidate;
    }
}
