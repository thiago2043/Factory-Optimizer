using FactoryOptimizer.Core.Commands;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Application;

public enum MapBatchKind { Region, BlockedRegion, Anchor, Platform, Machine }

public sealed partial class FactorySession
{
    public void ReplaceCatalogBatch(ItemDef[] items) =>
        ReplaceCatalogBatch(items, Catalog.Items, item => item.Id, item => Catalog.RegisterItem(item), "item(ns)");

    public void ReplaceCatalogBatch(RecipeDef[] recipes)
    {
        var before = SelectCatalogEntries(Catalog.Recipes, recipes.Select(recipe => recipe.Id));
        var newItems = MissingRecipeItems(recipes);
        ApplyBatch((Recipes: before, Edited: false), (Recipes: recipes, Edited: true), updated =>
        {
            if (updated.Edited)
                foreach (var item in newItems)
                    if (!Catalog.Items.ContainsKey(item.Id)) Catalog.RegisterItem(item);
            foreach (var recipe in updated.Recipes) Catalog.RegisterRecipe(recipe);
            if (!updated.Edited)
                foreach (var item in newItems)
                    if (ReferenceEquals(Catalog.Items.GetValueOrDefault(item.Id), item) && !IsItemReferenced(item.Id))
                        Catalog.RemoveItem(item.Id);
        }, expected => MatchesCatalog(Catalog.Recipes, expected.Recipes, recipe => recipe.Id), $"Editar {before.Length} receita(s)");
    }

    public void ReplaceCatalogBatch(TransportPieceDef[] pieces) =>
        ReplaceCatalogBatch(pieces, Catalog.TransportPieces, piece => piece.Id, piece => Catalog.RegisterTransportPiece(piece), "transportador(es)");

    public void ReplaceCatalogBatch(MachineDef[] machines)
    {
        var before = SelectCatalogEntries(Catalog.Machines, machines.Select(machine => machine.Id));
        ApplyBatch(before, machines, definitions =>
        {
            foreach (var machine in definitions)
            {
                Catalog.RegisterMachine(machine);
                RefreshActiveLayoutMachineDef(machine, refreshEndpoints: false);
            }
            ActiveLayout?.RefreshRouteEndpoints();
        }, definitions => MatchesCatalog(Catalog.Machines, definitions, machine => machine.Id), $"Editar {before.Length} máquina(s)");
    }

    public void ReplaceRulesBatch(IReadOnlyDictionary<int, FactoryRule> replacements)
    {
        var rules = Physics.FactoryRules?.ToArray() ?? [];
        ValidateIndices(replacements.Keys.ToHashSet(), rules.Length);
        foreach (var (index, rule) in replacements) rules[index] = rule;
        ReplaceRulesBatch(rules, $"Editar {replacements.Count} regra(s)");
    }

    public void ReplaceRulesBatch(IReadOnlyList<FactoryRule> rules, string description)
    {
        ApplyBatch<IReadOnlyList<FactoryRule>?>(Physics.FactoryRules, rules, updated =>
        {
            Physics = Physics with { FactoryRules = updated };
            if (ActiveLayout is not null) ActiveLayout.Physics = Physics;
        }, saved => ReferenceEquals(Physics.FactoryRules, saved), description);
    }

    private void ReplaceCatalogBatch<T>(T[] after, IReadOnlyDictionary<string, T> catalog, Func<T, string> id,
        Action<T> replace, string kind) where T : class
    {
        var before = SelectCatalogEntries(catalog, after.Select(id));
        ApplyBatch(before, after, entries => Array.ForEach(entries, replace), expected => MatchesCatalog(catalog, expected, id),
            $"Editar {before.Length} {kind}");
    }

    public void ReplaceTerrainBatch(BuildSpace space, string description)
    {
        var rules = !Ruleset.Is3D && space.OverallBounds.MaxExclusive.Y > 1
            ? new Voxel3DRuleset("3D Voxel Customizado", space.OverallBounds.MaxExclusive.Y)
            : Ruleset is Voxel3DRuleset voxel && space.OverallBounds.MaxExclusive.Y > voxel.MaxHeightY
                ? new Voxel3DRuleset(voxel.Name, space.OverallBounds.MaxExclusive.Y, voxel.SupportsFreefall, voxel.RequireGroundOrSupport, voxel.Gravity)
                : Ruleset;
        ApplyBatch((Space: BuildSpace, Rules: Ruleset), (Space: space, Rules: rules), updated =>
        {
            BuildSpace = updated.Space;
            Ruleset = updated.Rules;
            if (ActiveLayout is null || !ReferenceEquals(ActiveLayout.Ruleset, Ruleset))
                RebuildActiveLayoutPreservingEntities();
            else ActiveLayout.UpdateSpace(BuildSpace);
            ActiveLayout?.RefreshRouteEndpoints();
            PruneMapSelection();
        }, expected => ReferenceEquals(BuildSpace, expected.Space) && ReferenceEquals(Ruleset, expected.Rules), description);
    }

