using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Validation;

public enum ValidationSeverity { Info = 0, Warning = 1, Error = 2 }

public sealed record ValidationIssue(
    string Code,
    ValidationSeverity Severity,
    string Message,
    GridCoord3D? Location = null,
    string? EntityId = null);

public sealed class LayoutValidationReport
{
    public IReadOnlyList<ValidationIssue> Issues { get; }
    public IReadOnlyList<ValidationIssue> Errors { get; }
    public IReadOnlyList<ValidationIssue> Warnings { get; }
    public bool IsValid => Errors.Count == 0;
    internal IReadOnlyDictionary<(string NetId, string PieceId, GridCoord3D Origin, Direction3D Heading), int>? ChangedExits { get; init; }

    // O desenho e a inspeção mostram a saída atual sem reescrever a rota salva.
    public TransportCell ResolveExit(string netId, TransportCell segment) =>
        segment is { PieceId: { } id, PieceOrigin: { } origin, PieceHeading: { } heading } &&
        ChangedExits is not null && ChangedExits.TryGetValue((netId, id, origin, heading), out int output)
            ? segment with { OutputIndex = output } : segment;

    public LayoutValidationReport(IReadOnlyList<ValidationIssue> issues)
    {
        Issues = issues;
        Errors = issues.Where(i => i.Severity == ValidationSeverity.Error).ToList();
        Warnings = issues.Where(i => i.Severity == ValidationSeverity.Warning).ToList();
    }
}

public interface ILayoutValidator
{
    string Name { get; }
    IEnumerable<ValidationIssue> Validate(FactoryLayout layout);
}

public sealed class BoundsAndRulesValidator : ILayoutValidator
{
    public string Name => "Limites, Plot Composta e Regras do Jogo";

    public IEnumerable<ValidationIssue> Validate(FactoryLayout layout)
    {
        foreach (var placeable in layout.Placeables.Values)
        {
            var check = layout.Ruleset.ValidatePlacement(placeable, layout.Space);
            if (!check.IsValid)
            {
                yield return new ValidationIssue(
                    "RULESET_VIOLATION",
                    ValidationSeverity.Error,
                    check.Reason ?? $"Entidade '{placeable.InstanceId}' viola o ruleset '{layout.Ruleset.Name}'.",
                    placeable.Origin,
                    placeable.InstanceId);
            }
        }

        foreach (var route in layout.Routes.Values)
        {
            foreach (var seg in route.Cells)
            {
                if (!layout.Space.Contains(seg.Cell))
                {
                    yield return new ValidationIssue(
                        "ROUTE_OUT_OF_BOUNDS",
                        ValidationSeverity.Error,
                        $"Rota '{route.NetId}' sai da área construível em {seg.Cell}.",
                        seg.Cell,
                        route.NetId);
                }
                else if (layout.Space.IsCellOccupiedByAnchor(seg.Cell))
                {
                    yield return new ValidationIssue(
                        "ROUTE_ANCHOR_COLLISION",
                        ValidationSeverity.Error,
                        $"Rota '{route.NetId}' atravessa estrutura fixa em {seg.Cell}.",
                        seg.Cell,
                        route.NetId);
                }
                else if (!layout.Ruleset.Is3D && seg.Cell.Y != 0)
                {
                    yield return new ValidationIssue(
                        "ROUTE_INVALID_ELEVATION_2D",
                        ValidationSeverity.Error,
                        $"Rota '{route.NetId}' usa elevação Y={seg.Cell.Y} em um jogo estritamente 2D.",
                        seg.Cell,
                        route.NetId);
                }
            }
        }
    }
}

public sealed class CollisionValidator : ILayoutValidator
{
    public string Name => "Colisões Volumétricas 2D/3D";

    public IEnumerable<ValidationIssue> Validate(FactoryLayout layout)
    {
        var reportedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (cell, placeableIds) in layout.EnumeratePlaceableOccupancy())
        {
            if (placeableIds.Count > 1)
            {
                for (int i = 0; i < placeableIds.Count; i++)
                {
                    for (int j = i + 1; j < placeableIds.Count; j++)
                    {
                        var pairKey = MakePairKey("P", placeableIds[i], placeableIds[j]);
                        if (reportedPairs.Add(pairKey))
                        {
                            yield return new ValidationIssue(
                                "PLACEABLE_COLLISION",
                                ValidationSeverity.Error,
                                $"Colisão física entre '{placeableIds[i]}' e '{placeableIds[j]}' em {cell}.",
                                cell,
                                placeableIds[i]);
                        }
                    }
                }
            }

            var routeIds = layout.GetRouteIdsAt(cell);
            if (routeIds.Count > 0)
            {
                foreach (var routeId in routeIds)
                {
                    yield return new ValidationIssue(
                        "ROUTE_PLACEABLE_COLLISION",
                        ValidationSeverity.Error,
                        $"Rota '{routeId}' colide com a entidade '{placeableIds[0]}' em {cell}.",
                        cell,
                        routeId);
                }
            }
        }

        bool allowMixed = layout.Physics.AllowMixedItemsOnLine;
        double beltCap = layout.Physics.MaxBeltRatePerSecond;

        foreach (var (cell, routeIds) in layout.EnumerateRouteOccupancy())
        {
            if (routeIds.Count <= 1) continue;

            string? firstItem = null;
            string? firstChannelId = null;
            bool incompatible = false;
            double totalRate = 0.0;

            foreach (var rId in routeIds)
            {
                if (!layout.Routes.TryGetValue(rId, out var route)) { incompatible = true; break; }
                totalRate += route.VolumeRate(route.Cells.First(segment => segment.Cell == cell && segment.Kind != TransportSegmentKind.MachineBypass));

                if (firstChannelId is null)
                {
                    firstItem = route.ItemId;
                    firstChannelId = route.ChannelId;
                }
                else
                {
                    if (!string.Equals(firstChannelId, route.ChannelId, StringComparison.OrdinalIgnoreCase))
                    {
                        incompatible = true;
                        break;
                    }
                    if (!allowMixed && !string.Equals(firstItem, route.ItemId, StringComparison.OrdinalIgnoreCase))
                    {
                        incompatible = true;
                        break;
                    }
                }
            }

            if (incompatible)
            {
                yield return new ValidationIssue(
                    "ROUTE_COLLISION",
                    ValidationSeverity.Error,
                    $"Conflito de espaço em {cell} entre rotas incompatíveis: {string.Join(", ", routeIds)}.",
                    cell,
                    routeIds[0]);
            }
            else if (firstChannelId == "solid" && double.IsFinite(beltCap) && totalRate > beltCap + 1e-6)
            {
                // Verifica se todas compartilham a mesma porta de entrada/saída obrigatória
                var routes = routeIds.Where(layout.Routes.ContainsKey).Select(id => layout.Routes[id]).ToList();
                bool sharedSrc = routes.All(r => r.SourcePort == routes[0].SourcePort && cell == r.SourcePort.ExternalNeighborCell);
                bool sharedDst = routes.All(r => r.TargetPort == routes[0].TargetPort && cell == r.TargetPort.ExternalNeighborCell);

                if (!sharedSrc && !sharedDst)
                {
                    yield return new ValidationIssue(
                        "BELT_RATE_CAP_EXCEEDED",
                        ValidationSeverity.Error,
                        $"Vazão em {cell} ({totalRate:0.##}/s) excede o limite da esteira ({beltCap:0.##}/s).",
                        cell,
                        routeIds[0]);
                }
            }
        }
    }

    private static string MakePairKey(string prefix, string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? $"{prefix}:{a}|{b}" : $"{prefix}:{b}|{a}";
}

public sealed class SupportAndGravityValidator : ILayoutValidator
{
    public string Name => "Suporte Estrutural e Gravidade";

