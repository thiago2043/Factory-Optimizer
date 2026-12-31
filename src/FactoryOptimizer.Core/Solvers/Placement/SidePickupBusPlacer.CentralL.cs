using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Grupos puros de extratoras do barramento centralizado em L (<c>central_l</c>).
/// Cada grupo é coletado em esteiras desempilhadas (no máximo 18 extratoras por linha)
/// e empilhado antes de entrar nas rodovias principais dos 3 processadores centrais.
/// </summary>
internal enum CentralLMineGroup
{
    C0_Z1,
    C0_Z2W,
    C0_Z2E,
    C0_Z3W,
    C0_Z3E,
    C0_Z4W,
    C0_Z4E,
    C1_Z1,
    C1_Z0W,
    C1_Z0E,
    C1_X0D1,
    C1_X0D2,
    C1_X1D1,
    C1_X1D2,
    C1_ELow,
    C1_EHigh
}

/// <summary>
/// Especificação completa do layout centralizado em L (<c>central_l</c>) para roteamento
/// 100% determinístico: 10 zonas de venda compartilhadas, 35 consumidoras no térreo,
/// 3 ou 4 processadores centrais (1+2 ou 2+2), 2 troncos empilhados terminando na mesma consumidora,
/// 68 retiradas laterais e 180 extratoras puras (90+90) pré-empilhadas em 15 empilhadores.
/// </summary>
internal sealed record CentralLBusSpec(
    BoundingBox3D Bar,
    BoundingBox3D Wing,
    IReadOnlyList<MachineInstance> ColA,
    IReadOnlyList<MachineInstance> ColB,
    MachineInstance Q0,
    MachineInstance Q1,
    IReadOnlyList<MachineInstance> ColC,
    IReadOnlyList<MachineInstance> ColD,
    IReadOnlyList<MachineInstance> ColE,
    MachineInstance F,
    MachineInstance G,
    FixedAnchor SellA,
    FixedAnchor SellB1,
    FixedAnchor SellB2,
    FixedAnchor SellQ0,
    FixedAnchor SellQ1,
    FixedAnchor SellC0,
    FixedAnchor SellC3,
    FixedAnchor SellBS,
    FixedAnchor SellNEE,
    FixedAnchor SellNES,
    MachineInstance Final0,
    MachineInstance Pre1,
    MachineInstance Final1,
    RecipeDef RecA,
    RecipeDef RecB,
    string Item0,
    string Item1,
    string Raw0,
    string Raw1,
    IReadOnlyDictionary<CentralLMineGroup, IReadOnlyList<MachineInstance>> MineGroups,
    CentralLTransport Transport,
    MachineInstance? Pre0 = null);

internal readonly record struct CentralLTransport(
    TransportPieceDef ShortBelt,
    TransportPieceDef LongBelt,
    TransportPieceDef RisingRamp,
    TransportPieceDef Stacker,
    TransportPieceDef Tap);

