using System.Numerics;
using HammerMcp.Core.Maps;
namespace HammerMcp.Tests;

public sealed class WorkshopPlanTests
{
    private static readonly Dictionary<int, VmfBrush> Brushes = new();
    private static readonly Dictionary<int, VmfEntity> Entities = new()
    {
        [200] = new(200, "logic_relay", new Vector3(1, 2, 3), "test", false, false,
            new Dictionary<string, string> { ["targetname"] = "test" })
    };

    [Fact]
    public void InsertPointsRequiresRealOriginsAndValidClassAndFields()
    {
        var e = Entities[200] with { Connections = [new("OnTrigger", "test", "Enable", "", 0, -1)] };
        var plan = WorkshopPlan.Insert([], [e]);
        Assert.Equal(1, plan.Count);
        Assert.Equal(7, BitConverter.ToInt32(Convert.FromHexString(plan.Packet), 4));
        Assert.Empty(plan.Entities);
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { Hidden = true }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { Origin = null }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { HasBrushes = true }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { ClassName = "worldspawn" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { ClassName = "func_detail" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { ClassName = "logic relay" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { Origin = new Vector3(float.NaN) }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], [e with { KeyValues = new Dictionary<string, string> { ["model"] = "*2" } }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([], Enumerable.Repeat(e,257).ToArray()));
    }

    [Fact]
    public void InsertionsAndTextureUpdatesCannotSmuggleGeometryOrInvalidFields()
    {
        var box = Assert.Single(WorkshopPlan.Build(Brushes, Entities,
            new(PrimitivesJson: """[{"kind":"box","origin":[0,0,0],"size":[64,64,64]}]""")).Created);
        var map = new Dictionary<int, VmfBrush> { [box.Id] = box };
        var side = box.Faces[0];
        var change = side with { Material = "dev/dev_measuregeneric01b", UAxis = "[1 0 0 8] 0.25" };
        Assert.Single(WorkshopPlan.Insert([box]).Created);
        var plan = WorkshopPlan.PaintMaterials(map, [change]);
        Assert.Single(plan.Updated);
        Assert.Equal(5, BitConverter.ToInt32(Convert.FromHexString(plan.Packet), 4));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.Insert([box with { EntityId = 3 }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.PaintMaterials(map, [change, change]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.PaintMaterials(map, [change with { Plane = "other" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.PaintMaterials(map, [change with { UAxis = "[1 0 0 8] 0" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.PaintMaterials(map, [change with { VAxis = "[0 1 0 NaN] 1" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.PaintMaterials(map, [change with { Material = "../exterior" }]));
        Assert.Throws<ArgumentException>(() => WorkshopPlan.PaintMaterials(map, [side]));
    }

    [Fact]
    public void VerifyTriangularHullUsingExactVerticesAndRejectWrongCorners()
    {
        var request = new WorkshopRequest(PrimitivesJson: """[{"kind":"rock","origin":[324,0,56],"material":"dev/dev_measuregeneric01"}]""");
        var plan = WorkshopPlan.Build(Brushes, Entities, request);
        var rock = Assert.Single(plan.Created);
        Assert.Equal(24, rock.Faces.Length);
        var before = LiveScene.Decode(null, "start", false, 0, 0, 0, "", "");
        LiveScene Generated(float dx)
        {
            using var buffer = new MemoryStream();
            using var w = new BinaryWriter(buffer);
            w.Write(1); w.Write(801); w.Write(0); w.Write(0); w.Write(rock.Faces.Length);
            int next = 900;
            foreach (var face in rock.Faces)
            {
                w.Write(next++); w.Write(0);
                var material = System.Text.Encoding.UTF8.GetBytes(face.Material);
                w.Write(material.Length); w.Write(material);
                var points = face.Plane.Split([' ', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(n => float.Parse(n, System.Globalization.CultureInfo.InvariantCulture))
                    .Chunk(3).Select(p => new Vector3(p)).ToArray();
                foreach (var p in points) { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); }
                foreach (float n in new float[] { 1, 0, 0, 0, .25f, 0, -1, 0, 0, .25f }) w.Write(n);
                w.Write(points.Length);
                foreach (var p in points) { w.Write(p.X + dx); w.Write(p.Y); w.Write(p.Z); }
            }
            return LiveScene.Decode(null, "next", false, 1, 0, 1, "", Convert.ToHexString(buffer.ToArray()));
        }
        Assert.Equal(new[] { 801 }, plan.Verify(before, Generated(0)));
        Assert.Throws<InvalidDataException>(() => plan.Verify(before, Generated(1)));
    }

    [Fact]
    public void ExtendedEntityOperationsAreExplicitValidatedAndVersioned()
    {
        WorkshopPlan Plan(WorkshopEntity entity) => WorkshopPlan.Build(Brushes, Entities, new(Entities: [entity]));
        var output = new VmfConnection("OnTrigger", "test", "Enable", "", 0, -1);
        var plan = Plan(new(200, DeleteKeys: ["targetname"], ReplaceOutputs: [output]));
        Assert.True(plan.NeedsEntityEdit);
        Assert.Equal(6, BitConverter.ToInt32(Convert.FromHexString(plan.Packet), 4));
        Assert.False(Plan(new(200, AddOutputs: [output])).NeedsEntityEdit);
        Assert.Throws<ArgumentException>(() => Plan(new(200, DeleteKeys: ["targetname"], Set: new() { ["TARGETNAME"] = "new" })));
        Assert.Throws<ArgumentException>(() => Plan(new(200, DeleteKeys: ["missing"])));
        Assert.Throws<ArgumentException>(() => Plan(new(200, DeleteKeys: ["model"])));
        Assert.Throws<ArgumentException>(() => Plan(new(200, ReplaceOutputs: [])));
        Assert.Throws<ArgumentException>(() => Plan(new(200, AddOutputs: [output], ReplaceOutputs: [])));
    }

    [Fact]
    public void OnePacketCombinesBrushCreationAndEntityIo()
    {
        var request = new WorkshopRequest(PrimitivesJson: """[{"kind":"box","origin":[0,0,0],"size":[64,64,64]}]""",
            Entities: [new(200, new() { ["spawnflags"] = "1" }, [0,0,0],
                [new("OnTrigger", "test", "Disable", "arg,1", 0.125f, -1)])]);
        var plan = WorkshopPlan.Build(Brushes, Entities, request);
        Assert.Single(plan.Created);
        Assert.Equal(6, plan.Created[0].Faces.Length);
        Assert.Equal(2, BitConverter.ToInt32(Convert.FromHexString(plan.Packet)));
        Assert.Equal("test", Entities[200].TargetName);
    }

    [Fact]
    public void InvalidOrAmbiguousOperationsAreNeverEncoded()
    {
        foreach (var request in new WorkshopRequest[] {
            new(), new(Entities: [new(200)]), new(Entities: [new(404, Origin:[0,0,0])]),
            new(Entities: [new(200, Origin:[0,0,0]),new(200, Origin:[1,1,1])]),
            new(Entities: [new(200, new() { ["id"]="12" })]),
            new(Entities: [new(200, new() { ["origin"]="12" })]),
            new(Entities: [new(200, new() { ["key"]="bad\nvalue" })]),
            new(Entities: [new(200, Origin:[float.NaN,0,0])]),
            new(Entities: [new(200, AddOutputs:[new("OnTrigger","test","Enable","", -1, 0)])])
        }) Assert.ThrowsAny<ArgumentException>(() => WorkshopPlan.Build(Brushes, Entities, request));
    }
}
