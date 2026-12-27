using HammerMcp.Core.Maps;
using System.Numerics;

namespace HammerMcp.Tests;

public class TerrainPatchTests
{
    [Fact]
    public void EveryPastedSideMustBeFreshIncludingSupportFaces()
    {
        TerrainPatch.VerifyNewSideIds([1, 2, 3], [4, 5]);
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyNewSideIds([1, 2, 3], [4, 2]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyNewSideIds([1, 2], [3, 3]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyNewSideIds([1, 2], [0]));
    }

    private static readonly string Block = """
        world
        {
            "id" "1"
            solid
            {
                "id" "42"
                side
                {
                    "id" "77"
                    "material" "grass"
                }
            }
            solid
            {
                "id" "43"
            }
        }
        """;
    [Fact]
    public void IsolatesOnlyTheRequestedWorldSolid()
    {
        var section = TerrainPatch.Section(Block, [42], [77]);
        Assert.Contains("\"id\" \"42\"", section);
        Assert.DoesNotContain("\"43\"", section);
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(Block, [42, 44], [77]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(Block.Replace("world", "entity"), [42], [77]));
    }

    [Theory]
    [InlineData("\"sides\" \"78 77\"")]
    [InlineData("\"sides\" \"77\"")]
    [InlineData("\"side\" \"77\"")]
    [InlineData("\"groupid\" \"6\"")]
    [InlineData("\"visgroupid\" \"8\"")]
    public void RejectsBoundOrReferencedTerrain(string field)
    {
        var source = field.Contains("groupid") ? Block.Replace("side\n", field + "\nside\n").Replace("side\r\n", field + "\r\nside\r\n")
            : Block + "\nentity\n{\n" + field + "\n}";
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(source, [42], [77]));
    }

    [Fact]
    public void AReplacementMustMatchWorldCoordinatesMaterialPowerAndAlpha()
    {
        var a = new TerrainFace(77, 42, "blend", 2, new Vector3[25], new Vector3[25], new float[25]);
        var b = a with { SideId = 99, BrushId = 100, Alpha = new float[25] };
        Assert.True(TerrainPatch.Equivalent(a, b));
        b.Alpha[11] = 50;
        Assert.False(TerrainPatch.Equivalent(a, b));
        Assert.False(TerrainPatch.Equivalent(a, a with { Points = [Vector3.One] }));
        Assert.False(TerrainPatch.Equivalent(a, a with { Material = "metal" }));
    }

    private static string Definition(int id, string name) =>
        $"visgroup\n{{\n\"name\" \"{name}\"\n\"visgroupid\" \"{id}\"\n}}\n";

    private static string MembershipMap(string first = "8", string second = "8", string? definitions = null)
    {
        string Member(string value) => "editor\n{\n" + (value.Length == 0 ? "" : $"\"visgroupid\" \"{value}\"\n") +
            "\"visgroupshown\" \"1\"\n\"visgroupautoshown\" \"1\"\n}\n";
        return "visgroups\n{\n" + (definitions ?? Definition(8, "Terrain group")) + "}\n" +
            Block.Replace("\"id\" \"42\"", "\"id\" \"42\"\n" + Member(first))
                .Replace("\"id\" \"43\"", "\"id\" \"43\"\n" + Member(second));
    }