internal static partial class SidePickupBusPlacer
{
    // Selecione as peças com os mesmos requisitos da geometria. O roteador recebe essas definições.
    private static CentralLTransport? FindCentralLTransport(
        IReadOnlyList<TransportPieceDef> registered, string channel, bool postProcessing)
    {
        var pieces = registered.Where(piece => piece.ChannelId == channel &&
                !piece.IsTeleporter && !piece.IsJunctionOnly &&
                piece.Connections is { Outputs.Count: >= 2 } &&
                (piece.AllowedHeadings.Count == 0 || piece.AllowedHeadings.Count == 4))
            .OrderBy(piece => piece.RoutingCost).ToArray();
        var belts = pieces.Where(piece => piece.StackSize == 1 && piece.TakeUnitsPerVolume == 0).ToArray();
        var belt1 = belts.FirstOrDefault(piece => piece.IsFlatHorizontal && SizeOf(piece) == new GridCoord3D(1, 1, 2) &&
            HasPairedInputs(piece, Direction3D.East, Direction3D.West, Direction3D.Up));
        var belt3 = belts.FirstOrDefault(piece => piece.IsFlatHorizontal && SizeOf(piece) == new GridCoord3D(3, 1, 2) &&
            HasPairedInputs(piece, Direction3D.West, Direction3D.Up));
        var ramp = belts.FirstOrDefault(piece => piece.SegmentKind == TransportSegmentKind.RampOrLiftUp &&
            SizeOf(piece) == new GridCoord3D(3, 3, 2) && HasPairedInputs(piece) &&
            piece.Connections!.Outputs.All(port => port.ExitOffset == new GridCoord3D(0, 1, 0)));
        var stacker = pieces.FirstOrDefault(piece => piece.TakeUnitsPerVolume == 0 && piece.StackSize >= 5 &&
            IsContainerForTrunk(piece) && (!postProcessing || piece.Connections!.Distribution == OutputDistribution.RoundRobin));
        var tap = pieces.FirstOrDefault(piece => piece.TakeUnitsPerVolume > 0 && IsContainerForTrunk(piece));
        return belt1 is not null && belt3 is not null && ramp is not null && stacker is not null && tap is not null
            ? new CentralLTransport(belt1, belt3, ramp, stacker, tap)
            : null;

        static GridCoord3D MinOf(TransportPieceDef piece) => new(
            piece.SweptLocalCells.Min(cell => cell.X),
            piece.SweptLocalCells.Min(cell => cell.Y),
            piece.SweptLocalCells.Min(cell => cell.Z));

        static GridCoord3D SizeOf(TransportPieceDef piece) => new GridCoord3D(
            piece.SweptLocalCells.Max(cell => cell.X),
            piece.SweptLocalCells.Max(cell => cell.Y),
            piece.SweptLocalCells.Max(cell => cell.Z)) - MinOf(piece) + GridCoord3D.One;

        static bool HasPairedInputs(TransportPieceDef piece, params Direction3D[] sharedFaces)
        {
            var origin = GridCoord3D.Zero - MinOf(piece);
            var near = GridCoord3D.Zero;
            var far = near.Step(Direction3D.South);
            return piece.AcceptsInputAt(origin, Direction3D.East, near, Direction3D.North) &&
                   piece.AcceptsInputAt(origin, Direction3D.East, far, Direction3D.South) &&
                   sharedFaces.All(face => piece.AcceptsInputAt(origin, Direction3D.East, near, face) &&
                                           piece.AcceptsInputAt(origin, Direction3D.East, far, face));
        }

        static bool IsContainerForTrunk(TransportPieceDef piece) => SizeOf(piece) == new GridCoord3D(2, 2, 2) &&
            piece.Connections!.Outputs.All(port => port.Cell.Y - MinOf(piece).Y == 1 && (port.MaxHorizontalSight ?? 1) >= 2);
    }

    private readonly record struct CentralLProcessorPoses(
        GridCoord3D? Pre0Origin,
        GridCoord3D Final0Origin,
        int Final0Rot,
        GridCoord3D Pre1Origin,
        GridCoord3D Final1Origin);

