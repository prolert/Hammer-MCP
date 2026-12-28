using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Materials;

namespace HammerMcp.Core.Maps;

public sealed record SceneModelResult(IReadOnlyList<SceneTriangle> Triangles, IReadOnlyList<string> Warnings);

/// <summary>RGB sampling image; SourceWidth/Height retain the original VTF dimensions for world UV conversion.</summary>
public sealed record SceneTexture(int Width, int Height, uint[] Rgb, bool Fallback = false, string? Warning = null)
{
    public int SourceWidth { get; init; } = Width;
    public int SourceHeight { get; init; } = Height;
    public uint Sample(float u, float v)
    {
        if (!float.IsFinite(u) || !float.IsFinite(v)) return Rgb[0];
        int x = Math.Min(Width - 1, (int)((u - MathF.Floor(u)) * Width));
        int y = Math.Min(Height - 1, (int)((v - MathF.Floor(v)) * Height));
        return Rgb[y * Width + x];
    }
}

/// <summary>Read-only Source assets for the independent scene renderer; unsupported content is explicit.</summary>
public static class SceneAssets
{
    public static SceneModelResult Models(string mapPath, AssetResolver? assets, int maxTriangles = 250_000, bool includeHidden = false)
    {
        if (maxTriangles is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(maxTriangles));
        return Models(VmfEntities.Read(mapPath), assets, maxTriangles, includeHidden);
    }

