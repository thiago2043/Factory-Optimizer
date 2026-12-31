using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Math;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Optimization;

/// <summary>Contrato (Strategy) para otimização inversa: encher a plot maximizando lucro/min.</summary>
public interface IPlotProfitOptimizer
{
    PlotProfitReport OptimizeForMaxProfit(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null,
        PhysicsConfig? physicsConfig = null,
        FactoryLayout? existingLayout = null);
}

/// <summary>
/// Otimizador de Máximo Lucro/min sob restrições de Plot (2D/3D), Inventário e Orçamento:
/// 1) Resolve um LP exato (Simplex) para obter o teto superior de lucro/min e a mistura ótima de receitas;
/// 2) Extrai o módulo inteiro irredutível e executa Busca Binária em O(log K) sobre cópias físicas válidas
///    (empacotadas + roteadas + validadas);
/// 3) Compara também com o arredondamento inteiro direto do LP para inventários assimétricos;
/// 4) Calcula lucro real por LP de vazão, compras necessárias, payback e recomendação do próximo upgrade.
/// </summary>
public sealed partial class PlotProfitOptimizer : IPlotProfitOptimizer
{
    private const double Eps = 1e-7;
    private bool _probePlacementOnly;
    private bool _lastProbeAllPlaced;
    private double _lastBudgetRejectedInfraCost;
    private double _lastBudgetRejectedOverrun;
    private string? _lastRejectReason;
    private static readonly AsyncLocal<List<string>?> LastTraceStore = new();
    private static volatile IReadOnlyList<string> _lastGlobalTrace = Array.Empty<string>();
    public static volatile string? LastFailedRoutingSnapshot;
    public static IReadOnlyList<string> LastDiagnosticTrace =>
        LastTraceStore.Value ?? _lastGlobalTrace;

    private readonly ILinearProgramSolver _lpSolver;
    private readonly IPlacementSolver _placementSolver;
    private readonly IRoutingSolver _routingSolver;
    private readonly LayoutValidationPipeline _validationPipeline;

    private sealed record RecipeMachinePair(string RecipeId, string MachineId, RecipeDef Recipe, MachineDef Machine, double CyclesPerSec);

    private sealed record EvaluatedCandidate(
        FullOptimizationReport Report,
        Dictionary<string, double> SoldRates,
        Dictionary<string, double> MachineUtilization,
        double NetProfitPerSecond,
        int ModuleCopies,
        double InfrastructureCost = 0,
        double MachineCost = 0,
        IReadOnlyList<ActiveMachineMinimum>? VerifiedActiveMachines = null)
    {
        public double TotalCost => InfrastructureCost + MachineCost;

        public bool IsBetterThan(EvaluatedCandidate? other)
        {
            if (other is null || NetProfitPerSecond > other.NetProfitPerSecond + 1e-6)
                return true;
            if (NetProfitPerSecond < other.NetProfitPerSecond - 1e-6)
                return false;
            if (Report.Layout is { } layout && other.Report.Layout is { } otherLayout &&
                layout.Routes.Values.Any(r => r.IsSidePickup) && otherLayout.Routes.Values.Any(r => r.IsSidePickup))
            {
                // A projeção no terreno conta cada coluna ocupada uma vez, inclusive nos andares.
                var footprint = MeasureFootprint(layout);
                var otherFootprint = MeasureFootprint(otherLayout);
                int spaceComparison = footprint.CompareTo(otherFootprint);
                if (spaceComparison != 0) return spaceComparison < 0;
            }
            if (System.Math.Abs(TotalCost - other.TotalCost) > 1e-6)
                return TotalCost < other.TotalCost;
            return Report.Layout!.Placeables.Count < other.Report.Layout!.Placeables.Count;
        }

        private static (int Area, int Cells) MeasureFootprint(FactoryLayout layout)
        {
            var cells = layout.EnumeratePlaceableOccupancy().Select(entry => entry.Key)
                .Concat(layout.EnumerateRouteOccupancy().Select(entry => entry.Key))
                .Concat(layout.Space.FixedAnchors.SelectMany(anchor => ((IPlaceable)anchor).GetOccupiedWorldVoxels()))
                .ToHashSet();
            return (cells.Select(cell => (cell.X, cell.Z)).Distinct().Count(), cells.Count);
        }
    }

    private sealed record PhysicalSearchResult(
        EvaluatedCandidate? BestCandidate,
        int Trials,
        IReadOnlyList<UpgradeRecommendation> Upgrades);

    public PlotProfitOptimizer(
        ILinearProgramSolver? lpSolver = null,
        IPlacementSolver? placementSolver = null,
        IRoutingSolver? routingSolver = null,
        LayoutValidationPipeline? validationPipeline = null)
    {
        _lpSolver = lpSolver ?? new TwoPhaseSimplexSolver();
        _placementSolver = placementSolver ?? new TopologicalPackingPlacer();
        _routingSolver = routingSolver ?? new PathFinder3DRouter();
        _validationPipeline = validationPipeline ?? LayoutValidationPipeline.CreateDefault();
    }

