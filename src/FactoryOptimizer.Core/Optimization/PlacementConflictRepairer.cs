using System.Diagnostics;
using System.Text.RegularExpressions;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Optimization;

/// <summary>
/// Loop fechado (feedback) entre roteamento e posicionamento: quando o roteamento falha por
/// portas encurraladas (<c>A*_NO_PATH</c> com poucas expansões / <c>PAIR_FAIL</c> / prioridade de saída)
/// ou poucos conflitos residuais, identifica as máquinas ofensoras no piso de processamento e testa
/// movimentos locais determinísticos (rotações e deslocamentos curtos) reavaliando o roteamento.
/// </summary>
internal static class PlacementConflictRepairer
{
    private static readonly Regex CoordRegex = new(@"\((-?\d+),\s*(-?\d+),\s*(-?\d+)\)", RegexOptions.Compiled);
    private static readonly Regex ExpRegex = new(@"exp=(\d+)", RegexOptions.Compiled);

    internal sealed record RepairOutcome(
        PlacementResult Placement,
        RoutingResult Routing,
        List<string> Notes,
        BuildSpace FinalSpace,
        bool Improved);

    /// <summary>
    /// Executa reparo local orientado a conflitos quando o resultado atual é um "quase-acerto"
    /// ou apresenta porta de saída/entrada encurralada em um beco sem saída.
    /// </summary>
    internal static RepairOutcome TryRepair(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace originalSpace,
        BuildSpace currentFinalSpace,
        PlacementResult currentPlacement,
        RoutingResult currentRouting,
        List<string> currentNotes,
        RoutingOptions routingOptions,
        IRoutingSolver routingSolver,
        LayoutValidationPipeline validationPipeline,
        bool includeSurplus,
        bool abortOnUnpairedNotes,
        int maxAttempts = 2,
        int maxElapsedMs = 2500)
    {
        var noChange = new RepairOutcome(currentPlacement, currentRouting, currentNotes, currentFinalSpace, Improved: false);
        if (!currentPlacement.AllPlaced)
            return noChange;
        if (currentNotes.Count == 0 && currentRouting.CongestionResolved && currentRouting.FailedNetIds.Count == 0)
            return noChange;

        var initialDiag = new Dictionary<string, string>(PathFinder3DRouter.LastNetDiagnostics, StringComparer.OrdinalIgnoreCase);
        if (!ShouldAttemptRepair(currentRouting, currentNotes, initialDiag))
            return noChange;

        var sw = Stopwatch.StartNew();
        var bestPlacement = currentPlacement;
        var bestRouting = currentRouting;
        var bestNotes = currentNotes;
        var bestSpace = currentFinalSpace;
        var bestDiag = initialDiag;
        bool improvedAny = false;

        int minSpan = ComputeMinTransportSpan(catalog);
        var repairRoutingOptions = currentPlacement.Layout.Placeables.Count > 40
            ? routingOptions with
            {
                MaxNodeExpansionsPerNet = System.Math.Min(routingOptions.MaxNodeExpansionsPerNet, 15_000),
                MaxNegotiationIterations = System.Math.Min(routingOptions.MaxNegotiationIterations, 4)
            }
            : routingOptions;
        int attemptsUsed = 0;

        for (int round = 0; round < 2 && attemptsUsed < maxAttempts && sw.ElapsedMilliseconds < maxElapsedMs; round++)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            var offenders = CollectOffendingMachines(bestPlacement.Layout, catalog, bestRouting, bestDiag);
            if (offenders.Count == 0)
                break;

            bool improvedRound = false;
            var baseSpaceNoAuto = originalSpace.HasAutoPlacedAnchors ? originalSpace.WithoutAutoPlacedAnchors() : originalSpace;

            foreach (var targetMachine in offenders.Take(3))
            {
                if (attemptsUsed >= maxAttempts || sw.ElapsedMilliseconds >= maxElapsedMs)
                    break;

                var poses = GenerateLocalCandidatePoses(bestPlacement.Layout, baseSpaceNoAuto, catalog, targetMachine, minSpan);
                foreach (var candidateMachine in poses.Take(2))
                {
                    if (attemptsUsed >= maxAttempts || sw.ElapsedMilliseconds >= maxElapsedMs)
                        break;

                    OptimizationRunContext.ThrowIfCancellationRequested();
                    attemptsUsed++;

                    var (trialLayout, trialInstances) = CloneLayoutWithReplacedMachine(
                        bestPlacement.Layout, baseSpaceNoAuto, targetMachine, candidateMachine);

                    var trialSpace = originalSpace.HasAutoPlacedAnchors
                        ? AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, trialLayout, originalSpace, trialInstances, routingOptions)
                        : originalSpace;
                    trialLayout.UpdateSpace(trialSpace);

                    if (originalSpace.HasAutoPlacedAnchors && AnchorsCollideWithPlaceables(trialLayout, trialSpace))
                        continue;

                    var (trialRouting, trialNotes) = FlowPortMatcher.RouteProduction(
                        catalog, plan, trialInstances, trialLayout, repairRoutingOptions, routingSolver,
                        includeSurplus: includeSurplus, abortOnUnpairedNotes: abortOnUnpairedNotes);
                    var trialDiag = new Dictionary<string, string>(PathFinder3DRouter.LastNetDiagnostics, StringComparer.OrdinalIgnoreCase);

                    bool trialClean = trialNotes.Count == 0 && trialRouting.CongestionResolved && trialRouting.FailedNetIds.Count == 0;
                    if (trialClean)
                    {
                        foreach (var r in trialRouting.Routes)
                            trialLayout.SetRoute(r);
                        var trialVal = validationPipeline.Validate(trialLayout, routingOptions.TransportPieces, catalog);
                        if (!trialVal.IsValid)
                        {
                            // Desfaz rotas para não poluir caso rejeitado por validação estrita
                            trialClean = false;
                            continue;
                        }
                    }

                    if (IsStrictlyBetter(trialNotes.Count, trialRouting, bestNotes.Count, bestRouting) || trialClean)
                    {
                        // Limpa rotas do layout se ainda não foi finalizado; caller adicionará as rotas finais
                        var cleanLayout = CloneLayoutWithoutRoutes(trialLayout, trialSpace);
                        bestPlacement = new PlacementResult(
                            cleanLayout, trialInstances, bestPlacement.UnplacedMachines,
                            bestPlacement.InitialCost, bestPlacement.FinalCost,
                            bestPlacement.RefinementIterations + 1,
                            bestPlacement.ModuleTileCount, bestPlacement.ModuleUnitBounds);
                        bestRouting = trialRouting;
                        bestNotes = trialNotes;
                        bestSpace = trialSpace;
                        bestDiag = trialDiag;
                        improvedAny = true;
                        improvedRound = true;

                        OptimizationRunContext.Log(
                            $"REPAIR_MOVE machine={targetMachine.InstanceId} {targetMachine.Origin}(r{targetMachine.RotationQuarterTurns})->" +
                            $"{candidateMachine.Origin}(r{candidateMachine.RotationQuarterTurns}) fail={trialRouting.FailedNetIds.Count} conf={trialRouting.RemainingConflicts} ({sw.ElapsedMilliseconds}ms)");

                        if (trialClean)
                            return new RepairOutcome(bestPlacement, bestRouting, bestNotes, bestSpace, Improved: true);
                        break;
                    }
                }

                if (improvedRound)
                    break;
            }

