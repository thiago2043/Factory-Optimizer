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
    /// Constrói deterministicamente todas as rotas do barramento compacto em L de 3 zonas (<c>unified_l</c> v2):
    /// 22 vendas diretas, 11 vendas em esteira compartilhada, 1 queda livre elevada, 3 acoplamentos diretos
    /// desempilhados entre processadores, 6 troncos empilhados (apenas 6 empilhadores pós-processador),
    /// 62 retiradas laterais e 14 cadeias coletoras puras desempilhadas atendendo 170 extratoras.
    /// </summary>
    private static FactoryLayout? TryRouteUnifiedLBus(
        FactoryCatalog catalog,
        ProductionPlan plan,
        PlacementResult placement,
        RoutingOptions options,
        SidePickupBusPlan busPlan,
        UnifiedLBusSpec spec)
    {
        var registered = options.TransportPieces ?? [];
        var current = placement.Layout;
        var candidate = new FactoryLayout(current.Space, current.Ruleset, current.Physics);
        foreach (var entity in current.Placeables.Values) candidate.AddPlaceable(entity);

        string outItemId = spec.RecA.Outputs.Keys.Single();
        var outItemDef = catalog.Items.GetValueOrDefault(outItemId);
        var outChannel = outItemDef?.Channel ?? FlowChannel.Solid;
        string targetChannelId = outItemDef?.ChannelId ?? "solid";

        FlowChannel ResolveChannel(string itemId) =>
            catalog.Items.TryGetValue(itemId, out var def) ? def.Channel : FlowChannel.Solid;

        var channelPieces = registered
            .Where(p => p.ChannelId == targetChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize == 1 && p.Connections is { Outputs.Count: > 0 })
            .ToArray();
        var flatByLen = channelPieces
            .Where(p => p.IsFlatHorizontal)
            .GroupBy(p => p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.RoutingCost).First());
        if (!flatByLen.TryGetValue(1, out var belt1)) return null;
        flatByLen.TryGetValue(3, out var belt3);

        var rampUp = channelPieces
            .Where(p => p.SegmentKind == TransportSegmentKind.RampOrLiftUp && p.Connections!.Outputs.Count > 0)
            .Where(p =>
            {
                int sx = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
                int sy = p.SweptLocalCells.Max(c => c.Y) - p.SweptLocalCells.Min(c => c.Y) + 1;
                int sz = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
                return sx == 3 && sy == 3 && sz == 2;
            })
            .OrderBy(p => p.RoutingCost)
            .FirstOrDefault();
        var stackPacer = registered
            .Where(p => p.ChannelId == targetChannelId && !p.IsTeleporter && !p.IsJunctionOnly &&
                        p.TakeUnitsPerVolume == 0 && p.StackSize > 1 && p.Connections is { Outputs.Count: > 0 })
            .Where(p =>
            {
                int sx = p.SweptLocalCells.Max(c => c.X) - p.SweptLocalCells.Min(c => c.X) + 1;
                int sy = p.SweptLocalCells.Max(c => c.Y) - p.SweptLocalCells.Min(c => c.Y) + 1;
                int sz = p.SweptLocalCells.Max(c => c.Z) - p.SweptLocalCells.Min(c => c.Z) + 1;
                return sx == 2 && sy == 2 && sz == 2;
            })
            .OrderBy(p => p.RoutingCost)
            .FirstOrDefault();
        if (rampUp is null || stackPacer is null) return null;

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

        // Adiciona uma peça física determinística respeitando prioridade de saída, ExitOffset e auto-sobreposição.
        bool AddPiece(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            TransportPieceDef piece, Direction3D heading, BoundingBox3D box,
            GridCoord3D entryCell, Direction3D entryDir, int unitsPerVol, bool allowShared,
            out WorldPort exitPort, string? logCtx = null)
        {
            exitPort = default;
            if (!TryFindOrigin(piece, heading, box, out var origin))
            {
                OptimizationRunContext.Log($"UNIFIED_L bad box {logCtx} piece={piece.Id} h={heading} box={box}");
                return false;
            }
            if (!piece.AcceptsInputAt(origin, heading, entryCell, entryDir.Opposite(), requireBelt: false))
            {
                OptimizationRunContext.Log($"UNIFIED_L bad entry {logCtx} piece={piece.Id} h={heading} orig={origin} entry={entryCell} dir={entryDir}");
                return false;
            }
            var swept = piece.ProjectSweptCells(origin, heading);
            foreach (var c in swept)
            {
                if (!candidate.Space.Contains(c) || candidate.IsCellOccupiedByPlaceable(c) ||
                    candidate.Space.IsCellOccupiedByAnchor(c) || (!allowShared && (lockedCells.Contains(c) || own.Contains(c))))
                {
                    OptimizationRunContext.Log($"UNIFIED_L blocked {logCtx} piece={piece.Id} h={heading} bad={c} box={box}");
                    return false;
                }
            }
            int outIdx = TransportTopology.OrderTransportOutputs(candidate, piece, heading).First();
            var outDef = piece.Connections!.Outputs[outIdx];
            var anchorWorldCell = origin + TransportPieceDef.OrientOffset(outDef.Cell, heading);
            var exitLocalCell = outDef.Cell + (outDef.ExitOffset ?? GridCoord3D.Zero);
            var exitWorldCell = origin + TransportPieceDef.OrientOffset(exitLocalCell, heading);
            var outWorldFace = TransportPieceDef.OrientFace(outDef.Face, heading);
            foreach (var c in swept.OrderBy(c => c == anchorWorldCell))
            {
                cells.Add(new TransportCell(c, entryDir, outWorldFace, piece.Channel, piece.SegmentKind,
                    piece.Id, piece.CustomChannelId, origin, piece.ObjectCount, heading, outIdx,
                    entryCell, entryDir, UnitsPerVolume: unitsPerVol));
                own.Add(c);
            }
            cost += piece.RoutingCost;
            exitPort = new WorldPort(new PortDef("out", exitLocalCell, outDef.Face, PortDirection.Output, piece.Channel,
                customChannelId: piece.CustomChannelId), exitWorldCell, outWorldFace);
            return true;
        }

        // Grade alinhada de peças planas: garante que rotas no mesmo corredor emitam exatamente os mesmos objetos.
        bool AddAlignedFlatRun(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            int fullStart, int fullEnd, int joinCoord, bool alongX, int fixedOther, int y,
            Direction3D heading, GridCoord3D entryCell, Direction3D entryDir, int unitsPerVol,
            bool allowShared, out WorldPort lastExit, string? logCtx = null)
        {
            lastExit = default;
            int stepDir = fullEnd >= fullStart ? 1 : -1;
            int cur = fullStart;
            int rem = System.Math.Abs(fullEnd - fullStart) + 1;
            var tiles = new List<(TransportPieceDef Piece, BoundingBox3D Box, int MinC, int MaxC)>();
            while (rem > 0)
            {
                bool use3 = belt3 is not null && rem >= 3;
                var piece = use3 ? belt3! : belt1;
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
                OptimizationRunContext.Log($"UNIFIED_L bad join {logCtx} join={joinCoord} span={fullStart}..{fullEnd}");
                return false;
            }
            for (int i = startIdx; i < tiles.Count; i++)
            {
                var tile = tiles[i];
                if (!AddPiece(cells, own, ref cost, tile.Piece, heading, tile.Box, entryCell, entryDir,
                        unitsPerVol, allowShared, out lastExit, logCtx))
                    return false;
                entryCell = lastExit.ExternalNeighborCell;
                entryDir = lastExit.WorldFace;
            }
            return true;
        }

        bool AddFlatRun(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            int startC, int endC, bool alongX, int fixedOther, int y,
            Direction3D heading, GridCoord3D entryCell, Direction3D entryDir, int unitsPerVol,
            bool allowShared, out WorldPort lastExit, string? logCtx = null) =>
            AddAlignedFlatRun(cells, own, ref cost, startC, endC, startC, alongX, fixedOther, y,
                heading, entryCell, entryDir, unitsPerVol, allowShared, out lastExit, logCtx);

        bool AddFreefall(
            List<TransportCell> cells, HashSet<GridCoord3D> own, ref double cost,
            GridCoord3D startAir, int endY, Direction3D incomingDir, FlowChannel channel,
            int unitsPerVol, bool allowShared, string? logCtx = null)
        {
            for (int y = startAir.Y; y >= endY; y--)
            {
                var air = new GridCoord3D(startAir.X, y, startAir.Z);
                if (!candidate.Space.Contains(air) || candidate.IsCellOccupiedByPlaceable(air) ||
                    candidate.Space.IsCellOccupiedByAnchor(air) || (!allowShared && (lockedCells.Contains(air) || own.Contains(air))))
                {
                    OptimizationRunContext.Log($"UNIFIED_L blocked drop {logCtx} air={air}");
                    return false;
                }
                cells.Add(new TransportCell(air, y == startAir.Y ? incomingDir : Direction3D.Down, Direction3D.Down,
                    channel, TransportSegmentKind.FreefallDrop, PieceId: null, UnitsPerVolume: unitsPerVol));
                own.Add(air);
            }
            cost += (startAir.Y - endY + 1) * 0.5;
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

        WorldPort? FindBufPort(MachineInstance m, string itemId, WorldPort lastExit)
        {
            var rec = catalog.Recipes[m.AssignedRecipeIds[0]];
            var pos = rec.InputPositions.FirstOrDefault(p => string.Equals(p.ItemId, itemId, StringComparison.OrdinalIgnoreCase));
            if (pos is null) return null;
            var nb = lastExit.ExternalNeighborCell;
            var face = lastExit.WorldFace.Opposite();
            var ports = m.GetExternalPorts()
                .Where(p => p.Definition.Direction != PortDirection.Output &&
                            m.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == pos.BufferId)
                .ToArray();
            var direct = ports.FirstOrDefault(p => p.WorldCell == nb && p.WorldFace == face);
            if (direct.Definition is not null) return direct;
            var vertical = ports
                .Where(p => p.WorldFace == Direction3D.Up && p.WorldCell.X == nb.X && p.WorldCell.Z == nb.Z && p.WorldCell.Y < nb.Y)
                .OrderByDescending(p => p.WorldCell.Y)
                .FirstOrDefault();
            return vertical.Definition is not null ? vertical : null;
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

        double consRate = spec.RecA.CyclesPerSecond(spec.C0N[0].Definition, 1) * spec.RecA.Outputs.Values.Max();
        var allSellAnchors = candidate.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).ToArray();

        bool AddDirectSale(MachineInstance m)
        {
            var src = GetPrimaryOut(m);
            var dst = allSellAnchors
                .SelectMany(a => a.GetExternalPorts())
                .FirstOrDefault(p => p.Definition.Direction != PortDirection.Output && src.IsDirectlyConnectedTo(p));
            if (dst.Definition is null)
            {
                OptimizationRunContext.Log($"UNIFIED_L missing direct sell for {m.InstanceId} src={src.WorldCell}({src.WorldFace})");
                return false;
            }
            candidate.SetRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate,
                src, dst, Array.Empty<TransportCell>(), 0, isDirectCoupling: true));
            return true;
        }

        bool AddSharedSaleZ(MachineInstance m, FixedAnchor sellAnchor, int fullStartDz, int fullEndDz, int fixedDx, Direction3D heading)
        {
            var src = GetPrimaryOut(m);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddAlignedFlatRun(cells, own, ref cost, oz + fullStartDz, oz + fullEndDz, src.ExternalNeighborCell.Z,
                    alongX: false, fixedOther: ox + fixedDx, y: src.WorldCell.Y, heading,
                    src.ExternalNeighborCell, src.WorldFace, unitsPerVol: 1, allowShared: true, out var lastExit,
                    logCtx: $"sale-{m.InstanceId}"))
                return false;
            var dst = sellAnchor.GetExternalPorts()
                .FirstOrDefault(p => p.Definition.Direction != PortDirection.Output &&
                                     p.WorldCell == lastExit.ExternalNeighborCell &&
                                     p.WorldFace == lastExit.WorldFace.Opposite());
            if (dst.Definition is null)
            {
                OptimizationRunContext.Log($"UNIFIED_L bad sell end {m.InstanceId} exit={lastExit.ExternalNeighborCell}");
                return false;
            }
            CommitRoute(new TransportRoute($"sell-{m.InstanceId}", outItemId, outChannel, consRate, src, dst, cells, cost));
            return true;
        }

        // 1. 34 vendas (22 diretas, 11 compartilhadas em Z, 1 queda livre elevada).
        foreach (var m in new[] { spec.C0N[2], spec.C0S[2], spec.C1N[4], spec.C1S[2], spec.E0, spec.E2A })
            if (!AddDirectSale(m)) return null;
        for (int i = 0; i < 4; i++)
            if (!AddDirectSale(spec.C1N[i]) || !AddDirectSale(spec.C2[i]) ||
                !AddDirectSale(spec.C3[i]) || !AddDirectSale(spec.C4[i]))
                return null;

        foreach (int i in new[] { 0, 1 })
        {
            if (!AddSharedSaleZ(spec.C0N[i], spec.Sell0N, 3, 12, 1, S) ||
                !AddSharedSaleZ(spec.C0S[i], spec.Sell0S, 33, 42, 1, S) ||
                !AddSharedSaleZ(spec.C1S[i], spec.Sell1S, 39, 48, 23, S))
                return null;
        }
        foreach (int i in new[] { 3, 4 })
        {
            if (!AddSharedSaleZ(spec.C0N[i], spec.Sell0N, 27, 16, 1, N) ||
                !AddSharedSaleZ(spec.C0S[i], spec.Sell0S, 57, 46, 1, N))
                return null;
        }
        if (!AddSharedSaleZ(spec.C1S[3], spec.Sell1S, 57, 52, 23, N)) return null;

        {
            var src = GetPrimaryOut(spec.E2B);
            var cells = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddFreefall(cells, own, ref cost, src.ExternalNeighborCell, oy + 2, src.WorldFace, outChannel, 1, false, "sale-e2B"))
                return null;
            var dropCell = new GridCoord3D(src.ExternalNeighborCell.X, oy + 1, src.ExternalNeighborCell.Z);
            var dst = spec.SellE2.GetExternalPorts().FirstOrDefault(p => p.WorldCell == dropCell && p.WorldFace == U);
            if (dst.Definition is null) return null;
            CommitRoute(new TransportRoute($"sell-{spec.E2B.InstanceId}", outItemId, outChannel, consRate, src, dst, cells, cost));
        }

        // Taxas dinâmicas por zona derivadas do catálogo (Zona 0: 29+29, Zona 1: 29+29, Zona 2: 27+27).
        var sampleExt0 = spec.MineGroups[UnifiedLMineGroup.B0D1][0];
        var ext0Rec = catalog.Recipes[sampleExt0.AssignedRecipeIds[0]];
        double mineRate = ext0Rec.CyclesPerSecond(sampleExt0.Definition, 1) * ext0Rec.Outputs.Values.Max();
        double zone0Rate = 29 * mineRate;
        double zone1Rate = 29 * mineRate;
        double zone2Rate = 27 * mineRate;

        // 2. 3 acoplamentos diretos desempilhados Pre1 -> Final1 (os 6 empilhadores ficam após os processadores).
        string pre1OutItem = catalog.Recipes[spec.Pre1_0.AssignedRecipeIds[0]].Outputs.Keys.Single();
        var pre1Ch = ResolveChannel(pre1OutItem);
        bool AddDirectProc(MachineInstance pre, MachineInstance fin, string netId, double itemRate)
        {
            var src = GetPrimaryOut(pre);
            var dst = fin.GetExternalPorts()
                .FirstOrDefault(p => p.Definition.Direction != PortDirection.Output && src.IsDirectlyConnectedTo(p));
            if (dst.Definition is null)
            {
                OptimizationRunContext.Log($"UNIFIED_L missing direct proc {pre.InstanceId}->{fin.InstanceId}");
                return false;
            }
            candidate.SetRoute(new TransportRoute(netId, pre1OutItem, pre1Ch, itemRate,
                src, dst, Array.Empty<TransportCell>(), 0, isDirectCoupling: true));
            return true;
        }
        if (!AddDirectProc(spec.Pre1_0, spec.Final1_0, "z0-direct-pre1", zone0Rate) ||
            !AddDirectProc(spec.Pre1_1, spec.Final1_1, "z1-direct-pre1", zone1Rate) ||
            !AddDirectProc(spec.Pre1_2, spec.Final1_2, "z2-direct-pre1", zone2Rate))
            return null;

        // 3. 6 troncos empilhados (apenas 6 empilhadores no layout inteiro).
        var ch0 = ResolveChannel(spec.Item0);
        var ch1 = ResolveChannel(spec.Item1);
        var pkg0 = new PackageContents(spec.Item0, stackSize);
        var pkg1 = new PackageContents(spec.Item1, stackSize);

        // 3a. trunk-z1-item0: f01 -> C4[3]
        {
            var src = GetPrimaryOut(spec.Final0_1);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddPiece(cs, own, ref cost, stackPacer, E, B(36, oy, 26, 2, 2, 2), src.ExternalNeighborCell, src.WorldFace, stackSize, false, out var x1, "z1i0-sc") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(38, oy + 1, 26, 1, 1, 2), x1.ExternalNeighborCell, x1.WorldFace, stackSize, false, out var x2, "z1i0-b1") ||
                !AddFreefall(cs, own, ref cost, x2.ExternalNeighborCell, oy + 1, x2.WorldFace, ch0, stackSize, false, "z1i0-d") ||
                !AddFlatRun(cs, own, ref cost, oz + 27, oz + 24, false, ox + 38, oy, N, G(39, oy, 27), D, stackSize, false, out var x3, "z1i0-n0") ||
                !AddFlatRun(cs, own, ref cost, ox + 39, ox + 37, true, oz + 22, oy, W, x3.ExternalNeighborCell, x3.WorldFace, stackSize, false, out var x4, "z1i0-w0") ||
                !AddFlatRun(cs, own, ref cost, oz + 23, oz + 2, false, ox + 35, oy, N, x4.ExternalNeighborCell, x4.WorldFace, stackSize, false, out var x5, "z1i0-bB") ||
                !AddFlatRun(cs, own, ref cost, ox + 35, ox + 57, true, oz + 0, oy, E, x5.ExternalNeighborCell, x5.WorldFace, stackSize, false, out var x6, "z1i0-ut") ||
                !AddFlatRun(cs, own, ref cost, oz + 0, oz + 19, false, ox + 58, oy, S, x6.ExternalNeighborCell, x6.WorldFace, stackSize, false, out var x7, "z1i0-bC") ||
                !AddFlatRun(cs, own, ref cost, ox + 59, ox + 55, true, oz + 20, oy, W, x7.ExternalNeighborCell, x7.WorldFace, stackSize, false, out var x8, "z1i0-tl"))
                return null;
            if (FindBufPort(spec.C4[3], spec.Item0, x8) is not { } dst) return null;
            CommitRoute(new TransportRoute("trunk-z1-item0", spec.Item0, ch0, zone1Rate / stackSize, src, dst, cs, cost, package: pkg0));
        }

        // 3b. trunk-z1-item1: p11 -> C3[3]
        {
            var src = GetPrimaryOut(spec.Final1_1);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddPiece(cs, own, ref cost, stackPacer, E, B(53, oy, 27, 2, 2, 2), src.ExternalNeighborCell, src.WorldFace, stackSize, false, out var x1, "z1i1-sc") ||
                !AddFlatRun(cs, own, ref cost, ox + 55, ox + 57, true, oz + 27, oy + 1, E, x1.ExternalNeighborCell, x1.WorldFace, stackSize, false, out var x2, "z1i1-e0") ||
                !AddFlatRun(cs, own, ref cost, oz + 28, oz + 2, false, ox + 58, oy + 1, N, x2.ExternalNeighborCell, x2.WorldFace, stackSize, false, out var x3, "z1i1-bC") ||
                !AddFlatRun(cs, own, ref cost, ox + 59, ox + 37, true, oz + 0, oy + 1, W, x3.ExternalNeighborCell, x3.WorldFace, stackSize, false, out var x4, "z1i1-ut") ||
                !AddFlatRun(cs, own, ref cost, oz + 0, oz + 21, false, ox + 35, oy + 1, S, x4.ExternalNeighborCell, x4.WorldFace, stackSize, false, out var x5, "z1i1-bB") ||
                !AddFlatRun(cs, own, ref cost, ox + 35, ox + 37, true, oz + 22, oy + 1, E, x5.ExternalNeighborCell, x5.WorldFace, stackSize, false, out var x6, "z1i1-t1") ||
                !AddPiece(cs, own, ref cost, belt1, S, B(38, oy + 1, 23, 2, 1, 1), x6.ExternalNeighborCell, x6.WorldFace, stackSize, false, out var x6b, "z1i1-t1b") ||
                !AddFlatRun(cs, own, ref cost, ox + 38, ox + 39, true, oz + 24, oy + 1, E, x6b.ExternalNeighborCell, x6b.WorldFace, stackSize, false, out var x6c, "z1i1-t1c"))
                return null;
            if (FindBufPort(spec.C3[3], spec.Item1, x6c) is not { } dst) return null;
            CommitRoute(new TransportRoute("trunk-z1-item1", spec.Item1, ch1, zone1Rate / stackSize, src, dst, cs, cost, package: pkg1));
        }

        // 3c. trunk-z0-item0: f00 -> C0N[0]
        {
            var src = GetPrimaryOut(spec.Final0_0);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddPiece(cs, own, ref cost, stackPacer, E, B(19, oy + 2, 32, 2, 2, 2), src.ExternalNeighborCell, src.WorldFace, stackSize, false, out var x1, "z0i0-sc") ||
                !AddFlatRun(cs, own, ref cost, ox + 21, ox + 22, true, oz + 32, oy + 3, E, x1.ExternalNeighborCell, x1.WorldFace, stackSize, false, out var x2, "z0i0-b1") ||
                !AddFreefall(cs, own, ref cost, x2.ExternalNeighborCell, oy + 2, x2.WorldFace, ch0, stackSize, false, "z0i0-d0") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(23, oy + 1, 32, 1, 1, 2), G(23, oy + 1, 33), D, stackSize, false, out var x2b, "z0i0-e0") ||
                !AddFlatRun(cs, own, ref cost, oz + 33, oz + 30, false, ox + 24, oy + 1, N, x2b.ExternalNeighborCell, x2b.WorldFace, stackSize, false, out var x3, "z0i0-n0") ||
                !AddPiece(cs, own, ref cost, rampUp, N, B(24, oy + 1, 27, 2, 3, 3), x3.ExternalNeighborCell, x3.WorldFace, stackSize, false, out var x5, "z0i0-ru") ||
                !AddFlatRun(cs, own, ref cost, ox + 24, ox + 25, true, oz + 25, d1, E, x5.ExternalNeighborCell, x5.WorldFace, stackSize, false, out var x6, "z0i0-el") ||
                !AddFlatRun(cs, own, ref cost, oz + 25, oz + 28, false, ox + 26, d1, S, x6.ExternalNeighborCell, x6.WorldFace, stackSize, false, out var x7, "z0i0-s1") ||
                !AddFreefall(cs, own, ref cost, x7.ExternalNeighborCell, oy + 4, x7.WorldFace, ch0, stackSize, false, "z0i0-d1") ||
                !AddFlatRun(cs, own, ref cost, oz + 29, oz + 29, false, ox + 26, oy + 3, S, G(26, oy + 3, 29), D, stackSize, false, out var x8, "z0i0-s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 27, ox + 23, true, oz + 30, oy + 3, W, x8.ExternalNeighborCell, x8.WorldFace, stackSize, false, out var x9, "z0i0-w0") ||
                !AddFreefall(cs, own, ref cost, x9.ExternalNeighborCell, oy + 1, x9.WorldFace, ch0, stackSize, false, "z0i0-d2") ||
                !AddFlatRun(cs, own, ref cost, ox + 22, ox + 17, true, oz + 30, oy, W, G(22, oy, 31), D, stackSize, false, out var x10, "z0i0-w1") ||
                !AddFlatRun(cs, own, ref cost, oz + 31, oz + 28, false, ox + 15, oy, N, x10.ExternalNeighborCell, x10.WorldFace, stackSize, false, out var x11, "z0i0-n1") ||
                !AddFlatRun(cs, own, ref cost, ox + 15, ox + 14, true, oz + 26, oy, W, x11.ExternalNeighborCell, x11.WorldFace, stackSize, false, out var x12, "z0i0-w2") ||
                !AddFlatRun(cs, own, ref cost, oz + 27, oz + 2, false, ox + 12, oy, N, x12.ExternalNeighborCell, x12.WorldFace, stackSize, false, out var x13, "z0i0-bA") ||
                !AddFlatRun(cs, own, ref cost, ox + 13, ox + 9, true, oz + 0, oy, W, x13.ExternalNeighborCell, x13.WorldFace, stackSize, false, out var x14, "z0i0-tl"))
                return null;
            if (FindBufPort(spec.C0N[0], spec.Item0, x14) is not { } dst) return null;
            CommitRoute(new TransportRoute("trunk-z0-item0", spec.Item0, ch0, zone0Rate / stackSize, src, dst, cs, cost, package: pkg0));
        }

        // 3d. trunk-z0-item1: p10 -> C1N[0]
        {
            var src = GetPrimaryOut(spec.Final1_0);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddPiece(cs, own, ref cost, stackPacer, N, B(27, oy, 28, 2, 2, 2), src.ExternalNeighborCell, src.WorldFace, stackSize, false, out var x1, "z0i1-sc") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(28, oy + 1, 26, 1, 1, 2), x1.ExternalNeighborCell, x1.WorldFace, stackSize, false, out var x2, "z0i1-b1") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(26, oy + 1, 27, 2, 1, 1), x2.ExternalNeighborCell, x2.WorldFace, stackSize, false, out var x2b, "z0i1-b2") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(25, oy + 1, 26, 2, 1, 1), x2b.ExternalNeighborCell, x2b.WorldFace, stackSize, false, out var x2c, "z0i1-b3") ||
                !AddPiece(cs, own, ref cost, rampUp, E, B(25, oy + 1, 24, 3, 3, 2), x2c.ExternalNeighborCell, x2c.WorldFace, stackSize, false, out var x3, "z0i1-ru") ||
                !AddFlatRun(cs, own, ref cost, ox + 28, ox + 29, true, oz + 25, d1, E, x3.ExternalNeighborCell, x3.WorldFace, stackSize, false, out var x4, "z0i1-el") ||
                !AddFreefall(cs, own, ref cost, x4.ExternalNeighborCell, oy + 4, x4.WorldFace, ch1, stackSize, false, "z0i1-d1") ||
                !AddFlatRun(cs, own, ref cost, ox + 30, ox + 30, true, oz + 25, oy + 3, W, G(30, oy + 3, 26), D, stackSize, false, out var x5, "z0i1-w0") ||
                !AddFlatRun(cs, own, ref cost, oz + 26, oz + 32, false, ox + 28, oy + 3, S, x5.ExternalNeighborCell, x5.WorldFace, stackSize, false, out var x6, "z0i1-s1") ||
                !AddFlatRun(cs, own, ref cost, ox + 29, ox + 24, true, oz + 33, oy + 3, W, x6.ExternalNeighborCell, x6.WorldFace, stackSize, false, out var x7, "z0i1-w1") ||
                !AddFreefall(cs, own, ref cost, x7.ExternalNeighborCell, oy + 3, x7.WorldFace, ch1, stackSize, false, "z0i1-d2a") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(22, oy + 2, 34, 2, 1, 1), G(23, oy + 2, 34), D, stackSize, false, out var x7c, "z0i1-n0a") ||
                !AddFreefall(cs, own, ref cost, x7c.ExternalNeighborCell, oy + 2, x7c.WorldFace, ch1, stackSize, false, "z0i1-d2b") ||
                !AddFlatRun(cs, own, ref cost, ox + 22, ox + 16, true, oz + 32, oy + 1, W, G(22, oy + 1, 33), D, stackSize, false, out var x9, "z0i1-w2") ||
                !AddFlatRun(cs, own, ref cost, oz + 33, oz + 32, false, ox + 14, oy + 1, N, x9.ExternalNeighborCell, x9.WorldFace, stackSize, false, out var x10, "z0i1-n1") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(14, oy + 1, 30, 1, 1, 2), x10.ExternalNeighborCell, x10.WorldFace, stackSize, false, out var x11, "z0i1-w3") ||
                !AddFlatRun(cs, own, ref cost, oz + 31, oz + 2, false, ox + 12, oy + 1, N, x11.ExternalNeighborCell, x11.WorldFace, stackSize, false, out var x12, "z0i1-bA") ||
                !AddFlatRun(cs, own, ref cost, ox + 12, ox + 16, true, oz + 0, oy + 1, E, x12.ExternalNeighborCell, x12.WorldFace, stackSize, false, out var x13, "z0i1-t1"))
                return null;
            if (FindBufPort(spec.C1N[0], spec.Item1, x13) is not { } dst) return null;
            CommitRoute(new TransportRoute("trunk-z0-item1", spec.Item1, ch1, zone0Rate / stackSize, src, dst, cs, cost, package: pkg1));
        }

        // 3e. trunk-z2-item0: f02 -> C1S[3]
        {
            var src = GetPrimaryOut(spec.Final0_2);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddPiece(cs, own, ref cost, stackPacer, S, B(26, oy + 2, 44, 2, 2, 2), src.ExternalNeighborCell, src.WorldFace, stackSize, false, out var x1, "z2i0-sc") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(26, oy + 3, 46, 1, 1, 2), x1.ExternalNeighborCell, x1.WorldFace, stackSize, false, out var x2, "z2i0-e0a") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(27, oy + 3, 47, 1, 1, 2), x2.ExternalNeighborCell, x2.WorldFace, stackSize, false, out var x3, "z2i0-e0b") ||
                !AddFlatRun(cs, own, ref cost, oz + 48, oz + 52, false, ox + 28, oy + 3, S, x3.ExternalNeighborCell, x3.WorldFace, stackSize, false, out var x4, "z2i0-s0") ||
                !AddFlatRun(cs, own, ref cost, ox + 29, ox + 25, true, oz + 53, oy + 3, W, x4.ExternalNeighborCell, x4.WorldFace, stackSize, false, out var x5, "z2i0-w0") ||
                !AddFreefall(cs, own, ref cost, x5.ExternalNeighborCell, oy + 2, x5.WorldFace, ch0, stackSize, false, "z2i0-d0") ||
                !AddFlatRun(cs, own, ref cost, oz + 54, oz + 53, false, ox + 24, oy + 1, N, G(24, oy + 1, 54), D, stackSize, false, out var x6, "z2i0-n0") ||
                !AddPiece(cs, own, ref cost, rampUp, N, B(24, oy + 1, 50, 2, 3, 3), x6.ExternalNeighborCell, x6.WorldFace, stackSize, false, out var x7, "z2i0-ru") ||
                !AddFlatRun(cs, own, ref cost, ox + 24, ox + 25, true, oz + 48, d1, E, x7.ExternalNeighborCell, x7.WorldFace, stackSize, false, out var x8, "z2i0-el") ||
                !AddFreefall(cs, own, ref cost, x8.ExternalNeighborCell, oy + 2, x8.WorldFace, ch0, stackSize, false, "z2i0-d1") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(25, oy + 1, 49, 2, 1, 1), G(26, oy + 1, 49), D, stackSize, false, out var x9, "z2i0-n0b") ||
                !AddFreefall(cs, own, ref cost, x9.ExternalNeighborCell, oy + 1, x9.WorldFace, ch0, stackSize, false, "z2i0-d1b") ||
                !AddFlatRun(cs, own, ref cost, oz + 48, oz + 39, false, ox + 25, oy, N, G(25, oy, 48), D, stackSize, false, out var x10, "z2i0-n1") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(25, oy, 37, 1, 1, 2), x10.ExternalNeighborCell, x10.WorldFace, stackSize, false, out var x10b, "z2i0-w1b") ||
                !AddFlatRun(cs, own, ref cost, oz + 38, oz + 36, false, ox + 23, oy, N, x10b.ExternalNeighborCell, x10b.WorldFace, stackSize, false, out var x10c, "z2i0-n1b") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(23, oy, 34, 1, 1, 2), x10c.ExternalNeighborCell, x10c.WorldFace, stackSize, false, out var x10d, "z2i0-w1c") ||
                !AddFlatRun(cs, own, ref cost, oz + 35, oz + 34, false, ox + 21, oy, N, x10d.ExternalNeighborCell, x10d.WorldFace, stackSize, false, out var x10e, "z2i0-n1c") ||
                !AddFlatRun(cs, own, ref cost, ox + 21, ox + 16, true, oz + 32, oy, W, x10e.ExternalNeighborCell, x10e.WorldFace, stackSize, false, out var x11a, "z2i0-w2a") ||
                !AddFlatRun(cs, own, ref cost, oz + 33, oz + 32, false, ox + 14, oy, N, x11a.ExternalNeighborCell, x11a.WorldFace, stackSize, false, out var x11b, "z2i0-n2") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(14, oy, 30, 1, 1, 2), x11b.ExternalNeighborCell, x11b.WorldFace, stackSize, false, out var x11c, "z2i0-w2b") ||
                !AddFlatRun(cs, own, ref cost, oz + 30, oz + 57, false, ox + 12, oy, S, x11c.ExternalNeighborCell, x11c.WorldFace, stackSize, false, out var x13, "z2i0-bA") ||
                !AddFlatRun(cs, own, ref cost, ox + 12, ox + 16, true, oz + 58, oy, E, x13.ExternalNeighborCell, x13.WorldFace, stackSize, false, out var x14, "z2i0-tl"))
                return null;
            if (FindBufPort(spec.C1S[3], spec.Item0, x14) is not { } dst) return null;
            CommitRoute(new TransportRoute("trunk-z2-item0", spec.Item0, ch0, zone2Rate / stackSize, src, dst, cs, cost, package: pkg0));
        }

        // 3f. trunk-z2-item1: p12 -> C0S[4]
        {
            var src = GetPrimaryOut(spec.Final1_2);
            var cs = new List<TransportCell>();
            var own = new HashSet<GridCoord3D>();
            double cost = 0;
            if (!AddPiece(cs, own, ref cost, stackPacer, N, B(27, oy, 48, 2, 2, 2), src.ExternalNeighborCell, src.WorldFace, stackSize, false, out var x1, "z2i1-sc") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(27, oy + 1, 47, 2, 1, 1), x1.ExternalNeighborCell, x1.WorldFace, stackSize, false, out var x2, "z2i1-b1") ||
                !AddFlatRun(cs, own, ref cost, oz + 46, oz + 45, false, ox + 26, oy + 1, N, x2.ExternalNeighborCell, x2.WorldFace, stackSize, false, out var x3, "z2i1-n0") ||
                !AddFlatRun(cs, own, ref cost, ox + 26, ox + 27, true, oz + 43, oy + 1, E, x3.ExternalNeighborCell, x3.WorldFace, stackSize, false, out var x4, "z2i1-e0") ||
                !AddPiece(cs, own, ref cost, rampUp, S, B(28, oy + 1, 44, 2, 3, 3), x4.ExternalNeighborCell, x4.WorldFace, stackSize, false, out var x5, "z2i1-ru") ||
                !AddFlatRun(cs, own, ref cost, ox + 29, ox + 27, true, oz + 47, d1, W, x5.ExternalNeighborCell, x5.WorldFace, stackSize, false, out var x6, "z2i1-el") ||
                !AddFreefall(cs, own, ref cost, x6.ExternalNeighborCell, oy + 3, x6.WorldFace, ch1, stackSize, false, "z2i1-d0") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(25, oy + 2, 48, 2, 1, 1), G(26, oy + 2, 48), D, stackSize, false, out var x7, "z2i1-w0") ||
                !AddFreefall(cs, own, ref cost, x7.ExternalNeighborCell, oy + 2, x7.WorldFace, ch1, stackSize, false, "z2i1-d1") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(25, oy + 1, 46, 1, 1, 2), G(25, oy + 1, 47), D, stackSize, false, out var x8, "z2i1-n0b") ||
                !AddFlatRun(cs, own, ref cost, oz + 47, oz + 36, false, ox + 23, oy + 1, N, x8.ExternalNeighborCell, x8.WorldFace, stackSize, false, out var x9, "z2i1-n1") ||
                !AddFlatRun(cs, own, ref cost, ox + 23, ox + 14, true, oz + 34, oy + 1, W, x9.ExternalNeighborCell, x9.WorldFace, stackSize, false, out var x10, "z2i1-w2") ||
                !AddFlatRun(cs, own, ref cost, oz + 34, oz + 57, false, ox + 12, oy + 1, S, x10.ExternalNeighborCell, x10.WorldFace, stackSize, false, out var x11, "z2i1-bA") ||
                !AddFlatRun(cs, own, ref cost, ox + 13, ox + 9, true, oz + 58, oy + 1, W, x11.ExternalNeighborCell, x11.WorldFace, stackSize, false, out var x12, "z2i1-t1"))
                return null;
            if (FindBufPort(spec.C0S[4], spec.Item1, x12) is not { } dst) return null;
            CommitRoute(new TransportRoute("trunk-z2-item1", spec.Item1, ch1, zone2Rate / stackSize, src, dst, cs, cost, package: pkg1));
        }

        // 4. Retiradas laterais automáticas (espera exatamente 62 buffers: 34 × 2 − 6 caudas).
        int connectedPickups = SidePickupPlanner.Connect(candidate, catalog, registered);
        var allConsumers = spec.C0N.Concat(spec.C1N).Append(spec.E0)
            .Concat(spec.C2).Concat(spec.C3).Concat(spec.C4)
            .Concat(spec.C0S).Concat(spec.C1S).Append(spec.E2A).Append(spec.E2B)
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
        OptimizationRunContext.Log($"UNIFIED_L sidePickups={connectedPickups} unserved={unserved.Count}" +
            (unserved.Count > 0 ? " [" + string.Join(", ", unserved) + "]" : ""));
        if (unserved.Count > 0) return null;

        // Trava todas as células de retiradas laterais antes de construir os coletores de minas.
        foreach (var r in candidate.Routes.Values)
            foreach (var c in r.Cells)
                lockedCells.Add(c.Cell);

        // 5. 14 cadeias coletoras puras desempilhadas (170 extratoras, <= 18 extratoras por esteira).
        var raw0Ch = ResolveChannel(spec.Raw0);
        var raw1Ch = ResolveChannel(spec.Raw1);

        List<TransportCell>? SliceFrom(List<TransportCell> chain, GridCoord3D joinCell, Direction3D inDir)
        {
            int idx = chain.FindIndex(c => c.Cell == joinCell);
            if (idx < 0)
            {
                OptimizationRunContext.Log($"UNIFIED_L slice miss join={joinCell}");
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
                if (c0.PieceId is not null && c.PieceOrigin == c0.PieceOrigin && c.PieceId == c0.PieceId)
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

        bool MergeInto(List<TransportCell> branch, List<TransportCell> target, GridCoord3D joinCell, Direction3D inDir)
        {
            var tail = SliceFrom(target, joinCell, inDir);
            if (tail is null) return false;
            branch.AddRange(tail);
            return true;
        }

        bool BindMines(
            List<TransportCell> chain, IEnumerable<MachineInstance> mines,
            string itemId, FlowChannel ch, WorldPort dst, int? dropToY = null)
        {
            foreach (var m in mines)
            {
                var sr = GetPrimaryOut(m);
                var nb = sr.ExternalNeighborCell;
                List<TransportCell>? routeCells;
                if (dropToY is { } ty && nb.Y > ty)
                {
                    var pre = new List<TransportCell>();
                    var preOwn = new HashSet<GridCoord3D>();
                    double preCost = 0;
                    if (!AddFreefall(pre, preOwn, ref preCost, nb, ty + 1, sr.WorldFace, ch, 1, allowShared: true, $"md-{m.InstanceId}"))
                        return false;
                    var tail = SliceFrom(chain, new GridCoord3D(nb.X, ty, nb.Z), D);
                    if (tail is null) return false;
                    pre.AddRange(tail);
                    routeCells = pre;
                }
                else
                {
                    routeCells = SliceFrom(chain, nb, sr.WorldFace);
                    if (routeCells is null) return false;
                }
                candidate.SetRoute(new TransportRoute($"mine-{m.InstanceId}", itemId, ch, mineRate, sr, dst, routeCells, 1.0));
            }
            return true;
        }

        void LockChain(List<TransportCell> chain)
        {
            foreach (var c in chain) lockedCells.Add(c.Cell);
        }

        var mg = spec.MineGroups;

        // 1-b3d1 (12 ext0 -> f01 (34,0,27):Up)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_1, G(34, oy, 27), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 27, false, ox + 41, d1, S, G(41, d1, 2), E, 1, false, out var x1, "1s") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, oy + 4, x1.WorldFace, raw0Ch, 1, false, "1d0") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(41, oy + 3, 28, 2, 1, 1), G(41, oy + 3, 28), D, 1, false, out var x2, "1n") ||
                !AddFlatRun(cs, own, ref cost, ox + 41, ox + 35, true, oz + 26, oy + 3, W, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "1w") ||
                !AddFreefall(cs, own, ref cost, x3.ExternalNeighborCell, oy + 2, x3.WorldFace, raw0Ch, 1, false, "1d1") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B3D1], spec.Raw0, raw0Ch, dst))
                return null;
            LockChain(cs);
        }

        // 2-b3d2 (12 ext0 -> f01 (35,0,27):Up)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_1, G(35, oy, 27), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 28, false, ox + 41, d2, S, G(41, d2, 2), E, 1, false, out var x1, "2s") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, oy + 3, x1.WorldFace, raw0Ch, 1, false, "2d0") ||
                !AddFlatRun(cs, own, ref cost, ox + 41, ox + 37, true, oz + 28, oy + 2, W, G(41, oy + 2, 29), D, 1, false, out var x2, "2w") ||
                !AddFlatRun(cs, own, ref cost, oz + 29, oz + 28, false, ox + 35, oy + 2, N, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "2n") ||
                !AddFreefall(cs, own, ref cost, x3.ExternalNeighborCell, oy + 2, x3.WorldFace, raw0Ch, 1, false, "2d1") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B3D2], spec.Raw0, raw0Ch, dst))
                return null;
            LockChain(cs);
        }

        // 3-b2d1s (4 ext0 -> f01 (29,0,26):West + 1 ext0 solo (31,4,25) -> f01 (31,0,27):Up)
        {
            var b2d1s = mg[UnifiedLMineGroup.B2D1S];
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_1, G(29, oy, 26), W) is not { } dstW ||
                FindMachineInput(spec.Final0_1, G(31, oy, 27), U) is not { } dstU) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 17, oz + 23, false, ox + 29, d1, S, G(29, d1, 17), E, 1, false, out var x1, "3s") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, oy + 4, x1.WorldFace, raw0Ch, 1, false, "3d0") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(29, oy + 3, 24, 1, 1, 2), G(29, oy + 3, 24), D, 1, false, out var x2, "3w") ||
                !AddFreefall(cs, own, ref cost, x2.ExternalNeighborCell, oy + 1, x2.WorldFace, raw0Ch, 1, false, "3d1") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(28, oy, 25, 1, 1, 2), G(28, oy, 25), D, 1, false, out _, "3e") ||
                !BindMines(cs, b2d1s.Take(4), spec.Raw0, raw0Ch, dstW))
                return null;
            LockChain(cs);

            var mSolo = b2d1s[4];
            var sr = GetPrimaryOut(mSolo);
            var c1 = new List<TransportCell>(); var o1 = new HashSet<GridCoord3D>(); double k1 = 0;
            if (!AddFreefall(c1, o1, ref k1, sr.ExternalNeighborCell, oy + 4, sr.WorldFace, raw0Ch, 1, false, "31d0") ||
                !AddPiece(c1, o1, ref k1, belt1, E, B(30, oy + 3, 27, 1, 1, 2), G(30, oy + 3, 27), D, 1, false, out var p1, "31e") ||
                !AddPiece(c1, o1, ref k1, belt1, N, B(31, oy + 3, 28, 2, 1, 1), p1.ExternalNeighborCell, p1.WorldFace, 1, false, out var p2, "31n") ||
                !AddFreefall(c1, o1, ref k1, p2.ExternalNeighborCell, oy + 2, p2.WorldFace, raw0Ch, 1, false, "31d1"))
                return null;
            CommitRoute(new TransportRoute($"mine-{mSolo.InstanceId}", spec.Raw0, raw0Ch, mineRate, sr, dstU, c1, k1));
        }

        // 4-b4d1 (12 ext1 -> f11 (45,0,27):Up)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_1, G(45, oy, 27), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 27, false, ox + 53, d1, S, G(53, d1, 2), E, 1, false, out var x1, "4s") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, oy + 4, x1.WorldFace, raw1Ch, 1, false, "4d0") ||
                !AddFlatRun(cs, own, ref cost, ox + 53, ox + 47, true, oz + 27, oy + 3, W, G(53, oy + 3, 28), D, 1, false, out var x2, "4w") ||
                !AddPiece(cs, own, ref cost, belt1, N, B(45, oy + 3, 28, 2, 1, 1), x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "4n") ||
                !AddFreefall(cs, own, ref cost, x3.ExternalNeighborCell, oy + 2, x3.WorldFace, raw1Ch, 1, false, "4d1") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B4D1], spec.Raw1, raw1Ch, dst))
                return null;
            LockChain(cs);
        }

        // 5-b4d2 (12 ext1 -> f11 (46,0,26):Up)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_1, G(46, oy, 26), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 27, oz + 2, false, ox + 53, d2, N, G(53, d2, 27), E, 1, false, out var x1, "5n") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, oy + 4, x1.WorldFace, raw1Ch, 1, false, "5d0") ||
                !AddFlatRun(cs, own, ref cost, ox + 53, ox + 48, true, oz + 0, oy + 3, W, G(53, oy + 3, 1), D, 1, false, out var x2, "5w") ||
                !AddFlatRun(cs, own, ref cost, oz + 1, oz + 25, false, ox + 46, oy + 3, S, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "5s") ||
                !AddFreefall(cs, own, ref cost, x3.ExternalNeighborCell, oy + 2, x3.WorldFace, raw1Ch, 1, false, "5d1") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B4D2], spec.Raw1, raw1Ch, dst))
                return null;
            LockChain(cs);
        }

        // 6-b2d2n (4 ext1 + 1 ext1 solo (31,9,25) -> f11 (44,0,27):Up)
        {
            var b2d2n = mg[UnifiedLMineGroup.B2D2N];
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_1, G(44, oy, 27), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 7, false, ox + 29, d2, S, G(29, d2, 2), E, 1, false, out var x1, "6s0") ||
                !AddPiece(cs, own, ref cost, rampUp, S, B(29, d2, 8, 2, 3, 3), x1.ExternalNeighborCell, x1.WorldFace, 1, false, out var x2, "6ru") ||
                !AddFlatRun(cs, own, ref cost, oz + 11, oz + 27, false, ox + 29, oy + 12, S, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "6s1") ||
                !AddFreefall(cs, own, ref cost, x3.ExternalNeighborCell, oy + 8, x3.WorldFace, raw1Ch, 1, false, "6d0a") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(29, oy + 7, 28, 1, 1, 2), G(29, oy + 7, 28), D, 1, false, out var x3b, "6e7") ||
                !AddFreefall(cs, own, ref cost, x3b.ExternalNeighborCell, oy + 3, x3b.WorldFace, raw1Ch, 1, false, "6d0b") ||
                !AddFlatRun(cs, own, ref cost, ox + 30, ox + 31, true, oz + 28, oy + 2, E, G(30, oy + 2, 29), D, 1, false, out var x4a, "6e0") ||
                !AddFlatRun(cs, own, ref cost, oz + 29, oz + 26, false, ox + 32, oy + 2, N, x4a.ExternalNeighborCell, x4a.WorldFace, 1, false, out var x4b, "6n") ||
                !AddFlatRun(cs, own, ref cost, ox + 32, ox + 35, true, oz + 24, oy + 2, E, x4b.ExternalNeighborCell, x4b.WorldFace, 1, false, out var x5, "6e") ||
                !AddPiece(cs, own, ref cost, belt1, S, B(36, oy + 2, 25, 2, 1, 1), x5.ExternalNeighborCell, x5.WorldFace, 1, false, out var x6, "6s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 36, ox + 43, true, oz + 26, oy + 2, E, x6.ExternalNeighborCell, x6.WorldFace, 1, false, out var x7, "6e2") ||
                !AddFreefall(cs, own, ref cost, x7.ExternalNeighborCell, oy + 2, x7.WorldFace, raw1Ch, 1, false, "6d2") ||
                !BindMines(cs, b2d2n.Take(4), spec.Raw1, raw1Ch, dst))
                return null;

            var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bk = 0;
            var mSolo = b2d2n[4];
            var sr = GetPrimaryOut(mSolo);
            if (!AddFreefall(br, bo, ref bk, sr.ExternalNeighborCell, d2, sr.WorldFace, raw1Ch, 1, false, "61d0") ||
                !AddPiece(br, bo, ref bk, belt1, W, B(30, oy + 8, 27, 1, 1, 2), G(30, oy + 8, 27), D, 1, false, out var y1, "61w") ||
                !MergeInto(br, cs, y1.ExternalNeighborCell, y1.WorldFace))
                return null;
            candidate.SetRoute(new TransportRoute($"mine-{mSolo.InstanceId}", spec.Raw1, raw1Ch, mineRate, sr, dst, br, bk));
            LockChain(cs);
            LockChain(br);
        }

        // 7-b0d1 (11 ext0 + 6 ext0 B5D2S = 17 -> f00 (12,2,33):West)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_0, G(12, oy + 2, 33), W) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 25, false, ox + 5, d1, S, G(5, d1, 2), E, 1, false, out var x1, "7s") ||
                !AddFlatRun(cs, own, ref cost, ox + 5, ox + 8, true, oz + 26, d1, E, x1.ExternalNeighborCell, x1.WorldFace, 1, false, out var x2, "7e") ||
                !AddFreefall(cs, own, ref cost, x2.ExternalNeighborCell, oy + 4, x2.WorldFace, raw0Ch, 1, false, "7d0") ||
                !AddFlatRun(cs, own, ref cost, oz + 27, oz + 29, false, ox + 9, oy + 3, S, G(9, oy + 3, 27), D, 1, false, out var x3, "7s2") ||
                !AddFreefall(cs, own, ref cost, x3.ExternalNeighborCell, oy + 3, x3.WorldFace, raw0Ch, 1, false, "7d1") ||
                !AddFlatRun(cs, own, ref cost, oz + 30, oz + 31, false, ox + 9, oy + 2, S, G(9, oy + 2, 30), D, 1, false, out var x4, "7s3") ||
                !AddFlatRun(cs, own, ref cost, ox + 9, ox + 11, true, oz + 32, oy + 2, E, x4.ExternalNeighborCell, x4.WorldFace, 1, false, out _, "7e2") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B0D1], spec.Raw0, raw0Ch, dst))
                return null;

            var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bk = 0;
            if (!AddFlatRun(br, bo, ref bk, oz + 57, oz + 47, false, ox + 5, d2, N, G(5, d2, 57), E, 1, false, out var y1, "7bn") ||
                !AddFreefall(br, bo, ref bk, y1.ExternalNeighborCell, oy + 6, y1.WorldFace, raw0Ch, 1, false, "7bd0") ||
                !AddFlatRun(br, bo, ref bk, oz + 46, oz + 28, false, ox + 5, oy + 5, N, G(5, oy + 5, 46), D, 1, false, out var y2, "7bn2") ||
                !AddFreefall(br, bo, ref bk, y2.ExternalNeighborCell, oy + 5, y2.WorldFace, raw0Ch, 1, false, "7bd1") ||
                !MergeInto(br, cs, G(5, d1, 27), D) ||
                !BindMines(br, mg[UnifiedLMineGroup.B5D2S], spec.Raw0, raw0Ch, dst))
                return null;
            LockChain(cs);
            LockChain(br);
        }

        // 8-b5d1 (12 ext0 -> f00 (12,2,33):Up com dy=1)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_0, G(12, oy + 2, 33), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 57, oz + 30, false, ox + 5, d1, N, G(5, d1, 57), E, 1, false, out var x1, "8n") ||
                !AddFlatRun(cs, own, ref cost, ox + 5, ox + 10, true, oz + 28, d1, E, x1.ExternalNeighborCell, x1.WorldFace, 1, false, out var x2, "8e") ||
                !AddFreefall(cs, own, ref cost, x2.ExternalNeighborCell, oy + 4, x2.WorldFace, raw0Ch, 1, false, "8d0") ||
                !AddPiece(cs, own, ref cost, belt1, S, B(11, oy + 3, 29, 2, 1, 1), G(11, oy + 3, 29), D, 1, false, out var x3, "8s1") ||
                !AddFlatRun(cs, own, ref cost, oz + 30, oz + 31, false, ox + 10, oy + 3, S, x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "8s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 10, ox + 11, true, oz + 32, oy + 3, E, x4.ExternalNeighborCell, x4.WorldFace, 1, false, out _, "8e2") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B5D1], spec.Raw0, raw0Ch, dst))
                return null;
            LockChain(cs);
        }

        // 9-b0d2 (12 ext0 + 6 ext0 B5D2N = 18 -> f02 (26,2,37):Up com dy=1)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_2, G(26, oy + 2, 37), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 27, false, ox + 5, d2, S, G(5, d2, 2), E, 1, false, out var x1, "9s") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, oy + 7, x1.WorldFace, raw0Ch, 1, false, "9d0") ||
                !AddFlatRun(cs, own, ref cost, ox + 5, ox + 16, true, oz + 28, oy + 6, E, G(5, oy + 6, 28), D, 1, false, out var x2, "9e") ||
                !AddFlatRun(cs, own, ref cost, oz + 28, oz + 34, false, ox + 17, oy + 6, S, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "9s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 17, ox + 23, true, oz + 35, oy + 6, E, x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "9e2") ||
                !AddFreefall(cs, own, ref cost, x4.ExternalNeighborCell, oy + 4, x4.WorldFace, raw0Ch, 1, false, "9d1") ||
                !AddFlatRun(cs, own, ref cost, ox + 24, ox + 25, true, oz + 35, oy + 3, E, G(24, oy + 3, 36), D, 1, false, out var x5, "9e3") ||
                !AddPiece(cs, own, ref cost, belt1, S, B(26, oy + 3, 36, 2, 1, 1), x5.ExternalNeighborCell, x5.WorldFace, 1, false, out _, "9s3") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B0D2], spec.Raw0, raw0Ch, dst))
                return null;

            var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bk = 0;
            if (!AddFlatRun(br, bo, ref bk, oz + 42, oz + 30, false, ox + 5, d2, N, G(5, d2, 42), E, 1, false, out var y1, "9bn") ||
                !AddFreefall(br, bo, ref bk, y1.ExternalNeighborCell, oy + 7, y1.WorldFace, raw0Ch, 1, false, "9bd0") ||
                !MergeInto(br, cs, G(5, oy + 6, 29), D) ||
                !BindMines(br, mg[UnifiedLMineGroup.B5D2N], spec.Raw0, raw0Ch, dst))
                return null;
            LockChain(cs);
            LockChain(br);
        }

        // 10-b1d1d (9 ext0 -> f02 (26,2,37):North)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Final0_2, G(26, oy + 2, 37), N) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 7, oz + 27, false, ox + 17, d1, S, G(17, d1, 7), E, 1, false, out var x1, "10s") ||
                !AddFlatRun(cs, own, ref cost, ox + 17, ox + 14, true, oz + 28, d1, W, x1.ExternalNeighborCell, x1.WorldFace, 1, false, out var x2, "10w") ||
                !AddFlatRun(cs, own, ref cost, oz + 29, oz + 27, false, ox + 12, d1, N, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "10n") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(12, d1, 25, 1, 1, 2), x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "10e0") ||
                !AddPiece(cs, own, ref cost, rampUp, E, B(13, d1, 25, 3, 3, 2), x4.ExternalNeighborCell, x4.WorldFace, 1, false, out var x5, "10ru") ||
                !AddFreefall(cs, own, ref cost, x5.ExternalNeighborCell, oy + 6, x5.WorldFace, raw0Ch, 1, false, "10d0") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(16, oy + 5, 25, 1, 1, 2), G(16, oy + 5, 26), D, 1, false, out var x6, "10e1") ||
                !AddFlatRun(cs, own, ref cost, oz + 26, oz + 34, false, ox + 17, oy + 5, S, x6.ExternalNeighborCell, x6.WorldFace, 1, false, out var x7, "10s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 17, ox + 22, true, oz + 35, oy + 5, E, x7.ExternalNeighborCell, x7.WorldFace, 1, false, out var x8, "10e2") ||
                !AddFreefall(cs, own, ref cost, x8.ExternalNeighborCell, oy + 3, x8.WorldFace, raw0Ch, 1, false, "10d1") ||
                !AddFlatRun(cs, own, ref cost, ox + 23, ox + 25, true, oz + 35, oy + 2, E, G(23, oy + 2, 36), D, 1, false, out var x9, "10e3") ||
                !AddPiece(cs, own, ref cost, belt1, S, B(26, oy + 2, 36, 2, 1, 1), x9.ExternalNeighborCell, x9.WorldFace, 1, false, out _, "10s3") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B1D1D], spec.Raw0, raw0Ch, dst))
                return null;
            LockChain(cs);
        }

        // 11-b2d1n (6 + 6 + 1 + 1 = 14 ext1 -> f10 (27,0,36):West)
        {
            var b2d2s = mg[UnifiedLMineGroup.B2D2S];
            var wen = mg[UnifiedLMineGroup.WEN];
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_0, G(27, oy, 36), W) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 2, oz + 12, false, ox + 29, d1, S, G(29, d1, 2), E, 1, false, out var x1, "11s") ||
                !AddPiece(cs, own, ref cost, rampUp, S, B(29, d1, 13, 2, 3, 3), x1.ExternalNeighborCell, x1.WorldFace, 1, false, out var x2, "11ru") ||
                !AddFlatRun(cs, own, ref cost, oz + 16, oz + 25, false, ox + 29, oy + 7, S, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "11s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 29, ox + 28, true, oz + 26, oy + 7, W, x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "11w") ||
                !AddFreefall(cs, own, ref cost, x4.ExternalNeighborCell, oy + 7, x4.WorldFace, raw1Ch, 1, false, "11d6") ||
                !AddFlatRun(cs, own, ref cost, ox + 27, ox + 28, true, oz + 26, oy + 6, E, G(27, oy + 6, 27), D, 1, false, out var x5a, "11e6") ||
                !AddFlatRun(cs, own, ref cost, oz + 27, oz + 25, false, ox + 29, oy + 6, N, x5a.ExternalNeighborCell, x5a.WorldFace, 1, false, out var x5b, "11n6") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(29, oy + 6, 23, 1, 1, 2), x5b.ExternalNeighborCell, x5b.WorldFace, 1, false, out var x5c, "11e6b") ||
                !AddFreefall(cs, own, ref cost, x5c.ExternalNeighborCell, oy + 3, x5c.WorldFace, raw1Ch, 1, false, "11d2") ||
                !AddFlatRun(cs, own, ref cost, oz + 24, oz + 25, false, ox + 30, oy + 2, S, G(30, oy + 2, 24), D, 1, false, out var x6, "11s2a") ||
                !AddFlatRun(cs, own, ref cost, ox + 30, ox + 28, true, oz + 26, oy + 2, W, x6.ExternalNeighborCell, x6.WorldFace, 1, false, out var x7, "11w2a") ||
                !AddPiece(cs, own, ref cost, belt1, S, B(26, oy + 2, 27, 2, 1, 1), x7.ExternalNeighborCell, x7.WorldFace, 1, false, out var x7b, "11s2b") ||
                !AddFreefall(cs, own, ref cost, x7b.ExternalNeighborCell, oy + 1, x7b.WorldFace, raw1Ch, 1, false, "11d0") ||
                !AddPiece(cs, own, ref cost, belt1, W, B(26, oy, 28, 1, 1, 2), G(26, oy, 28), D, 1, false, out var x8, "11w0") ||
                !AddFlatRun(cs, own, ref cost, oz + 28, oz + 33, false, ox + 24, oy, S, x8.ExternalNeighborCell, x8.WorldFace, 1, false, out var x9, "11s4") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(24, oy, 34, 1, 1, 2), x9.ExternalNeighborCell, x9.WorldFace, 1, false, out var x10, "11e2") ||
                !AddFlatRun(cs, own, ref cost, ox + 25, ox + 26, true, oz + 35, oy, E, x10.ExternalNeighborCell, x10.WorldFace, 1, false, out _, "11e3") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B2D1N], spec.Raw1, raw1Ch, dst))
                return null;

            var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bk = 0;
            if (!AddFlatRun(br, bo, ref bk, oz + 12, oz + 24, false, ox + 29, d2, S, G(29, d2, 12), E, 1, false, out var y1, "11bs") ||
                !AddFreefall(br, bo, ref bk, y1.ExternalNeighborCell, oy + 8, y1.WorldFace, raw1Ch, 1, false, "11bd0") ||
                !MergeInto(br, cs, G(29, oy + 7, 25), D) ||
                !BindMines(br, b2d2s.Take(6), spec.Raw1, raw1Ch, dst))
                return null;

            var br2 = new List<TransportCell>(); var b2o = new HashSet<GridCoord3D>(); double b2k = 0;
            var mSolo = b2d2s[6];
            var sr = GetPrimaryOut(mSolo);
            if (!AddFreefall(br2, b2o, ref b2k, sr.ExternalNeighborCell, d2, sr.WorldFace, raw1Ch, 1, false, "11m24d0") ||
                !AddPiece(br2, b2o, ref b2k, belt1, W, B(29, oy + 8, 26, 1, 1, 2), G(29, oy + 8, 27), D, 1, false, out var z1, "11m24w") ||
                !AddFreefall(br2, b2o, ref b2k, z1.ExternalNeighborCell, oy + 8, z1.WorldFace, raw1Ch, 1, false, "11m24d1") ||
                !MergeInto(br2, cs, G(28, oy + 7, 27), D))
                return null;
            candidate.SetRoute(new TransportRoute($"mine-{mSolo.InstanceId}", spec.Raw1, raw1Ch, mineRate, sr, dst, br2, b2k));

            var br3 = new List<TransportCell>(); var b3o = new HashSet<GridCoord3D>(); double b3k = 0;
            var mW0 = wen[0];
            var sr0 = GetPrimaryOut(mW0);
            if (!AddFreefall(br3, b3o, ref b3k, sr0.ExternalNeighborCell, d2, sr0.WorldFace, raw1Ch, 1, false, "11w0d0") ||
                !AddFlatRun(br3, b3o, ref b3k, oz + 32, oz + 30, false, ox + 24, oy + 8, N, G(24, oy + 8, 32), D, 1, false, out var w1, "11w0n") ||
                !AddFlatRun(br3, b3o, ref b3k, ox + 24, ox + 26, true, oz + 28, oy + 8, E, w1.ExternalNeighborCell, w1.WorldFace, 1, false, out var w2, "11w0e") ||
                !AddFlatRun(br3, b3o, ref b3k, oz + 29, oz + 28, false, ox + 27, oy + 8, N, w2.ExternalNeighborCell, w2.WorldFace, 1, false, out var w3, "11w0n2") ||
                !AddFreefall(br3, b3o, ref b3k, w3.ExternalNeighborCell, oy + 8, w3.WorldFace, raw1Ch, 1, false, "11w0d1") ||
                !MergeInto(br3, cs, G(27, oy + 7, 27), D))
                return null;
            candidate.SetRoute(new TransportRoute($"mine-{mW0.InstanceId}", spec.Raw1, raw1Ch, mineRate, sr0, dst, br3, b3k));
            LockChain(cs);
            LockChain(br);
            LockChain(br2);
            LockChain(br3);
        }

        // 12-b6d1 (11 + 2 + 2 = 15 ext1 -> f10 (28,0,36):Up)
        {
            var b6d1 = mg[UnifiedLMineGroup.B6D1];
            var b1d2 = mg[UnifiedLMineGroup.B1D2];
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_0, G(28, oy, 36), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 32, oz + 36, false, ox + 17, d1, S, G(17, d1, 32), E, 1, false, out var x1, "12s") ||
                !AddFlatRun(cs, own, ref cost, ox + 17, ox + 18, true, oz + 37, d1, E, x1.ExternalNeighborCell, x1.WorldFace, 1, false, out var x2, "12e") ||
                !AddPiece(cs, own, ref cost, rampUp, E, B(19, d1, 37, 3, 3, 2), x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "12ru") ||
                !AddFlatRun(cs, own, ref cost, ox + 22, ox + 27, true, oz + 37, oy + 7, E, x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "12e2") ||
                !AddFlatRun(cs, own, ref cost, oz + 38, oz + 37, false, ox + 28, oy + 7, N, x4.ExternalNeighborCell, x4.WorldFace, 1, false, out var x5, "12n") ||
                !AddFreefall(cs, own, ref cost, x5.ExternalNeighborCell, oy + 2, x5.WorldFace, raw1Ch, 1, false, "12d0") ||
                !BindMines(cs, b6d1.Where(m => m.Origin.Z <= oz + 35), spec.Raw1, raw1Ch, dst))
                return null;

            var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bk = 0;
            if (!AddFlatRun(br, bo, ref bk, oz + 57, oz + 39, false, ox + 17, d1, N, G(17, d1, 57), E, 1, false, out var y1, "12n2") ||
                !MergeInto(br, cs, y1.ExternalNeighborCell, y1.WorldFace) ||
                !BindMines(br, b6d1.Where(m => m.Origin.Z >= oz + 40), spec.Raw1, raw1Ch, dst))
                return null;

            var br2 = new List<TransportCell>(); var b2o = new HashSet<GridCoord3D>(); double b2k = 0;
            if (!AddPiece(br2, b2o, ref b2k, belt1, S, B(17, d1, 2, 2, 1, 1), G(17, d1, 2), E, 1, false, out var u1, "12ts0") ||
                !AddPiece(br2, b2o, ref b2k, rampUp, S, B(17, d1, 3, 2, 3, 3), u1.ExternalNeighborCell, u1.WorldFace, 1, false, out var u2, "12tru") ||
                !AddFlatRun(br2, b2o, ref b2k, oz + 6, oz + 36, false, ox + 17, oy + 7, S, u2.ExternalNeighborCell, u2.WorldFace, 1, false, out var u3, "12ts1") ||
                !AddFlatRun(br2, b2o, ref b2k, ox + 17, ox + 21, true, oz + 37, oy + 7, E, u3.ExternalNeighborCell, u3.WorldFace, 1, false, out var u4, "12te") ||
                !MergeInto(br2, cs, u4.ExternalNeighborCell, u4.WorldFace) ||
                !BindMines(br2, mg[UnifiedLMineGroup.B1D1T], spec.Raw1, raw1Ch, dst))
                return null;

            var br3 = new List<TransportCell>(); var b3o = new HashSet<GridCoord3D>(); double b3k = 0;
            if (!AddFlatRun(br3, b3o, ref b3k, oz + 2, oz + 5, false, ox + 17, d2, S, G(17, d2, 2), E, 1, false, out var v1, "12r0s") ||
                !AddFreefall(br3, b3o, ref b3k, v1.ExternalNeighborCell, oy + 8, v1.WorldFace, raw1Ch, 1, false, "12r0d0") ||
                !MergeInto(br3, br2, G(17, oy + 7, 6), D) ||
                !BindMines(br3, b1d2.Where(m => m.Origin.Z == oz), spec.Raw1, raw1Ch, dst))
                return null;
            LockChain(cs);
            LockChain(br);
            LockChain(br2);
            LockChain(br3);
        }

        // 13-b1d2 (10 ext1 Z>=oz+5 -> f12 (28,0,58):Up)
        {
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_2, G(28, oy, 58), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 7, oz + 27, false, ox + 17, d2, S, G(17, d2, 7), E, 1, false, out var x1, "13s") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, d2, x1.WorldFace, raw1Ch, 1, false, "13d0") ||
                !AddFlatRun(cs, own, ref cost, oz + 28, oz + 34, false, ox + 17, oy + 8, S, G(17, oy + 8, 28), D, 1, false, out var x2, "13s2") ||
                !AddFlatRun(cs, own, ref cost, ox + 17, ox + 27, true, oz + 35, oy + 8, E, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "13e") ||
                !AddFlatRun(cs, own, ref cost, oz + 35, oz + 57, false, ox + 28, oy + 8, S, x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "13s3") ||
                !AddFreefall(cs, own, ref cost, x4.ExternalNeighborCell, oy + 2, x4.WorldFace, raw1Ch, 1, false, "13d1") ||
                !BindMines(cs, mg[UnifiedLMineGroup.B1D2].Where(m => m.Origin.Z >= oz + 5), spec.Raw1, raw1Ch, dst))
                return null;
            LockChain(cs);
        }

        // 14-b6d2 (12 + 2 + 3 = 17 ext1 -> f12 (27,0,58):Up)
        {
            var b6d2 = mg[UnifiedLMineGroup.B6D2];
            var wen = mg[UnifiedLMineGroup.WEN];
            var cs = new List<TransportCell>(); var own = new HashSet<GridCoord3D>(); double cost = 0;
            if (FindMachineInput(spec.Pre1_2, G(27, oy, 58), U) is not { } dst) return null;
            if (!AddFlatRun(cs, own, ref cost, oz + 57, oz + 39, false, ox + 17, d2, N, G(17, d2, 57), E, 1, false, out var x1, "14n") ||
                !AddFreefall(cs, own, ref cost, x1.ExternalNeighborCell, d2, x1.WorldFace, raw1Ch, 1, false, "14d0") ||
                !AddFlatRun(cs, own, ref cost, ox + 17, ox + 25, true, oz + 37, oy + 8, E, G(17, oy + 8, 38), D, 1, false, out var x2, "14e") ||
                !AddFlatRun(cs, own, ref cost, oz + 37, oz + 56, false, ox + 26, oy + 8, S, x2.ExternalNeighborCell, x2.WorldFace, 1, false, out var x3, "14s") ||
                !AddPiece(cs, own, ref cost, belt1, E, B(26, oy + 8, 57, 1, 1, 2), x3.ExternalNeighborCell, x3.WorldFace, 1, false, out var x4, "14e2") ||
                !AddFreefall(cs, own, ref cost, x4.ExternalNeighborCell, oy + 2, x4.WorldFace, raw1Ch, 1, false, "14d1") ||
                !BindMines(cs, b6d2.Where(m => m.Origin.Z >= oz + 40), spec.Raw1, raw1Ch, dst) ||
                !BindMines(cs, new[] { wen[1] }, spec.Raw1, raw1Ch, dst, dropToY: oy + 8))
                return null;

            var br2 = new List<TransportCell>(); var b2o = new HashSet<GridCoord3D>(); double b2k = 0;
            var mW2 = wen[2];
            var sr2 = GetPrimaryOut(mW2);
            if (!AddFreefall(br2, b2o, ref b2k, sr2.ExternalNeighborCell, d2, sr2.WorldFace, raw1Ch, 1, false, "14w2d0") ||
                !AddFlatRun(br2, b2o, ref b2k, oz + 42, oz + 39, false, ox + 24, oy + 8, N, G(24, oy + 8, 42), D, 1, false, out var z1, "14w2n") ||
                !MergeInto(br2, cs, z1.ExternalNeighborCell, z1.WorldFace))
                return null;
            candidate.SetRoute(new TransportRoute($"mine-{mW2.InstanceId}", spec.Raw1, raw1Ch, mineRate, sr2, dst, br2, b2k));

            var br3 = new List<TransportCell>(); var b3o = new HashSet<GridCoord3D>(); double b3k = 0;
            if (!AddFlatRun(br3, b3o, ref b3k, oz + 47, oz + 56, false, ox + 24, oy + 8, S, G(24, oy + 8, 47), D, 1, false, out var w1, "14wss") ||
                !AddFlatRun(br3, b3o, ref b3k, ox + 24, ox + 25, true, oz + 57, oy + 8, E, w1.ExternalNeighborCell, w1.WorldFace, 1, false, out var w2, "14wse") ||
                !MergeInto(br3, cs, w2.ExternalNeighborCell, w2.WorldFace) ||
                !BindMines(br3, mg[UnifiedLMineGroup.WES], spec.Raw1, raw1Ch, dst, dropToY: oy + 8))
                return null;

            var br = new List<TransportCell>(); var bo = new HashSet<GridCoord3D>(); double bk = 0;
            if (!AddFlatRun(br, bo, ref bk, oz + 32, oz + 37, false, ox + 17, d2, S, G(17, d2, 32), E, 1, false, out var y1, "14ns") ||
                !MergeInto(br, cs, y1.ExternalNeighborCell, y1.WorldFace) ||
                !BindMines(br, b6d2.Where(m => m.Origin.Z <= oz + 35), spec.Raw1, raw1Ch, dst))
                return null;

            LockChain(cs);
            LockChain(br);
            LockChain(br2);
            LockChain(br3);
        }

        OptimizationRunContext.Log($"UNIFIED_L_ROUTED machines={candidate.Placeables.Count} anchors={candidate.Space.FixedAnchors.Count} routes={candidate.Routes.Count}");
        return candidate;
    }
}
