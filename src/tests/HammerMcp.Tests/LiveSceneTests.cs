using System.Globalization;
using System.Numerics;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class LiveSceneTests
{
    private static string Bytes(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        write(writer);
        return Convert.ToHexString(buffer.ToArray());
    }
    private static void Text(BinaryWriter w, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length); w.Write(bytes);
    }
    private static void Vector(BinaryWriter w, float x, float y, float z)
    { w.Write(x); w.Write(y); w.Write(z); }
    private static void Brush(BinaryWriter w, int id = 44, int side = 45, int owner = 0, bool hidden = false, float height = 0)
    {
        w.Write(1); w.Write(id); w.Write(hidden ? 1 : 0); w.Write(owner); w.Write(1);
        w.Write(side); w.Write(0); Text(w, "dev/трава");
        Vector(w, -8.25f, 4, height); Vector(w, 16, 4, height); Vector(w, 16, -32, height);
        foreach (float n in new float[] { 1, 0, 0, 4, .25f, 0, -1, 0, -2, .5f }) w.Write(n);
        w.Write(4);
        Vector(w, -8.25f, 4, height); Vector(w, 16, 4, height);
        Vector(w, 16, -32, height); Vector(w, -8.25f, -32, height);
    }
    private static void Entity(BinaryWriter w, int id = 100, string name = "prop_dynamic", bool hidden = false)
    {
        w.Write(2); w.Write(id); w.Write(hidden ? 1 : 0); w.Write(1);
        Vector(w, 13, 14, 15); Text(w, name); w.Write(3);
        Text(w, "TargetName"); Text(w, "проп");
        Text(w, "model"); Text(w, "models/props/test.mdl");
        Text(w, "angles"); Text(w, "0 90 0");
    }
    private static LiveScene Start() => LiveScene.Decode(null, "start", false, 2, 1, 3, "",
        Bytes(w => { Brush(w, owner: 100); Entity(w); Brush(w, 50, 51); }));

    [Fact]
    public void DecodesDuplicateOutputNamesWithoutTurningThemIntoKeys()
    {
        static string Signal(string input) => Bytes(w =>
        {
            w.Write(3); w.Write(88); w.Write(0); w.Write(0);
            Vector(w, 10, 20, 30); Text(w, "logic_relay"); w.Write(0); w.Write(2);
            foreach (var action in new[] { "Enable", input })
            {
                Text(w, "OnTrigger"); Text(w, "target"); Text(w, action);
                Text(w, "x,y"); w.Write(1.25f); w.Write(-1);
            }
        });
        var before = LiveScene.Decode(null, "start", false, 0, 1, 1, "", Signal("Disable"));
        Assert.Equal(["Enable", "Disable"], before.Entities[88].Connections.Select(c => c.Input));
        var after = LiveScene.Decode(before, "second", true, 0, 1, 1, "", Signal("Toggle"));
        Assert.Equal([88], after.ChangedEntities(before));
        Assert.Empty(after.ChangedBrushes(before));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "start", false, 0, 1, 1, "", Signal("Toggle")[..^4]));
    }

    [Fact]
    public void ChangesCompareContentAcrossFullRefreshesAndTrackRemovals()
    {
        var before = Start();
        var copy = Start();
        Assert.Empty(copy.ChangedBrushes(before));
        Assert.Empty(copy.ChangedEntities(before));
        var after = LiveScene.Decode(null, "after", false, 1, 1, 2, "",
            Bytes(w => { Brush(w, owner: 100, height: 8); Entity(w, hidden: true); }));
        Assert.Equal([44, 50], after.ChangedBrushes(before));
        Assert.Equal([100], after.ChangedEntities(before));
        var renamed = LiveScene.Decode(before, "new", true, 2, 1, 1, "", Bytes(w => Entity(w, name: "func_detail")));
        Assert.Equal([44], renamed.ChangedBrushes(before));
        Assert.Equal([100], renamed.ChangedEntities(before));
    }

    [Fact]
    public void ReadsUnorderedOwnersPolygonsAndInvariantVmfFields()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var scene = Start();
            Assert.Equal("start", scene.Revision);
            Assert.Equal("prop_dynamic", scene.Brushes[44].ClassName);
            Assert.Equal(100, scene.Brushes[44].EntityId);
            Assert.Equal("worldspawn", scene.Brushes[50].ClassName);
            Assert.Null(scene.Brushes[50].EntityId);
            var f = Assert.Single(scene.Brushes[44].Faces);
            Assert.Equal("(-8.25 4 0) (16 4 0) (16 -32 0)", f.Plane);
            Assert.Equal("[1 0 0 4] 0.25", f.UAxis);
            Assert.Equal("[0 -1 0 -2] 0.5", f.VAxis);
            Assert.Equal(new BrushPoint(-8.25f, -32, 0), scene.Brushes[44].PlanePointMin);
            Assert.Equal(new BrushPoint(16, 4, 0), scene.Brushes[44].PlanePointMax);
            Assert.Equal(4, scene.Polygons[45].Length);
            Assert.Equal(new Vector3(-8.25f, -32, 0), scene.Polygons[45][3]);
            Assert.Equal("проп", scene.Entities[100].TargetName);
            Assert.Equal("0 90 0", scene.Entities[100].KeyValues["ANGLES"]);
            Assert.Equal(new Vector3(13, 14, 15), scene.Entities[100].Origin);
            Assert.Empty(scene.Entities[100].Connections);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void DeltasReuseUnchangedObjectsAndLeavePreviousSceneUntouched()
    {
        var original = Start();
        var changed = LiveScene.Decode(original, "next", true, 2, 1, 1, "", Bytes(w => Brush(w, height: 7, owner: 100)));
        Assert.Same(original.Brushes[50], changed.Brushes[50]);
        Assert.Same(original.Polygons[51], changed.Polygons[51]);
        Assert.Same(original.Entities[100], changed.Entities[100]);
        Assert.Equal(0, original.Polygons[45][0].Z);
        Assert.Equal(7, changed.Polygons[45][0].Z);
        Assert.NotSame(original.Brushes[44], changed.Brushes[44]);
        Assert.Same(changed, LiveScene.Decode(changed, "next", true, 2, 1, 0, "", ""));

        var renamed = LiveScene.Decode(changed, "third", true, 2, 1, 1, "", Bytes(w => Entity(w, name: "func_detail")));
        Assert.Equal("func_detail", renamed.Brushes[44].ClassName);
        Assert.Equal("prop_dynamic", changed.Brushes[44].ClassName);
        Assert.Same(changed.Brushes[50], renamed.Brushes[50]);
        var removed = LiveScene.Decode(renamed, "fourth", true, 1, 0, 0,
            Bytes(w => { w.Write(1); w.Write(44); w.Write(2); w.Write(100); }), "");
        Assert.Single(removed.Brushes);
        Assert.Empty(removed.Entities);
        Assert.Single(removed.Polygons);
        Assert.False(removed.Polygons.ContainsKey(45));
        Assert.Equal(2, renamed.Brushes.Count);
    }

    [Fact]
    public void SideIdsMayMoveBetweenReplacedBrushesInAnyRecordOrder()
    {
        var before = Start();
        var after = LiveScene.Decode(before, "next", true, 2, 1, 2, "",
            Bytes(w => { Brush(w, 44, 51, 100); Brush(w, 50, 45); }));
        Assert.Equal(51, after.Brushes[44].Faces[0].Id);
        Assert.Equal(45, after.Brushes[50].Faces[0].Id);
        Assert.Equal(2, after.Polygons.Count);
    }

    [Fact]
    public void RejectsBrokenRevisionCountsKindsAndDuplicateOwnership()
    {
        var before = Start();
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "next", true, 0, 0, 0, "", ""));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(before, "next", true, 2, 1, 0, "", ""));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(before, "start", true, 2, 1, 1, "", Bytes(w => Brush(w))));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "", false, 0, 0, 0, "", ""));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 100001, 0, 0, "", ""));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 1, 0, 1, "", Bytes(w => Brush(w, owner: 100))));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 2, 0, 2, "", Bytes(w => { Brush(w); Brush(w); })));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 2, 0, 2, "", Bytes(w => { Brush(w); Brush(w, 50); })));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 0, 1, 1, "", Bytes(w => { w.Write(9); w.Write(100); })));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(before, "s", true, 2, 0, 0, Bytes(w => { w.Write(2); w.Write(100); }), ""));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(before, "s", true, 2, 1, 0, Bytes(w => { w.Write(1); w.Write(900); }), ""));
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(before, "s", true, 2, 1, 1,
            Bytes(w => { w.Write(1); w.Write(44); }), Bytes(w => Brush(w))));
    }

    [Fact]
    public void RejectsMalformedTruncatedNonfiniteAndInvalidUtf8Payloads()
    {
        string valid = Bytes(w => Brush(w));
        foreach (var bad in new[] { "", "Z0", valid[..^1], valid[..^8], valid + "00", valid[..16] + "02000000" + valid[24..],
            valid[..^8] + "0000C07F", valid[..^8] + "0000807F" })
            Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 1, 0, 1, "", bad));
        string invalidText = Bytes(w => { w.Write(2); w.Write(1); w.Write(0); w.Write(0); Vector(w, 0, 0, 0); w.Write(1); w.Write((byte)255); w.Write(0); });
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 0, 1, 1, "", invalidText));
        string repeatedKeys = Bytes(w => { w.Write(2); w.Write(1); w.Write(0); w.Write(0); Vector(w, 0, 0, 0); Text(w, "prop_dynamic"); w.Write(2); Text(w, "model"); Text(w, "a"); Text(w, "MODEL"); Text(w, "b"); });
        Assert.Throws<InvalidDataException>(() => LiveScene.Decode(null, "s", false, 0, 1, 1, "", repeatedKeys));
    }
}
