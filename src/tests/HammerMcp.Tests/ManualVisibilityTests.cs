using System.Buffers.Binary;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class ManualVisibilityTests
{
    private static string Packet(params (int Depth, int State, bool Leaf, bool OnScreen, string Name)[] rows)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.Unicode, leaveOpen: true);
        writer.Write(rows.Length);
        foreach (var row in rows)
        {
            writer.Write(row.Depth); writer.Write(row.State); writer.Write(row.Leaf ? 1 : 0); writer.Write(row.OnScreen ? 1 : 0);
            var name = Encoding.Unicode.GetBytes(row.Name); writer.Write(name.Length); writer.Write(name);
        }
        writer.Flush();
        return Convert.ToHexString(buffer.ToArray());
    }
    private static string Field(string hex, int offset, int value)
    {
        var bytes = Convert.FromHexString(hex); BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
        return Convert.ToHexString(bytes);
    }

    [Fact]
    public void ParseRetainsUnicodePreorderAndExactCheckboxState()
    {
        var snapshot = ManualVisibility.Parse(Packet((0, 3, false, true, "Folder"), (1, 1, true, true, "дерево 🌳"),
            (1, 15, false, false, "Nested"), (2, 0, true, false, "Rock"), (0, 2, true, true, "Other")), "scene-r1");
        Assert.Equal(5, snapshot.Groups.Length);
        Assert.Equal(new ManualGroup(1, "дерево 🌳", 1, 1, true, true), snapshot.Groups[1]);
        Assert.Equal(new ManualGroup(3, "Rock", 2, 0, true, false), snapshot.Groups[3]);
        Assert.Equal(4, snapshot.RequireLeaf("Other", snapshot.Revision).Index);
    }

    [Fact]
    public void RevisionPinsBothSceneAndExactVisibilityPayload()
    {
        var first = ManualVisibility.Parse(Packet((0, 1, true, true, "A")), "scene-r1");
        Assert.Equal(first.Revision, ManualVisibility.Parse(Packet((0, 1, true, true, "A")), "scene-r1").Revision);
        Assert.NotEqual(first.Revision, ManualVisibility.Parse(Packet((0, 1, true, true, "A")), "scene-r2").Revision);
        Assert.NotEqual(first.Revision, ManualVisibility.Parse(Packet((0, 2, true, true, "A")), "scene-r1").Revision);
        Assert.Throws<InvalidOperationException>(() => first.RequireLeaf("A", first.Revision.ToUpperInvariant()));
        Assert.Equal("ebf991f408db87d9f0a63b1ae6a5642f064adc52e4bfc57df50cc1ea6e96751c",
            ManualVisibility.Parse("00000000", "scene-r1").Revision);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RequireLeafAcceptsOnlyAnExactUniqueVisibleSupportedLeaf(int state)
    {
        var snapshot = ManualVisibility.Parse(Packet((0, state, true, true, "Detail")), "scene-r1");
        Assert.Equal("Detail", snapshot.RequireLeaf("Detail", snapshot.Revision).Name);
        Assert.Throws<InvalidOperationException>(() => snapshot.RequireLeaf("detail", snapshot.Revision));
        Assert.Throws<InvalidOperationException>(() => snapshot.RequireLeaf("Detail", "old-revision"));
        Assert.Throws<InvalidOperationException>(() => snapshot.RequireLeaf("Missing", snapshot.Revision));
    }

    [Fact]
    public void RequireLeafRejectsCaseInsensitiveAmbiguityEvenWithAnExactMatch()
    {
        foreach (string other in new[] { "Detail", "DETAIL" })
        {
            var snapshot = ManualVisibility.Parse(Packet((0, 1, true, true, "Detail"), (0, 2, true, true, other)), "scene-r1");
            Assert.Throws<InvalidOperationException>(() => snapshot.RequireLeaf("Detail", snapshot.Revision));
        }
    }

    [Fact]
    public void RequireLeafRejectsFoldersOffscreenItemsAndUnsupportedStates()
    {
        var snapshot = ManualVisibility.Parse(Packet((0, 1, false, true, "Folder"), (1, 1, true, false, "Offscreen"),
            (1, 3, true, true, "Mixed"), (1, 0, true, true, "NoCheckbox")), "scene-r1");
        foreach (string name in new[] { "Folder", "Offscreen", "Mixed", "NoCheckbox" })
            Assert.Throws<InvalidOperationException>(() => snapshot.RequireLeaf(name, snapshot.Revision));
    }

    [Theory]
    [InlineData(4, -1)]
    [InlineData(4, 1)]
    [InlineData(4, 65)]
    [InlineData(8, -1)]
    [InlineData(8, 16)]
    [InlineData(12, -1)]
    [InlineData(12, 2)]
    [InlineData(16, -1)]
    [InlineData(16, 2)]
    [InlineData(20, -1)]
    [InlineData(20, 0)]
    [InlineData(20, 1)]
    [InlineData(20, 3)]
    [InlineData(20, 1022)]
    [InlineData(20, int.MaxValue)]
    public void ParseRejectsInvalidNumericFields(int offset, int value) =>
        Assert.Throws<InvalidDataException>(() => ManualVisibility.Parse(Field(Packet((0, 1, true, true, "A")), offset, value), "scene-r1"));

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("GG")]
    [InlineData("FFFFFFFF")]
    [InlineData("01100000")]
    [InlineData("01000000")]
    [InlineData("0000000000")]
    public void ParseRejectsMalformedHexCountAndTrailingData(string input) =>
        Assert.Throws<InvalidDataException>(() => ManualVisibility.Parse(input, "scene-r1"));

    [Fact]
    public void ParseRejectsEveryTruncatedPacketPrefix()
    {
        var hex = Packet((0, 1, true, true, "A"));
        for (int length = 0; length < hex.Length; length++)
            Assert.Throws<InvalidDataException>(() => ManualVisibility.Parse(hex[..length], "scene-r1"));
    }

    [Theory]
    [InlineData("0000")]
    [InlineData("00D8")]
    [InlineData("00DC")]
    public void ParseRejectsNulAndInvalidUtf16(string nameBytes)
    {
        string prefix = Packet((0, 1, true, true, "A"))[..48];
        Assert.Throws<InvalidDataException>(() => ManualVisibility.Parse(prefix + nameBytes, "scene-r1"));
    }

    [Fact]
    public void ParseChecksPreorderDepthAndLeafHierarchyConsistency()
    {
        var invalid = new[] { Packet((0, 1, false, true, "EmptyFolder")),
            Packet((0, 1, true, true, "Leaf"), (1, 1, true, true, "Child")),
            Packet((0, 1, false, true, "Parent"), (2, 1, true, true, "Jump")),
            Packet((0, 1, false, true, "Parent"), (1, 1, false, true, "EmptyChild"), (0, 1, true, true, "Next")) };
        foreach (var hex in invalid) Assert.Throws<InvalidDataException>(() => ManualVisibility.Parse(hex, "scene-r1"));
    }

    [Fact]
    public void ParseAcceptsEmptyAndMaximumBoundedSnapshots()
    {
        Assert.Empty(ManualVisibility.Parse("00000000", "scene-r1").Groups);
        Assert.Equal(4096, ManualVisibility.Parse(Packet(Enumerable.Range(0, 4096)
            .Select(i => (0, 1, true, true, "G" + i)).ToArray()), "scene-r1").Groups.Length);
        var deepest = Enumerable.Range(0, 65).Select(i => (i, 1, i == 64, true, "G" + i)).ToArray();
        Assert.Equal(64, ManualVisibility.Parse(Packet(deepest), "scene-r1").Groups[^1].Depth);
        string longest = new('X', 510);
        Assert.Equal(longest, Assert.Single(ManualVisibility.Parse(Packet((0, 1, true, true, longest)), "scene-r1").Groups).Name);
    }

    [Fact]
    public void NullArgumentsAreRefusedAndReturnedArrayCannotChangeValidatedTargets()
    {
        Assert.ThrowsAny<ArgumentException>(() => ManualVisibility.Parse(null!, "scene-r1"));
        Assert.ThrowsAny<ArgumentException>(() => ManualVisibility.Parse("00000000", null!));
        var snapshot = ManualVisibility.Parse(Packet((0, 1, true, true, "A")), "scene-r1");
        Assert.ThrowsAny<ArgumentException>(() => snapshot.RequireLeaf(null!, snapshot.Revision));
        Assert.ThrowsAny<ArgumentException>(() => snapshot.RequireLeaf("A", null!));
        snapshot.Groups[0] = new(0, "B", 0, 1, true, true);
        Assert.Equal("A", snapshot.RequireLeaf("A", snapshot.Revision).Name);
    }
}
