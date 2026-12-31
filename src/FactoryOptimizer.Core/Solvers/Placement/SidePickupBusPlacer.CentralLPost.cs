using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>
/// Grupos puros de extratoras do barramento centralizado em L com pós-processamento (<c>central_l_post</c>).
/// Cada grupo é coletado em esteiras desempilhadas (no máximo 17 extratoras por linha) e empilhado
/// antes de convergir nas rodovias centrais dos 4 processadores (2 por cadeia).
/// </summary>
internal enum CentralLPostMineGroup
{
    C0_Z4_D1,
    C0_Z4_D2,
    C0_Z3_D1,
    C0_Z3_D2,
    C0_Z2_D1,
    C0_Z2_D2,
    C0_Z1,
    C1_Z0E,
    C1_Z0W,
    C1_Z1X5,
    C1_Z1_D1,
    C1_Z1_D2,
    C1_X0N,
    C1_X0S,
    C1_NES_E,
    C1_NES_W_S,
    C1_NES_W_N9,
    C1_NES_W_N4
}

/// <summary>
/// Distribuição de dois insumos em L. A saída pode seguir para venda ou pós-processamento.
/// </summary>
internal sealed record CentralLPostBusSpec(
    BoundingBox3D Bar,
    BoundingBox3D Wing,
    IReadOnlyList<MachineInstance> ColA,
    IReadOnlyList<MachineInstance> ColB,
    IReadOnlyList<MachineInstance> NERN,
    IReadOnlyList<MachineInstance> NERS,
    MachineInstance Dual29,
    MachineInstance Pre0,
    MachineInstance Final0,
    MachineInstance Pre1,
    MachineInstance Final1,
    RecipeDef RecA,
    RecipeDef RecB,
    string Item0,
    string Item1,
    string ConsumerOutputItem,
    string Raw0,
    string Raw1,
    IReadOnlyDictionary<CentralLPostMineGroup, IReadOnlyList<MachineInstance>> MineGroups,
    CentralLTransport Transport,
    FixedAnchor SellTemplate,
    CentralLPostStage? Post);

internal sealed record CentralLPostStage(
    IReadOnlyList<MachineInstance> PostA,
    IReadOnlyList<MachineInstance> PostNE,
    MachineInstance PostNETop,
    IReadOnlyList<IReadOnlyList<MachineInstance>> TowerLeft,
    IReadOnlyList<IReadOnlyList<MachineInstance>> TowerRight,
    FixedAnchor SellAN,
    FixedAnchor SellAS,
    FixedAnchor SellA14,
    FixedAnchor SellNE,
    FixedAnchor SellTW,
    FixedAnchor SellTE,
    FixedAnchor SellTop,
    RecipeDef Recipe,
    string OutputItem)
{
    public IEnumerable<MachineInstance> Machines => PostA.Concat(PostNE).Append(PostNETop)
        .Concat(TowerLeft.SelectMany(floor => floor)).Concat(TowerRight.SelectMany(floor => floor));
}

