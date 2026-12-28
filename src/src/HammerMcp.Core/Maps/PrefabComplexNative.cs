using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record PrefabComplexNativeObjects(VmfBrush[] Solids, VmfEntity[] Points);

/// <summary>Strict lossless subset of the full complex-prefab preview for typed native creation.</summary>
public static class PrefabComplexNative
{
    public static PrefabComplexNativeObjects Prepare(PrefabComplexPrepared prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        _ = VerifyPreviewHash(prepared, prepared.PreviewHash, true);
        var document = PrefabDocument.Parse(prepared.Vmf);
        if (document.Root.Descendants().Any(n => n.Is("group") || n.Is("visgroup") || n.Is("groupid") || n.Is("visgroupid")))
            throw new InvalidDataException("Native complex prefab creation cannot preserve editor groups or manual VisGroups. Their full preview remains available; clipboard fallback is disabled.");
        var objects = document.Objects();
        if (objects.Count is < 1 or > 256 || objects.Any(o => o.Hidden || o.Owner is not null))
            throw new InvalidDataException("Native insertion requires 1..256 visible ungrouped world brushes and point entities.");
        foreach (var item in objects)
        {
            var node = item.Node;
            foreach (var editor in node.Children.Where(n => n.Is("editor")))
            {
                if (editor.Value is not null || editor.Children.Any(field => field.Value is null ||
                    !(field.Is("visgroupshown") || field.Is("visgroupautoshown")) || field.Value != "1"))
                    throw new InvalidDataException($"Object {node.Id} has editor metadata that native creation cannot preserve, including custom color or visibility.");
            }
            if (!node.Is("solid")) continue;
            if (node.Children.Any(n => n.Value is not null && !n.Is("id")))
                throw new InvalidDataException($"Solid {node.Id} has unsupported attributes that native creation cannot preserve.");
            foreach (var side in node.Children.Where(n => n.Is("side")))
            {
                foreach (var field in side.Children)
                {
                    if (field.Value is null) throw new InvalidDataException("Extended side geometry is unsupported for native insertion.");
                    if (field.Is("id") || field.Is("plane") || field.Is("material") || field.Is("uaxis") || field.Is("vaxis")) continue;
                    if ((field.Is("rotation") || field.Is("smoothing_groups")) && Number(field.Value) == 0) continue;
                    if (field.Is("lightmapscale") && Number(field.Value) == 16) continue;
                    throw new InvalidDataException($"Side {side.Id} attribute '{field.Name}' cannot be preserved by native creation.");
                }
            }
        }
        var solids = VmfBrushSnapshot.Parse(new StringReader(prepared.Vmf)).Brushes.ToArray();
        foreach (var solid in solids)
        {
            foreach (var side in solid.Faces)
            {
                Field(side.Material,220,"material"); Field(side.UAxis,180,"uaxis"); Field(side.VAxis,180,"vaxis");
                var points = VmfEntities.PlanePoints(side.Plane).ToArray();
                if (points.Length != 3 || points.Any(v => !Coordinate(v)))
                    throw new InvalidDataException("Native plane samples must be finite within +/-65536 HU.");
            }
        }
        // Unlike the legacy line reader, this decoder preserves VMF string escapes
        // and duplicate outputs without passing encoded backslashes to SetKeyValue.
        var entities = EntityIo.Read(prepared.Vmf).ToArray();
        foreach (var entity in entities)
        {
            if (entity.HasBrushes || entity.Hidden || entity.Origin is not { } origin || !Coordinate(origin))
                throw new InvalidDataException("Only visible point entities with finite origins are supported for native creation.");
            Field(entity.ClassName,120,"classname");
            if (entity.ClassName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new InvalidDataException("Native point classname must be a simple ASCII class identifier.");
            var keys = entity.KeyValues.Where(k => !k.Key.Equals("id",StringComparison.OrdinalIgnoreCase) &&
                !k.Key.Equals("classname",StringComparison.OrdinalIgnoreCase) && !k.Key.Equals("origin",StringComparison.OrdinalIgnoreCase)).ToArray();
            if (keys.Length > 64 || entity.Connections.Count > 128)
                throw new InvalidDataException("Native points support at most 64 attributes and 128 outputs each.");
            foreach (var key in keys)
            {
                Field(key.Key,75,"key"); Field(key.Value,1000,"value",true);
                if (key.Key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-') ||
                    key.Key.Equals("hammerid",StringComparison.OrdinalIgnoreCase) || key.Key.Equals("connections",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unsupported native entity key.");
                if (key.Key.Equals("angles",StringComparison.OrdinalIgnoreCase) &&
                    (VmfEntities.ParseVector(key.Value) is not { } angles || !Coordinate(angles)))
                    throw new InvalidDataException("Native point angles must be finite bounded coordinates.");
            }
            foreach (var output in entity.Connections)
            {
                Field(output.Output,120,"output"); Field(output.Target,240,"output target"); Field(output.Input,240,"input"); Field(output.Parameter,240,"parameter",true);
                if (!float.IsFinite(output.Delay) || output.Delay is < 0 or > 86400 || output.TimesToFire != -1 && output.TimesToFire <= 0)
                    throw new InvalidDataException("Native outputs require delay 0..86400 and firing count -1 or a positive integer.");
            }
        }
        return new(solids,entities);
    }

    public static string VerifyPreviewHash(PrefabComplexPrepared prepared, string? expectedHash, bool requireHash)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (requireHash && string.IsNullOrEmpty(expectedHash))
            throw new ArgumentException("expectedPreviewHash from the reviewed preview is required for native commit.",nameof(expectedHash));
        if (expectedHash is not null && (expectedHash.Length != 64 || expectedHash.Any(c => !char.IsAsciiHexDigit(c))))
            throw new ArgumentException("expectedPreviewHash must contain exactly 64 hexadecimal digits.",nameof(expectedHash));
        string actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(prepared.Vmf)));
        if (!string.Equals(actual,prepared.PreviewHash,StringComparison.OrdinalIgnoreCase) ||
            expectedHash is not null && !string.Equals(actual,expectedHash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The canonical prefab no longer matches expectedPreviewHash; inspect and preview the current source/target again.");
        return actual;
    }
    private static double Number(string value) => double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double number) && double.IsFinite(number) ? number : double.NaN;
    private static bool Coordinate(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) &&
        Math.Abs(value.X) <= 65536 && Math.Abs(value.Y) <= 65536 && Math.Abs(value.Z) <= 65536;
    private static void Field(string? value, int length, string name, bool empty = false)
    {
        if (value is null || value.Length > length || !empty && string.IsNullOrWhiteSpace(value) || value.Any(c => c is < ' ' or > '~' or '"'))
            throw new InvalidDataException($"Native {name} must be bounded printable ASCII without quotes.");
    }
}
