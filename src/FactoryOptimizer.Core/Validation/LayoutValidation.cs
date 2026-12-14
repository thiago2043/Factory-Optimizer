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
        foreach (var validator in _validators)
            allIssues.AddRange(validator.Validate(layout));
        var routePorts = layout.Routes.Values.SelectMany(route => new[]
        {
            (Route: route, Port: route.SourcePort, Direction: PortDirection.Output, Rate: route.RequiredRatePerSecond),
            (Route: route, Port: route.TargetPort, Direction: PortDirection.Input, Rate: route.ArrivalVolumeRate)
        }).ToLookup(link => link.Port.Key);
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
                if (FactoryRuleEvaluator.IsRecipeDisabled(recipeId, layout.Ruleset, layout.Physics))
                    allIssues.Add(new ValidationIssue("FACTORY_DISABLED_RECIPE", ValidationSeverity.Error,
                        $"A receita '{recipeId}' de '{machine.InstanceId}' está desativada por uma regra.", machine.Origin));
        }
        if (layout.Physics.FactoryRules?.Any(rule => rule.Effect == FactoryRuleEffect.ForbidPlacement) == true)
        {
            var segmentsByCell = layout.Routes.Values.SelectMany(route => route.Cells).ToLookup(segment => segment.Cell);
            var elements = layout.Placeables.Values.Concat(layout.Space.FixedAnchors)
                .Select(entity => (Id: FactoryRuleEvaluator.SubjectId(entity), entity.Origin,
                    Heading: Direction3D.East.RotateClockwiseY(entity.RotationQuarterTurns),
                    Tags: entity is MachineInstance mi ? mi.Definition.Tags : (TagSet?)null,
                    Size: entity is MachineInstance mi2 ? mi2.Definition.Size : (entity is FixedAnchor fa ? fa.UnrotatedSize : (GridCoord3D?)null)))
                .Concat(segmentsByCell.SelectMany(group => group)
                    .Where(segment => segment.PieceId is not null && segment.PieceOrigin.HasValue && segment.PieceHeading.HasValue)
                    .Select(segment => (segment.PieceId!, segment.PieceOrigin!.Value, segment.PieceHeading!.Value, (TagSet?)null, (GridCoord3D?)null)))
                .Distinct();
            foreach (var (id, origin, heading, tags, unrotSize) in elements)
            {
                var rule = FactoryRuleEvaluator.FindViolation(layout, FactoryRuleEffect.ForbidPlacement, id, origin, heading,
                    cell => segmentsByCell[cell].Where(segment => segment.PieceId != id || segment.PieceOrigin != origin)
                        .Select(segment => segment.PieceId).OfType<string>(), subjectTags: tags, subjectUnrotatedSize: unrotSize);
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
                bool blocked = TransportTopology.IsSourceBlocked(layout, route.SourcePort, cell => transport[cell]) ||
                    route.Cells.Where(segment => segment.PieceId is not null && segment.PieceOrigin.HasValue && segment.PieceHeading.HasValue)
                        .DistinctBy(segment => (segment.PieceId, segment.PieceOrigin, segment.PieceHeading))
                        .Any(segment => TransportTopology.IsTransferBlocked(layout, segment.PieceId!, segment.PieceOrigin!.Value,
                            segment.PieceHeading!.Value, cell => transport[cell]));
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
                if (!FactoryRuleEvaluator.SourceRequiresAdjacentInput(layout, route.SourcePort)) continue;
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

        var machinesWithPriority = layout.Placeables.Values.OfType<MachineInstance>()
            .Where(machine => machine.Definition.OutputPriority.Count > 0 &&
                machine.Definition.OutputDistribution == OutputDistribution.FirstCompatible).ToArray();
        if (machinesWithPriority.Length > 0 && layout.Routes.Count > 0)
        {
            var placedOutputs = machinesWithPriority.SelectMany(machine => machine.GetExternalPorts()
                .Where(port => port.Definition.Direction != PortDirection.Input).Select(port => (Port: port, Machine: machine)))
                .ToLookup(entry => (entry.Port.WorldCell, entry.Port.WorldFace, entry.Port.Definition.Id), entry => entry.Machine);
            var knownPieces = transportPieces?.ToArray() ?? catalog?.TransportPieces.Values.ToArray() ?? [];
            var occupied = layout.Routes.Values.SelectMany(route => route.Cells).ToLookup(segment => segment.Cell);
            var priorityPassages = passages.Where(passage => passage.Prioritized).ToLookup(passage => passage.MachineId);
            foreach (var route in layout.Routes.Values)
            {
                var tags = catalog?.Items.GetValueOrDefault(route.ItemId)?.Tags ?? TagSet.Empty;
                var net = new RouteNetRequest(route.NetId, route.ItemId, route.Channel, route.RequiredRatePerSecond,
                    route.SourcePort, route.TargetPort, route.CustomChannelId, tags);
                var source = route.SourcePort;
                var machine = placedOutputs[(source.WorldCell, source.WorldFace, source.Definition.Id)].FirstOrDefault();
                bool hasFixedRecipeOutput = machine?.AssignedRecipeIds.Any(recipeId =>
                    catalog is null || catalog.Recipes.GetValueOrDefault(recipeId)?.GetOutputPort(route.ItemId, tags) is not null) == true;
                var outputs = machine is null ? null : TransportTopology.OrderMachineOutputs(layout, machine, machine.GetExternalPorts()).Where(port =>
                    port.Definition.ChannelId == route.ChannelId && port.Definition.ItemFilter.Allows(route.ItemId, tags));
                bool ignoredPriority = outputs is not null && !hasFixedRecipeOutput &&
                    TransportTopology.FirstConnectedOutput(layout, outputs, net, knownPieces, cell => occupied[cell]) is { } selected &&
                    (selected.WorldCell, selected.WorldFace, selected.Definition.Id) != (source.WorldCell, source.WorldFace, source.Definition.Id);
                if (ignoredPriority || route.Cells.Any(segment => segment.Kind == TransportSegmentKind.MachineBypass && segment.PieceId is { } id &&
                    TransportTopology.UsesLowerPriorityPassage(layout, priorityPassages[id], segment, net, knownPieces, cell => occupied[cell])))
                    allIssues.Add(new ValidationIssue("MACHINE_OUTPUT_PRIORITY", ValidationSeverity.Error,
                        $"A rota '{route.NetId}' usa uma saída de máquina diferente da prioritária. Recalcule o layout."));
            }
        }

        var pieceLookupVal = (transportPieces ?? catalog?.TransportPieces.Values ?? Enumerable.Empty<TransportPieceDef>())
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var route in layout.Routes.Values)
        {
            if (route.IsDirectCoupling || route.Cells.Count == 0) continue;

            if (route.SourcePort.Definition.MaxDropSightHeight is int srcSight &&
                route.Cells[0].Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)
            {
                int idx = 0;
                while (idx < route.Cells.Count && route.Cells[idx].Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)
                    idx++;
                int receiverY = idx < route.Cells.Count ? route.Cells[idx].Cell.Y : route.TargetPort.WorldCell.Y;
                int dropHeight = route.SourcePort.ExternalNeighborCell.Y - receiverY;
                if (dropHeight > srcSight)
                    allIssues.Add(new ValidationIssue("OUTPUT_DROP_SIGHT_EXCEEDED", ValidationSeverity.Error,
                        $"A rota '{route.NetId}' cai {dropHeight} bloco(s) a partir de '{route.SourcePort.Definition.Id}', acima do limite de visão {srcSight}."));
            }

            for (int ci = 0; ci < route.Cells.Count - 1; ci++)
            {
                var seg = route.Cells[ci];
                if (!seg.OutputIndex.HasValue || seg.PieceId is null || !seg.PieceOrigin.HasValue || !seg.PieceHeading.HasValue)
                    continue;
                if (!pieceLookupVal.TryGetValue(seg.PieceId, out var tp) || tp.Connections is null)
                    continue;
                int outIdx = seg.OutputIndex.Value;
                if (outIdx < 0 || outIdx >= tp.Connections.Outputs.Count) continue;
                var outDef = tp.Connections.Outputs[outIdx];
                if (outDef.MaxDropSightHeight is not int outSight) continue;

                var nextSeg = route.Cells[ci + 1];
                if (nextSeg.Kind is not (TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)) continue;
                int idx = ci + 1;
                while (idx < route.Cells.Count && route.Cells[idx].Kind is TransportSegmentKind.FreefallDrop or TransportSegmentKind.BallisticArc)
                    idx++;
                var outWorldCell = seg.PieceOrigin.Value + TransportPieceDef.OrientOffset(outDef.Cell, seg.PieceHeading.Value);
                var outWorldFace = TransportPieceDef.OrientFace(outDef.Face, seg.PieceHeading.Value);
                int receiverY = idx < route.Cells.Count ? route.Cells[idx].Cell.Y : route.TargetPort.WorldCell.Y;
                int dropHeight = outWorldCell.Step(outWorldFace).Y - receiverY;
                if (dropHeight > outSight)
                    allIssues.Add(new ValidationIssue("OUTPUT_DROP_SIGHT_EXCEEDED", ValidationSeverity.Error,
                        $"A rota '{route.NetId}' cai {dropHeight} bloco(s) a partir da peça '{tp.DisplayName}', acima do limite de visão {outSight}."));
            }
        }
        if (transportPieces is not null)
        {
            var pieces = transportPieces.ToDictionary(piece => piece.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var route in layout.Routes.Values)
            {
                bool available = route.IsDirectCoupling
                    ? layout.Physics.AllowDirectCoupling
                    : route.Cells.Count > 0 && route.Cells.All(cell =>
                        cell.Kind == TransportSegmentKind.MachineBypass
                            || (cell.Kind == TransportSegmentKind.BallisticArc
                            ? layout.Ruleset.SupportsFreefall && layout.Physics.EnableBallisticArcs
                            : cell.Kind == TransportSegmentKind.FreefallDrop && cell.PieceId is null
                            ? layout.Ruleset.SupportsFreefall
                            : cell.PieceId is { } id && pieces.TryGetValue(id, out var piece) && piece.ChannelId == route.ChannelId
                                && ((cell.UnitsPerVolume ?? route.SourceUnitsPerVolume) == 1
                                    ? piece.SupportsRates(route.VolumeRate(cell), 0) : piece.SupportsRates(0, route.VolumeRate(cell)))));
                if (!available)
                    allIssues.Add(new ValidationIssue("TRANSPORT_NOT_REGISTERED", ValidationSeverity.Error,
                        $"A rota '{route.NetId}' usa uma conexão, peça ou vazão indisponível nas regras atuais. Recalcule o layout."));
            }
            if (layout.Routes.Values.Any(route => route.Package is not null || route.Cells.Any(cell => cell.UnitsPerVolume > 1)))
            {
                var physicalPieces = layout.Routes.Values
                    .SelectMany(route => route.Cells.Select(cell => (route, cell)))
                    .Where(use => use.cell.Kind != TransportSegmentKind.MachineBypass && use.cell.PieceId is not null && use.cell.PieceOrigin.HasValue)
                    .GroupBy(use => (use.cell.PieceId, use.cell.PieceOrigin, use.cell.PieceHeading));
                foreach (var group in physicalPieces)
                {
                    if (!pieces.TryGetValue(group.Key.PieceId!, out var piece)) continue;
                    var uses = group.DistinctBy(use => use.route.NetId).ToArray();
                    double packed = uses.Where(use => (use.cell.UnitsPerVolume ?? use.route.SourceUnitsPerVolume) > 1)
                        .Sum(use => use.route.VolumeRate(use.cell));
                    double loose = uses.Where(use => (use.cell.UnitsPerVolume ?? use.route.SourceUnitsPerVolume) == 1)
                        .Sum(use => use.route.VolumeRate(use.cell));
                    if (packed > 0 && !piece.SupportsRates(loose, packed))
                        allIssues.Add(new ValidationIssue("TRANSPORT_PACKAGE_CAP", ValidationSeverity.Error,
                            $"A peça '{piece.DisplayName}' em {group.Key.PieceOrigin} excede a vazão de volumes cadastrada."));
                }
            }
        }
        return new LayoutValidationReport(allIssues);
    }
}