    public PlotProfitReport OptimizeForMaxProfit(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions? placementOptions = null,
        RoutingOptions? routingOptions = null,
        PhysicsConfig? physicsConfig = null,
        FactoryLayout? existingLayout = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(buildSpace);
        ArgumentNullException.ThrowIfNull(ruleset);
        if (request.FocusItemId is { } itemId && !catalog.Items.ContainsKey(itemId))
            return new PlotProfitReport(false, $"Cadastre o item escolhido para venda: {itemId}.");

OptimizationRunContext.ThrowIfCancellationRequested();
        OptimizationRunContext.SetPhase("Resolvendo LP inicial (Simplex)...");
        OptimizationRunContext.Log($"PROFIT_START focus={request.FocusItemId ?? "(livre)"} budget={(request.CashBudget.HasValue ? request.CashBudget.Value.ToString("G") : "inf")} invOnly={request.InventoryOnly}");
        var (buildableArea, buildableVolume) = ComputeBuildableCapacity(buildSpace, ruleset);
        if (buildableArea <= 0 || buildableVolume <= 0)
            return new PlotProfitReport(false, "A plot não possui células construíveis disponíveis.");

        var minimums = request.MinimumActiveMachines;
        bool hasMinimum = minimums.Count > 0;
        string requiredCount = string.Join(", ", minimums.Select(entry => $"{entry.Count} × {entry.MachineId}"));
        string minimumFailure = $"A busca ainda não verificou a produção de todas as máquinas exigidas ({requiredCount}).";
        foreach (var minimum in minimums)
        {
            if (!catalog.Machines.TryGetValue(minimum.MachineId, out var machine))
                return new PlotProfitReport(false, $"Cadastre a máquina exigida: {minimum.MachineId}.");
            if (machine.MaxCountPerPlot < minimum.Count || request.MaxTotalMachines < minimum.Count ||
                (request.InventoryOnly && request.MachineInventory.GetValueOrDefault(machine.Id) < minimum.Count))
                return new PlotProfitReport(false, $"Os limites atuais impedem {minimum.Count} unidades de {machine.DisplayName}.");
        }

        // 1. Coleta pares (Receita, Máquina) elegíveis
        var recipeFilter = FactoryRuleEvaluator.RecipeFilter(catalog, request.RecipeFilter, ruleset, physicsConfig);
        var pairs = CollectEligiblePairs(catalog, request, recipeFilter, physicsConfig?.MaxBeltRatePerSecond ?? double.PositiveInfinity);
        if (pairs.Count == 0)
            return new PlotProfitReport(false, "Nenhuma receita/máquina elegível encontrada no catálogo.");

        // 2. Resolve o LP Global de Lucro sob Inventário + Orçamento + Espaço -> Teto Superior Exato (UB)
        var upperBoundResult = SolveGlobalProfitUpperBoundLp(catalog, request, pairs, buildSpace, ruleset, buildableArea, buildableVolume);
        if (!upperBoundResult.Success || upperBoundResult.ProfitPerSecond <= Eps || upperBoundResult.ContinuousCounts.Count == 0)
        {
            var reason = request.InventoryOnly && request.MachineInventory.Count == 0
                ? "Modo 'Só Inventário' ativo, mas nenhuma máquina foi informada no inventário."
                : "Nenhuma combinação lucrativa viável dentro do inventário, orçamento e espaço informados.";
            return new PlotProfitReport(false, reason);
        }

        double lpUpperBoundPerMin = upperBoundResult.ProfitPerSecond * 60.0;
        var pOpt = (placementOptions ?? new PlacementOptions { UseRepeatableModules = true }) with
        {
            AllowDirectCoupling = routingOptions?.AllowDirectCoupling ?? physicsConfig?.AllowDirectCoupling ?? true
        };
        var rOpt = routingOptions ?? RoutingOptions.FromPhysics(physicsConfig ?? PhysicsConfig.Default);
        rOpt = rOpt with
        {
            TransportPieces = rOpt.TransportPieces ?? catalog.TransportPieces.Values.ToList(),
            ChannelCatalog = rOpt.ChannelCatalog ?? catalog.Channels
        };
        var effectivePhysics = physicsConfig ?? PhysicsConfig.Default with
        {
            AllowMixedItemsOnLine = rOpt.AllowMixedItemsOnLine, MaxBeltRatePerSecond = rOpt.MaxChannelRatePerCell,
            BeltSpeedCellsPerSecond = rOpt.BeltSpeedCellsPerSecond, AllowDirectCoupling = rOpt.AllowDirectCoupling,
            EnableBallisticArcs = rOpt.EnableBallisticArcs, AllowBackboardFreefall = rOpt.AllowBackboardFreefall,
            MaxBallisticDropCells = rOpt.MaxBallisticDropCells
        };
        var trace = InResidualPass.Value && LastTraceStore.Value is { } existingTrace
            ? existingTrace
            : new List<string>();
        LastTraceStore.Value = trace;
        _lastGlobalTrace = trace;
        if (!InResidualPass.Value) LastFailedRoutingSnapshot = null;

        // Quando a solução LP pede >= 2 máquinas em alguma etapa de processamento E o catálogo exige
        // divisores RoundRobin (sem splitter de 1 célula), executa primeiro a busca modular compacta
        // (tiling + fontes elevadas) para obter rapidamente um incumbent forte e podar candidatos fracos.
        bool hasFanoutBottleneck = upperBoundResult.ContinuousCounts.Any(kv =>
            !pairs[kv.Key].Recipe.IsExtractionRecipe && kv.Value >= 2.0 - 1e-6);
        bool requiresRoundRobinFanout = hasFanoutBottleneck && rOpt.TransportPieces is { Count: > 0 } rPieces &&
            upperBoundResult.ContinuousCounts.Any(kv =>
            {
                var pair = pairs[kv.Key];
                if (pair.Recipe.IsExtractionRecipe || kv.Value < 1.0 - 1e-6) return false;
                return pair.Recipe.Outputs.Keys.Any(outItem =>
                {
                    string chId = catalog.Items.TryGetValue(outItem, out var itemDef)
                        ? itemDef.ChannelId
                        : FlowChannel.Solid.ToString().ToLowerInvariant();
                    return RoundRobinFanoutGuide.DetectRequiredRoundRobinArity(rPieces, chId) >= 2;
                });
            });
        bool canRunModularFirst = !InResidualPass.Value && pOpt.UseRepeatableModules && requiresRoundRobinFanout &&
            !request.InventoryOnly && buildSpace.FixedAnchors.Count > 0 &&
            buildSpace.FixedAnchors.All(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone);

        EvaluatedCandidate? meetingMinimum = null;
        bool canUseSidePickups = hasMinimum && rOpt.TransportPieces.Any(p => p.TakeUnitsPerVolume > 0);
        var measuredLayouts = new HashSet<FactoryLayout>();
        Action<EvaluatedCandidate>? observeMinimum = !hasMinimum ? null : candidate =>
        {
            if (candidate.Report is { Placement.AllPlaced: true, Layout: { } layout } &&
                (candidate.Report.IsFullyValid || canUseSidePickups) &&
                candidate.NetProfitPerSecond >= (meetingMinimum?.NetProfitPerSecond ?? 0) - Eps)
                CheckMinimum(layout, candidate.ModuleCopies, candidate.Report.Routing?.FailedNetIds);
        };

        void CheckMinimum(FactoryLayout layout, int moduleCopies, IReadOnlyList<string>? failedRoutes = null)
        {
            if (!hasMinimum || minimums.Any(rule => layout.Placeables.Values.OfType<MachineInstance>()
                    .Count(machine => machine.Definition.Id == rule.MachineId) < rule.Count) || !measuredLayouts.Add(layout))
                return;
            var verified = EvaluateMachineMinimum(catalog, request, pairs, layout, rOpt, minimums, moduleCopies);
            if (verified is not null && verified.IsBetterThan(meetingMinimum))
                meetingMinimum = verified;

            // Complete as posições ainda sem alimentação sem modificar a planta que o usuário abriu.
            if (!canUseSidePickups) return;
            var connected = new FactoryLayout(layout.Space, layout.Ruleset, layout.Physics);
            foreach (var placeable in layout.Placeables.Values) connected.AddPlaceable(placeable);
            foreach (var route in layout.Routes.Values)
                if (failedRoutes?.Contains(route.NetId) != true) connected.SetRoute(route);
            if (SidePickupPlanner.Connect(connected, catalog, rOpt.TransportPieces) == 0) return;
            measuredLayouts.Add(connected);
            var withPickups = EvaluateMachineMinimum(catalog, request, pairs, connected, rOpt, minimums, moduleCopies);
            if (withPickups is not null && withPickups.IsBetterThan(meetingMinimum))
                meetingMinimum = withPickups;
        }

        int evaluatedCount = 0;
        if (hasMinimum)
        {
            if (existingLayout is not null && existingLayout.Space.AllowedRegions.SequenceEqual(buildSpace.AllowedRegions) &&
                existingLayout.Space.BlockedRegions.SequenceEqual(buildSpace.BlockedRegions) &&
                existingLayout.Space.FixedAnchors.SequenceEqual(buildSpace.FixedAnchors) &&
                existingLayout.Space.Platforms.SequenceEqual(buildSpace.Platforms) && existingLayout.Ruleset == ruleset &&
                existingLayout.Physics == effectivePhysics)
            {
                // A planta aberta constitui uma unidade mesmo quando ainda não foi replicada.
                CheckMinimum(existingLayout, moduleCopies: 1);
                evaluatedCount++;
            }

            var batch = BuildMachineMinimumTrials(catalog, request, pairs, upperBoundResult.ContinuousCounts, rOpt,
                ruleset, buildableArea, buildableVolume, minimums);
            var openPlacement = WithOpenCorridors(pOpt);
            var minimumRouting = rOpt with { AllowIntermediateRoutingLayers = true };
            if (canUseSidePickups && meetingMinimum is null && !InResidualPass.Value)
            {
                var minBusReq = request.FocusItemId is not null
                    ? request
                    : (upperBoundResult.SoldItems.Length == 1 ? request.WithFocus(upperBoundResult.SoldItems[0]) : request);
                var busMin = TryEvaluateSidePickupBus(
                    catalog, minBusReq, pairs, upperBoundResult.ContinuousCounts, upperBoundResult.SoldItems,
                    buildSpace, ruleset, pOpt, rOpt, effectivePhysics, 0.0, ref evaluatedCount);
                if (busMin is not null && busMin.IsBetterThan(meetingMinimum))
                    meetingMinimum = busMin;
            }
            if (canUseSidePickups && meetingMinimum is null && batch.Count > 0)
            {
                int smallest = batch.Min(trial => trial.Counts.Values.Sum());
                var shared = batch.Where(trial => trial.Counts.Values.Sum() == smallest &&
                    trial.Counts.Keys.Any(pair => pair.Recipe.InputPositions.Count > 0))
                    .DistinctBy(trial => string.Join("|", trial.Counts
                        .GroupBy(kv => kv.Key.MachineId, StringComparer.OrdinalIgnoreCase)
                        .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(g => $"{g.Key}:{g.Sum(x => x.Value)}")))
                    .ToList();
                evaluatedCount += shared.Count;
                foreach (var trial in EvaluateCountsBatchParallel(shared, catalog, request, buildSpace, ruleset, openPlacement,
                    minimumRouting, effectivePhysics, OptimizationRunContext.Current, sidePickupsOnly: true))
                    if (trial.Candidate is { } connected && connected.IsBetterThan(meetingMinimum))
                        meetingMinimum = connected;
            }
            if (meetingMinimum is null)
            {
                evaluatedCount += batch.Count;
                var trials = EvaluateCountsBatchParallel(batch, catalog, request, buildSpace, ruleset, openPlacement,
                    minimumRouting, effectivePhysics, OptimizationRunContext.Current);
                foreach (var trial in trials)
                    if (trial.Candidate is { } candidate) observeMinimum!(candidate);

                // O corredor preferencial pode impedir o encaixe antes que o roteador verifique os vãos reais.
                if (openPlacement.CorridorSpacing > pOpt.CorridorSpacing)
                {
                    var compact = batch.Where((_, i) => trials[i].Candidate?.Report.Placement is { AllPlaced: false }).ToList();
                    evaluatedCount += compact.Count;
                    foreach (var trial in EvaluateCountsBatchParallel(compact, catalog, request, buildSpace, ruleset,
                        openPlacement with { CorridorSpacing = pOpt.CorridorSpacing }, minimumRouting, effectivePhysics,
                        OptimizationRunContext.Current))
                        if (trial.Candidate is { } candidate) observeMinimum!(candidate);
                }
            }
        }

        var alternatives = new List<(PlotProfitRequest Request, (bool Success, double ProfitPerSecond, Dictionary<int, double> ContinuousCounts, string[] SoldItems) Bound)>();
        bool verifiedSidePickupMinimum = hasMinimum && meetingMinimum is not null &&
            meetingMinimum.Report.Layout?.Routes.Values.Any(r => r.IsSidePickup) == true;
        if (request.FocusItemId is null && !verifiedSidePickupMinimum &&
            upperBoundResult.ProfitPerSecond > (meetingMinimum?.NetProfitPerSecond ?? 0.0) + 1e-6)
        {
            // A mistura ideal do LP pode precisar de ligações impossíveis no mapa.
            // Busca também cadeias de venda alternativas e compara apenas layouts físicos válidos.
            var outputTokens = pairs.SelectMany(p => p.Recipe.Outputs.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var producibleIds = outputTokens.Where(token => !TagSet.IsReferenceSelector(token))
                .Concat(outputTokens.Where(TagSet.IsReferenceSelector)
                    .SelectMany(token => catalog.FindItemsMatchingReference(token).Select(item => item.Id)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sellableItems = catalog.Items.Values.Where(item =>
                !item.IsRawResource && item.EstimateTotalMoneyValue(catalog) > 0.0 &&
                (upperBoundResult.SoldItems.Length != 1 ||
                    !string.Equals(item.Id, upperBoundResult.SoldItems[0], StringComparison.OrdinalIgnoreCase)) &&
                producibleIds.Contains(item.Id));

            alternatives = sellableItems.Select(item =>
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                var focus = request.WithFocus(item.Id);
                return (Request: focus, Bound: SolveGlobalProfitUpperBoundLp(
                    catalog, focus, pairs, buildSpace, ruleset, buildableArea, buildableVolume));
            })
                .Where(x => x.Bound.Success && x.Bound.ContinuousCounts.Count > 0)
                .OrderByDescending(x => x.Bound.ProfitPerSecond)
                .ThenBy(x => x.Request.FocusItemId, StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();
        }

        // Sonda primeiro o barramento duplo 3D genérico com retiradas laterais nas cadeias LP elegíveis
        // (modo livre e focado, mesmo sem máquinas mínimas preenchidas manualmente), gerando um incumbent
        // forte e fisicamente verificado que poda módulos inferiores e alternativas menos lucrativas.
        EvaluatedCandidate? busWinner = null;
        if (!hasMinimum && !InResidualPass.Value && rOpt.TransportPieces.Any(p => p.TakeUnitsPerVolume > 0))
        {
            var primaryBusReq = request.FocusItemId is not null
                ? request
                : (upperBoundResult.SoldItems.Length == 1 ? request.WithFocus(upperBoundResult.SoldItems[0]) : request);
            var busCandidates = new List<(PlotProfitRequest Request, (bool Success, double ProfitPerSecond, Dictionary<int, double> ContinuousCounts, string[] SoldItems) Bound)>
            {
                (primaryBusReq, upperBoundResult)
            };
            if (request.FocusItemId is null)
                busCandidates.AddRange(alternatives);

            foreach (var chain in busCandidates.OrderByDescending(x => x.Bound.ProfitPerSecond))
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                if (chain.Bound.ProfitPerSecond < (busWinner?.NetProfitPerSecond ?? 0.0) - 1e-6)
                    break;
                var cascaded = TryEvaluateCascadedDualBus(
                    catalog, chain.Request, pairs, chain.Bound.ContinuousCounts, chain.Bound.SoldItems,
                    buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                    busWinner?.NetProfitPerSecond ?? 0.0, ref evaluatedCount);
                if (cascaded is not null && cascaded.IsBetterThan(busWinner))
                    busWinner = cascaded;

                var candidate = TryEvaluateSidePickupBus(
                    catalog, chain.Request, pairs, chain.Bound.ContinuousCounts, chain.Bound.SoldItems,
                    buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                    busWinner?.NetProfitPerSecond ?? 0.0, ref evaluatedCount);
                if (candidate is not null && candidate.IsBetterThan(busWinner))
                    busWinner = candidate;
            }
        }

        // Sonda também o empacotamento genérico em camadas para cadeias lineares 3D (com ou sem empilhamento pré-processador).
        if (!hasMinimum && !InResidualPass.Value && ruleset.Is3D && ruleset.SupportsFreefall)
        {
            var primaryLinReq = request.FocusItemId is not null
                ? request
                : (upperBoundResult.SoldItems.Length == 1 ? request.WithFocus(upperBoundResult.SoldItems[0]) : request);
            var linCandidates = new List<(PlotProfitRequest Request, (bool Success, double ProfitPerSecond, Dictionary<int, double> ContinuousCounts, string[] SoldItems) Bound)>
            {
                (primaryLinReq, upperBoundResult)
            };
            if (request.FocusItemId is null)
                linCandidates.AddRange(alternatives);

            foreach (var chain in linCandidates.OrderByDescending(x => x.Bound.ProfitPerSecond))
            {
                OptimizationRunContext.ThrowIfCancellationRequested();
                if (chain.Bound.ProfitPerSecond <= (busWinner?.NetProfitPerSecond ?? 0.0) + 1e-6)
                    break;
                var layered = TryEvaluateLayeredLinearChain(
                    catalog, chain.Request, pairs, chain.Bound.ContinuousCounts, chain.Bound.SoldItems,
                    buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                    busWinner?.NetProfitPerSecond ?? 0.0, ref evaluatedCount);
                if (layered is not null && layered.IsBetterThan(busWinner))
                    busWinner = layered;
            }
        }

        static bool IsSidePickupLayout(EvaluatedCandidate? candidate) =>
            candidate?.Report.Layout?.Routes.Values.Any(r => r.IsSidePickup) == true;

        PhysicalSearchResult winner = new(busWinner ?? meetingMinimum, 0, Array.Empty<UpgradeRecommendation>());

        // Quando um layout estruturado (barramento duplo ou cadeia linear em camadas) já validou resultado forte
        // na timeline estacionária, evita gastar tempo no fallback monolítico para a mesma cadeia.
        bool skipHeavyFallbackAfterStrongBus =
            busWinner is not null &&
            ((buildSpace.AllowedRegions.Count > 1 &&
              busWinner.Report.Layout?.Placeables.Count > 120 &&
              busWinner.NetProfitPerSecond >= upperBoundResult.ProfitPerSecond * 0.50) ||
             (busWinner.Report.Layout?.Placeables.Count >= 36 &&
              busWinner.NetProfitPerSecond >= upperBoundResult.ProfitPerSecond * 0.52) ||
             // Em busca focada, um layout estruturado com retiradas laterais já validado pode ficar abaixo
             // de 52% do LP puramente volumétrico (que ignora corredores) mesmo saturando a plot real.
             (request.FocusItemId is not null &&
              IsSidePickupLayout(busWinner) &&
              busWinner.Report.Layout?.Placeables.Count >= 36 &&
              busWinner.Report.Layout.Routes.Values.Count(r => r.IsSidePickup) >= 12 &&
              busWinner.NetProfitPerSecond >= upperBoundResult.ProfitPerSecond * 0.30) ||
             (!IsSidePickupLayout(busWinner) &&
              busWinner.Report.Layout?.Placeables.Count >= 24 &&
              busWinner.NetProfitPerSecond >= upperBoundResult.ProfitPerSecond * 0.78) ||
             (!IsSidePickupLayout(busWinner) &&
              busWinner.NetProfitPerSecond >= upperBoundResult.ProfitPerSecond * 0.95));

        var failedFullPlotKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        if (!verifiedSidePickupMinimum && !skipHeavyFallbackAfterStrongBus && canRunModularFirst)
        {
            var primaryCompactRequest = request.FocusItemId is not null
                ? request
                : (upperBoundResult.SoldItems.Length == 1 ? request.WithFocus(upperBoundResult.SoldItems[0]) : request);
            var primaryCompact = SearchPhysicalLayouts(
                catalog, primaryCompactRequest, buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                buildableArea, buildableVolume, pairs, upperBoundResult.ContinuousCounts,
                upperBoundResult.ProfitPerSecond, trace, compactAlternative: true,
                initialIncumbent: winner.BestCandidate, observeCandidate: observeMinimum,
                failedFullPlotKeys: failedFullPlotKeys);
            evaluatedCount += primaryCompact.Trials;
            if (primaryCompact.BestCandidate is { } pc && pc.IsBetterThan(winner.BestCandidate))
                winner = primaryCompact;
        }

        if (!verifiedSidePickupMinimum && !skipHeavyFallbackAfterStrongBus &&
            (winner.BestCandidate is null || winner.BestCandidate.NetProfitPerSecond < upperBoundResult.ProfitPerSecond * 0.96))
        {
            var mono = Search(upperBoundResult.ContinuousCounts, upperBoundResult.ProfitPerSecond, request, winner.BestCandidate);
            evaluatedCount += mono.Trials;
            if (mono.BestCandidate is { } mc && mc.IsBetterThan(winner.BestCandidate))
                winner = mono;
        }

        // Caso ainda não tenha rodado a busca modular compacta (cenário sem gargalo RoundRobin inicial),
        // aciona tiling compacto somente se nenhum layout válido foi encontrado ou no modo livre/multi-módulo
        // quando o resultado monolítico ficou abaixo de 55% do teto LP (evita desperdiçar tempo em cenários
        // focados com teto de máquinas ou já bem atendidos pela busca monolítica).
        if (!verifiedSidePickupMinimum && !skipHeavyFallbackAfterStrongBus && !canRunModularFirst && !InResidualPass.Value && pOpt.UseRepeatableModules &&
            (winner.BestCandidate is null ||
             (request.FocusItemId is null && upperBoundResult.SoldItems.Length == 1 &&
              winner.BestCandidate.NetProfitPerSecond < upperBoundResult.ProfitPerSecond * 0.55)))
        {
            var primaryCompactRequest = request.FocusItemId is not null
                ? request
                : (upperBoundResult.SoldItems.Length == 1 ? request.WithFocus(upperBoundResult.SoldItems[0]) : request);
            var primaryCompact = SearchPhysicalLayouts(
                catalog, primaryCompactRequest, buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                buildableArea, buildableVolume, pairs, upperBoundResult.ContinuousCounts,
                upperBoundResult.ProfitPerSecond, trace, compactAlternative: true, initialIncumbent: winner.BestCandidate,
                observeCandidate: observeMinimum, failedFullPlotKeys: failedFullPlotKeys);
            evaluatedCount += primaryCompact.Trials;
            if (primaryCompact.BestCandidate is { } pc && pc.IsBetterThan(winner.BestCandidate))
                winner = primaryCompact;
        }

        EvaluatedCandidate? expandedBeforeAlternatives = null;
        // Quando um layout estruturado já superou com folga o piso mínimo, evita o fallback monolítico
        // nas alternativas: busCandidates e linCandidates já avaliaram essas cadeias por ordem de LP.
        if (request.FocusItemId is null && !skipHeavyFallbackAfterStrongBus && alternatives.Count > 0 &&
            upperBoundResult.ProfitPerSecond > (winner.BestCandidate?.NetProfitPerSecond ?? 0.0) + 1e-6)
        {
            foreach (var alternative in alternatives)
            {
                if (InResidualPass.Value && IsResidualTimedOut())
                    break;
                if (alternative.Bound.ProfitPerSecond <= (winner.BestCandidate?.NetProfitPerSecond ?? 0.0) + 1e-6)
                    break;

                var trial = Search(alternative.Bound.ContinuousCounts, alternative.Bound.ProfitPerSecond, alternative.Request, winner.BestCandidate);
                evaluatedCount += trial.Trials;
                if (trial.BestCandidate is { } candidate && candidate.IsBetterThan(winner.BestCandidate))
                {
                    winner = trial;
                    // Expanda a primeira alternativa que melhora o resultado antes de decidir se vale
                    // rotear as demais. O lucro verificado serve de piso para as podas econômicas.
                    if (!InResidualPass.Value && pOpt.UseRepeatableModules &&
                        !IsSidePickupLayout(candidate) && expandedBeforeAlternatives is null)
                    {
                        expandedBeforeAlternatives = TryFillResidualSpace(catalog, request, buildSpace, ruleset,
                            pOpt, rOpt, effectivePhysics, candidate, upperBoundResult.ProfitPerSecond, ref evaluatedCount);
                        winner = winner with { BestCandidate = expandedBeforeAlternatives };
                    }
                }
            }
        }

        PhysicalSearchResult Search(Dictionary<int, double> counts, double bound, PlotProfitRequest objective, EvaluatedCandidate? incumbent = null) =>
            SearchPhysicalLayouts(catalog, objective, buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                buildableArea, buildableVolume, pairs, counts, bound, trace,
                compactAlternative: InResidualPass.Value || (request.FocusItemId is null && objective.FocusItemId is not null),
                initialIncumbent: incumbent, observeCandidate: observeMinimum,
                failedFullPlotKeys: failedFullPlotKeys);

        if (winner.BestCandidate is not { } bestCandidate)
        {
            return new PlotProfitReport(
                isFeasible: false,
                message: hasMinimum ? minimumFailure
                    : "Não foi possível encaixar e rotear um módulo inteiro completo dentro do espaço/orçamento atual.",
                lpUpperBoundProfitPerMinute: lpUpperBoundPerMin,
                evaluatedPhysicalCandidates: evaluatedCount,
                upgradeRecommendations: winner.Upgrades);
        }

        if (!verifiedSidePickupMinimum && !skipHeavyFallbackAfterStrongBus && !InResidualPass.Value && pOpt.UseRepeatableModules &&
            !IsSidePickupLayout(bestCandidate) &&
            !ReferenceEquals(bestCandidate, expandedBeforeAlternatives) &&
            bestCandidate.NetProfitPerSecond < upperBoundResult.ProfitPerSecond - 1e-6)
        {
            bestCandidate = TryFillResidualSpace(
                catalog, request, buildSpace, ruleset, pOpt, rOpt, effectivePhysics,
                bestCandidate, upperBoundResult.ProfitPerSecond, ref evaluatedCount);
        }

        if (hasMinimum)
        {
            observeMinimum!(bestCandidate);
            if (meetingMinimum is null)
                return new PlotProfitReport(false, minimumFailure,
                    lpUpperBoundProfitPerMinute: lpUpperBoundPerMin, evaluatedPhysicalCandidates: evaluatedCount);
            bestCandidate = meetingMinimum;
        }

        var (breakdown, machineSpend) = ComputePurchaseBreakdown(catalog, request, bestCandidate.Report.Production.RoundedMachinesByType);
        double totalSpent = machineSpend + bestCandidate.InfrastructureCost;
        double? remainingBudget = request.CashBudget.HasValue
            ? System.Math.Max(0.0, request.CashBudget.Value - totalSpent)
            : null;
        double actualPerMin = bestCandidate.NetProfitPerSecond * 60.0;
        double paybackMin = (totalSpent > 1e-6 && actualPerMin > 1e-6) ? totalSpent / actualPerMin : 0.0;
        double occupiedCells = bestCandidate.Report.Layout!.OccupiedPlaceableCells + bestCandidate.Report.Layout.OccupiedRouteCells;
        double totalSpace = ruleset.Is3D ? buildableVolume : buildableArea;
        double spacePct = totalSpace > 0 ? System.Math.Min(100.0, occupiedCells / totalSpace * 100.0) : 0.0;
        string summaryMsg = bestCandidate.ModuleCopies > 1
            ? $"Layout com {bestCandidate.ModuleCopies} módulos (${actualPerMin:N1}/min) após {evaluatedCount} teste(s) físico(s)."
            : $"Layout lucrativo encontrado (${actualPerMin:N1}/min) avaliado em {evaluatedCount} teste(s) físico(s).";

        if (bestCandidate.VerifiedActiveMachines is { Count: > 0 } confirmed)
            summaryMsg += " Produção confirmada em " + string.Join(", ", confirmed.Select(entry => $"{entry.Count} × {entry.MachineId}")) + ".";

        return new PlotProfitReport(
            isFeasible: true,
            message: summaryMsg,
            optimizationReport: bestCandidate.Report,
            lpUpperBoundProfitPerMinute: lpUpperBoundPerMin,
            actualNetProfitPerSecond: bestCandidate.NetProfitPerSecond,
            moduleCopiesPlaced: bestCandidate.ModuleCopies,
            evaluatedPhysicalCandidates: evaluatedCount,
            spaceUtilizationPercent: spacePct,
            totalMoneySpent: totalSpent,
            remainingBudget: remainingBudget,
            paybackMinutes: paybackMin,
            soldItemsPerSecond: bestCandidate.SoldRates,
            machineBreakdown: breakdown,
            upgradeRecommendations: winner.Upgrades,
            infrastructureMoneySpent: bestCandidate.InfrastructureCost)
        {
            VerifiedActiveMachines = bestCandidate.VerifiedActiveMachines ?? []
        };
    }

    private PhysicalSearchResult SearchPhysicalLayouts(
        FactoryCatalog catalog, PlotProfitRequest request, BuildSpace buildSpace, GameRuleset ruleset,
        PlacementOptions pOpt, RoutingOptions rOpt, PhysicsConfig effectivePhysics,
        double buildableArea, double buildableVolume, List<RecipeMachinePair> pairs,
        Dictionary<int, double> continuousCounts, double profitBoundPerSecond, List<string> trace, bool compactAlternative,
        EvaluatedCandidate? initialIncumbent = null, Action<EvaluatedCandidate>? observeCandidate = null,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? failedFullPlotKeys = null)
    {
        string FullPlotKey(Dictionary<RecipeMachinePair, int> counts, PlacementOptions options) =>
            $"{BuildCanonicalCountsKey(counts)}|corr={options.CorridorSpacing}";

        string HeavyUnplacedKey(Dictionary<RecipeMachinePair, int> counts) =>
            $"{BuildCanonicalCountsKey(counts)}|unp_heavy";

        bool IsKnownFailedFullPlot(Dictionary<RecipeMachinePair, int> counts, PlacementOptions options) =>
            failedFullPlotKeys is not null && !options.UseShallowSourceDeck &&
            (failedFullPlotKeys.ContainsKey(HeavyUnplacedKey(counts)) ||
             failedFullPlotKeys.ContainsKey(FullPlotKey(counts, options)));

        void RecordFullPlotOutcome(Dictionary<RecipeMachinePair, int> counts, PlacementOptions options, EvaluatedCandidate? cand)
        {
            if (failedFullPlotKeys is not null && !options.UseShallowSourceDeck &&
                (cand is null || !cand.Report.IsFullyValid))
            {
                failedFullPlotKeys.TryAdd(FullPlotKey(counts, options), 0);
                // Quando faltou espaço físico de forma severa, bloqueia re-testes idênticos mesmo trocando o corredor.
                if (cand?.Report.Placement is { UnplacedMachines.Count: var unp } &&
                    unp >= System.Math.Max(8, counts.Values.Sum() / 10))
                {
                    failedFullPlotKeys.TryAdd(HeavyUnplacedKey(counts), 0);
                }
            }
        }
        var activePairs = continuousCounts
            .Select(kv => (Pair: pairs[kv.Key], ContinuousCount: kv.Value))
            .OrderByDescending(x => x.ContinuousCount)
            .ToList();
        string objective = request.FocusItemId ?? "(livre)";
        string searchLine = $"LP_UB=${profitBoundPerSecond * 60.0:N1}/min | focus={objective} | activePairs=[{string.Join(", ", activePairs.Select(x => $"{x.Pair.MachineId}:{x.ContinuousCount:0.###}"))}]";
        trace.Add(searchLine);
        OptimizationRunContext.Log(searchLine);
        int evaluatedCount = 0;
        var evaluatedKeys = new HashSet<string>(StringComparer.Ordinal);

        EvaluatedCandidate? bestCandidate = initialIncumbent;
        void Consider(EvaluatedCandidate? cand, IReadOnlyDictionary<string, string>? diagOverride = null)
        {
            if (cand is null) { var rej = _lastRejectReason ?? "cand=null(throughput=0 ou budget)"; trace.Add(rej); OptimizationRunContext.Log(rej); _lastRejectReason = null; return; }
            observeCandidate?.Invoke(cand);
            if (!cand.Report.IsFullyValid)
            {
                var cnt = string.Join(",", cand.Report.Production.RoundedMachinesByType.Select(kv => $"{kv.Key}:{kv.Value}"));
                int unp = cand.Report.Placement?.UnplacedMachines.Count ?? -1;
                int fail = cand.Report.Routing?.FailedNetIds.Count ?? -1;
                int conf = cand.Report.Routing?.RemainingConflicts ?? -1;
                var errs = string.Join("; ", cand.Report.Validation?.Errors.Take(4).Select(e => $"{e.Code}:{e.Message}") ?? Array.Empty<string>());
                var diagSource = cand.Report.Routing is not null
                    ? (diagOverride ?? PathFinder3DRouter.LastNetDiagnostics)
                    : null;
                var failEntries = diagSource is null
                    ? Enumerable.Empty<string>()
                    : (cand.Report.Routing?.FailedNetIds ?? Array.Empty<string>()).Take(4).Select(id =>
                        $"{id}=>{diagSource.GetValueOrDefault(id, "?")}")
                        .Concat(diagSource.Where(kv => kv.Key.StartsWith("CONFLICT@")).Take(2).Select(kv =>
                            $"{kv.Key}=>{kv.Value}"));
                var failSample = string.Join(" | ", failEntries);
                if (LastFailedRoutingSnapshot is null && cand.Report.Placement?.AllPlaced == true && cand.Report.Layout is not null)
                {
                    var routes = cand.Report.Layout.Routes.Values
                        .OrderBy(r => r.NetId, StringComparer.OrdinalIgnoreCase)
                        .Select(r => $"  ROUTE {r.NetId} ({r.ItemId} direct={r.IsDirectCoupling}): {r.SourcePort.WorldCell}({r.SourcePort.WorldFace}) -> {r.TargetPort.WorldCell}({r.TargetPort.WorldFace}) cells={r.Cells.Count}");
                    LastFailedRoutingSnapshot = FactoryOptimizer.Core.Application.FactorySnapshotExporter.Export(cand.Report.Layout, cand.Report)
                        + "\nROUTES:\n" + string.Join("\n", routes);
                }
                // Lista as máquinas não posicionadas (tipo + motivo) para diagnosticar falhas de encaixe
                // sem precisar reproduzir o candidato isoladamente.
                var unpSample = cand.Report.Placement is { UnplacedMachines.Count: > 0 } plc
                    ? string.Join("; ", plc.UnplacedMachines.Take(3).Select(u => $"{u.MachineId}:{u.Reason}"))
                    : "";
                var failLine = $"FAIL [{cnt}] unp={unp} fail={fail} conf={conf} [{failSample}] val=[{errs}] notes=[{string.Join(";", cand.Report.UnpairedFlowNotes.Take(2))}]" +
                    (unpSample.Length > 0 ? $" unplaced=[{unpSample}]" : ""); trace.Add(failLine); OptimizationRunContext.Log(failLine);
                return;
            }
            var okLine = $"OK [{string.Join(",", cand.Report.Production.RoundedMachinesByType.Select(kv => $"{kv.Key}:{kv.Value}"))}] profit=${cand.NetProfitPerSecond * 60:N1}/min"; trace.Add(okLine); OptimizationRunContext.Log(okLine);
            if (cand.IsBetterThan(bestCandidate))
                bestCandidate = cand;
        }

        var linearLineDemand = GetLinearChainLineDemand(activePairs, catalog, rOpt, request.FocusItemId);
        var unitCounts = BuildIrreducibleUnitModule(activePairs, linearLineDemand.Values.DefaultIfEmpty(0).Max());
        int maxAffordableK = ComputeMaxAffordableAndFittingCopies(
            catalog, request, unitCounts, ruleset, buildableArea, buildableVolume);
        var activeRunCtrl = OptimizationRunContext.Current;

        if (!InResidualPass.Value && pOpt.UseRepeatableModules && maxAffordableK >= 2 &&
            linearLineDemand.Values.Any(lines => lines >= 2 - Eps) &&
            buildSpace.AllowedRegions.Count == 1 && buildSpace.BlockedRegions.Count == 0 && buildSpace.Platforms.Count == 0 &&
            buildSpace.FixedAnchors.Count > 0 && buildSpace.FixedAnchors.All(anchor => anchor.IsAutoPlaced && anchor.Kind == FixedAnchorKind.SellZone))
        {
            // Roteie uma faixa e replique a geometria já validada antes de tentar fundir linhas saturadas.
            var plot = buildSpace.OverallBounds;
            int minimumWidth = unitCounts.Keys.Max(pair => System.Math.Min(pair.Machine.Size.X, pair.Machine.Size.Z));
            var testedStripes = new HashSet<GridCoord3D>();
            int copiesToTry = System.Math.Min(maxAffordableK, System.Math.Max(plot.Size.X, plot.Size.Z) / minimumWidth);
            for (int divisions = copiesToTry; divisions >= 2 && (bestCandidate?.ModuleCopies ?? 0) < divisions; divisions--)
            {
                foreach (var size in new[] { plot.Size with { X = plot.Size.X / divisions }, plot.Size with { Z = plot.Size.Z / divisions } })
                {
                    if (size.X < minimumWidth || size.Z < minimumWidth || !testedStripes.Add(size)) continue;
                    var stripe = new BuildSpace([new BoundingBox3D(plot.Min, size)],
                        fixedAnchors: [buildSpace.FixedAnchors[0].WithPlacement(plot.Min + new GridCoord3D(size.X / 2, 0, size.Z / 2))]);
                    evaluatedCount++;
                    var unit = EvaluatePhysicalIntegerCandidate(catalog, request, unitCounts, stripe, ruleset, pOpt, rOpt, effectivePhysics, 1);
                    if (unit is not { Report.IsFullyValid: true }) { Consider(unit); continue; }
                    var unitLayout = unit.Report.Layout!;
                    unitLayout.UpdateSpace(buildSpace.WithReplacedAnchors(unitLayout.Space.FixedAnchors));
                    var validation = _validationPipeline.Validate(unitLayout, rOpt.TransportPieces, catalog);
                    if (!validation.IsValid) continue;
                    unit = unit with { Report = new FullOptimizationReport(unit.Report.Production, unit.Report.Placement, unit.Report.Routing, validation) };
                    var repeated = RepeatRoutedModule(catalog, request, buildSpace, ruleset, rOpt, pairs,
                        unit, profitBoundPerSecond, buildableArea, buildableVolume, ref evaluatedCount);
                    Consider(repeated);
                    if (repeated.ModuleCopies >= divisions) break;
                }
            }
        }

        if (compactAlternative)
        {
            // Cadeias alternativas começam como módulos pequenos, para comparar mais produtos
            // sem repetir toda a busca de posicionamento e de roteamento do objetivo principal.
            if (!InResidualPass.Value)
            {
                double unitProfitEst = 0.0;
                if (bestCandidate is not null)
                {
                    var unitTp = SolveFixedMachineThroughputLp(catalog, request, unitCounts, buildSpace);
                    if (unitTp.Success && unitTp.NetProfitPerSecond > Eps)
                        unitProfitEst = unitTp.NetProfitPerSecond;
                }
                var batch = new List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)>();
                for (int scale = 1; scale <= System.Math.Min(2, maxAffordableK); scale++)
                {
                    var scCounts = unitCounts.ToDictionary(p => p.Key, p => p.Value * scale);
                    if (bestCandidate is not null && unitProfitEst > Eps)
                    {
                        int maxRep = ComputeMaxAffordableAndFittingCopies(
                            catalog, request, scCounts, ruleset, buildableArea, buildableVolume);
                        if (unitProfitEst * scale * System.Math.Max(1, maxRep) <= bestCandidate.NetProfitPerSecond * 1.001)
                            continue;
                    }
                    batch.Add((scCounts, scale, scale));
                }
                var corridorOptions = new[] { WithOpenCorridors(pOpt), pOpt };
                bool openCorridorScale1Succeeded = false;
                double openCorridorScale1BestProfit = 0.0;
                for (int oi = 0; oi < corridorOptions.Length; oi++)
                {
                    var options = corridorOptions[oi];
                    // Se o módulo unitário com corredores abertos já funcionou mas seu tiling ficou muito abaixo
                    // do incumbent atual (< 65%), evita gastar tempo em uma segunda tentativa sem corredores.
                    if (oi == 1 && openCorridorScale1Succeeded && bestCandidate is not null &&
                        openCorridorScale1BestProfit < bestCandidate.NetProfitPerSecond * 0.65)
                        break;
                    // Na segunda passada (sem corredores abertos), avalia apenas o módulo unitário (scale=1)
                    // para tentar um tiling mais compacto sem repetir roteamentos pesados de scale=2.
                    var passBatch = (oi == 0 ? batch : batch.Where(b => b.ProbeValue == 1))
                        .Where(b => !IsKnownFailedFullPlot(b.Counts, options))
                        .ToList();
                    if (passBatch.Count == 0) continue;
                    evaluatedCount += passBatch.Count;
                    foreach (var trial in EvaluateCountsBatchParallel(passBatch, catalog, request, buildSpace, ruleset,
                        options, rOpt, effectivePhysics, activeRunCtrl))
                    {
                        RecordFullPlotOutcome(trial.Counts, options, trial.Candidate);
                        Consider(trial.Candidate, trial.RoutingDiag);
                        if (options.UseRepeatableModules && trial.Candidate is { Report.IsFullyValid: true } candidate)
                        {
                            var repeated = RepeatRoutedModule(catalog, request, buildSpace, ruleset, rOpt, pairs,
                                candidate, profitBoundPerSecond, buildableArea, buildableVolume, ref evaluatedCount);
                            if (oi == 0 && trial.ProbeValue == 1)
                            {
                                openCorridorScale1Succeeded = true;
                                openCorridorScale1BestProfit = System.Math.Max(openCorridorScale1BestProfit,
                                    System.Math.Max(candidate.NetProfitPerSecond, repeated.NetProfitPerSecond));
                            }
                            observeCandidate?.Invoke(repeated);
                            if (repeated.ModuleCopies > candidate.ModuleCopies && repeated.IsBetterThan(bestCandidate))
                                bestCandidate = repeated;
                        }
                    }
                }
            }

            if (pOpt.UseRepeatableModules)
            foreach (bool shallow in new[] { false, true })
            {
                if (InResidualPass.Value && IsResidualTimedOut())
                    break;
                if (shallow && (!ruleset.SupportsFreefall || ruleset is Voxel3DRuleset { RequireGroundOrSupport: true }))
                    continue;
                if (shallow && bestCandidate is not null && bestCandidate.NetProfitPerSecond >= profitBoundPerSecond * 0.30)
                    break;
                var allCompactCounts = BuildCompactCounts(activePairs, pairs, unitCounts, residualOnly: InResidualPass.Value, includeSharedDouble: !shallow)
                    .Where(counts => IsWithinInventoryAndBudget(catalog, request, counts))
                    .ToList();
                if (allCompactCounts.Count == 0) continue;
                var compactSpaces = GetCompactModuleSpaces(buildSpace, ruleset, shallow).ToList();
                var testedCompactOnSmaller = new HashSet<string>(StringComparer.Ordinal);
                foreach (var compactSpace in compactSpaces)
                {
                    if (InResidualPass.Value && IsResidualTimedOut())
                        break;
                    if (!InResidualPass.Value && bestCandidate is not null && bestCandidate.NetProfitPerSecond >= profitBoundPerSecond * 0.78)
                        break;
                    long spaceFloor = compactSpace.OverallBounds.FootprintArea;
                    long spaceVol = compactSpace.OverallBounds.Volume;
                    long fullFloor = buildSpace.OverallBounds.FootprintArea;
                    long fullVol = buildSpace.OverallBounds.Volume;
                    // Limite superior geométrico real de cópias deste sub-bloco dentro da plot inteira
                    // (evita superestimar cópias por divisão simples de área em retângulos como 15x20 ou 22x17).
                    int maxBoxCopies = shallow
                        ? (int)System.Math.Max(1, fullVol / System.Math.Max(1, spaceVol))
                        : ComputeMaxTilingCopies2D(
                            buildSpace.OverallBounds.Size.X, buildSpace.OverallBounds.Size.Z,
                            compactSpace.OverallBounds.Size.X, compactSpace.OverallBounds.Size.Z);
                    // Se o espaço é a fração assimétrica 0.75x0.58 (só cabe 1-2 cópias) e já temos qualquer incumbent razoável, pula.
                    bool isAsymmetricSingle = spaceFloor * 2 > fullFloor * 0.75 &&
                                              compactSpace.OverallBounds.Size.X < buildSpace.OverallBounds.Size.X &&
                                              compactSpace.OverallBounds.Size.Z < buildSpace.OverallBounds.Size.Z;
                    if (isAsymmetricSingle && bestCandidate is not null && bestCandidate.NetProfitPerSecond >= profitBoundPerSecond * 0.30)
                        continue;
                    var compactBatch = new List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)>();
                    foreach (var counts in allCompactCounts)
                    {
                        // Filtra por densidade física plausível para o sub-bloco: módulos muito grandes para a caixa
                        // (piso de processadores > 78% ou volume total > 80%) falham no roteamento sem chance de caber;
                        // módulos pequenos já validados em caixa menor ou cujo lucro máximo multiplicado por maxBoxCopies
                        // não supera a incumbente atual (com margem para eventual preenchimento residual) são podados.
                        long procFloor = counts.Where(kv => !kv.Key.Recipe.IsExtractionRecipe)
                            .Sum(kv => (long)kv.Value * kv.Key.Machine.Size.X * kv.Key.Machine.Size.Z);
                        long totalVol = counts.Sum(kv => (long)kv.Value * kv.Key.Machine.Size.X * kv.Key.Machine.Size.Y * kv.Key.Machine.Size.Z);
                        // Árvores de fanout profundas (1→4+ processadores) exigem espaço extra para múltiplos níveis
                        // de divisores e não cabem em sub-blocos apertados (são melhor avaliadas na plot inteira).
                        bool hasDeepFanout = !InResidualPass.Value &&
                            counts.Any(kv => !kv.Key.Recipe.IsExtractionRecipe && kv.Value >= 4) &&
                            counts.Any(kv => !kv.Key.Recipe.IsExtractionRecipe && kv.Value == 1);
                        double procCap = hasDeepFanout ? 0.42 : 0.78;
                        double volCap = hasDeepFanout ? 0.48 : 0.80;
                        if (procFloor > spaceFloor * procCap || totalVol > spaceVol * volCap)
                            continue;
                        string cKey = BuildCountsKey(counts);
                        if (testedCompactOnSmaller.Contains(cKey) && procFloor * 2.5 < spaceFloor)
                            continue;
                        if (!InResidualPass.Value && bestCandidate is not null)
                        {
                            var tpBound = SolveFixedMachineThroughputLp(catalog, request, counts, compactSpace);
                            if (!tpBound.Success || tpBound.NetProfitPerSecond <= Eps)
                                continue;
                            // Permite empate (>= 99%) quando o sub-bloco deixa faixa livre para residual (maxBoxCopies * spaceFloor < fullFloor * 0.85)
                            bool leavesResidualMargin = !shallow && (long)maxBoxCopies * spaceFloor < fullFloor * 0.85;
                            double threshold = leavesResidualMargin
                                ? bestCandidate.NetProfitPerSecond * 0.99
                                : bestCandidate.NetProfitPerSecond * 1.001;
                            if (tpBound.NetProfitPerSecond * maxBoxCopies < threshold)
                                continue;
                        }
                        compactBatch.Add((counts, 1, 1));
                    }
                    if (compactBatch.Count == 0) continue;
                evaluatedCount += compactBatch.Count;
                foreach (var trial in EvaluateCountsBatchParallel(compactBatch, catalog, request, compactSpace, ruleset,
                    WithOpenCorridors(pOpt) with { UseShallowSourceDeck = shallow }, rOpt, effectivePhysics, activeRunCtrl))
                {
                    if (trial.Candidate is not { Report.IsFullyValid: true } candidate)
                    {
                        Consider(trial.Candidate, trial.RoutingDiag);
                        continue;
                    }
                    testedCompactOnSmaller.Add(BuildCountsKey(trial.Counts));

                    var layout = candidate.Report.Layout!;
                    layout.UpdateSpace(buildSpace.WithReplacedAnchors(layout.Space.FixedAnchors));
                    var validation = _validationPipeline.Validate(layout, rOpt.TransportPieces, catalog);
                    if (!validation.IsValid) continue;
                    candidate = candidate with
                    {
                        Report = new FullOptimizationReport(candidate.Report.Production, candidate.Report.Placement,
                            candidate.Report.Routing, validation)
                    };
                    Consider(candidate);
                    var repeated = RepeatRoutedModule(catalog, request, buildSpace, ruleset, rOpt, pairs,
                        candidate, profitBoundPerSecond, buildableArea, buildableVolume, ref evaluatedCount);
                    observeCandidate?.Invoke(repeated);
                    if (repeated.IsBetterThan(bestCandidate))
                        bestCandidate = repeated;

                    var boosted = TryAddElevatedSources(catalog, request, rOpt, pairs, candidate, ref evaluatedCount);
                    if (boosted is not null)
                    {
                        var enlarged = RepeatRoutedModule(catalog, request, buildSpace, ruleset, rOpt, pairs,
                            boosted, profitBoundPerSecond, buildableArea, buildableVolume, ref evaluatedCount);
                        observeCandidate?.Invoke(enlarged);
                        if (enlarged.IsBetterThan(bestCandidate))
                            bestCandidate = enlarged;
                    }
                }
                }
            }

            // Quando o tiling repetido gerou processadores redundantes (ExactMachines < RoundedMachines),
            // testa uma consolidação 1x na plot inteira compartilhando processadores (ex.: 4x(3+3+1) -> 11+11+4),
            // mantendo o mesmo lucro com muito menos máquinas e liberando espaço para preenchimento residual.
            if (!InResidualPass.Value && bestCandidate is not null && !ReferenceEquals(bestCandidate, initialIncumbent))
            {
                var compactAllocs = bestCandidate.Report.Production.Allocations;
                if (compactAllocs.Any(a => System.Math.Ceiling(a.ExactMachines - 1e-6) < a.RoundedMachines))
                {
                    var pairsByAlloc = pairs.ToDictionary(p => (p.RecipeId, p.MachineId));
                    if (compactAllocs.All(a => pairsByAlloc.ContainsKey((a.RecipeId, a.MachineId))))
                    {
                        var consolidated = compactAllocs.ToDictionary(
                            a => pairsByAlloc[(a.RecipeId, a.MachineId)],
                            a => System.Math.Max(1, (int)System.Math.Ceiling(a.ExactMachines - 1e-6)));
                        ApplyBalancedRoundRobinCounts(consolidated, catalog, rOpt.TransportPieces ?? Array.Empty<TransportPieceDef>(), maxGroupSize: 4);
                        if (IsIntegerCandidateEconomicallyFeasible(catalog, request, consolidated, ruleset, buildableArea, buildableVolume, request.CashBudget) &&
                            evaluatedKeys.Add(BuildCanonicalCountsKey(consolidated)))
                        {
                            evaluatedCount++;
                            Consider(EvaluatePhysicalIntegerCandidate(
                                catalog, request, consolidated, buildSpace, ruleset, WithOpenCorridors(pOpt), rOpt, effectivePhysics, moduleCopies: 1));
                        }
                    }
                }
            }

            return new PhysicalSearchResult(bestCandidate, evaluatedCount, bestCandidate is null ? [] :
                BuildUpgradeRecommendations(catalog, request, bestCandidate, activePairs, unitCounts,
                    maxAffordableK, bestCandidate.ModuleCopies, buildSpace, ruleset));
        }

        // 3. Candidato A: Busca Binária O(log K) sobre o Módulo Inteiro Irredutível
        int bestModularK = 0;
        var phase3PlacedCounts = new List<Dictionary<RecipeMachinePair, int>>();
        var phase3UnplacedCounts = new List<Dictionary<RecipeMachinePair, int>>();
        var phase3RoutedFailCounts = new List<Dictionary<RecipeMachinePair, int>>();
        // Quando já temos um incumbent válido e a cadeia possui processadores ultrarrápidos compartilhados
        // (ContinuousCount <= 0.55 enquanto outra etapa exige >= 3 máquinas), multiplicar unitCounts*K
        // criaria dezenas de processadores ociosos; a Fase 3B logo abaixo já testa escalas compartilhadas.
        bool hasHeavilySharedProcessor = activePairs.Any(x => !x.Pair.Recipe.IsExtractionRecipe && x.ContinuousCount <= 0.55)
            && activePairs.Any(x => !x.Pair.Recipe.IsExtractionRecipe && x.ContinuousCount >= 3.0);
        if (maxAffordableK >= 1 && !(bestCandidate is not null && hasHeavilySharedProcessor))
        {
            int lo = 1;
            int hi = maxAffordableK;

            // Poda pela incumbente já obtida (ex.: busca modular prévia): evita testar cópias K cujo lucro máximo <= bestCandidate.
            if (bestCandidate is not null)
            {
                var unitTp = SolveFixedMachineThroughputLp(catalog, request, unitCounts, buildSpace);
                if (unitTp.Success && unitTp.NetProfitPerSecond > Eps)
                {
                    int minNeededK = (int)System.Math.Floor(bestCandidate.NetProfitPerSecond / unitTp.NetProfitPerSecond + 1e-6) + 1;
                    lo = System.Math.Max(lo, minNeededK);
                }
            }

            while (lo <= hi)
            {
                OptimizationRunContext.EnforceResourceGuard(allowGc: true);
                int workerCap = activeRunCtrl?.GetEffectiveWorkerTarget() ?? 1;
                var probes = PickKaryProbes(lo, hi, workerCap);

                var batch = new List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)>();
                foreach (int probeK in probes)
                {
                    var scaledCounts = unitCounts.ToDictionary(kv => kv.Key, kv => kv.Value * probeK);
                    if (!evaluatedKeys.Add(BuildCanonicalCountsKey(scaledCounts)) || IsKnownFailedFullPlot(scaledCounts, pOpt)) continue;
                    batch.Add((scaledCounts, probeK, probeK));
                }

                if (batch.Count == 0) break;

                evaluatedCount += batch.Count;
                var results = EvaluateCountsBatchParallel(batch, catalog, request, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, activeRunCtrl);

                int highestValid = -1;
                int lowestInvalidAbove = int.MaxValue;
                foreach (var res in results)
                {
                    RecordFullPlotOutcome(res.Counts, pOpt, res.Candidate);
                    Consider(res.Candidate, res.RoutingDiag);
                    if (res.Candidate is not null && res.Candidate.Report.IsFullyValid)
                    {
                        phase3PlacedCounts.Add(res.Counts);
                        if (res.ProbeValue > bestModularK) bestModularK = res.ProbeValue;
                        if (res.ProbeValue > highestValid) highestValid = res.ProbeValue;
                    }
                    else if (res.Candidate?.Report.Placement is { } pl)
                    {
                        if (pl.UnplacedMachines.Count == 0)
                        {
                            phase3PlacedCounts.Add(res.Counts);
                            phase3RoutedFailCounts.Add(res.Counts);
                        }
                        else
                        {
                            phase3UnplacedCounts.Add(res.Counts);
                        }
                    }
                }
                foreach (var res in results)
                {
                    bool valid = res.Candidate is not null && res.Candidate.Report.IsFullyValid;
                    if (!valid && res.ProbeValue > highestValid && res.ProbeValue < lowestInvalidAbove)
                        lowestInvalidAbove = res.ProbeValue;
                }

                if (highestValid >= 0)
                {
                    lo = highestValid + 1;
                    if (lowestInvalidAbove < int.MaxValue)
                        hi = System.Math.Min(hi, lowestInvalidAbove - 1);
                }
                else
                {
                    hi = probes[0] - 1;
                }
            }
        }

        // 4. Candidato B: Arredondamento inteiro direto (floor) da solução LP (excelente para inventário assimétrico)
        // 3B. Candidato A2: Sonda rapida de capacidade fisica de posicionamento (sem rotear) e refinamento ate o teto real (ex.: 56 minas)
        var anchorEntry = unitCounts.OrderByDescending(kv => kv.Value).FirstOrDefault();
        int minRoutedFailAnchor = int.MaxValue;
        if (anchorEntry.Key is not null && anchorEntry.Value >= 2)
        {
            double lpAnchorCont = activePairs.First(x => x.Pair == anchorEntry.Key).ContinuousCount;
            int maxLpAnchor = (int)System.Math.Floor(lpAnchorCont + 1e-6);
            int bestAnchorCount = bestCandidate?.Report.Production.Allocations
                .FirstOrDefault(a => string.Equals(a.RecipeId, anchorEntry.Key.RecipeId, StringComparison.OrdinalIgnoreCase))
                ?.RoundedMachines ?? 0;

            var transportPieces = rOpt.TransportPieces ?? Array.Empty<TransportPieceDef>();

            Dictionary<RecipeMachinePair, int> BuildScaledCounts(int anchorCount, int maxGroupSize = 4)
            {
                // Escala a vazão antes de arredondar, para compartilhar processadores que ainda têm capacidade,
                // e garante divisões em potências exatas da aridade RoundRobin quando não há splitter de 1 célula.
                var counts = activePairs.ToDictionary(x => x.Pair, x => x.Pair == anchorEntry.Key
                    ? anchorCount
                    : System.Math.Max(1, (int)System.Math.Ceiling(x.ContinuousCount / lpAnchorCont * anchorCount - 1e-6)));
                foreach (var (processor, lineDemand) in linearLineDemand)
                    counts[processor] = System.Math.Max(counts[processor],
                        (int)System.Math.Ceiling(lineDemand * anchorCount / lpAnchorCont - 1e-6));
                ApplyBalancedRoundRobinCounts(counts, catalog, transportPieces, maxGroupSize);
                return counts;
            }

            bool IsSameScaledComposition(Dictionary<RecipeMachinePair, int> counts, int anchorCount) =>
                BuildScaledCounts(anchorCount).All(kv => counts.GetValueOrDefault(kv.Key) == kv.Value);

            var probePOpt = pOpt with { AnnealingSteps = 0 };
            var failedPlacementKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(
                phase3UnplacedCounts.Select(c => new KeyValuePair<string, byte>(BuildCanonicalCountsKey(c), 0)),
                StringComparer.Ordinal);
            bool CanPlaceAnchorCount(int anchorCount, PlotProfitOptimizer? targetOpt = null)
            {
                var counts = BuildScaledCounts(anchorCount);
                if (!IsWithinInventoryAndBudget(catalog, request, counts)) return false;
                string countKey = BuildCanonicalCountsKey(counts);
                if (failedPlacementKeys.ContainsKey(countKey)) return false;
                var runner = targetOpt ?? this;
                runner._probePlacementOnly = true;
                runner._lastProbeAllPlaced = false;
                try
                {
                    runner.EvaluatePhysicalIntegerCandidate(catalog, request, counts, buildSpace, ruleset, probePOpt, rOpt, effectivePhysics, moduleCopies: 1);
                    if (!runner._lastProbeAllPlaced)
                        failedPlacementKeys.TryAdd(countKey, 0);
                    return runner._lastProbeAllPlaced;
                }
                finally
                {
                    runner._probePlacementOnly = false;
                }
            }

            // Reaproveita limites de posicionamento/roteamento ja conhecidos da Fase 3
            int maxKnownPlaceable = bestAnchorCount;
            int minKnownUnplaceable = int.MaxValue;
            foreach (var cMap in phase3PlacedCounts)
                if (cMap.TryGetValue(anchorEntry.Key, out int aCnt) && IsSameScaledComposition(cMap, aCnt))
                    maxKnownPlaceable = System.Math.Max(maxKnownPlaceable, aCnt);
            foreach (var cMap in phase3UnplacedCounts)
                if (cMap.TryGetValue(anchorEntry.Key, out int aCnt) && IsSameScaledComposition(cMap, aCnt))
                    minKnownUnplaceable = System.Math.Min(minKnownUnplaceable, aCnt);
            foreach (var cMap in phase3RoutedFailCounts)
                if (cMap.TryGetValue(anchorEntry.Key, out int aCnt) && IsSameScaledComposition(cMap, aCnt))
                    minRoutedFailAnchor = System.Math.Min(minRoutedFailAnchor, aCnt);

            // Calcula o menor âncora cujo lucro LP ainda consegue superar o incumbent atual,
            // evitando sondar posicionamento ou rotear escalas incapazes de bater o melhor layout já verificado.
            int minProfitableAnchor = 1;
            if (bestCandidate is not null)
            {
                int bLo = 1, bHi = maxLpAnchor;
                minProfitableAnchor = maxLpAnchor + 1;
                while (bLo <= bHi)
                {
                    int mid = bLo + (bHi - bLo) / 2;
                    var midTp = SolveFixedMachineThroughputLp(catalog, request, BuildScaledCounts(mid), buildSpace);
                    if (midTp.Success && midTp.NetProfitPerSecond > bestCandidate.NetProfitPerSecond + 1e-6)
                    {
                        minProfitableAnchor = mid;
                        bHi = mid - 1;
                    }
                    else
                    {
                        bLo = mid + 1;
                    }
                }
            }
            int effectiveFloor = System.Math.Max(bestAnchorCount + 1, minProfitableAnchor);

            // Descobre em paralelo (k-aria) o maior numero de maquinas que fisicamente cabe abaixo do teto de roteamento
            int pHi = System.Math.Min(maxLpAnchor, System.Math.Min(minKnownUnplaceable - 1, minRoutedFailAnchor - 1));
            int maxPlaceableAnchor = System.Math.Min(maxKnownPlaceable, pHi);
            int pLo = maxKnownPlaceable >= pHi
                ? pHi + 1
                : System.Math.Max(effectiveFloor, maxPlaceableAnchor + 1);
            while (pLo <= pHi)
            {
                OptimizationRunContext.EnforceResourceGuard(allowGc: false);
                int workerCap = activeRunCtrl?.GetEffectiveWorkerTarget() ?? 1;
                var probes = PickKaryProbes(pLo, pHi, workerCap);
                var fits = new bool[probes.Count];

                if (probes.Count == 1 || activeRunCtrl is null || workerCap <= 1)
                {
                    using var _ = activeRunCtrl is not null && activeRunCtrl.ActiveWorkers == 0 ? activeRunCtrl.TrackActiveWork() : null;
                    for (int pi = 0; pi < probes.Count; pi++)
                        fits[pi] = CanPlaceAnchorCount(probes[pi], this);
                }
                else
                {
                    System.Threading.Tasks.Parallel.For(0, probes.Count,
                        new System.Threading.Tasks.ParallelOptions { CancellationToken = activeRunCtrl.Token },
                        pi =>
                        {
                            using var _ = OptimizationRunContext.Enter(activeRunCtrl);
                            activeRunCtrl.EnterWorkerSlot();
                            try
                            {
                                activeRunCtrl.EnforceResourceGuard(allowGc: false);
                                var workerOpt = new PlotProfitOptimizer(_lpSolver, _placementSolver, _routingSolver, _validationPipeline);
                                fits[pi] = CanPlaceAnchorCount(probes[pi], workerOpt);
                            }
                            finally
                            {
                                activeRunCtrl.ExitWorkerSlot();
                            }
                        });
                }

                int highestFit = -1;
                int lowestNoFitAbove = int.MaxValue;
                for (int pi = 0; pi < probes.Count; pi++)
                {
                    if (fits[pi])
                    {
                        if (probes[pi] > maxPlaceableAnchor) maxPlaceableAnchor = probes[pi];
                        if (probes[pi] > highestFit) highestFit = probes[pi];
                    }
                }
                for (int pi = 0; pi < probes.Count; pi++)
                {
                    if (!fits[pi] && probes[pi] > highestFit && probes[pi] < lowestNoFitAbove)
                        lowestNoFitAbove = probes[pi];
                }

                if (highestFit >= 0)
                {
                    pLo = highestFit + 1;
                    if (lowestNoFitAbove < int.MaxValue)
                        pHi = System.Math.Min(pHi, lowestNoFitAbove - 1);
                }
                else
                {
                    pHi = probes[0] - 1;
                }
            }

            if (maxPlaceableAnchor >= effectiveFloor)
            {
                int fracLo = effectiveFloor;
                int fracHi = maxPlaceableAnchor;
                bool firstFracWave = true;

                while (fracLo <= fracHi)
                {
                    OptimizationRunContext.EnforceResourceGuard(allowGc: true);
                    int workerCap = activeRunCtrl?.GetEffectiveWorkerTarget() ?? 1;
                    // Em cadeias densas com muitos estágios, limita a onda k-ária a no máximo 4 sondas
                    // simultâneas e inclui fracLo na 1ª onda para abortar rapidamente quando nem o piso roteia.
                    int waveWorkers = (fracHi - fracLo >= 5 && activePairs.Count >= 5)
                        ? System.Math.Min(workerCap, 4)
                        : workerCap;
                    List<int> probes;
                    if (firstFracWave && waveWorkers <= 1)
                        probes = [fracHi];
                    else
                    {
                        probes = PickKaryProbes(fracLo, fracHi, waveWorkers);
                        if ((bestCandidate is null || (firstFracWave && fracHi - fracLo >= 5)) && !probes.Contains(fracLo))
                            probes[0] = fracLo;
                        if (firstFracWave && minRoutedFailAnchor == int.MaxValue && !probes.Contains(fracHi))
                            probes[^1] = fracHi;
                    }
                    firstFracWave = false;

                    var batch = new List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)>();
                    var skippedSet = new HashSet<int>();
                    foreach (int aVal in probes)
                    {
                        var fracCounts = BuildScaledCounts(aVal);
                        if (!evaluatedKeys.Add(BuildCanonicalCountsKey(fracCounts)) || IsKnownFailedFullPlot(fracCounts, pOpt))
                        {
                            skippedSet.Add(aVal);
                            continue;
                        }
                        batch.Add((fracCounts, 1, aVal));
                    }

                    if (batch.Count == 0)
                    {
                        fracHi = probes[0] - 1;
                        continue;
                    }

                    evaluatedCount += batch.Count;
                    var results = EvaluateCountsBatchParallel(batch, catalog, request, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, activeRunCtrl);

                    int highestValid = -1;
                    int lowestInvalidAbove = int.MaxValue;
                    foreach (var res in results)
                    {
                        RecordFullPlotOutcome(res.Counts, pOpt, res.Candidate);
                        Consider(res.Candidate, res.RoutingDiag);
                        if (res.Candidate is not null && res.Candidate.Report.IsFullyValid)
                        {
                            if (res.ProbeValue > highestValid) highestValid = res.ProbeValue;
                        }
                        else if (res.Candidate is not null && res.Candidate.Report.Placement is { UnplacedMachines.Count: 0 })
                        {
                            minRoutedFailAnchor = System.Math.Min(minRoutedFailAnchor, res.ProbeValue);
                        }
                    }

                    foreach (var res in results)
                    {
                        bool valid = res.Candidate is not null && res.Candidate.Report.IsFullyValid;
                        if (!valid && res.ProbeValue > highestValid && res.ProbeValue < lowestInvalidAbove)
                            lowestInvalidAbove = res.ProbeValue;
                    }
                    foreach (int sk in skippedSet)
                    {
                        if (sk > highestValid && sk < lowestInvalidAbove)
                            lowestInvalidAbove = sk;
                    }

                    if (highestValid >= 0)
                    {
                        fracLo = highestValid + 1;
                        if (lowestInvalidAbove < int.MaxValue)
                            fracHi = System.Math.Min(fracHi, lowestInvalidAbove - 1);
                    }
                    else
                    {
                        fracHi = probes[0] - 1;
                    }
                }
            }
            // Uma escala que falhou com vários produtores pode caber com uma árvore maior.
            // Sonda uma única composição distinta quando há transporte empilhado cadastrado.
            if (ruleset.SupportsFreefall && request.FocusItemId is not null &&
                transportPieces.Any(piece => piece.StackSize > 1) && maxLpAnchor > bestAnchorCount)
            {
                double maxConsumerCount = activePairs.Where(entry => entry.Pair.Recipe.Inputs.Count > 0)
                    .Select(entry => entry.ContinuousCount).DefaultIfEmpty(0).Max();
                const int largeGroup = 8;
                if (maxConsumerCount > largeGroup - 1)
                {
                    int minimumAnchor = (int)System.Math.Floor((largeGroup - 1) * lpAnchorCont / maxConsumerCount) + 1;
                    int probe = System.Math.Max(bestAnchorCount + 1, minimumAnchor);
                    if (probe <= maxLpAnchor)
                    {
                        var counts = BuildScaledCounts(probe, maxGroupSize: largeGroup);
                        string key = BuildCountsKey(counts);
                        if (key != BuildCountsKey(BuildScaledCounts(probe)) &&
                            IsIntegerCandidateEconomicallyFeasible(catalog, request, counts, ruleset,
                                buildableArea, buildableVolume, request.CashBudget) &&
                            evaluatedKeys.Add(BuildCanonicalCountsKey(counts)))
                        {
                            var throughputBound = SolveFixedMachineThroughputLp(catalog, request, counts, buildSpace);
                            if (throughputBound.Success &&
                                throughputBound.NetProfitPerSecond > (bestCandidate?.NetProfitPerSecond ?? 0) + Eps)
                            {
                                evaluatedCount++;
                                Consider(EvaluatePhysicalIntegerCandidate(catalog, request, counts,
                                    buildSpace, ruleset, WithOpenCorridors(pOpt), rOpt, effectivePhysics, moduleCopies: 1));
                            }
                        }
                    }
                }
            }
        }