    public void MoveMapInBatch(IEnumerable<(MapBatchKind Kind, int Index)> entries, GridCoord3D delta, int quarterTurns = 0)
    {
        if (delta == GridCoord3D.Zero && quarterTurns == 0) throw new ArgumentException("Informe um deslocamento para a seleção.");
        if (!Ruleset.Is3D && delta.Y != 0) throw new ArgumentException("O mapa 2D aceita deslocamentos em X e Z.");
        var layout = ActiveLayout ?? throw new InvalidOperationException("Abra um projeto para mover elementos no mapa.");
        var selected = entries.Distinct().ToLookup(entry => entry.Kind, entry => entry.Index);
        if (selected.Count == 0) throw new ArgumentException("Selecione os elementos que deseja mover.");
        var space = layout.Space;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        var regions = Move(space.AllowedRegions, MapBatchKind.Region, TranslateBox);
        var blocks = Move(space.BlockedRegions, MapBatchKind.BlockedRegion, TranslateBox);
        var anchors = Move(space.FixedAnchors, MapBatchKind.Anchor, anchor =>
        {
            var origin = Translate(anchor.Origin);
            if (origin.X < 0 || origin.Y < 0 || origin.Z < 0)
                throw new ArgumentException($"As coordenadas de '{anchor.DisplayName}' precisam ser positivas ou zero.");
            return anchor.WithPlacement(origin, newRotationQuarterTurns: anchor.RotationQuarterTurns + quarterTurns);
        });
        var platforms = Move(space.Platforms, MapBatchKind.Platform, platform => new PlatformFloor(platform.Id,
            checked(platform.FloorY + delta.Y), checked(platform.MinX + delta.X), checked(platform.MinZ + delta.Z),
            platform.SizeX, platform.SizeZ, platform.ObjectCount, platform.BuildCost));
        var movedMachines = Move(machines, MapBatchKind.Machine, machine => new MachineInstance(machine.InstanceId,
            machine.Definition, Translate(machine.Origin), machine.RotationQuarterTurns + quarterTurns, additionalRecipeIds: machine.AssignedRecipeIds));
        var updatedSpace = new BuildSpace(regions, blocks, anchors, platforms);

        // Valide os destinos simultâneos para aceitar posições liberadas por outro membro da seleção.
        if (selected.Contains(MapBatchKind.Machine))
        {
            var preview = new FactoryLayout(updatedSpace, Ruleset, Physics);
            foreach (var entity in layout.Placeables.Values.Where(entity => entity is not MachineInstance)) preview.AddPlaceable(entity);
            foreach (var machine in movedMachines) preview.AddPlaceable(machine);
            foreach (var route in layout.Routes.Values) preview.SetRoute(route);
            foreach (int index in selected[MapBatchKind.Machine])
                if (!CanTransformMachine(preview, movedMachines[index], out string? reason))
                    throw new ArgumentException($"{movedMachines[index].InstanceId}: {reason}");
        }

        var before = selected[MapBatchKind.Machine].ToDictionary(index => machines[index].InstanceId,
            index => (machines[index].Origin, machines[index].RotationQuarterTurns));
        var after = selected[MapBatchKind.Machine].ToDictionary(index => machines[index].InstanceId,
            index => (movedMachines[index].Origin, movedMachines[index].RotationQuarterTurns));
        ApplyBatch((Space: space, Positions: before), (Space: updatedSpace, Positions: after), state =>
        {
            var active = ActiveLayout!;
            active.UpdateSpace(state.Space);
            BuildSpace = state.Space;
            foreach (var (id, position) in state.Positions)
            {
                if (active.Placeables.GetValueOrDefault(id) is not MachineInstance machine) continue;
                machine.MoveTo(position.Origin);
                machine.Rotate(position.RotationQuarterTurns - machine.RotationQuarterTurns);
                active.RefreshPlaceableIndex(id);
            }
            active.RefreshRouteEndpoints();
        }, state => ReferenceEquals(ActiveLayout?.Space, state.Space) && state.Positions.All(entry =>
            ActiveLayout!.Placeables.TryGetValue(entry.Key, out var machine) && machine.Origin == entry.Value.Origin &&
            machine.RotationQuarterTurns == entry.Value.RotationQuarterTurns),
            $"{(quarterTurns == 0 ? "Mover" : "Girar")} {selected.Sum(group => group.Count())} elemento(s) do mapa");

        GridCoord3D Translate(GridCoord3D cell) => new(checked(cell.X + delta.X), checked(cell.Y + delta.Y), checked(cell.Z + delta.Z));
        BoundingBox3D TranslateBox(BoundingBox3D box)
        {
            var min = Translate(box.Min);
            var max = Translate(box.MaxExclusive);
            return new BoundingBox3D(min, max - min);
        }
        T[] Move<T>(IReadOnlyList<T> values, MapBatchKind kind, Func<T, T> transform)
        {
            var indices = selected[kind].ToHashSet();
            ValidateIndices(indices, values.Count);
            return values.Select((value, index) => indices.Contains(index) ? transform(value) : value).ToArray();
        }
    }

