using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Solvers.Routing;

/// <summary>
/// Contrato (Strategy) para a Camada 3 do otimizador: roteamento físico 2D/3D sem colisões.
/// </summary>
public interface IRoutingSolver
{
    RoutingResult RouteAll(
        FactoryLayout layout,
        IReadOnlyList<RouteNetRequest> nets,
        RoutingOptions? options = null);
}