        var flooredCounts = new Dictionary<RecipeMachinePair, int>();
        foreach (var (pair, cont) in activePairs)
        {
            int fl = (int)System.Math.Floor(cont + 1e-6);
            if (fl >= 1) flooredCounts[pair] = fl;
        }

        if (flooredCounts.Count > 0 && IsWithinInventoryAndBudget(catalog, request, flooredCounts))
        {
            bool sameAsModular = bestModularK > 0
                && flooredCounts.Count == unitCounts.Count
                && flooredCounts.All(kv => unitCounts.TryGetValue(kv.Key, out int u) && u * bestModularK == kv.Value);

            if (!sameAsModular && evaluatedKeys.Add(BuildCanonicalCountsKey(flooredCounts)) && !IsKnownFailedFullPlot(flooredCounts, pOpt))
            {
                bool beatsIncumbent = bestCandidate is null;
                if (!beatsIncumbent)
                {
                    var flTp = SolveFixedMachineThroughputLp(catalog, request, flooredCounts, buildSpace);
                    beatsIncumbent = flTp.Success && flTp.NetProfitPerSecond > bestCandidate!.NetProfitPerSecond + 1e-6;
                }
                if (beatsIncumbent)
                {
                    evaluatedCount++;
                    var floorCand = EvaluatePhysicalIntegerCandidate(
                        catalog, request, flooredCounts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, moduleCopies: 1);
                    RecordFullPlotOutcome(flooredCounts, pOpt, floorCand);
                    Consider(floorCand);
                }
            }
        }