internal static partial class SidePickupBusPlacer
{
    private static bool HasRequiredCentralLPostDimensions(
        FactoryCatalog catalog,
        BusTopology topo,
        LShapeGeometry shape,
        RoutingOptions routingOptions,
        out CentralLTransport selectedTransport)
    {
        selectedTransport = default;
        if (topo.Chain0.PreStages.Count != 1 || topo.Chain0.PreDef is null) return false;
        if (topo.Chain1.PreStages.Count != 1 || topo.Chain1.PreDef is null) return false;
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

        // Dimensões esperadas dos 4 processadores centrais (2 por cadeia).
        if (topo.Chain0.PreDef.Size != new GridCoord3D(5, 2, 3)) return false;
        if (topo.Chain0.FinalDef.Size != new GridCoord3D(5, 3, 4)) return false;
        if (topo.Chain1.PreDef.Size != new GridCoord3D(5, 2, 3)) return false;
        if (topo.Chain1.FinalDef.Size != new GridCoord3D(5, 3, 4)) return false;

        // Exige preservação de pilhas nos 4 processadores para operar com 1 tronco empilhado por cadeia.
        if (!catalog.Recipes.TryGetValue(topo.Chain0.PreAlloc!.RecipeId, out var p0Rec) ||
            !catalog.Recipes.TryGetValue(topo.Chain0.FinalAlloc.RecipeId, out var f0Rec) ||
            !catalog.Recipes.TryGetValue(topo.Chain1.PreAlloc!.RecipeId, out var p1Rec) ||
            !catalog.Recipes.TryGetValue(topo.Chain1.FinalAlloc.RecipeId, out var f1Rec))
            return false;
        if (!p0Rec.PreserveStacks || !f0Rec.PreserveStacks || !p1Rec.PreserveStacks || !f1Rec.PreserveStacks)
            return false;

        if (FindCentralLTransport(routingOptions.TransportPieces ?? [], topo.FlatBelt.ChannelId, postProcessing: true)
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

        // Maior ramal desempilhado combina 12+5 = 17 extratoras.
        if (17 * maxMineRate > baseBeltRate + 1e-6) return false;
        double maxStackerPacked = 17 * maxMineRate / stackSize;
        if (maxStackerPacked > stackPacer.MaxRatePerSecond + 1e-6) return false;
        if (stackPacer.MaxPackedRatePerSecond is { } maxPacked && double.IsFinite(maxPacked) &&
            maxStackerPacked > maxPacked + 1e-6)
            return false;

        // Cada tronco empilhado transporta a saída de 77 extratoras.
        if (77 * maxMineRate > baseBeltRate * stackSize + 1e-6) return false;

        // Cada um dos 4 processadores centrais comporta as 77 extratoras da sua cadeia.
        double p0Cap = p0Rec.CyclesPerSecond(topo.Chain0.PreDef, 1) * p0Rec.Outputs.Values.Max();
        double f0Cap = f0Rec.CyclesPerSecond(topo.Chain0.FinalDef, 1) * f0Rec.Outputs.Values.Max();
        double p1Cap = p1Rec.CyclesPerSecond(topo.Chain1.PreDef, 1) * p1Rec.Outputs.Values.Max();
        double f1Cap = f1Rec.CyclesPerSecond(topo.Chain1.FinalDef, 1) * f1Rec.Outputs.Values.Max();
        if (p0Cap < 77 * ext0Rate - 1e-6 || f0Cap < 77 * ext0Rate - 1e-6 ||
            p1Cap < 77 * ext1Rate - 1e-6 || f1Cap < 77 * ext1Rate - 1e-6)
            return false;

        if (!topo.RecA.Inputs.TryGetValue(topo.Chain0.ItemId, out double in0Qty) ||
            !topo.RecA.Inputs.TryGetValue(topo.Chain1.ItemId, out double in1Qty))
            return false;
        double in0PerCons = topo.RecA.CyclesPerSecond(topo.Consumer.MachineDef, 1) * in0Qty;
        double in1PerCons = topo.RecA.CyclesPerSecond(topo.Consumer.MachineDef, 1) * in1Qty;
        // Vazão empilhada residual que chega à árvore binária 1->2->4 da cauda após 24 retiradas laterais.
        double maxTailPacked = System.Math.Max(
            System.Math.Max(0.0, 77 * ext0Rate - 24 * in0PerCons),
            System.Math.Max(0.0, 77 * ext1Rate - 24 * in1PerCons)) / stackSize;
        if (maxTailPacked > stackPacer.MaxRatePerSecond + 1e-6) return false;
        if (stackPacer.MaxPackedRatePerSecond is { } maxTailCap && double.IsFinite(maxTailCap) &&
            maxTailPacked > maxTailCap + 1e-6)
            return false;

        if (topo.PostConsumer is not { } post) return true;

        // Pós-processadora 5x3x4 com entradas horizontais no buffer nas faces Oeste/Norte e saída Leste em (4,0,0).
        if (post.MachineDef.Size != new GridCoord3D(5, 3, 4)) return false;
        var probePost = new MachineInstance("__probe_post", post.MachineDef, GridCoord3D.Zero, 0, post.Recipe.Id);
        var postInPorts = probePost.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Output &&
                        post.MachineDef.InputPaths.GetValueOrDefault(p.Definition.Id)?.BufferId == post.InputBufferId)
            .ToArray();
        bool hasWestIn = postInPorts.Any(p => p.WorldFace == Direction3D.West && p.WorldCell.Y == 0 && p.WorldCell.X == 0);
        bool hasNorthIn = postInPorts.Any(p => p.WorldFace == Direction3D.North && p.WorldCell.Y == 0 && p.WorldCell.Z == 0);
        bool hasEastOut0 = probePost.GetExternalPorts().Any(p =>
            p.Definition.Direction != PortDirection.Input &&
            p.WorldFace == Direction3D.East &&
            p.WorldCell == new GridCoord3D(4, 0, 0));
        if (!hasWestIn || !hasNorthIn || !hasEastOut0) return false;

        // O trecho que alimenta as pós-processadoras depende também da velocidade da receita final.
        double consRate = topo.RecA.CyclesPerSecond(topo.Consumer.MachineDef, 1) * topo.RecA.Outputs.Values.Max();
        double postRate = post.Recipe.CyclesPerSecond(post.MachineDef, 1) * post.Recipe.Inputs[post.InputItemId];
        if (9 * consRate > 15 * postRate + 1e-6) return false;
        if (6 * consRate > 10 * postRate + 1e-6) return false;
        if (8 * consRate - 4 * postRate > 10 * postRate + 1e-6) return false;
        // Pico desempilhado na faixa Z=19..20 antes do primeiro desvio de pós-processamento (~6,2 consumidoras).
        return 6.2 * consRate <= baseBeltRate + 1e-6;
    }

