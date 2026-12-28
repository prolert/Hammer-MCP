using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class PrefabTools(HammerTarget target)
{
    [McpServerTool(Name = "prefab_complex_insert", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Insert a complex Source 1 VMF prefab into a separate saved-map copy, preserving nested editor groups, manual VisGroups, colors, hidden state, scalar metadata and closed entity I/O. Requires explicit absolute prefabPath, namespace, position [x,y,z] and optional anchor [x,y,z]. preview=true returns prefabHash and canonical previewHash. preview=false requires both expectedPrefabHash and expectedPreviewHash and writes a NEW outputPath. expectedHash guards the saved destination. Does not change the live editor. Group and VisGroup IDs are remapped above all destination IDs, namespaced VisGroup/targetname collisions are refused. Brush entities, displacements, instances, scripts and unsupported dependencies remain refusals.")]
    public object InsertComplex(string prefabPath,string nameSpace,float[] position,float[]? anchor=null,bool preview=true,
        string? outputPath=null,string? expectedHash=null,string? expectedPrefabHash=null,string? expectedPreviewHash=null) =>
        WorkshopFile.Run(target,preview,outputPath,text=>
        {
            if(!Path.IsPathFullyQualified(prefabPath) || !prefabPath.EndsWith(".vmf",StringComparison.OrdinalIgnoreCase) ||
                new Uri(prefabPath).IsUnc || prefabPath.StartsWith(@"\\",StringComparison.Ordinal))
                throw new ArgumentException("prefabPath must be an absolute local .vmf path.");
            using var file=new FileStream(prefabPath,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length>PrefabComplexPlan.MaxBytes) throw new InvalidDataException("Complex prefab exceeds 2 MiB.");
            var bytes=new byte[checked((int)file.Length)];file.ReadExactly(bytes);
            string hash=PrefabLiveGeometry.VerifyFileHash(bytes,expectedPrefabHash,!preview);
            var saved=TerrainTools.ReadSaved(prefabPath);
            var result=PrefabComplexInsert.Insert(text,saved.Text,nameSpace,Position(anchor??[0,0,0],nameof(anchor)),Position(position,nameof(position)));
            _=PrefabComplexNative.VerifyPreviewHash(result.Prepared,expectedPreviewHash,!preview);
            return (result.Text,new { prefabPath=Path.GetFullPath(prefabPath),prefabHash=hash,previewHash=result.Prepared.PreviewHash,changes=result.Report });
        },expectedHash);

    [McpServerTool(Name = "prefab_export", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Export 1-10000 entity/solid objectIds from a saved Source 1 VMF to a standalone VMF prefab. anchor [x,y,z] defaults to [0,0,0]; geometry is translated by -anchor. Selecting a brush entity includes its solids; a solid belonging to an unselected entity is refused. Requires closed internal targetname/output dependencies; refuses displacement, overlay, instance, script and unclassified spatial/reference dependencies. Preserves materials and texture phase. Removes editor group/visgroup memberships and normalizes VMF formatting/comments. preview=true by default; preview=false writes a NEW outputPath copy through WorkshopFile, never overwriting the map or live editor. expectedHash guards the saved source.")]
    public object Export(int[] objectIds, float[]? anchor = null, bool preview = true, string? outputPath = null, string? expectedHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = PrefabVmf.Export(text, objectIds, Position(anchor ?? [0, 0, 0], nameof(anchor)));
            return (edit.Text, edit.Report);
        }, expectedHash);

    [McpServerTool(Name = "prefab_insert", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Insert a standalone VMF prefab at position [x,y,z] in the currently bound saved Source 1 VMF. prefabPath must be an absolute local .vmf. nameSpace is a simple unique prefix; targetname door becomes prefix_door, with internal keyvalues, output targets and supported entity parameters rewritten. Remaps every inserted entity/solid/side ID above destination IDs and locks texture phase during translation. Use a different namespace on every repeat. Translation only; rejects unsafe geometry, external/dynamic links, nontrivial worldspawn settings and custom spatial/reference dependencies. preview=true by default; preview=false writes a NEW outputPath copy, leaving both inputs and live editor unchanged. expectedHash guards the destination; expectedPrefabHash optionally guards the prefab content hash.")]
    public object Insert(string prefabPath, float[] position, string nameSpace, bool preview = true,
        string? outputPath = null, string? expectedHash = null, string? expectedPrefabHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            if (!Path.IsPathFullyQualified(prefabPath) || !Path.GetExtension(prefabPath).Equals(".vmf", StringComparison.OrdinalIgnoreCase) ||
                new Uri(prefabPath).IsUnc || prefabPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new ArgumentException("prefabPath must be an absolute local .vmf path.", nameof(prefabPath));
            using var stream = new FileStream(prefabPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException("Prefab exceeds the supported 64 MiB limit.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            var prefabHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (expectedPrefabHash is not null && !prefabHash.Equals(expectedPrefabHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The prefab changed since review; preview again.");
            // Use the same Source VMF encoding detection as all other workshop operations.
            var saved = TerrainTools.ReadSaved(prefabPath);
            var edit = PrefabVmf.Insert(text, saved.Text, Position(position, nameof(position)), nameSpace);
            return (edit.Text, new { prefabPath = Path.GetFullPath(prefabPath), prefabHash, changes = edit.Report });
        }, expectedHash);

    [McpServerTool(Name = "visgroup_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List manual Source 1 saved-VMF visgroups with numeric ID, name, color, parent ID and directly assigned entity/solid IDs, including hidden objects. Automatic Hammer visgroups are outside this saved-document API. Read-only; no editor changes.")]
    public object ListVisGroups() => WorkshopFile.Run(target, true, null, text => (text, new { groups = VisGroupVmf.List(text) }));

    [McpServerTool(Name = "visgroup_create", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Create a manual saved-VMF visgroup with a positive unused id, a name, optional parentId and RGB color (three 0..255 integers). preview=true by default; preview=false writes a separate NEW outputPath VMF copy. Never edits the live editor or original map. expectedHash guards the saved source.")]
    public object CreateVisGroup(string name, int id, int? parentId = null, string color = "255 255 255", bool preview = true,
        string? outputPath = null, string? expectedHash = null) => WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = VisGroupVmf.Create(text, name, id, parentId, color);
            return (edit.Text, edit.Report);
        }, expectedHash);

    [McpServerTool(Name = "visgroup_rename", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Rename a manual Source 1 saved-VMF visgroup by id. Keeps the ID, nesting and geometry/memberships. preview=true by default; preview=false writes a separate NEW outputPath copy. expectedHash guards the saved source; no live editor edits.")]
    public object RenameVisGroup(int id, string name, bool preview = true, string? outputPath = null, string? expectedHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = VisGroupVmf.Rename(text, id, name);
            return (edit.Text, edit.Report);
        }, expectedHash);

    [McpServerTool(Name = "visgroup_assign", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Assign 1-10000 entity/solid objectIds to an existing manual saved-VMF visgroup id; assigned=false removes only that membership. Preserves all other visgroup memberships and geometry, including hidden objects. Side IDs are refused. preview=true by default; preview=false writes a separate NEW outputPath copy. expectedHash guards the saved source; no live editor edits.")]
    public object AssignVisGroup(int id, int[] objectIds, bool assigned = true, bool preview = true, string? outputPath = null, string? expectedHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = VisGroupVmf.Assign(text, id, objectIds, assigned);
            return (edit.Text, edit.Report);
        }, expectedHash);

    [McpServerTool(Name = "visgroup_delete", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Delete a manual saved-VMF visgroup by id WITHOUT removing entities, solids or sides. Removes that ID from every editor membership; promotes child groups to the deleted group's parent and preserves their IDs/memberships. preview=true by default; preview=false writes a separate NEW outputPath copy. expectedHash guards the saved source; no live editor edits.")]
    public object DeleteVisGroup(int id, bool preview = true, string? outputPath = null, string? expectedHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = VisGroupVmf.Delete(text, id);
            return (edit.Text, edit.Report);
        }, expectedHash);

    private static Vector3 Position(float[] position, string name) => position is { Length: 3 } ? new(position[0], position[1], position[2]) :
        throw new ArgumentException("Position must be [x,y,z].", name);
}