        // 4B. Busca Inteira Branch-and-Bound (MILP) sobre todo o catalogo sob orcamento/inventario/setup fracionario
        // Em catálogos que exigem árvores RoundRobin, evita disparar MILP não-balanceado quando já temos
        // incumbent válido sem restrição de orçamento/inventário (Fase 3B já cobriu as escalas balanceadas).
        bool catalogNeedsRoundRobin = rOpt.TransportPieces is { Count: > 0 } rrPiecesCheck &&
            activePairs.Any(x => !x.Pair.Recipe.IsExtractionRecipe && x.Pair.Recipe.Outputs.Keys.Any(outItem =>
            {
                string chId = catalog.Items.TryGetValue(outItem, out var iDef)
                    ? iDef.ChannelId
                    : FlowChannel.Solid.ToString().ToLowerInvariant();
                return RoundRobinFanoutGuide.DetectRequiredRoundRobinArity(rrPiecesCheck, chId) >= 2;
            }));
        bool shouldRunMilp = request.CashBudget.HasValue
            || request.InventoryOnly
            || bestCandidate is null
            || (!catalogNeedsRoundRobin && activePairs.Any(x => x.ContinuousCount < 1.0 - 1e-5));

        if (shouldRunMilp)
        {
            var triedKeys = new HashSet<string>(evaluatedKeys, StringComparer.Ordinal);
            var triedBudgets = new List<double>();
            var pending = new List<(double ProfitPerSec, Dictionary<RecipeMachinePair, int> Counts)>();

            void AddBbCandidates(double? budgetCap)
            {
                var found = SolveIntegerProfitCandidatesBranchAndBound(
                    catalog, request, pairs, buildSpace, ruleset, buildableArea, buildableVolume, budgetCap);
                foreach (var item in found)
                {
                    if (!IsWithinInventoryAndBudget(catalog, request, item.Counts)) continue;
                    string key = BuildCanonicalCountsKey(item.Counts);
                    if (triedKeys.Add(key))
                        pending.Add(item);
                }
                pending.Sort((a, b) => b.ProfitPerSec.CompareTo(a.ProfitPerSec));
            }

            AddBbCandidates(request.CashBudget);

            void EnqueueStepDownNeighbors(Dictionary<RecipeMachinePair, int> failedCounts, int unplacedCount = 0)
            {
                bool addedAny = false;
                void TryEnqueueReduced(Dictionary<RecipeMachinePair, int> reduced)
                {
                    if (!IsWithinInventoryAndBudget(catalog, request, reduced)) return;
                    string key = BuildCanonicalCountsKey(reduced);
                    if (!triedKeys.Add(key)) return;
                    if (!IsIntegerCandidateEconomicallyFeasible(catalog, request, reduced, ruleset, buildableArea, buildableVolume, request.CashBudget))
                        return;

                    var tp = SolveFixedMachineThroughputLp(catalog, request, reduced, buildSpace);
                    if (!tp.Success || tp.NetProfitPerSecond <= Eps) return;
                    if (bestCandidate is not null && tp.NetProfitPerSecond <= bestCandidate.NetProfitPerSecond + 1e-6)
                        return;

                    pending.Add((tp.NetProfitPerSecond, reduced));
                    addedAny = true;
                }

                int totalMach = failedCounts.Values.Sum();
                if (unplacedCount > 0 && totalMach > failedCounts.Count)
                {
                    double fitRatio = System.Math.Clamp((double)(totalMach - unplacedCount - 2) / totalMach, 0.20, 0.90);
                    foreach (double scale in new[] { fitRatio, fitRatio * 0.65, fitRatio * 0.35 })
                    {
                        var scaled = failedCounts.ToDictionary(
                            kv => kv.Key,
                            kv => System.Math.Max(1, (int)System.Math.Floor(kv.Value * scale + 1e-6)));
                        TryEnqueueReduced(scaled);
                    }
                    if (bestCandidate is null)
                        TryEnqueueReduced(failedCounts.ToDictionary(kv => kv.Key, _ => 1));
                }

                foreach (var kv in failedCounts.Where(kv => kv.Value > 1).OrderByDescending(kv => kv.Value).Take(3))
                {
                    int jump = unplacedCount > 0 ? System.Math.Max(1, unplacedCount) : System.Math.Max(1, kv.Value / 4);
                    var reduced = new Dictionary<RecipeMachinePair, int>(failedCounts)
                    {
                        [kv.Key] = System.Math.Max(1, kv.Value - jump)
                    };
                    TryEnqueueReduced(reduced);
                }
                if (addedAny)
                    pending.Sort((a, b) => b.ProfitPerSec.CompareTo(a.ProfitPerSec));
            }

            int milpPhysicalTried = 0;
            int milpRoutedTried = 0;
            int anchorTotal = activePairs.Sum(x => (int)System.Math.Ceiling(x.ContinuousCount));
            int maxMilpPhysicalTrials = anchorTotal >= 150 ? 8 : 24;
            int maxMilpRoutedTrials = anchorTotal >= 150 ? 4 : 10;
            var runCtrl = OptimizationRunContext.Current;
            var milpWorkQueueLock = new object();
            int workerCount = runCtrl is not null ? System.Math.Max(1, runCtrl.GetEffectiveWorkerTarget()) : 1;
            int activePoolWorkers = 0;

            bool TryDequeueNextMilp(out (double ProfitPerSec, Dictionary<RecipeMachinePair, int> Counts) nextItem)
            {
                lock (milpWorkQueueLock)
                {
                    while (pending.Count > 0 && milpPhysicalTried < maxMilpPhysicalTrials && milpRoutedTried < maxMilpRoutedTrials)
                    {
                        var item = pending[0];
                        pending.RemoveAt(0);
                        if (bestCandidate is not null && item.ProfitPerSec <= bestCandidate.NetProfitPerSecond + 1e-6)
                        {
                            pending.Clear();
                            break;
                        }
                        if (!request.CashBudget.HasValue && !request.InventoryOnly &&
                            bestCandidate is not null && anchorEntry.Key is not null && minRoutedFailAnchor < int.MaxValue &&
                            item.Counts.Count == unitCounts.Count &&
                            item.Counts.TryGetValue(anchorEntry.Key, out int nextAnchorCount) &&
                            nextAnchorCount >= minRoutedFailAnchor &&
                            unitCounts.Keys.All(item.Counts.ContainsKey))
                            continue;

                        milpPhysicalTried++;
                        evaluatedCount++;
                        activePoolWorkers++;
                        nextItem = item;
                        return true;
                    }
                }
                nextItem = default;
                return false;
            }

            void ProcessMilpOutcome(
                Dictionary<RecipeMachinePair, int> counts,
                EvaluatedCandidate? cand,
                double rejInfra,
                double rejOverrun,
                string? rejReason,
                IReadOnlyDictionary<string, string>? rDiag)
            {
                lock (milpWorkQueueLock)
                {
                    activePoolWorkers--;
                    if (runCtrl?.Token.IsCancellationRequested == true)
                    {
                        System.Threading.Monitor.PulseAll(milpWorkQueueLock);
                        return;
                    }
                    _lastBudgetRejectedInfraCost = rejInfra;
                    _lastBudgetRejectedOverrun = rejOverrun;
                    _lastRejectReason = rejReason;
                    if (cand?.Report.Routing is not null) milpRoutedTried++;
                    Consider(cand, rDiag ?? new Dictionary<string, string>());

                    if (cand is null || !cand.Report.IsFullyValid)
                    {
                        int unpCount = cand is null ? 0 : (cand.Report.Placement?.UnplacedMachines.Count ?? -1);
                        EnqueueStepDownNeighbors(counts, unpCount);
                    }

                    if (cand is null && rejInfra > 0.0 && request.CashBudget is { } rawBudget)
                    {
                        double[] targetBudgets =
                        [
                            System.Math.Max(0.0, rawBudget - rejOverrun - 1.0),
                            System.Math.Max(0.0, rawBudget - rejInfra)
                        ];
                        foreach (double adjustedBudget in targetBudgets)
                        {
                            if (adjustedBudget > 0.0 && triedBudgets.Count < 4 &&
                                !triedBudgets.Any(b => System.Math.Abs(b - adjustedBudget) < 1.0))
                            {
                                triedBudgets.Add(adjustedBudget);
                                AddBbCandidates(adjustedBudget);
                            }
                        }
                    }
                    System.Threading.Monitor.PulseAll(milpWorkQueueLock);
                }
            }

            if (workerCount <= 1 || runCtrl is null)
            {
                while (TryDequeueNextMilp(out var item))
                {
                    OptimizationRunContext.EnforceResourceGuard(allowGc: true);
                    _lastBudgetRejectedInfraCost = 0.0;
                    _lastBudgetRejectedOverrun = 0.0;
                    _lastRejectReason = null;
                    var cand = EvaluatePhysicalIntegerCandidate(
                        catalog, request, item.Counts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, moduleCopies: 1);
                    var dSnap = cand?.Report.Routing is not null
                        ? new Dictionary<string, string>(PathFinder3DRouter.LastNetDiagnostics, StringComparer.OrdinalIgnoreCase)
                        : null;
                    ProcessMilpOutcome(item.Counts, cand, _lastBudgetRejectedInfraCost, _lastBudgetRejectedOverrun, _lastRejectReason, dSnap);
                }
            }
            else
            {
                var poolTasks = new System.Threading.Tasks.Task[workerCount];
                for (int wi = 0; wi < workerCount; wi++)
                {
                    poolTasks[wi] = System.Threading.Tasks.Task.Run(() =>
                    {
                        using var _ = OptimizationRunContext.Enter(runCtrl);
                        while (!runCtrl.Token.IsCancellationRequested)
                        {
                            (double ProfitPerSec, Dictionary<RecipeMachinePair, int> Counts) item;
                            if (!TryDequeueNextMilp(out item))
                            {
                                lock (milpWorkQueueLock)
                                {
                                    if (pending.Count == 0 && activePoolWorkers == 0) break;
                                    if (milpPhysicalTried >= maxMilpPhysicalTrials || milpRoutedTried >= maxMilpRoutedTrials) break;
                                    System.Threading.Monitor.Wait(milpWorkQueueLock, 50);
                                }
                                continue;
                            }

                            runCtrl.EnterWorkerSlot();
                            EvaluatedCandidate? cand = null;
                            IReadOnlyDictionary<string, string>? dSnap = null;
                            double rInf = 0.0, rOvr = 0.0;
                            string? rRej = null;
                            try
                            {
                                runCtrl.EnforceResourceGuard(allowGc: false);
                                var wOpt = new PlotProfitOptimizer(_lpSolver, _placementSolver, _routingSolver, _validationPipeline);
                                cand = wOpt.EvaluatePhysicalIntegerCandidate(
                                    catalog, request, item.Counts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, moduleCopies: 1);
                                rInf = wOpt._lastBudgetRejectedInfraCost;
                                rOvr = wOpt._lastBudgetRejectedOverrun;
                                rRej = wOpt._lastRejectReason;
                                if (cand?.Report.Routing is not null)
                                    dSnap = new Dictionary<string, string>(PathFinder3DRouter.LastNetDiagnostics, StringComparer.OrdinalIgnoreCase);
                            }
                            finally
                            {
                                runCtrl.ExitWorkerSlot();
                                ProcessMilpOutcome(item.Counts, cand, rInf, rOvr, rRej, dSnap);
                            }
                        }
                    }, runCtrl.Token);
                }
                try
                {
                    System.Threading.Tasks.Task.WaitAll(poolTasks);
                }
                catch (AggregateException ae) when (runCtrl.Token.IsCancellationRequested || ae.InnerExceptions.All(e => e is OperationCanceledException))
                {
                    runCtrl.Token.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(runCtrl.Token);
                }
            }
        }
        // 5. Fallback caso o módulo unitário seja maior que o inventário: tenta 1 máquina de cada receita ativa se couber no orçamento
        if (bestCandidate is null)
        {
            var singleCounts = activePairs.ToDictionary(x => x.Pair, _ => 1);
            if (IsWithinInventoryAndBudget(catalog, request, singleCounts) && evaluatedKeys.Add(BuildCanonicalCountsKey(singleCounts)))
            {
                evaluatedCount++;
                Consider(EvaluatePhysicalIntegerCandidate(
                    catalog, request, singleCounts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, moduleCopies: 1));
            }
        }

