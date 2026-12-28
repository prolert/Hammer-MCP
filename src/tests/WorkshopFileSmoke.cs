#:property PublishAot=false
// .NET 10 file-based integration smoke; only synthetic files in a unique TEMP tree are used.
// Usage: dotnet run --file tests/WorkshopFileSmoke.cs -- <hammer-mcp-cli executable> [--keep]
// Uses --stdio --vmf --game-dir exclusively. Never attaches to Hammer or loads private game content.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--keep")
    throw new ArgumentException("Expected CLI executable path and optional --keep.");
string cli = Path.GetFullPath(args[0]);
if (!File.Exists(cli)) throw new FileNotFoundException("Build the CLI in Release first.", cli);
bool keep = args.Length == 2, completed = false;
const string temporaryPrefix = "HammerMcp workshop smoke ";
string root = Directory.CreateTempSubdirectory(temporaryPrefix).FullName;
string maps = Directory.CreateDirectory(Path.Combine(root, "Карты с пробелами")).FullName;
string outputs = Directory.CreateDirectory(Path.Combine(root, "Отдельные результаты")).FullName;
string game = Directory.CreateDirectory(Path.Combine(root, "Synthetic game")).FullName;
string original = Path.Combine(maps, "исходник workshop.vmf");
byte[] originalBytes = Encoding.UTF8.GetBytes(Map());
await File.WriteAllBytesAsync(original, originalBytes);
await Assets(game);
string Output(string name) => Path.Combine(outputs, name + ".vmf");

string[] readOnlyTools = ["brush_geometry_inspect", "spatial_query", "spatial_raycast", "model_collision",
    "visgroup_list", "entity_io", "material_browser", "material_faces"];
string[] mutationTools = ["brush_vertices_deform", "brush_vertices_snap", "brush_vertices_align", "brush_split_plane",
    "brush_merge_convex", "autoclip_generate", "procedural_geometry", "prefab_export", "prefab_insert", "visgroup_create",
    "visgroup_rename", "visgroup_assign", "visgroup_delete", "entity_batch_copy", "texture_align", "material_replace"];
