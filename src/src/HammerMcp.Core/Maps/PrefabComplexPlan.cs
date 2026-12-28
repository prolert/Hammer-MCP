using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record PrefabComplexGroup(int SourceId, int PreviewId, int? ParentId, int[] ObjectIds);
public sealed record PrefabComplexEntity(int SourceId, int PreviewId, string ClassName, string? TargetName,
    BrushPoint? Origin, IReadOnlyDictionary<string,string> KeyValues, VmfConnection[] Outputs)
{
    public bool Hidden { get; init; }
}
public sealed record PrefabComplexBrush(int SourceId, int PreviewId, bool Hidden, BrushPoint Min, BrushPoint Max, VmfBrushFace[] Faces);
public sealed record PrefabComplexReport(int Brushes, int Entities, int Groups, int VisGroups, int Outputs,
    IReadOnlyDictionary<int,int> IdMap, IReadOnlyDictionary<int,int> VisGroupIdMap,
    IReadOnlyList<PrefabComplexGroup> GroupDefinitions, bool LiveCommitAvailable, bool PreviewIdsOnly, string[] Validation)
{
    public IReadOnlyDictionary<string,string> TargetNames { get; init; } = new Dictionary<string,string>();
    public PrefabComplexEntity[] EntityDefinitions { get; init; } = [];
    public PrefabComplexBrush[] BrushDefinitions { get; init; } = [];
    public IReadOnlyList<VisGroupInfo> VisGroupDefinitions { get; init; } = [];
    public BrushPoint Translation { get; init; }
    public int ObservedMaxId { get; init; }
    public string[] CommitBlockers { get; init; } = [
        "The existing targeted Hammer Copy/Paste command overwrites the system clipboard. No lossless native/OLE/delayed-format ownership transaction is implemented.",
        "The typed native route creates ungrouped world brushes and point entities only. Editor group/VisGroup creation and arbitrary metadata preservation are unavailable.",
        "Live snapshots do not expose group/VisGroup hierarchy; exact post-paste membership/metadata and Undo verification are not available."
    ];
    public string[] IntegrationPlan { get; init; } = [
        "Add a build-gated adapter operation importing this verified VMF from an owned in-memory buffer through Hammer's own document import/paste implementation, without writing or reading the system clipboard.",
        "Bind the active document, native revision and preview payload hash on Hammer's UI thread before allocating any objects; never synthesize global keyboard/mouse input or open/replace the target map.",
        "Expose actual created brush, side, entity, group and VisGroup IDs plus complete memberships and I/O; compare the new objects and every unchanged original against this preview.",
        "Record and validate native Undo/Redo on a disposable mixed prefab fixture, refuse unsupported metadata before dispatch, and return inspect rather than blindly retrying any partially dispatched operation."
    ];
    public string[] Limitations { get; init; } = [
        "Preparation is in-memory only. A separate capability/preflight/SHA-guarded request may insert the supported native subset; groups and unsupported metadata remain preview-only.",
        "IDs are collision-free within this preview and above observed live IDs, not predictions of Hammer-assigned IDs. Existing live group IDs are not observable.",
        "Supports closed planar world brushes, point entities with closed supported I/O/target dependencies, editor groups and manual VisGroups. Brush entities, displacements, instances, scripts and unclassified dependencies are refused.",
        "Translation with UV lock only. FGD semantics, game assets, engine limits, compile/runtime behavior and native paste/Undo are not certified.",
        "Formatting/comments are normalized away. Object/editor/side scalar metadata and supported group hierarchy remain in the returned fragment."
    ];
}
public sealed record PrefabEditorNormalization(string Kind,int SourceId,int? RootGroupId,string Before,string After);
public sealed record PrefabTextureDimensions(int Width,int Height);
public sealed record PrefabComplexPrepared(string Vmf, string PreviewHash, PrefabComplexReport Report)
{
    public PrefabEditorNormalization[] EditorNormalizations { get; init; } = [];
}

/// <summary>Verifiable clipboard-free preparation; deliberately does not dispatch an unsafe paste.</summary>
public static class PrefabComplexPlan
{
    public const int MaxBytes = 2 * 1024 * 1024;
    private sealed record Membership(int? GroupId, int[] VisGroups);