    public IEnumerable<ValidationIssue> Validate(FactoryLayout layout)
    {
        if (layout.Ruleset is not Voxel3DRuleset { RequireGroundOrSupport: true })
            yield break;

        foreach (var placeable in layout.Placeables.Values)
        {
            if (placeable is MachineInstance machine && !machine.Definition.RequiresFloorSupport)
                continue;

            var bounds = placeable.Bounds;
            if (bounds.Min.Y <= 0) continue;

            int supportY = bounds.Min.Y - 1;
            bool hasSupport = false;
            var max = bounds.MaxExclusive;

            for (int z = bounds.Min.Z; z < max.Z && !hasSupport; z++)
                for (int x = bounds.Min.X; x < max.X && !hasSupport; x++)
                    if (layout.Space.HasPlatformSupportAt(new GridCoord3D(x, bounds.Min.Y, z)) || layout.IsCellOccupiedByPlaceable(new GridCoord3D(x, supportY, z)))
                        hasSupport = true;

            if (!hasSupport)
            {
                yield return new ValidationIssue(
                    "MISSING_SUPPORT",
                    ValidationSeverity.Error,
                    $"Entidade '{placeable.InstanceId}' em Y={bounds.Min.Y} está flutuando sem suporte estrutural abaixo.",
                    placeable.Origin,
                    placeable.InstanceId);
            }
        }
    }
}

public sealed class PortAndChannelValidator : ILayoutValidator
{
    public string Name => "Portas e Canais de Fluxo";

