using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using Godot;

namespace FactoryOptimizer.Godot.Viewport;

internal static class VoxelPaintMesh
{
    public static Color CubeColor(IReadOnlyDictionary<PaintTarget, string> paint, GridCoord3D cell, Color fallback) =>
        paint.TryGetValue(new PaintTarget(cell), out string? color) ? Color.FromHtml(color) : fallback;

    public static void AddPatches(List<(Transform3D Transform, Color Color)> instances,
        IEnumerable<KeyValuePair<PaintTarget, string>> paint, Vector3 center, Vector3 size, Basis rotation, float alpha = 1)
    {
        foreach (var (target, hex) in paint)
        {
            if (target.Face is not { } face) continue;
            var unit = face.ToUnitVector();
            var normal = new Vector3(unit.X, unit.Y, unit.Z);
            var axisU = unit.X == 0 ? Vector3.Right : Vector3.Back;
            var axisV = face.IsVertical() ? Vector3.Back : Vector3.Up;
            float width = size.Dot(axisU);
            float height = size.Dot(axisV);
            bool pixel = target.U.HasValue;
            // A face e o pixel ficam em planos distintos para evitar cintilação no render.
            var offset = normal * (size.Dot(normal.Abs()) / 2 + (pixel ? 0.006f : 0.003f));
            if (pixel)
            {
                width /= PaintTarget.PixelsPerFace;
                height /= PaintTarget.PixelsPerFace;
                offset += axisU * ((target.U!.Value + 0.5f - PaintTarget.PixelsPerFace / 2f) * width)
                    + axisV * ((target.V!.Value + 0.5f - PaintTarget.PixelsPerFace / 2f) * height);
            }

            var scale = axisU * width + axisV * height + normal.Abs() * 0.002f;
            var transform = new Transform3D(rotation * Basis.Identity.Scaled(scale), center + rotation * offset);
            var color = Color.FromHtml(hex);
            instances.Add((transform, new Color(color.R, color.G, color.B, alpha)));
        }
    }

    public static void Write(MultiMesh mesh, IReadOnlyList<(Transform3D Transform, Color Color)> instances, int offset = 0)
    {
        for (int i = 0; i < instances.Count; i++)
        {
            mesh.SetInstanceTransform(offset + i, instances[i].Transform);
            mesh.SetInstanceColor(offset + i, instances[i].Color);
        }
    }
}
