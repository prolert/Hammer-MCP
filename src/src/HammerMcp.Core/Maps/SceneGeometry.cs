using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace HammerMcp.Core.Maps;

public static class SceneGeometry
{
    public static IReadOnlyList<SceneTriangle> FromPicker(MapPicking picker, NativeTerrain? terrain = null, bool includeHidden = false)
    {
        var triangles = new List<SceneTriangle>();
        var axes = new Dictionary<(string?, Vector3), (Vector3 Axis, float Offset, float Scale)>();
        (Vector3 Axis, float Offset, float Scale) CachedAxis(string? value, Vector3 fallback)
        {
            if (!axes.TryGetValue((value, fallback), out var result))
                axes[(value, fallback)] = result = Axis(value, fallback);
            return result;
        }
        var pending = terrain?.Faces.Values.Where(f => includeHidden || terrain.Visible(f.SideId)).ToDictionary(f => f.SideId);
        foreach (var solid in picker.Solids)
            foreach (var face in solid.Faces)
            {
                if (terrain != null && (face.Displacement || terrain.Faces.ContainsKey(face.SideId)))
                {
                    if (pending!.TryGetValue(face.SideId, out var live) && live.BrushId == solid.Brush.Id)
                    {
                        var saved = solid.Brush.Faces.Single(f => f.Id == face.SideId);
                        triangles.AddRange(Grid(live, saved.UAxis, saved.VAxis, solid.Brush.EntityId));
                        pending.Remove(face.SideId);
                    }
                    continue;
                }
                var source = solid.Brush.Faces.Single(f => f.Id == face.SideId);
                var u = CachedAxis(source.UAxis, Vector3.UnitX);
                var v = CachedAxis(source.VAxis, -Vector3.UnitY);
                if (face.Displacement)
                    for (var i = 0; i + 2 < face.Vertices.Length; i += 3) Add(face.Vertices[i], face.Vertices[i + 1], face.Vertices[i + 2]);
                else
                    for (var i = 1; i + 1 < face.Vertices.Length; i++) Add(face.Vertices[0], face.Vertices[i + 1], face.Vertices[i]);
                void Add(Vector3 a, Vector3 b, Vector3 c) => triangles.Add(new(solid.Brush.Id, face.SideId, solid.Brush.EntityId,
                    face.Material, a, b, c, face.Displacement)
                { UAxis = u.Axis, UOffset = u.Offset, UScale = u.Scale, VAxis = v.Axis, VOffset = v.Offset, VScale = v.Scale });
            }
        if (pending != null)
            foreach (var face in pending.Values) triangles.AddRange(Grid(face));
        return triangles;
    }

    public static IReadOnlyList<SceneTriangle> Grid(TerrainFace face, string? uAxis = null, string? vAxis = null, int? entity = null)
    {
        var u = Axis(uAxis, Vector3.UnitX);
        var v = Axis(vAxis, -Vector3.UnitY);
        var n = face.Size;
        var result = new List<SceneTriangle>(2 * (n - 1) * (n - 1));
        Tessellate(n, Add);
        return result;

        void Add(int a, int b, int c) => result.Add(new(face.BrushId, face.SideId, entity, face.Material,
            face.Points[a], face.Points[b], face.Points[c], true)
        { UAxis = u.Axis, UOffset = u.Offset, UScale = u.Scale, VAxis = v.Axis, VOffset = v.Offset, VScale = v.Scale });
    }

    // The picking mesh only needs positions. Avoid allocating a render
    // triangle and a temporary three-element array for every grid triangle.
    public static Vector3[] GridVertices(TerrainFace face)
    {
        int n = face.Size, i = 0;
        var vertices = new Vector3[6 * (n - 1) * (n - 1)];
        Tessellate(n, (a, b, c) =>
        {
            vertices[i++] = face.Points[a];
            vertices[i++] = face.Points[b];
            vertices[i++] = face.Points[c];
        });
        return vertices;
    }

    private static void Tessellate(int n, Action<int, int, int> add)
    {
        for (int row = 0; row < n - 1; ++row)
            for (int col = 0; col < n - 1; ++col)
            {
                int a = row * n + col, b = a + 1, c = a + n, d = c + 1;
                if (((row + col) & 1) == 0) { add(a, b, d); add(a, d, c); }
                else { add(a, b, c); add(b, d, c); }
            }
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
