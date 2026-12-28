using System.Globalization;

namespace HammerMcp.Core.Maps;

public sealed record VisGroupInfo(int Id, string Name, int? ParentId, string Color, int[] ObjectIds);
public sealed record VisGroupReport(string Action, int Id, string Name, int[] ObjectIds, IReadOnlyList<VisGroupInfo> Groups);
public sealed record VisGroupEdit(string Text, VisGroupReport Report);

/// <summary>Manage manual Source 1 VMF visgroups. Removing a group never removes geometry.</summary>
public static class VisGroupVmf
{
    public static IReadOnlyList<VisGroupInfo> List(string text) => Describe(PrefabDocument.Parse(text));

    public static VisGroupEdit Create(string text, string name, int id, int? parentId = null, string color = "255 255 255")
    {
        ValidateName(name);
        if (id <= 0) throw new ArgumentException("visgroup id must be positive.", nameof(id));
        ValidateColor(color);
        var document = PrefabDocument.Parse(text);
        var groups = Groups(document);
        if (groups.Any(g => HasId(g.Node.Get("visgroupid"), id))) throw new InvalidDataException($"Visgroup ID {id} already exists.");
        var container = parentId is { } parent ? Find(groups, parent).Node : Container(document);
        container.Children.Add(new("visgroup", null, [new("name", name), new("visgroupid", Number(id)), new("color", color)]));
        return Result(document, "create", id, name, []);
    }

    public static VisGroupEdit Rename(string text, int id, string name)
    {
        ValidateName(name);
        var document = PrefabDocument.Parse(text);
        var group = Find(Groups(document), id);
        group.Node.Set("name", name);
        return Result(document, "rename", id, name, []);
    }

    public static VisGroupEdit Assign(string text, int id, int[] objectIds, bool assigned)
    {
        ArgumentNullException.ThrowIfNull(objectIds);
        if (objectIds.Length == 0 || objectIds.Length > 10000 || objectIds.Distinct().Count() != objectIds.Length)
            throw new ArgumentException("objectIds must contain 1-10000 distinct entity or solid IDs.", nameof(objectIds));
        var document = PrefabDocument.Parse(text);
        var group = Find(Groups(document), id);
        var objects = document.Objects().ToDictionary(o => o.Node.Id, o => o.Node);
        // Resolve every object before changing anything, so missing IDs cannot cause a partial result.
        var selected = objectIds.Select(objectId => objects.TryGetValue(objectId, out var node) ? node :
            throw new InvalidDataException($"Entity or solid ID {objectId} does not exist.")).ToArray();
        foreach (var node in selected)
        {
            var editors = node.Children.Where(n => n.Is("editor") && n.Value is null).ToArray();
            if (editors.Length > 1) throw new InvalidDataException($"Object {node.Id} has multiple editor blocks.");
            var editor = editors.FirstOrDefault();
            if (editor is null)
            {
                if (!assigned) continue;
                editor = new("editor");
                node.Children.Add(editor);
            }
            editor.Children.RemoveAll(n => n.Is("visgroupid") && HasId(n.Value, id));
            if (assigned) editor.Children.Add(new("visgroupid", Number(id)));
        }
        return Result(document, assigned ? "assign" : "unassign", id, group.Node.Get("name")!, objectIds);
    }

    public static VisGroupEdit Delete(string text, int id)
    {
        var document = PrefabDocument.Parse(text);
        var group = Find(Groups(document), id);
        var affected = Describe(document).Single(g => g.Id == id).ObjectIds;
        int index = group.Container.Children.IndexOf(group.Node);
        group.Container.Children.RemoveAt(index);
        // Keep child groups and their IDs/memberships, promoting them to the deleted group's parent.
        group.Container.Children.InsertRange(index, group.Node.Children.Where(n => n.Is("visgroup") && n.Value is null));
        foreach (var editor in document.Root.Descendants().Where(n => n.Is("editor") && n.Value is null))
            editor.Children.RemoveAll(n => n.Is("visgroupid") && HasId(n.Value, id));
        return Result(document, "delete", id, group.Node.Get("name")!, affected);
    }

    private static VisGroupEdit Result(PrefabDocument document, string action, int id, string name, int[] objects)
    {
        var text = document.Write();
        var groups = Describe(PrefabDocument.Parse(text));
        return new(text, new(action, id, name, objects.Order().ToArray(), groups));
    }

    private static IReadOnlyList<VisGroupInfo> Describe(PrefabDocument document)
    {
        var groups = Groups(document);
        return groups.Select(group =>
        {
            var id = PrefabNode.Positive(group.Node.Get("visgroupid"), "visgroup id");
            var objects = document.Objects().Where(o => o.Node.Children.Where(n => n.Is("editor") && n.Value is null)
                .SelectMany(e => e.Children).Any(n => n.Is("visgroupid") && HasId(n.Value, id))).Select(o => o.Node.Id).Order().ToArray();
            return new VisGroupInfo(id, group.Node.Get("name")!, group.ParentId, group.Node.Get("color") ?? "255 255 255", objects);
        }).ToArray();
    }

    private sealed record Group(PrefabNode Node, PrefabNode Container, int? ParentId);
    private static List<Group> Groups(PrefabDocument document)
    {
        var roots = document.Root.Children.Where(n => n.Is("visgroups") && n.Value is null).ToArray();
        if (roots.Length > 1) throw new InvalidDataException("Multiple visgroups blocks are unsupported.");
        var result = new List<Group>();
        var ids = new HashSet<int>();
        void Visit(PrefabNode container, int? parent, bool top = false)
        {
            foreach (var node in container.Children)
            {
                if (node.Value is not null && !top) continue;
                if (!node.Is("visgroup") || node.Value is not null) throw new InvalidDataException("Unexpected entry in visgroups hierarchy.");
                var id = PrefabNode.Positive(node.Get("visgroupid"), "visgroup id");
                if (!ids.Add(id)) throw new InvalidDataException($"Duplicate visgroup ID {id}.");
                ValidateName(node.Get("name") ?? throw new InvalidDataException($"Visgroup {id} has no name."));
                ValidateColor(node.Get("color") ?? "255 255 255");
                result.Add(new(node, container, parent));
                Visit(node, id);
            }
        }
        if (roots.Length > 0) Visit(roots[0], null, top: true);
        return result;
    }

    private static Group Find(List<Group> groups, int id) => groups.SingleOrDefault(g => HasId(g.Node.Get("visgroupid"), id)) ??
        throw new InvalidDataException($"Visgroup ID {id} does not exist.");
    private static PrefabNode Container(PrefabDocument document)
    {
        var node = document.Root.Children.SingleOrDefault(n => n.Is("visgroups") && n.Value is null);
        if (node is null) { node = new("visgroups"); document.Root.Children.Add(node); }
        return node;
    }
    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(c => char.IsControl(c) || c is '"' or '\\'))
            throw new ArgumentException("Visgroup name must be 1-128 characters without control characters, quotes or backslashes.", nameof(name));
    }
    private static void ValidateColor(string color)
    {
        var values = color.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != 3 || values.Any(value => !byte.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw new ArgumentException("Visgroup color must be three integers in [0,255].", nameof(color));
    }
    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
    private static bool HasId(string? value, int id) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var existing) && existing == id;
}