try
{
    await using (var server = new StdioSession(cli, original, game))
    {
        await server.Initialize();
        var names = await server.ToolNames();
        var missing = readOnlyTools.Concat(mutationTools).Where(name => !names.Contains(name)).ToArray();
        Require(missing.Length == 0, "Missing offline tools: " + string.Join(", ", missing));
        Require(!names.Overlaps(["save_map", "terrain_live", "terrain_watch", "terrain_commit_batch"]), "File mode exposed editor-only commands.");
        await CheckStatus(server, original);

        // Brush topology, batch vertex edits, preview, atomic refusal and saved-copy reload.
        var inspected = await server.Call("brush_geometry_inspect", new { brushId = 10 });
        string hash = S(inspected, "sourceHash");
        var mesh = N(inspected, "report");
        Require(A(mesh, "vertices").Count == 8 && A(mesh, "edges").Count == 12 && D(mesh, "volume") == 262144, "Cube topology/volume is incorrect.");
        var top = A(mesh, "vertices").Where(v => D(v!, "position", "z") == 64).ToArray();
        object[] moves = top.Select(v => (object)new { brushId = 10, vertexIndex = I(v!, "index"),
            position = new { x = D(v!, "position", "x"), y = D(v!, "position", "y"), z = 80d } }).ToArray();
        string previewPath = Output("preview must not exist");
        var preview = await server.Call("brush_vertices_deform", new { vertices = moves, outputPath = previewPath, expectedHash = hash });
        Require(B(preview, "preview") && B(preview, "changed") && N(preview, "path") is null && !File.Exists(previewPath), "Preview wrote a VMF.");
        string deformed = Output("deformed");
        CheckCopy(await server.Call("brush_vertices_deform", new { vertices = moves, preview = false, outputPath = deformed, expectedHash = hash }), deformed);
        await OnMap(deformed, async saved => Require(D(await saved.Call("brush_geometry_inspect", new { brushId = 10 }), "report", "volume") == 327680, "Vertex deformation did not survive reload."));

        string rejected = Output("invalid batch must not exist");
        await Reject(server, "brush_vertices_deform", new { vertices = new object[] { moves[0], new { brushId = 20, vertexIndex = 999, position = new { x = 1, y = 2, z = 3 } } }, preview = false, outputPath = rejected });
        Require(!File.Exists(rejected), "Rejected brush batch wrote a partial file.");
        string aligned = Output("aligned face");
        CheckCopy(await server.Call("brush_vertices_align", new { selections = new[] { new { brushId = 10, vertexIndices = top.Select(v => I(v!, "index")).ToArray() } },
            planePoint = new { x = 0, y = 0, z = 80 }, planeNormal = new { x = 0, y = 0, z = 1 }, preview = false, outputPath = aligned }), aligned);
        var snapped = await server.Call("brush_vertices_snap", new { selections = new[] { new { brushId = 10 } }, grid = 16, axes = "xyz" });
        Require(!B(snapped, "changed"), "Snapping an already aligned cube changed its source.");
        string split = Output("split");
        var splitResult = await server.Call("brush_split_plane", new { brushId = 10, planePoint = new { x = 32, y = 0, z = 0 }, planeNormal = new { x = 1, y = 0, z = 0 }, preview = false, outputPath = split });
        CheckCopy(splitResult, split);
        int[] halves = A(splitResult, "report", "brushIds").Select(v => v!.GetValue<int>()).ToArray();
        Require(halves.Length == 2, "Split did not retain both halves.");
        await OnMap(split, async saved =>
        {
            foreach (int id in halves) Require(D(await saved.Call("brush_geometry_inspect", new { brushId = id }), "report", "volume") == 131072, "Split half has wrong volume.");
            string merged = Output("merged");
            CheckCopy(await saved.Call("brush_merge_convex", new { brushIds = halves, preview = false, outputPath = merged }), merged);
            await OnMap(merged, async restored => Require(D(await restored.Call("brush_geometry_inspect", new { brushId = 10 }), "report", "volume") == 262144, "Merge changed the union volume."));
        });
        await CheckOriginal();
        Console.WriteLine("PASS brush: inspect, preview, deformation/reload, invalid batch, align, snap, split/merge");

        // Exact represented geometry, ray distance, revision reuse and explicit stale-revision refusal.
        var query = await server.Call("spatial_query", new { mode = "aabb", min = new[] { 1, 1, 1 }, max = new[] { 3, 3, 3 }, precision = "exact", liveScene = false, includeEntities = false });
        Require(I(query, "matched") == 1 && I(A(query, "matches")[0]!, "item", "id") == 10, "Exact AABB query missed the cube.");
        string revision = S(query, "revision");
        var neighbor = await server.Call("spatial_query", new { mode = "neighbors", referenceId = 10, radius = 0, precision = "exact", liveScene = false, includeEntities = false, revision });
        Require(A(neighbor, "matches").Any(v => I(v!, "item", "id") == 20), "Touching brush was not a spatial neighbor.");
        var free = await server.Call("spatial_query", new { mode = "free", min = new[] { 1000, 1000, 1000 }, max = new[] { 1008, 1008, 1008 }, liveScene = false });
        Require(B(free, "representedSpaceEmpty"), "Empty represented space was occupied.");
        var rays = await server.Call("spatial_raycast", new { origins = new[] { new[] { 32, 32, 128 } }, directions = new[] { new[] { 0, 0, -1 } }, maxDistance = 200, liveScene = false });
        var hit = A(A(rays, "samples")[0]!, "hits")[0]!;
        Require(I(rays, "blocked") == 1 && Math.Abs(D(hit, "distance") - 64) < .001, "Spatial ray did not hit the top face at 64 HU.");
        var retained = await server.Call("spatial_query", new { mode = "aabb", min = new[] { 1, 1, 1 }, max = new[] { 3, 3, 3 }, liveScene = false, revision = S(rays, "revision"), reuseRevision = true });
        Require(B(retained, "snapshotOnly") && S(retained, "freshness") == "not-checked", "Retained snapshot pretended to synchronize.");
        await Reject(server, "spatial_query", new { mode = "aabb", min = new[] { 1, 1, 1 }, max = new[] { 3, 3, 3 }, liveScene = false, revision = "invalid-revision" });
        Console.WriteLine("PASS spatial: exact AABB, neighbors, empty space, ray distance, retained snapshot, stale revision");

        // Real brush and render-triangle queries; absent physics must not become an implicit hull.
        var collision = await server.Call("model_collision", new { brushIds = new[] { 10 }, points = new[] { new[] { 32, 32, 32 }, new[] { 96, 32, 32 } }, rays = new[] { new[] { -8, 32, 32, 1, 0, 0 } } });
        var body = A(collision, "report", "rows")[0]!;
        Require(B(A(body, "points")[0]!, "inside") && !B(A(body, "points")[1]!, "inside"), "Brush collision containment used the wrong volume.");
        Require(Math.Abs(D(A(body, "rays")[0]!, "distance") - 8) < .001, "Brush collision ray distance is incorrect.");
        await Reject(server, "model_collision", new { propIds = new[] { 400 }, geometry = "physics" });
        var model = await server.Call("model_collision", new { propIds = new[] { 400 }, geometry = "mesh", points = new[] { new[] { 512.25, .25, 4 } }, rays = new[] { new[] { 512.25, .25, 4, 0, 0, -1 } } });
        var modelRow = A(model, "report", "rows")[0]!;
        Require(!B(modelRow, "closed") && N(A(modelRow, "points")[0]!, "inside") is null && Math.Abs(D(A(modelRow, "rays")[0]!, "distance") - 4) < .001, "Open model mesh invented containment or missed its triangle.");
        string clipped = Output("autoclip");
        var clips = await server.Call("autoclip_generate", new { brushIds = new[] { 10 }, sliceHeight = 32, preview = false, outputPath = clipped });
        CheckCopy(clips, clipped);
        Require(I(clips, "report", "statistics", "brushes") == 2 && (await File.ReadAllTextAsync(clipped)).Contains("TOOLS/TOOLSPLAYERCLIP", StringComparison.OrdinalIgnoreCase), "Autoclip did not emit two clipped bands.");
        string budget = Output("budget must not exist");
        await Reject(server, "autoclip_generate", new { brushIds = new[] { 10 }, sliceHeight = 16, maxBrushes = 1, preview = false, outputPath = budget });
        Require(!File.Exists(budget), "Autoclip budget failure wrote a file.");
        Console.WriteLine("PASS collision: brush points/rays, mesh triangle, missing physics refusal, sliced PLAYERCLIP, budget refusal");

        string generated = Output("procedural shapes");
        string shapes = """
        [{"kind":"box","origin":[1024,0,0],"size":[64,64,64]},
         {"kind":"stairs","origin":[1152,0,0],"size":[128,64,64],"steps":4},
         {"kind":"arch","origin":[1408,0,64],"size":[128,32,128],"radius":64,"innerRadius":48,"segments":8},
         {"kind":"tunnel","origin":[1664,0,64],"size":[128,32,128],"radius":64,"innerRadius":48,"segments":8},
         {"kind":"pipe","origin":[1920,0,0],"size":[128,128,64],"radius":64,"innerRadius":48,"segments":8},
         {"kind":"road","origin":[2176,0,0],"path":[[0,0,0],[128,0,8],[256,64,16]],"width":32,"thickness":8},
         {"kind":"rock","origin":[2560,0,0],"size":[64,64,64],"seed":17},
         {"kind":"cliff","origin":[2688,0,0],"size":[64,64,128],"seed":19}]
        """;
        var procedural = await server.Call("procedural_geometry", new { primitivesJson = shapes, maxBrushes = 128, preview = false, outputPath = generated });
        CheckCopy(procedural, generated);
        Require(I(procedural, "report", "shapes") == 8 && I(procedural, "report", "brushes") > 8, "Procedural package missed shapes.");
        await OnMap(generated, async saved => Require(I(await saved.Call("spatial_query", new { mode = "aabb", min = new[] { 1000, -128, -128 }, max = new[] { 3000, 256, 256 }, liveScene = false, includeEntities = false }), "matched") == I(procedural, "report", "brushes"), "Generated brushes did not reload into the spatial index."));
        Console.WriteLine("PASS procedural: box, stairs, arch, tunnel, pipe, road, seeded rock/cliff, saved reload");

        // Closed prefab dependencies and fresh IDs/targetnames on insertion.
        string prefab = Output("prefab");
        var exported = await server.Call("prefab_export", new { objectIds = new[] { 10, 300, 301 }, anchor = new[] { 0, 0, 0 }, preview = false, outputPath = prefab });
        CheckCopy(exported, prefab);
        Require(I(exported, "report", "solids") == 1 && I(exported, "report", "entities") == 2, "Prefab export selection is incorrect.");
        string inserted = Output("prefab inserted");
        CheckCopy(await server.Call("prefab_insert", new { prefabPath = prefab, position = new[] { 256, 128, 64 }, nameSpace = "smoke1", preview = false, outputPath = inserted }), inserted);
        await OnMap(inserted, async saved =>
        {
            var io = await saved.Call("entity_io", new { targetname = "smoke1_relay", direction = "outbound" });
            var edge = A(io, "result", "edges").Single()!;
            Require(S(edge, "connection", "target") == "smoke1_door" && A(edge, "targetIds").Count == 1, "Prefab did not rewrite an internal output target.");
        });
        await Reject(server, "prefab_export", new { objectIds = new[] { 300 } });
        Console.WriteLine("PASS prefab: closed dependency export, translated insertion, namespace/output rewrite, incomplete selection refusal");

        // Manual visgroups remain copy-only and deletion retains their member objects.
        string vgCreate = Output("visgroup create");
        CheckCopy(await server.Call("visgroup_create", new { name = "Smoke", id = 9000, color = "50 100 150", preview = false, outputPath = vgCreate }), vgCreate);
        string vgRename = Output("visgroup rename");
        await OnMap(vgCreate, async saved => CheckCopy(await saved.Call("visgroup_rename", new { id = 9000, name = "Smoke renamed", preview = false, outputPath = vgRename }), vgRename));
        string vgAssign = Output("visgroup assign");
        await OnMap(vgRename, async saved => CheckCopy(await saved.Call("visgroup_assign", new { id = 9000, objectIds = new[] { 10, 300 }, preview = false, outputPath = vgAssign }), vgAssign));
        string vgDelete = Output("visgroup delete");
        await OnMap(vgAssign, async saved =>
        {
            var group = A(await saved.Call("visgroup_list", new { }), "report", "groups").Single()!;
            Require(S(group, "name") == "Smoke renamed" && A(group, "objectIds").Select(v => v!.GetValue<int>()).Order().SequenceEqual(new[] { 10, 300 }), "Visgroup memberships/names did not survive reload.");
            CheckCopy(await saved.Call("visgroup_delete", new { id = 9000, preview = false, outputPath = vgDelete }), vgDelete);
        });
        await OnMap(vgDelete, async saved =>
        {
            Require(A(await saved.Call("visgroup_list", new { }), "report", "groups").Count == 0, "Deleted visgroup survived.");
            Require(D(await saved.Call("brush_geometry_inspect", new { brushId = 10 }), "report", "volume") == 262144, "Visgroup deletion removed geometry.");
        });
        Console.WriteLine("PASS visgroup: create, rename, assign, list/reload, delete without object deletion");

        var graph = await server.Call("entity_io", new { entityId = 300, direction = "outbound" });
        Require(A(graph, "result", "edges").Count == 1 && A(A(graph, "result", "edges")[0]!, "targetIds")[0]!.GetValue<int>() == 301, "Entity I/O graph did not resolve its target.");
        string entityCopy = Output("entity batch");
        string edits = """[{"entityId":300,"set":{"targetname":"relay_changed","message":"smoke value"},"position":[8,16,24],"outputs":[{"action":"replace","index":0,"output":"OnTrigger","target":"door","input":"Disable","delay":0.5,"timesToFire":1}]}]""";
        CheckCopy(await server.Call("entity_batch_copy", new { editsJson = edits, preview = false, outputPath = entityCopy }), entityCopy);
        await OnMap(entityCopy, async saved =>
        {
            var changed = await saved.Call("entity_io", new { targetname = "relay_changed", direction = "outbound" });
            var connection = N(A(changed, "result", "edges").Single()!, "connection");
            Require(S(connection, "input") == "Disable" && D(connection, "delay") == .5, "Entity output edit did not survive reload.");
            Require((await File.ReadAllTextAsync(entityCopy)).Contains("8 16 24", StringComparison.Ordinal), "Entity position was not written.");
        });
        await Reject(server, "entity_batch_copy", new { editsJson = """[{"entityId":300,"set":{"message":"partial"}},{"entityId":999,"set":{"message":"bad"}}]""", preview = false, outputPath = rejected });
        Require(!File.Exists(rejected), "Entity batch failure wrote a partial copy.");
        Console.WriteLine("PASS entities: resolved I/O, key/position/output batch, reload, atomic invalid batch refusal");

        // Synthetic material/texture/model thumbnails and exact face texture edits.
        var browserRaw = await server.RawCall("material_browser", new { limit = 8, thumbnailSize = 64, columns = 3 });
        var browser = StdioSession.Json(browserRaw);
        var entries = A(browser, "entries");
        Require(entries.Count == 3 && entries.All(e => !B(e!, "fallback")), "Synthetic VMT/VTF/MDL browser entries were missing or unsupported.");
        var imageBlock = A(browserRaw, "content").Single(c => S(c!, "type") == "image")!;
        byte[] png = Convert.FromBase64String(S(imageBlock, "data"));
        Require(png.Length > 24 && png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Material browser returned invalid PNG.");
        await File.WriteAllBytesAsync(Path.Combine(outputs, "material browser.png"), png);
        var faces = await server.Call("material_faces", new { sideIds = new[] { 100 } });
        Require(A(faces, "report", "faces").Count == 1, "Face inspection missed its side ID.");
        string textured = Output("texture alignment");
        CheckCopy(await server.Call("texture_align", new { sideIds = new[] { 100 }, rotation = 90, scaleU = .5, shiftU = 8, preview = false, outputPath = textured, expectedHash = hash }), textured);
        await OnMap(textured, async saved =>
        {
            var face = A(await saved.Call("material_faces", new { sideIds = new[] { 100 } }), "report", "faces").Single()!;
            Require(S(face, "rotation") == "90" && S(face, "uAxis").Contains("8] 0.5", StringComparison.Ordinal), "Texture alignment did not survive reload.");
            Require(D(await saved.Call("brush_geometry_inspect", new { brushId = 10 }), "report", "volume") == 262144, "Texture alignment changed geometry.");
        });
        string materialCopy = Output("material replacement");
        CheckCopy(await server.Call("material_replace", new { sideIds = new[] { 100 }, materialId = "materials/smoke/red.vmt", preview = false, outputPath = materialCopy }), materialCopy);
        await OnMap(materialCopy, async saved => Require(S(A(await saved.Call("material_faces", new { sideIds = new[] { 100 } }), "report", "faces").Single()!, "material") == "smoke/red", "VMT browser ID was not canonicalized to the material name."));
        Console.WriteLine("PASS materials: VMT/VTF/MDL PNG sheet, face IDs, rotation/scale/shift, VMT replacement, unchanged geometry");

        await Reject(server, "texture_align", new { sideIds = new[] { 100 }, shiftU = 9, preview = false, outputPath = rejected, expectedHash = new string('0', 64) });
        await Reject(server, "material_replace", new { sideIds = new[] { 100 }, materialId = "smoke/red", preview = false, outputPath = original });
        await Reject(server, "material_replace", new { sideIds = new[] { 100 }, materialId = "smoke/red", preview = false, outputPath = materialCopy });
        Require(!File.Exists(rejected), "Stale-hash refusal wrote a file.");
        await CheckOriginal();
        Console.WriteLine("PASS copy contract: source hash, stale rejection, original/existing-output overwrite protection, Unicode paths");
    }

    await using (var basic = new StdioSession(cli, original, game, basic: true))
    {
        await basic.Initialize();
        var names = await basic.ToolNames();
        Require(readOnlyTools.All(names.Contains), "Basic lost workshop inspection tools.");
        Require(!names.Overlaps(mutationTools), "Basic exposed workshop mutations.");
        await basic.Call("material_faces", new { sideIds = new[] { 100 } });
        await basic.Call("entity_io", new { entityId = 300 });
        await basic.Call("spatial_query", new { mode = "aabb", min = new[] { 1, 1, 1 }, max = new[] { 3, 3, 3 }, liveScene = false });
    }
    await CheckOriginal();
    completed = true;
    Console.WriteLine("PASS: all offline workshop groups, copy/reload regressions and read-only Basic. No Hammer attachment or compilation performed.");
}
finally
{
    if (completed && !keep) Cleanup(root, temporaryPrefix);
    else Console.Error.WriteLine("Smoke artifacts retained at: " + root);
}

async Task OnMap(string path, Func<StdioSession, Task> test)
{
    await using var saved = new StdioSession(cli, path, game);
    await saved.Initialize();
    await CheckStatus(saved, path);
    await test(saved);
}
async Task CheckOriginal() => Require((await File.ReadAllBytesAsync(original)).AsSpan().SequenceEqual(originalBytes), "The input VMF was overwritten.");
static async Task CheckStatus(StdioSession server, string path)
{
    var status = await server.Call("hammer_status", new { });
    Require(S(status, "mode") == "File" && !B(status, "liveEdits") && N(status, "shellChannel")?.GetValue<bool>() != true && SamePath(S(status, "openMap"), path), "CLI was not isolated in --vmf File mode.");
}
static void CheckCopy(JsonNode result, string expected)
{
    Require(B(result, "ok") && B(result, "changed") && !B(result, "preview") && SamePath(S(result, "path"), expected) && File.Exists(expected), "Tool did not publish the requested separate VMF: " + result);
}
static async Task Reject(StdioSession server, string name, object arguments)
{
    var result = await server.Call(name, arguments, allowError: true);
    Require(N(result, "ok")?.GetValue<bool>() == false || N(result, "error") is not null, name + " accepted an invalid operation: " + result);
}
static JsonNode? N(JsonNode? node, params string[] path)
{
    foreach (string key in path)
    {
        if (node is not JsonObject obj) return null;
        node = obj.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
    }
    return node;
}
static string S(JsonNode? node, params string[] path) => N(node, path)?.GetValue<string>() ?? "";
static int I(JsonNode? node, params string[] path) => N(node, path)?.GetValue<int>() ?? throw new InvalidOperationException("Missing integer: " + string.Join('.', path));
static double D(JsonNode? node, params string[] path) => N(node, path)?.GetValue<double>() ?? throw new InvalidOperationException("Missing number: " + string.Join('.', path));
static bool B(JsonNode? node, params string[] path) => N(node, path)?.GetValue<bool>() ?? false;
static JsonArray A(JsonNode? node, params string[] path) => N(node, path)?.AsArray() ?? throw new InvalidOperationException("Missing array: " + string.Join('.', path));
static bool SamePath(string a, string b) => Path.IsPathFullyQualified(a) && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison());
static StringComparison PathComparison() => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
static void Require(bool ok, string error) { if (!ok) throw new InvalidOperationException(error); }

