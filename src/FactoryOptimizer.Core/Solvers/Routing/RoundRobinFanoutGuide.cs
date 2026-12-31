using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Routing;

/// <summary>
/// Planejador determinístico (SRP) de árvores de divisão balanceadas para peças
/// <see cref="OutputDistribution.RoundRobin"/> de aridade <c>M &gt;= 2</c> (ex.: contêineres 1→2).
/// <para>
/// Quando o catálogo não possui divisores 1×1 genéricos, uma árvore de contêineres RoundRobin
/// exige que cada nível divida a vazão exatamente entre todas as <c>M</c> saídas conectadas.
/// Esta classe calcula:
/// 1) a partição de consumidores entre múltiplos produtores em potências exatas de <c>M</c>
///    (ex.: 11 consumidores em 4 produtores → 4 + 4 + 2 + 1; em 3 produtores → 8 + 2 + 1);
/// 2) a assinatura de ramos por profundidade (<c>BranchPath</c>) de cada net dentro de um grupo
///    <c>1 → M^d</c>, permitindo que o roteador A* construa árvores perfeitamente balanceadas;
/// 3) validações de navegabilidade de todas as saídas de um divisor recém-posicionado.
/// </para>
/// </summary>
internal static class RoundRobinFanoutGuide
{
    /// <summary>
    /// Plano de árvore RoundRobin associado a uma net específica pertencente a um grupo
    /// de fanout <c>1 → K</c> com <c>K = M^RequiredDepth</c>.
    /// </summary>
    internal sealed record NetSplitPlan(
        string GroupKey,
        int TargetCount,
        int Arity,
        int RequiredDepth,
        double GroupTotalRate,
        int NetIndexInGroup,
        int[] BranchDigits)
    {
        /// <summary>Chave estável do nó divisor na profundidade <paramref name="depth"/>.</summary>
        public string NodeKeyAt(int depth)
        {
            if (depth <= 0) return GroupKey;
            return $"{GroupKey}|d{depth}:{string.Join(",", BranchDigits.Take(depth))}";
        }

        /// <summary>Taxa total agregada que entra no divisor na profundidade <paramref name="depth"/>.</summary>
        public double BranchTotalRateAt(int depth)
        {
            double divisor = 1.0;
            for (int i = 0; i < depth; i++) divisor *= Arity;
            return GroupTotalRate / divisor;
        }

        /// <summary>
        /// Profundidade do maior prefixo comum de ramos entre esta net e uma net irmã do mesmo grupo
        /// (0 quando já divergem no divisor raiz; <c>k</c> quando compartilham os primeiros <c>k</c> divisores).
        /// </summary>
        public int CommonPrefixDepth(NetSplitPlan other)
        {
            int len = System.Math.Min(BranchDigits.Length, other.BranchDigits.Length);
            int d = 0;
            while (d < len && BranchDigits[d] == other.BranchDigits[d])
                d++;
            return d;
        }
    }

    /// <summary>
    /// Retorna a menor aridade <c>M &gt;= 2</c> entre peças <see cref="OutputDistribution.RoundRobin"/>
    /// do canal quando o catálogo não dispõe de junção/divisor 1×1 genérico; retorna 0 caso contrário.
    /// </summary>
    public static int DetectRequiredRoundRobinArity(IEnumerable<TransportPieceDef> catalogPieces, string channelId)
    {
        bool hasSingleCellSplitter = false;
        int minArity = int.MaxValue;

        foreach (var p in catalogPieces)
        {
            if (!string.Equals(p.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)) continue;
            if (p.IsSingleCellJunction && p.IsSplitter)
            {
                hasSingleCellSplitter = true;
                break;
            }
            if (p.Connections is { HasUniformEqualSplit: true } conn)
                minArity = System.Math.Min(minArity, conn.EffectiveBranchCount);
        }

        return !hasSingleCellSplitter && minArity < int.MaxValue ? minArity : 0;
    }

    /// <summary>
    /// Calcula a profundidade exata <c>d</c> tal que <c>arity^d == targetCount</c>,
    /// ou retorna 0 se <paramref name="targetCount"/> não for uma potência exata de <paramref name="arity"/>.
    /// </summary>
    public static int TryGetExactTreeDepth(int targetCount, int arity)
    {
        if (targetCount < 2 || arity < 2) return 0;
        int depth = 0;
        int value = targetCount;
        while (value > 1)
        {
            if (value % arity != 0) return 0;
            value /= arity;
            depth++;
        }
        return depth;
    }

