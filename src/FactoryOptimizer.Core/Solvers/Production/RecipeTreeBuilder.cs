using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Solvers.Production;

public sealed record RecipeTreeNode(
    string Text, string? Detail = null, IReadOnlyList<RecipeTreeNode>? Children = null, bool IsWarning = false);

internal sealed class RecipeTreeBuilder(FactoryCatalog catalog, TagFilter recipeFilter)
{
    private const double FlowTolerance = 1e-7;
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _path = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Item, double Rate)> _catalogBranches = [];
    private readonly HashSet<string> _catalogPath = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<RecipeTreeNode> Build(ProductionPlan plan, IReadOnlyDictionary<string, double>? attemptedTargets = null)
    {
        var nodes = new List<RecipeTreeNode>();
        if (!plan.IsMathematicallyOptimal)
        {
            nodes.Add(new("Plano de produção indisponível", plan.Message, IsWarning: true));
            if (attemptedTargets is not null)
                nodes.AddRange(attemptedTargets.Select(target => CatalogBranch(target.Key, target.Value)));
            return nodes;
        }

        var incoming = plan.DependencyFlows.ToLookup(flow => flow.TargetId, StringComparer.OrdinalIgnoreCase);
        var allocations = plan.Allocations.ToLookup(allocation => allocation.RecipeId, StringComparer.OrdinalIgnoreCase);
        foreach (var (item, rate) in plan.TargetRates.Where(target => target.Value > 0))
            nodes.Add(new($"{ItemName(item)} · {Rate(rate)}", "Taxa de saída planejada.",
                Dependencies($"TARGET:{item}", item, rate)));
        foreach (var (item, rate) in plan.SurplusRates)
            nodes.Add(new($"Excedente · {ItemName(item)} · {Rate(rate)}", "Produção acima do consumo e das metas.",
                Dependencies($"SURPLUS:{item}", item, rate)));

        // Etapas auxiliares também podem estar ativas sem alimentar diretamente uma meta.
        foreach (var group in allocations)
            if (!_expanded.Contains(group.Key)) nodes.Add(ExpandSource(group.Key, RecipeName(group.Key)));
        return nodes;

        RecipeTreeNode[] Dependencies(string targetId, string item, double needed)
        {
            var flows = incoming[targetId].ToArray();
            var children = flows.Select(FlowBranch).ToList();
            double missing = needed - flows.Sum(flow => flow.RatePerSecond);
            if (missing > FlowTolerance)
                children.Add(new($"Fluxo sem origem · {ItemName(item)} · {Rate(missing)}", IsWarning: true));
            return children.ToArray();
        }

        RecipeTreeNode FlowBranch(ItemFlowRequirement flow)
        {
            string transfer = $"{ItemName(flow.ItemId)} · {Rate(flow.RatePerSecond)}";
            if (flow.SourceId.StartsWith("RAW:", StringComparison.OrdinalIgnoreCase))
                return new($"{transfer} · fornecimento externo",
                    "Vazão que deve entrar na fábrica.",
                    catalog.Items.GetValueOrDefault(flow.ItemId)?.IsRawResource == true
                        ? null : [CatalogBranch(flow.ItemId, flow.RatePerSecond)]);
            bool bridge = IsTagBridge(flow.SourceId);
            return ExpandSource(flow.SourceId, bridge ? transfer : $"{transfer} ← {RecipeName(flow.SourceId)}");
        }

        RecipeTreeNode ExpandSource(string source, string title)
        {
            if (_path.Contains(source)) return new(title, "Recirculação para uma etapa acima.");
            if (!_expanded.Add(source))
                return new(title, "Etapa compartilhada. A primeira ocorrência mostra as máquinas e os fluxos totais da etapa.");

            _path.Add(source);
            var children = new List<RecipeTreeNode>();
            if (IsTagBridge(source))
            {
                children.AddRange(incoming[source].Select(FlowBranch));
            }
            else
            {
                foreach (var allocation in allocations[source])
                    children.Add(new($"{allocation.RoundedMachines} × {MachineName(allocation.MachineId)}",
                        $"{Format(allocation.CyclesPerSecond)} ciclos/s. " +
                        $"Carga equivalente a {Format(allocation.ExactMachines)} máquinas em plena velocidade."));
                var inputs = incoming[source].ToLookup(flow => flow.ItemId, StringComparer.OrdinalIgnoreCase);
                foreach (var flow in incoming[source])
                    children.Add(FlowBranch(flow));
                foreach (var ingredient in allocations[source].SelectMany(allocation => allocation.InputRates).GroupBy(entry => entry.Key))
                {
                    double missing = ingredient.Sum(entry => entry.Value) - inputs[ingredient.Key].Sum(flow => flow.RatePerSecond);
                    if (missing > FlowTolerance)
                        children.Add(new($"Entrada sem origem · {ItemName(ingredient.Key)} · {Rate(missing)}", IsWarning: true));
                }
            }
            _path.Remove(source);
            return new(title, Children: children);
        }
    }

    private RecipeTreeNode CatalogBranch(string item, double rate)
    {
        string title = $"{ItemName(item)} · {Rate(rate)}";
        if (_catalogPath.Contains(item))
            return new($"{title} · dependência circular",
                "A cadeia volta a exigir o mesmo item. Confira se existe uma fonte inicial.");
        if (catalog.Items.GetValueOrDefault(item) is { IsRawResource: true })
            return new($"{title} · matéria-prima", "Pode ser fornecida de fora da fábrica.");
        if (!_catalogBranches.Add((item, rate)))
            return new(title, "A mesma necessidade já aparece em outro ramo.");

        _catalogPath.Add(item);
        RecipeTreeNode branch;
        if (TagSet.IsReferenceSelector(item))
        {
            var matches = catalog.FindItemsMatchingReference(item);
            branch = matches.Count == 0
                ? new($"{title} · marcador sem itens", IsWarning: true)
                : new(title, "Qualquer um dos itens abaixo pode preencher esta entrada.",
                    matches.Select(match => CatalogBranch(match.Id, rate)).ToArray());
        }
        else if (!catalog.Items.TryGetValue(item, out var definition))
        {
            branch = new($"{title} · item não cadastrado", IsWarning: true);
        }
        else
        {
            var recipes = catalog.FindRecipesProducing(item);
            branch = recipes.Count == 0
                ? new($"{title} · falta receita",
                    "Cadastre uma receita que produza este item ou marque-o como matéria-prima se ele chega de fora.",
                    IsWarning: true)
                : new(title, recipes.Count > 1 ? "As receitas abaixo são alternativas para esta taxa." : null,
                    recipes.Select(recipe => DiagnoseRecipe(recipe, definition, rate)).ToArray());
        }
        _catalogPath.Remove(item);
        return branch;
    }

    private RecipeTreeNode DiagnoseRecipe(RecipeDef recipe, ItemDef item, double rate)
    {
        double output = recipe.Outputs.Where(entry => TagSet.MatchesReference(item.Id, item.Tags, entry.Key)).Sum(entry => entry.Value);
        double cycles = rate / output;
        var children = new List<RecipeTreeNode>();
        bool disabled = !recipeFilter.Allows(recipe.Id, recipe.Tags);
        if (disabled) children.Add(new("Receita bloqueada por regra", IsWarning: true));
        var machines = catalog.FindCompatibleMachines(recipe);
        if (machines.Count == 0)
            children.Add(new($"Falta máquina compatível · {MachineName(recipe.MachineReference)}",
                "Confira a máquina indicada na receita, as receitas permitidas, as posições internas e as portas exigidas.",
                IsWarning: true));
        else if (!disabled)
            foreach (var machine in machines.OrderBy(machine => machine.DisplayName))
            {
                double count = System.Math.Ceiling(cycles / recipe.CyclesPerSecond(machine));
                children.Add(new($"{Format(count)} × {machine.DisplayName}", "Estimativa para este ramo isolado."));
            }
        foreach (var (ingredient, quantity) in recipe.Inputs)
            children.Add(CatalogBranch(ingredient, quantity * cycles));
        return new(recipe.DisplayName, $"{Format(cycles)} ciclos/s para este ramo.", children);
    }

    public RecipeTreeNode DescribeLayout(FactoryLayout layout)
    {
        var machines = layout.Placeables.Values.OfType<MachineInstance>().GroupBy(machine => machine.Definition.Id)
            .Select(group => new RecipeTreeNode($"{group.Count()} × {group.First().Definition.DisplayName}",
                Children: group.GroupBy(machine => string.Join(" + ", machine.AssignedRecipeIds.Select(RecipeName)))
                    .Select(assigned => new RecipeTreeNode($"{assigned.Count()} × " +
                        (assigned.Key.Length == 0 ? "Sem receita atribuída" : assigned.Key))).ToArray()))
            .ToArray();
        var routes = layout.Routes.Values.GroupBy(route => EndpointName(route.TargetPort, layout))
            .Select(destination => new RecipeTreeNode(destination.Key, Children: destination.Select(route =>
                new RecipeTreeNode($"{ItemName(route.Package?.ItemId ?? route.ItemId)} · {Rate(route.UnitsPerSecond)}",
                    $"De {EndpointName(route.SourcePort, layout)} para {destination.Key}. " +
                    (route.IsDirectCoupling ? "Conexão direta." : $"{route.PlacedObjectCount} peças no caminho.") +
                    (route.Package is null ? "" : $" {Format(route.RequiredRatePerSecond)} → {Format(route.ArrivalVolumeRate)} volumes/s.")))
                .ToArray())).ToArray();
        return new("Fábrica no mapa", "Máquinas posicionadas e vazões registradas nas rotas do layout atual.",
            [new("Máquinas colocadas", Children: machines), new("Ligações por destino", Children: routes)]);
    }

    private static string EndpointName(WorldPort port, FactoryLayout layout)
    {
        string? name = layout.Space.FindAnchorAt(port.WorldCell)?.DisplayName
            ?? layout.GetPlaceableIdsAt(port.WorldCell)
                .Select(id => layout.Placeables[id]).OfType<MachineInstance>().FirstOrDefault()?.Definition.DisplayName;
        return name is null ? port.WorldCell.ToString() : $"{name} · {port.WorldCell}";
    }

    private string ItemName(string id) => catalog.Items.GetValueOrDefault(id)?.DisplayName ?? id;
    private string RecipeName(string id) => catalog.Recipes.GetValueOrDefault(id)?.DisplayName ?? id;
    private string MachineName(string id) => catalog.Machines.GetValueOrDefault(id)?.DisplayName ?? id;
    private static string Format(double number) => number.ToString("G6");
    private static string Rate(double number) => $"{Format(number)} un./s";
    private static bool IsTagBridge(string source) => source.StartsWith(ProductionFlows.TagInputPrefix, StringComparison.Ordinal)
        || source.StartsWith(ProductionFlows.TagOutputPrefix, StringComparison.Ordinal);
}
