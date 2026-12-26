using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;

namespace FactoryOptimizer.Godot.Viewport;

/// <summary>Modo de visualização por altura Y (fundamental para fábricas 3D multicamadas).</summary>
public enum LayerViewMode
{
    All       = 0,
    OnlyLayer = 1,
    UpToLayer = 2,
    XRay      = 3
}

/// <summary>Estado visual do guia de montagem em blocos aplicado pelo renderizador 3D.</summary>
public sealed record BuildGuideRenderState(
    bool IsActive,
    bool ShowFutureAsGhost,
    IReadOnlySet<string> BuiltEntityIds,
    IReadOnlySet<string> CurrentEntityIds,
    IReadOnlySet<BuildGuidePieceKey> BuiltTransportPieces,
    IReadOnlySet<BuildGuidePieceKey> CurrentTransportPieces,
    bool ShowCurrentThroughWalls = true);

/// <summary>Configuração de renderização do viewport 2D/3D.</summary>
public readonly record struct ViewportRenderSettings(
    LayerViewMode LayerMode,
    int TargetLayerY,
    bool ShowLabels,
    bool ShowDirectionArrows,
    BuildGuideRenderState? BuildGuide = null,
    string? HighlightItemId = null)
{
    public static readonly ViewportRenderSettings Default = new(LayerViewMode.All, 0, true, true);
}

/// <summary>Resultado unificado de seleção por Raycast: máquina OU célula de rota.</summary>
public readonly record struct ViewportPickResult(
    string? EntityId,
    GridCoord3D? RouteCell,
    IReadOnlyList<string> RouteNetIds)
{
    public static readonly ViewportPickResult Empty = new(null, null, Array.Empty<string>());
    public bool HasEntity => !string.IsNullOrEmpty(EntityId);
    public bool HasRoute => RouteCell.HasValue && RouteNetIds.Count > 0;
}