        if (bestCandidate is null)
            return new PhysicalSearchResult(null, evaluatedCount,
                BuildInitialBlockedUpgradeRecommendations(catalog, request, unitCounts));

        if (!ReferenceEquals(bestCandidate, initialIncumbent))
        {
            var allocations = bestCandidate.Report.Production.Allocations;
            if (allocations.Any(a => System.Math.Ceiling(a.ExactMachines - 1e-6) < a.RoundedMachines))
            {
                // Uma proporção arredondada pode deixar várias máquinas ociosas.
                // Recalcula as quantidades a partir da vazão validada e deixa mais espaço entre as peças.
                var pairsByAllocation = pairs.ToDictionary(p => (p.RecipeId, p.MachineId));
                var batch = new List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)>();
                var compactKeys = new HashSet<string>(StringComparer.Ordinal);
                for (int scale = 1; scale <= System.Math.Min(4, request.MaxModuleCopiesToSearch); scale++)
                {
                    if (scale * bestCandidate.NetProfitPerSecond > profitBoundPerSecond + 1e-6)
                        break;
                    var counts = allocations.ToDictionary(
                        a => pairsByAllocation[(a.RecipeId, a.MachineId)],
                        a => System.Math.Max(1, (int)System.Math.Ceiling(a.ExactMachines * scale - 1e-6)));
                    ApplyBalancedRoundRobinCounts(counts, catalog, rOpt.TransportPieces ?? Array.Empty<TransportPieceDef>(), maxGroupSize: 4);
                    // Evita retestar escalas monolíticas iguais ou maiores que um ponto já comprovadamente falho no roteamento
                    if (anchorEntry.Key is not null && minRoutedFailAnchor < int.MaxValue &&
                        counts.TryGetValue(anchorEntry.Key, out int scaledAnchor) && scaledAnchor >= minRoutedFailAnchor)
                        continue;
                    if (IsIntegerCandidateEconomicallyFeasible(catalog, request, counts, ruleset, buildableArea, buildableVolume, request.CashBudget) &&
                        evaluatedKeys.Add(BuildCanonicalCountsKey(counts)) &&
                        compactKeys.Add(BuildCanonicalCountsKey(counts)))
                        batch.Add((counts, 1, scale));
                }

                if (batch.Count > 0)
                {
                    evaluatedCount += batch.Count;
                    foreach (var trial in EvaluateCountsBatchParallel(batch, catalog, request, buildSpace, ruleset,
                        WithOpenCorridors(pOpt), rOpt, effectivePhysics, activeRunCtrl))
                        Consider(trial.Candidate, trial.RoutingDiag);
                }
            }

