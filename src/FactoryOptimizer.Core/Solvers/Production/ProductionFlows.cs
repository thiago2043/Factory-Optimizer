using FactoryOptimizer.Core.Domain;

namespace FactoryOptimizer.Core.Solvers.Production;

internal sealed record ResolvedTagTransfer(string ItemId, string Tag, bool IntoTag, double Rate);

internal static class ProductionFlows
{
    public const string TagInputPrefix = "TAG-IN:";
    public const string TagOutputPrefix = "TAG-OUT:";

    public static IReadOnlyList<ItemFlowRequirement> Build(
        IReadOnlyList<RecipeAllocation> allocations,
        IReadOnlyDictionary<string, double> rawRates,
        IReadOnlyDictionary<string, double> targetRates,
        IReadOnlyDictionary<string, double> surplusRates,
        double epsilon,
        IReadOnlyList<ResolvedTagTransfer>? tagTransfers = null,
        FactoryCatalog? physicalCatalog = null)
    {
        var supplies = new Dictionary<string, Queue<(string Id, double Rate)>>(StringComparer.OrdinalIgnoreCase);
        var demands = new Dictionary<string, Queue<(string Id, double Rate)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (item, rate) in rawRates) Add(supplies, item, $"RAW:{item}", rate);
        foreach (var allocation in allocations)
        {
            foreach (var (item, rate) in allocation.OutputRates) Add(supplies, item, allocation.RecipeId, rate);
            foreach (var (item, rate) in allocation.InputRates) Add(demands, item, allocation.RecipeId, rate);
        }
        foreach (var (item, rate) in targetRates) Add(demands, item, $"TARGET:{item}", rate);
        foreach (var (item, rate) in surplusRates) Add(demands, item, $"SURPLUS:{item}", rate);

        if (physicalCatalog is not null)
        {
            foreach (var transfer in tagTransfers ?? [])
            {
                var index = transfer.IntoTag ? demands : supplies;
                if (!index.TryGetValue(transfer.Tag, out var pending)) continue;
                double remaining = transfer.Rate;
                while (remaining > epsilon && pending.TryDequeue(out var entry))
                {
                    double moved = System.Math.Min(remaining, entry.Rate);
                    Add(index, transfer.ItemId, entry.Id, moved);
                    remaining -= moved;
                    if (entry.Rate - moved > epsilon) pending.Enqueue((entry.Id, entry.Rate - moved));
                }
            }
        }
        else if (tagTransfers is not null)
        {
            foreach (var transfer in tagTransfers)
            {
                string bridge = (transfer.IntoTag ? TagInputPrefix : TagOutputPrefix) + transfer.Tag;
                Add(demands, transfer.IntoTag ? transfer.ItemId : transfer.Tag, bridge, transfer.Rate);
                Add(supplies, transfer.IntoTag ? transfer.Tag : transfer.ItemId, bridge, transfer.Rate);
            }
        }

        var flows = new List<ItemFlowRequirement>();
        foreach (string item in supplies.Keys.OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
        {
            if (!demands.TryGetValue(item, out var consumers)) continue;
            var producers = supplies[item];
            // Dois participantes podem usar o mesmo seletor sem gerar ponte no LP.
            var flowItem = physicalCatalog is not null && TagSet.IsReferenceSelector(item)
                ? physicalCatalog.FindItemsMatchingReference(item).OrderBy(match => match.Id, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault()?.Id ?? item
                : item;
            while (producers.Count > 0 && consumers.Count > 0)
            {
                var (source, available) = producers.Dequeue();
                var (target, needed) = consumers.Dequeue();
                double transfer = System.Math.Min(available, needed);
                flows.Add(new ItemFlowRequirement(flowItem, source, target, transfer));
                if (available - transfer > epsilon) producers.Enqueue((source, available - transfer));
                if (needed - transfer > epsilon) consumers.Enqueue((target, needed - transfer));
            }
        }
        return flows;

        void Add(Dictionary<string, Queue<(string Id, double Rate)>> index, string item, string id, double rate)
        {
            if (rate <= epsilon || (tagTransfers is null && physicalCatalog is null && TagSet.IsReferenceSelector(item))) return;
            if (!index.TryGetValue(item, out var queue))
                index[item] = queue = new();
            queue.Enqueue((id, rate));
        }
    }
}