static string Map() => "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n" +
    Box(10, 100, 0, 64) + Box(20, 200, 64, 128) + "}\n" +
    "entity\n{\n\"id\" \"300\"\n\"classname\" \"logic_relay\"\n\"targetname\" \"relay\"\n\"origin\" \"8 8 80\"\nconnections\n{\n\"OnTrigger\" \"door,Enable,,0,-1\"\n}\n}\n" +
    "entity\n{\n\"id\" \"301\"\n\"classname\" \"info_target\"\n\"targetname\" \"door\"\n\"origin\" \"128 8 80\"\n}\n" +
    "entity\n{\n\"id\" \"400\"\n\"classname\" \"prop_static\"\n\"model\" \"models/smoke/triangle.mdl\"\n\"origin\" \"512 0 0\"\n\"angles\" \"0 0 0\"\n}\n";
static string Box(int id, int firstSide, int x0, int x1)
{
    string[] planes = [$"({x0} 64 64) ({x1} 64 64) ({x1} 0 64)", $"({x0} 0 0) ({x1} 0 0) ({x1} 64 0)",
        $"({x0} 64 64) ({x0} 0 64) ({x0} 0 0)", $"({x1} 64 0) ({x1} 0 0) ({x1} 0 64)",
        $"({x1} 64 64) ({x0} 64 64) ({x0} 64 0)", $"({x1} 0 0) ({x0} 0 0) ({x0} 0 64)"];
    var text = new StringBuilder($"solid\n{{\n\"id\" \"{id}\"\n");
    for (int i = 0; i < planes.Length; i++) text.Append(CultureInfo.InvariantCulture, $"side\n{{\n\"id\" \"{firstSide + i}\"\n\"plane\" \"{planes[i]}\"\n\"material\" \"tools/toolsnodraw\"\n\"uaxis\" \"[1 0 0 0] 0.25\"\n\"vaxis\" \"[0 -1 0 0] 0.25\"\n\"rotation\" \"0\"\n\"lightmapscale\" \"16\"\n\"smoothing_groups\" \"0\"\n}}\n");
    return text.Append("}\n").ToString();
}
static async Task Assets(string root)
{
    Directory.CreateDirectory(Path.Combine(root, "materials", "smoke"));
    Directory.CreateDirectory(Path.Combine(root, "models", "smoke"));
    await File.WriteAllTextAsync(Path.Combine(root, "gameinfo.txt"), "\"GameInfo\"\n{\n\"game\" \"Synthetic workshop smoke\"\nFileSystem\n{\n\"SteamAppId\" \"0\"\nSearchPaths\n{\n\"Game\" \"|gameinfo_path|.\"\n}\n}\n}\n");
    await File.WriteAllTextAsync(Path.Combine(root, "materials", "smoke", "red.vmt"), "UnlitGeneric { \"$basetexture\" \"smoke/red\" }");
    var vtf = new byte[84]; "VTF\0"u8.CopyTo(vtf);
    Int(vtf, 4, 7); Int(vtf, 8, 2); Int(vtf, 12, 80); Short(vtf, 16, 1); Short(vtf, 18, 1); Short(vtf, 24, 1); Int(vtf, 57, -1); Short(vtf, 63, 1); vtf[56] = 1; vtf[80] = 255; vtf[83] = 255;
    await File.WriteAllBytesAsync(Path.Combine(root, "materials", "smoke", "red.vtf"), vtf);
    var mdl = new byte[520]; var vvd = new byte[208]; var vtx = new byte[158];
    "IDST"u8.CopyTo(mdl); Int(mdl, 4, 48); Int(mdl, 152, 16); Int(mdl, 232, 1); Int(mdl, 236, 240);
    Int(mdl, 244, 1); Int(mdl, 248, 1); Int(mdl, 252, 16); Int(mdl, 328, 1); Int(mdl, 332, 148); Int(mdl, 412, 3);
    "IDSV"u8.CopyTo(vvd); Int(vvd, 4, 4); Int(vvd, 16, 3); Int(vvd, 56, 64); Int(vvd, 128, BitConverter.SingleToInt32Bits(1)); Int(vvd, 180, BitConverter.SingleToInt32Bits(1));
    foreach (int vertex in new[] { 64, 112, 160 }) Int(vvd, vertex + 36, BitConverter.SingleToInt32Bits(1));
    Int(vtx, 0, 7); Int(vtx, 28, 1); Int(vtx, 32, 36); Int(vtx, 36, 1); Int(vtx, 40, 8); Int(vtx, 44, 1); Int(vtx, 48, 8); Int(vtx, 52, 1); Int(vtx, 56, 12);
    Int(vtx, 64, 1); Int(vtx, 68, 9); Int(vtx, 73, 3); Int(vtx, 77, 25); Int(vtx, 81, 3); Int(vtx, 85, 52); Int(vtx, 89, 1); Int(vtx, 93, 58);
    Short(vtx, 102, 0); Short(vtx, 111, 1); Short(vtx, 120, 2); Short(vtx, 125, 0); Short(vtx, 127, 1); Short(vtx, 129, 2); Int(vtx, 131, 3); vtx[149] = 1;
    await File.WriteAllBytesAsync(Path.Combine(root, "models", "smoke", "triangle.mdl"), mdl);
    await File.WriteAllBytesAsync(Path.Combine(root, "models", "smoke", "triangle.vvd"), vvd);
    await File.WriteAllBytesAsync(Path.Combine(root, "models", "smoke", "triangle.dx90.vtx"), vtx);
    static void Int(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
    static void Short(byte[] b, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), value);
}
static void Cleanup(string root, string prefix)
{
    string full = Path.GetFullPath(root), temporaryParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    Require(full.StartsWith(temporaryParent, PathComparison()) && Path.GetFileName(full).StartsWith(prefix, StringComparison.Ordinal), "Cleanup target is outside this smoke's unique TEMP directory.");
    var directories = new List<string> { full };
    for (int i = 0; i < directories.Count; i++)
    {
        Require((File.GetAttributes(directories[i]) & FileAttributes.ReparsePoint) == 0, "Refusing cleanup through a redirected directory.");
        foreach (string child in Directory.EnumerateDirectories(directories[i]))
        {
            Require(Path.GetFullPath(child).StartsWith(full + Path.DirectorySeparatorChar, PathComparison()) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0, "Refusing redirected child cleanup.");
            directories.Add(child);
        }
    }
    foreach (string directory in directories.AsEnumerable().Reverse())
    {
        foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
        Directory.Delete(directory, recursive: false);
    }
}