    public static PrefabComplexPrepared Create(string text, string nameSpace, Vector3 anchor, Vector3 position,
        IEnumerable<string>? occupiedTargetNames = null, int observedMaxId = 0)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) throw new InvalidDataException("Complex prefab preview exceeds the 2 MiB input budget.");
        Position(anchor); Position(position);
        if (observedMaxId < 0) throw new ArgumentOutOfRangeException(nameof(observedMaxId));
        var source = PrefabDocument.Parse(text);
        var objects = source.Objects();
        if (objects.Count is < 1 or > 256 || objects.Any(o => o.Owner is not null))
            throw new InvalidDataException("Preview supports 1..256 world brushes and point entities; brush entities are unsupported.");
        if (objects.Where(o => o.Node.Is("entity")).SelectMany(o => o.Node.Children)
            .Any(n => (n.Is("side") || n.Is("sideid") || n.Is("sideids")) && !string.IsNullOrWhiteSpace(n.Value)))
            throw new InvalidDataException("Entity face-ID references are unsupported and cannot be left dangling after remapping.");
        if (source.Root.Children.Where(n => n.Is("cordons")).Any(n => n.Get("active") is { } active && active != "0"))
            throw new InvalidDataException("Active cordons are map-global dependencies and cannot be inserted as a prefab.");
        var groups = Groups(source);
        var visgroups = VisGroupVmf.List(source.Write());
        if (groups.Count > 128 || visgroups.Count > 128) throw new InvalidDataException("Preview supports at most 128 groups and 128 manual VisGroups.");
        var visgroupIds = visgroups.Select(g => g.Id).ToHashSet();
        var membershipEditors = objects.Select(o => o.Node).Concat(groups.Values).Select(Editor).OfType<PrefabNode>().ToHashSet();
        ValidateMembershipLocations(source.Root, null, membershipEditors);
        var members = objects.Select(o => o.Node).Concat(groups.Values).ToDictionary(n => n.Id, n => ReadMembership(n, groups, visgroupIds));
        foreach (var groupId in groups.Keys)
        {
            var seen = new HashSet<int>();
            int? current = groupId;
            while (current is { } id)
            {
                if (!seen.Add(id)) throw new InvalidDataException("Editor group hierarchy contains a cycle.");
                current = members[id].GroupId;
            }
        }
        var stripped = StripGroups(source);
        // Reuse the closed geometry / I/O namespace validator without allowing it to
        // silently discard any membership: all definitions/references were captured above.
        var edit = PrefabVmf.Insert(PrefabDocument.Empty().Write(), stripped.Write(), position - anchor, nameSpace);
        var occupied = (occupiedTargetNames ?? []).Where(n => n is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (edit.Report.TargetNames.Values.Any(occupied.Contains))
            throw new InvalidDataException("A namespaced targetname already exists in the live target; choose another namespace.");
        var output = PrefabDocument.Parse(edit.Text);
        int nextId = Math.Max(1, observedMaxId);
        int Take() => nextId < int.MaxValue ? ++nextId : throw new InvalidDataException("Preview ID space is exhausted.");
        var idMap = new Dictionary<int,int>();
        var temporaryToSource = edit.Report.IdMap.ToDictionary(p => p.Value, p => p.Key);
        var outputNodes = new Dictionary<int,PrefabNode>();
        foreach (var node in output.Identified().Where(n => !n.Is("world")))
        {
            int sourceId = temporaryToSource[node.Id];
            int id = Take();
            idMap.Add(sourceId, id);
            node.Set("id", Number(id));
            outputNodes.Add(sourceId, node);
        }
        foreach (var (sourceId, group) in groups)
        {
            int id = Take();
            idMap.Add(sourceId, id);
            var copy = group.Clone();
            copy.Set("id", Number(id));
            output.World.Children.Add(copy);
            outputNodes.Add(sourceId, copy);
        }
        var visgroupMap = new Dictionary<int,int>();
        foreach (var group in visgroups) visgroupMap.Add(group.Id, Take());
        foreach (var (sourceId, membership) in members)
            RestoreMembership(outputNodes[sourceId], membership, idMap, visgroupMap);
        if (source.Root.Children.SingleOrDefault(n => n.Is("visgroups") && n.Value is null) is { } definitions)
        {
            var copy = definitions.Clone();
            foreach (var node in copy.Descendants().Where(n => n.Is("visgroup") && n.Value is null))
            {
                int oldId = PrefabNode.Positive(node.Get("visgroupid"), "visgroup id");
                node.Set("visgroupid", Number(visgroupMap[oldId]));
                var name = nameSpace + "_" + node.Get("name");
                if (name.Length > 128) throw new InvalidDataException("Namespaced VisGroup name exceeds 128 characters.");
                node.Set("name", name);
            }
            output.Root.Children.Add(copy);
        }
        string vmf = output.Write();
        if (Encoding.UTF8.GetByteCount(vmf) > MaxBytes) throw new InvalidDataException("Transformed prefab exceeds the 2 MiB preview budget.");
        var verified = PrefabDocument.Parse(vmf);
        var finalGroups = Groups(verified);
        var finalVisgroups = VisGroupVmf.List(vmf);
        foreach (var node in verified.Objects().Select(o => o.Node).Concat(finalGroups.Values))
            _ = ReadMembership(node, finalGroups, finalVisgroups.Select(g => g.Id).ToHashSet());
        _ = PrefabVmf.Insert(PrefabDocument.Empty().Write(), StripGroups(verified).Write(), Vector3.Zero, "verify");
        var brushes = VmfBrushSnapshot.Parse(new StringReader(vmf)).Brushes;
        if (brushes.Sum(b => b.Faces.Length) > 16384) throw new InvalidDataException("Complex prefab exceeds 16384 sides.");
        var entities = VmfEntities.Parse(new StringReader(vmf));
        var reverseIds = idMap.ToDictionary(p => p.Value, p => p.Key);
        var brushDefinitions = brushes.Select(b =>
        {
            var bounds = VmfBrushBounds.FromFaces(b.Faces) ?? throw new InvalidDataException("Invalid transformed brush.");
            Position(new(bounds.Min.X,bounds.Min.Y,bounds.Min.Z)); Position(new(bounds.Max.X,bounds.Max.Y,bounds.Max.Z));
            return new PrefabComplexBrush(reverseIds[b.Id], b.Id, b.Hidden, bounds.Min, bounds.Max, b.Faces);
        }).ToArray();
        var entityDefinitions = entities.Select(e =>
        {
            if (e.Origin is { } origin) Position(origin);
            return new PrefabComplexEntity(reverseIds[e.Id], e.Id, e.ClassName, e.TargetName,
                e.Origin is { } point ? Point(point) : null, e.KeyValues, e.AllOutputs.ToArray()) { Hidden = e.Hidden };
        }).ToArray();
        var groupDefinitions = groups.Keys.Select(sourceId => new PrefabComplexGroup(sourceId, idMap[sourceId],
            members[sourceId].GroupId is { } parent ? idMap[parent] : null,
            objects.Where(o => members[o.Node.Id].GroupId == sourceId).Select(o => idMap[o.Node.Id]).ToArray())).ToArray();
        return new(vmf, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(vmf))),
            new(brushes.Count, entities.Count, groups.Count, visgroups.Count, entityDefinitions.Sum(e => e.Outputs.Length),
                idMap, visgroupMap, groupDefinitions, false, true,
                ["Complete canonical VMF reparsed with unique positive fragment IDs.", "Every world brush is bounded convex planar geometry; transformed positions and UV axes are validated.",
                 "Supported I/O and target/parent dependencies remain closed and are namespaced; live targetname collisions are checked.",
                 "Group parent graph is acyclic and every group/VisGroup membership resolves to a retained definition."])
            {
                TargetNames = edit.Report.TargetNames, EntityDefinitions = entityDefinitions, BrushDefinitions = brushDefinitions,
                VisGroupDefinitions = finalVisgroups, Translation = Point(position - anchor), ObservedMaxId = observedMaxId
            });
    }

    private static Dictionary<int,PrefabNode> Groups(PrefabDocument document)
    {
        var all = document.Root.Descendants().Where(n => n.Is("group") && n.Value is null).ToArray();
        var direct = document.World.Children.Where(n => n.Is("group") && n.Value is null).ToArray();
        if (all.Length != direct.Length) throw new InvalidDataException("Only world-level group definitions with editor.groupid parent links are supported.");
        foreach (var node in direct)
            if (node.Children.Any(n => n.Value is null ? !n.Is("editor") : !n.Is("id")))
                throw new InvalidDataException("Unsupported group definition content cannot be discarded during preview.");
        return direct.ToDictionary(n => n.Id);
    }
    private static PrefabNode? Editor(PrefabNode node)
    {
        var editors = node.Children.Where(n => n.Is("editor")).ToArray();
        if (editors.Length > 1 || editors.Any(n => n.Value is not null || n.Children.Any(c => c.Value is null)))
            throw new InvalidDataException("Ambiguous or unsupported editor metadata.");
        return editors.FirstOrDefault();
    }
    private static Membership ReadMembership(PrefabNode node, IReadOnlyDictionary<int,PrefabNode> groups, HashSet<int> visgroups)
    {
        var editor = Editor(node);
        int? parent = editor?.Get("groupid") is { } raw ? PrefabNode.Positive(raw, "group membership") : null;
        if (parent is { } id && !groups.ContainsKey(id)) throw new InvalidDataException($"Missing group definition {id}.");
        var memberships = editor?.Children.Where(n => n.Is("visgroupid")).Select(n => PrefabNode.Positive(n.Value, "visgroup membership")).ToArray() ?? [];
        if (memberships.Distinct().Count() != memberships.Length || memberships.Any(id => !visgroups.Contains(id)))
            throw new InvalidDataException("Duplicate or missing manual VisGroup membership definition.");
        return new(parent, memberships);
    }
    private static void ValidateMembershipLocations(PrefabNode node, PrefabNode? parent, HashSet<PrefabNode> allowedEditors)
    {
        if (node.Is("groupid") && (node.Value is null || parent is null || !allowedEditors.Contains(parent)) ||
            node.Is("visgroupid") && (node.Value is null || parent is null || !allowedEditors.Contains(parent) && !parent.Is("visgroup")))
            throw new InvalidDataException("Unclassified group/VisGroup reference location is unsupported.");
        foreach (var child in node.Children) ValidateMembershipLocations(child, node, allowedEditors);
    }
    private static PrefabDocument StripGroups(PrefabDocument source)
    {
        var result = new PrefabDocument(source.Root.Clone());
        result.World.Children.RemoveAll(n => n.Is("group"));
        result.Root.Children.RemoveAll(n => n.Is("visgroups"));
        foreach (var editor in result.Root.Descendants().Where(n => n.Is("editor")))
            editor.Children.RemoveAll(n => n.Is("groupid") || n.Is("visgroupid"));
        return result;
    }
    private static void RestoreMembership(PrefabNode node, Membership membership, IReadOnlyDictionary<int,int> groups, IReadOnlyDictionary<int,int> visgroups)
    {
        var editor = Editor(node);
        if (editor is null && (membership.GroupId is not null || membership.VisGroups.Length > 0))
        { editor = new("editor"); node.Children.Add(editor); }
        if (editor is null) return;
        editor.Children.RemoveAll(n => n.Is("groupid") || n.Is("visgroupid"));
        if (membership.GroupId is { } group) editor.Children.Add(new("groupid", Number(groups[group])));
        foreach (var visgroup in membership.VisGroups) editor.Children.Add(new("visgroupid", Number(visgroups[visgroup])));
    }
    private static void Position(Vector3 value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z) ||
            Math.Abs(value.X) > 65536 || Math.Abs(value.Y) > 65536 || Math.Abs(value.Z) > 65536)
            throw new ArgumentException("Complex prefab coordinates must be finite and within +/-65536 HU.");
    }
    private static BrushPoint Point(Vector3 value) => new(value.X,value.Y,value.Z);
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