            if (pOpt.UseRepeatableModules)
                bestCandidate = RepeatRoutedModule(catalog, request, buildSpace, ruleset, rOpt, pairs,
                    bestCandidate, profitBoundPerSecond, buildableArea, buildableVolume, ref evaluatedCount);
        }

        var upgrades = BuildUpgradeRecommendations(
            catalog, request, bestCandidate, activePairs, unitCounts,
            maxAffordableK, bestModularK, buildSpace, ruleset);

        return new PhysicalSearchResult(bestCandidate, evaluatedCount, upgrades);
    }

    private static PlacementOptions WithOpenCorridors(PlacementOptions options) => options with
    {
        CorridorSpacing = System.Math.Max(2, options.CorridorSpacing),
        CompactnessWeight = options.CompactnessWeight * 0.3
    };

    /// <summary>
    /// Calcula o limite superior geométrico de cópias de um retângulo <paramref name="boxW"/>×<paramref name="boxZ"/>
    /// dentro de uma área <paramref name="plotW"/>×<paramref name="plotZ"/>, considerando rotações de 0° e 90°
    /// e encaixe misto na faixa sobrante.
    /// </summary>
    internal static int ComputeMaxTilingCopies2D(int plotW, int plotZ, int boxW, int boxZ)
    {
        if (boxW <= 0 || boxZ <= 0 || plotW <= 0 || plotZ <= 0) return 0;
        int best = 0;
        for (int rot = 0; rot < 2; rot++)
        {
            int w = rot == 0 ? boxW : boxZ;
            int z = rot == 0 ? boxZ : boxW;
            int nx = plotW / w;
            int nz = plotZ / z;
            int grid = nx * nz;
            if (grid == 0) continue;
            int remX = plotW - nx * w;
            int remZ = plotZ - nz * z;
            int extraX = remX >= z ? (remX / z) * (plotZ / w) : 0;
            int extraZ = remZ >= w ? (remZ / w) * (plotW / z) : 0;
            best = System.Math.Max(best, grid + System.Math.Max(extraX, extraZ));
        }
        return System.Math.Max(1, best);
    }

    private static string BuildCountsKey(Dictionary<RecipeMachinePair, int> counts) =>
        string.Join("|", counts
            .Where(kv => kv.Value > 0)
            .OrderBy(kv => kv.Key.RecipeId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(kv => kv.Key.MachineId, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key.RecipeId}@{kv.Key.MachineId}={kv.Value}"));

    /// <summary>
    /// Gera assinatura física canônica de uma receita em uma máquina, ignorando diferenças apenas de nome
    /// entre receitas espelhadas (ex.: inversão de slots equivalentes) para deduplicar buscas MILP e físicas.
    /// </summary>
    internal static string ComputeCanonicalRecipeSignature(RecipeDef recipe, string machineId)
    {
        string ins = string.Join(",", recipe.Inputs
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key.ToLowerInvariant()}:{kv.Value:G9}"));
        string outs = string.Join(",", recipe.Outputs
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key.ToLowerInvariant()}:{kv.Value:G9}"));
        return $"{machineId.ToLowerInvariant()}|{recipe.DurationSeconds:G9}|{recipe.ExtraPower:G9}|{(recipe.PreserveStacks ? 1 : 0)}|{recipe.InputPositions.Count}|{ins}=>{outs}";
    }

    internal static string BuildCanonicalCountsKey(Dictionary<RecipeDef, int> counts, Func<RecipeDef, string> machineIdOf)
    {
        var merged = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (rec, qty) in counts)
        {
            if (qty <= 0) continue;
            string sig = ComputeCanonicalRecipeSignature(rec, machineIdOf(rec));
            merged[sig] = merged.GetValueOrDefault(sig) + qty;
        }
        return string.Join("|", merged.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static string BuildCanonicalCountsKey(Dictionary<RecipeMachinePair, int> counts)
    {
        var merged = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (pair, qty) in counts)
        {
            if (qty <= 0) continue;
            string sig = ComputeCanonicalRecipeSignature(pair.Recipe, pair.MachineId);
            merged[sig] = merged.GetValueOrDefault(sig) + qty;
        }
        return string.Join("|", merged.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static Dictionary<RecipeMachinePair, int> CollapseEquivalentMirrorPairs(Dictionary<RecipeMachinePair, int> counts)
    {
        var bySig = new Dictionary<string, (RecipeMachinePair Rep, int Qty)>(StringComparer.Ordinal);
        foreach (var (pair, qty) in counts)
        {
            if (qty <= 0) continue;
            string sig = ComputeCanonicalRecipeSignature(pair.Recipe, pair.MachineId);
            if (!bySig.TryGetValue(sig, out var existing))
                bySig[sig] = (pair, qty);
            else
            {
                var rep = string.Compare(pair.RecipeId, existing.Rep.RecipeId, StringComparison.OrdinalIgnoreCase) < 0
                    ? pair : existing.Rep;
                bySig[sig] = (rep, existing.Qty + qty);
            }
        }
        return bySig.Values.ToDictionary(v => v.Rep, v => v.Qty);
    }

    private bool IsIntegerCandidateEconomicallyFeasible(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        Dictionary<RecipeMachinePair, int> counts,
        GameRuleset ruleset,
        double buildableArea,
        double buildableVolume,
        double? budgetCap)
    {
        if (counts.Count == 0) return false;
        var byMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        double totalArea = 0.0;
        double totalVol = 0.0;

        foreach (var (pair, qty) in counts)
        {
            if (qty <= 0) continue;
            byMachine[pair.MachineId] = byMachine.GetValueOrDefault(pair.MachineId) + qty;
            totalArea += qty * (double)(pair.Machine.Size.X * pair.Machine.Size.Z);
            totalVol += qty * (double)pair.Machine.Size.X * pair.Machine.Size.Y * pair.Machine.Size.Z;
        }

        if (byMachine.Count == 0) return false;
        if (ruleset.Is3D ? totalVol > buildableVolume + 1e-6 : totalArea > buildableArea + 1e-6)
            return false;

        double totalSpend = 0.0;
        foreach (var (mId, qty) in byMachine)
        {
            var mDef = catalog.Machines[mId];
            if (mDef.MaxCountPerPlot.HasValue && qty > mDef.MaxCountPerPlot.Value)
                return false;
            int owned = request.MachineInventory.GetValueOrDefault(mId, 0);
            if (request.InventoryOnly)
            {
                if (qty > owned) return false;
            }
            else
            {
                int toBuy = System.Math.Max(0, qty - owned);
                totalSpend += toBuy * mDef.EstimateUnitMoneyCost(catalog);
            }
        }

        return request.InventoryOnly || !budgetCap.HasValue || totalSpend <= budgetCap.Value + 1e-6;
    }

    private sealed record BbNode(
        Dictionary<int, (double Min, double Max)> Bounds,
        double UpperBoundProfit,
        Dictionary<int, double> Solution);

    private List<(double ProfitPerSec, Dictionary<RecipeMachinePair, int> Counts)> SolveIntegerProfitCandidatesBranchAndBound(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        double buildableArea,
        double buildableVolume,
        double? budgetCap,
        int maxNodes = 160,
        int maxSolutions = 8)
    {
        var results = new List<(double ProfitPerSec, Dictionary<RecipeMachinePair, int> Counts)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        const int topKKeep = 6;
        double GetPruneThreshold() => results.Count < topKKeep
            ? 0.0
            : results.OrderByDescending(r => r.ProfitPerSec).ElementAt(topKKeep - 1).ProfitPerSec * 0.9999;

        void TryRecordCounts(Dictionary<RecipeMachinePair, int> rawCounts)
        {
            var collapsedRaw = CollapseEquivalentMirrorPairs(rawCounts);
            if (!IsIntegerCandidateEconomicallyFeasible(catalog, request, collapsedRaw, ruleset, buildableArea, buildableVolume, budgetCap))
                return;

            string key = BuildCanonicalCountsKey(collapsedRaw);
            if (!seenKeys.Add(key)) return;

            var tp = SolveFixedMachineThroughputLp(catalog, request, collapsedRaw);
            if (!tp.Success || tp.NetProfitPerSecond <= Eps) return;

            // Remove pares com uso zero para nao desperdicarmos orcamento/espaco
            var trimmed = new Dictionary<RecipeMachinePair, int>();
            foreach (var (pair, qty) in collapsedRaw)
            {
                if (tp.ActiveMachines.TryGetValue(pair, out double used) && used > 1e-7)
                    trimmed[pair] = qty;
            }
            var finalCounts = trimmed.Count > 0 ? CollapseEquivalentMirrorPairs(trimmed) : collapsedRaw;
            string trimmedKey = BuildCanonicalCountsKey(finalCounts);
            if (trimmedKey != key)
            {
                if (!seenKeys.Add(trimmedKey)) return;
                if (!IsIntegerCandidateEconomicallyFeasible(catalog, request, finalCounts, ruleset, buildableArea, buildableVolume, budgetCap))
                    return;
            }

            results.Add((tp.NetProfitPerSecond, finalCounts));
        }

        void TryPrimalHeuristics(Dictionary<int, double> sol)
        {
            // 1. Floor puro
            var floored = new Dictionary<RecipeMachinePair, int>();
            foreach (var (idx, val) in sol)
            {
                int q = (int)System.Math.Floor(val + 1e-6);
                if (q > 0) floored[pairs[idx]] = q;
            }
            if (floored.Count > 0) TryRecordCounts(floored);

            // 2. Arredonda setups (<1) para 1 e reduz produtores (>1) ate caber no orcamento
            var chain = new Dictionary<RecipeMachinePair, int>();
            foreach (var (idx, val) in sol)
            {
                if (val <= 1e-7) continue;
                int q = val < 1.0 ? 1 : (int)System.Math.Floor(val + 1e-6);
                if (q > 0) chain[pairs[idx]] = q;
            }
            if (chain.Count > 0)
            {
                int guard = 0;
                while (!IsIntegerCandidateEconomicallyFeasible(catalog, request, chain, ruleset, buildableArea, buildableVolume, budgetCap) && guard++ < 64)
                {
                    var reducible = chain
                        .Where(kv => kv.Value > 1)
                        .OrderByDescending(kv => kv.Value)
                        .ThenByDescending(kv => catalog.Machines[kv.Key.MachineId].EstimateUnitMoneyCost(catalog))
                        .FirstOrDefault();
                    if (reducible.Key is null) break;
                    chain[reducible.Key] = reducible.Value - 1;
                }
                TryRecordCounts(chain);
            }
        }

        var rootLp = SolveGlobalProfitUpperBoundLp(catalog, request, pairs, buildSpace, ruleset, buildableArea, buildableVolume, null, budgetCap);
        if (!rootLp.Success || rootLp.ProfitPerSecond <= Eps || rootLp.ContinuousCounts.Count == 0)
            return results;

        var pq = new PriorityQueue<BbNode, double>();
        pq.Enqueue(new BbNode(new Dictionary<int, (double Min, double Max)>(), rootLp.ProfitPerSecond, rootLp.ContinuousCounts), -rootLp.ProfitPerSecond);

        int nodesSolved = 1;
        while (pq.Count > 0 && nodesSolved < maxNodes)
        { OptimizationRunContext.ThrowIfCancellationRequested(); if (nodesSolved == 0 || (nodesSolved % 25) == 0) { OptimizationRunContext.SetPhase($"MILP: nó {nodesSolved}/{maxNodes} (fila={pq.Count})..."); if (nodesSolved > 0 && (nodesSolved % 100) == 0) OptimizationRunContext.Log($"MILP_PROGRESS nodes={nodesSolved}/{maxNodes} queue={pq.Count}"); }
            var node = pq.Dequeue();
            if (results.Count >= topKKeep && node.UpperBoundProfit <= GetPruneThreshold())
                break;

            int branchIdx = -1;
            double bestBranchScore = -1.0;

            foreach (var (idx, val) in node.Solution)
            {
                if (val <= 1e-7) continue;
                bool isFrac = val < 1.0
                    ? (val < 1.0 - 1e-5)
                    : (System.Math.Abs(val - System.Math.Round(val)) > 1e-4);
                if (!isFrac) continue;

                double unitPrice = catalog.Machines[pairs[idx].MachineId].EstimateUnitMoneyCost(catalog);
                double score = val < 1.0
                    ? 1e12 + (1.0 - val) * System.Math.Max(100.0, unitPrice)
                    : System.Math.Min(val - System.Math.Floor(val), System.Math.Ceiling(val) - val) * System.Math.Max(10.0, unitPrice) + unitPrice * 0.01;

                if (score > bestBranchScore)
                {
                    bestBranchScore = score;
                    branchIdx = idx;
                }
            }

            if (branchIdx < 0)
            {
                var exactInt = new Dictionary<RecipeMachinePair, int>();
                foreach (var (idx, val) in node.Solution)
                {
                    int q = (int)System.Math.Round(val);
                    if (q > 0) exactInt[pairs[idx]] = q;
                }
                TryRecordCounts(exactInt);
                continue;
            }

            TryPrimalHeuristics(node.Solution);

            double fracVal = node.Solution[branchIdx];
            double loCap = System.Math.Floor(fracVal);
            double hiFloor = System.Math.Ceiling(fracVal);

            // Ramo 1: x[branchIdx] <= floor(val)
            bool canLeft = !node.Bounds.TryGetValue(branchIdx, out var existingB) || existingB.Min <= loCap + 1e-9;
            if (canLeft && nodesSolved < maxNodes)
            {
                var leftBounds = new Dictionary<int, (double Min, double Max)>(node.Bounds);
                double curMin = existingB.Min;
                double curMax = node.Bounds.ContainsKey(branchIdx) ? existingB.Max : double.PositiveInfinity;
                leftBounds[branchIdx] = (curMin, System.Math.Min(curMax, loCap));

                var leftLp = SolveGlobalProfitUpperBoundLp(catalog, request, pairs, buildSpace, ruleset, buildableArea, buildableVolume, leftBounds, budgetCap);
                nodesSolved++;
                if (leftLp.Success && leftLp.ProfitPerSecond > Eps &&
                    (results.Count < topKKeep || leftLp.ProfitPerSecond > GetPruneThreshold()))
                {
                    pq.Enqueue(new BbNode(leftBounds, leftLp.ProfitPerSecond, leftLp.ContinuousCounts), -leftLp.ProfitPerSecond);
                }
            }

            // Ramo 2: x[branchIdx] >= ceil(val)
            bool canRight = !node.Bounds.TryGetValue(branchIdx, out var existingB2) || existingB2.Max >= hiFloor - 1e-9;
            if (canRight && nodesSolved < maxNodes)
            {
                var rightBounds = new Dictionary<int, (double Min, double Max)>(node.Bounds);
                double curMin = node.Bounds.ContainsKey(branchIdx) ? existingB2.Min : 0.0;
                double curMax = node.Bounds.ContainsKey(branchIdx) ? existingB2.Max : double.PositiveInfinity;
                rightBounds[branchIdx] = (System.Math.Max(curMin, hiFloor), curMax);

                var rightLp = SolveGlobalProfitUpperBoundLp(catalog, request, pairs, buildSpace, ruleset, buildableArea, buildableVolume, rightBounds, budgetCap);
                nodesSolved++;
                if (rightLp.Success && rightLp.ProfitPerSecond > Eps &&
                    (results.Count < topKKeep || rightLp.ProfitPerSecond > GetPruneThreshold()))
                {
                    pq.Enqueue(new BbNode(rightBounds, rightLp.ProfitPerSecond, rightLp.ContinuousCounts), -rightLp.ProfitPerSecond);
                }
            }
        }

        return results
            .OrderByDescending(x => x.ProfitPerSec)
            .Take(maxSolutions)
            .ToList();
    }

    private (bool Success, double ProfitPerSecond, Dictionary<int, double> ContinuousCounts, string[] SoldItems) SolveGlobalProfitUpperBoundLp(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        List<RecipeMachinePair> pairs,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        double buildableArea,
        double buildableVolume,
        Dictionary<int, (double Min, double Max)>? pairBounds = null,
        double? cashBudgetOverride = null)
    {
        var lp = new LinearProgram(OptimizationSense.Maximize);
        var producedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in catalog.Items.Keys) allTokens.Add(id);

        // 1. Variáveis de receitas/máquinas
        var pairVarIndices = new int[pairs.Count];
        var pairsByMachine = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < pairs.Count; i++)
        {
            var p = pairs[i];
            double powerCost = (p.Machine.PowerUsage + p.Recipe.ExtraPower) * request.EnergyCostPerUnit;
            pairVarIndices[i] = lp.AddVariable($"m[{p.RecipeId}@{p.MachineId}]", -powerCost - 1e-5);
            if (pairBounds is not null && pairBounds.TryGetValue(i, out var pb))
            {
                if (pb.Min > 0.0)
                    lp.AddConstraint($"pb_min[{i}]", new Dictionary<int, double> { [pairVarIndices[i]] = 1.0 }, ConstraintSense.GreaterOrEqual, pb.Min);
                if (double.IsFinite(pb.Max))
                    lp.AddConstraint($"pb_max[{i}]", new Dictionary<int, double> { [pairVarIndices[i]] = 1.0 }, ConstraintSense.LessOrEqual, pb.Max);
            }

            if (!pairsByMachine.TryGetValue(p.MachineId, out var list))
            {
                list = new List<int>();
                pairsByMachine[p.MachineId] = list;
            }
            list.Add(pairVarIndices[i]);

            foreach (var inp in p.Recipe.Inputs.Keys) allTokens.Add(inp);
            foreach (var outp in p.Recipe.Outputs.Keys)
            {
                allTokens.Add(outp);
                producedTokens.Add(outp);
            }
        }

        // 2. Split Inventário (owned) + Compra (bought) por tipo de máquina
        var boughtVarsByMachine = new Dictionary<string, (int VarIdx, double UnitPrice)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (machineId, varList) in pairsByMachine)
        {
            int ownedQty = request.MachineInventory.GetValueOrDefault(machineId, 0);
            var machineDef = catalog.Machines[machineId];
            double unitPrice = machineDef.EstimateUnitMoneyCost(catalog);

            var coefs = new Dictionary<int, double>();
            foreach (var vIdx in varList) coefs[vIdx] = 1.0;

            if (request.InventoryOnly)
            {
                int capQty = machineDef.MaxCountPerPlot.HasValue ? System.Math.Min(ownedQty, machineDef.MaxCountPerPlot.Value) : ownedQty;
                lp.AddConstraint($"inv_only[{machineId}]", coefs, ConstraintSense.LessOrEqual, capQty);
            }
            else
            {
                if (ownedQty > 0)
                {
                    int ownedVar = lp.AddVariable($"owned[{machineId}]", 0.0);
                    coefs[ownedVar] = -1.0;
                    lp.AddConstraint($"inv_cap[{machineId}]",
                        new Dictionary<int, double> { [ownedVar] = 1.0 },
                        ConstraintSense.LessOrEqual,
                        ownedQty);
                }

                int boughtVar = lp.AddVariable($"bought[{machineId}]", -1e-6 * System.Math.Max(1.0, unitPrice));
                coefs[boughtVar] = -1.0;
                boughtVarsByMachine[machineId] = (boughtVar, unitPrice);

                lp.AddConstraint($"mach_split[{machineId}]", coefs, ConstraintSense.Equal, 0.0);
                if (machineDef.MaxCountPerPlot.HasValue) lp.AddConstraint($"plot_lim[{machineId}]", varList.ToDictionary(idx => idx, _ => 1.0), ConstraintSense.LessOrEqual, machineDef.MaxCountPerPlot.Value);
            }
        }

        // 3. Restrição de Orçamento em dinheiro
        double? effectiveLpBudget = cashBudgetOverride ?? request.CashBudget;
        if (!request.InventoryOnly && effectiveLpBudget.HasValue)
        {
            var budgetCoefs = new Dictionary<int, double>();
            foreach (var (_, (boughtVar, price)) in boughtVarsByMachine)
            {
                if (price > 0.0) budgetCoefs[boughtVar] = price;
            }
            if (budgetCoefs.Count > 0)
                lp.AddConstraint("cash_budget", budgetCoefs, ConstraintSense.LessOrEqual, effectiveLpBudget.Value);
        }

        // 4. Pontes lineares para tags '@'
        var tagBridges = new List<(int VarIdx, string ConcreteId, string TagToken, bool IsInput)>();
        var concreteProducedByTag = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in allTokens.Where(TagSet.IsReferenceSelector).ToList())
        {
            var matches = catalog.FindItemsMatchingReference(token);
            bool usedIn = pairs.Any(p => p.Recipe.Inputs.ContainsKey(token));
            bool usedOut = producedTokens.Contains(token);

            foreach (var item in matches)
            {
                if (usedIn)
                    tagBridges.Add((lp.AddVariable($"tin[{item.Id}->{token}]", 0.0), item.Id, token, true));
                if (usedOut)
                {
                    tagBridges.Add((lp.AddVariable($"tout[{token}->{item.Id}]", 0.0), item.Id, token, false));
                    concreteProducedByTag.Add(item.Id);
                }
            }
        }

        // 5. Variáveis de fornecimento externo (raw), venda (sell) e sobra (surplus)
        var rawVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sellVars = new Dictionary<string, (int VarIdx, double UnitVal)>(StringComparer.OrdinalIgnoreCase);
        var surplusVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in allTokens.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            if (TagSet.IsReferenceSelector(token)) continue;

            catalog.Items.TryGetValue(token, out var itemDef);
            double unitValue = itemDef?.EstimateTotalMoneyValue(catalog) ?? 0.0;
            double rawUnitCost = request.RawSupplyCosts.TryGetValue(token, out var explicitCost) ? explicitCost : unitValue;

            bool isExplicitRaw = itemDef is { IsRawResource: true };
            bool hasProducer = producedTokens.Contains(token) || concreteProducedByTag.Contains(token);
            bool canImportRaw = !hasProducer || isExplicitRaw || request.RawSupplyLimits.ContainsKey(token);

            if (canImportRaw)
            {
                rawVars[token] = lp.AddVariable($"raw[{token}]", -rawUnitCost - 1e-6);
                if (request.RawSupplyLimits.TryGetValue(token, out var rawLimit))
                {
                    lp.AddConstraint($"raw_lim[{token}]",
                        new Dictionary<int, double> { [rawVars[token]] = 1.0 },
                        ConstraintSense.LessOrEqual,
                        rawLimit);
                }
            }

            // Só gera receita de venda se o item for produzido por alguma receita (impede arbitragem infinita)
            bool matchesFocus = string.IsNullOrEmpty(request.FocusItemId)
                || string.Equals(token, request.FocusItemId, StringComparison.OrdinalIgnoreCase);

            if (hasProducer && !isExplicitRaw && matchesFocus && unitValue > 0.0)
            {
                sellVars[token] = (lp.AddVariable($"sell[{token}]", unitValue), unitValue);
            }

            surplusVars[token] = lp.AddVariable($"surplus[{token}]", -1e-7);
        }

        // 6. Conservação de massa por item/tag
        foreach (var token in allTokens.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            var coefs = new Dictionary<int, double>();

            for (int i = 0; i < pairs.Count; i++)
            {
                var p = pairs[i];
                double net = 0.0;
                if (p.Recipe.Outputs.TryGetValue(token, out var oq)) net += oq;
                if (p.Recipe.Inputs.TryGetValue(token, out var iq)) net -= iq;
                if (System.Math.Abs(net) > 1e-15)
                    coefs[pairVarIndices[i]] = net * p.CyclesPerSec;
            }

            foreach (var b in tagBridges)
            {
                if (b.IsInput)
                {
                    if (string.Equals(token, b.ConcreteId, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) - 1.0;
                    else if (string.Equals(token, b.TagToken, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) + 1.0;
                }
                else
                {
                    if (string.Equals(token, b.TagToken, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) - 1.0;
                    else if (string.Equals(token, b.ConcreteId, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) + 1.0;
                }
            }

            if (rawVars.TryGetValue(token, out var rIdx)) coefs[rIdx] = 1.0;
            if (sellVars.TryGetValue(token, out var sEntry)) coefs[sEntry.VarIdx] = -1.0;
            if (surplusVars.TryGetValue(token, out var surIdx)) coefs[surIdx] = -1.0;

            if (coefs.Count > 0)
                lp.AddConstraint($"bal[{token}]", coefs, ConstraintSense.Equal, 0.0);
        }

        // 7. Restrição de espaço físico (garante problema sempre limitado / bounded)
        var spaceCoefs = new Dictionary<int, double>();
        for (int i = 0; i < pairs.Count; i++)
        {
            var sz = pairs[i].Machine.Size;
            spaceCoefs[pairVarIndices[i]] = ruleset.Is3D
                ? (double)sz.X * sz.Y * sz.Z
                : (double)sz.X * sz.Z;
        }
        double spaceCap = (ruleset.Is3D ? buildableVolume : buildableArea) * request.PlotFillFactor;
        lp.AddConstraint("plot_space", spaceCoefs, ConstraintSense.LessOrEqual, spaceCap);

        if (ruleset.Is3D)
        {
            // Duas máquinas maciças acima da metade da altura da plot não podem compartilhar uma coluna.
            int plotHeight = buildSpace.OverallBounds.Size.Y;
            var footprints = new Dictionary<int, double>();
            for (int i = 0; i < pairs.Count; i++)
            {
                var machine = pairs[i].Machine;
                if (!machine.HasCustomVoxelMask && 2L * machine.Size.Y > plotHeight)
                    footprints.Add(pairVarIndices[i], (double)machine.Size.X * machine.Size.Z);
            }
            if (footprints.Count > 0)
            {
                // Decompõe em caixas disjuntas para não contar duas vezes a sobreposição em plots em L.
                double projectedArea = SidePickupBusPlacer.DecomposeIntoDisjointBoxes(buildSpace)
                    .Sum(box => (double)box.FootprintArea);
                lp.AddConstraint("single_layer_footprint", footprints, ConstraintSense.LessOrEqual, projectedArea);
            }
        }

        if (request.MaxTotalPower.HasValue)
        {
            var pCoefs = new Dictionary<int, double>();
            for (int i = 0; i < pairs.Count; i++)
            {
                double pw = pairs[i].Machine.PowerUsage + pairs[i].Recipe.ExtraPower;
                if (pw > 0.0) pCoefs[pairVarIndices[i]] = pw;
            }
            if (pCoefs.Count > 0)
                lp.AddConstraint("max_power", pCoefs, ConstraintSense.LessOrEqual, request.MaxTotalPower.Value);
        }

        if (request.MaxTotalMachines.HasValue)
        {
            var mCoefs = pairVarIndices.ToDictionary(idx => idx, _ => 1.0);
            lp.AddConstraint("max_machines", mCoefs, ConstraintSense.LessOrEqual, request.MaxTotalMachines.Value);
        }

        var res = _lpSolver.Solve(lp);
        if (res.Status != SimplexStatus.Optimal)
            return (false, 0.0, new Dictionary<int, double>(), []);

        var counts = new Dictionary<int, double>();
        double powerCostTotal = 0.0;
        for (int i = 0; i < pairs.Count; i++)
        {
            double val = res.VariableValues[pairVarIndices[i]];
            if (val > Eps)
            {
                counts[i] = val;
                powerCostTotal += val * (pairs[i].Machine.PowerUsage + pairs[i].Recipe.ExtraPower) * request.EnergyCostPerUnit;
            }
        }

        double revenue = 0.0;
        foreach (var (_, (vIdx, uVal)) in sellVars)
            revenue += res.VariableValues[vIdx] * uVal;

        double rawCost = 0.0;
        foreach (var (itemId, vIdx) in rawVars)
        {
            double qty = res.VariableValues[vIdx];
            if (qty <= Eps) continue;
            double c = request.RawSupplyCosts.TryGetValue(itemId, out var ec)
                ? ec
                : (catalog.Items.TryGetValue(itemId, out var it) ? it.EstimateTotalMoneyValue(catalog) : 0.0);
            rawCost += qty * c;
        }

        var soldItems = sellVars.Where(kv => res.VariableValues[kv.Value.VarIdx] > Eps).Select(kv => kv.Key).ToArray();
        return (true, revenue - rawCost - powerCostTotal, counts, soldItems);
    }

    /// <summary>
    /// Resolve um LP compacto de vazão sobre quantidades inteiras fixas de máquinas e executa
    /// Posicionamento + Roteamento + Validação Física.
    /// </summary>
private sealed record ParallelProbeOutcome(
        Dictionary<RecipeMachinePair, int> Counts,
        int ProbeValue,
        EvaluatedCandidate? Candidate,
        IReadOnlyDictionary<string, string>? RoutingDiag = null);

    private static List<int> PickKaryProbes(int lo, int hi, int workerCap)
    {
        int range = hi - lo + 1;
        if (range <= 1) return [lo];
        if (workerCap <= 1) return [lo + (hi - lo) / 2];
        if (range <= workerCap)
        {
            var all = new List<int>(range);
            for (int v = lo; v <= hi; v++) all.Add(v);
            return all;
        }

        var probes = new List<int>(workerCap);
        for (int i = 0; i < workerCap; i++)
        {
            int val = lo + (int)System.Math.Floor((double)(i + 1) * range / (workerCap + 1));
            val = System.Math.Clamp(val, lo, hi);
            if (probes.Count == 0 || probes[^1] != val)
                probes.Add(val);
        }
        return probes;
    }

    private ParallelProbeOutcome[] EvaluateCountsBatchParallel(
        List<(Dictionary<RecipeMachinePair, int> Counts, int ModuleCopies, int ProbeValue)> batch,
        FactoryCatalog catalog,
        PlotProfitRequest request,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        OptimizationRunControl? runCtrl,
        bool sidePickupsOnly = false)
    {
        var outcomes = new ParallelProbeOutcome[batch.Count];
        if (batch.Count == 1 || runCtrl is null || runCtrl.GetEffectiveWorkerTarget() <= 1)
        {
            using var _ = runCtrl is not null && runCtrl.ActiveWorkers == 0 ? runCtrl.TrackActiveWork() : null;
            for (int i = 0; i < batch.Count; i++)
            {
                OptimizationRunContext.EnforceResourceGuard(allowGc: false);
                var cand = EvaluatePhysicalIntegerCandidate(
                    catalog, request, batch[i].Counts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, batch[i].ModuleCopies, sidePickupsOnly);
                var dSnap = cand?.Report.Routing is not null ? new Dictionary<string, string>(PathFinder3DRouter.LastNetDiagnostics, StringComparer.OrdinalIgnoreCase) : null; outcomes[i] = new ParallelProbeOutcome(batch[i].Counts, batch[i].ProbeValue, cand, dSnap);
            }
            return outcomes;
        }

        System.Threading.Tasks.Parallel.For(0, batch.Count,
            new System.Threading.Tasks.ParallelOptions { CancellationToken = runCtrl.Token },
            i =>
            {
                using var _ = OptimizationRunContext.Enter(runCtrl);
                runCtrl.EnterWorkerSlot();
                try
                {
                    runCtrl.EnforceResourceGuard(allowGc: false);
                    var workerOpt = new PlotProfitOptimizer(_lpSolver, _placementSolver, _routingSolver, _validationPipeline);
                    var cand = workerOpt.EvaluatePhysicalIntegerCandidate(
                        catalog, request, batch[i].Counts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, batch[i].ModuleCopies, sidePickupsOnly);
                    var dSnap = cand?.Report.Routing is not null ? new Dictionary<string, string>(PathFinder3DRouter.LastNetDiagnostics, StringComparer.OrdinalIgnoreCase) : null; outcomes[i] = new ParallelProbeOutcome(batch[i].Counts, batch[i].ProbeValue, cand, dSnap);
                }
                finally
                {
                    runCtrl.ExitWorkerSlot();
                }
            });

        return outcomes;
    }

    private sealed record ParallelMilpOutcome(
        Dictionary<RecipeMachinePair, int> Counts,
        EvaluatedCandidate? Candidate,
        double BudgetRejectedInfraCost,
        double BudgetRejectedOverrun,
        string? RejectReason);

    private ParallelMilpOutcome[] EvaluateMilpBatchParallel(
        List<(double ProfitPerSec, Dictionary<RecipeMachinePair, int> Counts)> batch,
        FactoryCatalog catalog,
        PlotProfitRequest request,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions pOpt,
        RoutingOptions rOpt,
        PhysicsConfig effectivePhysics,
        OptimizationRunControl? runCtrl)
    {
        var outcomes = new ParallelMilpOutcome[batch.Count];
        if (batch.Count == 1 || runCtrl is null)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                OptimizationRunContext.EnforceResourceGuard(allowGc: false);
                _lastBudgetRejectedInfraCost = 0.0;
                _lastBudgetRejectedOverrun = 0.0;
                _lastRejectReason = null;
                var cand = EvaluatePhysicalIntegerCandidate(
                    catalog, request, batch[i].Counts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, moduleCopies: 1);
                outcomes[i] = new ParallelMilpOutcome(
                    batch[i].Counts, cand, _lastBudgetRejectedInfraCost, _lastBudgetRejectedOverrun, _lastRejectReason);
            }
            return outcomes;
        }

        System.Threading.Tasks.Parallel.For(0, batch.Count, new System.Threading.Tasks.ParallelOptions { CancellationToken = runCtrl.Token }, i =>
        {
            using var _ = OptimizationRunContext.Enter(runCtrl);
            runCtrl.EnterWorkerSlot();
            try
            {
                runCtrl.EnforceResourceGuard(allowGc: false);
                var workerOptimizer = new PlotProfitOptimizer(_lpSolver, _placementSolver, _routingSolver, _validationPipeline);
                var cand = workerOptimizer.EvaluatePhysicalIntegerCandidate(
                    catalog, request, batch[i].Counts, buildSpace, ruleset, pOpt, rOpt, effectivePhysics, moduleCopies: 1);
                outcomes[i] = new ParallelMilpOutcome(
                    batch[i].Counts,
                    cand,
                    workerOptimizer._lastBudgetRejectedInfraCost,
                    workerOptimizer._lastBudgetRejectedOverrun,
                    workerOptimizer._lastRejectReason);
            }
            finally
            {
                runCtrl.ExitWorkerSlot();
            }
        });

        return outcomes;
    }

    private EvaluatedCandidate? EvaluatePhysicalIntegerCandidate(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        Dictionary<RecipeMachinePair, int> integerCounts,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        PhysicsConfig effectivePhysics,
        int moduleCopies,
        bool sidePickupsOnly = false)
    {
        var throughput = SolveFixedMachineThroughputLp(catalog, request, integerCounts, buildSpace);
        if (!throughput.Success || throughput.NetProfitPerSecond <= Eps)
            return null;

        var plan = BuildProductionPlanFromThroughput(catalog, integerCounts, throughput);
        if (sidePickupsOnly)
        {
            var busPairs = CollectEligiblePairs(catalog, request, request.RecipeFilter, routingOptions.MaxChannelRatePerCell);
            var busAllowedRecipes = busPairs.Select(p => p.RecipeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            EvaluatedCandidate? bestBus = null;
            foreach (bool compact in new[] { true, false })
            {
                var busPlan = SidePickupBusPlacer.TryBuild(catalog, plan, buildSpace, ruleset,
                    placementOptions with { Physics = effectivePhysics }, routingOptions, busAllowedRecipes, compactCorridor: compact);
                if (busPlan is null || !busPlan.Placement.AllPlaced) continue;
                var busConnected = FlowPortMatcher.TryRouteThroughSidePickups(
                    catalog, busPlan.EffectivePlan, busPlan.Placement, routingOptions, _routingSolver, busPlan);
                if (busConnected is null) continue;
                var busVerified = EvaluateMachineMinimum(catalog, request, busPairs,
                    busConnected, routingOptions, request.MinimumActiveMachines, moduleCopies);
                if (busVerified?.IsBetterThan(bestBus) == true) bestBus = busVerified;
            }
            if (bestBus is not null) return bestBus;
        }

        var placementSpace = buildSpace.HasAutoPlacedAnchors ? buildSpace.WithoutAutoPlacedAnchors() : buildSpace;
        var placement = _placementSolver.Place(catalog, plan, placementSpace, ruleset, placementOptions with { Physics = effectivePhysics });
        if (_probePlacementOnly) { _lastProbeAllPlaced = placement.AllPlaced; return null; }

        placement.Layout.Physics = effectivePhysics;
        if (!placement.AllPlaced)
            return new EvaluatedCandidate(
                new FullOptimizationReport(plan, placement),
                throughput.SoldRates,
                throughput.MachineUtilization,
                throughput.NetProfitPerSecond,
                moduleCopies);

        var finalSpace = buildSpace.HasAutoPlacedAnchors
            ? AnchorAutoPlacer.PlaceAutoAnchors(catalog, plan, placement.Layout, buildSpace, placement.InstancesByRecipe, routingOptions)
            : buildSpace;
        placement.Layout.UpdateSpace(finalSpace);

        if (buildSpace.HasAutoPlacedAnchors)
        {
            bool anchorCollides = finalSpace.FixedAnchors.Any(anc =>
            {
                var b = anc.Bounds;
                for (int y = b.Min.Y; y < b.MaxExclusive.Y; y++)
                    for (int z = b.Min.Z; z < b.MaxExclusive.Z; z++)
                        for (int x = b.Min.X; x < b.MaxExclusive.X; x++)
                            if (placement.Layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, y, z)))
                                return true;
                return false;
            });
            if (anchorCollides)
            {
                var failVal = _validationPipeline.Validate(placement.Layout, routingOptions.TransportPieces, catalog);
                return new EvaluatedCandidate(
                    new FullOptimizationReport(plan, placement, null, failVal),
                    throughput.SoldRates, throughput.MachineUtilization, throughput.NetProfitPerSecond, moduleCopies);
            }
        }

        if (sidePickupsOnly)
        {
            var connected = FlowPortMatcher.TryRouteThroughSidePickups(catalog, plan, placement, routingOptions, _routingSolver);
            return connected is null ? null : EvaluateMachineMinimum(catalog, request, integerCounts.Keys.ToList(),
                connected, routingOptions, request.MinimumActiveMachines, moduleCopies);
        }

        var swRouteEval = System.Diagnostics.Stopwatch.StartNew();
        var (routing, notes) = FlowPortMatcher.RouteProduction(catalog, plan, placement.InstancesByRecipe, placement.Layout, routingOptions, _routingSolver,
            includeSurplus: false, abortOnUnpairedNotes: true);
        swRouteEval.Stop();

        bool sellNetHasIssue = false;
        if (notes.Count == 0 && (!routing.CongestionResolved || routing.FailedNetIds.Count > 0))
        {
            var sellBounds = finalSpace.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone).Select(a => a.Bounds).ToArray();
            if (sellBounds.Length > 0)
            {
                var diagSnap = PathFinder3DRouter.LastNetDiagnostics;
                var routedById = routing.Routes.ToDictionary(r => r.NetId, StringComparer.OrdinalIgnoreCase);
                sellNetHasIssue = routing.FailedNetIds.Any(id => !routedById.TryGetValue(id, out var r) || sellBounds.Any(b => b.Contains(r.TargetPort.WorldCell)))
                    || routing.Routes.Any(r => sellBounds.Any(b => b.Contains(r.TargetPort.WorldCell)) &&
                        diagSnap.Any(kv => kv.Key.StartsWith("CONFLICT@", StringComparison.Ordinal) && kv.Value.Contains(r.NetId, StringComparison.OrdinalIgnoreCase)));
            }
        }

        if (sellNetHasIssue && notes.Count == 0 && swRouteEval.ElapsedMilliseconds < 10000 && !PathFinder3DRouter.LastRunHadStaticPortFailure() && routing.FailedNetIds.Count <= 2 && (!routing.CongestionResolved || routing.FailedNetIds.Count > 0)
            && buildSpace.HasAutoPlacedAnchors
            && buildSpace.FixedAnchors.Any(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone))
        {
            int currentAutoSells = finalSpace.FixedAnchors.Count(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone);
            if (currentAutoSells < 8)
            {
                var retrySpace = AnchorAutoPlacer.PlaceAutoAnchors(
                    catalog, plan, placement.Layout, buildSpace, placement.InstancesByRecipe, routingOptions,
                    minSellZoneCount: currentAutoSells + 1);
                int retryAutoSells = retrySpace.FixedAnchors.Count(a => a.IsAutoPlaced && a.Kind == FixedAnchorKind.SellZone);
                if (retryAutoSells > currentAutoSells)
                {
                    placement.Layout.UpdateSpace(retrySpace);
                    var (retryRouting, retryNotes) = FlowPortMatcher.RouteProduction(
                        catalog, plan, placement.InstancesByRecipe, placement.Layout, routingOptions, _routingSolver,
                        includeSurplus: false, abortOnUnpairedNotes: true);
                    bool retryBetter =
                        (retryRouting.CongestionResolved && retryRouting.FailedNetIds.Count == 0)
                        || (retryRouting.FailedNetIds.Count < routing.FailedNetIds.Count)
                        || (retryRouting.FailedNetIds.Count == routing.FailedNetIds.Count && retryRouting.RemainingConflicts < routing.RemainingConflicts);
                    if (retryBetter)
                    {
                        finalSpace = retrySpace;
                        routing = retryRouting;
                        notes = retryNotes;
                    }
                    else
                    {
                        placement.Layout.UpdateSpace(finalSpace);
                    }
                }
            }
        }

        // Loop fechado de reparo posicionamento <-> roteamento para quase-acertos e portas encurraladas
        // (respeita o limite de tempo mesmo com notas e pula plantas enormes com falhas sistêmicas).
        if ((notes.Count > 0 || !routing.CongestionResolved || routing.FailedNetIds.Count > 0) &&
            swRouteEval.ElapsedMilliseconds < 8000 &&
            !(placement.Layout.Placeables.Count > 80 && (notes.Count > 0 || routing.FailedNetIds.Count > 2)) &&
            !(InResidualPass.Value && IsResidualTimedOut()))
        {
            var repaired = PlacementConflictRepairer.TryRepair(
                catalog, plan, buildSpace, finalSpace, placement, routing, notes,
                routingOptions, _routingSolver, _validationPipeline,
                includeSurplus: false, abortOnUnpairedNotes: true,
                maxAttempts: InResidualPass.Value ? 1 : 2,
                maxElapsedMs: InResidualPass.Value ? 1200 : 1800);
            if (repaired.Improved)
            {
                placement = repaired.Placement;
                routing = repaired.Routing;
                notes = repaired.Notes;
                finalSpace = repaired.FinalSpace;
            }
        }

        foreach (var route in routing.Routes)
            placement.Layout.SetRoute(route);

        var validation = _validationPipeline.Validate(placement.Layout, routingOptions.TransportPieces, catalog);
        var fullReport = new FullOptimizationReport(plan, placement, routing, validation, notes);
        double infrastructureCost = 0;
        double machineCost = 0;
        if (fullReport.IsFullyValid)
        {
            // O custo das peças só é conhecido depois de traçar as rotas e contar objetos compartilhados.
            infrastructureCost = ComputeInfrastructureCost(catalog, request, placement.Layout, routingOptions);
            (_, machineCost) = ComputePurchaseBreakdown(catalog, request, plan.RoundedMachinesByType);
            if (request.CashBudget is { } budget && machineCost + infrastructureCost > budget + 1e-6)
            {
                _lastBudgetRejectedInfraCost = infrastructureCost;
                _lastBudgetRejectedOverrun = (machineCost + infrastructureCost) - budget;
                var cntStr = string.Join(",", plan.RoundedMachinesByType.Select(kv => $"{kv.Key}:{kv.Value}"));
                _lastRejectReason = $"REJECT_BUDGET [{cntStr}] mach=${machineCost:N0} + infra=${infrastructureCost:N0} > budget=${budget:N0}";
                return null;
            }
        }

        return new EvaluatedCandidate(
            fullReport,
            throughput.SoldRates,
            throughput.MachineUtilization,
            throughput.NetProfitPerSecond,
            moduleCopies,
            infrastructureCost,
            machineCost);
    }

    private static double ComputeInfrastructureCost(FactoryCatalog catalog, PlotProfitRequest request,
        FactoryLayout layout, RoutingOptions options)
    {
        var bom = TransportBillOfMaterials.Compute(layout, catalog, options.TransportPieces, request.MachineInventory);
        return bom.TotalBuildCosts.Sum(cost => cost.Key is "money" or "dinheiro" or "cash" or "$"
            ? cost.Value : cost.Value * (catalog.Items.GetValueOrDefault(cost.Key)?.EstimateTotalMoneyValue(catalog) ?? 0));
    }

    private (bool Success, double NetProfitPerSecond, Dictionary<RecipeMachinePair, double> ActiveMachines, Dictionary<string, double> RawRates, Dictionary<string, double> SoldRates, Dictionary<string, double> SurplusRates, Dictionary<string, double> MachineUtilization, ResolvedTagTransfer[] TagTransfers, int Iterations)
        SolveFixedMachineThroughputLp(
            FactoryCatalog catalog,
            PlotProfitRequest request,
            Dictionary<RecipeMachinePair, int> integerCounts,
            BuildSpace? buildSpace = null,
            IReadOnlyDictionary<string, double>? measuredSales = null,
            IReadOnlyDictionary<string, double>? measuredImports = null)
    {
        var lp = new LinearProgram(OptimizationSense.Maximize);
        var pairList = integerCounts.Keys.ToList();
        var pairVars = new int[pairList.Count];
        var producedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < pairList.Count; i++)
        {
            var p = pairList[i];
            double powerCost = (p.Machine.PowerUsage + p.Recipe.ExtraPower) * request.EnergyCostPerUnit;
            pairVars[i] = lp.AddVariable($"act[{p.RecipeId}]", -powerCost - 1e-6);

            lp.AddConstraint($"cap[{p.RecipeId}]",
                new Dictionary<int, double> { [pairVars[i]] = 1.0 },
                ConstraintSense.LessOrEqual,
                integerCounts[p]);

            foreach (var k in p.Recipe.Inputs.Keys) allTokens.Add(k);
            foreach (var k in p.Recipe.Outputs.Keys) { allTokens.Add(k); producedTokens.Add(k); }
        }

        // Pontes de tags '@'
        var tagBridges = new List<(int VarIdx, string ConcreteId, string TagToken, bool IsInput)>();
        var concreteProducedByTag = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in allTokens.Where(TagSet.IsReferenceSelector).ToList())
        {
            var matches = catalog.FindItemsMatchingReference(token);
            bool usedIn = pairList.Any(p => p.Recipe.Inputs.ContainsKey(token));
            bool usedOut = producedTokens.Contains(token);
            foreach (var item in matches)
            {
                allTokens.Add(item.Id);
                if (usedIn) tagBridges.Add((lp.AddVariable($"tin[{item.Id}->{token}]", 0.0), item.Id, token, true));
                if (usedOut) { tagBridges.Add((lp.AddVariable($"tout[{token}->{item.Id}]", 0.0), item.Id, token, false)); concreteProducedByTag.Add(item.Id); }
            }
        }

        var rawVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sellVars = new Dictionary<string, (int VarIdx, double UnitVal)>(StringComparer.OrdinalIgnoreCase);
        var surplusVars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in allTokens.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            if (TagSet.IsReferenceSelector(token)) continue;
            catalog.Items.TryGetValue(token, out var itemDef);
            double unitValue = itemDef?.EstimateTotalMoneyValue(catalog) ?? 0.0;
            double rawUnitCost = request.RawSupplyCosts.TryGetValue(token, out var ec) ? ec : unitValue;

            bool isExplicitRaw = itemDef is { IsRawResource: true };
            bool hasProducer = producedTokens.Contains(token) || concreteProducedByTag.Contains(token);
            bool catalogHasProducer = hasProducer || catalog.Recipes.Values.Any(r =>
                r.Outputs.Keys.Any(ok => string.Equals(ok, token, StringComparison.OrdinalIgnoreCase) ||
                    (TagSet.IsReferenceSelector(ok) && TagSet.MatchesReference(token, itemDef?.Tags ?? TagSet.Empty, ok))));
            bool hasInputAnchor = buildSpace?.FixedAnchors.Any(a =>
                a.Kind == FixedAnchorKind.InputSource &&
                a.GetExternalPorts().Any(p => p.Definition.AllowsItem(
                    PortDirection.Output, itemDef?.ChannelId ?? "solid", token, itemDef?.Tags ?? TagSet.Empty))) == true;
            bool canImportRaw = isExplicitRaw
                || request.RawSupplyLimits.ContainsKey(token)
                || request.RawSupplyCosts.ContainsKey(token)
                || hasInputAnchor
                || (!hasProducer && !catalogHasProducer);

            if (canImportRaw)
            {
                rawVars[token] = lp.AddVariable($"raw[{token}]", -rawUnitCost - 1e-6);
                double rawLimit = request.RawSupplyLimits.GetValueOrDefault(token, double.PositiveInfinity);
                if (measuredImports is not null) rawLimit = System.Math.Min(rawLimit, measuredImports.GetValueOrDefault(token));
                if (double.IsFinite(rawLimit))
                    lp.AddConstraint($"rlim[{token}]", new Dictionary<int, double> { [rawVars[token]] = 1.0 }, ConstraintSense.LessOrEqual, rawLimit);
            }

            bool matchesFocus = string.IsNullOrEmpty(request.FocusItemId)
                || string.Equals(token, request.FocusItemId, StringComparison.OrdinalIgnoreCase);

            if (hasProducer && !isExplicitRaw && matchesFocus && unitValue > 0.0)
            {
                sellVars[token] = (lp.AddVariable($"sell[{token}]", unitValue), unitValue);
                if (measuredSales is not null)
                    lp.AddConstraint($"slim[{token}]", new Dictionary<int, double> { [sellVars[token].VarIdx] = 1.0 },
                        ConstraintSense.LessOrEqual, measuredSales.GetValueOrDefault(token));
            }

            surplusVars[token] = lp.AddVariable($"sur[{token}]", -1e-7);
        }

        foreach (var token in allTokens.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
        {
            var coefs = new Dictionary<int, double>();
            for (int i = 0; i < pairList.Count; i++)
            {
                var p = pairList[i];
                double net = 0.0;
                if (p.Recipe.Outputs.TryGetValue(token, out var oq)) net += oq;
                if (p.Recipe.Inputs.TryGetValue(token, out var iq)) net -= iq;
                if (System.Math.Abs(net) > 1e-15) coefs[pairVars[i]] = net * p.CyclesPerSec;
            }

            foreach (var b in tagBridges)
            {
                if (b.IsInput)
                {
                    if (string.Equals(token, b.ConcreteId, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) - 1.0;
                    else if (string.Equals(token, b.TagToken, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) + 1.0;
                }
                else
                {
                    if (string.Equals(token, b.TagToken, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) - 1.0;
                    else if (string.Equals(token, b.ConcreteId, StringComparison.OrdinalIgnoreCase)) coefs[b.VarIdx] = coefs.GetValueOrDefault(b.VarIdx) + 1.0;
                }
            }

            if (rawVars.TryGetValue(token, out var rIdx)) coefs[rIdx] = 1.0;
            if (sellVars.TryGetValue(token, out var sEntry)) coefs[sEntry.VarIdx] = -1.0;
            if (surplusVars.TryGetValue(token, out var surIdx)) coefs[surIdx] = -1.0;

            if (coefs.Count > 0)
                lp.AddConstraint($"bal[{token}]", coefs, ConstraintSense.Equal, 0.0);
        }

        if (request.MaxTotalPower.HasValue)
        {
            var pCoefs = new Dictionary<int, double>();
            for (int i = 0; i < pairList.Count; i++)
            {
                double pw = pairList[i].Machine.PowerUsage + pairList[i].Recipe.ExtraPower;
                if (pw > 0.0) pCoefs[pairVars[i]] = pw;
            }
            if (pCoefs.Count > 0)
                lp.AddConstraint("max_power", pCoefs, ConstraintSense.LessOrEqual, request.MaxTotalPower.Value);
        }

        var res = _lpSolver.Solve(lp);
        if (res.Status != SimplexStatus.Optimal)
            return (false, 0.0, new(), new(), new(), new(), new(), [], res.Iterations);

        var activeMap = new Dictionary<RecipeMachinePair, double>();
        var activeByMachine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var capByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        double powerCostTotal = 0.0;

        for (int i = 0; i < pairList.Count; i++)
        {
            var p = pairList[i];
            double act = res.VariableValues[pairVars[i]];
            activeMap[p] = act;
            activeByMachine[p.MachineId] = activeByMachine.GetValueOrDefault(p.MachineId) + act;
            capByMachine[p.MachineId] = capByMachine.GetValueOrDefault(p.MachineId) + integerCounts[p];
            powerCostTotal += act * (p.Machine.PowerUsage + p.Recipe.ExtraPower) * request.EnergyCostPerUnit;
        }

        var utilByMachine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mId, cap) in capByMachine)
            utilByMachine[mId] = cap > 0 ? activeByMachine.GetValueOrDefault(mId) / cap : 0.0;

        var rawRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double rawCost = 0.0;
        foreach (var (itemId, vIdx) in rawVars)
        {
            double qty = res.VariableValues[vIdx];
            if (qty <= Eps) continue;
            rawRates[itemId] = qty;
            double c = request.RawSupplyCosts.TryGetValue(itemId, out var ec)
                ? ec
                : (catalog.Items.TryGetValue(itemId, out var it) ? it.EstimateTotalMoneyValue(catalog) : 0.0);
            rawCost += qty * c;
        }

        var soldRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double revenue = 0.0;
        foreach (var (itemId, (vIdx, uVal)) in sellVars)
        {
            double qty = res.VariableValues[vIdx];
            if (qty <= Eps) continue;
            soldRates[itemId] = qty;
            revenue += qty * uVal;
        }

        var surplusRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (itemId, vIdx) in surplusVars)
        {
            double qty = res.VariableValues[vIdx];
            if (qty > Eps) surplusRates[itemId] = qty;
        }

        var transfers = tagBridges.Where(bridge => res.VariableValues[bridge.VarIdx] > Eps)
            .Select(bridge => new ResolvedTagTransfer(bridge.ConcreteId, bridge.TagToken, bridge.IsInput,
                res.VariableValues[bridge.VarIdx])).ToArray();
        return (true, revenue - rawCost - powerCostTotal, activeMap, rawRates, soldRates, surplusRates, utilByMachine, transfers, res.Iterations);
    }

    private static ProductionPlan BuildProductionPlanFromThroughput(
        FactoryCatalog catalog, Dictionary<RecipeMachinePair, int> integerCounts,
        (bool Success, double NetProfitPerSecond, Dictionary<RecipeMachinePair, double> ActiveMachines, Dictionary<string, double> RawRates, Dictionary<string, double> SoldRates, Dictionary<string, double> SurplusRates, Dictionary<string, double> MachineUtilization, ResolvedTagTransfer[] TagTransfers, int Iterations) tp,
        IReadOnlyDictionary<string, int>? placedCounts = null)
    {
        var allocations = new List<RecipeAllocation>();
        var exactByMachine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var roundedByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        double totalPower = 0.0, totalArea = 0.0;

        foreach (var (pair, intCount) in integerCounts)
        {
            double active = tp.ActiveMachines.GetValueOrDefault(pair, 0.0);
            if (active <= Eps || intCount <= 0) continue;

            double cycles = active * pair.CyclesPerSec;
            double power = active * (pair.Machine.PowerUsage + pair.Recipe.ExtraPower);
            double area = intCount * (pair.Machine.Size.X * (double)pair.Machine.Size.Z);

            var inputs = pair.Recipe.Inputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);
            var outputs = pair.Recipe.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value * cycles, StringComparer.OrdinalIgnoreCase);

            allocations.Add(new RecipeAllocation(
                pair.RecipeId, pair.MachineId, active, intCount, cycles, power, area, inputs, outputs));

            exactByMachine[pair.MachineId] = exactByMachine.GetValueOrDefault(pair.MachineId) + active;
            roundedByMachine[pair.MachineId] = roundedByMachine.GetValueOrDefault(pair.MachineId) + intCount;
            totalPower += power;
            totalArea += area;
        }

        // Constrói fluxo completo incluindo TARGET:{item} para roteamento automático até Sell Zones fixas
        var flows = ProductionFlows.Build(allocations, tp.RawRates, tp.SoldRates, tp.SurplusRates, Eps, tp.TagTransfers, catalog);

        return new ProductionPlan(
            status: ProductionSolveStatus.Optimal,
            message: $"Lucro otimizado em {tp.Iterations} iteração(ões): ${tp.NetProfitPerSecond * 60.0:N2}/min.",
            simplexIterations: tp.Iterations,
            allocations: allocations,
            exactMachinesByType: exactByMachine,
            roundedMachinesByType: placedCounts ?? roundedByMachine,
            rawMaterialRates: tp.RawRates,
            surplusRates: tp.SurplusRates,
            flowRequirements: flows,
            totalPower: totalPower,
            totalFootprintArea: totalArea,
            netProfitPerSecond: tp.NetProfitPerSecond,
            dependencyFlows: tp.TagTransfers.Length == 0 ? flows :
                ProductionFlows.Build(allocations, tp.RawRates, tp.SoldRates, tp.SurplusRates, Eps, tp.TagTransfers),
            targetRates: tp.SoldRates);
    }

    private static List<RecipeMachinePair> CollectEligiblePairs(FactoryCatalog catalog, PlotProfitRequest request, TagFilter recipeFilter, double solidBeltCap = double.PositiveInfinity)
    {
        var list = new List<RecipeMachinePair>();
        foreach (var recipe in catalog.Recipes.Values)
        {
            if (!recipeFilter.Allows(recipe.Id, recipe.Tags)) continue;
            foreach (var machine in catalog.FindCompatibleMachines(recipe))
            {
                if (!request.MachineFilter.Allows(machine.Id, machine.Tags)) continue;
                list.Add(new RecipeMachinePair(recipe.Id, machine.Id, recipe, machine, TransportCapacityEstimator.EstimateEffectiveMaxCyclesPerSecond(catalog, recipe, machine, solidBeltRateCap: solidBeltCap)));
            }
        }
        return list;
    }

    private static double ModuleAnchorCount(List<(RecipeMachinePair Pair, double ContinuousCount)> activePairs) =>
        activePairs.Where(x => x.ContinuousCount >= 0.5)
            .Select(x => x.ContinuousCount)
            .DefaultIfEmpty(activePairs.Max(x => x.ContinuousCount))
            .Min();

    private static Dictionary<RecipeMachinePair, double> GetLinearChainLineDemand(
        List<(RecipeMachinePair Pair, double ContinuousCount)> activePairs, FactoryCatalog catalog,
        RoutingOptions options, string? focusItem)
    {
        var demand = new Dictionary<RecipeMachinePair, double>();
        if (focusItem is null || activePairs.Count < 2 || options.TransportPieces is not { Count: > 0 } pieces)
            return demand;

        var stages = activePairs.Where(entry => entry.Pair.Recipe.Inputs.Count == 1 &&
            entry.Pair.Recipe.InputPositions.Count == 0 && entry.Pair.Recipe.Outputs.Count == 1).ToList();
        var sources = activePairs.Where(entry => entry.Pair.Recipe.IsExtractionRecipe && entry.Pair.Recipe.Outputs.Count == 1).ToArray();
        if (sources.Length != 1 || stages.Count != activePairs.Count - 1) return demand;

        var item = sources[0].Pair.Recipe.Outputs.Single().Key;
        while (stages.Count > 0)
        {
            int index = stages.FindIndex(entry => entry.Pair.Recipe.Inputs.ContainsKey(item));
            if (index < 0) return [];
            var (pair, count) = stages[index];
            var output = pair.Recipe.Outputs.Single();
            double capacityIn = LooseLineCapacity(item);
            double capacityOut = LooseLineCapacity(output.Key);
            if (capacityIn <= Eps || capacityOut <= Eps) return [];
            demand[pair] = pair.CyclesPerSec * count * System.Math.Max(
                pair.Recipe.Inputs[item] / capacityIn, output.Value / capacityOut);
            stages.RemoveAt(index);
            item = output.Key;
        }
        return item == focusItem ? demand : [];

        double LooseLineCapacity(string itemId)
        {
            if (!catalog.Items.TryGetValue(itemId, out var definition)) return 0;
            var capacity = pieces.Where(piece => piece.ChannelId == definition.ChannelId &&
                piece.StackSize == 1 && piece.TakeUnitsPerVolume == 0 && !piece.IsJunctionOnly && piece.IsFlatHorizontal)
                .Select(piece => piece.MaxRatePerSecond).DefaultIfEmpty(0).Max();
            return System.Math.Min(capacity, options.MaxChannelRatePerCell);
        }
    }

    private static Dictionary<RecipeMachinePair, int> BuildIrreducibleUnitModule(
        List<(RecipeMachinePair Pair, double ContinuousCount)> activePairs, double lineDemand = 0)
    {
        // Usa o menor count >= 0.5 (ou o maior disponível) como âncora para evitar explosão em razões extremas (ex.: 500:1)
        // Numa cadeia linear com processadores rápidos, uma linha pode saturar antes de uma máquina.
        double anchorCount = System.Math.Max(ModuleAnchorCount(activePairs), lineDemand);
        if (anchorCount <= Eps) anchorCount = 1.0;

        var raw = new Dictionary<RecipeMachinePair, int>();
        int gcd = 0;
        foreach (var (pair, cont) in activePairs)
        {
            int n = System.Math.Max(1, (int)System.Math.Ceiling(cont / anchorCount - 1e-6));
            raw[pair] = n;
            gcd = gcd == 0 ? n : ComputeGcd(gcd, n);
        }

        if (gcd > 1)
        {
            foreach (var key in raw.Keys.ToList())
                raw[key] /= gcd;
        }
        return raw;
    }

    private static int ComputeMaxAffordableAndFittingCopies(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        Dictionary<RecipeMachinePair, int> unitCounts,
        GameRuleset ruleset,
        double buildableArea,
        double buildableVolume)
    {
        double unitSpace = 0.0;
        int unitMachines = 0;
        double unitPower = 0.0;
        var unitByMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (pair, cnt) in unitCounts)
        {
            unitMachines += cnt;
            unitPower += cnt * (pair.Machine.PowerUsage + pair.Recipe.ExtraPower);
            unitSpace += cnt * (ruleset.Is3D
                ? (double)pair.Machine.Size.X * pair.Machine.Size.Y * pair.Machine.Size.Z
                : (double)pair.Machine.Size.X * pair.Machine.Size.Z);
            unitByMachine[pair.MachineId] = unitByMachine.GetValueOrDefault(pair.MachineId) + cnt;
        }

        double maxSpace = ruleset.Is3D ? buildableVolume : buildableArea;
        int limit = unitSpace > 0 ? (int)System.Math.Floor(maxSpace / unitSpace) : request.MaxModuleCopiesToSearch;
        limit = System.Math.Min(limit, request.MaxModuleCopiesToSearch);

        foreach (var (mId, uQty) in unitByMachine) { if (catalog.Machines.TryGetValue(mId, out var md) && md.MaxCountPerPlot.HasValue && uQty > 0) limit = System.Math.Min(limit, md.MaxCountPerPlot.Value / uQty); }
        if (request.MaxTotalMachines.HasValue && unitMachines > 0)
            limit = System.Math.Min(limit, request.MaxTotalMachines.Value / unitMachines);

        if (request.MaxTotalPower.HasValue && unitPower > Eps)
            limit = System.Math.Min(limit, (int)System.Math.Floor(request.MaxTotalPower.Value / unitPower + 1e-6));

        if (request.InventoryOnly)
        {
            foreach (var (mId, uQty) in unitByMachine)
                limit = System.Math.Min(limit, request.MachineInventory.GetValueOrDefault(mId, 0) / uQty);
            return System.Math.Max(0, limit);
        }

        if (request.CashBudget.HasValue)
        {
            int affordable = 0;
            for (int k = 1; k <= limit; k++)
            {
                double neededCash = 0.0;
                foreach (var (mId, uQty) in unitByMachine)
                {
                    int toBuy = System.Math.Max(0, k * uQty - request.MachineInventory.GetValueOrDefault(mId, 0));
                    neededCash += toBuy * catalog.Machines[mId].EstimateUnitMoneyCost(catalog);
                }
                if (neededCash <= request.CashBudget.Value + 1e-6) affordable = k;
                else break;
            }
            limit = affordable;
        }

        return System.Math.Max(0, limit);
    }

    private static bool IsWithinInventoryAndBudget(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        Dictionary<RecipeMachinePair, int> counts)
    {
        var byMachine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pair, qty) in counts)
            byMachine[pair.MachineId] = byMachine.GetValueOrDefault(pair.MachineId) + qty;
        return IsWithinInventoryAndBudget(catalog, request, byMachine);
    }

    private static bool IsWithinInventoryAndBudget(
        FactoryCatalog catalog, PlotProfitRequest request, IReadOnlyDictionary<string, int> byMachine)
    {
        if (request.MaxTotalMachines.HasValue && byMachine.Values.Sum() > request.MaxTotalMachines.Value)
            return false;
        double totalSpend = 0.0;
        foreach (var (mId, needed) in byMachine)
        {
            if (catalog.Machines.TryGetValue(mId, out var mdLim) && mdLim.MaxCountPerPlot.HasValue && needed > mdLim.MaxCountPerPlot.Value) return false;
            int owned = request.MachineInventory.GetValueOrDefault(mId, 0);
            int toBuy = System.Math.Max(0, needed - owned);
            if (request.InventoryOnly && toBuy > 0) return false;
            totalSpend += toBuy * catalog.Machines[mId].EstimateUnitMoneyCost(catalog);
        }

        return !request.CashBudget.HasValue || totalSpend <= request.CashBudget.Value + 1e-6;
    }

    private static (List<MachinePurchaseEntry> Breakdown, double TotalSpent) ComputePurchaseBreakdown(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        IReadOnlyDictionary<string, int> placedByMachine)
    {
        var list = new List<MachinePurchaseEntry>();
        double totalSpent = 0.0;

        foreach (var (mId, needed) in placedByMachine.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            int owned = request.MachineInventory.GetValueOrDefault(mId, 0);
            int usedInv = System.Math.Min(needed, owned);
            int toBuy = System.Math.Max(0, needed - owned);
            double price = catalog.Machines.TryGetValue(mId, out var mDef) ? mDef.EstimateUnitMoneyCost(catalog) : 0.0;
            double cost = toBuy * price;
            totalSpent += cost;
            list.Add(new MachinePurchaseEntry(mId, needed, usedInv, toBuy, price, cost));
        }

        return (list, totalSpent);
    }

    private List<UpgradeRecommendation> BuildUpgradeRecommendations(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        EvaluatedCandidate best,
        List<(RecipeMachinePair Pair, double ContinuousCount)> activePairs,
        Dictionary<RecipeMachinePair, int> unitCounts,
        int maxAffordableK,
        int bestModularK,
        BuildSpace buildSpace,
        GameRuleset ruleset)
    {
        var recs = new List<UpgradeRecommendation>();

        // 1. Se espaço limitou antes do orçamento/inventário, sinaliza expansão de plot
        if (bestModularK > 0 && bestModularK < maxAffordableK)
        {
            recs.Add(new UpgradeRecommendation(
                "Expandir Plot ou Empilhar em 3D",
                $"O orçamento/inventário permitiria até {maxAffordableK} módulos, mas apenas {bestModularK} couberam com rotas válidas.",
                EstimatedCost: 0.0,
                EstimatedGainPerMinute: (best.NetProfitPerSecond * 60.0) / System.Math.Max(1, bestModularK),
                PaybackMinutes: 0.0));
        }

        // 2. Avalia ganho real de adicionar +1 unidade de cada máquina gargalo (ou +1 módulo completo)
        var currentCounts = new Dictionary<RecipeMachinePair, int>();
        foreach (var a in best.Report.Production.Allocations)
        {
            var matched = activePairs.FirstOrDefault(x =>
                string.Equals(x.Pair.RecipeId, a.RecipeId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Pair.MachineId, a.MachineId, StringComparison.OrdinalIgnoreCase)).Pair;

            if (matched is null
                && catalog.Recipes.TryGetValue(a.RecipeId, out var rDef)
                && catalog.Machines.TryGetValue(a.MachineId, out var mDef))
            {
                matched = new RecipeMachinePair(
                    rDef.Id, mDef.Id, rDef, mDef,
                    TransportCapacityEstimator.EstimateEffectiveMaxCyclesPerSecond(catalog, rDef, mDef));
            }

            if (matched is not null)
                currentCounts[matched] = currentCounts.GetValueOrDefault(matched) + a.RoundedMachines;
        }

        foreach (var pair in currentCounts.Keys.ToList())
        {
            if (best.MachineUtilization.GetValueOrDefault(pair.MachineId) < 0.95)
                continue;

            var plusOne = new Dictionary<RecipeMachinePair, int>(currentCounts)
            {
                [pair] = currentCounts[pair] + 1
            };

            var sim = SolveFixedMachineThroughputLp(catalog, request, plusOne);
            double gainPerMin = (sim.NetProfitPerSecond - best.NetProfitPerSecond) * 60.0;
            if (gainPerMin > 1e-4)
            {
                double cost = pair.Machine.EstimateUnitMoneyCost(catalog);
                double payback = cost > 0 ? cost / gainPerMin : 0.0;
                recs.Add(new UpgradeRecommendation(
                    $"Comprar +1 {pair.Machine.DisplayName}",
                    $"Máquina gargalo em {best.MachineUtilization[pair.MachineId] * 100.0:0}% de uso.",
                    cost, gainPerMin, payback));
            }
        }

        // 3. Simula adicionar +1 módulo inteiro completo
        var plusModule = new Dictionary<RecipeMachinePair, int>(currentCounts);
        double moduleCost = 0.0;
        foreach (var (uPair, uQty) in unitCounts)
        {
            plusModule[uPair] = plusModule.GetValueOrDefault(uPair) + uQty;
            moduleCost += uQty * uPair.Machine.EstimateUnitMoneyCost(catalog);
        }

        var modSim = SolveFixedMachineThroughputLp(catalog, request, plusModule);
        double modGainPerMin = (modSim.NetProfitPerSecond - best.NetProfitPerSecond) * 60.0;
        if (modGainPerMin > 1e-4)
        {
            double payback = moduleCost > 0 ? moduleCost / modGainPerMin : 0.0;
            recs.Add(new UpgradeRecommendation(
                "Adicionar +1 Módulo Completo",
                $"Duplica a cadeia balanceada ({string.Join(" + ", unitCounts.Select(kv => $"{kv.Value}x {kv.Key.Machine.DisplayName}"))}).",
                moduleCost, modGainPerMin, payback));
        }

        return recs.OrderBy(r => r.PaybackMinutes).ThenByDescending(r => r.EstimatedGainPerMinute).Take(5).ToList();
    }

    private static List<UpgradeRecommendation> BuildInitialBlockedUpgradeRecommendations(
        FactoryCatalog catalog,
        PlotProfitRequest request,
        Dictionary<RecipeMachinePair, int> unitCounts)
    {
        var missing = new List<string>();
        double neededCash = 0.0;

        foreach (var (pair, uQty) in unitCounts)
        {
            int owned = request.MachineInventory.GetValueOrDefault(pair.MachineId, 0);
            int toBuy = System.Math.Max(0, uQty - owned);
            if (toBuy > 0)
            {
                missing.Add($"{toBuy}x {pair.Machine.DisplayName}");
                neededCash += toBuy * pair.Machine.EstimateUnitMoneyCost(catalog);
            }
        }

        if (missing.Count == 0)
            return new List<UpgradeRecommendation>
            {
                new("Aumentar Área da Plot", "O primeiro módulo inteiro não coube na área atual com rotas livres.", 0, 0, 0)
            };

        return new List<UpgradeRecommendation>
        {
            new("Completar 1º Módulo", $"Faltam {string.Join(", ", missing)} para fechar o primeiro módulo.", neededCash, 0, 0)
        };
    }

    private static (double Area, double Volume) ComputeBuildableCapacity(BuildSpace space, GameRuleset ruleset)
    {
        var b = space.OverallBounds;
        if (b.Volume <= 120_000)
        {
            long area = 0;
            long vol = 0;
            var max = b.MaxExclusive;
            int minY = b.Min.Y;
            int maxY = ruleset.Is3D ? max.Y : minY + 1;

            for (int z = b.Min.Z; z < max.Z; z++)
            {
                for (int x = b.Min.X; x < max.X; x++)
                {
                    bool floorOk = space.Contains(new GridCoord3D(x, minY, z)) && !space.IsCellOccupiedByFixedAnchorOnly(new GridCoord3D(x, minY, z));
                    if (floorOk) area++;

                    for (int y = minY; y < maxY; y++)
                    {
                        var c = new GridCoord3D(x, y, z);
                        if (space.Contains(c) && !space.IsCellOccupiedByFixedAnchorOnly(c)) vol++;
                    }
                }
            }
            return (area, vol);
        }

        // Aproximação rápida O(R) para plots gigantes
        double approxArea = space.AllowedRegions.Sum(r => (double)r.FootprintArea);
        double approxVol = space.AllowedRegions.Sum(r => (double)r.Volume);
        return (approxArea, ruleset.Is3D ? approxVol : approxArea);
    }

    /// <summary>
    /// Ajusta contagens de processadores <c>FirstCompatible</c> quando o catálogo do canal exige divisores
    /// <c>RoundRobin</c> (sem splitter de 1 célula), garantindo que:
    /// 1) a vazão agregada por produtor não exceda o teto de esteira solta do canal quando houver fanout;
    /// 2) todo fanout produtor→consumidor admita partição em potências exatas da aridade (ex.: 11 → [4,4,2,1]).
    /// </summary>
    private static void ApplyBalancedRoundRobinCounts(
        Dictionary<RecipeMachinePair, int> counts,
        FactoryCatalog catalog,
        IReadOnlyList<TransportPieceDef> transportPieces,
        int maxGroupSize)
    {
        if (transportPieces.Count == 0 || counts.Count < 2) return;
        var entries = counts.Keys.ToList();
        var arityByChannel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var looseCapByChannel = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        string ResolveChannel(string itemId) =>
            catalog.Items.TryGetValue(itemId, out var itemDef)
                ? itemDef.ChannelId
                : FlowChannel.Solid.ToString().ToLowerInvariant();

        int GetChannelArity(string itemId)
        {
            string chId = ResolveChannel(itemId);
            if (!arityByChannel.TryGetValue(chId, out int arity))
            {
                arity = RoundRobinFanoutGuide.DetectRequiredRoundRobinArity(transportPieces, chId);
                arityByChannel[chId] = arity;
            }
            return arity;
        }

        double GetChannelMaxLooseBeltRate(string itemId)
        {
            string chId = ResolveChannel(itemId);
            if (!looseCapByChannel.TryGetValue(chId, out double cap))
            {
                cap = transportPieces
                    .Where(p => string.Equals(p.ChannelId, chId, StringComparison.OrdinalIgnoreCase) &&
                        !p.IsTeleporter && p.StackSize <= 1 && p.IsFlatHorizontal &&
                        p.MaxRatePerSecond > 0.0)
                    .Select(p => p.MaxRatePerSecond)
                    .DefaultIfEmpty(0.0)
                    .Max();
                looseCapByChannel[chId] = cap;
            }
            return cap;
        }

        // Estima a taxa efetiva de cada consumidor respeitando o gargalo das etapas de extração
        double extractionLimitRate = double.PositiveInfinity;
        foreach (var ext in entries.Where(e => e.Recipe.IsExtractionRecipe))
        {
            foreach (var (item, qty) in ext.Recipe.Outputs)
            {
                double r = counts[ext] * ext.CyclesPerSec * qty;
                if (r > 0 && r < extractionLimitRate)
                    extractionLimitRate = r;
            }
        }

        for (int pass = 0; pass < entries.Count; pass++)
        {
            bool changed = false;
            foreach (var producer in entries)
            {
                if (producer.Recipe.IsExtractionRecipe) continue;
                if (producer.Machine.OutputDistribution != OutputDistribution.FirstCompatible) continue;
                int prodCount = counts[producer];
                int neededMinProducers = prodCount;

                foreach (var outItem in producer.Recipe.Outputs.Keys)
                {
                    int rrArity = GetChannelArity(outItem);
                    if (rrArity < 2) continue;

                    int totalConsumers = 0;
                    double rawConsumerDemand = 0.0;
                    foreach (var consumer in entries)
                    {
                        if (ReferenceEquals(consumer, producer)) continue;
                        if (consumer.Recipe.Inputs.TryGetValue(outItem, out double inQty))
                        {
                            totalConsumers += counts[consumer];
                            rawConsumerDemand += counts[consumer] * consumer.CyclesPerSec * inQty;
                        }
                    }

                    // 1) Evita que 1 produtor precise escoar vazão solta acima do limite das esteiras do canal
                    double maxLooseRate = GetChannelMaxLooseBeltRate(outItem);
                    if (maxGroupSize > 4 && producer.Recipe.PreserveStacks && maxLooseRate > Eps)
                    {
                        string channel = ResolveChannel(outItem);
                        int stackSize = transportPieces.Where(piece => piece.ChannelId == channel && piece.StackSize > 1)
                            .Select(piece => piece.StackSize).DefaultIfEmpty(1).Max();
                        maxLooseRate *= stackSize;
                    }
                    double effectiveDemand = double.IsFinite(extractionLimitRate)
                        ? System.Math.Min(rawConsumerDemand, extractionLimitRate)
                        : rawConsumerDemand;
                    if (maxLooseRate > 1e-6 && effectiveDemand > maxLooseRate * neededMinProducers + 1e-6)
                    {
                        int byRate = (int)System.Math.Ceiling(effectiveDemand / maxLooseRate - 1e-6);
                        if (byRate > neededMinProducers)
                            neededMinProducers = byRate;
                    }

                    // 2) Garante partição em potências exatas da aridade RoundRobin (ex.: 11 → [4,4,2,1])
                    if (totalConsumers <= neededMinProducers) continue;
                    if (RoundRobinFanoutGuide.PartitionConsumersIntoPowerOfArityGroups(
                            neededMinProducers, totalConsumers, rrArity, maxGroupSize) is null)
                    {
                        int minGroups = RoundRobinFanoutGuide.ComputeMinimumPowerGroups(totalConsumers, rrArity, maxGroupSize);
                        if (minGroups > neededMinProducers)
                            neededMinProducers = minGroups;
                    }
                }

                if (neededMinProducers > prodCount)
                {
                    counts[producer] = neededMinProducers;
                    changed = true;
                }
            }

            if (!changed) break;
        }
    }

    private static int ComputeGcd(int a, int b)
    {
        a = System.Math.Abs(a);
        b = System.Math.Abs(b);
        while (b != 0) { int t = a % b; a = b; b = t; }
        return a;
    }
}
