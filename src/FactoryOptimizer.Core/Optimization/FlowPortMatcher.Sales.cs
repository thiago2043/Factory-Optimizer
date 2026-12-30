using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Optimization;

public static partial class FlowPortMatcher
{
    private static bool RouteConsumerSales(FactoryLayout layout, FactoryCatalog catalog,
        IReadOnlyList<MachineInstance> consumers, string itemId, FixedAnchor sellTemplate,
        RoutingOptions options, IRoutingSolver router)
    {
        if (!catalog.Items.TryGetValue(itemId, out var item)) return false;

        var space = layout.Space;
        var anchors = space.FixedAnchors.ToList();
        var sellSize = sellTemplate.Bounds.Size;
        var inputs = sellTemplate.WithPlacement(GridCoord3D.Zero).GetExternalPorts()
            .Where(port => port.Definition.AllowsItem(PortDirection.Input, item.ChannelId, item.Id, item.Tags)).ToArray();
        if (inputs.Length == 0) return false;

        var sales = consumers.Select(machine =>
        {
            var recipe = catalog.Recipes[machine.AssignedRecipeIds[0]];
            string? requiredPort = recipe.GetOutputPort(item.Id, item.Tags);
            var ports = machine.GetExternalPorts().Where(port =>
                (requiredPort is null || port.Definition.Id == requiredPort) &&
                port.Definition.AllowsItem(PortDirection.Output, item.ChannelId, item.Id, item.Tags)).ToArray();
            return (Machine: machine, Ports: ports, Rate: recipe.CyclesPerSecond(machine.Definition, 1) * recipe.Outputs[item.Id]);
        }).ToArray();
        if (sales.Any(sale => sale.Ports.Length == 0)) return false;

        var pending = Enumerable.Range(0, sales.Length).ToHashSet();
        var direct = new Dictionary<GridCoord3D, List<(int Index, WorldPort Source, WorldPort Target)>>();
        if (options.AllowDirectCoupling)
        {
            foreach (int i in pending)
            foreach (var source in sales[i].Ports)
            {
                if (FactoryRuleEvaluator.SourceRequiresBeltInput(layout, source)) continue;
                foreach (var input in inputs)
                {
                    if (input.WorldFace != source.WorldFace.Opposite() || input.Definition.MaxRatePerSecond < sales[i].Rate)
                        continue;

                    var origin = source.ExternalNeighborCell - input.WorldCell;
                    if (!CanPlaceSale(origin)) continue;
                    if (!direct.TryGetValue(origin, out var matches)) direct.Add(origin, matches = []);
                    if (matches.All(match => match.Index != i))
                        matches.Add((i, source, input with { WorldCell = source.ExternalNeighborCell }));
                }
            }
        }

        // Conecte primeiro os produtores que podem compartilhar uma zona sem ocupar a faixa de transporte.
        while (pending.Count > 0)
        {
            var best = direct.Where(entry => CanPlaceSale(entry.Key))
                .Select(entry => (Origin: entry.Key, Matches: entry.Value.Where(match => pending.Contains(match.Index)).ToArray()))
                .OrderByDescending(entry => entry.Matches.Length).FirstOrDefault();
            if (best.Matches is not { Length: > 0 }) break;

            AddSale(best.Origin);
            foreach (var match in best.Matches)
            {
                var sale = sales[match.Index];
                layout.SetRoute(new TransportRoute($"sell-{sale.Machine.InstanceId}", item.Id, item.Channel, sale.Rate,
                    match.Source, match.Target, [], 0, isDirectCoupling: true, customChannelId: item.CustomChannelId));
                pending.Remove(match.Index);
            }
        }
        if (pending.Count == 0) return true;

        // Reutilize as faixas livres para as demais saídas e mantenha os ramais de insumos já instalados.
        var occupied = layout.EnumerateRouteOccupancy().Select(entry => new BoundingBox3D(entry.Key, GridCoord3D.One)).ToArray();
        var producers = pending.Select(i => sales[i]).ToArray();
        var positions = new HashSet<GridCoord3D>();
        foreach (var region in space.AllowedRegions)
        for (int z = region.Min.Z; z + sellSize.Z <= region.MaxExclusive.Z; z++)
        for (int x = region.Min.X; x + sellSize.X <= region.MaxExclusive.X; x++)
        {
            var origin = new GridCoord3D(x, region.Min.Y, z);
            if (CanPlaceSale(origin)) positions.Add(origin);
        }

        var validator = LayoutValidationPipeline.CreateDefault();
        var searchOptions = options with
        {
            MaxNodeExpansionsPerNet = System.Math.Min(options.MaxNodeExpansionsPerNet, 9_000),
            MaxNegotiationIterations = System.Math.Min(options.MaxNegotiationIterations, 1),
            ForbiddenBypassMachineIds = layout.Placeables.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
        foreach (var origin in positions.OrderBy(origin =>
                     producers.Sum(producer => producer.Ports.Min(port => port.ExternalNeighborCell.ManhattanDistanceTo(origin)))).Take(16))
        {
            OptimizationRunContext.ThrowIfCancellationRequested();
            var anchor = AddSale(origin);
            var working = new FactoryLayout(new BuildSpace(space.AllowedRegions,
                space.BlockedRegions.Concat(occupied), anchors, space.Platforms), layout.Ruleset, layout.Physics);
            foreach (var entity in layout.Placeables.Values) working.AddPlaceable(entity);

            var targets = inputs.Select(port => port with { WorldCell = port.WorldCell + origin }).ToArray();
            var nets = producers.Select(sale => new RouteNetRequest($"sell-{sale.Machine.InstanceId}", item.Id, item.Channel,
                sale.Rate, sale.Ports[0], targets[0], CustomChannelId: item.CustomChannelId, ItemTags: item.Tags,
                SourcePortOptions: sale.Ports, TargetPortOptions: targets)).ToArray();
            var routing = router.RouteAll(working, nets, searchOptions);
            if (routing.CongestionResolved)
            {
                foreach (var route in routing.Routes) layout.SetRoute(route);
                if (validator.Validate(layout, options.TransportPieces, catalog).IsValid) return true;
                foreach (var route in routing.Routes) layout.RemoveRoute(route.NetId);
            }
            anchors.Remove(anchor);
            layout.UpdateSpace(space.WithReplacedAnchors(anchors));
        }
        return false;

        bool CanPlaceSale(GridCoord3D origin)
        {
            var box = new BoundingBox3D(origin, sellSize);
            if (!space.Contains(box)) return false;
            for (int y = origin.Y; y < box.MaxExclusive.Y; y++)
            for (int z = origin.Z; z < box.MaxExclusive.Z; z++)
            for (int x = origin.X; x < box.MaxExclusive.X; x++)
                if (layout.IsCellOccupied(new GridCoord3D(x, y, z))) return false;
            return true;
        }

        FixedAnchor AddSale(GridCoord3D origin)
        {
            int number = anchors.Count + 1;
            var anchor = sellTemplate.WithIdentityAndPlacement($"{sellTemplate.InstanceId}#auto{number}",
                $"{sellTemplate.DisplayName} {number}", origin);
            anchors.Add(anchor);
            layout.UpdateSpace(space.WithReplacedAnchors(anchors));
            return anchor;
        }
    }
}
