using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Source 1 asset contact sheets and copy-only VMF face texture operations.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class MaterialWorkshopTools(HammerTarget target, GameData data)
{
    [McpServerTool(Name = "material_browser", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Browse mounted Source 1 .vmt materials, standalone .vtf textures and .mdl models as a PNG contact sheet with numbered names and stable path IDs. kind: all/materials/textures/models; query is a path substring. Returns full names, source mounts, material names usable by material_replace, warnings and nextOffset. limit 1..24, thumbnails 64..192, columns 1..6; scanning and model triangles are bounded. Unsupported assets show an explicit checkerboard fallback. Models use static geometry without skins, animation or shader rendering. Read-only; no Hammer UI or map changes.")]
    public CallToolResult Browse(string? query = null, string kind = "all", int offset = 0, int limit = 16,
        int thumbnailSize = 128, int columns = 4, int maxScan = 100_000, int maxModelTriangles = 10_000,
        string? configName = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var selection = data.Select(configName);
            if (selection.Active is not { } config) throw new InvalidOperationException(selection.Problem ?? "Select a game config.");
            var assets = data.Assets(config) ?? throw new InvalidOperationException("Mounted Source assets are unavailable. Supply a game directory containing gameinfo.txt.");
            var page = MaterialWorkshopBrowser.Browse(assets, query, kind, offset, limit, thumbnailSize, columns, maxScan, maxModelTriangles, cancellationToken);
            return new()
            {
                Content =
                [
                    new TextContentBlock { Text = JsonSerializer.Serialize(new
                    {
                        ok = true, config = config.Name, query, kind, offset, limit, page.Width, page.Height,
                        entries = page.Entries, nextOffset = page.NextOffset, page.Truncated, page.ScannedFiles,
                        warnings = page.Warnings.Concat(assets.Problems).Take(100).ToArray(),
                        note = "Numbers identify cells; stable asset IDs are full relative paths. Only VMT IDs/material names can be assigned to brush faces. PNG labels shorten long names; entries retain complete IDs.",
                    }) },
                    ImageContentBlock.FromBytes(page.Png, "image/png"),
                ],
            };
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException or FormatException or OverflowException)
        {
            return new() { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { ok = false, error = e.Message }) }] };
        }
    }

    [McpServerTool(Name = "material_faces", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Read Source 1 saved VMF face IDs, owning solid IDs, material, U/V axes, rotation and displacement flag before batch texture edits. Optional sideIds filters explicit IDs; offset/limit paginate the result (limit 1..1024). Returns the source hash for expectedHash in texture_align/material_replace. Reads the saved VMF, with no editor or file changes.")]
    public object Faces(int[]? sideIds = null, int offset = 0, int limit = 256)
    {
        return WorkshopFile.Run(target, true, null, text =>
        {
            if (offset < 0 || limit is < 1 or > 1024) throw new ArgumentException("offset must be nonnegative and limit 1..1024.");
            if (sideIds is { Length: > 8192 } || sideIds?.Any(id => id <= 0) == true) throw new ArgumentException("Use at most 8192 positive side IDs.");
            var all = MaterialWorkshop.Inspect(text);
            var selected = sideIds is null ? all : all.Where(f => sideIds.Contains(f.SideId)).ToArray();
            if (sideIds is not null && sideIds.Except(all.Select(f => f.SideId)).Any()) throw new ArgumentException("One or more requested side IDs do not exist.");
            return (text, new
            {
                faces = selected.Skip(offset).Take(limit).ToArray(),
                total = selected.Count,
                offset,
                limit,
                nextOffset = offset + limit < selected.Count ? (int?)(offset + limit) : null
            });
        });
    }

    [McpServerTool(Name = "texture_align", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Batch texture alignment for 1..8192 explicit sideIds in any saved Source 1 VMF. preview=true by default; preview=false writes a separate outputPath copy through WorkshopFile and never edits the source or live editor. Supply absolute rotation (degrees), scaleU/scaleV (negative flips allowed, nonzero), shiftU/shiftV (texture pixels), or referenceSideId. Reference alignment transports U/V axes onto each face normal and preserves UV phase on the plane intersection; rotateToFace=false copies the exact world projection. copyMaterial optionally copies the reference material. Overrides are applied after the reference. Only selected uaxis/vaxis/rotation/material value tokens change; geometry, dispinfo and unknown VMF data remain verbatim. expectedHash guards the source observed during review.")]
    public object Align(int[] sideIds, int? referenceSideId = null, float? rotation = null, float? scaleU = null,
        float? scaleV = null, float? shiftU = null, float? shiftV = null, bool copyMaterial = false,
        bool rotateToFace = true, bool preview = true, string? outputPath = null, string? expectedHash = null)
    {
        return WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = MaterialWorkshop.Align(text, sideIds, referenceSideId, rotation, scaleU, scaleV, shiftU, shiftV, copyMaterial, rotateToFace);
            return (edit.Text, edit.Report);
        }, expectedHash);
    }

    [McpServerTool(Name = "material_replace", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Replace material on 1..8192 explicit VMF sideIds using a VMT material_browser path ID (materials/... .vmt) or a Source material name. VTF and MDL IDs cannot be assigned to brush faces. Preserves geometry, displacement, texture alignment and all unrelated text. preview=true by default; preview=false requires a separate outputPath copy. Never writes the original map or the live editor. Use expectedHash from material_faces/preview to guard the source.")]
    public object Replace(int[] sideIds, string materialId, bool preview = true, string? outputPath = null, string? expectedHash = null)
    {
        return WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var edit = MaterialWorkshop.ReplaceMaterial(text, sideIds, materialId);
            return (edit.Text, edit.Report);
        }, expectedHash);
    }
}
