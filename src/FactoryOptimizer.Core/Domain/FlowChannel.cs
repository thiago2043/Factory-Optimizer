namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Define o tipo físico de transporte/canal.
/// O roteador 3D usa esse canal para impedir conexões inválidas (ex.: tubo de líquido em esteira de sólidos).
/// </summary>
public enum FlowChannel
{
    Solid  = 0,
    Fluid  = 1,
    Gas    = 2,
    Energy = 3,
    Signal = 4
}

/// <summary>Sentido de fluxo de uma porta física.</summary>
public enum PortDirection
{
    Input         = 0,
    Output        = 1,
    Bidirectional = 2
}