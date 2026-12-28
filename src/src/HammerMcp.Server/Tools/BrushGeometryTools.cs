using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Ordinary Source 1 brush geometry on a saved-map copy. Live editor insertion is handled separately.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class BrushGeometryTools(HammerTarget target)
{
    [McpServerTool(Name = "brush_geometry_inspect", ReadOnly = true)]
    [Description("Inspect an ordinary Source 1 VMF brush from the saved map: exact bounded face polygons, outward planes, stable zero-based vertex/edge indices, side IDs and HU³ volume. Indices apply only to this exact source hash. Refuses displacements, ambiguous IDs and invalid/open solids. Does not write a file.")]
    public object Inspect(int brushId, string? expectedHash = null) => WorkshopFile.Run(target, true, null,
        text => (text, BrushGeometry.Inspect(text, brushId)), expectedHash);

    [McpServerTool(Name = "brush_vertices_deform", Destructive = false)]
    [Description("Stage an atomic batch of ordinary brush edits on a VMF copy. vertices: absolute XYZ Position for a BrushId/VertexIndex; edges: XYZ Delta for BrushId/EdgeIndex (both endpoints). Indices come from brush_geometry_inspect of the same expectedHash. Shared targets must agree. Rejects nonplanar, nonconvex, collapsed or topology-changing results and displacement solids. Preserves IDs, UV and unrelated VMF metadata. preview=true returns a report; preview=false writes a separate copy through WorkshopFile.")]
    public object Deform(BrushVertexMove[]? vertices = null, BrushEdgeMove[]? edges = null, bool preview = true,
        string? outputPath = null, string? expectedHash = null) => Edit(preview, outputPath, expectedHash,
        text => BrushGeometry.Deform(text, vertices ?? [], edges));

    [McpServerTool(Name = "brush_vertices_snap", Destructive = false)]
    [Description("Snap ordinary Source 1 brush vertices atomically. selections specify BrushId and optional VertexIndices (omitted=all). Positive grid rounds selected axes first; neighborBrushIds then align each selected axis to the closest neighbor face support plane within tolerance HU. Neighbor planes may extend beyond the face polygon. axes is any nonempty combination of x,y,z. Neighbors are read-only. Planarity, convexity and topology must survive the entire batch. preview=true by default; preview=false writes a separate VMF copy.")]
    public object Snap(BrushVertexSelection[] selections, double? grid = null, int[]? neighborBrushIds = null,
        double tolerance = 1, string axes = "xyz", bool preview = true, string? outputPath = null,
        string? expectedHash = null) => Edit(preview, outputPath, expectedHash,
        text => BrushGeometry.Snap(text, selections, grid, neighborBrushIds, tolerance, axes));

    [McpServerTool(Name = "brush_vertices_align", Destructive = false)]
    [Description("Orthogonally project selected ordinary brush vertices onto an arbitrary plane defined by XYZ planePoint and nonzero XYZ planeNormal. selections contain BrushId and optional VertexIndices (omitted=all). Rejects a batch that makes any face nonplanar, nonconvex, collapsed or changes topology. Preserves side IDs and UV. preview=true by default; preview=false writes a separate VMF copy.")]
    public object Align(BrushVertexSelection[] selections, BrushGeometryPoint planePoint, BrushGeometryPoint planeNormal,
        bool preview = true, string? outputPath = null, string? expectedHash = null) => Edit(preview, outputPath, expectedHash,
        text => BrushGeometry.Align(text, selections, planePoint, planeNormal));

    [McpServerTool(Name = "brush_split_plane", Destructive = false)]
    [Description("Split an ordinary Source 1 brush by an arbitrary XYZ point/normal plane and keep both positive-volume halves. Negative half retains the brush ID and surviving side IDs; positive half and caps receive fresh map-wide IDs. Existing side metadata/UV stay intact; new caps use orthogonal texture axes and optional capMaterial (default first side material). Tangent/exterior planes and displacements are rejected. preview=true by default; preview=false writes a separate VMF copy.")]
    public object Split(int brushId, BrushGeometryPoint planePoint, BrushGeometryPoint planeNormal, string? capMaterial = null,
        bool preview = true, string? outputPath = null, string? expectedHash = null) => Edit(preview, outputPath, expectedHash,
        text => BrushGeometry.Split(text, brushId, planePoint, planeNormal, capMaterial));

    [McpServerTool(Name = "brush_merge_convex", Destructive = false)]
    [Description("Merge 2..32 ordinary brushes only if their exact union is convex, without filling gaps or concavity (numerical tolerance 1e-5 HU). Supports touching or overlapping solids of the same world/entity owner and hidden container. Retains the first brush ID/metadata and chosen boundary side IDs/UV. Coplanar boundaries with conflicting materials, UV or metadata are rejected. Displacements are rejected. preview=true by default; preview=false writes a separate VMF copy.")]
    public object Merge(int[] brushIds, bool preview = true, string? outputPath = null, string? expectedHash = null) =>
        Edit(preview, outputPath, expectedHash, text => BrushGeometry.Merge(text, brushIds));

    private object Edit(bool preview, string? outputPath, string? expectedHash, Func<string, BrushGeometryEdit> transform) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = transform(text);
            return (edit.Text, edit.Report);
        }, expectedHash);
}