    private static SidePickupBusGeometry? TryBuildCentralLPostGeometry(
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
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true,
            allowPostConsumer: true);
        if (topo is null || (topo.PostConsumer is not null && !CanShareSellZoneAllFaces(topo.SellTemplate)) ||
            !HasRequiredCentralLPostDimensions(catalog, topo, shape.Value, routingOptions, out var transport))
            return null;

        double baseBeltRate = System.Math.Min(topo.FlatBelt.MaxRatePerSecond, routingOptions.MaxChannelRatePerCell);
        double maxTrunkRate = baseBeltRate * transport.Stacker.StackSize;

        return new SidePickupBusGeometry(
            MinConsumers: 29,
            MaxConsumers: 29,
            MaxExtPerChain: 77,
            MaxTotalExt: 154,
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
            Strategy: "central_l_post",
            RequiredFixedPerChain: 1,
            Chain0PreRecipeId: topo.Chain0.PreAlloc?.RecipeId,
            PostConsumerRecipeId: topo.PostConsumer?.Recipe.Id,
            PostConsumerMachineId: topo.PostConsumer?.MachineDef.Id,
            MinPostConsumers: topo.PostConsumer is null ? 0 : 49,
            MaxPostConsumers: topo.PostConsumer is null ? 0 : 49);
    }

    private static SidePickupBusPlan? TryBuildCentralLPostShape(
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
            allowedRecipeIds, enforcePlanCounts: false, plotOverride: probeBox, allowMultiRegion: true,
            allowPostConsumer: true);
        if (topo is null || (topo.PostConsumer is not null && !CanShareSellZoneAllFaces(topo.SellTemplate)) ||
            !HasRequiredCentralLPostDimensions(catalog, topo, shape.Value, routingOptions, out var transport))
            return null;

        var ext0Info = topo.Chain0.Extractors[0];
        var ext1Info = topo.Chain1.Extractors[0];
        var post = topo.PostConsumer;
        int consPlanned = plan.Allocations
            .Where(a => string.Equals(a.RecipeId, topo.RecA.Id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a.RecipeId, topo.RecB.Id, StringComparison.OrdinalIgnoreCase))
            .Sum(a => a.RoundedMachines);
        if (ext0Info.Alloc.RoundedMachines != 77 || ext1Info.Alloc.RoundedMachines != 77 ||
            consPlanned != 29 || (post is not null && post.Alloc.RoundedMachines != 49))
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

        // 2. 29 consumidoras duplas no térreo (Y=oy) com alternância de receitas para o corredor duplo.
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

        var colA = new List<MachineInstance>(9);
        var colB = new List<MachineInstance>(9);
        for (int i = 0; i < 9; i++)
        {
            var parRec = i % 2 == 0 ? recA : recB;
            var ma = AddConsumer(parRec, 10, oy, 2 + 6 * i, 2);
            var mb = AddConsumer(parRec, 21, oy, 2 + 6 * i, 0);
            if (ma is null || mb is null) return null;
            colA.Add(ma);
            colB.Add(mb);
        }

        var nern = new List<MachineInstance>(5);
        var ners = new List<MachineInstance>(5);
        for (int c = 0; c < 5; c++)
        {
            var northRec = c % 2 == 0 ? recB : recA;
            // NERS[3] e NERS[4] em rot=1 usam recB para alinhar os slots de entrada com as árvores binárias 1->2->4 de ambos os troncos.
            var southRec = c >= 3 ? recB : northRec;
            var mn = AddConsumer(northRec, 30 + 6 * c, oy, 2, 3);
            var ms = AddConsumer(southRec, 30 + 6 * c, oy, 13, 1);
            if (mn is null || ms is null) return null;
            nern.Add(mn);
            ners.Add(ms);
        }

        var dual29 = AddConsumer(recB, 30, oy, 21, 3);
        if (dual29 is null) return null;

        // 3. 4 processadores centrais (2 por cadeia).
        var p0Rec = catalog.Recipes[topo.Chain0.PreAlloc!.RecipeId];
        var f0Rec = catalog.Recipes[topo.Chain0.FinalAlloc.RecipeId];
        var p1Rec = catalog.Recipes[topo.Chain1.PreAlloc!.RecipeId];
        var f1Rec = catalog.Recipes[topo.Chain1.FinalAlloc.RecipeId];

        var pre0 = AddMachine(topo.Chain0.PreDef!, p0Rec, 25, oy, 56, 2);
        var final0 = AddMachine(topo.Chain0.FinalDef, f0Rec, 20, oy, 56, 2);
        var final1 = AddMachine(topo.Chain1.FinalDef, f1Rec, 38, oy, 23, 1);
        var pre1 = AddMachine(topo.Chain1.PreDef!, p1Rec, 40, oy + 2, 19, 2);
        if (pre0 is null || final0 is null || final1 is null || pre1 is null) return null;

        CentralLPostStage? postStage = null;
        if (post is not null && (postStage = PlacePostStage(post)) is null) return null;

        CentralLPostStage? PlacePostStage(PostConsumerProfile post)
        {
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

            // 1. 7 zonas de venda compartilhadas (4 no térreo, 2 na torre Y=4 e 1 no topo Y=11).
            var sellAN = TryAddSellZone(0, oy, 17);
            var sellAS = TryAddSellZone(0, oy, 45);
            var sellA14 = TryAddSellZone(17, oy + 1, 56);
            var sellNE = TryAddSellZone(42, oy, 27);
            var sellTW = TryAddSellZone(42, d1, 9);
            var sellTE = TryAddSellZone(57, d1, 8);
            var sellTop = TryAddSellZone(48, oy + 11, 20);
            if (sellAN is null || sellAS is null || sellA14 is null || sellNE is null ||
                sellTW is null || sellTE is null || sellTop is null)
                return null;

            layout.UpdateSpace(baseSpace.WithReplacedAnchors(anchors));

            // 4. 49 pós-processadoras (15 em PostA, 3 em PostNE, 1 no topo do átrio e 30 em 3 andares da torre).
            var postA = new List<MachineInstance>(15);
            for (int i = 0; i < 13; i++)
            {
                var mp = AddMachine(post.MachineDef, post.Recipe, 1, oy + 1, 4 + 4 * i, 2);
                if (mp is null) return null;
                postA.Add(mp);
            }
            var postA13 = AddMachine(post.MachineDef, post.Recipe, 2, oy, 56, 2);
            var postA14 = AddMachine(post.MachineDef, post.Recipe, 12, oy + 1, 56, 0);
            if (postA13 is null || postA14 is null) return null;
            postA.Add(postA13);
            postA.Add(postA14);

            var postNE = new List<MachineInstance>(3);
            foreach (int dx in new[] { 42, 50, 54 })
            {
                var mp = AddMachine(post.MachineDef, post.Recipe, dx, oy + 1, 23, 1);
                if (mp is null) return null;
                postNE.Add(mp);
            }
            var postNETop = AddMachine(post.MachineDef, post.Recipe, 51, oy + 11, 20, 3);
            if (postNETop is null) return null;

            var towerLeft = new List<IReadOnlyList<MachineInstance>>(3);
            var towerRight = new List<IReadOnlyList<MachineInstance>>(3);
            for (int f = 0; f < 3; f++)
            {
                int fy = oy + 4 + 3 * f;
                var leftFloor = new List<MachineInstance>(5);
                for (int k = 0; k < 5; k++)
                {
                    var ml = AddMachine(post.MachineDef, post.Recipe, 43, fy + 1, 4 * k, 2);
                    if (ml is null) return null;
                    leftFloor.Add(ml);
                }
                var rightFloor = new List<MachineInstance>(5);
                var mrTail = AddMachine(post.MachineDef, post.Recipe, 53, fy, 0, 0);
                if (mrTail is null) return null;
                rightFloor.Add(mrTail);
                for (int k = 1; k < 5; k++)
                {
                    var mr = AddMachine(post.MachineDef, post.Recipe, 54, fy + 1, 4 * k, 0);
                    if (mr is null) return null;
                    rightFloor.Add(mr);
                }
                towerLeft.Add(leftFloor);
                towerRight.Add(rightFloor);
            }
            return new CentralLPostStage(postA, postNE, postNETop, towerLeft, towerRight, sellAN, sellAS,
                sellA14, sellNE, sellTW, sellTE, sellTop, post.Recipe, post.OutputItemId);
        }

        // 5. 154 extratoras puras (77 na cadeia 0 + 77 na cadeia 1).
        var ext0Rec = catalog.Recipes[ext0Info.Alloc.RecipeId];
        var ext1Rec = catalog.Recipes[ext1Info.Alloc.RecipeId];
        string raw0 = ext0Rec.Outputs.Keys.First();
        string raw1 = ext1Rec.Outputs.Keys.First();

        int ext0Count = 0, ext1Count = 0;
        var mineGroups = new Dictionary<CentralLPostMineGroup, IReadOnlyList<MachineInstance>>();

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

        bool AddDeckZBay(CentralLPostMineGroup group, int chainIdx, int bz, int y, int[] xs)
        {
            var list = new List<MachineInstance>(xs.Length * 2);
            foreach (int dx in xs)
            {
                var north = AddExt(chainIdx, dx, y, bz, 1);
                var south = AddExt(chainIdx, dx, y, bz + 7, 3);
                if (north is null || south is null) return false;
                list.Add(north);
                list.Add(south);
            }
            mineGroups[group] = list;
            return true;
        }

        bool AddTwoDeckZBay(CentralLPostMineGroup group, int chainIdx, int bz, int[] xs)
        {
            var list = new List<MachineInstance>(xs.Length * 4);
            foreach (int y in new[] { d1, d2 })
            {
                foreach (int dx in xs)
                {
                    var north = AddExt(chainIdx, dx, y, bz, 1);
                    var south = AddExt(chainIdx, dx, y, bz + 7, 3);
                    if (north is null || south is null) return false;
                    list.Add(north);
                    list.Add(south);
                }
            }
            mineGroups[group] = list;
            return true;
        }

        bool AddExplicitGroup(CentralLPostMineGroup group, int chainIdx, (int Dx, int Y, int Dz, int Rot)[] specs)
        {
            var list = new List<MachineInstance>(specs.Length);
            foreach (var (dx, y, dz, rot) in specs)
            {
                var m = AddExt(chainIdx, dx, y, dz, rot);
                if (m is null) return false;
                list.Add(m);
            }
            mineGroups[group] = list;
            return true;
        }

        if (!AddDeckZBay(CentralLPostMineGroup.C0_Z4_D1, 0, 48, d1, [0, 5, 10, 15, 20, 25]) ||
            !AddDeckZBay(CentralLPostMineGroup.C0_Z4_D2, 0, 48, d2, [0, 5, 10, 15, 20, 25]) ||
            !AddDeckZBay(CentralLPostMineGroup.C0_Z3_D1, 0, 36, d1, [0, 5, 10, 15, 20, 25]) ||
            !AddDeckZBay(CentralLPostMineGroup.C0_Z3_D2, 0, 36, d2, [0, 5, 10, 15, 20, 25]) ||
            !AddDeckZBay(CentralLPostMineGroup.C0_Z2_D1, 0, 24, d1, [0, 5, 10, 15, 20, 25]) ||
            !AddDeckZBay(CentralLPostMineGroup.C0_Z2_D2, 0, 24, d2, [0, 5, 10, 15, 20, 25]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C0_Z1, 0,
            [
                (0, d1, 12, 1), (0, d1, 19, 3), (0, d2, 12, 1), (0, d2, 19, 3), (5, d1, 19, 3)
            ]) ||
            !AddTwoDeckZBay(CentralLPostMineGroup.C1_Z0E, 1, 0, [10, 15, 20, 25]) ||
            !AddTwoDeckZBay(CentralLPostMineGroup.C1_Z0W, 1, 0, [0, 5]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_Z1X5, 1,
            [
                (5, d1, 12, 1), (5, d2, 12, 1), (5, d2, 19, 3)
            ]) ||
            !AddDeckZBay(CentralLPostMineGroup.C1_Z1_D1, 1, 12, d1, [10, 15, 20, 25]) ||
            !AddDeckZBay(CentralLPostMineGroup.C1_Z1_D2, 1, 12, d2, [10, 15, 20, 25]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_X0N, 1,
            [
                (30, d1, 0, 0), (37, d1, 0, 2), (30, d1, 5, 0), (37, d1, 5, 2),
                (30, d1, 10, 0), (37, d1, 10, 2), (30, d1, 15, 0), (37, d1, 15, 2),
                (30, d2, 0, 0), (37, d2, 0, 2), (30, d2, 5, 0), (37, d2, 5, 2),
                (30, d2, 10, 0), (37, d2, 10, 2), (30, d2, 15, 0), (37, d2, 15, 2)
            ]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_X0S, 1,
            [
                (30, d1, 20, 0), (37, d1, 20, 2), (30, d1, 25, 0), (37, d1, 25, 2),
                (30, d2, 20, 0), (37, d2, 20, 2), (30, d2, 25, 0), (37, d2, 25, 2)
            ]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_NES_E, 1,
            [
                (55, d1, 20, 2), (55, d1, 25, 2), (48, d1, 25, 0),
                (55, d2, 20, 2), (55, d2, 25, 2)
            ]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_NES_W_S, 1,
            [
                (42, d1, 25, 0), (42, d2, 25, 0), (49, d2, 25, 2)
            ]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_NES_W_N9, 1, [(42, d2, 20, 0)]) ||
            !AddExplicitGroup(CentralLPostMineGroup.C1_NES_W_N4, 1, [(42, d1, 20, 3)]))
            return null;

        if (ext0Count != 77 || ext1Count != 77) return null;

        var spec = new CentralLPostBusSpec(
            Bar: bar, Wing: wing,
            ColA: colA, ColB: colB, NERN: nern, NERS: ners, Dual29: dual29,
            Pre0: pre0, Final0: final0, Pre1: pre1, Final1: final1,
            RecA: recA, RecB: recB,
            Item0: topo.Chain0.ItemId, Item1: topo.Chain1.ItemId,
            ConsumerOutputItem: recA.Outputs.Keys.Single(),
            Raw0: raw0, Raw1: raw1,
            MineGroups: mineGroups, Transport: transport, SellTemplate: topo.SellTemplate, Post: postStage);

        var effectivePlan = RebuildEffectivePlan(catalog, plan, instancesByRecipe, topo.Consumer, recA, recB);
        var readOnlyMap = instancesByRecipe.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<MachineInstance>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        var placement = new PlacementResult(layout, readOnlyMap, [], 0, 0, 0, moduleTileCount: 1);
        return new SidePickupBusPlan(placement, effectivePlan, [], [], CentralLPostSpec: spec);
    }
}
