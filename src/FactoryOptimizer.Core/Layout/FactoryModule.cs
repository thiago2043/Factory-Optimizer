using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;

namespace FactoryOptimizer.Core.Layout;

/// <summary>
/// Composto (Composite) do PadrÃ£o Composite: agrupa mÃºltiplas entidades (mÃ¡quinas ou sub-mÃ³dulos)
/// em um Ãºnico bloco posicionÃ¡vel e rotacionÃ¡vel.
/// Reduz drasticamente o espaÃ§o de busca do otimizador ao tratar blocos repetÃ­veis como uma sÃ³ unidade.
/// </summary>
public sealed class FactoryModule : IPlaceable
{
    private readonly List<IPlaceable> _children;

    public string InstanceId { get; }
    public GridCoord3D Origin { get; private set; }
    public int RotationQuarterTurns { get; private set; }
    public GridCoord3D UnrotatedSize { get; }
    public IReadOnlyList<IPlaceable> Children => _children;

    public BoundingBox3D Bounds =>
        new(Origin, GridTransform.RotateSizeY(UnrotatedSize, RotationQuarterTurns));

    /// <summary>
    /// Cria um mÃ³dulo a partir de filhos definidos em coordenadas locais positivas (relativas a (0,0,0)).
    /// </summary>
    public FactoryModule(
        string instanceId,
        IEnumerable<IPlaceable> localChildren,
        GridCoord3D origin,
        int rotationQuarterTurns = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(localChildren);

        _children = localChildren.ToList();
        if (_children.Count == 0)
            throw new ArgumentException("Um FactoryModule precisa conter pelo menos um filho.", nameof(localChildren));

        // Valida coordenadas locais nÃ£o-negativas e ausÃªncia de colisÃ£o interna
        int maxX = 0, maxY = 0, maxZ = 0;
        for (int i = 0; i < _children.Count; i++)
        {
            var box = _children[i].Bounds;
            if (box.Min.X < 0 || box.Min.Y < 0 || box.Min.Z < 0)
                throw new ArgumentException($"Filho '{_children[i].InstanceId}' possui coordenada local negativa.");

            for (int j = i + 1; j < _children.Count; j++)
            {
                if (box.Intersects(_children[j].Bounds))
                    throw new InvalidOperationException(
                        $"ColisÃ£o interna no mÃ³dulo '{instanceId}' entre '{_children[i].InstanceId}' e '{_children[j].InstanceId}'.");
            }

            var max = box.MaxExclusive;
            maxX = Math.Max(maxX, max.X);
            maxY = Math.Max(maxY, max.Y);
            maxZ = Math.Max(maxZ, max.Z);
        }

        InstanceId = instanceId.Trim();
        Origin = origin;
        RotationQuarterTurns = GridTransform.NormalizeQuarterTurns(rotationQuarterTurns);
        UnrotatedSize = new GridCoord3D(maxX, maxY, maxZ);
    }

    public void MoveTo(GridCoord3D newOrigin) => Origin = newOrigin;

    public void Rotate(int deltaQuarterTurns) =>
        RotationQuarterTurns = GridTransform.NormalizeQuarterTurns(RotationQuarterTurns + deltaQuarterTurns);

    /// <summary>
    /// ExpÃµe apenas as portas que NÃƒO estÃ£o conectadas internamente entre filhos do prÃ³prio mÃ³dulo,
    /// jÃ¡ transformadas para o espaÃ§o global do mÃ³dulo.
    /// </summary>
    public IReadOnlyList<WorldPort> GetExternalPorts()
    {
        var allLocalPorts = _children.SelectMany(child => child.GetExternalPorts()).ToList();
        var externalPorts = new List<WorldPort>();

        for (int i = 0; i < allLocalPorts.Count; i++)
        {
            var candidate = allLocalPorts[i];
            bool connectedInternally = false;

            for (int j = 0; j < allLocalPorts.Count; j++)
            {
                if (i == j) continue;
                if (candidate.IsDirectlyConnectedTo(allLocalPorts[j]))
                {
                    connectedInternally = true;
                    break;
                }
            }

            if (!connectedInternally)
            {
                var rotatedCell = GridTransform.RotateLocalCoordY(candidate.WorldCell, UnrotatedSize, RotationQuarterTurns);
                var rotatedFace = candidate.WorldFace.RotateClockwiseY(RotationQuarterTurns);
                externalPorts.Add(new WorldPort(candidate.Definition, Origin + rotatedCell, rotatedFace));
            }
        }

        return externalPorts;
    }
}