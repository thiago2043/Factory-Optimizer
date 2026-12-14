namespace FactoryOptimizer.Core.Solvers.Math;

/// <summary>
/// ImplementaÃ§Ã£o em C# puro do mÃ©todo Simplex de Duas Fases.
/// - Fase 1: encontra uma soluÃ§Ã£o bÃ¡sica viÃ¡vel (ou prova inviabilidade).
/// - Fase 2: encontra o Ã³timo global exato (ou prova ilimitabilidade).
/// - Anti-ciclagem: usa Dantzig para velocidade e alterna automaticamente para Regra de Bland
///   caso detecte pivÃ´s degenerados consecutivos.
/// </summary>
public sealed class TwoPhaseSimplexSolver : ILinearProgramSolver
{
    private const double PivotEps = 1e-9;
    private const double ReducedCostEps = 1e-8;
    private const double FeasibilityEps = 1e-6;
    private const int DegeneracyThresholdForBland = 8;

    public SimplexResult Solve(LinearProgram program, int maxIterations = 25_000)
    {
        ArgumentNullException.ThrowIfNull(program);

        int n = program.VariableCount;
        int m = program.Constraints.Count;

        if (n == 0)
            return new SimplexResult(SimplexStatus.Optimal, 0.0, Array.Empty<double>(), 0);

        // Se nÃ£o hÃ¡ restriÃ§Ãµes, resolve diretamente pelos sinais do objetivo
        if (m == 0)
            return SolveUnconstrained(program);

        // 1. Contagem de variÃ¡veis auxiliares (folgas/excesso + artificiais) apÃ³s garantir RHS >= 0
        var normalizedRows = new List<(Dictionary<int, double> Coefs, ConstraintSense Sense, double Rhs)>(m);
        int slackCount = 0;
        int artificialCount = 0;

        foreach (var constraint in program.Constraints)
        {
            double rhs = constraint.RightHandSide;
            var sense = constraint.Sense;
            var coefs = new Dictionary<int, double>(constraint.Coefficients.Count);

            if (rhs < 0.0)
            {
                // Multiplica a linha por -1 para garantir RHS >= 0 (inverte o sentido da desigualdade)
                rhs = -rhs;
                sense = sense switch
                {
                    ConstraintSense.LessOrEqual => ConstraintSense.GreaterOrEqual,
                    ConstraintSense.GreaterOrEqual => ConstraintSense.LessOrEqual,
                    _ => ConstraintSense.Equal
                };
                foreach (var (idx, val) in constraint.Coefficients)
                    coefs[idx] = -val;
            }
            else
            {
                foreach (var (idx, val) in constraint.Coefficients)
                    coefs[idx] = val;
            }

            if (sense == ConstraintSense.LessOrEqual)
            {
                slackCount++;
            }
            else if (sense == ConstraintSense.GreaterOrEqual)
            {
                slackCount++;      // variÃ¡vel de excesso (-s)
                artificialCount++; // variÃ¡vel artificial (+a)
            }
            else // Equal
            {
                artificialCount++; // variÃ¡vel artificial (+a)
            }

            normalizedRows.Add((coefs, sense, rhs));
        }

        int totalVars = n + slackCount + artificialCount;
        int artificialStart = n + slackCount;
        int rhsCol = totalVars;

        // Tableau: linhas 0..m-1 sÃ£o restriÃ§Ãµes; linha m Ã© a linha de custos reduzidos (objetivo)
        // ConvenÃ§Ã£o: z = -tableau[m, rhsCol] + sum(tableau[m, j] * x_j).
        // Em minimizaÃ§Ã£o, entra variÃ¡vel com tableau[m, j] < -ReducedCostEps.
        var tableau = new double[m + 1, totalVars + 1];
        var basis = new int[m];

        int nextSlack = n;
        int nextArtificial = artificialStart;

        for (int row = 0; row < m; row++)
        {
            var (coefs, sense, rhs) = normalizedRows[row];
            foreach (var (col, val) in coefs)
                tableau[row, col] = val;

            tableau[row, rhsCol] = rhs;

            if (sense == ConstraintSense.LessOrEqual)
            {
                int s = nextSlack++;
                tableau[row, s] = 1.0;
                basis[row] = s;
            }
            else if (sense == ConstraintSense.GreaterOrEqual)
            {
                int s = nextSlack++;
                int a = nextArtificial++;
                tableau[row, s] = -1.0;
                tableau[row, a] = 1.0;
                basis[row] = a;
            }
            else // Equal
            {
                int a = nextArtificial++;
                tableau[row, a] = 1.0;
                basis[row] = a;
            }
        }

        int totalIterations = 0;

        // ======================================================================
        // FASE 1: Minimizar a soma das variÃ¡veis artificiais (se houver alguma)
        // ======================================================================
        if (artificialCount > 0)
        {
            // Inicializa objetivo da Fase 1: c_a = 1 para artificiais, 0 para o restante
            for (int col = artificialStart; col < totalVars; col++)
                tableau[m, col] = 1.0;

            // Zera custos reduzidos das variÃ¡veis artificiais jÃ¡ presentes na base
            for (int row = 0; row < m; row++)
            {
                if (basis[row] >= artificialStart)
                {
                    for (int col = 0; col <= rhsCol; col++)
                        tableau[m, col] -= tableau[row, col];
                }
            }

            var phase1Status = RunSimplexLoop(
                tableau, basis, m, totalVars,
                allowedColumnsLimit: totalVars,
                maxIterations: maxIterations,
                ref totalIterations);

            if (phase1Status == SimplexStatus.IterationLimitReached)
                return new SimplexResult(SimplexStatus.IterationLimitReached, double.NaN, new double[n], totalIterations);

            double phase1Value = -tableau[m, rhsCol];
            if (phase1Value > FeasibilityEps)
                return new SimplexResult(SimplexStatus.Infeasible, double.NaN, new double[n], totalIterations);

            // Remove variÃ¡veis artificiais degeneradas (com valor 0) que ainda estejam na base
            for (int row = 0; row < m; row++)
            {
                if (basis[row] >= artificialStart)
                {
                    int pivotCol = -1;
                    double bestAbs = PivotEps;
                    for (int col = 0; col < artificialStart; col++)
                    {
                        double absVal = System.Math.Abs(tableau[row, col]);
                        if (absVal > bestAbs)
                        {
                            bestAbs = absVal;
                            pivotCol = col;
                        }
                    }

                    if (pivotCol >= 0)
                    {
                        Pivot(tableau, basis, m, totalVars, row, pivotCol);
                    }
                    // Se todos os coeficientes nÃ£o-artificiais na linha sÃ£o 0, a linha Ã© redundante (0=0)
                    // e nunca serÃ¡ selecionada na Fase 2.
                }
            }
        }

        // ======================================================================
        // FASE 2: Otimizar a funÃ§Ã£o objetivo real sobre variÃ¡veis nÃ£o-artificiais
        // ======================================================================
        for (int col = 0; col <= rhsCol; col++)
            tableau[m, col] = 0.0;

        // Internamente sempre minimizamos; se o programa for Maximize, negamos c
        double senseSign = program.Sense == OptimizationSense.Maximize ? -1.0 : 1.0;
        for (int col = 0; col < n; col++)
            tableau[m, col] = senseSign * program.ObjectiveCoefficients[col];

        // Elimina variÃ¡veis bÃ¡sicas da linha objetivo para restaurar forma canÃ´nica
        for (int row = 0; row < m; row++)
        {
            int basicCol = basis[row];
            if (basicCol >= artificialStart)
                continue;

            double coef = tableau[m, basicCol];
            if (System.Math.Abs(coef) > 1e-12)
            {
                for (int col = 0; col <= rhsCol; col++)
                    tableau[m, col] -= coef * tableau[row, col];
                tableau[m, basicCol] = 0.0;
            }
        }

        var phase2Status = RunSimplexLoop(
            tableau, basis, m, totalVars,
            allowedColumnsLimit: artificialStart, // impede artificiais de reentrarem
            maxIterations: maxIterations,
            ref totalIterations);

        if (phase2Status != SimplexStatus.Optimal)
            return new SimplexResult(phase2Status, double.NaN, new double[n], totalIterations);

        // Extrai valores primais das variÃ¡veis de decisÃ£o originais (0..n-1)
        var solution = new double[n];
        for (int row = 0; row < m; row++)
        {
            int col = basis[row];
            if (col < n)
            {
                double val = tableau[row, rhsCol];
                solution[col] = val < 1e-11 ? 0.0 : val;
            }
        }

        // Calcula o valor objetivo exato diretamente na funÃ§Ã£o original (evita drift numÃ©rico)
        double exactObjective = 0.0;
        for (int col = 0; col < n; col++)
            exactObjective += program.ObjectiveCoefficients[col] * solution[col];

        return new SimplexResult(SimplexStatus.Optimal, exactObjective, solution, totalIterations);
    }

