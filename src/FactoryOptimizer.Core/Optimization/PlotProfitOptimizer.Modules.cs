using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Optimization;

public sealed partial class PlotProfitOptimizer
{
    private static IEnumerable<BuildSpace> GetCompactModuleSpaces(BuildSpace space, GameRuleset ruleset, bool shallow = false)
    {
        if (!ruleset.Is3D || space.AllowedRegions.Count != 1 ||
            space.Platforms.Count > 0 || space.FixedAnchors.Count == 0 ||
            space.FixedAnchors.Any(anchor => !anchor.IsAutoPlaced || anchor.Kind != FixedAnchorKind.SellZone))
            yield break;

        if (space.BlockedRegions.Count > 0)
        {
            if (!shallow) yield return space;
            yield break;
        }

        var bounds = space.OverallBounds;
        int height = shallow ? bounds.Size.Y / 2 : bounds.Size.Y;
        if (height < 1) yield break;

        var candidates = new List<(int X, int Z)>();

        if (shallow)
        {
            if (bounds.Size.X >= 18 && bounds.Size.X / 3 >= 6)
                candidates.Add((bounds.Size.X / 3, bounds.Size.Z));
            if (bounds.Size.X >= 16 && bounds.Size.X / 2 >= 8)
                candidates.Add((bounds.Size.X / 2, bounds.Size.Z));
            candidates.Add(((int)(bounds.Size.X * 0.75), (int)(bounds.Size.Z * 0.58)));
        }
        else
        {
            // Prioriza submúltiplos exatos distintos da plot:
            // 1) quadrante W/2 x Z/2 (4 cópias), 2) faixa longa W x Z/2 (2 cópias),
            // 3) faixa larga W/2 x Z (2 cópias), 4) faixa longa W x Z/3 (3 cópias),
            // e fallback assimétrico 0.75W x 0.58Z caso nenhuma opção anterior tenha produzido incumbent forte.
            if (bounds.Size.X >= 18 && bounds.Size.Z >= 18)
                candidates.Add((bounds.Size.X / 2, bounds.Size.Z / 2));
            if (bounds.Size.X >= 16 && bounds.Size.X / 2 >= 8)
            {
                if (bounds.Size.Z >= 16 && bounds.Size.Z / 2 >= 8)
                    candidates.Add((bounds.Size.X, bounds.Size.Z / 2));
                candidates.Add((bounds.Size.X / 2, bounds.Size.Z));
            }
            if (bounds.Size.X >= 24 && bounds.Size.Z >= 24)
            {
                if (bounds.Size.Z / 3 >= 8)
                    candidates.Add((bounds.Size.X, bounds.Size.Z / 3));
                // Sub-bloco 1/2 x 2/3 (ex.: 15x20 em 30x30): permite 2 cópias de módulos médios
                // deixando uma faixa contígua livre (ex.: 30x10) para preenchimento residual.
                if (bounds.Size.X / 2 >= 10 && (bounds.Size.Z * 2) / 3 >= 12)
                    candidates.Add((bounds.Size.X / 2, (bounds.Size.Z * 2) / 3));
            }
            candidates.Add(((int)(bounds.Size.X * 0.75), (int)(bounds.Size.Z * 0.58)));
        }

        var seen = new HashSet<(int X, int Z)>();
        foreach (var (x, z) in candidates)
        {
            if (x < 2 || z < 2 || !seen.Add((x, z))) continue;
            var compact = new BoundingBox3D(bounds.Min, new GridCoord3D(x, height, z));
            var sellZone = space.FixedAnchors[0].WithPlacement(bounds.Min + new GridCoord3D(x / 2, 0, z / 2));
            yield return new BuildSpace([compact], fixedAnchors: [sellZone]);
        }
    }