    [Fact]
    public void NamedManualVisgroupRequiresExplicitSectionOptIn()
    {
        var source = MembershipMap();
        var group = TerrainPatch.SharedVisgroup(source, [42, 43]);
        Assert.Equal((8, "Terrain group"), group!.Value);
        Assert.Null(TerrainPatch.SharedVisgroup(MembershipMap("", ""), [42, 43]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(source, [42, 43], [77]));
        var section = TerrainPatch.Section(source, [42, 43], [77], allowedVisgroupId: 8);
        Assert.Contains("\"visgroupid\" \"8\"", section);
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(source, [42], [77], allowedVisgroupId: 9));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(source, [42], [77], allowedVisgroupId: 0));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(source.Replace("\"visgroupshown\"", "\"groupid\" \"5\"\n\"visgroupshown\""), [42], [77], allowedVisgroupId: 8));
    }

    [Theory]
    [InlineData("8", "")]
    [InlineData("", "8")]
    [InlineData("8", "9")]
    [InlineData("broken", "broken")]
    public void SharedVisgroupRefusesMixedOrMalformedMembership(string first, string second)
    {
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap(first, second), [42, 43]));
    }

    [Fact]
    public void SharedVisgroupRefusesMultipleMembershipsAndUnsafeDefinitions()
    {
        var map = MembershipMap();
        var duplicate = map.Replace("\"visgroupshown\"", "\"visgroupid\" \"8\"\n\"visgroupshown\"");
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(duplicate, [42, 43]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.Section(duplicate, [42], [77], allowedVisgroupId: 8));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap(definitions: ""), [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap(definitions: Definition(8, "")), [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap(definitions: Definition(8, "Terrain group") + Definition(9, "tERRAIN GROUP")), [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap(definitions: Definition(8, "Terrain group") + Definition(8, "Other")), [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(map.Replace("\"visgroupshown\"", "\"groupid\" \"3\"\n\"visgroupshown\""), [42]));
    }

    [Fact]
    public void SharedVisgroupRefusesHiddenEntityMissingAndDuplicateTargets()
    {
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap().Replace("world", "entity"), [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap().Replace("\"visgroupshown\" \"1\"", "\"visgroupshown\" \"0\""), [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(MembershipMap().Replace("\"visgroupautoshown\" \"1\"", "\"visgroupautoshown\" \"0\""), [42]));
        var source = MembershipMap();
        int at = source.IndexOf("world", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(source[..at] + "hidden\n{\n" + source[at..] + "\n}\n", [42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(source, [999]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(source, [42, 42]));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.SharedVisgroup(source.Replace("\"id\" \"43\"", "\"id\" \"42\""), [42]));
    }

    [Fact]
    public void SharedVisgroupReadsNestedDefinitionsWithoutBuildingAFullMetadataTree()
    {
        var definitions = "visgroup\n{\n\"name\" \"Parent\"\n\"visgroupid\" \"7\"\n" + Definition(8, "Terrain group") + "}\n";
        Assert.Equal((8, "Terrain group"), TerrainPatch.SharedVisgroup(MembershipMap(definitions: definitions), [42, 43])!.Value);
    }

    [Fact]
    public void UngroupedTemporarySectionRemovesOnlyMembershipAndKeepsOtherBytes()
    {
        var section = TerrainPatch.Section(MembershipMap(), [42, 43], [77], allowedVisgroupId: 8);
        var wanted = section.Replace("\"visgroupid\" \"8\"\n", "");
        Assert.Equal(wanted, TerrainPatch.UngroupedSection(section));
        Assert.Contains("\"visgroupshown\" \"1\"", TerrainPatch.UngroupedSection(section));
        string inline = "world { solid { \"id\" \"42\" editor { \"color\" \"8 8 8\" \"visgroupid\" \"8\" \"visgroupshown\" \"1\" } extension { \"visgroupid\" \"retained\" } } }";
        Assert.Equal(inline.Replace("\"visgroupid\" \"8\"", ""), TerrainPatch.UngroupedSection(inline));
        var crlf = section.Replace("\r\n", "\n").Replace("\n", "\r\n");
        Assert.Equal(crlf.Replace("\"visgroupid\" \"8\"\r\n", ""), TerrainPatch.UngroupedSection(crlf));
    }

    private const string TopMetadata = """
        side
        {
            "id" "77"
            "plane" "(0 4 0) (4 4 0) (4 0 0)"
            "material" "nature/blend"
            "uaxis" "[1 0 0 12] 0.25"
            "vaxis" "[0 -1 0 8] 0.5"
            "rotation" "0"
            "lightmapscale" "16"
            "smoothing_groups" "1"
            vertices_plus { "v" "0 0 0" }
            dispinfo
            {
                "power" "2"
                "startposition" "[0 0 0]"
                "flags" "0"
                "elevation" "0"
                "subdiv" "0"
                normals { "row0" "0 0 1" }
                distances { "row0" "0" }
                offsets { "row0" "0 0 0" }
                alphas { "row0" "0" }
                offset_normals { "row0" "0 0 1" }
                triangle_tags { "row0" "9 9" }
                allowed_verts { "10" "-1 -1 -1 -1 -1 -1 -1 -1 -1 -1" }
                multiblend { "row0" "1 0 0 0" }
                extension { "id" "701" "label" "keep  exact" offsets { "custom" "retain" } }
            }
        }
        """;
    [Fact]
    public void OffsetNormalVerificationAcceptsOnlyHammerExportRounding()
    {
        string With(string value) => Metadata().Replace("offset_normals { \"row0\" \"0 0 1\" }",
            $"offset_normals {{ \"row0\" \"0.013601 -0.0464434 {value}\" }}");
        Dictionary<int, int> ids = new() { [42] = 42 };
        TerrainPatch.VerifyMetadata(With("0.99882835"), With("0.998828"), ids);
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(With("0.99882835"), With("0.99882"), ids));
    }

    private const string BottomMetadata = """
        side
        {
            "id" "78"
            "plane" "(0 0 -16) (4 0 -16) (4 4 -16)"
            "material" "tools/toolsnodraw"
            "uaxis" "[0 1 0 3] 0.25"
            "vaxis" "[0 0 -1 4] 0.5"
            "lightmapscale" "32"
            "smoothing_groups" "0"
        }
        """;
    private static string Metadata(string top = TopMetadata, string bottom = BottomMetadata, bool reversed = false) =>
        "versioninfo { \"mapversion\" \"1\" } world { \"id\" \"1\" \"classname\" \"worldspawn\" solid { \"id\" \"42\" " +
        (reversed ? bottom + top : top + bottom) + "\neditor { \"color\" \"1 2 3\" \"visgroupshown\" \"1\" } " +
        "extension { \"mode\" \"retained\" \"entry\" \"first\" \"entry\" \"second\" } } }";

    [Fact]
    public void MetadataIgnoresRenumberingSideOrderGeometryEncodingAndEditorColor()
    {
        var actual = Metadata(reversed: true).Replace("\"id\" \"42\"", "\"id\" \"142\"")
            .Replace("\"id\" \"77\"", "\"id\" \"177\"").Replace("\"id\" \"78\"", "\"id\" \"178\"")
            .Replace("\"color\" \"1 2 3\"", "\"color\" \"9 8 7\"")
            .Replace("(0 4 0) (4 4 0) (4 0 0)", "(4 4 0.000001) (4 0 0.000001) (0 0 0.000001)")
            .Replace("vertices_plus { \"v\" \"0 0 0\" }", "vertices_plus { \"v\" \"4 4 0\" \"v\" \"4 0 0\" }")
            .Replace("distances { \"row0\" \"0\" }", "distances { \"row0\" \"4 5 6\" }")
            .Replace("offsets { \"row0\" \"0 0 0\" }", "offsets { \"row0\" \"1 2 3\" }")
            .Replace("alphas { \"row0\" \"0\" }", "alphas { \"row0\" \"255\" }")
            .Replace("0.25\"", "0.250000\"");
        TerrainPatch.VerifyMetadata(Metadata(), actual, new Dictionary<int, int> { [42] = 142 });
    }

    [Theory]
    [InlineData("\"flags\" \"0\"", "\"flags\" \"1\"")]
    [InlineData("\"subdiv\" \"0\"", "\"subdiv\" \"1\"")]
    [InlineData("\"elevation\" \"0\"", "\"elevation\" \"2\"")]
    [InlineData("\"power\" \"2\"", "\"power\" \"3\"")]
    [InlineData("triangle_tags { \"row0\" \"9 9\" }", "triangle_tags { \"row0\" \"9 1\" }")]
    [InlineData("\"10\" \"-1 -1 -1 -1 -1 -1 -1 -1 -1 -1\"", "\"10\" \"-1 -1 -1 -1 -1 -1 -1 -1 -1 0\"")]
    [InlineData("multiblend { \"row0\" \"1 0 0 0\" }", "multiblend { \"row0\" \"0 1 0 0\" }")]
    [InlineData("offset_normals { \"row0\" \"0 0 1\" }", "offset_normals { \"row0\" \"0 1 0\" }")]
    [InlineData("\"label\" \"keep  exact\"", "\"label\" \"keep exact\"")]
    [InlineData("\"id\" \"701\"", "\"id\" \"702\"")]
    [InlineData("offsets { \"custom\" \"retain\" }", "offsets { \"custom\" \"lost\" }")]
    [InlineData("\"lightmapscale\" \"32\"", "\"lightmapscale\" \"16\"")]
    [InlineData("\"smoothing_groups\" \"1\"", "\"smoothing_groups\" \"2\"")]
    [InlineData("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsclip\"")]
    [InlineData("\"visgroupshown\" \"1\"", "\"visgroupshown\" \"0\"")]
    [InlineData("\"mode\" \"retained\"", "\"mode\" \"changed\"")]
    public void MetadataRejectsChangesAcrossEverySideAndUnknownNestedBlock(string wanted, string actual)
    {
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata().Replace(wanted, actual),
            new Dictionary<int, int> { [42] = 42 }));
    }

    [Fact]
    public void MetadataKeepsUvBoundToItsPlaneAndPreservesRepeatedUnknownValues()
    {
        var swapped = Metadata().Replace("[1 0 0 12] 0.25", "TEMP").Replace("[0 1 0 3] 0.25", "[1 0 0 12] 0.25").Replace("TEMP", "[0 1 0 3] 0.25");
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), swapped, new Dictionary<int, int> { [42] = 42 }));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata().Replace("\"entry\" \"first\"", ""), new Dictionary<int, int> { [42] = 42 }));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata().Replace("\"entry\" \"first\" \"entry\" \"second\"", "\"entry\" \"second\" \"entry\" \"first\""), new Dictionary<int, int> { [42] = 42 }));
    }

    [Fact]
    public void MetadataDoesNotDiscardUnknownDataInsideGeometryChannels()
    {
        var wanted = ReplaceFirst(Metadata(), "normals { \"row0\" \"0 0 1\" }", "normals { \"row0\" \"0 0 1\" \"customweight\" \"7\" extension { \"state\" \"retained\" } }");
        var map = new Dictionary<int, int> { [42] = 42 };
        TerrainPatch.VerifyMetadata(wanted, ReplaceFirst(wanted, "normals { \"row0\" \"0 0 1\"", "normals { \"row0\" \"0 1 0\""), map);
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(wanted, wanted.Replace("\"customweight\" \"7\"", ""), map));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(wanted, wanted.Replace("\"state\" \"retained\"", "\"state\" \"lost\""), map));
        static string ReplaceFirst(string text, string from, string to)
        {
            int at = text.IndexOf(from, StringComparison.Ordinal);
            return text[..at] + to + text[(at + from.Length)..];
        }
    }

    [Fact]
    public void MetadataRequiresExactlyTheMappedSolidsAndAllSides()
    {
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata(bottom: ""), new Dictionary<int, int> { [42] = 42 }));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata(), new Dictionary<int, int>()));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata(), new Dictionary<int, int> { [99] = 42 }));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata(), new Dictionary<int, int> { [42] = 99 }));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata() + "}", new Dictionary<int, int> { [42] = 42 }));
        Assert.Throws<InvalidDataException>(() => TerrainPatch.VerifyMetadata(Metadata(), Metadata().Replace("\"id\" \"42\"", "\"id\" \"42\" \"id\" \"43\""), new Dictionary<int, int> { [42] = 42 }));
    }
}