    private static SimplexResult SolveUnconstrained(LinearProgram program)
    {
        int n = program.VariableCount;
        double senseSign = program.Sense == OptimizationSense.Maximize ? -1.0 : 1.0;

        for (int col = 0; col < n; col++)
        {
            if (senseSign * program.ObjectiveCoefficients[col] < -ReducedCostEps)
                return new SimplexResult(SimplexStatus.Unbounded, double.NaN, new double[n], 0);
        }

        return new SimplexResult(SimplexStatus.Optimal, 0.0, new double[n], 0);
    }

    private static SimplexStatus RunSimplexLoop(
        double[,] tableau,
        int[] basis,
        int m,
        int totalVars,
        int allowedColumnsLimit,
        int maxIterations,
        ref int totalIterations)
    {
        int rhsCol = totalVars;
        int degenerateStreak = 0;
        bool useBland = false;

        while (totalIterations < maxIterations)
        {
            // 1. Escolhe coluna de entrada (custo reduzido negativo)
            int enteringCol = SelectEnteringColumn(tableau, m, allowedColumnsLimit, useBland);
            if (enteringCol < 0)
                return SimplexStatus.Optimal;

            // 2. Teste da razÃ£o mÃ­nima para escolher linha de saÃ­da
            int leavingRow = SelectLeavingRow(tableau, basis, m, rhsCol, enteringCol, useBland);
            if (leavingRow < 0)
                return SimplexStatus.Unbounded;

            double previousObj = tableau[m, rhsCol];

            // 3. OperaÃ§Ã£o de pivoteamento (eliminaÃ§Ã£o de Gauss-Jordan)
            Pivot(tableau, basis, m, totalVars, leavingRow, enteringCol);
            totalIterations++;

            // Monitora degeneraÃ§Ã£o: se o objetivo nÃ£o mudou, incrementa contador para ativar Bland
            if (System.Math.Abs(tableau[m, rhsCol] - previousObj) <= 1e-12)
            {
                degenerateStreak++;
                if (degenerateStreak >= DegeneracyThresholdForBland)
                    useBland = true;
            }
            else
            {
                degenerateStreak = 0;
                useBland = false;
            }
        }

        return SimplexStatus.IterationLimitReached;
    }