    /// <summary>Render the supplied entity frame, including current unsaved prop transforms and visibility.</summary>
    public static SceneModelResult Models(IReadOnlyList<VmfEntity> entities, AssetResolver? assets, int maxTriangles = 250_000, bool includeHidden = false)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (maxTriangles is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(maxTriangles));
        var result = new List<SceneTriangle>();
        var warnings = new List<string>();
        var props = entities.Where(e => (includeHidden || !e.Hidden) && e.ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (assets is null)
            return new(result, props.Length == 0 ? [] : ["Model assets are unavailable; props are omitted."]);
        var duplicates = props.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var meshes = new Dictionary<(string Model, int Body), Vector3[]?>();
        foreach (var prop in props.Take(10_000))
        {
            try
            {
                if (duplicates.Contains(prop.Id)) throw new InvalidDataException("Duplicate entity ID.");
                var model = (prop.KeyValues.GetValueOrDefault("model") ?? "").Replace('\\', '/');
                if (!Safe(model) || !model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) || !model.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid model path.");
                if (!int.TryParse(prop.KeyValues.GetValueOrDefault("body") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var body) || body < 0)
                    throw new InvalidDataException("Invalid model body.");
                var key = (model.ToLowerInvariant(), body);
                if (!meshes.TryGetValue(key, out var mesh))
                {
                    meshes[key] = null;
                    var stem = model[..^4];
                    var mdl = Read(assets, model);
                    var vvd = Read(assets, stem + ".vvd");
                    var vtx = assets.Read(stem + ".dx90.vtx")?.Data ?? Read(assets, stem + ".vtx");
                    if (vtx.Length > 64 * 1024 * 1024) throw new InvalidDataException("Model topology exceeds the asset limit.");
                    mesh = StudioMesh.Read(mdl, vvd, vtx, Matrix4x4.Identity, body);
                    if (mesh.Length / 3 > maxTriangles) throw new InvalidDataException("Model exceeds the scene triangle budget.");
                    meshes[key] = mesh;
                }
                if (mesh is null) continue;
                if (mesh.Length / 3 > maxTriangles - result.Count)
                {
                    warnings.Add("Model triangle budget reached; remaining props are omitted.");
                    break;
                }
                var scaleText = prop.KeyValues.GetValueOrDefault("uniformscale") ?? prop.KeyValues.GetValueOrDefault("modelscale") ?? "1";
                if (prop.Origin is not { } origin || VmfEntities.ParseVector(prop.KeyValues.GetValueOrDefault("angles") ?? "0 0 0") is not { } angles ||
                    !float.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
                    throw new InvalidDataException("Invalid prop transform.");
                var transform = StudioMesh.Transform(origin, angles, scale);
                var moved = Array.ConvertAll(mesh, p => Vector3.Transform(p, transform));
                if (moved.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)))
                    throw new InvalidDataException("Prop transform exceeds finite scene coordinates.");
                for (int i = 0; i + 2 < moved.Length; i += 3)
                    result.Add(new(0, 0, prop.Id, model, moved[i], moved[i + 1], moved[i + 2]));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                if (warnings.Count < 100) warnings.Add($"Prop {prop.Id}: {e.Message}");
            }
        }
        if (props.Length > 10_000) warnings.Add("Only the first 10000 props were considered.");
        return new(result.AsReadOnly(), warnings.AsReadOnly());
    }

    public static SceneTexture Texture(string material, AssetResolver? assets, int maxSize = 64)
    {
        if (maxSize is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxSize));
        try
        {
            if (assets is null) throw new InvalidDataException("Material assets are unavailable.");
            var name = material.Replace('\\', '/');
            if (name.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) name = name[10..];
            if (name.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (!Safe(name)) throw new InvalidDataException("Invalid material path.");
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var depth = 0; depth < 8; depth++)
            {
                if (!visited.Add(name)) throw new InvalidDataException("Material include cycle.");
                var bytes = Read(assets, "materials/" + name + ".vmt");
                if (bytes.Length > 1024 * 1024) throw new InvalidDataException("Material is too large.");
                using var stream = new MemoryStream(bytes, writable: false);
                var vmt = VmtMaterial.Parse(stream);
                if (vmt.BaseTexture is { } texture)
                {
                    texture = texture.Replace('\\', '/');
                    if (texture.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) texture = texture[10..];
                    if (texture.EndsWith(".vtf", StringComparison.OrdinalIgnoreCase)) texture = texture[..^4];
                    if (!Safe(texture)) throw new InvalidDataException("Invalid base texture path.");
                    return Decode(Read(assets, "materials/" + texture + ".vtf"), maxSize);
                }
                if (vmt.Include is not { } include) throw new InvalidDataException("Material has no base texture.");
                if (vmt.Blocks.Count != 0) throw new InvalidDataException("Patch overrides require a shader-aware renderer.");
                name = include.Replace('\\', '/');
                if (name.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) name = name[10..];
                if (name.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                if (!Safe(name)) throw new InvalidDataException("Invalid material include path.");
            }
            throw new InvalidDataException("Material include depth exceeds the limit.");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or ValveKeyValue.KeyValueException)
        {
            uint hash = 2166136261;
            foreach (var c in material.ToLowerInvariant()) hash = unchecked((hash ^ c) * 16777619);
            uint color = (uint)(80 + (hash & 127)) << 16 | (uint)(80 + ((hash >> 8) & 127)) << 8 | (uint)(80 + ((hash >> 16) & 127));
            return new(1, 1, [color], true, e.Message);
        }
    }

    /// <summary>Decode a standalone VTF for asset browsing, without requiring a matching VMT.</summary>
    public static SceneTexture TextureFile(string texture, AssetResolver? assets, int maxSize = 64)
    {
        if (maxSize is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxSize));
        try
        {
            if (assets is null) throw new InvalidDataException("Texture assets are unavailable.");
            var name = texture.Replace('\\', '/');
            if (name.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) name = name[10..];
            if (name.EndsWith(".vtf", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (!Safe(name)) throw new InvalidDataException("Invalid texture path.");
            return Decode(Read(assets, "materials/" + name + ".vtf"), maxSize);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            return new(1, 1, [0x9b518cu], true, e.Message);
        }
    }

    private static bool Safe(string path) => path.Length is > 0 and < 512 && !path.Contains(':') && !path.StartsWith('/') &&
        !path.Any(char.IsControl) && !path.Split('/').Any(s => s is "" or "." or "..");
    private static byte[] Read(AssetResolver assets, string path)
    {
        var bytes = assets.Read(path)?.Data ?? throw new InvalidDataException($"Asset not found: {path}");
        return bytes.Length <= 64 * 1024 * 1024 ? bytes : throw new InvalidDataException("Asset exceeds 64 MiB limit.");
    }

    private static SceneTexture Decode(byte[] data, int maxSize)
    {
        var d = data.AsSpan();
        if (d.Length < 64 || !d[..4].SequenceEqual("VTF\0"u8)) throw new InvalidDataException("Invalid VTF header.");
        int Int(int at) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at, 4));
        int Short(int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at, 2));
        int minor = Int(8), header = Int(12), width = Short(16), height = Short(18), format = Int(52), mips = d[56];
        if (Int(4) != 7 || minor is < 0 or > 5 || header < 64 || header > d.Length || width is < 1 or > 16384 || height is < 1 or > 16384 ||
            Short(24) != 1 || (Int(20) & 0x4000) != 0 || mips is < 1 or > 15 || (minor >= 2 && (d.Length < 80 || Short(63) > 1)))
            throw new InvalidDataException("Unsupported VTF dimensions, animation, cubemap or volume.");
        long offset = header;
        if (minor >= 3)
        {
            if (d.Length < 80) throw new InvalidDataException("Invalid VTF resources.");
            int resources = Int(68);
            if (resources is < 1 or > 32 || 80L + resources * 8 > header) throw new InvalidDataException("Invalid VTF resources.");
            offset = -1;
            for (int i = 0; i < resources; i++)
            {
                int at = 80 + i * 8;
                if (d[at] == 0x30 && d[at + 1] == 0 && d[at + 2] == 0 && d[at + 3] == 0) offset = Int(at + 4);
            }
            if (offset < header) throw new InvalidDataException("VTF image resource missing.");
        }
        else if (d[61] != 0 && d[62] != 0) offset += Bytes(Int(57), d[61], d[62]);
        for (int mip = mips - 1; mip > 0; mip--) offset += Bytes(format, Math.Max(1, width >> mip), Math.Max(1, height >> mip));
        long length = Bytes(format, width, height);
        if (offset < 0 || offset > d.Length - length) throw new InvalidDataException("Truncated VTF pixels.");
        var pixels = d.Slice((int)offset, (int)length);
        int outWidth = Math.Min(width, maxSize), outHeight = Math.Min(height, maxSize);
        float ratio = Math.Min(1, (float)maxSize / Math.Max(width, height));
        outWidth = Math.Max(1, (int)MathF.Round(width * ratio)); outHeight = Math.Max(1, (int)MathF.Round(height * ratio));
        var rgb = new uint[outWidth * outHeight];
        for (int y = 0; y < outHeight; y++)
            for (int x = 0; x < outWidth; x++)
                rgb[y * outWidth + x] = Pixel(pixels, format, width, x * width / outWidth, y * height / outHeight);
        return new(outWidth, outHeight, rgb) { SourceWidth = width, SourceHeight = height };
    }

    private static long Bytes(int format, int width, int height) => format switch
    {
        0 or 1 or 11 or 12 or 16 => (long)width * height * 4,
        2 or 3 => (long)width * height * 3,
        13 or 20 => (long)((width + 3) / 4) * ((height + 3) / 4) * 8,
        14 or 15 => (long)((width + 3) / 4) * ((height + 3) / 4) * 16,
        _ => throw new InvalidDataException($"Unsupported VTF image format {format}.")
    };

    private static uint Pixel(ReadOnlySpan<byte> pixels, int format, int width, int x, int y)
    {
        if (format is 13 or 14 or 15 or 20)
        {
            int blockBytes = format is 13 or 20 ? 8 : 16;
            int at = ((y / 4) * ((width + 3) / 4) + x / 4) * blockBytes + (blockBytes - 8);
            var block = pixels[at..];
            var a = BinaryPrimitives.ReadUInt16LittleEndian(block);
            var b = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]);
            uint c = Color565(a), d = Color565(b);
            uint index = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]) >> (2 * ((y % 4) * 4 + x % 4)) & 3;
            if (index == 0) return c;
            if (index == 1) return d;
            bool four = a > b || format is 14 or 15;
            if (!four && index == 3) return 0;
            uint color = 0;
            for (int shift = 0; shift <= 16; shift += 8)
            {
                uint p = (c >> shift) & 255, q = (d >> shift) & 255;
                uint value = four ? (index == 2 ? (2 * p + q) / 3 : (p + 2 * q) / 3) : (p + q) / 2;
                color |= value << shift;
            }
            return color;
        }
        int stride = format is 2 or 3 ? 3 : 4;
        var p2 = pixels.Slice((y * width + x) * stride, stride);
        return format switch
        {
            0 or 2 => (uint)(p2[0] << 16 | p2[1] << 8 | p2[2]),
            1 => (uint)(p2[3] << 16 | p2[2] << 8 | p2[1]),
            11 => (uint)(p2[1] << 16 | p2[2] << 8 | p2[3]),
            _ => (uint)(p2[2] << 16 | p2[1] << 8 | p2[0]),
        };
    }
    private static uint Color565(ushort v) => (uint)(((v >> 11) * 255 / 31) << 16 | (((v >> 5) & 63) * 255 / 63) << 8 | ((v & 31) * 255 / 31));
}
