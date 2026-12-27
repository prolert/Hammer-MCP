using System.Numerics;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class TerrainDocumentTests
{
    [Fact]
    public void DirectPaintRetainsExtensionAndLightmapMetadata()
    {
        var text = Fixture().Replace("\"material\" \"test/blend\"", "\"material\" \"test/blend\"\n\"lightmapscale\" \"16\"");
        var source = TerrainDocument.Parse(text);
        var face = new TerrainDab(14, 2, 2, "alpha", 16, 3).Apply(source.Faces[14]);
        var painted = source.Render(new Dictionary<int, TerrainFace> { [14] = face });
        source.VerifyPaintMetadata(TerrainDocument.Parse(painted), 14);
        foreach (var altered in new[] { painted.Replace("verbatim extension", "changed"),
                     painted.Replace("\"lightmapscale\" \"16\"", "\"lightmapscale\" \"32\"") })
            Assert.Throws<InvalidDataException>(() => source.VerifyPaintMetadata(TerrainDocument.Parse(altered), 14));
    }

    [Fact]
    public void ReadsAsymmetricClockwiseGridAndKeepsUnchangedTextExactly()
    {
        var text = Fixture();
        var document = TerrainDocument.Parse(text);
        var face = Assert.Single(document.Faces).Value;

        Assert.Equal(12, face.BrushId);
        Assert.Equal(14, face.SideId);
        Assert.Equal(5, face.Size);
        Assert.True(Vector3.Distance(new Vector3(20, 40, 8), face.Base[0]) < 0.01f);
        Assert.True(Vector3.Distance(new Vector3(100, 40, 8), face.Base[20]) < 0.01f);
        Assert.True(Vector3.Distance(new Vector3(20, 0, 8), face.Base[4]) < 0.01f);
        Assert.Equal(new Vector3(40, 20, 11), face.Points[7]);
        Assert.Equal(7, face.Alpha[7]);
        Assert.Same(text, document.Render(new Dictionary<int, TerrainFace>()));
        Assert.Equal(text, document.Render(new Dictionary<int, TerrainFace> { [14] = face }));
    }

    [Fact]
    public void ChangesOnlyOneOffsetRowAndKeepsHammerPlusPlusExtensions()
    {
        var text = Fixture();
        var document = TerrainDocument.Parse(text);
        var face = document.Faces[14];
        var points = (Vector3[])face.Points.Clone();
        points[7] += new Vector3(2, -3, 5);
        var output = document.Render(new Dictionary<int, TerrainFace> { [14] = face with { Points = points } });
        var before = "\"row1\" \"0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\" // offset sentinel";
        var after = "\"row1\" \"0 0 0 0 0 0 2 -3 5 0 0 0 0 0 0\" // offset sentinel";

        Assert.Equal(text.Replace(before, after, StringComparison.Ordinal), output);
        Assert.Equal(points, TerrainDocument.Parse(output).Faces[14].Points);
    }

    [Fact]
    public void AlphaOnlyChangeDoesNotTouchGeometryOrOtherRows()
    {
        var text = Fixture();
        var document = TerrainDocument.Parse(text);
        var face = document.Faces[14];
        var alpha = (float[])face.Alpha.Clone();
        alpha[7] = 123.5f;
        var output = document.Render(new Dictionary<int, TerrainFace> { [14] = face with { Alpha = alpha } });

        Assert.Equal(text.Replace("\"row1\" \"5 6 7 8 9\"", "\"row1\" \"5 6 123.5 8 9\"", StringComparison.Ordinal), output);
        Assert.Equal(alpha, TerrainDocument.Parse(output).Faces[14].Alpha);
    }

    [Fact]
    public void MissingOffsetsAreZeroAndInsertedWithoutRewritingExistingText()
    {
        var text = Fixture(offsets: false);
        var document = TerrainDocument.Parse(text);
        var face = document.Faces[14];
        var points = (Vector3[])face.Points.Clone();
        points[0] += Vector3.UnitZ * 9;
        var output = document.Render(new Dictionary<int, TerrainFace> { [14] = face with { Points = points } });

        Assert.Equal(points, TerrainDocument.Parse(output).Faces[14].Points);
        var start = output.IndexOf("    offsets\n", StringComparison.Ordinal);
        var end = output.IndexOf("    }\n", start, StringComparison.Ordinal) + "    }\n".Length;
        Assert.Equal(text, output.Remove(start, end - start));
        Assert.Equal(text, document.Render(new Dictionary<int, TerrainFace> { [14] = face }));
    }

    [Fact]
    public void FallsBackToConvexBrushGeometryWhenVerticesPlusIsAbsent()
    {
        var document = TerrainDocument.Parse(Fixture(vertices: false));
        var face = document.Faces[14];

        Assert.True(Vector3.Distance(new Vector3(20, 40, 8), face.Base[0]) < 0.01f);
        Assert.True(Vector3.Distance(new Vector3(100, 40, 8), face.Base[20]) < 0.01f);
        Assert.True(Vector3.Distance(new Vector3(20, 0, 8), face.Base[4]) < 0.01f);
    }

    [Theory]
    [InlineData("\"row4\" \"20 21 22 23 24\"", "")]
    [InlineData("\"power\" \"2\"", "\"power\" \"9\"")]
    [InlineData("\"row2\" \"10 11 12 13 14\"", "\"row2\" \"10 11 NaN 13 14\"")]
    [InlineData("\"startposition\" \"[20 40 8]\"", "\"startposition\" \"[30 30 8]\"")]
    public void RejectsIncompleteOrMalformedDisplacement(string before, string after) =>
        Assert.Throws<InvalidDataException>(() => TerrainDocument.Parse(Fixture().Replace(before, after, StringComparison.Ordinal)));

    [Fact]
    public void RejectsTruncatedVmfAndInconsistentEdits()
    {
        var text = Fixture();
        Assert.Throws<InvalidDataException>(() => TerrainDocument.Parse(text[..text.LastIndexOf("}\n", StringComparison.Ordinal)]));
        var document = TerrainDocument.Parse(Fixture());
        var face = document.Faces[14];
        Assert.Throws<NotSupportedException>(() => document.Render(new Dictionary<int, TerrainFace> { [14] = face with { Power = 3 } }));
        Assert.Throws<ArgumentException>(() => document.Render(new Dictionary<int, TerrainFace> { [14] = face with { Points = [] } }));
        Assert.Throws<KeyNotFoundException>(() => document.Render(new Dictionary<int, TerrainFace> { [999] = face }));
    }

    [Fact]
    public void ResamplesWorldPointsAndAlphaAndRebuildsStandardPowerDependentRows()
    {
        var text = StandardFixture();
        var document = TerrainDocument.Parse(text);
        var face = document.Faces[14];
        var resampled = TerrainDocument.Resample(face, 3);
        Assert.Equal(9, resampled.Size);
        Assert.Equal(face.Points[7], resampled.Points[2 * 9 + 4]);
        Assert.Equal(face.Alpha[7], resampled.Alpha[2 * 9 + 4]);
        Assert.Equal(Vector3.Lerp(face.Points[0], face.Points[1], 0.5f), resampled.Points[1]);
        var output = document.Render(new Dictionary<int, TerrainFace> { [14] = resampled });
        var reparsed = TerrainDocument.Parse(output).Faces[14];
        Assert.Equal(resampled.Base, reparsed.Base);
        Assert.Equal(resampled.Points, reparsed.Points);
        Assert.Equal(resampled.Alpha, reparsed.Alpha);
        Assert.Contains("\"10\" \"-1 -1 -1 -1 -1 -1 -1 -1 -1 -1\"", output, StringComparison.Ordinal);
        Assert.Contains("// untouched footer", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesPowerChangesForNonuniformTriangleTagsOrRestrictedVertices()
    {
        foreach (var text in new[]
        {
            StandardFixture().Replace("\"row0\" \"9 9 9 9 9 9 9 9\"", "\"row0\" \"9 9 0 9 9 9 9 9\"", StringComparison.Ordinal),
            StandardFixture().Replace("-1 -1 -1 -1 -1 -1 -1 -1 -1 -1", "0 -1 -1 -1 -1 -1 -1 -1 -1 -1", StringComparison.Ordinal),
        })
        {
            var document = TerrainDocument.Parse(text);
            var changed = TerrainDocument.Resample(document.Faces[14], 3);
            Assert.Throws<NotSupportedException>(() => document.Render(new Dictionary<int, TerrainFace> { [14] = changed }));
        }
    }

    private static string StandardFixture()
    {
        var text = Fixture().Replace("    multiblend { \"row0\" \"verbatim extension\" }\n", "", StringComparison.Ordinal)
            .Replace("    custom_plus { \"quoted\" \"brace } and \\\"quote\\\"\" }\n", "", StringComparison.Ordinal);
        var rows = string.Concat(Enumerable.Range(0, 4).Select(row => $"        \"row{row}\" \"9 9 9 9 9 9 9 9\"\n"));
        return text.Replace("}\n}\nside", "    triangle_tags\n    {\n" + rows + "    }\n    allowed_verts { \"10\" \"-1 -1 -1 -1 -1 -1 -1 -1 -1 -1\" }\n}\n}\nside", StringComparison.Ordinal);
    }

    [Fact]
    public void IncrementalRoundTripMatchesFullParseAcrossSolidSizeChanges()
    {
        string Extra(int delta) => Fixture(offsets: false)
            .Replace("\"id\" \"12\"", $"\"id\" \"{12 + delta}\"")
            .Replace("\"id\" \"14\"", $"\"id\" \"{14 + delta}\"");
        var doc = TerrainDocument.Parse(StandardFixture() + "\n" + Extra(100) + "\n" + Extra(200));
        var last = doc.Faces[214];
        var points = (Vector3[])last.Points.Clone();
        points[12].Z += 8;
        var edits = new Dictionary<int, TerrainFace>
        {
            [214] = last with { Points = points },
            [14] = TerrainDocument.Resample(doc.Faces[14], 3)
        };
        var (text, faces) = doc.RenderChecked(edits);
        Assert.Equal(doc.Render(edits), text);
        var full = TerrainDocument.Parse(text);
        Assert.Equal(3, faces.Count);
        Assert.Same(doc.Faces[114], faces[114]);
        foreach (var face in full.Faces.Values)
        {
            Assert.True(TerrainPatch.Equivalent(face, faces[face.SideId], 0));
            Assert.Equal(face.Alpha, faces[face.SideId].Alpha);
        }
    }

    private static string Fixture(bool offsets = true, bool vertices = true)
    {
        var s = new StringBuilder("// Keep this map byte-for-byte, including unusual spacing.\nworld\n{\n\"id\" \"1\"\nsolid\n{\n\"id\" \"12\"\nside\n{\n\"id\" \"14\"\n\"plane\" \"(20 40 8) (100 40 8) (100 0 8)\"\n\"material\" \"test/blend\"\n");
        if (vertices) s.Append("vertices_plus { \"v\" \"100 0 8\" \"v\" \"20 0 8\" \"v\" \"20 40 8\" \"v\" \"100 40 8\" }\n");
        s.Append("dispinfo\n{\n    \"power\" \"2\"\n    \"startposition\" \"[20 40 8]\"\n    \"elevation\" \"90\"\n");
        foreach (var channel in offsets ? new[] { "normals", "distances", "offsets", "alphas" } : new[] { "normals", "distances", "alphas" })
        {
            s.Append("    ").Append(channel).Append("\n    {\n");
            for (var row = 0; row < 5; row++)
            {
                s.Append("        \"row").Append(row).Append("\" \"");
                s.Append(string.Join(' ', Enumerable.Range(0, 5).Select(col => channel switch
                {
                    "normals" => "0 0 1",
                    "distances" => row == 1 && col == 2 ? "3" : "0",
                    "alphas" => (row * 5 + col).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => "0 0 0",
                })));
                s.Append('"');
                if (channel == "offsets" && row == 1) s.Append(" // offset sentinel");
                s.Append('\n');
            }
            s.Append("    }\n");
        }
        s.Append("    multiblend { \"row0\" \"verbatim extension\" }\n    custom_plus { \"quoted\" \"brace } and \\\"quote\\\"\" }\n}\n}\n");
        string[] planes = ["(20 0 0) (100 0 0) (100 40 0)", "(20 40 8) (20 0 8) (20 0 0)", "(100 40 0) (100 0 0) (100 0 8)", "(100 40 8) (20 40 8) (20 40 0)", "(100 0 0) (20 0 0) (20 0 8)"];
        for (var i = 0; i < planes.Length; i++)
            s.Append("side { \"id\" \"").Append(15 + i).Append("\" \"plane\" \"").Append(planes[i]).Append("\" \"material\" \"tools/toolsnodraw\" }\n");
        return s.Append("}\n}\n// untouched footer\n").ToString();
    }
}