    /// <summary>
    /// Resolve dinamicamente as posições e orientações dos processadores centrais (1+2 ou 2+2)
    /// verificando apenas as portas de entrada/saída e os envelopes livres do núcleo do barramento em L.
    /// </summary>
    private static bool TryResolveCentralLProcessors(
        BusTopology topo, int ox, int oy, int oz, out CentralLProcessorPoses poses)
    {
        poses = default;
        bool hasPre0 = topo.Chain0.PreAlloc is not null;
        if (topo.Chain0.PreStages.Count > 1 || topo.Chain1.PreStages.Count > 1) return false;
        if (hasPre0 && topo.Chain0.PreDef is null) return false;
        if (topo.Chain1.PreAlloc is null || topo.Chain1.PreDef is null) return false;

        // Pre1 (rot=2, Y=oy+2): face Leste em ox+44, saída Oeste para (ox+39, oy+2, oz+28..29).
        var pre1Def = topo.Chain1.PreDef;
        if (pre1Def.Size.X > 5 || pre1Def.Size.Y > 2 || pre1Def.Size.Z > 4) return false;
        GridCoord3D? pre1Origin = null;
        int pre1Dx = 45 - pre1Def.Size.X;
        for (int dz = 26; dz <= 30 - pre1Def.Size.Z; dz++)
        {
            var origin = new GridCoord3D(ox + pre1Dx, oy + 2, oz + dz);
            var probe = new MachineInstance("__probe_p1", pre1Def, origin, rotationQuarterTurns: 2, topo.Chain1.PreAlloc.RecipeId);
            var ports = probe.GetExternalPorts();
            bool hasUp = ports.Any(p => p.Definition.Direction != PortDirection.Output &&
                                        p.WorldCell == new GridCoord3D(ox + 44, oy + 2, oz + 27) &&
                                        p.WorldFace == Direction3D.Up);
            bool hasEast = ports.Any(p => p.Definition.Direction != PortDirection.Output &&
                                          p.WorldCell == new GridCoord3D(ox + 44, oy + 2, oz + 27) &&
                                          p.WorldFace == Direction3D.East);
            bool out28 = ports.Any(p => p.Definition.Direction != PortDirection.Input &&
                                        p.WorldFace == Direction3D.West &&
                                        p.ExternalNeighborCell == new GridCoord3D(ox + 39, oy + 2, oz + 28));
            bool out29 = ports.Any(p => p.Definition.Direction != PortDirection.Input &&
                                        p.WorldFace == Direction3D.West &&
                                        p.ExternalNeighborCell == new GridCoord3D(ox + 39, oy + 2, oz + 29));
            if (!hasUp || !hasEast || (!out28 && !out29)) continue;
            if (out28)
            {
                pre1Origin = origin;
                break;
            }
            if (pre1Origin is null) pre1Origin = origin;
        }
        if (pre1Origin is null) return false;

        // Final1 (rot=0, Y=oy): face Leste em ox+33, entrada Up em oz+28..29 e saída Leste para oz+26..27.
        var f1Def = topo.Chain1.FinalDef;
        if (f1Def.Size.X > 5 || f1Def.Size.Y > 3 || f1Def.Size.Z > 4) return false;
        GridCoord3D? final1Origin = null;
        int f1Dx = 34 - f1Def.Size.X;
        for (int dz = 26; dz <= 30 - f1Def.Size.Z; dz++)
        {
            var origin = new GridCoord3D(ox + f1Dx, oy, oz + dz);
            var probe = new MachineInstance("__probe_f1", f1Def, origin, rotationQuarterTurns: 0, topo.Chain1.FinalAlloc.RecipeId);
            var ports = probe.GetExternalPorts();
            bool hasUp = ports.Any(p => p.Definition.Direction != PortDirection.Output &&
                                        p.WorldFace == Direction3D.Up &&
                                        (p.WorldCell == new GridCoord3D(ox + 33, oy, oz + 29) ||
                                         p.WorldCell == new GridCoord3D(ox + 33, oy, oz + 28)));
            bool hasEastOut = ports.Any(p => p.Definition.Direction != PortDirection.Input &&
                                             p.WorldFace == Direction3D.East &&
                                             (p.ExternalNeighborCell == new GridCoord3D(ox + 34, oy, oz + 27) ||
                                              p.ExternalNeighborCell == new GridCoord3D(ox + 34, oy, oz + 26)));
            if (!hasUp || !hasEastOut) continue;
            final1Origin = origin;
            break;
        }
        if (final1Origin is null) return false;

        // Cadeia 0: mantém geometria 1+2 original ou resolve dinamicamente o par Pre0+Final0 (2+2).
        GridCoord3D? pre0Origin = null;
        GridCoord3D final0Origin;
        int final0Rot;
        if (!hasPre0)
        {
            if (topo.Chain0.FinalDef.Size != new GridCoord3D(7, 2, 6)) return false;
            final0Origin = new GridCoord3D(ox + 24, oy + 2, oz + 30);
            final0Rot = 3;
        }
        else
        {
            var pre0Def = topo.Chain0.PreDef!;
            if (pre0Def.Size.X > 5 || pre0Def.Size.Y > 2 || pre0Def.Size.Z > 6) return false;
            BoundingBox3D pre0Bounds = default;
            for (int dz = 35; dz <= 41 - pre0Def.Size.Z; dz++)
            {
                var origin = new GridCoord3D(ox + 25, oy + 2, oz + dz);
                var probe = new MachineInstance("__probe_p0", pre0Def, origin, rotationQuarterTurns: 2, topo.Chain0.PreAlloc!.RecipeId);
                var ports = probe.GetExternalPorts();
                bool hasUp = ports.Any(p => p.Definition.Direction != PortDirection.Output &&
                                            p.WorldCell == new GridCoord3D(ox + 25, oy + 2, oz + 37) &&
                                            p.WorldFace == Direction3D.Up);
                bool hasWestOut = ports.Any(p => p.Definition.Direction != PortDirection.Input &&
                                                 p.WorldFace == Direction3D.West &&
                                                 p.ExternalNeighborCell == new GridCoord3D(ox + 24, oy + 2, oz + 36));
                if (!hasUp || !hasWestOut) continue;
                pre0Origin = origin;
                pre0Bounds = probe.Bounds;
                break;
            }
            if (pre0Origin is null) return false;

            var f0Def = topo.Chain0.FinalDef;
            if (f0Def.Size.X > 5 || f0Def.Size.Y > 3 || f0Def.Size.Z > 11) return false;
            GridCoord3D? foundF0 = null;
            for (int dz = 30; dz <= 41 - f0Def.Size.Z; dz++)
            {
                var origin = new GridCoord3D(ox + 25, oy, oz + dz);
                var probe = new MachineInstance("__probe_f0", f0Def, origin, rotationQuarterTurns: 2, topo.Chain0.FinalAlloc.RecipeId);
                if (probe.Bounds.Intersects(pre0Bounds)) continue;
                var ports = probe.GetExternalPorts();
                bool hasUp = ports.Any(p => p.Definition.Direction != PortDirection.Output &&
                                            p.WorldFace == Direction3D.Up &&
                                            (p.WorldCell == new GridCoord3D(ox + 25, oy, oz + 34) ||
                                             p.WorldCell == new GridCoord3D(ox + 25, oy, oz + 33)));
                bool hasWestOut = ports.Any(p => p.Definition.Direction != PortDirection.Input &&
                                                 p.WorldFace == Direction3D.West &&
                                                 p.ExternalNeighborCell == new GridCoord3D(ox + 24, oy, oz + 32));
                if (!hasUp || !hasWestOut) continue;
                foundF0 = origin;
                break;
            }
            if (foundF0 is null) return false;
            final0Origin = foundF0.Value;
            final0Rot = 2;
        }

        poses = new CentralLProcessorPoses(pre0Origin, final0Origin, final0Rot, pre1Origin.Value, final1Origin.Value);
        return true;
    }