    public IEnumerable<ValidationIssue> Validate(FactoryLayout layout)
    {
        var portLookup = new Dictionary<(GridCoord3D Cell, Direction3D Face), List<(string OwnerId, WorldPort Port)>>();
        var allPorts = new List<(string OwnerId, WorldPort Port, bool IsAnchor)>();

        void IndexPort(string ownerId, WorldPort port, bool isAnchor)
        {
            allPorts.Add((ownerId, port, isAnchor));
            var key = (port.WorldCell, port.WorldFace);
            if (!portLookup.TryGetValue(key, out var list))
            {
                list = new List<(string, WorldPort)>(1);
                portLookup[key] = list;
            }
            list.Add((ownerId, port));
        }

        foreach (var placeable in layout.Placeables.Values)
            foreach (var port in placeable.GetExternalPorts())
                IndexPort(placeable.InstanceId, port, false);

        foreach (var anchor in layout.Space.FixedAnchors)
            foreach (var port in anchor.GetExternalPorts())
                IndexPort(anchor.InstanceId, port, true);

        var connectedPortKeys = new HashSet<(GridCoord3D Cell, Direction3D Face, string PortId)>();
        var checkedDirectPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var passages = TransportTopology.MachinePassages(layout).ToLookup(passage => passage.MachineId);

        foreach (var (ownerA, portA, _) in allPorts)
        {
            var neighborKey = (portA.ExternalNeighborCell, portA.WorldFace.Opposite());
            if (!portLookup.TryGetValue(neighborKey, out var neighbors)) continue;

            var externalNeighbors = neighbors
                .Where(n => !string.Equals(n.OwnerId, ownerA, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (externalNeighbors.Count == 0) continue;

            bool matchedAny = false;
            foreach (var (ownerB, portB) in externalNeighbors)
            {
                if (portA.Definition.CanConnectTo(portB.Definition))
                {
                    matchedAny = true;
                    connectedPortKeys.Add((portA.WorldCell, portA.WorldFace, portA.Definition.Id));
                    connectedPortKeys.Add((portB.WorldCell, portB.WorldFace, portB.Definition.Id));
                }
            }

            if (!matchedAny)
            {
                var (ownerB, portB) = externalNeighbors[0];
                var pairId = string.CompareOrdinal(ownerA, ownerB) <= 0
                    ? $"{ownerA}:{portA.Definition.Id}|{ownerB}:{portB.Definition.Id}"
                    : $"{ownerB}:{portB.Definition.Id}|{ownerA}:{portA.Definition.Id}";
                if (!checkedDirectPairs.Add(pairId)) continue;

                if (!string.Equals(portA.Definition.ChannelId, portB.Definition.ChannelId, StringComparison.OrdinalIgnoreCase))
                {
                    yield return new ValidationIssue(
                        "DIRECT_CHANNEL_MISMATCH",
                        ValidationSeverity.Error,
                        $"Canal incompatível entre '{ownerA}.{portA.Definition.Id}' ({portA.Definition.ChannelId}) e '{ownerB}.{portB.Definition.Id}' ({portB.Definition.ChannelId}).",
                        portA.WorldCell, ownerA);
                }
                else
                {
                    yield return new ValidationIssue(
                        "DIRECT_PORT_DIRECTION_CONFLICT",
                        ValidationSeverity.Warning,
                        $"Sentido incompatível entre '{ownerA}.{portA.Definition.Id}' ({portA.Definition.Direction}) e '{ownerB}.{portB.Definition.Id}' ({portB.Definition.Direction}).",
                        portA.WorldCell, ownerA);
                }
            }
        }

        foreach (var route in layout.Routes.Values)
        {
            if (!string.Equals(route.SourcePort.Definition.ChannelId, route.ChannelId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(route.TargetPort.Definition.ChannelId, route.ChannelId, StringComparison.OrdinalIgnoreCase))
            {
                yield return new ValidationIssue(
                    "ROUTE_CHANNEL_MISMATCH",
                    ValidationSeverity.Error,
                    $"Rota '{route.NetId}' ({route.ChannelId}) não bate com os canais das portas.",
                    route.SourcePort.WorldCell, route.NetId);
            }
            else if (!route.SourcePort.Definition.CanConnectTo(route.TargetPort.Definition))
            {
                yield return new ValidationIssue(
                    "ROUTE_PORT_INCOMPATIBLE",
                    ValidationSeverity.Error,
                    $"Rota '{route.NetId}' liga portas com sentidos incompatíveis.",
                    route.SourcePort.WorldCell, route.NetId);
            }
            else
            {
                connectedPortKeys.Add((route.SourcePort.WorldCell, route.SourcePort.WorldFace, route.SourcePort.Definition.Id));
                connectedPortKeys.Add((route.TargetPort.WorldCell, route.TargetPort.WorldFace, route.TargetPort.Definition.Id));
                foreach (var segment in route.Cells.Where(cell => cell.Kind == TransportSegmentKind.MachineBypass && cell.PieceId is not null))
                foreach (var passage in passages[segment.PieceId!].Where(passage => passage.IsUsedBy(segment)))
                foreach (var port in passage.Ports)
                    connectedPortKeys.Add((port.WorldCell, port.WorldFace, port.Definition.Id));
            }
        }

        foreach (var (ownerId, port, isAnchor) in allPorts)
        {
            if (!isAnchor && port.Definition.Required &&
                !connectedPortKeys.Contains((port.WorldCell, port.WorldFace, port.Definition.Id)))
            {
                yield return new ValidationIssue(
                    "UNCONNECTED_REQUIRED_PORT",
                    ValidationSeverity.Warning,
                    $"Porta obrigatória '{ownerId}.{port.Definition.Id}' ({port.Definition.ChannelId}/{port.Definition.Direction}) está desconectada.",
                    port.WorldCell, ownerId);
            }
        }
    }
}

public sealed class PassThroughValidator : ILayoutValidator
{
    public string Name => "Portas de travessia";

    public IEnumerable<ValidationIssue> Validate(FactoryLayout layout)
    {
        foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>())
        {
            var spec = machine.Definition.PassThrough;
            if (spec is null || !spec.Enabled) continue;

            var worldPorts = machine.GetExternalPorts();
            var inPort = worldPorts.FirstOrDefault(p => p.Definition.Id == spec.InputPortId && p.Definition.Direction != PortDirection.Output);
            var outPort = worldPorts.FirstOrDefault(p => p.Definition.Id == spec.OutputPortId && p.Definition.Direction != PortDirection.Input);

            if (inPort.Definition is null || outPort.Definition is null)
            {
                yield return new ValidationIssue(
                    "PASSTHROUGH_MISSING_PORT",
                    ValidationSeverity.Error,
                    $"Travessia de '{machine.InstanceId}' precisa das portas de entrada '{spec.InputPortId}' e de saída '{spec.OutputPortId}'.",
                    machine.Origin,
                    machine.InstanceId);
            }
        }
    }
}

/// <summary>
/// Valida limites globais do jogo: limite de instâncias por tipo de máquina (MaxCountPerPlot),
/// Object Cap global (máquinas + peças de transporte) e Dropped Item Cap (itens vivos em trânsito).
/// </summary>
public sealed class LimitsAndCapsValidator : ILayoutValidator
{
    public string Name => "Limites da Plot (Object Cap, Itens Vivos e Máquinas)";

    public IEnumerable<ValidationIssue> Validate(FactoryLayout layout)
    {
        var countByDef = new Dictionary<string, (MachineDef Def, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var inst in layout.Placeables.Values.OfType<MachineInstance>())
        {
            if (countByDef.TryGetValue(inst.Definition.Id, out var cur))
                countByDef[inst.Definition.Id] = (cur.Def, cur.Count + 1);
            else
                countByDef[inst.Definition.Id] = (inst.Definition, 1);
        }

        foreach (var (_, (def, count)) in countByDef)
        {
            if (def.MaxCountPerPlot.HasValue && count > def.MaxCountPerPlot.Value)
            {
                yield return new ValidationIssue(
                    "MACHINE_PLOT_LIMIT_EXCEEDED",
                    ValidationSeverity.Error,
                    $"Máquina '{def.DisplayName}' excede o limite da plot: {count}/{def.MaxCountPerPlot.Value}.",
                    null,
                    def.Id);
            }
        }

        if (layout.Physics.MaxTotalObjects.HasValue)
        {
            int usedObjects = layout.ComputeTotalPlacedObjects();
            if (usedObjects > layout.Physics.MaxTotalObjects.Value)
            {
                yield return new ValidationIssue(
                    "OBJECT_CAP_EXCEEDED",
                    ValidationSeverity.Error,
                    $"Object Cap da plot excedido: {usedObjects}/{layout.Physics.MaxTotalObjects.Value} objetos (use esteiras longas 1x4 ou reduza módulos).");
            }
        }

        if (layout.Physics.MaxDroppedItems.HasValue)
        {
            double inTransit = layout.ComputeEstimatedInTransitItems();
            if (inTransit > layout.Physics.MaxDroppedItems.Value + 1e-6)
            {
                yield return new ValidationIssue(
                    "DROPPED_ITEM_CAP_EXCEEDED",
                    ValidationSeverity.Error,
                    $"Dropped Item Cap excedido: ~{inTransit:0.#}/{layout.Physics.MaxDroppedItems.Value} itens físicos simultâneos nas esteiras.");
            }
        }
    }
}

public sealed class LayoutValidationPipeline
{
    private readonly IReadOnlyList<ILayoutValidator> _validators;

    public LayoutValidationPipeline(IEnumerable<ILayoutValidator> validators)
    {
        ArgumentNullException.ThrowIfNull(validators);
        _validators = validators.ToList();
    }

    public static LayoutValidationPipeline CreateDefault() => new(new ILayoutValidator[]
    {
        new BoundsAndRulesValidator(),
        new CollisionValidator(),
        new SupportAndGravityValidator(),
        new PortAndChannelValidator(),
        new PassThroughValidator(),
        new LimitsAndCapsValidator()
    });

    public LayoutValidationReport Validate(FactoryLayout layout, IEnumerable<TransportPieceDef>? transportPieces = null, FactoryCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var allIssues = new List<ValidationIssue>();
        var registeredPieces = (transportPieces ?? catalog?.TransportPieces.Values ?? []).ToArray();
        var pieceLookupVal = registeredPieces.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var validator in _validators)
            allIssues.AddRange(validator.Validate(layout));
        var routePorts = layout.Routes.Values.SelectMany(route => new[]
        {
            (Route: route, Port: route.SourcePort, Direction: PortDirection.Output, Rate: route.RequiredRatePerSecond),
            (Route: route, Port: route.TargetPort, Direction: PortDirection.Input, Rate: route.ArrivalVolumeRate)
        }).Where(link => !link.Route.IsSidePickup || link.Direction == PortDirection.Input)
            .ToLookup(link => link.Port.Key);
        foreach (var links in routePorts)
        {
            var port = links.First().Port;
            if (!port.Definition.AcceptsMultipleItems && links.Select(link => link.Route.ItemId)
                .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                allIssues.Add(new ValidationIssue("PORT_MIXED_ITEMS", ValidationSeverity.Error,
                    $"A porta '{port.Definition.Id}' recebe ou envia mais de um tipo de item. Ative vários tipos ou separe as rotas.", port.WorldCell));
            if (links.Sum(link => link.Rate) > port.Definition.MaxRatePerSecond + 1e-9)
                allIssues.Add(new ValidationIssue("PORT_RATE_EXCEEDED", ValidationSeverity.Error,
                    $"A vazão somada das rotas excede a capacidade da porta '{port.Definition.Id}'.", port.WorldCell));
            if (catalog is null) continue;
            foreach (var link in links)
            {
                var tags = catalog.Items.GetValueOrDefault(link.Route.ItemId)?.Tags ?? TagSet.Empty;
                if (!link.Port.Definition.AllowsItem(link.Direction, link.Route.ChannelId, link.Route.ItemId, tags))
                    allIssues.Add(new ValidationIssue("PORT_ITEM_REJECTED", ValidationSeverity.Error,
                        $"A porta '{port.Definition.Id}' rejeita '{link.Route.ItemId}' na rota '{link.Route.NetId}'.",
                        port.WorldCell, link.Route.NetId));
            }
        }
        if (catalog is not null)
        {
            foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>().Where(machine => machine.Definition.Buffers.Count > 0))
                if (new MachineBufferState(machine, catalog).BlockedByWrongItem)
                    allIssues.Add(new ValidationIssue("MACHINE_BUFFER_BLOCKED", ValidationSeverity.Error,
                        $"'{machine.InstanceId}' começa bloqueada por um item incorreto à frente de uma posição.", machine.Origin));
        }
        if (layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.DisableRecipe) == true)
        {
            foreach (var machine in layout.Placeables.Values.OfType<MachineInstance>())
            foreach (string recipeId in machine.AssignedRecipeIds)
                if (FactoryRuleEvaluator.IsRecipeDisabled(recipeId, layout.Ruleset, layout.Physics,
                    catalog?.Recipes.GetValueOrDefault(recipeId)?.Tags))
                    allIssues.Add(new ValidationIssue("FACTORY_DISABLED_RECIPE", ValidationSeverity.Error,
                        $"A receita '{recipeId}' de '{machine.InstanceId}' está desativada por uma regra.", machine.Origin));
        }
        if (layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.ForbidPlacement) == true)
        {
            var segmentsByCell = layout.Routes.Values.SelectMany(route => route.Cells).ToLookup(segment => segment.Cell);
            var elements = layout.Placeables.Values.Concat(layout.Space.FixedAnchors)
                .Select(entity => (Id: FactoryRuleEvaluator.SubjectId(entity), entity.Origin,
                    Heading: Direction3D.East.RotateClockwiseY(entity.RotationQuarterTurns),
                    Tags: FactoryRuleEvaluator.SubjectTags(entity),
                    Size: entity is MachineInstance mi2 ? mi2.Definition.Size : (entity is FixedAnchor fa ? fa.UnrotatedSize : (GridCoord3D?)null)))
                .Concat(segmentsByCell.SelectMany(group => group)
                    .Where(segment => segment.PieceId is not null && segment.PieceOrigin.HasValue && segment.PieceHeading.HasValue)
                    .Select(segment => (segment.PieceId!, segment.PieceOrigin!.Value, segment.PieceHeading!.Value,
                        pieceLookupVal.GetValueOrDefault(segment.PieceId!)?.Tags, (GridCoord3D?)null)))
                .Distinct();
            foreach (var (id, origin, heading, tags, unrotSize) in elements)
            {
                var rule = FactoryRuleEvaluator.FindViolation(layout, FactoryRuleEffect.ForbidPlacement, id, origin, heading,
                    cell => segmentsByCell[cell].Where(segment => segment.PieceId != id || segment.PieceOrigin != origin)
                        .Select(segment => segment.PieceId).OfType<string>(), subjectTags: tags, subjectUnrotatedSize: unrotSize, pieces: pieceLookupVal);
                if (rule is not null)
                    allIssues.Add(new ValidationIssue("FACTORY_PLACEMENT_RULE", ValidationSeverity.Error,
                        $"A regra espacial de '{rule.SubjectId}' impede a posição em {origin}.", origin));
            }
        }
        if (layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.BlockTransfer) == true)
        {
            var transport = layout.Routes.Values.SelectMany(route => route.Cells).ToLookup(segment => segment.Cell);
            foreach (var route in layout.Routes.Values)
            {
                bool blocked = TransportTopology.IsSourceBlocked(layout, route.SourcePort, cell => transport[cell], pieces: pieceLookupVal) ||
                    route.Cells.Where(segment => segment.PieceId is not null && segment.PieceOrigin.HasValue && segment.PieceHeading.HasValue)
                        .DistinctBy(segment => (segment.PieceId, segment.PieceOrigin, segment.PieceHeading))
                        .Any(segment => TransportTopology.IsTransferBlocked(layout, segment.PieceId!, segment.PieceOrigin!.Value,
                            segment.PieceHeading!.Value, cell => transport[cell], pieces: pieceLookupVal));
                if (blocked)
                    allIssues.Add(new ValidationIssue("FACTORY_TRANSFER_RULE", ValidationSeverity.Error,
                        $"A rota '{route.NetId}' está bloqueada por uma regra da fábrica."));
            }
        }
        if (layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.RequireAdjacentInput) == true)
        {
            var knownPieces = transportPieces?.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase)
                ?? catalog?.TransportPieces;
            foreach (var route in layout.Routes.Values)
            {
                if (route.IsSidePickup || !FactoryRuleEvaluator.SourceRequiresAdjacentInput(layout, route.SourcePort)) continue;
                if (route.IsDirectCoupling) continue;

                bool hasPhysicalAdjacentInput = false;
                if (route.Cells.Count > 0)
                {
                    var first = route.Cells[0];
                    if (first.Kind == TransportSegmentKind.MachineBypass)
                    {
                        hasPhysicalAdjacentInput = true;
                    }
                    else if (first.Kind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)
                        && !string.IsNullOrEmpty(first.PieceId))
                    {
                        var expectedCell = route.SourcePort.ExternalNeighborCell;
                        var expectedInFace = route.SourcePort.WorldFace.Opposite();
                        if (knownPieces is not null && knownPieces.TryGetValue(first.PieceId, out var piece) &&
                            piece.Connections is not null && first.PieceOrigin is { } origin && first.PieceHeading is { } heading)
                        {
                            hasPhysicalAdjacentInput = piece.AcceptsInputAt(origin, heading, expectedCell, expectedInFace);
                        }
                        else
                        {
                            hasPhysicalAdjacentInput = route.Cells.Any(c =>
                                c.Cell == expectedCell && c.PieceId == first.PieceId &&
                                c.Kind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc));
                        }
                    }
                }

                if (!hasPhysicalAdjacentInput)
                {
                    allIssues.Add(new ValidationIssue(
                        "SOURCE_REQUIRES_ADJACENT_INPUT",
                        ValidationSeverity.Error,
                        $"A saída da rota '{route.NetId}' exige uma entrada física (esteira, máquina, container ou Sell Zone) encostada em {route.SourcePort.ExternalNeighborCell}.",
                        route.SourcePort.WorldCell,
                        route.NetId));
                }
            }
        }
        var passages = TransportTopology.MachinePassages(layout).ToArray();
        bool hasWithdrawals = false;
        foreach (var route in layout.Routes.Values)
        foreach (var segment in route.Cells.Where(cell => cell.Kind == TransportSegmentKind.MachineBypass))
        {
            var passage = passages.FirstOrDefault(passage => passage.IsUsedBy(segment));
            if (passage == default)
                allIssues.Add(new ValidationIssue("MACHINE_BYPASS_INVALID", ValidationSeverity.Error,
                    $"A rota '{route.NetId}' atravessa uma máquina por uma passagem que não existe mais.", segment.Cell));
            else if (catalog is not null && !passage.AcceptsItem(route.ChannelId, route.ItemId,
                catalog.Items.GetValueOrDefault(route.ItemId)?.Tags ?? TagSet.Empty))
                allIssues.Add(new ValidationIssue("PORT_ITEM_REJECTED", ValidationSeverity.Error,
                    $"Uma porta de travessia da rota '{route.NetId}' rejeita '{route.ItemId}'.", segment.Cell, route.NetId));
            if (segment.PieceId is { } machineId && layout.Placeables.GetValueOrDefault(machineId) is MachineInstance machine &&
                segment.MachineEntryPortId is { } inputId && machine.Definition.InputPaths.GetValueOrDefault(inputId)?.TakeUnitsPerVolume > 0)
                hasWithdrawals = true;
        }
        if (!hasWithdrawals)
        {
            var pieceDict = transportPieces?.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            hasWithdrawals = layout.Routes.Values.SelectMany(r => r.Cells).Any(seg =>
                seg.PieceId is { } pid &&
                ((pieceDict is not null && pieceDict.TryGetValue(pid, out var tp1) && tp1.TakeUnitsPerVolume > 0) ||
                 (catalog is not null && catalog.TransportPieces.TryGetValue(pid, out var tp2) && tp2.TakeUnitsPerVolume > 0)));
        }
        if (hasWithdrawals)
            allIssues.Add(new ValidationIssue("STACK_WITHDRAWAL_DYNAMIC", ValidationSeverity.Warning,
                "Há retiradas de unidades durante o transporte. Use a simulação para conferir o saldo que chega a cada destino."));

        var priorities = TransportTopology.ResolveOutputPriorities(layout, registeredPieces, pieceLookupVal, catalog, passages);
        foreach (var issue in priorities.MissingInputs)
        {
            string reason = issue.RequiresBelt ? "precisa de uma entrada marcada como esteira" : "não alcança uma entrada após o deslocamento";
            allIssues.Add(new ValidationIssue(issue.RequiresBelt ? "BELT_INPUT_REQUIRED" : "OFFSET_EXIT_DISCONNECTED",
                ValidationSeverity.Error, $"A saída em {issue.Cell} da rota '{issue.NetId}' {reason}.", issue.Cell, issue.NetId));
        }
        foreach (var conflict in priorities.Conflicts)
        {
            string kind = conflict.Machine ? "máquina" : "transporte";
            allIssues.Add(new ValidationIssue(conflict.Machine ? "MACHINE_OUTPUT_PRIORITY" : "TRANSPORT_OUTPUT_PRIORITY",
                ValidationSeverity.Error, $"A rota '{conflict.NetId}' ignora a saída prioritária de {kind} em {conflict.Cell}.",
                conflict.Cell, conflict.NetId));
        }
        foreach (var route in layout.Routes.Values)
        {
            if (route.IsSidePickup && pieceLookupVal.Count != 0 &&
                !SidePickupPlanner.IsConnected(layout, route, pieceLookupVal, out var sideFail))
            {
                bool requiresStraight = sideFail == "SIDE_PICKUP_REQUIRES_STRAIGHT_CONTINUATION";
                allIssues.Add(new ValidationIssue(
                    sideFail ?? "SIDE_PICKUP_DISCONNECTED",
                    ValidationSeverity.Error,
                    requiresStraight
                        ? $"A retirada '{route.NetId}' exige continuação reta à frente na esteira (ou rampa de descida) para não travar o excedente."
                        : $"A retirada '{route.NetId}' precisa encostar na lateral da esteira de origem e alcançar a entrada da máquina.",
                    route.Cells.Count > 0 ? route.Cells[0].Cell : route.SourcePort.WorldCell,
                    route.NetId));
            }
            foreach (var drop in TransportTopology.ExcessiveDrops(layout, route, pieceLookupVal, priorities))
                allIssues.Add(new ValidationIssue("OUTPUT_DROP_SIGHT_EXCEEDED", ValidationSeverity.Error,
                    $"A rota '{route.NetId}' cai {drop.Distance} bloco(s) até a entrada, acima do limite de visão {drop.Height}.",
                    drop.Exit, route.NetId));
        }
        if (pieceLookupVal.Count > 0)
        {
            var segmentsByCell = layout.Routes.Values.SelectMany(route => route.Cells.Select(cell => (route, cell)))
                .ToLookup(pair => pair.cell.Cell);
            var checkedHeading = new HashSet<(string NetId, string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            var checkedInputRules = new HashSet<(string NetId, string PieceId, GridCoord3D Origin, Direction3D Heading, GridCoord3D Entry, Direction3D InDir)>();
            var filterItemsByInst = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), string>();
            var reportedFilters = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            foreach (var route in layout.Routes.Values)
            foreach (var seg in route.Cells)
            {
                if (seg is not { PieceId: { } pid, PieceOrigin: { } origin, PieceHeading: { } heading }) continue;
                if (!pieceLookupVal.TryGetValue(pid, out var pDef)) continue;
                if (pDef.AllowedHeadings.Count > 0 && checkedHeading.Add((route.NetId, pid, origin, heading)) && !pDef.AllowedHeadings.Contains(heading))
                    allIssues.Add(new ValidationIssue("TRANSPORT_HEADING_FORBIDDEN", ValidationSeverity.Error,
                        $"A peça '{pDef.DisplayName}' em {origin} usa orientação {heading}, não permitida ({string.Join(", ", pDef.AllowedHeadings)}).",
                        origin, route.NetId));

                if (seg.Kind != TransportSegmentKind.MachineBypass && pDef is { IsFilter: true, BufferCapacity: > 0 })
                {
                    var instKey = (pid, origin, heading);
                    string expectedItem = seg.FilteredItemId ?? route.ItemId;
                    if (!filterItemsByInst.TryGetValue(instKey, out var firstItem))
                    {
                        filterItemsByInst[instKey] = expectedItem;
                        if (seg.FilteredItemId is { } configured && !string.Equals(configured, route.ItemId, StringComparison.OrdinalIgnoreCase) &&
                            reportedFilters.Add(instKey))
                        {
                            allIssues.Add(new ValidationIssue("FILTER_MULTIPLE_ITEMS", ValidationSeverity.Error,
                                $"O filtro '{pDef.DisplayName}' em {origin} está configurado para '{configured}', mas recebe '{route.ItemId}'.",
                                origin, route.NetId));
                        }
                    }
                    else if (!string.Equals(firstItem, route.ItemId, StringComparison.OrdinalIgnoreCase) &&
                             reportedFilters.Add(instKey))
                    {
                        allIssues.Add(new ValidationIssue("FILTER_MULTIPLE_ITEMS", ValidationSeverity.Error,
                            $"O filtro '{pDef.DisplayName}' em {origin} não pode filtrar múltiplos itens ('{firstItem}' e '{route.ItemId}').",
                            origin, route.NetId));
                    }
                }

                if (seg.Kind != TransportSegmentKind.MachineBypass && pDef.Connections is not null &&
                    seg.PieceEntryCell is { } entryCell && seg.PieceEntryDirection is { } entryDir &&
                    checkedInputRules.Add((route.NetId, pid, origin, heading, entryCell, entryDir)) &&
                    pDef.TryFindDeclaredInputIndex(origin, heading, entryCell, entryDir.Opposite(), out int inIdx, out var inPort))
                {
                    IEnumerable<TransportCell> TransportAt(GridCoord3D c) => segmentsByCell[c].Select(p => p.cell);
                    if (TransportInputRules.IsInputBlockedByInterference(layout, pDef, origin, heading, inIdx, TransportAt))
                        allIssues.Add(new ValidationIssue("INPUT_INTERFERENCE_BLOCKED", ValidationSeverity.Error,
                            $"A entrada #{inIdx} da peça '{pDef.DisplayName}' em {origin} está bloqueada por interferência de fontes individuais.",
                            entryCell, route.NetId));
                    if (pDef.Connections.DirectInputBlocksExtendedSight && entryDir.Opposite() == Direction3D.Down &&
                        (inPort.MaxVerticalSight ?? 1) >= 2 &&
                        !TransportAt(entryCell.Step(Direction3D.Down)).Any(s => s.PieceId is not null) &&
                        TransportInputRules.HasDirectContactSupply(layout, pDef, origin, heading, TransportAt))
                    {
                        allIssues.Add(new ValidationIssue("EXTENDED_SIGHT_OVERRIDDEN", ValidationSeverity.Error,
                            $"A entrada estendida (dist=2) da peça '{pDef.DisplayName}' em {origin} é ignorada porque existe contato direto ativo.",
                            entryCell, route.NetId));
                    }
                }
            }
            foreach (var amb in TransportTopology.DetectAmbiguousBuildOrderReceivers(layout, pieceLookupVal))
                allIssues.Add(new ValidationIssue("AMBIGUOUS_RECEIVER_BUILD_ORDER", ValidationSeverity.Warning,
                    $"A saída em {amb.ExitCell} da rota '{amb.NetId}' pode priorizar '{amb.SameLevel.PieceId}' em {amb.SameLevel.Origin} ou '{amb.Below.PieceId}' em {amb.Below.Origin} conforme a ordem de construção.",
                    amb.ExitCell, amb.NetId));
        }
        if (transportPieces is not null)
        {
            var pieces = transportPieces.ToDictionary(piece => piece.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var route in layout.Routes.Values)
            {
                bool available = route.IsWirelessLink
                    ? catalog?.Channels.GetValueOrDefault(route.ChannelId)?.IsWireless == true
                    : route.IsDirectCoupling
                    ? layout.Physics.AllowDirectCoupling
                    : route.Cells.Count > 0 && route.Cells.All(cell =>
                        cell.Kind == TransportSegmentKind.MachineBypass
                            || (cell.Kind == TransportSegmentKind.BallisticArc
                            ? layout.Ruleset.SupportsFreefall && layout.Physics.EnableBallisticArcs
                            : cell.Kind == TransportSegmentKind.FreefallDrop && cell.PieceId is null
                            ? (layout.Ruleset.SupportsFreefall || !cell.OutgoingDirection.IsVertical())
                            : cell.PieceId is { } id && pieces.TryGetValue(id, out var piece) && piece.ChannelId == route.ChannelId));
                if (!available)
                    allIssues.Add(new ValidationIssue("TRANSPORT_NOT_REGISTERED", ValidationSeverity.Error,
                        $"A rota '{route.NetId}' usa uma conexão ou peça indisponível nas regras atuais. Recalcule o layout."));
            }
            // A capacidade é da peça física e usa a vazão residual, inclusive quando passa uma única rota.
            var (adjustedLoose, adjustedPacked) = ComputeSidePickupAdjustedRates(layout, pieces, catalog);
            var physicalPieces = layout.Routes.Values
                .SelectMany(route => route.Cells.Select(cell => (route, cell)))
                .Where(use => use.cell.Kind != TransportSegmentKind.MachineBypass && use.cell.PieceId is not null)
                .GroupBy(use => (use.cell.PieceId, Origin: use.cell.PieceOrigin ?? use.cell.Cell, use.cell.PieceHeading));
            foreach (var group in physicalPieces)
            {
                if (!pieces.TryGetValue(group.Key.PieceId!, out var piece)) continue;
                double loose = 0, packed = 0;
                Dictionary<(string ChannelId, string ItemId), double>? pieceAdjustedLoose = null;
                Dictionary<(string ChannelId, string ItemId), double>? pieceAdjustedPacked = null;
                if (group.Key.PieceHeading is { } heading)
                {
                    adjustedLoose?.TryGetValue((group.Key.PieceId!, group.Key.Origin, heading), out pieceAdjustedLoose);
                    adjustedPacked?.TryGetValue((group.Key.PieceId!, group.Key.Origin, heading), out pieceAdjustedPacked);
                }
                HashSet<(string ChannelId, string ItemId)>? appliedLooseStreams = null;
                HashSet<(string ChannelId, string ItemId)>? appliedPackedStreams = null;
                foreach (var (route, cell) in group.DistinctBy(use => use.route.NetId))
                {
                    if ((cell.UnitsPerVolume ?? route.SourceUnitsPerVolume) > 1)
                    {
                        if (!route.IsSidePickup && pieceAdjustedPacked is not null)
                        {
                            var streamKey = (route.ChannelId.ToLowerInvariant(), route.ItemId.ToLowerInvariant());
                            if (pieceAdjustedPacked.TryGetValue(streamKey, out double netPacked))
                            {
                                appliedPackedStreams ??= [];
                                if (appliedPackedStreams.Add(streamKey)) packed += netPacked;
                            }
                            else
                            {
                                packed += route.VolumeRate(cell);
                            }
                        }
                        else
                        {
                            packed += route.VolumeRate(cell);
                        }
                    }
                    else if (!route.IsSidePickup && pieceAdjustedLoose is not null)
                    {
                        var streamKey = (route.ChannelId.ToLowerInvariant(), route.ItemId.ToLowerInvariant());
                        if (pieceAdjustedLoose.TryGetValue(streamKey, out double netLoose))
                        {
                            appliedLooseStreams ??= [];
                            if (appliedLooseStreams.Add(streamKey)) loose += netLoose;
                        }
                        else
                        {
                            loose += route.VolumeRate(cell);
                        }
                    }
                    else
                    {
                        loose += route.VolumeRate(cell);
                    }
                }
                if (!piece.SupportsRates(loose, packed))
                    allIssues.Add(new ValidationIssue(packed > 0 ? "TRANSPORT_PACKAGE_CAP" : "TRANSPORT_CAPACITY",
                        ValidationSeverity.Error,
                        $"A peça '{piece.DisplayName}' em {group.Key.Origin} excede a vazão de volumes cadastrada.", group.Key.Origin));
            }
        }
        return new LayoutValidationReport(allIssues) { ChangedExits = priorities.ChangedExits };
    }

    /// <summary>
    /// Calcula a vazão líquida ajustada em peças de transporte ao longo de linhas compartilhadas com
    /// retiradas laterais conectadas. Fluxos soltos (<c>UnitsPerVolume == 1</c>) ajustam diretamente
    /// peças em linha sem bifurcações; fluxos empilhados (<c>UnitsPerVolume &gt; 1</c>) propagam a vazão
    /// em DAG acíclico permitindo bifurcações apenas em peças <see cref="OutputDistribution.RoundRobin"/>
    /// e emitem ajuste somente para peças físicas reempilhadoras (<c>StackSize &gt; 1</c>), mantendo
    /// esteiras comuns conservadoras na soma bruta de volumes.
    /// </summary>
    private static (
        Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), Dictionary<(string ChannelId, string ItemId), double>>? Loose,
        Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), Dictionary<(string ChannelId, string ItemId), double>>? Packed)
        ComputeSidePickupAdjustedRates(
            FactoryLayout layout,
            IReadOnlyDictionary<string, TransportPieceDef> pieces,
            FactoryCatalog? catalog)
    {
        if (!layout.Routes.Values.Any(r => r.IsSidePickup)) return (null, null);

        var drainsByBuffer = new Dictionary<(string BufferKey, string ChannelId, string ItemId), (double? MachineCap, Dictionary<((string PieceId, GridCoord3D Origin, Direction3D Heading) TapKey, (string PieceId, GridCoord3D Origin, Direction3D Heading) SupplyKey), double> Raw)>();

        foreach (var route in layout.Routes.Values)
        {
            if (!route.IsSidePickup || route.Cells.Count == 0 ||
                !SidePickupPlanner.IsConnected(layout, route, pieces))
                continue;

            var first = route.Cells[0];
            if (first.PieceId is not { } tapId || !pieces.TryGetValue(tapId, out var tapPiece) ||
                (tapPiece.TakeUnitsPerVolume <= 0 && !(tapPiece.IsFilter && tapPiece.BufferCapacity > 0) &&
                 !(tapPiece.BufferCapacity > 0 && first.PieceEntryDirection == Direction3D.Up)) ||
                first.PieceOrigin is not { } tapOrigin || first.PieceHeading is not { } tapHeading ||
                first.PieceEntryCell is not { } entry || first.PieceEntryDirection is not { } direction ||
                !tapPiece.TryFindInputPort(tapOrigin, tapHeading, entry, direction.Opposite(), requireBelt: false, out _, out var inPort))
                continue;

            IEnumerable<GridCoord3D> probes;
            if (direction.Opposite() == Direction3D.Down)
            {
                tapPiece.TryFindDeclaredInputIndex(tapOrigin, tapHeading, entry, Direction3D.Down, out int downIdx, out _);
                probes = TransportInputRules.EnumerateDownwardSupplyCells(
                    layout, tapPiece, tapOrigin, tapHeading, inPort, downIdx,
                    c2 => TransportInputRules.SegmentsFromLayout(layout, c2))
                    .Select(s => s.SupplyCell)
                    .ToArray();
            }
            else
            {
                var horizProbes = new List<GridCoord3D>();
                int maxInDist = inPort.MaxHorizontalSight ?? 1;
                for (int dist = 1; dist <= maxInDist; dist++)
                {
                    if (dist > 1)
                    {
                        var mid = entry.Step(direction.Opposite(), dist - 1);
                        if (!layout.Space.Contains(mid) || layout.IsCellOccupiedByPlaceable(mid) ||
                            layout.Space.IsCellOccupiedByAnchor(mid) || layout.GetRouteIdsAt(mid).Count > 0)
                            break;
                    }
                    horizProbes.Add(entry.Step(direction.Opposite(), dist));
                }
                probes = horizProbes;
            }
            (string PieceId, GridCoord3D Origin, Direction3D Heading)? supplyKey = null;
            foreach (var neighbor in probes)
            {
                if (supplyKey is not null) break;
                foreach (var lineId in layout.GetRouteIdsAt(neighbor))
                {
                    if (!layout.Routes.TryGetValue(lineId, out var line) || line.IsSidePickup ||
                        line.SourcePort.Key != route.SourcePort.Key ||
                        !string.Equals(line.ChannelId, route.ChannelId, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(line.ItemId, route.ItemId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var supplyCell = line.Cells.FirstOrDefault(c =>
                        c.Cell == neighbor && c.Kind != TransportSegmentKind.MachineBypass &&
                        c.PieceId is not null && c.PieceHeading.HasValue);
                    if (supplyCell.PieceId is not null)
                    {
                        supplyKey = (supplyCell.PieceId, supplyCell.PieceOrigin ?? supplyCell.Cell, supplyCell.PieceHeading!.Value);
                        break;
                    }
                }
            }
            if (supplyKey is not { } qKey) continue;

            string bufferKey = $"p:{route.TargetPort.Key}";
            double? machineCap = null;
            var targetMachine = layout.GetPlaceableIdsAt(route.TargetPort.WorldCell)
                .Select(id => layout.Placeables[id]).OfType<MachineInstance>()
                .FirstOrDefault(m => m.Definition.InputPaths.GetValueOrDefault(route.TargetPort.Definition.Id)?.BufferId is not null);
            if (targetMachine is not null &&
                targetMachine.Definition.InputPaths.GetValueOrDefault(route.TargetPort.Definition.Id)?.BufferId is { } bufId)
            {
                bufferKey = $"m:{targetMachine.InstanceId}:b:{bufId}";
                if (catalog is not null && targetMachine.AssignedRecipeIds.Count == 1 &&
                    catalog.Recipes.TryGetValue(targetMachine.AssignedRecipeIds[0], out var recipe))
                {
                    var pos = recipe.InputPositions.FirstOrDefault(p =>
                        string.Equals(p.BufferId, bufId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(p.ItemId, route.ItemId, StringComparison.OrdinalIgnoreCase));
                    if (pos is not null)
                        machineCap = pos.Quantity * recipe.CyclesPerSecond(targetMachine.Definition, 1);
                }
            }

            var groupKey = (bufferKey, route.ChannelId.ToLowerInvariant(), route.ItemId.ToLowerInvariant());
            if (!drainsByBuffer.TryGetValue(groupKey, out var entryData))
            {
                entryData = (machineCap, []);
                drainsByBuffer[groupKey] = entryData;
            }
            var tapSupplyKey = ((tapId, tapOrigin, tapHeading), qKey);
            entryData.Raw[tapSupplyKey] = entryData.Raw.GetValueOrDefault(tapSupplyKey) + route.UnitsPerSecond;
        }

        if (drainsByBuffer.Count == 0) return (null, null);

        var requestedByTap = drainsByBuffer.Values.SelectMany(buffer => buffer.Raw)
            .GroupBy(entry => entry.Key.TapKey)
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value));
        var drainByStream = new Dictionary<(string ChannelId, string ItemId),
            Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading),
                Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), double>>>();
        foreach (var ((_, chKey, itemKey), (machineCap, rawMap)) in drainsByBuffer)
        {
            var cappedByTap = new Dictionary<((string PieceId, GridCoord3D Origin, Direction3D Heading) TapKey,
                (string PieceId, GridCoord3D Origin, Direction3D Heading) SupplyKey), double>();
            double totalBufferDrain = 0.0;
            foreach (var ((tapKey, qKey), rawRate) in rawMap)
            {
                var tapDef = pieces[tapKey.PieceId];
                int takeFactor = tapDef.TakeUnitsPerVolume > 0 ? tapDef.TakeUnitsPerVolume : System.Math.Max(1, tapDef.BufferCapacity);
                double tapCap = tapDef.MaxRatePerSecond * takeFactor;
                // As saídas e os materiais que compartilham o Limit usam a mesma capacidade física.
                double wanted = requestedByTap[tapKey];
                double capped = wanted > tapCap ? rawRate * (tapCap / wanted) : rawRate;
                cappedByTap[(tapKey, qKey)] = capped;
                totalBufferDrain += capped;
            }
            double scale = machineCap is { } cap && totalBufferDrain > cap + 1e-9 ? cap / totalBufferDrain : 1.0;
            var streamKey = (chKey, itemKey);
            if (!drainByStream.TryGetValue(streamKey, out var perPiece))
            {
                perPiece = [];
                drainByStream[streamKey] = perPiece;
            }
            foreach (var ((tapKey, qKey), capped) in cappedByTap)
            {
                if (!perPiece.TryGetValue(qKey, out var byTap))
                {
                    byTap = [];
                    perPiece.Add(qKey, byTap);
                }
                byTap[tapKey] = byTap.GetValueOrDefault(tapKey) + capped * scale;
            }
        }

        var looseResult = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), Dictionary<(string ChannelId, string ItemId), double>>();
        var packedResult = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), Dictionary<(string ChannelId, string ItemId), double>>();
        foreach (var (streamKey, perPieceDrain) in drainByStream)
        {
            double Drain((string PieceId, GridCoord3D Origin, Direction3D Heading) at, double arrivingVolumes)
            {
                if (!perPieceDrain.TryGetValue(at, out var taps)) return 0;
                return taps.Sum(tap =>
                {
                    var tapDef = pieces[tap.Key.PieceId];
                    int takeFactor = tapDef.TakeUnitsPerVolume > 0 ? tapDef.TakeUnitsPerVolume : System.Math.Max(1, tapDef.BufferCapacity);
                    return System.Math.Min(tap.Value, arrivingVolumes * takeFactor);
                });
            }

            var sourceUnits = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), double>();
            var successor = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), (string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            var inDegree = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), int>();
            var allNodes = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            bool hasSplit = false;

            foreach (var route in layout.Routes.Values)
            {
                if (route.IsSidePickup ||
                    !string.Equals(route.ChannelId, streamKey.ChannelId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(route.ItemId, streamKey.ItemId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var ordered = new List<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
                foreach (var cell in route.Cells)
                {
                    if (cell.Kind == TransportSegmentKind.MachineBypass || cell.PieceId is null ||
                        !cell.PieceHeading.HasValue || (cell.UnitsPerVolume ?? route.SourceUnitsPerVolume) != 1)
                        continue;
                    var pk = (cell.PieceId, cell.PieceOrigin ?? cell.Cell, cell.PieceHeading.Value);
                    if (ordered.Count == 0 || ordered[^1] != pk) ordered.Add(pk);
                }
                if (ordered.Count == 0) continue;

                sourceUnits[ordered[0]] = sourceUnits.GetValueOrDefault(ordered[0]) + route.UnitsPerSecond;
                foreach (var node in ordered)
                {
                    allNodes.Add(node);
                    inDegree.TryAdd(node, 0);
                }
                for (int i = 0; i < ordered.Count - 1; i++)
                {
                    var from = ordered[i];
                    var to = ordered[i + 1];
                    if (successor.TryGetValue(from, out var existing))
                    {
                        if (existing != to) { hasSplit = true; break; }
                    }
                    else
                    {
                        successor[from] = to;
                        inDegree[to] = inDegree.GetValueOrDefault(to) + 1;
                    }
                }
                if (hasSplit) break;
            }
            if (!hasSplit && allNodes.Count > 0)
            {
                var queue = new Queue<(string PieceId, GridCoord3D Origin, Direction3D Heading)>(
                    allNodes.Where(n => inDegree.GetValueOrDefault(n) == 0));
                var topoOrder = new List<(string PieceId, GridCoord3D Origin, Direction3D Heading)>(allNodes.Count);
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    topoOrder.Add(cur);
                    if (successor.TryGetValue(cur, out var next))
                    {
                        int deg = inDegree[next] - 1;
                        inDegree[next] = deg;
                        if (deg == 0) queue.Enqueue(next);
                    }
                }
                if (topoOrder.Count == allNodes.Count)
                {
                    var incoming = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), double>();
                    foreach (var p in topoOrder)
                    {
                        double inflow = sourceUnits.GetValueOrDefault(p) + incoming.GetValueOrDefault(p);
                        if (!looseResult.TryGetValue(p, out var perStream))
                        {
                            perStream = [];
                            looseResult[p] = perStream;
                        }
                        perStream[streamKey] = inflow;
                        double outflow = System.Math.Max(0.0, inflow - Drain(p, inflow));
                        if (successor.TryGetValue(p, out var next))
                            incoming[next] = incoming.GetValueOrDefault(next) + outflow;
                    }
                }
            }

            // DAG empilhado (UnitsPerVolume > 1): ajusta apenas peças físicas reempilhadoras (StackSize > 1),
            // pois esteiras comuns não reagrupam volumes parcialmente esvaziados por retiradas laterais.
            var packedSourceUnits = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), double>();
            var packedSourceVolumes = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), double>();
            var packedSuccessors = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>>();
            var packedEdgeWeight = new Dictionary<((string PieceId, GridCoord3D Origin, Direction3D Heading) From, (string PieceId, GridCoord3D Origin, Direction3D Heading) To), double>();
            var packedInDegree = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), int>();
            var packedNodes = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();

            foreach (var route in layout.Routes.Values)
            {
                if (route.IsSidePickup ||
                    !string.Equals(route.ChannelId, streamKey.ChannelId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(route.ItemId, streamKey.ItemId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var ordered = new List<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
                double firstVolumeRate = 0;
                foreach (var cell in route.Cells)
                {
                    if (cell.Kind == TransportSegmentKind.MachineBypass || cell.PieceId is null ||
                        !cell.PieceHeading.HasValue || (cell.UnitsPerVolume ?? route.SourceUnitsPerVolume) <= 1)
                        continue;
                    var pk = (cell.PieceId, cell.PieceOrigin ?? cell.Cell, cell.PieceHeading.Value);
                    if (ordered.Count == 0) firstVolumeRate = route.VolumeRate(cell);
                    if (ordered.Count == 0 || ordered[^1] != pk) ordered.Add(pk);
                }
                if (ordered.Count == 0) continue;

                packedSourceUnits[ordered[0]] = packedSourceUnits.GetValueOrDefault(ordered[0]) + route.UnitsPerSecond;
                packedSourceVolumes[ordered[0]] = packedSourceVolumes.GetValueOrDefault(ordered[0]) + firstVolumeRate;
                foreach (var node in ordered)
                {
                    packedNodes.Add(node);
                    packedInDegree.TryAdd(node, 0);
                }
                for (int i = 0; i < ordered.Count - 1; i++)
                {
                    var from = ordered[i];
                    var to = ordered[i + 1];
                    if (!packedSuccessors.TryGetValue(from, out var succSet))
                    {
                        succSet = [];
                        packedSuccessors[from] = succSet;
                    }
                    if (succSet.Add(to))
                        packedInDegree[to] = packedInDegree.GetValueOrDefault(to) + 1;
                    packedEdgeWeight[(from, to)] = packedEdgeWeight.GetValueOrDefault((from, to)) + route.UnitsPerSecond;
                }
            }
            if (packedNodes.Count == 0) continue;

            // Bifurcações em fluxos empilhados só são ajustadas quando a peça distribui em RoundRobin.
            bool hasUnsupportedSplit = false;
            foreach (var (from, succs) in packedSuccessors)
            {
                if (succs.Count <= 1) continue;
                if (!pieces.TryGetValue(from.PieceId, out var fromPiece) ||
                    fromPiece.Connections?.IsRoundRobinDistribution != true)
                {
                    hasUnsupportedSplit = true;
                    break;
                }
            }
            if (hasUnsupportedSplit) continue;

            var packedQueue = new Queue<(string PieceId, GridCoord3D Origin, Direction3D Heading)>(
                packedNodes.Where(n => packedInDegree.GetValueOrDefault(n) == 0));
            var packedTopo = new List<(string PieceId, GridCoord3D Origin, Direction3D Heading)>(packedNodes.Count);
            while (packedQueue.Count > 0)
            {
                var cur = packedQueue.Dequeue();
                packedTopo.Add(cur);
                if (packedSuccessors.TryGetValue(cur, out var succs))
                {
                    foreach (var next in succs)
                    {
                        int deg = packedInDegree[next] - 1;
                        packedInDegree[next] = deg;
                        if (deg == 0) packedQueue.Enqueue(next);
                    }
                }
            }
            if (packedTopo.Count != packedNodes.Count) continue;

            var packedIncoming = new Dictionary<(string PieceId, GridCoord3D Origin, Direction3D Heading), (double Units, double Volumes)>();
            // Propaga a vazão reempilhada somente por subárvores limpas após um reempilhador (sem drenagem lateral).
            var packedRepacked = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            var unRepackedTarget = new HashSet<(string PieceId, GridCoord3D Origin, Direction3D Heading)>();
            foreach (var p in packedTopo)
            {
                var incoming = packedIncoming.GetValueOrDefault(p);
                double inflow = packedSourceUnits.GetValueOrDefault(p) + incoming.Units;
                double volumes = packedSourceVolumes.GetValueOrDefault(p) + incoming.Volumes;
                bool isRepacked = packedRepacked.Contains(p) &&
                                  !unRepackedTarget.Contains(p) &&
                                  packedSourceVolumes.GetValueOrDefault(p) <= 1e-9;
                if (pieces.TryGetValue(p.PieceId, out var pDef) && pDef.StackSize > 1)
                {
                    volumes = inflow / pDef.StackSize;
                    isRepacked = true;
                }
                if (isRepacked)
                {
                    if (!packedResult.TryGetValue(p, out var perStream))
                    {
                        perStream = [];
                        packedResult[p] = perStream;
                    }
                    perStream[streamKey] = volumes;
                }

                double drained = Drain(p, volumes);
                double outflow = System.Math.Max(0.0, inflow - drained);
                // A retirada diminui o conteúdo da pilha. Apenas um reempilhador muda o tamanho dos volumes.
                double outVolumes = System.Math.Min(volumes, outflow);
                bool outRepacked = isRepacked && drained <= 1e-9;
                if (!packedSuccessors.TryGetValue(p, out var succs) || succs.Count == 0) continue;
                if (succs.Count == 1)
                {
                    Send(succs.First(), 1);
                }
                else
                {
                    double totalOutWeight = succs.Sum(s => packedEdgeWeight.GetValueOrDefault((p, s)));
                    foreach (var s in succs)
                    {
                        // Limite superior conservador: nunca subestima divisões equilibradas ou desequilibradas.
                        double share = totalOutWeight > 1e-9
                            ? System.Math.Max(1.0 / succs.Count, packedEdgeWeight.GetValueOrDefault((p, s)) / totalOutWeight)
                            : 1.0 / succs.Count;
                        Send(s, share);
                    }
                }

                void Send((string PieceId, GridCoord3D Origin, Direction3D Heading) target, double share)
                {
                    var previous = packedIncoming.GetValueOrDefault(target);
                    packedIncoming[target] = (previous.Units + outflow * share, previous.Volumes + outVolumes * share);
                    if (outRepacked) packedRepacked.Add(target);
                    else unRepackedTarget.Add(target);
                }
            }
        }

        return (looseResult.Count > 0 ? looseResult : null, packedResult.Count > 0 ? packedResult : null);
    }
}
