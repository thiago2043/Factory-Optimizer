namespace FactoryOptimizer.Core.Domain;

/// <summary>Quantidade de instâncias de um tipo que precisam entregar produtos de uma receita.</summary>
public sealed record ActiveMachineMinimum
{
    public string MachineId { get; }
    public int Count { get; }

    public ActiveMachineMinimum(string machineId, int count)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        MachineId = TagSet.NormalizeId(machineId);
        Count = count;
    }
}
