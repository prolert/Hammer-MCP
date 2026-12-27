using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace HammerMcp.Core.Maps;

public static class SceneGeometry
{
    public static IReadOnlyList<SceneTriangle> FromPicker(MapPicking picker)
    {
        var triangles = new List<SceneTriangle>();
        foreach (var solid in picker.Solids)
            foreach (var face in solid.Faces)
            {
                var source = solid.Brush.Faces.Single(f => f.Id == face.SideId);
                var u = Axis(source.UAxis, Vector3.UnitX);
                var v = Axis(source.VAxis, -Vector3.UnitY);
                if (face.Displacement)
                    for (var i = 0; i + 2 < face.Vertices.Length; i += 3) Add(face.Vertices[i], face.Vertices[i + 1], face.Vertices[i + 2]);
                else
                    for (var i = 1; i + 1 < face.Vertices.Length; i++) Add(face.Vertices[0], face.Vertices[i + 1], face.Vertices[i]);
                void Add(Vector3 a, Vector3 b, Vector3 c) => triangles.Add(new(solid.Brush.Id, face.SideId, solid.Brush.EntityId,
                    face.Material, a, b, c, face.Displacement)
                { UAxis = u.Axis, UOffset = u.Offset, UScale = u.Scale, VAxis = v.Axis, VOffset = v.Offset, VScale = v.Scale });
            }
        return triangles;
    }
    private static (Vector3 Axis, float Offset, float Scale) Axis(string? text, Vector3 fallback)
    {
        var values = Regex.Matches(text ?? "", @"[-+]?(?:\d*\.?\d+)(?:[eE][-+]?\d+)?")
            .Select(m => float.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        return values.Length == 5 && values.All(float.IsFinite) && MathF.Abs(values[4]) > 1e-8f
            ? (new(values[0], values[1], values[2]), values[3], values[4]) : (fallback, 0, .25f);
    }
    public static IReadOnlyList<SceneLine> Seams(IReadOnlyList<TerrainFace> faces, float tolerance = .1f)
    {
        var byId = faces.ToDictionary(f => f.SideId);
        var analysis = TerrainSeams.Analyze(faces);
        var result = new List<SceneLine>();
        foreach (var seam in analysis.Seams)
        {
            Add(byId[seam.SideA], seam.EdgeA, seam.MaxGap > tolerance ? 0xff5555u : 0x37e0d8u);
            Add(byId[seam.SideB], seam.EdgeB, seam.MaxGap > tolerance ? 0xff5555u : 0x37e0d8u);
        }
        return result;
        void Add(TerrainFace f, int edge, uint color)
        {
            int Index(int i) => edge switch
            {
                0 => i * f.Size,
                1 => (f.Size - 1) * f.Size + i,
                2 => (f.Size - 1 - i) * f.Size + f.Size - 1,
                _ => f.Size - 1 - i
            };
            for (var i = 0; i + 1 < f.Size; i++) result.Add(new(f.Points[Index(i)], f.Points[Index(i + 1)], color));
        }
    }
}
