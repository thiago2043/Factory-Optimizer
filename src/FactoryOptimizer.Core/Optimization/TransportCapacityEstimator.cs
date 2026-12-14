using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Optimization;

/// <summary>
/// Estima a vazão física máxima efetiva (em ciclos/s) de uma dupla (receita, máquina)
/// respeitando o teto em volumes/s das portas e das peças de transporte cadastradas,
/// incluindo pilhas variáveis (StackSize 1..N), embalagens e PreserveStacks.
/// </summary>
internal static class TransportCapacityEstimator
{
    public static double EstimateEffectiveMaxCyclesPerSecond(
        FactoryCatalog catalog,
        RecipeDef recipe,
        MachineDef machine,
        double globalSpeedBonus = 1.0,
        double solidBeltRateCap = double.PositiveInfinity)
    {
        double baseCycles = recipe.CyclesPerSecond(machine, globalSpeedBonus);
        if (catalog.TransportPieces.Count == 0)
            return baseCycles;

        double maxCycles = baseCycles;

        // Em receitas PreserveStacks de 1 entrada, um volume empilhado de S unidades executa (S / inQty) ciclos
        // e produz 1 único volume agrupado na saída (sem multiplicar a ocupação da esteira por outQty).
        int maxSolidStack = catalog.TransportPieces.Values
            .Where(p => p.ChannelId == "solid" && !p.IsJunctionOnly)
            .Select(p => p.StackSize)
            .DefaultIfEmpty(1)
            .Max();
        bool groupedPass = recipe.PreserveStacks && recipe.Inputs.Count == 1;
        double groupedInputQty = groupedPass ? recipe.Inputs.Values.First() : 0.0;

        // 1. Limite imposto pelas saídas da máquina + peças de transporte
        if (recipe.Outputs.Count > 0)
        {
            if (machine.OutputPriority.Count > 0)
            {
                double lineCap = ComputeBestSingleOutputLineRate(catalog, machine, solidBeltRateCap, groupedPass && maxSolidStack > 1);
                if (double.IsFinite(lineCap))
                {
                    double volPerCycle = groupedPass && maxSolidStack > 1
                        ? groupedInputQty / maxSolidStack
                        : recipe.Outputs.Sum(kv => kv.Value);
                    if (volPerCycle > 1e-9)
                        maxCycles = System.Math.Min(maxCycles, lineCap / volPerCycle);
                }
            }
            else
            {
                foreach (var (outToken, outQty) in recipe.Outputs)
                {
                    if (outQty <= 1e-9) continue;
                    string channelId = ResolveChannelId(catalog, outToken);
                    bool usesPacked = channelId == "solid" && maxSolidStack > 1;
                    double lineCap = GetChannelMaxLineVolumeRate(catalog, channelId, solidBeltRateCap, usesPacked);
                    if (!double.IsFinite(lineCap)) continue;

                    var outPorts = machine.Ports
                        .Where(p => p.Direction != PortDirection.Input && p.ChannelId == channelId)
                        .ToList();
                    if (outPorts.Count == 0) continue;

                    double totalOutCap = outPorts.Sum(p => System.Math.Min(p.MaxRatePerSecond, lineCap));
                    double volPerCycle = usesPacked ? ((groupedPass ? groupedInputQty : outQty) / maxSolidStack) : outQty;
                    if (volPerCycle > 1e-9 && double.IsFinite(totalOutCap))
                        maxCycles = System.Math.Min(maxCycles, totalOutCap / volPerCycle);
                }
            }
        }

        // 2. Limite imposto pelas entradas da máquina (quando não há portas paralelas suficientes)
        foreach (var (inToken, inQty) in recipe.Inputs)
        {
            if (inQty <= 1e-9) continue;
            string channelId = ResolveChannelId(catalog, inToken);
            bool usesPacked = channelId == "solid" && maxSolidStack > 1;
            double lineCap = GetChannelMaxLineVolumeRate(catalog, channelId, solidBeltRateCap, usesPacked);
            if (!double.IsFinite(lineCap)) continue;

            var inPorts = machine.Ports
                .Where(p => p.Direction != PortDirection.Output && !machine.IsBypassInput(p.Id) && p.ChannelId == channelId)
                .ToList();
            if (inPorts.Count == 0) continue;

            double totalInCap = inPorts.Sum(p => System.Math.Min(p.MaxRatePerSecond, lineCap));
            double volPerCycle = usesPacked ? (inQty / maxSolidStack) : inQty;
            if (volPerCycle > 1e-9 && double.IsFinite(totalInCap))
                maxCycles = System.Math.Min(maxCycles, totalInCap / volPerCycle);
        }

        return System.Math.Max(1e-6, maxCycles);
    }

    public static double ComputeBestSingleOutputLineRate(
        FactoryCatalog catalog,
        MachineDef machine,
        double solidBeltRateCap = double.PositiveInfinity,
        bool packed = false)
    {
        var outPorts = machine.Ports.Where(p => p.Direction != PortDirection.Input).ToList();
        if (outPorts.Count == 0) return double.PositiveInfinity;

        double maxLine = 0.0;
        foreach (var p in outPorts)
        {
            double chCap = GetChannelMaxLineVolumeRate(catalog, p.ChannelId, solidBeltRateCap, packed);
            double eff = System.Math.Min(p.MaxRatePerSecond, chCap);
            if (eff > maxLine) maxLine = eff;
        }
        return maxLine > 0 ? maxLine : double.PositiveInfinity;
    }

    public static double GetChannelMaxLineVolumeRate(
        FactoryCatalog catalog,
        string channelId,
        double solidBeltRateCap = double.PositiveInfinity,
        bool packed = false)
    {
        var pieces = catalog.TransportPieces.Values
            .Where(p => p.ChannelId == channelId && !p.IsJunctionOnly)
            .ToList();

        double pieceCap = pieces.Count > 0
            ? pieces.Max(p => packed
                ? System.Math.Min(p.MaxRatePerSecond, p.MaxPackedRatePerSecond ?? double.PositiveInfinity)
                : p.MaxRatePerSecond)
            : double.PositiveInfinity;

        return string.Equals(channelId, "solid", StringComparison.OrdinalIgnoreCase)
            ? System.Math.Min(pieceCap, solidBeltRateCap)
            : pieceCap;
    }

    private static string ResolveChannelId(FactoryCatalog catalog, string token)
    {
        if (catalog.Items.TryGetValue(token, out var item))
            return item.ChannelId;
        if (TagSet.IsReferenceSelector(token))
        {
            var first = catalog.FindItemsMatchingReference(token).FirstOrDefault();
            if (first is not null) return first.ChannelId;
        }
        return "solid";
    }
}