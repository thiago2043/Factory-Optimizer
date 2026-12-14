using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;

namespace FactoryOptimizer.Core.Solvers.Placement;

public sealed record PlacementOptions
{
    public bool AllowDirectCoupling { get; init; } = true;
    public int CorridorSpacing { get; init; } = 1;
    public double WirelengthWeight { get; init; } = 2.5;
    public double CompactnessWeight { get; init; } = 1.0;
    public double HeightWeight { get; init; } = 2.0;
    public double BlockedPortPenalty { get; init; } = 1000.0;
    public double DirectCouplingBonus { get; init; } = 6.0;
    public int AnnealingSteps { get; init; } = 250;
    public double InitialTemperature { get; init; } = 18.0;
    public double FinalTemperature { get; init; } = 0.25;
    public int RandomSeed { get; init; } = 42;

    /// <summary>Quando ativo, fatora fábricas múltiplas em 1 módulo compacto e replica em grade 2D/3D.</summary>
    public bool UseRepeatableModules { get; init; } = true;
    public PhysicsConfig? Physics { get; init; }
    internal bool UseShallowSourceDeck { get; init; }
}

public sealed record UnplacedMachineEntry(string RecipeId, string MachineId, string Reason);

public sealed class PlacementResult
{
    public FactoryLayout Layout { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> InstancesByRecipe { get; }
    public IReadOnlyList<UnplacedMachineEntry> UnplacedMachines { get; }

    public bool AllPlaced => UnplacedMachines.Count == 0;
    public double InitialCost { get; }
    public double FinalCost { get; }
    public int RefinementIterations { get; }
    public int ModuleTileCount { get; }
    public BoundingBox3D? ModuleUnitBounds { get; }
    public BoundingBox3D? UsedBounds => Layout.ComputeUsedBoundingBox();

    public PlacementResult(
        FactoryLayout layout,
        IReadOnlyDictionary<string, IReadOnlyList<MachineInstance>> instancesByRecipe,
        IReadOnlyList<UnplacedMachineEntry> unplacedMachines,
        double initialCost,
        double finalCost,
        int refinementIterations,
        int moduleTileCount = 1,
        BoundingBox3D? moduleUnitBounds = null)
    {
        Layout = layout;
        InstancesByRecipe = instancesByRecipe;
        UnplacedMachines = unplacedMachines;
        InitialCost = initialCost;
        FinalCost = finalCost;
        RefinementIterations = refinementIterations;
        ModuleTileCount = moduleTileCount;
        ModuleUnitBounds = moduleUnitBounds;
    }
}