    private static bool HasRequiredCentralLDimensions(
        FactoryCatalog catalog,
        BusTopology topo,
        LShapeGeometry shape,
        RoutingOptions routingOptions,
        out CentralLTransport selectedTransport,
        out CentralLProcessorPoses processorPoses)
    {
        selectedTransport = default;
        processorPoses = default;
        bool hasPre0 = topo.Chain0.PreAlloc is not null;
        if (topo.Chain0.PreStages.Count > 1 || topo.Chain1.PreStages.Count > 1) return false;
        if (hasPre0 && topo.Chain0.PreDef is null) return false;
        if (topo.Chain1.PreAlloc is null || topo.Chain1.PreDef is null) return false;
        if (topo.DC != 6 || topo.WC != 6 || topo.HC != 4 ||
            topo.ExtW != 5 || topo.ExtD != 5 || topo.ExtH != 5 ||
            topo.DeckCount < 2 || topo.BeltWidth != 2)
            return false;
        if (topo.SellDepth != 3 || topo.SellTemplate.UnrotatedSize != new GridCoord3D(3, 1, 3))
            return false;
        if (shape.Bar.Size.X < 60 || shape.Bar.Size.Z < 30 ||
            shape.Wing.Size.X < 30 || shape.Wing.Size.Z < 30 ||
            shape.Bar.Size.Y < 14 || shape.Wing.Size.Y < 14)
            return false;
        if (topo.Chain0.Extractors.Count != 1 || topo.Chain1.Extractors.Count != 1)
            return false;

        // Resolve genericamentes as poses dos processadores centrais (1+2 ou 2+2) pelas portas reais.
        if (!TryResolveCentralLProcessors(topo, shape.Bar.Min.X, shape.Bar.Min.Y, shape.Bar.Min.Z, out processorPoses))
            return false;

        // Exige preservação de pilhas nos processadores para operar com 1 tronco empilhado por cadeia.
        RecipeDef? p0Rec = null;
        if (hasPre0 && !catalog.Recipes.TryGetValue(topo.Chain0.PreAlloc!.RecipeId, out p0Rec))
            return false;
        if (!catalog.Recipes.TryGetValue(topo.Chain0.FinalAlloc.RecipeId, out var f0Rec) ||
            !catalog.Recipes.TryGetValue(topo.Chain1.PreAlloc.RecipeId, out var p1Rec) ||
            !catalog.Recipes.TryGetValue(topo.Chain1.FinalAlloc.RecipeId, out var f1Rec))
            return false;
        if ((hasPre0 && !p0Rec!.PreserveStacks) ||
            !f0Rec.PreserveStacks || !p1Rec.PreserveStacks || !f1Rec.PreserveStacks)
            return false;

        if (FindCentralLTransport(routingOptions.TransportPieces ?? [], topo.FlatBelt.ChannelId, postProcessing: false)
            is not { } transport)
            return false;
        selectedTransport = transport;
        var stackPacer = transport.Stacker;

        // Verificações genéricas de vazão usando os dados reais do catálogo.
        var ext0Info = topo.Chain0.Extractors[0];
        var ext1Info = topo.Chain1.Extractors[0];
        if (!catalog.Recipes.TryGetValue(ext0Info.Alloc.RecipeId, out var ext0Rec) ||
            !catalog.Recipes.TryGetValue(ext1Info.Alloc.RecipeId, out var ext1Rec))
            return false;

        double ext0Rate = ext0Rec.CyclesPerSecond(ext0Info.Def, 1) * ext0Rec.Outputs.Values.Max();
        double ext1Rate = ext1Rec.CyclesPerSecond(ext1Info.Def, 1) * ext1Rec.Outputs.Values.Max();
        double maxMineRate = System.Math.Max(ext0Rate, ext1Rate);
        double baseBeltRate = System.Math.Min(topo.FlatBelt.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell);
        int stackSize = stackPacer.StackSize;

        // Maior ramal desempilhado e maior empilhador atendem 18 extratoras.
        if (18 * maxMineRate > baseBeltRate + 1e-6) return false;
        double maxStackerPacked = 18 * maxMineRate / stackSize;
        if (maxStackerPacked > stackPacer.MaxRatePerSecond + 1e-6) return false;
        if (stackPacer.MaxPackedRatePerSecond is { } maxPacked && double.IsFinite(maxPacked) &&
            maxStackerPacked > maxPacked + 1e-6)
            return false;

        // Tronco único empilhado transporta a saída de 90 extratoras.
        if (90 * maxMineRate > baseBeltRate * stackSize + 1e-6) return false;

        // Capacidade de 1 processador central por estágio atendendo 90 extratoras.
        if (hasPre0)
        {
            double p0Cap = p0Rec!.CyclesPerSecond(topo.Chain0.PreDef!, 1) * p0Rec.Outputs.Values.Max();
            if (p0Cap < 90 * ext0Rate - 1e-6) return false;
        }
        double f0Cap = f0Rec.CyclesPerSecond(topo.Chain0.FinalDef, 1) * f0Rec.Outputs.Values.Max();
        double p1Cap = p1Rec.CyclesPerSecond(topo.Chain1.PreDef, 1) * p1Rec.Outputs.Values.Max();
        double f1Cap = f1Rec.CyclesPerSecond(topo.Chain1.FinalDef, 1) * f1Rec.Outputs.Values.Max();
        return f0Cap >= 90 * ext0Rate - 1e-6 &&
               p1Cap >= 90 * ext1Rate - 1e-6 &&
               f1Cap >= 90 * ext1Rate - 1e-6;
    }