            if (!improvedRound)
                break;
        }

        return new RepairOutcome(bestPlacement, bestRouting, bestNotes, bestSpace, improvedAny);
    }

    internal static bool ShouldAttemptRepair(
        RoutingResult routing,
        List<string> notes,
        IReadOnlyDictionary<string, string> diag)
    {
        if (notes.Count >= 3)
            return false;
        if (notes.Count > 0)
            return true;
        if (routing.FailedNetIds.Count <= 2 && routing.RemainingConflicts <= 8)
            return true;
        if (routing.FailedNetIds.Count > 4 || routing.RemainingConflicts > 16)
            return false;

        foreach (var (key, val) in diag)
        {
            if (key.StartsWith("CONFLICT@", StringComparison.Ordinal))
                continue;
            if (val.StartsWith("START_NOT_NAVIGABLE", StringComparison.Ordinal) ||
                val.StartsWith("NO_NAVIGABLE_GOAL", StringComparison.Ordinal) ||
                val.StartsWith("VAL_SOURCE_PRIORITY", StringComparison.Ordinal))
                return true;
            if (val.StartsWith("A*_NO_PATH", StringComparison.Ordinal))
            {
                var m = ExpRegex.Match(val);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int exp) && exp <= 32)
                    return true;
            }
        }

        return false;
    }

    private static List<MachineInstance> CollectOffendingMachines(
        FactoryLayout layout,
        FactoryCatalog catalog,
        RoutingResult routing,
        IReadOnlyDictionary<string, string> diag)
    {
        // Inclui processadoras e também extratores posicionados no piso base (fallback de overflow),
        // pois extratores no piso base podem ficar encurralados em cantos e se beneficiam de rotação/ajuste local.
        int baseFloorY = layout.Space.OverallBounds.Min.Y;
        var processors = layout.Placeables.Values
            .OfType<MachineInstance>()
            .Where(m => m.Origin.Y == baseFloorY ||
                m.AssignedRecipeIds.Any(rId =>
                    catalog.Recipes.TryGetValue(rId, out var r) && !r.IsExtractionRecipe))
            .ToList();
        if (processors.Count == 0)
            processors = layout.Placeables.Values.OfType<MachineInstance>().ToList();
        if (processors.Count == 0)
            return [];

        var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddScore(MachineInstance m, int pts) =>
            scores[m.InstanceId] = scores.GetValueOrDefault(m.InstanceId) + pts;

        var trappedCoords = new List<GridCoord3D>();
        var conflictCoords = new List<GridCoord3D>();

        foreach (var (key, val) in diag)
        {
            if (key.StartsWith("CONFLICT@", StringComparison.Ordinal))
            {
                var cm = CoordRegex.Match(key);
                if (cm.Success &&
                    int.TryParse(cm.Groups[1].Value, out int cx) &&
                    int.TryParse(cm.Groups[2].Value, out int cy) &&
                    int.TryParse(cm.Groups[3].Value, out int cz))
                    conflictCoords.Add(new GridCoord3D(cx, cy, cz));
                continue;
            }

            bool isHighPriorityFail = val.StartsWith("START_NOT_NAVIGABLE", StringComparison.Ordinal) ||
                                      val.StartsWith("NO_NAVIGABLE_GOAL", StringComparison.Ordinal) ||
                                      val.StartsWith("VAL_SOURCE_PRIORITY", StringComparison.Ordinal);
            bool isAnyPathFail = isHighPriorityFail ||
                                 val.StartsWith("A*_NO_PATH", StringComparison.Ordinal) ||
                                 val.StartsWith("A*_NODE_LIMIT", StringComparison.Ordinal);
            if (!isHighPriorityFail && val.StartsWith("A*_NO_PATH", StringComparison.Ordinal))
            {
                var em = ExpRegex.Match(val);
                if (em.Success && int.TryParse(em.Groups[1].Value, out int exp) && exp <= 64)
                    isHighPriorityFail = true;
            }

            if (isAnyPathFail)
            {
                var matches = CoordRegex.Matches(val);
                for (int i = 0; i < matches.Count && i < 2; i++)
                {
                    var m = matches[i];
                    if (int.TryParse(m.Groups[1].Value, out int x) &&
                        int.TryParse(m.Groups[2].Value, out int y) &&
                        int.TryParse(m.Groups[3].Value, out int z))
                    {
                        trappedCoords.Add(new GridCoord3D(x, y, z));
                        if (isHighPriorityFail)
                            trappedCoords.Add(new GridCoord3D(x, y, z)); // peso dobrado para becos curtos
                    }
                }
            }
        }

        // Também pontua máquinas donas das rotas com erro/conflito já conhecidas
        var failedSet = new HashSet<string>(routing.FailedNetIds, StringComparer.OrdinalIgnoreCase);
        foreach (var route in routing.Routes)
        {
            if (!failedSet.Contains(route.NetId)) continue;
            trappedCoords.Add(route.SourcePort.WorldCell);
            trappedCoords.Add(route.TargetPort.WorldCell);
        }

        foreach (var proc in processors)
        {
            var ports = proc.GetExternalPorts();
            foreach (var tc in trappedCoords)
            {
                if (ports.Any(p => p.WorldCell == tc || p.ExternalNeighborCell == tc))
                    AddScore(proc, 120);
                else if (DistanceToBox(tc, proc.Bounds) <= 2)
                    AddScore(proc, 55);
            }

            foreach (var cc in conflictCoords)
            {
                if (DistanceToBox(cc, proc.Bounds) <= 2)
                    AddScore(proc, 35);
            }
        }

        // Prioriza máquinas multi-buffer que ficaram com algum buffer 100% bloqueado (ex.: contra parede/mina superior),
        // garantindo que PAIR_FAIL_CONSUMER seja reparado na primeira tentativa rotacionando/deslocando a máquina afetada.
        foreach (var proc in processors)
        {
            if (proc.Definition.Buffers.Count <= 1) continue;
            var ports = proc.GetExternalPorts();
            foreach (var buf in proc.Definition.Buffers)
            {
                bool hasBufPort = false;
                bool hasFreeBufPort = false;
                foreach (var bp in ports)
                {
                    if (bp.Definition.Direction == PortDirection.Output || proc.Definition.IsBypassInput(bp.Definition.Id))
                        continue;
                    if (!proc.Definition.InputPaths.TryGetValue(bp.Definition.Id, out var path) ||
                        !string.Equals(path.BufferId, buf.Key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    hasBufPort = true;
                    var ext = bp.ExternalNeighborCell;
                    if (layout.Space.Contains(ext) && !layout.Space.IsCellOccupiedByAnchor(ext) &&
                        !layout.IsCellOccupiedByPlaceable(ext))
                    {
                        hasFreeBufPort = true;
                        break;
                    }
                }
                if (hasBufPort && !hasFreeBufPort)
                    AddScore(proc, 300);
            }
        }

        // Caso notes tenha PAIR_FAIL sem coordenadas no diag, pontua processadores com menos portas livres
        if (scores.Count == 0)
        {
            foreach (var proc in processors)
            {
                int blocked = proc.GetExternalPorts().Count(p =>
                    !layout.Space.Contains(p.ExternalNeighborCell) ||
                    layout.IsCellOccupiedByPlaceable(p.ExternalNeighborCell));
                if (blocked > 0) AddScore(proc, blocked * 10);
            }
        }

        return processors
            .Where(p => scores.GetValueOrDefault(p.InstanceId) > 0)
            .OrderByDescending(p => scores[p.InstanceId])
            .ThenBy(p => p.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<MachineInstance> GenerateLocalCandidatePoses(
        FactoryLayout layout,
        BuildSpace spaceNoAuto,
        FactoryCatalog catalog,
        MachineInstance machine,
        int minSpan)
    {
        var area = spaceNoAuto.OverallBounds;
        var results = new List<(MachineInstance Cand, double Score)>();
        var seen = new HashSet<(GridCoord3D Origin, int Rot)>();

        bool allowFreefall = layout.Ruleset.Is3D && layout.Ruleset.SupportsFreefall &&
                             layout.Ruleset is not Voxel3DRuleset { RequireGroundOrSupport: true };
        int maxShiftY = machine.Origin.Y; // mantém mesma faixa Y para não invadir andar de extratores

        // Gera deslocamentos determinísticos curtos ao redor da origem atual
        var offsets = new List<(int Dx, int Dz)> { (0, 0) };
        int[] steps = { 1, -1, 2, -2, 3, -3 };
        foreach (int d in steps)
        {
            offsets.Add((d, 0));
            offsets.Add((0, d));
        }
        offsets.Add((2, 2));
        offsets.Add((2, -2));
        offsets.Add((-2, 2));
        offsets.Add((-2, -2));

        // Coleta ocupação de todas as OUTRAS entidades (ignorando a máquina alvo)
        var otherBoxes = layout.Placeables.Values
            .Where(p => !string.Equals(p.InstanceId, machine.InstanceId, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Bounds)
            .Concat(spaceNoAuto.FixedAnchors.Select(a => a.Bounds))
            .ToArray();

        bool IsFree(GridCoord3D cell)
        {
            if (!spaceNoAuto.Contains(cell)) return false;
            for (int i = 0; i < otherBoxes.Length; i++)
                if (otherBoxes[i].Contains(cell)) return false;
            return true;
        }

        foreach (var (dx, dz) in offsets)
        {
            var org = new GridCoord3D(machine.Origin.X + dx, maxShiftY, machine.Origin.Z + dz);
            for (int rOff = 0; rOff < 4; rOff++)
            {
                int rot = GridTransform.NormalizeQuarterTurns(machine.RotationQuarterTurns + rOff);
                if (dx == 0 && dz == 0 && rot == machine.RotationQuarterTurns)
                    continue;
                if (!seen.Add((org, rot)))
                    continue;

                var cand = new MachineInstance(machine.InstanceId, machine.Definition, org, rot,
                    additionalRecipeIds: machine.AssignedRecipeIds);
                if (!IsPoseHardValid(cand, layout, spaceNoAuto, otherBoxes, allowFreefall))
                    continue;

                // Pontua abertura real de saída e entrada antes de gastar tempo chamando o roteador
                double score = ScoreLocalPose(layout, cand, area, minSpan, IsFree, machine.Origin);
                results.Add((cand, score));
            }
        }

        return results
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Cand.Origin.ManhattanDistanceTo(machine.Origin))
            .Select(x => x.Cand)
            .ToList();
    }

    private static double ScoreLocalPose(
        FactoryLayout layout,
        MachineInstance cand,
        BoundingBox3D area,
        int minSpan,
        Func<GridCoord3D, bool> isFree,
        GridCoord3D originalOrigin)
    {
        double score = 0.0;
        var ports = cand.GetExternalPorts();

        // 1. Abertura da saída prioritária (bolsão de pelo menos (minSpan+1) x minSpan)
        var outPorts = cand.Definition.OutputPriority.Count > 0
            ? TransportTopology.OrderMachineOutputs(layout, cand, ports)
            : ports.Where(p => p.Definition.Direction != PortDirection.Input);
        foreach (var op in outPorts.Where(p => !p.WorldFace.IsVertical()).Take(1))
        {
            int clearDepth = 0;
            for (int step = 1; step <= minSpan + 2; step++)
            {
                if (!isFree(op.WorldCell.Step(op.WorldFace, step))) break;
                clearDepth = step;
            }
            if (clearDepth >= minSpan + 1) score += 1000.0;
            else if (clearDepth >= minSpan) score += 450.0;
            else score -= 800.0;

            // Verifica faixa lateral de largura minSpan na frente da saída
            if (minSpan >= 2 && clearDepth >= minSpan)
            {
                var perp = op.WorldFace is Direction3D.East or Direction3D.West ? Direction3D.South : Direction3D.East;
                bool wideClear = false;
                for (int sh = -(minSpan - 1); sh <= 0 && !wideClear; sh++)
                {
                    bool ok = true;
                    for (int step = 1; step <= minSpan && ok; step++)
                    {
                        var b = op.WorldCell.Step(op.WorldFace, step);
                        for (int w = 0; w < minSpan; w++)
                            if (!isFree(b.Step(perp, sh + w))) { ok = false; break; }
                    }
                    if (ok) wideClear = true;
                }
                if (wideClear) score += 500.0;
                else score -= 400.0;
            }
        }

        // 2. Entradas horizontais livres (especialmente todos os buffers de máquinas multi-buffer)
        if (cand.Definition.Buffers.Count > 0)
        {
            foreach (var bufId in cand.Definition.Buffers.Keys)
            {
                bool hasOpen = ports.Any(p =>
                    p.Definition.Direction != PortDirection.Output &&
                    !cand.Definition.IsBypassInput(p.Definition.Id) &&
                    !p.WorldFace.IsVertical() &&
                    p.WorldCell.Y == cand.Origin.Y &&
                    string.Equals(cand.Definition.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId, bufId, StringComparison.OrdinalIgnoreCase) &&
                    isFree(p.ExternalNeighborCell) &&
                    isFree(p.WorldCell.Step(p.WorldFace, System.Math.Max(1, minSpan))));
                score += hasOpen ? 350.0 : -600.0;
            }
        }
        else
        {
            int openIns = ports.Count(p =>
                p.Definition.Direction != PortDirection.Output &&
                !cand.Definition.IsBypassInput(p.Definition.Id) &&
                !p.WorldFace.IsVertical() &&
                isFree(p.ExternalNeighborCell));
            if (openIns > 0) score += 250.0;
        }

        // 3. Prefere deslocamento mínimo para perturbar menos as demais rotas
        score -= cand.Origin.ManhattanDistanceTo(originalOrigin) * 8.0;

        // 4. Pequena penalidade por encostar saída diretamente na borda da plot
        if (cand.Bounds.Min.X == area.Min.X || cand.Bounds.MaxExclusive.X == area.MaxExclusive.X ||
            cand.Bounds.Min.Z == area.Min.Z || cand.Bounds.MaxExclusive.Z == area.MaxExclusive.Z)
            score -= 5.0;

        return score;
    }

    private static bool IsPoseHardValid(
        MachineInstance cand,
        FactoryLayout layout,
        BuildSpace spaceNoAuto,
        BoundingBox3D[] otherBoxes,
        bool allowFreefall)
    {
        if (!spaceNoAuto.Contains(cand.Bounds))
            return false;
        if (!layout.Ruleset.Is3D && cand.Bounds.Min.Y != 0)
            return false;
        if (layout.Ruleset is Voxel3DRuleset rules && cand.Bounds.MaxExclusive.Y > rules.MaxHeightY)
            return false;
        if (cand.Bounds.Min.Y > spaceNoAuto.OverallBounds.Min.Y && !allowFreefall && cand.Definition.RequiresFloorSupport)
        {
            if (!spaceNoAuto.HasPlatformSupportAt(cand.Bounds.Min))
                return false;
        }
        for (int i = 0; i < otherBoxes.Length; i++)
            if (cand.Bounds.Intersects(otherBoxes[i]))
                return false;
        return true;
    }

    private static (FactoryLayout Layout, Dictionary<string, IReadOnlyList<MachineInstance>> InstancesByRecipe)
        CloneLayoutWithReplacedMachine(
            FactoryLayout source,
            BuildSpace baseSpace,
            MachineInstance oldMachine,
            MachineInstance newMachine)
    {
        var layout = new FactoryLayout(baseSpace, source.Ruleset, source.Physics);
        var byRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pl in source.Placeables.Values)
        {
            var toAdd = pl is MachineInstance mi
                ? (string.Equals(mi.InstanceId, oldMachine.InstanceId, StringComparison.OrdinalIgnoreCase)
                    ? newMachine
                    : new MachineInstance(mi.InstanceId, mi.Definition, mi.Origin, mi.RotationQuarterTurns,
                        additionalRecipeIds: mi.AssignedRecipeIds))
                : pl;
            layout.AddPlaceable(toAdd);
            if (toAdd is MachineInstance addedMi)
            {
                foreach (var rId in addedMi.AssignedRecipeIds)
                {
                    if (!byRecipe.TryGetValue(rId, out var list))
                    {
                        list = new List<MachineInstance>();
                        byRecipe[rId] = list;
                    }
                    list.Add(addedMi);
                }
            }
        }

        var readOnly = byRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        return (layout, readOnly);
    }

    private static FactoryLayout CloneLayoutWithoutRoutes(FactoryLayout source, BuildSpace space)
    {
        var layout = new FactoryLayout(space, source.Ruleset, source.Physics);
        foreach (var pl in source.Placeables.Values)
            layout.AddPlaceable(pl);
        return layout;
    }

    private static bool AnchorsCollideWithPlaceables(FactoryLayout layout, BuildSpace space)
    {
        foreach (var anc in space.FixedAnchors)
        {
            var b = anc.Bounds;
            for (int y = b.Min.Y; y < b.MaxExclusive.Y; y++)
                for (int z = b.Min.Z; z < b.MaxExclusive.Z; z++)
                    for (int x = b.Min.X; x < b.MaxExclusive.X; x++)
                        if (layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, y, z)))
                            return true;
        }
        return false;
    }

    private static bool IsStrictlyBetter(int newNotes, RoutingResult newRouting, int oldNotes, RoutingResult oldRouting)
    {
        if (newNotes != oldNotes) return newNotes < oldNotes;
        if (newRouting.FailedNetIds.Count != oldRouting.FailedNetIds.Count)
            return newRouting.FailedNetIds.Count < oldRouting.FailedNetIds.Count;
        return newRouting.RemainingConflicts < oldRouting.RemainingConflicts;
    }

    private static int DistanceToBox(GridCoord3D p, BoundingBox3D b)
    {
        int dx = p.X < b.Min.X ? b.Min.X - p.X : (p.X >= b.MaxExclusive.X ? p.X - (b.MaxExclusive.X - 1) : 0);
        int dy = p.Y < b.Min.Y ? b.Min.Y - p.Y : (p.Y >= b.MaxExclusive.Y ? p.Y - (b.MaxExclusive.Y - 1) : 0);
        int dz = p.Z < b.Min.Z ? b.Min.Z - p.Z : (p.Z >= b.MaxExclusive.Z ? p.Z - (b.MaxExclusive.Z - 1) : 0);
        return dx + dy + dz;
    }

    private static int ComputeMinTransportSpan(FactoryCatalog catalog)
    {
        int best = int.MaxValue;
        foreach (var piece in catalog.TransportPieces.Values)
        {
            if (piece.IsTeleporter || piece.IsJunctionOnly || piece.SegmentKind != TransportSegmentKind.BeltOrPipe)
                continue;
            int minXZ = System.Math.Min(
                piece.SweptLocalCells.Max(c => c.X) - piece.SweptLocalCells.Min(c => c.X) + 1,
                piece.SweptLocalCells.Max(c => c.Z) - piece.SweptLocalCells.Min(c => c.Z) + 1);
            if (minXZ < best) best = minXZ;
        }
        return best == int.MaxValue ? 1 : System.Math.Max(1, best);
    }
}
