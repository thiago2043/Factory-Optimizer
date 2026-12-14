using System.Globalization;
using System.Text;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Application;

/// <summary>
/// Gera uma copia textual compacta e estruturada da fabrica (plot, regras, maquinas,
/// pecas de transporte, mapas 2D por andar Y e diagnosticos) pronta para colar e analisar.
/// </summary>
public static class FactorySnapshotExporter
{
    public static string Export(
        FactoryLayout? layout,
        FullOptimizationReport? report = null,
        PhysicsConfig? physicsOverride = null,
        IReadOnlyList<string>? profitTrace = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var effectiveLayout = layout ?? report?.Layout;
        var physics = physicsOverride ?? effectiveLayout?.Physics ?? PhysicsConfig.Default;

        sb.AppendLine("=== FACTORY SNAPSHOT ===");

        if (effectiveLayout is not null)
        {
            var area = effectiveLayout.BuildArea;
            sb.AppendLine($"PLOT: {area.Size.X}x{area.Size.Y}x{area.Size.Z} (min={area.Min} maxExcl={area.MaxExclusive}) | Ruleset={effectiveLayout.Ruleset.GetType().Name} (3D={effectiveLayout.Ruleset.Is3D}, Freefall={effectiveLayout.Ruleset.SupportsFreefall})");
        }
        else
        {
            sb.AppendLine("PLOT: (nenhum layout ativo gerado ainda)");
        }

        sb.AppendLine($"PHYSICS: DirectCoupling={physics.AllowDirectCoupling}, MixedLine={physics.AllowMixedItemsOnLine}, BackboardFreefall={physics.AllowBackboardFreefall}, Ballistic={physics.EnableBallisticArcs}, MaxBeltRate={FormatNum(physics.MaxBeltRatePerSecond, inv)}");

        var rules = physics.FactoryRules ?? Array.Empty<FactoryRule>();
        if (rules.Count > 0)
        {
            sb.AppendLine($"RULES ({rules.Count}):");
            foreach (var r in rules)
            {
                string heads = r.Headings is { Count: > 0 } ? $" headings=[{string.Join(",", r.Headings)}]" : "";
                string rel = r.Condition == FactoryRuleCondition.RelativeElement
                    ? $" rel={r.RelativeCell} neighbor='{r.NeighborId}' whenPresent={r.WhenPresent}"
                    : "";
                sb.AppendLine($"  - {r.Effect} | subject='{r.SubjectId}' | cond={r.Condition}{rel}{heads}");
            }
        }
        else
        {
            sb.AppendLine("RULES: (nenhuma)");
        }

        if (report is not null)
        {
            sb.AppendLine($"STATUS: FullyValid={report.IsFullyValid} | ProdOpt={report.Production.IsMathematicallyOptimal} | AllPlaced={report.Placement?.AllPlaced} (unp={report.Placement?.UnplacedMachines.Count ?? 0}) | AllRouted={report.Routing?.AllRouted} (fail={report.Routing?.FailedNetIds.Count ?? 0}, conf={report.Routing?.RemainingConflicts ?? 0}) | ValOk={report.Validation?.IsValid}");

            if (report.Production.Allocations.Count > 0)
            {
                sb.AppendLine("PRODUCTION:");
                foreach (var a in report.Production.Allocations)
                {
                    var outs = string.Join(", ", a.OutputRates.Select(kv => $"{kv.Key}={kv.Value.ToString("0.###", inv)}/s"));
                    sb.AppendLine($"  - {a.RecipeId} [{a.MachineId}]: exact={a.ExactMachines.ToString("0.###", inv)} rounded={a.RoundedMachines} -> {outs}");
                }
            }

            if (report.Placement is { UnplacedMachines.Count: > 0 })
            {
                sb.AppendLine($"UNPLACED ({report.Placement.UnplacedMachines.Count}):");
                foreach (var g in report.Placement.UnplacedMachines.GroupBy(u => (u.MachineId, u.RecipeId, u.Reason)))
                    sb.AppendLine($"  - {g.Count()}x {g.Key.MachineId} ({g.Key.RecipeId}): {g.Key.Reason}");
            }

            if (report.UnpairedFlowNotes.Count > 0)
            {
                sb.AppendLine("UNPAIRED_NOTES:");
                foreach (var note in report.UnpairedFlowNotes)
                    sb.AppendLine($"  - {note}");
            }
        }

        if (effectiveLayout is not null)
        {
            var machines = effectiveLayout.Placeables.Values.OfType<MachineInstance>().ToList();
            var routes = report?.Routing?.Routes ?? effectiveLayout.Routes.Values.ToList();

            // Contagem de pecas fisicas unicas de transporte
            var uniquePieces = routes
                .SelectMany(r => r.Cells)
                .Where(c => !string.IsNullOrEmpty(c.PieceId) && c.Kind != TransportSegmentKind.MachineBypass)
                .Select(c => (PieceId: c.PieceId!, Origin: c.PieceOrigin ?? c.Cell, Heading: c.PieceHeading))
                .Distinct()
                .GroupBy(x => x.PieceId, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int directRoutes = routes.Count(r => r.IsDirectCoupling);
            sb.AppendLine($"TOTALS: Machines={machines.Count} | Anchors={effectiveLayout.Space.FixedAnchors.Count} | Routes={routes.Count} (direct={directRoutes}) | TransportPieces={uniquePieces.Sum(g => g.Count())} [{string.Join(", ", uniquePieces.Select(g => $"{g.Key}:{g.Count()}"))}]");

            // Lista compacta de maquinas (agrupa por tipo + Y + X + rotacao quando houver muitas copias)
            sb.AppendLine("MACHINES:");
            foreach (var typeGroup in machines.GroupBy(m => m.Definition.Id, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
            {
                var sample = typeGroup.First();
                sb.AppendLine($"  * {typeGroup.Key} ({sample.Definition.Size.X}x{sample.Definition.Size.Y}x{sample.Definition.Size.Z}) x{typeGroup.Count()}:");
                if (typeGroup.Count() > 6)
                {
                    foreach (var col in typeGroup
                        .GroupBy(m => (m.Origin.Y, m.Origin.X, m.RotationQuarterTurns))
                        .OrderBy(g => g.Key.Y).ThenBy(g => g.Key.X).ThenBy(g => g.Key.RotationQuarterTurns))
                    {
                        var zs = string.Join(",", col.Select(m => m.Origin.Z).OrderBy(z => z));
                        sb.AppendLine($"      Y={col.Key.Y} X={col.Key.X} rot={col.Key.RotationQuarterTurns * 90}deg -> Z=[{zs}] ({col.Count()}x)");
                    }
                }
                else
                {
                    foreach (var m in typeGroup.OrderBy(m => m.Origin.Y).ThenBy(m => m.Origin.Z).ThenBy(m => m.Origin.X))
                    {
                        string recipes = m.AssignedRecipeIds.Count > 0 ? string.Join("+", m.AssignedRecipeIds) : (m.AssignedRecipeId ?? "-");
                        sb.AppendLine($"      {m.InstanceId} @ {m.Origin} rot={m.RotationQuarterTurns * 90}deg bounds={m.Bounds.Min}..{m.Bounds.MaxExclusive} recipes=[{recipes}]");
                    }
                }
            }

            if (effectiveLayout.Space.FixedAnchors.Count > 0)
            {
                sb.AppendLine("ANCHORS:");
                foreach (var a in effectiveLayout.Space.FixedAnchors)
                    sb.AppendLine($"  - {a.InstanceId} ({a.Kind}) @ {a.Origin} rot={a.RotationQuarterTurns * 90}deg bounds={a.Bounds.Min}..{a.Bounds.MaxExclusive}");
            }

            AppendLayerMaps(sb, effectiveLayout, machines, routes);
        }

        // Diagnosticos de validacao, roteamento e lucro
        if (report?.Validation is { Errors.Count: > 0 })
        {
            sb.AppendLine($"VALIDATION_ERRORS ({report.Validation.Errors.Count}):");
            foreach (var e in report.Validation.Errors.Take(15))
                sb.AppendLine($"  - {e.Code} @ {e.Location}: {e.Message}");
        }

        var netDiag = PathFinder3DRouter.LastNetDiagnostics;
        if (report?.Routing is { FailedNetIds.Count: > 0 })
        {
            sb.AppendLine($"FAILED_NETS ({report.Routing.FailedNetIds.Count}):");
            foreach (var id in report.Routing.FailedNetIds.Take(15))
                sb.AppendLine($"  - {id}: {netDiag.GetValueOrDefault(id, "NO_DIAG")}");
        }

        if (report?.Routing is { RemainingConflicts: > 0 })
        {
            var conflictEntries = netDiag.Where(kv => kv.Key.StartsWith("CONFLICT@")).Take(15).ToList();
            sb.AppendLine($"CONFLICTS ({report.Routing.RemainingConflicts}):");
            foreach (var kv in conflictEntries)
                sb.AppendLine($"  - {kv.Key}: {kv.Value}");
        }

        var trace = profitTrace ?? PlotProfitOptimizer.LastDiagnosticTrace;
        if (trace.Count > 0)
        {
            sb.AppendLine($"PROFIT_TRACE ({trace.Count}):");
            foreach (var line in trace.Take(15))
                sb.AppendLine($"  - {line}");
        }

        sb.AppendLine("=== END SNAPSHOT ===");
        return sb.ToString();
    }

    private static void AppendLayerMaps(
        StringBuilder sb,
        FactoryLayout layout,
        List<MachineInstance> machines,
        IReadOnlyList<TransportRoute> routes)
    {
        var area = layout.BuildArea;
        if (area.Size.X > 64 || area.Size.Z > 64)
        {
            sb.AppendLine("LAYER_MAPS: (omitido porque a plot excede 64x64)");
            return;
        }

        // Atribui uma letra unica por tipo de maquina
        var machineTypes = machines
            .Select(m => m.Definition.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var symbolByType = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase);
        var usedSymbols = new HashSet<char> { '.', '#', 'S', 'I', 'b', 'v' };
        foreach (var typeId in machineTypes)
        {
            char chosen = char.ToUpperInvariant(typeId.FirstOrDefault(char.IsLetterOrDigit));
            if (chosen == '\0' || usedSymbols.Contains(chosen))
            {
                for (char c = 'A'; c <= 'Z'; c++)
                    if (!usedSymbols.Contains(c)) { chosen = c; break; }
            }
            usedSymbols.Add(chosen);
            symbolByType[typeId] = chosen;
        }

        // Seleciona os andares Y relevantes (Y inicial de cada maquina/ancora + Y com transporte)
        var interestingLayers = new SortedSet<int> { area.Min.Y };
        foreach (var m in machines) interestingLayers.Add(m.Origin.Y);
        foreach (var a in layout.Space.FixedAnchors) interestingLayers.Add(a.Origin.Y);
        foreach (var c in routes.SelectMany(r => r.Cells).Where(c => c.Kind != TransportSegmentKind.FreefallDrop))
            interestingLayers.Add(c.Cell.Y);

        var legendParts = symbolByType.Select(kv => $"{kv.Value}={kv.Key}")
            .Concat(["S=SellZone", "I=InputSource", "b=Transporte", "v=QuedaLivre", ".=Livre"]);
        sb.AppendLine($"LAYER_MAPS (legenda: {string.Join(", ", legendParts)}):");

        foreach (int y in interestingLayers.Take(8))
        {
            var grid = new char[area.Size.Z, area.Size.X];
            for (int z = 0; z < area.Size.Z; z++)
                for (int x = 0; x < area.Size.X; x++)
                    grid[z, x] = layout.Space.Contains(new GridCoord3D(area.Min.X + x, y, area.Min.Z + z)) ? '.' : '#';

            foreach (var r in routes)
            {
                foreach (var c in r.Cells)
                {
                    if (c.Cell.Y != y) continue;
                    int gx = c.Cell.X - area.Min.X;
                    int gz = c.Cell.Z - area.Min.Z;
                    if (gx < 0 || gx >= area.Size.X || gz < 0 || gz >= area.Size.Z) continue;
                    char sym = c.Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc ? 'v' : 'b';
                    if (grid[gz, gx] == '.' || sym == 'b') grid[gz, gx] = sym;
                }
            }

            foreach (var a in layout.Space.FixedAnchors)
            {
                if (y < a.Bounds.Min.Y || y >= a.Bounds.MaxExclusive.Y) continue;
                char sym = a.Kind == FixedAnchorKind.SellZone ? 'S' : 'I';
                for (int z = a.Bounds.Min.Z; z < a.Bounds.MaxExclusive.Z; z++)
                    for (int x = a.Bounds.Min.X; x < a.Bounds.MaxExclusive.X; x++)
                        grid[z - area.Min.Z, x - area.Min.X] = sym;
            }

            foreach (var m in machines)
            {
                if (y < m.Bounds.Min.Y || y >= m.Bounds.MaxExclusive.Y) continue;
                char sym = symbolByType[m.Definition.Id];
                foreach (var v in m.GetOccupiedWorldVoxels())
                {
                    if (v.Y != y) continue;
                    int gx = v.X - area.Min.X;
                    int gz = v.Z - area.Min.Z;
                    if (gx >= 0 && gx < area.Size.X && gz >= 0 && gz < area.Size.Z)
                        grid[gz, gx] = sym;
                }
            }

            int occupied = 0;
            for (int z = 0; z < area.Size.Z; z++)
                for (int x = 0; x < area.Size.X; x++)
                    if (grid[z, x] != '.' && grid[z, x] != '#') occupied++;

            double pct = area.FootprintArea > 0 ? (occupied * 100.0 / area.FootprintArea) : 0.0;
            sb.AppendLine($"  -- Y={y} (ocupacao={occupied}/{area.FootprintArea} = {pct:0.0}%) --");

            // Cabecalho de colunas X (dezenas/unidades)
            var hdr = new StringBuilder("     ");
            for (int x = 0; x < area.Size.X; x++) hdr.Append(((area.Min.X + x) % 10));
            sb.AppendLine(hdr.ToString());

            for (int z = 0; z < area.Size.Z; z++)
            {
                sb.Append($"  {(area.Min.Z + z),2}|");
                for (int x = 0; x < area.Size.X; x++)
                    sb.Append(grid[z, x]);
                sb.AppendLine();
            }
        }
    }

    private static string FormatNum(double value, CultureInfo inv) =>
        double.IsInfinity(value) ? "inf" : value.ToString("0.###", inv);
}