sealed class StdioSession : IAsyncDisposable
{
    private readonly Process _server;
    private readonly Task _stderr;
    private readonly StringBuilder _errors = new();
    private int _sequence;
    public StdioSession(string executable, string vmf, string game, bool basic = false)
    {
        _server = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--stdio", "--vmf", vmf, "--game-dir", game, "--mode", basic ? "Basic" : "Auto" },
        }) ?? throw new InvalidOperationException("Could not launch the CLI.");
        _stderr = Task.Run(async () =>
        {
            while (await _server.StandardError.ReadLineAsync() is { } line)
                lock (_errors) { _errors.AppendLine(line); if (_errors.Length > 16000) _errors.Remove(0, _errors.Length - 16000); }
        });
    }
    public async Task Initialize()
    {
        var result = await Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "workshop-file-smoke", version = "1" } });
        Check(result["protocolVersion"] is not null && result["serverInfo"] is not null, "Missing MCP server identity/protocol.");
        await _server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await _server.StandardInput.FlushAsync();
    }
    public async Task<HashSet<string>> ToolNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal); string? cursor = null;
        do
        {
            var result = await Rpc("tools/list", cursor is null ? new { } : (object)new { cursor });
            foreach (var tool in result["tools"]!.AsArray()) names.Add((string)tool!["name"]!);
            cursor = (string?)result["nextCursor"];
        } while (cursor is not null);
        return names;
    }
    public Task<JsonNode> RawCall(string name, object arguments) => Rpc("tools/call", new { name, arguments });
    public async Task<JsonNode> Call(string name, object arguments, bool allowError = false)
    {
        var raw = await RawCall(name, arguments);
        Check(allowError || (bool?)raw["isError"] != true, name + ": " + raw);
        var result = Json(raw);
        Check(allowError || (result["error"] is null && (bool?)result["ok"] != false), name + ": " + result);
        return result;
    }
    public static JsonNode Json(JsonNode raw)
    {
        string? text = (string?)raw["content"]?.AsArray().FirstOrDefault(c => (string?)c?["type"] == "text")?["text"];
        return raw["structuredContent"] ?? (text is null ? null : JsonNode.Parse(text)) ?? throw new InvalidOperationException("Tool returned no JSON result: " + raw);
    }
    private async Task<JsonNode> Rpc(string method, object parameters)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        int id = ++_sequence;
        try
        {
            await _server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, id, @params = parameters }).AsMemory(), timeout.Token);
            await _server.StandardInput.FlushAsync(timeout.Token);
            while (await _server.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                var response = JsonNode.Parse(line)!;
                if (response["id"] is not JsonValue key || !key.TryGetValue<int>(out int responseId) || responseId != id) continue;
                return response["result"] ?? throw new InvalidOperationException("JSON-RPC error: " + line);
            }
            await _stderr;
            throw new EndOfStreamException(method + ": CLI exited. " + Errors());
        }
        catch (OperationCanceledException ex) { throw new TimeoutException(method + " timed out. " + Errors(), ex); }
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_server.HasExited)
            {
                _server.StandardInput.Close();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await _server.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { _server.Kill(entireProcessTree: true); await _server.WaitForExitAsync(); }
            }
            await _stderr;
        }
        finally { _server.Dispose(); }
    }
    private string Errors() { lock (_errors) return _errors.ToString(); }
    private void Check(bool ok, string error) { if (!ok) throw new InvalidOperationException(error + " " + Errors()); }
}
