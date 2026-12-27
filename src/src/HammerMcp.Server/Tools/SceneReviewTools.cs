using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record SceneViewpoint(float[] Eye, float[] Target);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class SceneReviewTools(HammerTarget target, GameData data, SceneTools scene)
{
    [McpServerTool(Name = "scene_tour", ReadOnly = true)]
    [Description("Render 1..6 fixed views (each eye and target are [x,y,z]) of the saved VMF without driving Hammer. afterBuild=true requires a matching, non-older uncompressed BSP beside the VMF or in the configured game/maps and adds PVS cluster and world face counts per view. Images show VMF geometry. Does not launch a build or game.")]
    public CallToolResult Tour(SceneViewpoint[] views, bool afterBuild = false, int width = 720, int height = 450,
        float fov = 75, string? configName = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (views is not { Length: > 0 and <= 6 } || views.Any(v => v is null || !Valid(v.Eye) || !Valid(v.Target))
                || width is < 128 or > 1280 || height is < 128 or > 960)
                return Error("Supply 1..6 eye/target pairs, width 128..1280 and height 128..960.");
            var (path, _) = target.MapSource(false);
            if (path is null || !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase)) return Error("Select a saved Source 1 VMF.");
            var start = Stamp(path);
            string? bsp = null;
            BspVisibility? visibility = null;
            (long, long) built = default;
            if (afterBuild)
            {
                var game = data.Select(configName).Active?.GameDir;
                string local = Path.ChangeExtension(path, ".bsp");
                var candidates = new List<string> { local };
                if (game is not null) candidates.Add(Path.Combine(game, "maps", Path.GetFileName(local)));
                bsp = candidates.Where(File.Exists).Where(f => File.GetLastWriteTimeUtc(f) >= File.GetLastWriteTimeUtc(path))
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (bsp is null) return Error("No matching BSP as recent as this VMF. Compile and run VIS first.");
                built = Stamp(bsp);
                visibility = BspVisibility.Read(bsp);
            }
            var frames = new List<ContentBlock>();
            for (int i = 0; i < views.Length; ++i)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var view = views[i];
                var image = scene.Render(view.Eye, view.Target, width, height, fov, configName: configName,
                    cancellationToken: cancellationToken);
                if (image.IsError == true) return image;
                if (target.MapSource(false).Path != path || Stamp(path) != start || (bsp != null && Stamp(bsp) != built))
                    return Error("Map or compiled BSP changed during the tour. Capture again.");
                var sample = visibility?.At(new Vector3(view.Eye));
                frames.Add(new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        view = i,
                        bsp,
                        pvs = sample,
                        note = afterBuild && sample is null ? "Eye is outside a clustered leaf." : null
                    })
                });
                frames.AddRange(image.Content);
            }
            return new() { Content = frames };
        }
        catch (Exception ex) when (Expected(ex)) { return Error(ex.Message); }
    }

    [McpServerTool(Name = "scene_compare_game", ReadOnly = true)]
    [Description("Pair the saved VMF render with one explicit PNG/JPG from this game's screenshots folder. Supply only the leaf filename, matching eye/target XYZ and horizontal FOV. Returns both images for visual comparison. Never captures a desktop or starts a game. The camera pose and build identity of the game image cannot be inferred.")]
    public CallToolResult CompareGame(string screenshot, float[] eye, float[] targetPoint, float fov = 75,
        int width = 960, int height = 540, string? configName = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var game = data.Select(configName).Active?.GameDir;
            if (game is null) return Error("Specify a game configuration or --game-dir.");
            if (!Valid(eye) || !Valid(targetPoint) || string.IsNullOrWhiteSpace(screenshot) ||
                Path.GetFileName(screenshot) != screenshot || screenshot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Path.GetExtension(screenshot).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg"))
                return Error("Use a PNG or JPEG filename and two XYZ vectors.");
            var folder = new DirectoryInfo(Path.Combine(game, "screenshots"));
            var file = new FileInfo(Path.Combine(folder.FullName, screenshot));
            if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || !file.Exists ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is < 16 or > 8 * 1024 * 1024)
                return Error("Use an existing local game screenshot up to 8 MiB.");
            using var stream = file.OpenRead();
            byte[] bytes = new byte[checked((int)file.Length)];
            stream.ReadExactly(bytes);
            string? type = bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png" :
                bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255 ? "image/jpeg" : null;
            if (type is null) return Error("Invalid screenshot format.");
            var render = scene.Render(eye, targetPoint, width, height, fov, configName: configName, cancellationToken: cancellationToken);
            if (render.IsError == true) return render;
            return new()
            {
                Content = [.. render.Content,
                new TextContentBlock { Text = $"Game reference: {screenshot}. Check matching camera, FOV and build before comparing." },
                ImageContentBlock.FromBytes(bytes, type)]
            };
        }
        catch (Exception ex) when (Expected(ex)) { return Error(ex.Message); }
    }

    private static bool Valid(float[]? xyz) => xyz is { Length: 3 } && xyz.All(float.IsFinite);
    private static (long, long) Stamp(string path) => (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path).Ticks);
    private static bool Expected(Exception e) => e is IOException or InvalidOperationException or InvalidDataException
        or UnauthorizedAccessException or NotSupportedException or ArgumentException or OverflowException;
    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
