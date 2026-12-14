namespace FactoryOptimizer.Core.Solvers.Math;

/// <summary>Sentido da funÃ§Ã£o objetivo de um Programa Linear.</summary>
public enum OptimizationSense
{
    Minimize = 0,
    Maximize = 1
}

/// <summary>Tipo de restriÃ§Ã£o linear: <=, == ou >=.</summary>
public enum ConstraintSense
{
    LessOrEqual    = 0,
    Equal          = 1,
    GreaterOrEqual = 2
}

/// <summary>Estado matemÃ¡tico retornado pelo solver LP.</summary>
public enum SimplexStatus
{
    Optimal               = 0,
    Infeasible            = 1,
    Unbounded             = 2,
    IterationLimitReached = 3
}

/// <summary>Representa uma restriÃ§Ã£o linear do tipo: sum(coef_j * x_j) [<=, ==, >=] RightHandSide.</summary>
public sealed class LinearConstraint
{
    private readonly Dictionary<int, double> _coefficients;

    public string Name { get; }
    public ConstraintSense Sense { get; }
    public double RightHandSide { get; }
    public IReadOnlyDictionary<int, double> Coefficients => _coefficients;

    public LinearConstraint(string name, IReadOnlyDictionary<int, double> coefficients, ConstraintSense sense, double rightHandSide)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(coefficients);
        if (!double.IsFinite(rightHandSide))
            throw new ArgumentOutOfRangeException(nameof(rightHandSide), "O termo independente deve ser finito.");

        Name = name;
        Sense = sense;
        RightHandSide = rightHandSide;
        _coefficients = new Dictionary<int, double>(coefficients.Count);

        foreach (var (varIndex, coef) in coefficients)
        {
            if (System.Math.Abs(coef) > 1e-15)
                _coefficients[varIndex] = coef;
        }
    }
}

/// <summary>
/// Modelo orientado a objetos de um Programa Linear padrÃ£o (com variÃ¡veis x_j >= 0).
/// Encapsula variÃ¡veis, funÃ§Ã£o objetivo e restriÃ§Ãµes de forma limpa e tipada.
/// </summary>
public sealed class LinearProgram
{
    private readonly List<string> _variableNames = new();
    private readonly List<double> _objectiveCoefficients = new();
    private readonly List<LinearConstraint> _constraints = new();

    public OptimizationSense Sense { get; }
    public int VariableCount => _variableNames.Count;
    public IReadOnlyList<string> VariableNames => _variableNames;
    public IReadOnlyList<double> ObjectiveCoefficients => _objectiveCoefficients;
    public IReadOnlyList<LinearConstraint> Constraints => _constraints;

    public LinearProgram(OptimizationSense sense = OptimizationSense.Minimize)
    {
        Sense = sense;
    }

    /// <summary>Adiciona uma variÃ¡vel contÃ­nua nÃ£o-negativa (x >= 0) e retorna seu Ã­ndice.</summary>
    public int AddVariable(string name, double objectiveCoefficient = 0.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!double.IsFinite(objectiveCoefficient))
            throw new ArgumentOutOfRangeException(nameof(objectiveCoefficient));

        int index = _variableNames.Count;
        _variableNames.Add(name);
        _objectiveCoefficients.Add(objectiveCoefficient);
        return index;
    }

    /// <summary>Adiciona uma restriÃ§Ã£o linear validando os Ã­ndices de variÃ¡veis.</summary>
    public void AddConstraint(string name, IReadOnlyDictionary<int, double> coefficients, ConstraintSense sense, double rightHandSide)
    {
        foreach (var varIndex in coefficients.Keys)
        {
            if (varIndex < 0 || varIndex >= _variableNames.Count)
                throw new ArgumentOutOfRangeException(nameof(coefficients), $"Ãndice de variÃ¡vel invÃ¡lido: {varIndex}.");
        }

        _constraints.Add(new LinearConstraint(name, coefficients, sense, rightHandSide));
    }
}

/// <summary>Resultado imutÃ¡vel retornado por um solver de ProgramaÃ§Ã£o Linear.</summary>
public sealed class SimplexResult
{
    public SimplexStatus Status { get; }
    public double ObjectiveValue { get; }
    public IReadOnlyList<double> VariableValues { get; }
    public int Iterations { get; }

    public SimplexResult(SimplexStatus status, double objectiveValue, IReadOnlyList<double> variableValues, int iterations)
    {
        Status = status;
        ObjectiveValue = objectiveValue;
        VariableValues = variableValues;
        Iterations = iterations;
    }
}

/// <summary>
/// Contrato (PadrÃ£o Strategy) para qualquer solver de ProgramaÃ§Ã£o Linear.
/// Permite trocar facilmente o Simplex em C# por um solver externo no futuro sem alterar o domÃ­nio.
/// </summary>
public interface ILinearProgramSolver
{
    SimplexResult Solve(LinearProgram program, int maxIterations = 25_000);
}