    /// <summary>
    /// Verifica se existe ao menos uma peça RoundRobin no catálogo compatível com a aridade
    /// e capaz de sustentar a taxa do nó raiz (solta ou empilhada).
    /// </summary>
    public static bool TrySelectArityAndDepth(
        IReadOnlyList<TransportPieceDef> activePieces,
        int targetCount,
        double totalRate,
        out int arity,
        out int requiredDepth)
    {
        arity = 0;
        requiredDepth = 0;
        if (targetCount < 2 || activePieces.Any(p => p.IsSingleCellJunction && p.IsSplitter))
            return false;

        var candidateArities = activePieces
            .Where(p => p.Connections is { HasUniformEqualSplit: true } &&
                (p.SupportsRates(totalRate, 0) || (p.StackSize > 1 && p.SupportsRates(0, totalRate / p.StackSize))))
            .Select(p => p.Connections!.EffectiveBranchCount)
            .Distinct()
            .OrderByDescending(m => m)
            .ToArray();

        foreach (int m in candidateArities)
        {
            int depth = TryGetExactTreeDepth(targetCount, m);
            if (depth >= 1)
            {
                arity = m;
                requiredDepth = depth;
                return true;
            }
        }

        // Caso exista peça RoundRobin com saídas suficientes mas o fanout não seja potência exata,
        // mantém fallback de 1 nível apenas quando arity >= targetCount (compatibilidade com cenários legados).
        foreach (int m in candidateArities)
        {
            if (m >= targetCount)
            {
                arity = m;
                requiredDepth = 1;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Constrói o plano de ramificação por profundidade para cada net de um grupo de fanout
    /// ordenado espacialmente pelos destinos, garantindo que folhas vizinhas compartilhem subárvores.
    /// </summary>
    public static Dictionary<string, NetSplitPlan> BuildGroupPlans(
        string groupKey,
        IReadOnlyList<RouteNetRequest> groupNets,
        int arity,
        int requiredDepth,
        double totalRate)
    {
        // Ordena espacialmente ao longo do eixo de maior dispersão dos destinos para evitar cruzamento entre ramos.
        int spanX = groupNets.Max(n => n.TargetPort.WorldCell.X) - groupNets.Min(n => n.TargetPort.WorldCell.X);
        int spanZ = groupNets.Max(n => n.TargetPort.WorldCell.Z) - groupNets.Min(n => n.TargetPort.WorldCell.Z);
        bool sortByZ = spanZ > spanX;

        var ordered = (sortByZ
            ? groupNets.OrderBy(n => n.TargetPort.WorldCell.Z).ThenBy(n => n.TargetPort.WorldCell.X)
            : groupNets.OrderBy(n => n.TargetPort.WorldCell.X).ThenBy(n => n.TargetPort.WorldCell.Z))
            .ThenBy(n => n.TargetPort.WorldCell.Y)
            .ThenBy(n => n.NetId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var plans = new Dictionary<string, NetSplitPlan>(ordered.Count, StringComparer.OrdinalIgnoreCase);
        for (int idx = 0; idx < ordered.Count; idx++)
        {
            var digits = new int[requiredDepth];
            int rem = idx;
            for (int d = requiredDepth - 1; d >= 0; d--)
            {
                digits[d] = rem % arity;
                rem /= arity;
            }
            plans[ordered[idx].NetId] = new NetSplitPlan(
                groupKey, ordered.Count, arity, requiredDepth, totalRate, idx, digits);
        }

        return plans;
    }

    /// <summary>
    /// Retorna um identificador de dono (máquina ou âncora fixa) ocupando <paramref name="cell"/>,
    /// ou <c>null</c> se a célula não pertencer a nenhuma entidade sólida.
    /// </summary>
    internal static string? GetPortOwnerId(FactoryLayout layout, GridCoord3D cell)
    {
        var ids = layout.GetPlaceableIdsAt(cell);
        if (ids.Count > 0) return ids[0];
        foreach (var anc in layout.Space.FixedAnchors)
            if (anc.Bounds.Contains(cell))
                return "A:" + anc.InstanceId;
        return null;
    }

    /// <summary>
    /// Garante que TODAS as saídas de um divisor RoundRobin recém-posicionado tenham saída alcançável:
    /// saídas destinadas a outros ramos da árvore exigem célula vizinha navegável — ou, no nível folha,
    /// acoplamento direto a uma porta de entrada de uma máquina DISTINTA da máquina destino ativa
    /// (evitando que ambas as saídas do mesmo divisor se conectem à mesma máquina); quando a esteira
    /// mais estreita do canal tem largura >= 2 e duas saídas são adjacentes, exige também faixa lateral
    /// livre para as saídas que precisam acoplar esteiras.
    /// </summary>
    public static bool AllOutputsHaveReachableExit(
        FactoryLayout layout,
        TransportPieceDef piece,
        GridCoord3D origin,
        Direction3D heading,
        Func<GridCoord3D, bool> isNavigable,
        IReadOnlyDictionary<(GridCoord3D Cell, Direction3D Face), WorldPort[]> portLookup,
        int? activeOutputIndex = null,
        bool allowDirectTargetOnActiveOutput = false,
        int minBeltWidth = 1,
        string? activeTargetOwnerId = null)
    {
        if (piece.Connections is not { Outputs.Count: >= 2 } conn)
            return true;

        var neighbors = new GridCoord3D[conn.Outputs.Count];
        var faces = new Direction3D[conn.Outputs.Count];
        var sights = new int?[conn.Outputs.Count];
        var reachable = new bool[conn.Outputs.Count];
        bool ruleNeedsBelt = FactoryRuleEvaluator.RequiresBeltInput(layout, piece.Id, heading, piece.Tags);

        for (int oi = 0; oi < conn.Outputs.Count; oi++)
        {
            var o = conn.Outputs[oi];
            var outCell = origin + TransportPieceDef.OrientOffset(o.ExitCell, heading);
            var outFace = TransportPieceDef.OrientFace(o.Face, heading);
            var neighbor = outCell.Step(outFace);
            neighbors[oi] = neighbor;
            faces[oi] = outFace;
            sights[oi] = o.MaxDropSightHeight;
            bool needsBelt = ruleNeedsBelt && !o.BypassBeltInputRequirement;

            if (!layout.Space.Contains(neighbor))
            {
                reachable[oi] = false;
                continue;
            }
            if (isNavigable(neighbor))
            {
                reachable[oi] = true;
                continue;
            }
            if (allowDirectTargetOnActiveOutput &&
                portLookup.TryGetValue((neighbor, outFace.Opposite()), out var ports) &&
                ports.Any(p => p.Definition.Direction != PortDirection.Output && (!needsBelt || p.Definition.IsBeltInput)))
            {
                if (activeOutputIndex == oi)
                {
                    reachable[oi] = true;
                    continue;
                }
                // No nível folha, permite que outra saída do divisor acople diretamente em uma
                // máquina/âncora destino DISTINTA (ex.: 2 destinos lado a lado sem esteira intermediária),
                // mas rejeita quando ambas as saídas apontam para a MESMA máquina destino.
                string? siblingOwner = GetPortOwnerId(layout, neighbor);
                if (siblingOwner is not null &&
                    (activeTargetOwnerId is null || !string.Equals(siblingOwner, activeTargetOwnerId, StringComparison.OrdinalIgnoreCase)))
                {
                    reachable[oi] = true;
                    continue;
                }
            }
            reachable[oi] = false;
        }

        if (conn.Distribution == OutputDistribution.RoundRobinByFace)
        {
            var ordered = TransportTopology.OrderTransportOutputs(layout, piece, heading).ToArray();
            foreach (var faceGroup in ordered.GroupBy(idx => conn.Outputs[idx].Face))
            {
                if (!faceGroup.Any(idx => reachable[idx]))
                    return false;
            }
            return true;
        }

        for (int oi = 0; oi < reachable.Length; oi++)
            if (!reachable[oi])
                return false;

        // Quando todas as esteiras têm largura >= 2 e duas saídas adjacentes apontam para a mesma face,
        // cada saída que sai para célula livre (esteira) precisa de uma célula externa livre (no mesmo Y
        // ou em queda permitida) para acoplar esteira de largura >= 2 sem aprisionar a saída irmã.
        if (minBeltWidth >= 2 && conn.Outputs.Count == 2 && faces[0] == faces[1])
        {
            var delta = neighbors[1] - neighbors[0];
            if (System.Math.Abs(delta.X) + System.Math.Abs(delta.Y) + System.Math.Abs(delta.Z) == 1)
            {
                bool HasWideExit(int idx, GridCoord3D outerDelta)
                {
                    if (!isNavigable(neighbors[idx]))
                        return true; // já validado acima como acoplamento direto válido a uma porta destino

                    var nb = neighbors[idx];
                    // Opção 1: célula lateral externa no mesmo andar Y está livre (esteira 2xN sai no mesmo Y)
                    if (isNavigable(nb + outerDelta))
                        return true;
                    // Opção 2: pode cair 1..sight blocos para o andar inferior onde há célula lateral livre
                    if (layout.Ruleset.SupportsFreefall && sights[idx] is int sh && sh > 0 && faces[idx] != Direction3D.Up)
                    {
                        for (int dy = 1; dy <= sh; dy++)
                        {
                            var below = new GridCoord3D(nb.X, nb.Y - dy, nb.Z);
                            if (!isNavigable(below)) break;
                            if (isNavigable(below + outerDelta))
                                return true;
                        }
                    }
                    return false;
                }

                var negDelta = new GridCoord3D(-delta.X, -delta.Y, -delta.Z);
                if (!HasWideExit(0, negDelta) || !HasWideExit(1, delta))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Particiona <paramref name="consumerCount"/> consumidores entre <paramref name="producerCount"/> produtores
    /// usando exclusivamente tamanhos que sejam potências exatas de <paramref name="arity"/> (ex.: 1, 2, 4, 8),
    /// respeitando um limite máximo opcional por grupo (<paramref name="maxGroupSize"/>).
    /// Retorna <c>null</c> se não existir partição exata com os produtores disponíveis.
    /// </summary>
    public static int[]? PartitionConsumersIntoPowerOfArityGroups(
        int producerCount,
        int consumerCount,
        int arity,
        int maxGroupSize = int.MaxValue)
    {
        if (producerCount <= 0 || consumerCount < producerCount || arity < 2)
            return null;

        // Gera todas as potências de arity <= min(consumerCount, maxGroupSize) em ordem decrescente.
        var powers = new List<int>();
        long p = 1;
        while (p <= consumerCount && p <= maxGroupSize)
        {
            powers.Add((int)p);
            p *= arity;
        }
        powers.Reverse();

        // Programação dinâmica simples / backtracking exato (tamanhos pequenos: P <= 32, C <= 128)
        // preferindo grupos mais equilibrados (menor variância entre produtores) para facilitar roteamento.
        var result = new int[producerCount];
        bool Solve(int slot, int remaining, int minPowerIdx)
        {
            if (slot == producerCount)
                return remaining == 0;

            int slotsLeft = producerCount - slot;
            if (remaining < slotsLeft) return false;
            long maxPossible = (long)slotsLeft * powers[minPowerIdx];
            if (remaining > maxPossible) return false;

            // Tenta a potência mais próxima da média restante primeiro (equilibra árvores, ex.: 4+4+2+1 em vez de 8+1+1+1).
            double ideal = (double)remaining / slotsLeft;
            var candidateIndices = Enumerable.Range(minPowerIdx, powers.Count - minPowerIdx)
                .OrderBy(i => System.Math.Abs(powers[i] - ideal))
                .ThenBy(i => i);

            foreach (int pi in candidateIndices)
            {
                int val = powers[pi];
                if (val > remaining) continue;
                result[slot] = val;
                if (Solve(slot + 1, remaining - val, pi))
                    return true;
            }
            return false;
        }

        return Solve(0, consumerCount, 0) ? result : null;
    }

    /// <summary>
    /// Retorna a quantidade mínima de produtores necessária para particionar <paramref name="consumerCount"/>
    /// consumidores em grupos que sejam potências exatas de <paramref name="arity"/>, limitados por
    /// <paramref name="maxGroupSize"/>.
    /// </summary>
    public static int ComputeMinimumPowerGroups(int consumerCount, int arity, int maxGroupSize = 8)
    {
        if (consumerCount <= 1 || arity < 2) return System.Math.Max(1, consumerCount);
        int cap = 1;
        while ((long)cap * arity <= maxGroupSize) cap *= arity;

        int groups = 0;
        int rem = consumerCount;
        while (rem > 0)
        {
            int take = cap;
            while (take > rem) take /= arity;
            rem -= take;
            groups++;
        }
        return groups;
    }
}
