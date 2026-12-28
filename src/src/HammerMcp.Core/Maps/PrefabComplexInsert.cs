using System.Numerics;

namespace HammerMcp.Core.Maps;

public sealed record PrefabComplexInsertion(string Text, PrefabComplexPrepared Prepared)
{
    public PrefabComplexReport Report => Prepared.Report;
}

/// <summary>Merge a fully validated prefab with groups into a new saved-document result.</summary>
public static class PrefabComplexInsert
{
    public static PrefabComplexInsertion Insert(string destinationText, string prefab, string nameSpace,
        Vector3 anchor, Vector3 position)
    {
        var destination = PrefabDocument.Parse(destinationText);
        PrefabComplexEditor.ValidateHierarchy(destinationText);
        var occupied = VmfEntities.Parse(new StringReader(destinationText)).Select(e => e.TargetName).OfType<string>();
        int maximum = destination.Identified().Select(n => n.Id)
            .Concat(VisGroupVmf.List(destinationText).Select(g => g.Id)).DefaultIfEmpty(0).Max();
        var prepared = PrefabComplexPlan.Create(prefab,nameSpace,anchor,position,occupied,maximum);
        var existingNames = VisGroupVmf.List(destinationText).Select(g=>g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (prepared.Report.VisGroupDefinitions.Any(g=>existingNames.Contains(g.Name)))
            throw new InvalidDataException("A namespaced VisGroup already exists in the destination. Choose another namespace.");
        var fragment = PrefabDocument.Parse(prepared.Vmf);
        foreach (var node in fragment.World.Children.Where(n => n.Is("solid") || n.Is("hidden") || n.Is("group")))
            destination.World.Children.Add(node.Clone());
        foreach (var node in fragment.Root.Children.Where(n => n.Is("entity") || n.Is("hidden")))
            destination.Root.Children.Add(node.Clone());
        var definitions = fragment.Root.Children.SingleOrDefault(n=>n.Is("visgroups"));
        if (definitions != null)
        {
            var container = destination.Root.Children.SingleOrDefault(n=>n.Is("visgroups"));
            if (container == null) destination.Root.Children.Add(definitions.Clone());
            else container.Children.AddRange(definitions.Children.Select(n=>n.Clone()));
        }
        string output = destination.Write();
        _ = PrefabComplexEditor.Verify(destinationText,output,prepared);
        return new(output,prepared);
    }
}
