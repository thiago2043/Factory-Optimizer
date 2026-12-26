using FactoryOptimizer.Core.Domain;

namespace FactoryOptimizer.Core.Solvers.Production;

/// <summary>
/// Contrato (Strategy) para a Camada 1 do otimizador: cálculo exato de razões e receitas.
/// </summary>
public interface IProductionSolver
{
    ProductionPlan Solve(FactoryCatalog catalog, ProductionRequest request);
}