    private static IEnumerable<Dictionary<RecipeMachinePair, int>> BuildCompactCounts(
        List<(RecipeMachinePair Pair, double ContinuousCount)> activePairs, List<RecipeMachinePair> pairs,
        Dictionary<RecipeMachinePair, int> unitCounts, bool residualOnly = false, bool includeSharedDouble = true)
    {
        double anchor = System.Math.Max(Eps, ModuleAnchorCount(activePairs));
        var compactCounts = activePairs.ToDictionary(x => x.Pair,
            x => System.Math.Max(1, (int)System.Math.Floor(x.ContinuousCount / anchor + 1e-6)));
        var balancedCompact = activePairs.ToDictionary(x => x.Pair, x =>
            x.Pair.Recipe.IsExtractionRecipe
                ? System.Math.Max(1, (int)System.Math.Floor(x.ContinuousCount / anchor + 1e-6))
                : System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount / anchor - 1e-6)));
        var ceilCompact = activePairs.ToDictionary(x => x.Pair,
            x => System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount / anchor - 1e-6)));
        var baseList = new List<Dictionary<RecipeMachinePair, int>> { compactCounts };
        if (residualOnly)
        {
            if (balancedCompact.Values.Sum() <= 10)
                baseList.Add(balancedCompact);
            if (ceilCompact.Values.Sum() <= 10)
                baseList.Add(ceilCompact);
            if (includeSharedDouble && anchor >= 2.0 - 1e-6)
            {
                var sharedDouble = activePairs.ToDictionary(x => x.Pair, x =>
                    x.Pair.Recipe.IsExtractionRecipe
                        ? System.Math.Max(1, (int)System.Math.Floor(x.ContinuousCount * 2.0 / anchor + 1e-6))
                        : System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount * 2.0 / anchor - 1e-6)));
                if (sharedDouble.Values.Sum() <= 16 && sharedDouble.Values.Sum() < ceilCompact.Values.Sum() * 2)
                    baseList.Add(sharedDouble);
            }
        }
        else
        {
            baseList.Add(balancedCompact);
            if (ceilCompact.Values.Sum() <= 10)
                baseList.Add(ceilCompact);
            baseList.Add(unitCounts);
            if (includeSharedDouble && anchor >= 2.0 - 1e-6)
            {
                var sharedDouble = activePairs.ToDictionary(x => x.Pair, x =>
                    x.Pair.Recipe.IsExtractionRecipe
                        ? System.Math.Max(1, (int)System.Math.Floor(x.ContinuousCount * 2.0 / anchor + 1e-6))
                        : System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount * 2.0 / anchor - 1e-6)));
                if (sharedDouble.Values.Sum() <= 20 && sharedDouble.Values.Sum() < compactCounts.Values.Sum() * 2)
                    baseList.Add(sharedDouble);

                var sharedDoubleFull = activePairs.ToDictionary(x => x.Pair, x =>
                    System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount * 2.0 / anchor - 1e-6)));
                if (sharedDoubleFull.Values.Sum() <= 20 && sharedDoubleFull.Values.Sum() < ceilCompact.Values.Sum() * 2)
                    baseList.Add(sharedDoubleFull);
            }

            // Módulos 4x compartilhados: amortizam processadores rápidos em árvores binárias 1→4
            // (ex.: 1 processador alimentando 4 montadoras); o degrau floor/leve facilita o roteamento e
            // pode ser ampliado por TryAddElevatedSources até a saturação completa.
            if (includeSharedDouble && anchor >= 4.0 - 1e-6)
            {
                var sharedQuadLight = activePairs.ToDictionary(x => x.Pair, x =>
                    x.Pair.Recipe.IsExtractionRecipe
                        ? System.Math.Max(1, (int)System.Math.Floor(x.ContinuousCount / anchor + 1e-6) * 4)
                        : System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount * 4.0 / anchor - 1e-6)));
                if (sharedQuadLight.Values.Sum() <= 32 && sharedQuadLight.Values.Sum() < compactCounts.Values.Sum() * 4)
                    baseList.Add(sharedQuadLight);

                var sharedQuad = activePairs.ToDictionary(x => x.Pair, x =>
                    x.Pair.Recipe.IsExtractionRecipe
                        ? System.Math.Max(1, (int)System.Math.Floor(x.ContinuousCount * 4.0 / anchor + 1e-6))
                        : System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount * 4.0 / anchor - 1e-6)));
                if (sharedQuad.Values.Sum() <= 32 && sharedQuad.Values.Sum() < compactCounts.Values.Sum() * 4)
                    baseList.Add(sharedQuad);

                var sharedQuadFull = activePairs.ToDictionary(x => x.Pair, x =>
                    System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount * 4.0 / anchor - 1e-6)));
                if (sharedQuadFull.Values.Sum() <= 32 && sharedQuadFull.Values.Sum() < compactCounts.Values.Sum() * 4)
                    baseList.Add(sharedQuadFull);
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var counts in baseList)
        {
            if (seen.Add(BuildCountsKey(counts))) yield return counts;

            // Variações de portas trocadas para módulos compactos pequenos (<= 14 máquinas) — evita dobrar
            // o número de avaliações pesadas em módulos 2x/4x onde o reparo de conflitos já testa rotações.
            if (counts.Values.Sum() > 14) continue;
            var adjustedPorts = new Dictionary<RecipeMachinePair, int>(counts);
            foreach (var (pair, count) in counts)
            {
                var alternative = pairs.FirstOrDefault(other => other.MachineId == pair.MachineId &&
                    !counts.ContainsKey(other) && !adjustedPorts.ContainsKey(other) && SameThroughputRecipe(pair, other));
                if (alternative is null) continue;
                adjustedPorts.Remove(pair);
                adjustedPorts.Add(alternative, count);
            }
            if (seen.Add(BuildCountsKey(adjustedPorts))) yield return adjustedPorts;
        }
    }

    private static bool SameThroughputRecipe(RecipeMachinePair current, RecipeMachinePair other)
    {
        static bool SameQuantities(IReadOnlyDictionary<string, double> left, IReadOnlyDictionary<string, double> right) =>
            left.Count == right.Count && left.All(kv => right.TryGetValue(kv.Key, out var value) && value == kv.Value);

        return current.CyclesPerSec == other.CyclesPerSec &&
            current.Recipe.PreserveStacks == other.Recipe.PreserveStacks &&
            SameQuantities(current.Recipe.Inputs, other.Recipe.Inputs) &&
            SameQuantities(current.Recipe.Outputs, other.Recipe.Outputs) &&
            SameQuantities(current.Recipe.OperatingCosts, other.Recipe.OperatingCosts) &&
            SameQuantities(current.Recipe.OperatingOutputs, other.Recipe.OperatingOutputs) &&
            (!current.Recipe.InputPositions.SequenceEqual(other.Recipe.InputPositions) ||
             !current.Recipe.OutputPorts.SequenceEqual(other.Recipe.OutputPorts));
    }

    private EvaluatedCandidate RepeatRoutedModule(
        FactoryCatalog catalog, PlotProfitRequest request, BuildSpace buildSpace, GameRuleset ruleset,
        RoutingOptions options, List<RecipeMachinePair> pairs, EvaluatedCandidate unit,
        double profitBoundPerSecond, double buildableArea, double buildableVolume, ref int evaluatedCount)
    {
        var unitLayout = unit.Report.Layout!;
        var unitPlan = unit.Report.Production;
        var anchors = unitLayout.Space.FixedAnchors;
        // Cada cópia precisa vender separadamente, sem duplicar fontes externas ou âncoras fixas.
        if (unitPlan.RawMaterialRates.Count > 0 || anchors.Count == 0 ||
            anchors.Any(a => !a.IsAutoPlaced || a.Kind != FixedAnchorKind.SellZone) ||
            unitLayout.Placeables.Values.Any(p => p is not MachineInstance) ||
            unitLayout.Routes.Values.Any(r => r.TeleportCount > 0) ||
            unitLayout.ComputeUsedBoundingBox() is not { } bounds)
            return unit;

        var pairsByAllocation = pairs.ToDictionary(p => (p.RecipeId, p.MachineId));
        var unitCounts = unitPlan.Allocations.ToDictionary(a => pairsByAllocation[(a.RecipeId, a.MachineId)],
            a => a.RoundedMachines);
        int maxCopies = System.Math.Min(
            ComputeMaxAffordableAndFittingCopies(catalog, request, unitCounts, ruleset, buildableArea, buildableVolume),
            request.MaxModuleCopiesToSearch / unit.ModuleCopies);
        if (maxCopies < 2 || 2 * unit.NetProfitPerSecond > profitBoundPerSecond + 1e-6)
            return unit;

        var pieces = (options.TransportPieces ?? []).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var solid = unitLayout.EnumeratePlaceableOccupancy().Select(p => p.Key).ToHashSet();
        foreach (var anchor in anchors.Cast<IPlaceable>())
            solid.UnionWith(anchor.GetOccupiedWorldVoxels());
        var routeCells = unitLayout.Routes.Values.SelectMany(r => r.Cells).ToArray();
        var pieceInstances = routeCells.Where(c => c.PieceOrigin.HasValue && c.PieceHeading.HasValue && c.PieceId is not null)
            .DistinctBy(c => (c.PieceId, c.PieceOrigin, c.PieceHeading)).ToArray();
        foreach (var segment in pieceInstances)
            if (pieces.TryGetValue(segment.PieceId!, out var piece))
                solid.UnionWith(piece.ProjectSweptCells(segment.PieceOrigin!.Value, segment.PieceHeading!.Value));
        var footprint = new HashSet<GridCoord3D>(solid);
        footprint.UnionWith(unitLayout.EnumerateRouteOccupancy().Select(p => p.Key));

        var outputClearance = ComputeActiveOutputClearance(
            unitLayout, buildSpace, ruleset, pieces, solid, routeCells, pieceInstances, clipToBounds: false);

        var occupied = new HashSet<GridCoord3D>(footprint);
        var reserved = new HashSet<GridCoord3D>(outputClearance);
        var current = unitLayout;
        var junctions = unit.Report.Routing!.JunctionCells.ToList();
        var field = buildSpace.OverallBounds;
        int copies = 1;
        LayoutValidationReport? finalValidation = null;
        double infrastructureCost = unit.InfrastructureCost;
        double machineCost = unit.MachineCost;

        int maxYOff = (!ruleset.Is3D || ruleset is Voxel3DRuleset { RequireGroundOrSupport: true })
            ? 0
            : field.MaxExclusive.Y - bounds.MaxExclusive.Y;
        for (int y = field.Min.Y - bounds.Min.Y; y <= maxYOff && copies < maxCopies; y++)
        for (int x = field.Min.X - bounds.Min.X; x <= field.MaxExclusive.X - bounds.MaxExclusive.X && copies < maxCopies; x++)
        for (int z = field.Min.Z - bounds.Min.Z; z <= field.MaxExclusive.Z - bounds.MaxExclusive.Z && copies < maxCopies; z++)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            if ((copies + 1) * unit.NetProfitPerSecond > profitBoundPerSecond + 1e-6) break;

            var offset = new GridCoord3D(x, y, z);
            if (footprint.Any(cell => occupied.Contains(cell + offset) || reserved.Contains(cell + offset) ||
                !buildSpace.Contains(cell + offset)) || outputClearance.Any(cell => occupied.Contains(cell + offset)))
                continue;

            var layout = AddTranslatedModule(unitLayout, current, offset, copies + 1);
            evaluatedCount++;
            var validation = _validationPipeline.Validate(layout, options.TransportPieces, catalog);
            if (!validation.IsValid) continue;

            var quantities = unitPlan.RoundedMachinesByType.ToDictionary(p => p.Key, p => p.Value * (copies + 1),
                StringComparer.OrdinalIgnoreCase);
            var (_, nextMachineCost) = ComputePurchaseBreakdown(catalog, request, quantities);
            double nextInfrastructureCost = ComputeInfrastructureCost(catalog, request, layout, options);
            if (request.CashBudget is { } budget && nextMachineCost + nextInfrastructureCost > budget + 1e-6)
                continue;

            current = layout;
            finalValidation = validation;
            machineCost = nextMachineCost;
            infrastructureCost = nextInfrastructureCost;
            occupied.UnionWith(footprint.Select(cell => cell + offset));
            reserved.UnionWith(outputClearance.Select(cell => cell + offset));
            junctions.AddRange(unit.Report.Routing.JunctionCells.Select(cell => cell + offset));
            copies++;
        }

        if (ruleset.Is3D && copies < maxCopies)
        {
            int trials = 0;
            foreach (var tiles in PackRotatedModules(unitLayout, buildSpace, bounds, footprint,
                outputClearance, pieces, copies, maxCopies))
            {
                int count = tiles.Count;
                if (count <= copies || count * unit.NetProfitPerSecond > profitBoundPerSecond + 1e-6) continue;
                if (++trials > 12) break;

                var layout = new FactoryLayout(buildSpace.WithReplacedAnchors([]), ruleset, unitLayout.Physics);
                for (int i = 0; i < count; i++)
                {
                    var tile = tiles[i];
                    layout = AddTranslatedModule(unitLayout, layout, tile.Offset, i + 1, bounds, tile.Orientation.Turns);
                }

                evaluatedCount++;
                var validation = _validationPipeline.Validate(layout, options.TransportPieces, catalog);
                if (!validation.IsValid) continue;

                var quantities = unitPlan.RoundedMachinesByType.ToDictionary(p => p.Key, p => p.Value * count,
                    StringComparer.OrdinalIgnoreCase);
                var (_, nextMachineCost) = ComputePurchaseBreakdown(catalog, request, quantities);
                double nextInfrastructureCost = ComputeInfrastructureCost(catalog, request, layout, options);
                if (request.CashBudget is { } budget && nextMachineCost + nextInfrastructureCost > budget + 1e-6)
                    continue;

                current = layout;
                finalValidation = validation;
                machineCost = nextMachineCost;
                infrastructureCost = nextInfrastructureCost;
                junctions = tiles.SelectMany(t => unit.Report.Routing.JunctionCells.Select(cell =>
                    RotateModuleCell(cell, bounds, t.Orientation.Turns) + t.Offset)).ToList();
                copies = count;
                if (copies == maxCopies) break;
            }
        }

        if (finalValidation is null) return unit;

        var plan = ScaleModuleProduction(unitPlan, copies);
        var instances = current.Placeables.Values.Cast<MachineInstance>()
            .SelectMany(machine => machine.AssignedRecipeIds.Select(recipeId => (recipeId, machine)))
            .GroupBy(p => p.recipeId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<MachineInstance>)g.Select(p => p.machine).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var unitPlacement = unit.Report.Placement!;
        var placement = new PlacementResult(current, instances, [], unitPlacement.InitialCost * copies,
            unitPlacement.FinalCost * copies, unitPlacement.RefinementIterations,
            moduleTileCount: unitPlacement.ModuleTileCount * copies, moduleUnitBounds: bounds);
        var routing = new RoutingResult(unit.Report.Routing.NegotiationIterations, 0, current.Routes.Values.ToArray(), [], junctions);
        var report = new FullOptimizationReport(plan, placement, routing, finalValidation);
        OptimizationRunContext.Log($"MODULE_COPIES copies={copies} profit=${plan.NetProfitPerSecond * 60:N1}/min");
        return unit with
        {
            Report = report,
            SoldRates = new Dictionary<string, double>(plan.TargetRates, StringComparer.OrdinalIgnoreCase),
            NetProfitPerSecond = plan.NetProfitPerSecond,
            ModuleCopies = unit.ModuleCopies * copies,
            InfrastructureCost = infrastructureCost,
            MachineCost = machineCost
        };
    }

    private sealed record ModuleOrientation(int Turns, HashSet<GridCoord3D> Footprint, HashSet<GridCoord3D> Reserved);

    private readonly record struct ModuleTile(ModuleOrientation Orientation, GridCoord3D Offset);

    private static IEnumerable<List<ModuleTile>> PackRotatedModules(FactoryLayout unit, BuildSpace space, BoundingBox3D bounds,
        HashSet<GridCoord3D> footprint, HashSet<GridCoord3D> outputClearance,
        Dictionary<string, TransportPieceDef> pieces, int incumbentCopies, int maxCopies)
    {
        var headings = unit.Routes.Values.SelectMany(r => r.Cells)
            .Where(c => c.PieceId is not null && c.PieceHeading.HasValue)
            .Select(c => (Id: c.PieceId!, Heading: c.PieceHeading!.Value)).Distinct().ToArray();
        var orientations = Enumerable.Range(0, 4)
            .Where(turns => headings.All(c => !pieces.TryGetValue(c.Id, out var piece) ||
                piece.AllowedHeadings.Count == 0 || piece.AllowedHeadings.Contains(c.Heading.RotateClockwiseY(turns))))
            .Select(turns => new ModuleOrientation(turns,
                footprint.Select(c => RotateModuleCell(c, bounds, turns)).ToHashSet(),
                outputClearance.Select(c => RotateModuleCell(c, bounds, turns)).ToHashSet())).ToArray();
        var field = space.OverallBounds;
        if (orientations.Length == 0 || orientations.Length == 1 && bounds.Size.Y >= field.Size.Y)
            yield break;

        var tiles = new List<ModuleTile>();
        foreach (var orientation in orientations)
        {
            int minX = field.Min.X - orientation.Footprint.Min(c => c.X);
            int maxX = field.MaxExclusive.X - 1 - orientation.Footprint.Max(c => c.X);
            int minZ = field.Min.Z - orientation.Footprint.Min(c => c.Z);
            int maxZ = field.MaxExclusive.Z - 1 - orientation.Footprint.Max(c => c.Z);
            int minY = field.Min.Y - orientation.Footprint.Min(c => c.Y);
            int maxY = field.MaxExclusive.Y - 1 - orientation.Footprint.Max(c => c.Y);
            for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                for (int z = minZ; z <= maxZ; z++)
                {
                    var offset = new GridCoord3D(x, y, z);
                    if (orientation.Footprint.All(c => space.Contains(c + offset)))
                        tiles.Add(new ModuleTile(orientation, offset));
                }
            }
        }

        var conflicts = new Dictionary<(int First, int Second, GridCoord3D Offset), bool>();
        bool Overlaps(ModuleTile first, ModuleTile second)
        {
            var delta = second.Offset - first.Offset;
            var key = (first.Orientation.Turns, second.Orientation.Turns, delta);
            if (conflicts.TryGetValue(key, out bool overlap)) return overlap;
            overlap = second.Orientation.Footprint.Any(c => first.Orientation.Footprint.Contains(c + delta) ||
                first.Orientation.Reserved.Contains(c + delta)) ||
                second.Orientation.Reserved.Any(c => first.Orientation.Footprint.Contains(c + delta));
            conflicts[key] = overlap;
            return overlap;
        }

        // Em uma plot quase quadrada, quatro cantos com giros sucessivos podem intercalar módulos estreitos.
        if (maxCopies >= 4 && incumbentCopies < 4)
        {
            var tilesByTurn = tiles.ToLookup(t => (t.Orientation.Turns, t.Offset.Y));
            foreach (int y in tiles.Select(t => t.Offset.Y).Distinct())
            for (int start = 0; start < 4; start++)
            foreach (int turnStep in new[] { 1, -1 })
            {
                var fit = new List<ModuleTile>();
                for (int corner = 0; corner < 4; corner++)
                {
                    var options = tilesByTurn[(GridTransform.NormalizeQuarterTurns(start + corner * turnStep), y)];
                    if (!options.Any()) break;
                    var candidate = options.MinBy(t =>
                        (corner is 0 or 3 ? t.Offset.X : -t.Offset.X) +
                        (corner is 0 or 1 ? t.Offset.Z : -t.Offset.Z));
                    if (fit.Any(other => Overlaps(other, candidate))) break;
                    fit.Add(candidate);
                }
                if (fit.Count == 4) yield return fit;
            }
        }

        // Empacotamento deterministico em grade 3D por orientacao (Y -> X -> Z e Y -> Z -> X).
        foreach (var orientation in orientations)
        {
            var oTiles = tiles.Where(t => t.Orientation.Turns == orientation.Turns).ToArray();
            if (oTiles.Length <= incumbentCopies) continue;
            foreach (var ordered in new[]
            {
                oTiles.OrderBy(t => t.Offset.Y).ThenBy(t => t.Offset.X).ThenBy(t => t.Offset.Z).ToArray(),
                oTiles.OrderBy(t => t.Offset.Y).ThenBy(t => t.Offset.Z).ThenBy(t => t.Offset.X).ToArray()
            })
            {
                var fit = new List<ModuleTile>();
                for (int i = 0; i < ordered.Length && fit.Count < maxCopies; i++)
                {
                    var tile = ordered[i];
                    if (!fit.Any(other => Overlaps(other, tile))) fit.Add(tile);
                }
                if (fit.Count > incumbentCopies) yield return fit;
            }
        }

        // shortcut: amostra encaixes com ordens reproduzíveis; uma busca exata seria necessária para certificar o máximo.
        var random = new Random(42);
        for (int pass = 0; pass < 192; pass++)
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            var fit = new List<ModuleTile>();
            for (int i = 0; i < tiles.Count && fit.Count < maxCopies; i++)
            {
                int next = random.Next(i, tiles.Count);
                (tiles[i], tiles[next]) = (tiles[next], tiles[i]);
                var tile = tiles[i];
                if (!fit.Any(other => Overlaps(other, tile))) fit.Add(tile);
            }
            if (fit.Count > incumbentCopies) yield return fit;
        }
    }

    private static GridCoord3D RotateModuleCell(GridCoord3D cell, BoundingBox3D bounds, int turns) =>
        GridTransform.RotateLocalCoordY(cell - bounds.Min, bounds.Size, turns) + bounds.Min;

    private static FactoryLayout AddTranslatedModule(FactoryLayout unit, FactoryLayout current, GridCoord3D offset, int copy,
        BoundingBox3D? bounds = null, int quarterTurns = 0)
    {
        GridCoord3D Move(GridCoord3D cell) => (bounds is { } pivot ? RotateModuleCell(cell, pivot, quarterTurns) : cell) + offset;
        GridCoord3D MoveOrigin(BoundingBox3D box)
        {
            var a = Move(box.Min);
            var b = Move(box.MaxExclusive - GridCoord3D.One);
            return new GridCoord3D(System.Math.Min(a.X, b.X), a.Y, System.Math.Min(a.Z, b.Z));
        }
        Direction3D Rotate(Direction3D direction) => direction.RotateClockwiseY(quarterTurns);

        string suffix = $"-modulo-{copy}";
        var anchorIds = current.Space.FixedAnchors.Select(a => a.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (unit.Space.FixedAnchors.Any(anchor => anchorIds.Contains(anchor.InstanceId + suffix)))
            suffix += "-copia";
        var newAnchors = unit.Space.FixedAnchors.Select(anchor => anchor.WithIdentityAndPlacement(
            anchor.InstanceId + suffix, $"{anchor.DisplayName} ({copy})", MoveOrigin(anchor.Bounds),
            newRotationQuarterTurns: anchor.RotationQuarterTurns + quarterTurns));
        var layout = new FactoryLayout(current.Space.WithReplacedAnchors(current.Space.FixedAnchors.Concat(newAnchors)),
            current.Ruleset, current.Physics);
        foreach (var placed in current.Placeables.Values) layout.AddPlaceable(placed);
        foreach (var machine in unit.Placeables.Values.Cast<MachineInstance>())
            layout.AddPlaceable(new MachineInstance(machine.InstanceId + suffix, machine.Definition, MoveOrigin(machine.Bounds),
                machine.RotationQuarterTurns + quarterTurns, additionalRecipeIds: machine.AssignedRecipeIds));

        foreach (var route in current.Routes.Values) layout.SetRoute(route);
        foreach (var route in unit.Routes.Values)
        {
            var cells = route.Cells.Select(cell => cell with
            {
                Cell = Move(cell.Cell),
                IncomingDirection = Rotate(cell.IncomingDirection),
                OutgoingDirection = Rotate(cell.OutgoingDirection),
                PieceHeading = cell.PieceHeading is { } heading ? Rotate(heading) : null,
                PieceOrigin = cell.PieceOrigin is { } origin ? Move(origin) : null,
                PieceEntryCell = cell.PieceEntryCell is { } entry ? Move(entry) : null,
                PieceEntryDirection = cell.PieceEntryDirection is { } direction ? Rotate(direction) : null,
                PieceId = cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId is not null
                    ? cell.PieceId + suffix : cell.PieceId
            }).ToArray();
            layout.SetRoute(new TransportRoute(route.NetId + suffix, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                route.SourcePort with { WorldCell = Move(route.SourcePort.WorldCell), WorldFace = Rotate(route.SourcePort.WorldFace) },
                route.TargetPort with { WorldCell = Move(route.TargetPort.WorldCell), WorldFace = Rotate(route.TargetPort.WorldFace) },
                cells, route.TotalCost, route.IsDirectCoupling, route.CustomChannelId, route.PlacedObjectCount, route.Package));
        }
        return layout;
    }

    private static ProductionPlan ScaleModuleProduction(ProductionPlan unit, int copies)
    {
        Dictionary<string, double> ScaleRates(IReadOnlyDictionary<string, double> rates) =>
            rates.ToDictionary(p => p.Key, p => p.Value * copies, StringComparer.OrdinalIgnoreCase);
        ItemFlowRequirement ScaleFlow(ItemFlowRequirement flow) => flow with { RatePerSecond = flow.RatePerSecond * copies };

        var allocations = unit.Allocations.Select(a => a with
        {
            ExactMachines = a.ExactMachines * copies,
            RoundedMachines = a.RoundedMachines * copies,
            CyclesPerSecond = a.CyclesPerSecond * copies,
            PowerUsage = a.PowerUsage * copies,
            ExactFootprintArea = a.ExactFootprintArea * copies,
            InputRates = ScaleRates(a.InputRates),
            OutputRates = ScaleRates(a.OutputRates)
        }).ToArray();
        return new ProductionPlan(unit.Status, $"Produção de {copies} cópias do layout validado.", unit.SimplexIterations,
            allocations, ScaleRates(unit.ExactMachinesByType),
            unit.RoundedMachinesByType.ToDictionary(p => p.Key, p => p.Value * copies, StringComparer.OrdinalIgnoreCase),
            ScaleRates(unit.RawMaterialRates), ScaleRates(unit.SurplusRates), unit.FlowRequirements.Select(ScaleFlow).ToArray(),
            unit.TotalPower * copies, unit.TotalFootprintArea * copies, unit.NetProfitPerSecond * copies,
            unit.DependencyFlows.Select(ScaleFlow).ToArray(), ScaleRates(unit.TargetRates));
    }

    private static HashSet<GridCoord3D> ComputeActiveOutputClearance(
        FactoryLayout layout,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        Dictionary<string, TransportPieceDef> pieces,
        HashSet<GridCoord3D> solid,
        TransportCell[] routeCells,
        TransportCell[] pieceInstances,
        bool clipToBounds)
    {
        var clearance = new HashSet<GridCoord3D>();
        var field = buildSpace.OverallBounds;
        void AddCell(GridCoord3D cell)
        {
            if (!clipToBounds || field.Contains(cell))
                clearance.Add(cell);
        }

        void ReserveOutput(GridCoord3D cell, Direction3D direction, int? dropHeight)
        {
            var neighbor = cell.Step(direction);
            AddCell(neighbor);
            if (!ruleset.SupportsFreefall || direction == Direction3D.Up || solid.Contains(neighbor)) return;
            for (int dy = 1; dy <= System.Math.Min(field.Size.Y, dropHeight.GetValueOrDefault()); dy++)
            {
                var below = neighbor.Step(Direction3D.Down, dy);
                AddCell(below);
                if (solid.Contains(below)) break;
            }
        }

        var usedSourceKeys = layout.Routes.Values.Select(r => r.SourcePort.Key).ToHashSet();

        foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>())
        {
            var allPorts = machine.GetExternalPorts();
            if (machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible)
            {
                var ordered = TransportTopology.OrderMachineOutputs(layout, machine, allPorts).ToArray();
                if (ordered.Length > 0)
                {
                    int lastUsed = -1;
                    for (int i = 0; i < ordered.Length; i++)
                        if (usedSourceKeys.Contains(ordered[i].Key))
                            lastUsed = i;
                    int limit = lastUsed >= 0 ? lastUsed : ordered.Length - 1;
                    for (int i = 0; i <= limit; i++)
                        ReserveOutput(ordered[i].WorldCell, ordered[i].WorldFace, ordered[i].Definition.MaxDropSightHeight);
                    continue;
                }
            }
            foreach (var port in allPorts.Where(p => p.Definition.Direction != PortDirection.Input))
                ReserveOutput(port.WorldCell, port.WorldFace, port.Definition.MaxDropSightHeight);
        }

        foreach (var anchor in layout.Space.FixedAnchors)
            foreach (var port in anchor.GetExternalPorts().Where(p => p.Definition.Direction != PortDirection.Input))
                ReserveOutput(port.WorldCell, port.WorldFace, port.Definition.MaxDropSightHeight);

        var usedPieceOutputs = new Dictionary<(string Id, GridCoord3D Origin, Direction3D Heading), HashSet<int>>();
        foreach (var seg in routeCells)
        {
            if (seg.PieceId is null || !seg.PieceOrigin.HasValue || !seg.PieceHeading.HasValue || !seg.OutputIndex.HasValue)
                continue;
            var key = (seg.PieceId, seg.PieceOrigin.Value, seg.PieceHeading.Value);
            if (!usedPieceOutputs.TryGetValue(key, out var set))
            {
                set = new HashSet<int>();
                usedPieceOutputs[key] = set;
            }
            set.Add(seg.OutputIndex.Value);
        }

        foreach (var seg in pieceInstances)
        {
            if (seg.PieceId is not { } id || !pieces.TryGetValue(id, out var piece) || piece.Connections is not { } conn)
                continue;
            var origin = seg.PieceOrigin!.Value;
            var heading = seg.PieceHeading!.Value;

            if (conn.Distribution == OutputDistribution.FirstCompatible &&
                usedPieceOutputs.TryGetValue((id, origin, heading), out var usedIdx) && usedIdx.Count > 0)
            {
                var orderedIdx = TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray();
                int lastUsed = -1;
                for (int i = 0; i < orderedIdx.Length; i++)
                    if (usedIdx.Contains(orderedIdx[i]))
                        lastUsed = i;
                int limit = lastUsed >= 0 ? lastUsed : orderedIdx.Length - 1;
                for (int i = 0; i <= limit; i++)
                {
                    var output = conn.Outputs[orderedIdx[i]];
                    ReserveOutput(origin + TransportPieceDef.OrientOffset(output.ExitCell, heading),
                        TransportPieceDef.OrientFace(output.Face, heading), output.MaxDropSightHeight);
                }
            }
            else
            {
                foreach (var output in conn.Outputs)
                    ReserveOutput(origin + TransportPieceDef.OrientOffset(output.ExitCell, heading),
                        TransportPieceDef.OrientFace(output.Face, heading), output.MaxDropSightHeight);
            }
        }

        Direction3D[] sides = [Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West];
        foreach (var seg in routeCells.Where(c => c.Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc))
            foreach (var side in sides)
                AddCell(seg.Cell.Step(side));

        return clearance;
    }
}
