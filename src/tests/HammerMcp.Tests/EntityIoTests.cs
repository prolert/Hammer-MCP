using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class EntityIoTests
{
    private const string Map = "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\n";
    private const string Relay = "entity\n{\n\"id\" \"10\"\n\"classname\" \"logic_relay\"\n\"targetname\" \"relay\"\n\"origin\" \"0 0 0\"\nconnections\n{\n\"OnTrigger\" \"door,Open,,0,-1\"\n\"OnTrigger\" \"door,Close,,1,-1\"\n}\neditor { \"color\" \"0 0 255\" }\n}\n";
    private static string Target(int id, string name, bool hidden = false) => (hidden ? "hidden { " : "") +
        $"entity {{ \"id\" \"{id}\" \"classname\" \"info_target\" \"targetname\" \"{name}\" \"origin\" \"128 0 0\" }}\n" + (hidden ? "}\n" : "");

    [Fact]
    public void GraphPreservesDuplicateOutputsAndResolvesAllDuplicateTargetnames()
    {
        var entities = EntityIo.Read(Map + Relay + Target(20, "door") + Target(21, "door"));
        var graph = EntityIo.Query(entities, entityId: 10, direction: "outbound");
        Assert.Equal(2, graph.Total);
        Assert.Equal([0, 1], graph.Edges.Select(e => e.OutputIndex));
        Assert.All(graph.Edges, edge => Assert.Equal([20, 21], edge.TargetIds));
        Assert.All(graph.Edges, edge => Assert.Equal("OnTrigger", edge.Connection.Output));
        Assert.Equal("relay", Assert.Single(graph.SelectedEntities).TargetName);
        Assert.All(graph.Edges, edge => Assert.Equal(["door", "door"], edge.Targets.Select(e => e.TargetName)));
        Assert.Equal(2, EntityIo.Query(entities, targetname: "door", direction: "inbound").Total);
    }

    [Fact]
    public void RuntimeTargetsWildcardsAndHiddenEntitiesAreReportedExplicitly()
    {
        var relay = Relay.Replace("door,Open", "!self,Open").Replace("door,Close", "door*,Close");
        var entities = EntityIo.Read(Map + relay + Target(20, "doorA") + Target(21, "doorB", true));
        var graph = EntityIo.Query(entities, entityId: 10);
        Assert.Equal([10], graph.Edges[0].TargetIds);
        Assert.Equal([20], graph.Edges[1].TargetIds);
        Assert.Equal([20, 21], EntityIo.Query(entities, entityId: 10, includeHidden: true).Edges[1].TargetIds);
        var runtime = EntityIo.Query(EntityIo.Read(Map + Relay.Replace("door,Open", "!activator,Open")), entityId: 10);
        Assert.Empty(runtime.Edges[0].TargetIds);
        Assert.Equal("runtime-token", runtime.Edges[0].Resolution);
    }

    [Fact]
    public void EditingKeysPositionAndOutputsPreservesUnrelatedBlocksExactly()
    {
        const string editor = "editor { \"color\" \"0 0 255\" }";
        var source = Map + Relay.Replace("connections\n", "\"old\" \"delete me\"\nconnections\n") + Target(20, "door");
        var (text, report) = EntityIo.Apply(source, "[{\"entityId\":10,\"set\":{\"targetname\":\"relay_new\",\"message\":\"ordinary text\"},\"deleteKeys\":[\"old\"],\"position\":[1,2,3],\"outputs\":[{\"action\":\"replace\",\"index\":0,\"output\":\"OnTrigger\",\"target\":\"door\",\"input\":\"SetText\",\"parameter\":\"one,two\",\"delay\":0.25,\"timesToFire\":1},{\"action\":\"remove\",\"index\":1},{\"action\":\"add\",\"output\":\"OnTrigger\",\"target\":\"!self\",\"input\":\"Enable\"}]}]");
        Assert.StartsWith(Map, text);
        Assert.EndsWith(Target(20, "door"), text);
        Assert.Contains(editor, text);
        Assert.DoesNotContain("\"old\"", text);
        var edited = Assert.Single(EntityIo.Read(text), e => e.Id == 10);
        Assert.Equal(new Vector3(1, 2, 3), edited.Origin);
        Assert.Equal("relay_new", edited.TargetName);
        Assert.Equal("ordinary text", edited.KeyValues["message"]);
        Assert.Equal(2, edited.Connections.Count);
        Assert.Equal("one,two", edited.Connections[0].Parameter);
        Assert.Equal(0.25f, edited.Connections[0].Delay);
        Assert.Contains('\u001b', text);
        Assert.Equal((1, 2, 1, 1, 1, 1, 1), (report.Entities, report.KeySets, report.KeyDeletes, report.Positions, report.OutputsAdded, report.OutputsReplaced, report.OutputsRemoved));
        Assert.Equal([10], report.EntityIds);
    }

    [Fact]
    public void AddsFirstConnectionBlockAndRetainsDuplicateAddedOutputs()
    {
        var (text, report) = EntityIo.Apply(Map + Target(20, "door"), "[{\"entityId\":20,\"outputs\":[{\"action\":\"add\",\"output\":\"OnUser1\",\"target\":\"!self\",\"input\":\"Enable\"},{\"action\":\"add\",\"output\":\"OnUser1\",\"target\":\"!self\",\"input\":\"Disable\"}]}]");
        Assert.Equal(2, report.OutputsAdded);
        Assert.Equal(["Enable", "Disable"], Assert.Single(EntityIo.Read(text)).Connections.Select(c => c.Input));
    }

    [Fact]
    public void DirectKeyOutputsParticipateInStableOriginalIndices()
    {
        var source = Map + Relay.Replace("connections\n", "\"OnUser1\" \"door,Enable,,0,-1\"\nconnections\n");
        Assert.Equal(["OnUser1", "OnTrigger", "OnTrigger"], EntityIo.Query(EntityIo.Read(source)).Edges.Select(e => e.Connection.Output));
        var (text, _) = EntityIo.Apply(source, "[{\"entityId\":10,\"outputs\":[{\"action\":\"remove\",\"index\":0},{\"action\":\"remove\",\"index\":2}]}]");
        Assert.Equal("Open", Assert.Single(Assert.Single(EntityIo.Read(text)).Connections).Input);
    }

    [Fact]
    public void NoOpBatchKeepsEveryCharacterAndPaginationIsStable()
    {
        var source = Map + Relay;
        Assert.Equal(source, EntityIo.Apply(source, "[{\"entityId\":10,\"set\":{\"targetname\":\"relay\"},\"deleteKeys\":[\"missing\"]}]").Text);
        var page = EntityIo.Query(EntityIo.Read(source), offset: 1, limit: 1);
        Assert.Equal(2, page.Total);
        Assert.Equal(1, Assert.Single(page.Edges).OutputIndex);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("[{\"entityId\":999,\"set\":{\"x\":\"1\"}}]")]
    [InlineData("[{\"entityId\":10,\"set\":{\"id\":\"99\"}}]")]
    [InlineData("[{\"entityId\":10,\"deleteKeys\":[\"classname\"]}]")]
    [InlineData("[{\"entityId\":10,\"position\":[0,1]}]")]
    [InlineData("[{\"entityId\":10,\"position\":[20000,0,0]}]")]
    [InlineData("[{\"entityId\":10,\"set\":{\"x\":\"1\"},\"deleteKeys\":[\"x\"]}]")]
    [InlineData("[{\"entityId\":10,\"outputs\":[{\"action\":\"remove\",\"index\":99}]}]")]
    [InlineData("[{\"entityId\":10,\"outputs\":[{\"action\":\"remove\",\"index\":0},{\"action\":\"remove\",\"index\":0}]}]")]
    [InlineData("[{\"entityId\":10,\"outputs\":[{\"action\":\"add\",\"output\":\"OnTrigger\",\"target\":\"door\",\"input\":\"Open\",\"delay\":-1}]}]")]
    [InlineData("[{\"entityId\":10,\"outputs\":[{\"action\":\"add\",\"output\":\"OnTrigger\",\"target\":\"door\",\"input\":\"Open\",\"parameter\":\"injected\\u001bfield\"}]}]")]
    [InlineData("[{\"entityId\":10,\"typo\":1}]")]
    public void InvalidBatchIsRejected(string json) => Assert.ThrowsAny<ArgumentException>(() => EntityIo.Apply(Map + Relay, json));

    [Fact]
    public void AmbiguousIdsAndBrushPositionChangesAreRefused()
    {
        Assert.Throws<InvalidDataException>(() => EntityIo.Read(Map + Relay + Relay));
        Assert.Throws<InvalidDataException>(() => EntityIo.Apply(Map + Relay.Replace("connections\n", "solid { \"id\" \"100\" }\nconnections\n"), "[{\"entityId\":10,\"position\":[1,2,3]}]"));
    }

    [Fact]
    public void InvalidGraphSelectorsCannotSilentlySelectEverything()
    {
        var entities = EntityIo.Read(Map + Relay);
        Assert.Throws<ArgumentException>(() => EntityIo.Query(entities, entityId: 10, targetname: "relay"));
        Assert.Throws<ArgumentException>(() => EntityIo.Query(entities, direction: "typo"));
        Assert.Throws<ArgumentOutOfRangeException>(() => EntityIo.Query(entities, limit: 501));
        Assert.Throws<KeyNotFoundException>(() => EntityIo.Query(entities, entityId: 999));
    }

    [Fact]
    public void ScalarSetCannotOverlapAnExistingDirectOutputEdit()
    {
        var source = Map + Relay.Replace("connections\n", "\"OnUser1\" \"door,Enable,,0,-1\"\nconnections\n");
        Assert.Throws<ArgumentException>(() => EntityIo.Apply(source, "[{\"entityId\":10,\"set\":{\"OnUser1\":\"plain value\"},\"outputs\":[{\"action\":\"remove\",\"index\":0}]}]"));
    }

    [Fact]
    public void LargeTargetnameGroupsAreCountedButResponseIsBounded()
    {
        var targets = Enumerable.Range(20, 600).Select(id => new VmfEntity(id, "info_target", Vector3.Zero, "door", false, false, new Dictionary<string, string>()));
        var sender = Assert.Single(EntityIo.Read(Map + Relay));
        var graph = EntityIo.Query(targets.Prepend(sender), entityId: 10);
        Assert.All(graph.Edges, edge =>
        {
            Assert.Equal(600, edge.TargetCount);
            Assert.Equal(500, edge.TargetIds.Length);
            Assert.Equal(500, edge.Targets.Count);
            Assert.True(edge.TargetsTruncated);
        });
        Assert.Equal(2, EntityIo.Query(targets.Prepend(sender), entityId: 619, direction: "inbound").Total);
    }

    [Theory]
    [InlineData("[{\"entityId\":10,\"set\":{\"message\":\"quoted \\\"text\\\"\"}}]")]
    [InlineData("[{\"entityId\":10,\"outputs\":[{\"action\":\"add\",\"output\":\"OnTrigger\",\"target\":\"door\",\"input\":\"SetText\",\"parameter\":\"quoted \\\"text\\\"\"}]}]")]
    public void EmbeddedQuotesCannotProduceNonportableSourceEntityValues(string json) =>
        Assert.Throws<ArgumentException>(() => EntityIo.Apply(Map + Relay, json));

    [Fact]
    public void OrdinaryBackslashesAreNotDoubledInTheGeneratedVmf()
    {
        var (text, _) = EntityIo.Apply(Map + Relay, "[{\"entityId\":10,\"set\":{\"message\":\"folder\\\\file\"}}]");
        Assert.Contains("\"message\" \"folder\\file\"", text);
        Assert.Equal("folder\\file", Assert.Single(EntityIo.Read(text)).KeyValues["message"]);
    }
}