    private bool TransformMapSelection(GridCoord3D delta, int quarterTurns = 0)
    {
        var machines = ActiveLayout!.Placeables.Values.OfType<MachineInstance>()
            .Select((machine, index) => (machine.InstanceId, Kind: MapBatchKind.Machine, Index: index));
        var anchors = BuildSpace.FixedAnchors.Select((anchor, index) => (anchor.InstanceId, Kind: MapBatchKind.Anchor, Index: index));
        var selected = machines.Concat(anchors).Where(entry => _selectedMapEntities.Contains(entry.InstanceId))
            .Select(entry => (entry.Kind, entry.Index)).ToArray();
        if (selected.Length != _selectedMapEntities.Count) return false;
        try
        {
            MoveMapInBatch(selected, delta, quarterTurns);
            return true;
        }
        catch (ArgumentException ex) { StatusMessage?.Invoke(ex.Message); return false; }
    }

    private bool RemoveMapSelection()
    {
        var layout = ActiveLayout!;
        var entities = layout.Placeables.Values.Where(entity => _selectedMapEntities.Contains(entity.InstanceId)).ToArray();
        var remainingAnchors = BuildSpace.FixedAnchors.Where(anchor => !_selectedMapEntities.Contains(anchor.InstanceId)).ToArray();
        var before = BuildSpace;
        var after = before.WithReplacedAnchors(remainingAnchors);
        var ids = entities.Select(entity => entity.InstanceId).ToArray();
        string description = $"Remover {_selectedMapEntities.Count} peças do mapa";
        ApplyBatch((Space: before, Removed: false), (Space: after, Removed: true), state =>
        {
            if (state.Removed)
            {
                foreach (string id in ids) layout.RemovePlaceable(id);
                SelectedEntityId = null;
            }
            else foreach (var entity in entities) layout.AddPlaceable(entity);
            layout.UpdateSpace(state.Space);
            BuildSpace = state.Space;
        }, expected => ReferenceEquals(ActiveLayout, layout) && ReferenceEquals(layout.Space, expected.Space) &&
            entities.All(entity => ReferenceEquals(layout.Placeables.GetValueOrDefault(entity.InstanceId), expected.Removed ? null : entity)),
            description);
        return true;
    }

    private static T[] SelectCatalogEntries<T>(IReadOnlyDictionary<string, T> entries, IEnumerable<string> ids)
    {
        var selected = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new ArgumentException("Selecione os cadastros que deseja editar.");
        return selected.Select(id => entries.TryGetValue(id, out var entry) ? entry :
            throw new ArgumentException($"O cadastro '{id}' não está no projeto aberto. Atualize a seleção.")).ToArray();
    }

    private static bool MatchesCatalog<T>(IReadOnlyDictionary<string, T> catalog, T[] expected, Func<T, string> id)
        where T : class => expected.All(entry => ReferenceEquals(catalog.GetValueOrDefault(id(entry)), entry));

    private static void ValidateIndices(HashSet<int> indices, int count)
    {
        if (indices.Any(index => index < 0 || index >= count))
            throw new ArgumentException("A seleção mudou. Selecione os elementos novamente.");
    }

    private void ApplyBatch<T>(T before, T after, Action<T> replace, Func<T, bool> isCurrent, string description)
    {
        History.Execute(new BatchChange<T>(before, after, replace, isCurrent, description));
        if (ActiveLayout is not null) LatestValidation = _validator.Validate(ActiveLayout, Catalog.TransportPieces.Values, Catalog);
        HasUnsavedChanges = true;
        Notify($"{description}. Use Ctrl+Z para desfazer.");
    }

    private sealed class BatchChange<T>(T before, T after, Action<T> replace, Func<T, bool> isCurrent, string description) : ICommand
    {
        public string Description => description;
        public void Execute() => Replace(before, after);
        public void Undo() => Replace(after, before);

        private void Replace(T expected, T next)
        {
            if (!isCurrent(expected))
                throw new InvalidOperationException("O projeto recebeu uma edição posterior nesses registros. O histórico preservou essa edição.");
            replace(next);
        }
    }
}