    private static int SelectEnteringColumn(double[,] tableau, int m, int allowedColumnsLimit, bool useBland)
    {
        if (useBland)
        {
            // Regra de Bland: menor Ã­ndice de coluna com custo reduzido negativo
            for (int col = 0; col < allowedColumnsLimit; col++)
            {
                if (tableau[m, col] < -ReducedCostEps)
                    return col;
            }
            return -1;
        }

        // Regra de Dantzig: custo reduzido mais negativo (convergÃªncia mais rÃ¡pida na prÃ¡tica)
        int bestCol = -1;
        double bestVal = -ReducedCostEps;
        for (int col = 0; col < allowedColumnsLimit; col++)
        {
            double val = tableau[m, col];
            if (val < bestVal)
            {
                bestVal = val;
                bestCol = col;
            }
        }
        return bestCol;
    }

    private static int SelectLeavingRow(double[,] tableau, int[] basis, int m, int rhsCol, int enteringCol, bool useBland)
    {
        int bestRow = -1;
        double bestRatio = double.PositiveInfinity;

        for (int row = 0; row < m; row++)
        {
            double a = tableau[row, enteringCol];
            if (a <= PivotEps)
                continue;

            double rhs = tableau[row, rhsCol];
            double ratio = (rhs <= 0.0 ? 0.0 : rhs) / a;

            if (bestRow < 0 || ratio < bestRatio - 1e-11)
            {
                bestRatio = ratio;
                bestRow = row;
            }
            else if (System.Math.Abs(ratio - bestRatio) <= 1e-11)
            {
                if (useBland)
                {
                    // Regra de Bland: desempata pelo menor Ã­ndice da variÃ¡vel bÃ¡sica
                    if (basis[row] < basis[bestRow])
                        bestRow = row;
                }
                else
                {
                    // Estabilidade numÃ©rica: prefere pivÃ´ de maior magnitude
                    if (a > tableau[bestRow, enteringCol])
                        bestRow = row;
                }
            }
        }

        return bestRow;
    }

    private static void Pivot(double[,] tableau, int[] basis, int m, int totalVars, int pivotRow, int pivotCol)
    {
        int rhsCol = totalVars;
        double pivotVal = tableau[pivotRow, pivotCol];

        // Normaliza a linha do pivÃ´
        for (int col = 0; col <= rhsCol; col++)
            tableau[pivotRow, col] /= pivotVal;
        tableau[pivotRow, pivotCol] = 1.0;

        // Zera a coluna do pivÃ´ em todas as outras linhas (incluindo a linha objetivo m)
        for (int row = 0; row <= m; row++)
        {
            if (row == pivotRow) continue;

            double factor = tableau[row, pivotCol];
            if (System.Math.Abs(factor) <= 1e-14)
                continue;

            for (int col = 0; col <= rhsCol; col++)
                tableau[row, col] -= factor * tableau[pivotRow, col];

            tableau[row, pivotCol] = 0.0;
        }

        basis[pivotRow] = pivotCol;
    }
}