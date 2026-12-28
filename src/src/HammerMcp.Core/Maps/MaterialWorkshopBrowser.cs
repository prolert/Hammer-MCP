using System.Numerics;
using HammerMcp.Core.Assets;

namespace HammerMcp.Core.Maps;

public sealed record MaterialWorkshopAsset(int Index, string Id, string Kind, string Name, string Source,
    string? Material, bool Fallback, IReadOnlyList<string> Warnings, int Triangles);
public sealed record MaterialWorkshopPage(int Width, int Height, byte[] Png, IReadOnlyList<MaterialWorkshopAsset> Entries,
    int? NextOffset, bool Truncated, int ScannedFiles, IReadOnlyList<string> Warnings);

/// <summary>Bounded, read-only browser for mounted Source materials, VTFs and studio models.</summary>
public static class MaterialWorkshopBrowser
{
    public static MaterialWorkshopPage Browse(AssetResolver assets, string? query = null, string kind = "all",
        int offset = 0, int limit = 16, int thumbnailSize = 128, int columns = 4, int maxScan = 100_000,
        int maxModelTriangles = 10_000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assets);
        if (limit is < 1 or > 24) throw new ArgumentOutOfRangeException(nameof(limit), "Page limit must be 1..24.");
        if (offset is < 0 or > 20_000) throw new ArgumentOutOfRangeException(nameof(offset));
        if (thumbnailSize is < 64 or > 192) throw new ArgumentOutOfRangeException(nameof(thumbnailSize));
        if (columns is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(columns));
        if (maxScan is < 1 or > 200_000) throw new ArgumentOutOfRangeException(nameof(maxScan));
        if (maxModelTriangles is < 1 or > 20_000) throw new ArgumentOutOfRangeException(nameof(maxModelTriangles));
        kind = kind.ToLowerInvariant();
        if (kind is not ("all" or "materials" or "textures" or "models")) throw new ArgumentException("kind must be all, materials, textures or models.", nameof(kind));
        if (query?.Length > 512) throw new ArgumentException("Asset query exceeds 512 characters.", nameof(query));
        var matches = new Dictionary<string, (string Path, string Source, string Kind)>(StringComparer.OrdinalIgnoreCase);
        int scanned = 0; bool truncated = false;
        string[] roots = kind == "models" ? ["models"] : kind == "all" ? ["materials", "models"] : ["materials"];
        foreach (string root in roots)
        {
            foreach (var asset in assets.List(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (scanned >= maxScan || matches.Count >= 20_000) { truncated = true; break; }
                scanned++;
                string path = asset.Path.Replace('\\', '/');
                string extension = Path.GetExtension(path).ToLowerInvariant();
                string? assetKind = extension switch { ".vmt" => "materials", ".vtf" => "textures", ".mdl" => "models", _ => null };
                if (assetKind is null || kind != "all" && kind != assetKind || query is { Length: > 0 } && !path.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                matches.TryAdd(path, (path, asset.Source, assetKind));
            }
            if (truncated) break;
        }
        var selected = matches.Values.OrderBy(a => a.Path, StringComparer.OrdinalIgnoreCase).Skip(offset).Take(limit).ToArray();
        int usedColumns = Math.Min(columns, Math.Max(1, selected.Length));
        int cellWidth = thumbnailSize + 16, cellHeight = thumbnailSize + 48;
        int width = usedColumns * cellWidth, height = Math.Max(1, (selected.Length + usedColumns - 1) / usedColumns) * cellHeight;
        var pixels = Enumerable.Repeat(0x152330u, width * height).ToArray();
        var entries = new List<MaterialWorkshopAsset>();
        var warnings = new List<string>();
        if (truncated) warnings.Add("Asset scan budget reached; refine query/kind or raise maxScan. Pagination covers only this scanned subset.");
        int remainingTriangles = 200_000;
        for (int i = 0; i < selected.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = selected[i];
            int x = i % usedColumns * cellWidth + 8, y = i / usedColumns * cellHeight + 8;
            bool fallback = false; int triangleCount = 0;
            var itemWarnings = new List<string>();
            uint[] thumbnail;
            if (asset.Kind == "models")
            {
                var entity = new VmfEntity(1, "prop_static", Vector3.Zero, null, false, false,
                    new Dictionary<string, string> { ["model"] = asset.Path, ["angles"] = "0 0 0" });
                var model = SceneAssets.Models([entity], assets, Math.Max(1, Math.Min(maxModelTriangles, remainingTriangles)));
                itemWarnings.AddRange(model.Warnings);
                triangleCount = model.Triangles.Count;
                if (triangleCount == 0 || remainingTriangles == 0)
                {
                    fallback = true;
                    if (remainingTriangles == 0) itemWarnings.Add("Page model triangle budget reached.");
                    thumbnail = Checker(thumbnailSize);
                }
                else
                {
                    remainingTriangles -= triangleCount;
                    var points = model.Triangles.SelectMany(t => new[] { t.A, t.B, t.C }).ToArray();
                    var min = points.Aggregate(Vector3.Min); var max = points.Aggregate(Vector3.Max);
                    var center = (min + max) * .5f;
                    float radius = Math.Max(.01f, Vector3.Distance(min, max) * .5f);
                    if (!float.IsFinite(radius) || radius > 50_000 || !float.IsFinite(center.LengthSquared()))
                    {
                        fallback = true; itemWarnings.Add("Model bounds exceed the thumbnail camera limit."); thumbnail = Checker(thumbnailSize);
                    }
                    else
                    {
                        var view = new SceneView(center + Vector3.Normalize(new Vector3(1, -1, .7f)) * radius * 2.8f,
                            center, thumbnailSize, thumbnailSize, 60, Math.Max(.001f, radius / 1000), Math.Max(1, radius * 8));
                        thumbnail = SceneRenderer.Render(model.Triangles, view, cancellationToken: cancellationToken).Colors;
                    }
                }
            }
            else
            {
                var texture = asset.Kind == "textures" ? SceneAssets.TextureFile(asset.Path, assets, thumbnailSize) : SceneAssets.Texture(asset.Path, assets, thumbnailSize);
                fallback = texture.Fallback;
                if (texture.Warning is { } warning) itemWarnings.Add(warning);
                thumbnail = fallback ? Checker(thumbnailSize) : Fit(texture, thumbnailSize);
            }
            for (int row = 0; row < thumbnailSize; row++) Array.Copy(thumbnail, row * thumbnailSize, pixels, (y + row) * width + x, thumbnailSize);
            int index = offset + i + 1;
            Draw(pixels, width, x, y + thumbnailSize + 5, $"#{index} {asset.Kind[..^1]}{(fallback ? " !" : "")}", cellWidth - 16, fallback ? 0xffb16au : 0xe7edf3u);
            string pathLabel = asset.Path;
            int characters = Math.Max(1, (cellWidth - 16) / 6);
            Draw(pixels, width, x, y + thumbnailSize + 15, pathLabel[..Math.Min(characters, pathLabel.Length)], cellWidth - 16, 0xd5dee6);
            if (pathLabel.Length > characters) Draw(pixels, width, x, y + thumbnailSize + 25,
                pathLabel.Substring(characters, Math.Min(characters, pathLabel.Length - characters)), cellWidth - 16, 0xd5dee6);
            entries.Add(new(index, asset.Path, asset.Kind, asset.Path, asset.Source,
                asset.Kind == "materials" ? MaterialWorkshop.MaterialName(asset.Path) : null, fallback, itemWarnings, triangleCount));
        }
        if (selected.Length == 0) Draw(pixels, width, 8, 8, "NO MATCHES", width - 16, 0xe7edf3);
        int? next = offset + selected.Length < matches.Count ? offset + selected.Length : null;
        return new(width, height, ScenePng.Encode(width, height, pixels), entries, next, truncated, scanned, warnings);
    }

    private static uint[] Fit(SceneTexture texture, int size)
    {
        var pixels = Checker(size);
        float scale = Math.Min((float)size / texture.Width, (float)size / texture.Height);
        int width = Math.Max(1, (int)MathF.Round(texture.Width * scale)), height = Math.Max(1, (int)MathF.Round(texture.Height * scale));
        int left = (size - width) / 2, top = (size - height) / 2;
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            pixels[(top + y) * size + left + x] = texture.Rgb[Math.Min(texture.Height - 1, y * texture.Height / height) * texture.Width + Math.Min(texture.Width - 1, x * texture.Width / width)];
        return pixels;
    }
    private static uint[] Checker(int size)
    {
        var pixels = new uint[size * size];
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) pixels[y * size + x] = ((x / 8 + y / 8) & 1) == 0 ? 0x55445du : 0x252f3au;
        return pixels;
    }
    // Tiny embedded ASCII labels keep the browser independent of platform fonts and graphics libraries.
    private static readonly Dictionary<char, byte[]> Glyphs = new Dictionary<char, string>
    {
        ['A'] = "0E11111F111111",
        ['B'] = "1E11111E11111E",
        ['C'] = "0E11101010110E",
        ['D'] = "1E11111111111E",
        ['E'] = "1F10101E10101F",
        ['F'] = "1F10101E101010",
        ['G'] = "0E11101711110F",
        ['H'] = "1111111F111111",
        ['I'] = "0E04040404040E",
        ['J'] = "0702020212120C",
        ['K'] = "11121418141211",
        ['L'] = "1010101010101F",
        ['M'] = "111B1515111111",
        ['N'] = "11191513111111",
        ['O'] = "0E11111111110E",
        ['P'] = "1E11111E101010",
        ['Q'] = "0E11111115120D",
        ['R'] = "1E11111E141211",
        ['S'] = "0F10100E01011E",
        ['T'] = "1F040404040404",
        ['U'] = "1111111111110E",
        ['V'] = "11111111110A04",
        ['W'] = "11111115151B11",
        ['X'] = "11110A040A1111",
        ['Y'] = "11110A04040404",
        ['Z'] = "1F01020408101F",
        ['0'] = "0E11131519110E",
        ['1'] = "040C040404040E",
        ['2'] = "0E11010204081F",
        ['3'] = "1E01010601011E",
        ['4'] = "02060A121F0202",
        ['5'] = "1F10101E01011E",
        ['6'] = "0E10101E11110E",
        ['7'] = "1F010204080808",
        ['8'] = "0E11110E11110E",
        ['9'] = "0E11110F01010E",
        ['/'] = "01010204081010",
        ['.'] = "00000000000C0C",
        ['_'] = "0000000000001F",
        ['-'] = "0000001F000000",
        ['#'] = "0A0A1F0A1F0A0A",
        ['!'] = "04040404040004",
        ['?'] = "0E110102040004",
        [' '] = "00000000000000",
        [':'] = "000C0C000C0C00",
    }.ToDictionary(p => p.Key, p => Convert.FromHexString(p.Value));
    private static void Draw(uint[] pixels, int width, int left, int top, string text, int maxWidth, uint color)
    {
        int x = left;
        foreach (char character in text)
        {
            if (x + 5 > left + maxWidth) break;
            var glyph = Glyphs.GetValueOrDefault(char.ToUpperInvariant(character)) ?? Glyphs['?'];
            for (int row = 0; row < 7; row++) for (int column = 0; column < 5; column++)
                if ((glyph[row] & 1 << (4 - column)) != 0 && (top + row) * width + x + column < pixels.Length)
                    pixels[(top + row) * width + x + column] = color;
            x += 6;
        }
    }
}