    private static SidePickupBusGeometry? TryBuildCentralLGeometry(
        FactoryCatalog catalog,
        ProductionPlan probePlan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds)
    {
        var shape = TryDetectDenseLShape(buildSpace);
        if (shape is null) return null;

        var probeBox = new BoundingBox3D(shape.Value.Bar.Min, shape.Value.Wing.Size);
        var topo = TryAnalyzeTopology(catalog, probePlan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true);
        if (topo is null || !CanShareSellZoneAllFaces(topo.SellTemplate) ||
            !HasRequiredCentralLDimensions(catalog, topo, shape.Value, routingOptions, out _, out _))
            return null;

        // Vários empilhadores operam em paralelo antes de convergir na rodovia empilhada;
        // portanto o limite do tronco único é a taxa da esteira multiplicada pelo tamanho da pilha.
        double baseBeltRate = System.Math.Min(topo.FlatBelt.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell);
        double maxTrunkRate = baseBeltRate * topo.StackPacer!.StackSize;

        return new SidePickupBusGeometry(
            MinConsumers: 35,
            MaxConsumers: 35,
            MaxExtPerChain: 90,
            MaxTotalExt: 180,
            MaxTrunkItemRatePerSecond: maxTrunkRate,
            ConsumerPrimaryRecipeId: topo.Consumer.PrimaryRecipe.Id,
            ConsumerMirrorRecipeId: topo.Consumer.MirrorRecipe.Id,
            ConsumerMachineId: topo.Consumer.MachineDef.Id,
            Chain0FinalRecipeId: topo.Chain0.FinalAlloc.RecipeId,
            Chain1FinalRecipeId: topo.Chain1.FinalAlloc.RecipeId,
            Chain1PreRecipeId: topo.Chain1.PreAlloc?.RecipeId,
            Chain0ExtractorRecipeIds: topo.Chain0.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            Chain1ExtractorRecipeIds: topo.Chain1.Extractors.Select(e => e.Alloc.RecipeId).ToArray(),
            ZoneCount: 1,
            Strategy: "central_l",
            RequiredFixedPerChain: 1,
            Chain0PreRecipeId: topo.Chain0.PreAlloc?.RecipeId);
    }

