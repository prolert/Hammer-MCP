namespace HammerMcp.Core.Maps;

public sealed record VisgroupMembershipVerified(int BrushId, int GroupId, string Name, bool Created, int[] Memberships);

/// <summary>Proves an additive UI membership operation against before/after in-memory VMF exports.</summary>
public sealed class VisgroupMembershipPlan
{
    private readonly string _before;
    private readonly IReadOnlyList<VisGroupInfo> _groups;
    public int BrushId { get; }
    public int Faces { get; }
    public string Name { get; }
    public bool Create { get; }
    public int? GroupId { get; }
    public bool Unchanged { get; }

    private VisgroupMembershipPlan(string before, IReadOnlyList<VisGroupInfo> groups, int brushId, int faces, string name, bool create, int? groupId)
    {
        (_before, _groups, BrushId, Faces, Name, Create, GroupId) = (before, groups, brushId, faces, name, create, groupId);
        Unchanged = groupId is { } id && groups.Single(g => g.Id == id).ObjectIds.Contains(brushId);
    }

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl) || name.Contains('"') || name.Trim() != name)
            throw new ArgumentException("Supply a manual VisGroup name of 1..128 characters without quotes/control characters or surrounding whitespace.", nameof(name));
    }

    public static VisgroupMembershipPlan Prepare(string before, int brushId, string name, bool create)
    {
        ValidateName(name);
        var document = PrefabDocument.Parse(before);
        var objects = document.Objects().Where(o => o.Node.Id == brushId).ToArray();
        if (objects.Length != 1 || !objects[0].Node.Is("solid") || objects[0].Owner is not null || objects[0].Hidden)
            throw new ArgumentException("Require one visible world brush by explicit ID.", nameof(brushId));
        var groups = VisGroupVmf.List(before);
        var matching = groups.Where(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (create ? matching.Length != 0 : matching.Length != 1 || matching[0].Name != name)
            throw new ArgumentException(create ? "The new name already exists (case-insensitive)." : "Require one exact, unambiguous existing manual VisGroup name.", nameof(name));
        int faces = objects[0].Node.Children.Count(n => n.Is("side") && n.Value is null);
        if (faces is < 4 or > 512) throw new ArgumentException("Unexpected brush face count.", nameof(brushId));
        return new(before, groups, brushId, faces, name, create, create ? null : matching[0].Id);
    }

    public static void RequireSelection(BrushSelection? selection, int brushId, int faces)
    {
        if (brushId <= 0 || faces <= 0 || selection?.Id != brushId || selection.Faces != faces)
            throw new InvalidOperationException("The selected object is not the exact requested single world brush ID and face count. No bounds-based selection inference is permitted.");
    }

    public VisgroupMembershipVerified Verify(string after)
    {
        var groups = VisGroupVmf.List(after);
        var matches = groups.Where(g => g.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || matches[0].Name != Name) throw Invalid("Requested manual group was not uniquely confirmed.");
        var target = matches[0];
        if (Create)
        {
            if (groups.Count != _groups.Count + 1 || _groups.Any(g => g.Id == target.Id) || target.ParentId is not null ||
                !target.ObjectIds.SequenceEqual([BrushId])) throw Invalid("Creation did not add exactly one new root group containing only the selected brush.");
        }
        else if (target.Id != GroupId || groups.Count != _groups.Count) throw Invalid("The existing group identity or group count changed.");
        foreach (var original in _groups)
        {
            var actual = groups.SingleOrDefault(g => g.Id == original.Id) ?? throw Invalid("An original manual group disappeared.");
            int[] expected = !Create && original.Id == target.Id ? original.ObjectIds.Append(BrushId).Distinct().Order().ToArray() : original.ObjectIds.Order().ToArray();
            if (original.Name != actual.Name || original.Color != actual.Color || original.ParentId != actual.ParentId ||
                !actual.ObjectIds.Order().SequenceEqual(expected)) throw Invalid("Another group, membership or group metadata changed.");
        }
        if (!target.ObjectIds.Contains(BrushId) || Normalize(_before, null) != Normalize(after, Create ? target.Id : null))
            throw Invalid("Geometry, object metadata, visibility or unrelated VMF content changed beyond the requested membership.");
        return new(BrushId, target.Id, target.Name, Create, groups.Where(g => g.ObjectIds.Contains(BrushId)).Select(g => g.Id).Order().ToArray());
    }

    private string Normalize(string text, int? removeNewGroup)
    {
        var document = PrefabDocument.Parse(text);
        if (removeNewGroup is { } id)
            foreach (var container in document.Root.Descendants().Prepend(document.Root).ToArray())
                container.Children.RemoveAll(n => n.Is("visgroup") && n.Value is null && n.Get("visgroupid") == id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var selected in document.Objects().Where(o => o.Node.Id == BrushId))
        {
            foreach (var editor in selected.Node.Children.Where(n => n.Is("editor") && n.Value is null)) editor.Children.RemoveAll(n => n.Is("visgroupid"));
            selected.Node.Children.RemoveAll(n => n.Is("editor") && n.Value is null && n.Children.Count == 0);
        }
        document.Root.Children.RemoveAll(n => n.Is("visgroups") && n.Value is null && n.Children.Count == 0);
        // Unsaved edits can advance the in-memory map version during a UI operation; no save is performed.
        foreach (var block in document.Root.Children.Where(n => n.Is("versioninfo") || n.Is("world"))) block.Children.RemoveAll(n => n.Is("mapversion") && n.Value is not null);
        return document.Write();
    }
    private static InvalidDataException Invalid(string message) => new(message + " Stop and inspect the document; do not retry automatically.");
}
