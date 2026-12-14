using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Solvers.Placement;

/// <summary>Resultado da fatoração de uma fábrica em módulos repetíveis idênticos.</summary>
public sealed record ModuleDecomposition(
    int UnitCount,
    IReadOnlyList<RecipeAllocation> UnitAllocations);

/// <summary>Contrato (Strategy) para decompor um plano de produção em blocos repetíveis.</summary>
public interface IModuleDecomposer
{
    ModuleDecomposition Decompose(ProductionPlan plan);
}

/// <summary>
/// Calcula o MDC (Maior Divisor Comum) das máquinas arredondadas do plano.
/// Exemplo: 6 Mineradoras + 6 Fornalhas + 3 Montadoras -> 3 módulos idênticos de (2 + 2 + 1).
/// Reduz drasticamente a dimensão do problema de posicionamento sem bruteforce.
/// </summary>
public sealed class RatioModuleDecomposer : IModuleDecomposer
{
    public ModuleDecomposition Decompose(ProductionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Allocations.Count == 0)
            return new ModuleDecomposition(1, Array.Empty<RecipeAllocation>());

        int gcd = 0;
        foreach (var alloc in plan.Allocations)
        {
            if (alloc.RoundedMachines <= 0) continue;
            gcd = gcd == 0 ? alloc.RoundedMachines : ComputeGcd(gcd, alloc.RoundedMachines);
        }

        if (gcd <= 1)
            return new ModuleDecomposition(1, plan.Allocations);

        var unitAllocations = new List<RecipeAllocation>(plan.Allocations.Count);
        foreach (var alloc in plan.Allocations)
        {
            double inv = 1.0 / gcd;
            unitAllocations.Add(new RecipeAllocation(
                alloc.RecipeId,
                alloc.MachineId,
                alloc.ExactMachines * inv,
                alloc.RoundedMachines / gcd,
                alloc.CyclesPerSecond * inv,
                alloc.PowerUsage * inv,
                alloc.ExactFootprintArea * inv,
                alloc.InputRates.ToDictionary(kv => kv.Key, kv => kv.Value * inv, StringComparer.OrdinalIgnoreCase),
                alloc.OutputRates.ToDictionary(kv => kv.Key, kv => kv.Value * inv, StringComparer.OrdinalIgnoreCase)));
        }

        return new ModuleDecomposition(gcd, unitAllocations);
    }

    private static int ComputeGcd(int a, int b)
    {
        a = System.Math.Abs(a);
        b = System.Math.Abs(b);
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return a;
    }
}