    private static SidePickupBusPlan? TryBuildCentralLShape(
        FactoryCatalog catalog,
        ProductionPlan plan,
        BuildSpace buildSpace,
        GameRuleset ruleset,
        PlacementOptions placementOptions,
        RoutingOptions routingOptions,
        IReadOnlySet<string>? allowedRecipeIds)
    {
        var shape = TryDetectDenseLShape(buildSpace);
        if (shape is null) return null;
        var bar = shape.Value.Bar;
        var wing = shape.Value.Wing;

        var probeBox = new BoundingBox3D(bar.Min, wing.Size);
        var topo = TryAnalyzeTopology(catalog, plan, buildSpace, ruleset, routingOptions,
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true);
        if (topo is null || !CanShareSellZoneAllFaces(topo.SellTemplate) ||
            !HasRequiredCentralLDimensions(catalog, topo, shape.Value, routingOptions, out var transport, out var poses))
            return null;

        var ext0Info = topo.Chain0.Extractors[0];
        var ext1Info = topo.Chain1.Extractors[0];
        if (ext0Info.Alloc.RoundedMachines != 90 || ext1Info.Alloc.RoundedMachines != 90)
            return null;

        int ox = bar.Min.X;
        int oy = bar.Min.Y;
        int oz = bar.Min.Z;
        int d1 = oy + topo.HC;
        int d2 = d1 + topo.ExtH;

        var baseSpace = buildSpace.WithoutAutoPlacedAnchors();
        var layout = new FactoryLayout(baseSpace, ruleset, placementOptions.Physics);
        var anchors = new List<FixedAnchor>(baseSpace.FixedAnchors);
        var instancesByRecipe = new Dictionary<string, List<MachineInstance>>(StringComparer.OrdinalIgnoreCase);

        void RegisterInstance(MachineInstance inst, string recipeId)
        {
            if (!instancesByRecipe.TryGetValue(recipeId, out var list))
            {
                list = [];
                instancesByRecipe[recipeId] = list;
            }
            list.Add(inst);
        }

        bool TryAddMachine(MachineInstance inst, string recipeId)
        {
            if (!IsValidPlaceable(inst, layout)) return false;
            layout.AddPlaceable(inst);
            RegisterInstance(inst, recipeId);
            return true;
        }

        int sellCounter = 0;
        FixedAnchor? TryAddSellZone(int dx, int y, int dz)
        {
            string sellId = sellCounter == 0 ? topo.SellTemplate.InstanceId : $"{topo.SellTemplate.InstanceId}#auto{sellCounter + 1}";
            string sellName = sellCounter == 0 ? topo.SellTemplate.DisplayName : $"{topo.SellTemplate.DisplayName} #{sellCounter + 1}";
            sellCounter++;
            var anchor = topo.SellTemplate.WithIdentityAndPlacement(
                sellId, sellName, new GridCoord3D(ox + dx, y, oz + dz), newRotationQuarterTurns: 0);
            if (!baseSpace.Contains(anchor.Bounds) ||
                anchors.Any(a => a.Bounds.Intersects(anchor.Bounds)) ||
                layout.Placeables.Values.Any(p => p.Bounds.Intersects(anchor.Bounds)))
                return null;
            anchors.Add(anchor);
            return anchor;
        }

        // 1. 10 zonas de venda compartilhadas no térreo.
        var sellA = TryAddSellZone(0, oy, 38);
        var sellB1 = TryAddSellZone(20, oy, 12);
        var sellB2 = TryAddSellZone(20, oy, 15);
        var sellQ0 = TryAddSellZone(23, oy, 11);
        var sellQ1 = TryAddSellZone(23, oy, 15);
        var sellC0 = TryAddSellZone(26, oy, 2);
        var sellC3 = TryAddSellZone(23, oy, 26);
        var sellBS = TryAddSellZone(20, oy, 46);
        var sellNEE = TryAddSellZone(57, oy, 0);
        var sellNES = TryAddSellZone(54, oy, 25);
        if (sellA is null || sellB1 is null || sellB2 is null || sellQ0 is null || sellQ1 is null ||
            sellC0 is null || sellC3 is null || sellBS is null || sellNEE is null || sellNES is null)
            return null;

        layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

        // 2. 35 consumidoras todas no térreo (Y=oy) com receitas dinâmicas RecA/RecB.
        var recA = topo.RecA;
        var recB = topo.RecB;
        int machineSeq = 0;
        MachineInstance? AddMachine(MachineDef def, RecipeDef rec, int dx, int y, int dz, int rot)
        {
            machineSeq++;
            var inst = new MachineInstance($"{rec.Id}#{machineSeq}", def,
                new GridCoord3D(ox + dx, y, oz + dz), rot, rec.Id);
            return TryAddMachine(inst, rec.Id) ? inst : null;
        }

        MachineInstance? AddConsumer(RecipeDef rec, int dx, int y, int dz, int rot) =>
            AddMachine(topo.Consumer.MachineDef, rec, dx, y, dz, rot);

        var colA = new List<MachineInstance>(10);
        for (int i = 0; i < 10; i++)
        {
            var m = AddConsumer(recB, i == 6 ? 3 : 2, oy, 6 * i, 2);
            if (m is null) return null;
            colA.Add(m);
        }

        var colB = new List<MachineInstance>(9);
        for (int i = 0; i < 9; i++)
        {
            var m = AddConsumer(recA, i is 5 or 6 ? 15 : 14, oy, 3 + 6 * i, 0);
            if (m is null) return null;
            colB.Add(m);
        }

        var q0 = AddConsumer(recB, 22, oy, 5, 1);
        var q1 = AddConsumer(recA, 20, oy, 18, 3);
        if (q0 is null || q1 is null) return null;

        RecipeDef[] colCRecs = [recB, recA, recB, recA];
        RecipeDef[] colDRecs = [recB, recA, recB, recA];
        RecipeDef[] colERecs = [recA, recB, recA, recA];
        var colC = new List<MachineInstance>(4);
        var colD = new List<MachineInstance>(4);
        var colE = new List<MachineInstance>(4);
        for (int i = 0; i < 4; i++)
        {
            var mc = AddConsumer(colCRecs[i], 29, oy, 2 + 6 * i, 2);
            var md = AddConsumer(colDRecs[i], 40, oy, 2 + 6 * i, 0);
            var me = AddConsumer(colERecs[i], 48, oy, 2 + 6 * i, 2);
            if (mc is null || md is null || me is null) return null;
            colC.Add(mc);
            colD.Add(md);
            colE.Add(me);
        }

        var f = AddConsumer(recA, 24, oy, 41, 1);
        var g = AddConsumer(recB, 24, oy, 49, 3);
        if (f is null || g is null) return null;

        // 3. Processadores centrais (1+2 ou 2+2).
        var f0Rec = catalog.Recipes[topo.Chain0.FinalAlloc.RecipeId];
        var p1Rec = catalog.Recipes[topo.Chain1.PreAlloc!.RecipeId];
        var f1Rec = catalog.Recipes[topo.Chain1.FinalAlloc.RecipeId];

        MachineInstance? pre0 = null;
        if (poses.Pre0Origin is { } p0Origin)
        {
            var p0Rec = catalog.Recipes[topo.Chain0.PreAlloc!.RecipeId];
            pre0 = AddMachine(topo.Chain0.PreDef!, p0Rec, p0Origin.X - ox, p0Origin.Y, p0Origin.Z - oz, 2);
        }
        var final0 = AddMachine(topo.Chain0.FinalDef, f0Rec,
            poses.Final0Origin.X - ox, poses.Final0Origin.Y, poses.Final0Origin.Z - oz, poses.Final0Rot);
        var final1 = AddMachine(topo.Chain1.FinalDef, f1Rec,
            poses.Final1Origin.X - ox, poses.Final1Origin.Y, poses.Final1Origin.Z - oz, 0);
        var pre1 = AddMachine(topo.Chain1.PreDef!, p1Rec,
            poses.Pre1Origin.X - ox, poses.Pre1Origin.Y, poses.Pre1Origin.Z - oz, 2);
        if ((topo.Chain0.PreAlloc is not null && pre0 is null) ||
            final0 is null || final1 is null || pre1 is null)
            return null;

        // 4. 180 extratoras puras (90 chain0 + 90 chain1).
        var ext0Rec = catalog.Recipes[ext0Info.Alloc.RecipeId];
        var ext1Rec = catalog.Recipes[ext1Info.Alloc.RecipeId];
        string raw0 = ext0Rec.Outputs.Keys.First();
        string raw1 = ext1Rec.Outputs.Keys.First();

        int ext0Count = 0, ext1Count = 0;
        var mineGroups = new Dictionary<CentralLMineGroup, IReadOnlyList<MachineInstance>>();

        MachineInstance? AddExt(int chainIdx, int dx, int y, int dz, int rot)
        {
            var info = chainIdx == 0 ? ext0Info : ext1Info;
            var rec = chainIdx == 0 ? ext0Rec : ext1Rec;
            var inst = AddMachine(info.Def, rec, dx, y, dz, rot);
            if (inst is null) return null;
            if (chainIdx == 0) ext0Count++;
            else ext1Count++;
            return inst;
        }

        bool AddZBayGroup(CentralLMineGroup group, int chainIdx, int bz, int[] d1Xs, int[] d2Xs)
        {
            var placed = new List<MachineInstance>((d1Xs.Length + d2Xs.Length) * 2);
            foreach (var (y, xs) in new[] { (d1, d1Xs), (d2, d2Xs) })
            {
                foreach (int dx in xs)
                {
                    var north = AddExt(chainIdx, dx, y, bz, 1);
                    var south = AddExt(chainIdx, dx, y, bz + 7, 3);
                    if (north is null || south is null) return false;
                    placed.Add(north);
                    placed.Add(south);
                }
            }
            mineGroups[group] = placed;
            return true;
        }

        bool AddXBayGroup(CentralLMineGroup group, int chainIdx, int bx, int y)
        {
            var placed = new List<MachineInstance>(12);
            for (int dz = 0; dz <= 25; dz += 5)
            {
                var west = AddExt(chainIdx, bx, y, dz, 0);
                var east = AddExt(chainIdx, bx + 7, y, dz, 2);
                if (west is null || east is null) return false;
                placed.Add(west);
                placed.Add(east);
            }
            mineGroups[group] = placed;
            return true;
        }

        bool AddEastColGroup(CentralLMineGroup group, int chainIdx, int dx, int y)
        {
            var placed = new List<MachineInstance>(6);
            for (int dz = 0; dz <= 25; dz += 5)
            {
                var m = AddExt(chainIdx, dx, y, dz, 2);
                if (m is null) return false;
                placed.Add(m);
            }
            mineGroups[group] = placed;
            return true;
        }

        if (!AddZBayGroup(CentralLMineGroup.C1_Z0W, 1, 0, [0, 5], [0, 5, 10]) ||
            !AddZBayGroup(CentralLMineGroup.C1_Z0E, 1, 0, [10, 15, 20, 25], [15, 20, 25]) ||
            !AddZBayGroup(CentralLMineGroup.C1_Z1, 1, 12, [0, 5], [0]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z1, 0, 12, [10, 15, 20, 25], [5, 10, 15, 20, 25]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z2W, 0, 24, [0, 5, 10, 15], [0, 5, 10, 15]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z2E, 0, 24, [20, 25], [20, 25]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z3W, 0, 36, [0, 5, 10, 15], [0, 5, 10, 15]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z3E, 0, 36, [20, 25], [20, 25]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z4W, 0, 48, [0, 5, 10, 15], [0, 5, 10, 15]) ||
            !AddZBayGroup(CentralLMineGroup.C0_Z4E, 0, 48, [20, 25], [20, 25]) ||
            !AddXBayGroup(CentralLMineGroup.C1_X0D1, 1, 30, d1) ||
            !AddXBayGroup(CentralLMineGroup.C1_X0D2, 1, 30, d2) ||
            !AddXBayGroup(CentralLMineGroup.C1_X1D1, 1, 42, d1) ||
            !AddXBayGroup(CentralLMineGroup.C1_X1D2, 1, 42, d2) ||
            !AddEastColGroup(CentralLMineGroup.C1_ELow, 1, 55, oy + 3) ||
            !AddEastColGroup(CentralLMineGroup.C1_EHigh, 1, 55, d2))
            return null;

        if (ext0Count != 90 || ext1Count != 90) return null;

        var centralSpec = new CentralLBusSpec(
            Bar: bar, Wing: wing,
            ColA: colA, ColB: colB, Q0: q0, Q1: q1,
            ColC: colC, ColD: colD, ColE: colE, F: f, G: g,
            SellA: sellA, SellB1: sellB1, SellB2: sellB2, SellQ0: sellQ0, SellQ1: sellQ1,
            SellC0: sellC0, SellC3: sellC3, SellBS: sellBS, SellNEE: sellNEE, SellNES: sellNES,
            Final0: final0, Pre1: pre1, Final1: final1,
            RecA: recA, RecB: recB,
            Item0: topo.Chain0.ItemId, Item1: topo.Chain1.ItemId,
            Raw0: raw0, Raw1: raw1,
            MineGroups: mineGroups, Transport: transport, Pre0: pre0);

        var effectivePlan = RebuildEffectivePlan(catalog, plan, instancesByRecipe, topo.Consumer, recA, recB);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [], [], CentralLSpec: centralSpec);
    }
}
