namespace FactoryOptimizer.Core.Domain;

/// <summary>
/// Define o tipo fÃ­sico de transporte/canal.
/// O roteador 3D usa esse canal para impedir conexÃµes invÃ¡lidas (ex.: tubo de lÃ­quido em esteira de sÃ³lidos).
/// </summary>
public enum FlowChannel
{
    Solid  = 0,
    Fluid  = 1,
    Gas    = 2,
    Energy = 3,
    Signal = 4
}

/// <summary>Sentido de fluxo de uma porta fÃ­sica.</summary>
public enum PortDirection
{
    Input         = 0,
    Output        = 1,
    Bidirectional = 2
}