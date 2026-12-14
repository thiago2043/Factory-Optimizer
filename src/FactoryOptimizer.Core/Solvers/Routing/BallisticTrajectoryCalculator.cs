using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Solvers.Routing;

/// <summary>Representa um salto parabólico discreto válido na grade 3D.</summary>
public sealed record BallisticArc(
    GridCoord3D LaunchCell,
    Direction3D Heading,
    GridCoord3D LandingCell,
    IReadOnlyList<GridCoord3D> SweptCells,
    int ForwardSteps,
    int DropHeight,
    double FlightTimeSeconds);

/// <summary>
/// Motor físico determinístico para trajetórias de queda livre em 3D (x(t) = v_x*t, y(t) = y0 + v_y*t - 0.5*g*t^2).
/// Calcula o ponto de impacto e todos os voxels intermediários varridos no ar para detecção real de obstáculos.
/// </summary>
public static class BallisticTrajectoryCalculator
{
    public static BallisticArc? ComputeDropArc(
        GridCoord3D launchCell,
        Direction3D horizontalHeading,
        int dropHeightY,
        double launchSpeedCellsPerSec,
        double gravityCellsPerSec2,
        double launchAngleDegrees = 0.0)
    {
        if (horizontalHeading.IsVertical() || dropHeightY <= 0)
            return null;
        if (launchSpeedCellsPerSec <= 1e-6 || gravityCellsPerSec2 <= 1e-6)
            return null;

        double rad = launchAngleDegrees * (System.Math.PI / 180.0);
        double vx = launchSpeedCellsPerSec * System.Math.Cos(rad);
        double vy = launchSpeedCellsPerSec * System.Math.Sin(rad);
        if (vx <= 1e-6) return null;

        // Resolve 0.5*g*t^2 - vy*t - dropHeightY = 0
        double disc = vy * vy + 2.0 * gravityCellsPerSec2 * dropHeightY;
        if (disc < 0.0) return null;

        double flightTime = (vy + System.Math.Sqrt(disc)) / gravityCellsPerSec2;
        if (flightTime <= 1e-6 || !double.IsFinite(flightTime))
            return null;

        double horizDist = vx * flightTime;
        int forwardSteps = (int)System.Math.Round(horizDist);
        if (forwardSteps < 1)
            return null;

        var dirVec = horizontalHeading.ToUnitVector();
        var landingCell = new GridCoord3D(
            launchCell.X + dirVec.X * forwardSteps,
            launchCell.Y - dropHeightY,
            launchCell.Z + dirVec.Z * forwardSteps);

        // Amostra densamente a parábola para registrar todos os voxels atravessados em voo
        int samples = System.Math.Max(12, (forwardSteps + dropHeightY) * 6);
        var swept = new List<GridCoord3D>();
        var seen = new HashSet<GridCoord3D> { launchCell };

        for (int i = 1; i <= samples; i++)
        {
            double t = flightTime * i / samples;
            double px = launchCell.X + 0.5 + dirVec.X * (vx * t);
            double py = launchCell.Y + 0.5 + (vy * t - 0.5 * gravityCellsPerSec2 * t * t);
            double pz = launchCell.Z + 0.5 + dirVec.Z * (vx * t);

            var cell = new GridCoord3D(
                (int)System.Math.Floor(px),
                (int)System.Math.Floor(py),
                (int)System.Math.Floor(pz));

            if (seen.Add(cell))
                swept.Add(cell);
        }

        if (swept.Count == 0 || swept[^1] != landingCell)
        {
            if (seen.Add(landingCell))
                swept.Add(landingCell);
        }

        return new BallisticArc(launchCell, horizontalHeading, landingCell, swept, forwardSteps, dropHeightY, flightTime);
    }
}