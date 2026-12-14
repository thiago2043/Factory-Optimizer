using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Core.Rules;

public readonly record struct RuleValidationResult(bool IsValid, string? Reason = null)
{
    public static readonly RuleValidationResult Valid = new(true);
    public static RuleValidationResult Invalid(string reason) => new(false, reason);
}

public abstract class GameRuleset
{
    public string Name { get; }
    public bool Is3D { get; }
    public bool SupportsFreefall { get; }
    public double Gravity { get; }

    protected GameRuleset(string name, bool is3D, bool supportsFreefall = false, double gravity = 9.81)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name.Trim();
        Is3D = is3D;
        SupportsFreefall = supportsFreefall;
        Gravity = gravity;
    }

    public virtual RuleValidationResult ValidatePlacement(IPlaceable placeable, BoundingBox3D buildArea)
    {
        ArgumentNullException.ThrowIfNull(placeable);
        if (!buildArea.Contains(placeable.Bounds))
            return RuleValidationResult.Invalid($"Objeto '{placeable.InstanceId}' ultrapassa os limites da área de construção.");

        return RuleValidationResult.Valid;
    }

    public virtual RuleValidationResult ValidatePlacement(IPlaceable placeable, BuildSpace space)
    {
        ArgumentNullException.ThrowIfNull(placeable);
        ArgumentNullException.ThrowIfNull(space);

        if (!space.Contains(placeable.Bounds))
            return RuleValidationResult.Invalid($"Objeto '{placeable.InstanceId}' está fora das regiões construíveis da plot.");

        if (space.IntersectsAnyAnchor(placeable.Bounds))
            return RuleValidationResult.Invalid($"Objeto '{placeable.InstanceId}' colide com uma estrutura fixa do mapa.");

        return ValidatePlacement(placeable, space.OverallBounds);
    }

    public abstract IReadOnlyList<Direction3D> GetAllowedTransportDirections();
}

public sealed class Grid2DRuleset : GameRuleset
{
    private static readonly Direction3D[] HorizontalDirections =
    {
        Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West
    };

    public Grid2DRuleset(string name = "2D Grid Padrão")
        : base(name, is3D: false, supportsFreefall: false, gravity: 0.0)
    {
    }

    public override RuleValidationResult ValidatePlacement(IPlaceable placeable, BoundingBox3D buildArea)
    {
        var baseCheck = base.ValidatePlacement(placeable, buildArea);
        if (!baseCheck.IsValid) return baseCheck;

        if (placeable.Bounds.Min.Y != 0 || placeable.Bounds.Size.Y != 1)
            return RuleValidationResult.Invalid($"No ruleset 2D '{Name}', todas as entidades devem ficar no piso Y=0 com altura 1.");

        return RuleValidationResult.Valid;
    }

    public override IReadOnlyList<Direction3D> GetAllowedTransportDirections() => HorizontalDirections;
}

public sealed class Voxel3DRuleset : GameRuleset
{
    private static readonly Direction3D[] AllDirections =
    {
        Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West, Direction3D.Up, Direction3D.Down
    };

    public int MaxHeightY { get; }
    public bool RequireGroundOrSupport { get; }

    public Voxel3DRuleset(
        string name = "3D Voxel Padrão",
        int maxHeightY = 32,
        bool supportsFreefall = false,
        bool requireGroundOrSupport = false,
        double gravity = 9.81)
        : base(name, is3D: true, supportsFreefall: supportsFreefall, gravity: gravity)
    {
        if (maxHeightY <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxHeightY), "Altura máxima deve ser positiva.");

        MaxHeightY = maxHeightY;
        RequireGroundOrSupport = requireGroundOrSupport;
    }

    public override RuleValidationResult ValidatePlacement(IPlaceable placeable, BoundingBox3D buildArea)
    {
        var baseCheck = base.ValidatePlacement(placeable, buildArea);
        if (!baseCheck.IsValid) return baseCheck;

        if (placeable.Bounds.Min.Y < 0 || placeable.Bounds.MaxExclusive.Y > MaxHeightY)
            return RuleValidationResult.Invalid($"Objeto '{placeable.InstanceId}' excede a altura máxima permitida ({MaxHeightY}).");

        return RuleValidationResult.Valid;
    }

    public override IReadOnlyList<Direction3D> GetAllowedTransportDirections() => AllDirections;
}