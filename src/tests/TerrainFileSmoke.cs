#:property PublishAot=false
// .NET 10 file-based smoke test. Only a temporary copy of samples/terrain-lab.vmf is edited.
// Usage: dotnet run --file tests/TerrainFileSmoke.cs -- <hammer-mcp-cli executable> <terrain-lab.vmf>
// No Hammer process, adapter, clipboard or desktop is needed.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 2)
    throw new ArgumentException("Expected CLI executable path and samples/terrain-lab.vmf path.");
var cli = Path.GetFullPath(args[0]);
var sample = Path.GetFullPath(args[1]);
if (!File.Exists(cli) || !File.Exists(sample))
    throw new FileNotFoundException("The CLI executable and sample VMF must exist.");

const int sideId = 45, row = 4, column = 4;
const float editedAlpha = 211;
const string temporaryPrefix = "HammerMcp файловый smoke ";
var originalBytes = await File.ReadAllBytesAsync(sample);
var root = Directory.CreateTempSubdirectory(temporaryPrefix).FullName;
var maps = Directory.CreateDirectory(Path.Combine(root, "Карты с пробелами")).FullName;
var original = Path.Combine(maps, "terrain lab исходник.vmf");
string? generatedCopy = null;
try
{
    await File.WriteAllBytesAsync(original, originalBytes);
    float[] editedPosition;
    await using (var server = new StdioSession(cli, original))
    {
        await server.Initialize();
        var toolNames = await server.ToolNames();
        string[] terrainNames =
        [
            "terrain_inspect", "terrain_neighbors", "terrain_find_gaps", "terrain_validate", "terrain_sculpt",
            "terrain_paint_alpha", "terrain_sew", "terrain_conform", "terrain_set_vertices", "terrain_power",
            "terrain_history", "terrain_preview", "terrain_apply", "terrain_dab", "terrain_pick_vertex", "terrain_profile",
        ];
        Require(terrainNames.All(toolNames.Contains) && toolNames.Contains("terrain_batch") && toolNames.Contains("terrain_sync"),
            "Missing saved-file terrain tools.");
        Require(!toolNames.Overlaps(["save_map", "terrain_live", "terrain_watch", "terrain_commit_batch"]),
            "File mode exposed an editor-only operation.");
        await CheckStatus(server, original);

        var summary = await server.Call("map_summary", new { });
        Require(SamePath((string?)summary["path"], original) && (int?)summary["summary"]?["brushes"] > 0 &&
            summary["summary"]?["mapVersion"] is not null, "map_summary did not describe the saved sample.");
        var scan = await server.Call("map_index", new { action = "scan" });
        Require((int?)scan["total"] > 0, "Spatial index was empty.");
        var local = await server.Call("map_index", new { layer = "displacement", center = new[] { 96, 96, 0 }, radius = 32 });
        Require((int?)local["returned"] > 0, "No local terrain in the index.");
        var view = new { eye = new[] { 320, -80, 258 }, target = new[] { 180, 96, 10 } };
        var scene = await server.Call("scene_render", new { view.eye, view.target, width = 400, height = 240, seams = true });
        var pixel = await server.Call("scene_pick", new { renderId = (string)scene["renderId"]!, x = 200, y = 120 });
        Require((int?)pixel["hit"]?["sideId"] == 45 && (float?)pixel["hit"]?["depth"] > 0, "Wrong center pixel in software view.");
        var tour = await server.RawCall("scene_tour", new { views = new[] { view, view }, width = 320, height = 192 });
        Require(tour["content"]!.AsArray().Count(c => (string?)c?["type"] == "image") == 2, "Headless tour missed a view.");
        var path = new { waypoints = new[] { new[] { 414, 96, 0 }, new[] { 620, 96, 0 } } };
        var route = await server.Call("player_route", path);
        Require((bool?)route["result"]?["isValid"] == true, "Clear terrain did not support the player.");
        var clips = await server.Call("clip_generate", new
        {
            contourPoints = new[] { new[] { 480, 40, 0 }, new[] { 560, 40, 0 }, new[] { 520, 160, 0 } },
            minZ = 0, maxZ = 140, preview = false
        });
        await using (var blocked = new StdioSession(cli, (string)clips["copy"]!))
        {
            await blocked.Initialize();
            var block = await blocked.Call("clip_validate", path);
            Require((bool?)block["result"]?["isValid"] == false && (int?)block["result"]?["clipSolids"] == 1,
                "Generated clip did not block the route.");
        }

        var inspection = await Inspect(server);
        var neighbors = await server.Call("terrain_neighbors", new { sideId });
        var seam = neighbors["seams"]!.AsArray().Single()!;
        Require(seam["maxGap"]!.GetValue<float>() < .0001f, "False crack between flush classic VMF displacements: " + seam);
        var face = Face(inspection);
        Require((int?)face["power"] == 3 && (int?)face["size"] == 9, "Expected the sample's power-3 side 45.");
        var center = Vertex(face);
        var initialAlpha = center["alpha"]!.GetValue<float>();
        Require(initialAlpha != editedAlpha, "The sample must start with a different center alpha.");
        editedPosition = center["position"]!.AsArray().Select(p => p!.GetValue<float>()).ToArray();
        editedPosition[2] += 8;
        var token = Token(inspection);
        var edit = new
        {
            token,
            vertices = new[] { new { sideId, row, column, position = editedPosition, alpha = 73f } },
            maxMove = 16,
        };
        var staged = await server.Call("terrain_set_vertices", edit);
        Require((int?)staged["changedFaces"] == 1 && Token(staged) != token, "Exact center edit did not rotate the draft token.");
        var stale = await server.Call("terrain_set_vertices", edit, allowError: true);
        Require((bool?)stale["ok"] == false &&
            ((string?)stale["error"])?.Contains("stale", StringComparison.OrdinalIgnoreCase) == true,
            "A stale revision token was accepted.");
        var painted = await server.Call("terrain_paint_alpha", new
        {
            token = Token(staged), sideIds = new[] { sideId }, center = editedPosition, radius = 1,
            alpha = editedAlpha, strength = 1, falloff = "constant", preserveBorders = true,
        });
        Require((int?)painted["changedFaces"] == 1 && Token(painted) != Token(staged), "Center alpha paint did not persist in the draft.");
        CheckVertex(Vertex(Face(await Inspect(server))), editedPosition, editedAlpha);

        var preview = await server.RawCall("terrain_preview", new { sideIds = new[] { sideId }, view = "alpha", size = 800 });
        Require((bool?)preview["isError"] != true, "terrain_preview returned an error: " + preview);
        var png = preview["content"]!.AsArray().FirstOrDefault(c => (string?)c?["type"] == "image" && (string?)c["mimeType"] == "image/png");
        Require(png is not null, "terrain_preview did not return a PNG image block.");
        var image = Convert.FromBase64String((string)png!["data"]!);
        Require(image.Length > 24 && image.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "terrain_preview returned invalid PNG data.");

        var validation = await server.Call("terrain_validate", new { });
        Require((bool?)validation["isValid"] == true && (int?)validation["newDegenerateTriangles"] == 0 &&
            (int?)validation["newInvertedTriangles"] == 0 && (int?)validation["regressedSeams"] == 0,
            "The staged center edit failed terrain validation.");
        var applied = await server.Call("terrain_apply", new
        {
            token = Token(painted), live = true, allowClipboardOverwrite = true, openCopy = true,
        });
        Require((bool?)applied["ok"] == true && (string?)applied["mode"] == "copy",
            "File mode must use a separate copy even when all live/clipboard/open flags are true: " + applied);
        generatedCopy = (string?)applied["copy"];
        var generated = Path.Combine(maps, "generated");
        Require(generatedCopy is not null && Path.IsPathFullyQualified(generatedCopy) && File.Exists(generatedCopy) &&
            SamePath(Path.GetDirectoryName(generatedCopy), generated) && generatedCopy.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase),
            "terrain_apply did not create its VMF directly in the temporary map's generated/ directory.");
        Require(!(await File.ReadAllBytesAsync(generatedCopy!)).AsSpan().SequenceEqual(originalBytes), "The generated copy contains no changes.");
        await CheckOriginals();
    }

    await using (var restarted = new StdioSession(cli, generatedCopy!))
    {
        await restarted.Initialize();
        await CheckStatus(restarted, generatedCopy!);
        var restored = await Inspect(restarted);
        Require((int?)Face(restored)["power"] == 3, "The copied displacement changed power.");
        CheckVertex(Vertex(Face(restored)), editedPosition, editedAlpha);
        await CheckOriginals();
    }
    await using (var basic = new StdioSession(cli, original, basic: true))
    {
        await basic.Initialize();
        var tools = await basic.ToolNames();
        Require(tools.Contains("terrain_preview") && tools.Contains("terrain_inspect") &&
            !tools.Overlaps(["terrain_commit_batch", "terrain_apply", "terrain_dab", "terrain_set_vertices", "terrain_batch", "save_map", "clip_generate", "prop_scatter"]),
            "Basic must be read-only.");
        await Inspect(basic);
    }

    await using (var direct = new StdioSession(cli, original))
    {
        await direct.Initialize();
        var before = await Inspect(direct);
        var revision = Token(before);
        var unchanged = Face(before).DeepClone();
        var boundary = await direct.Call("terrain_dab", new
        {
            token = revision, sideId, row = 0, column, channel = "z", amount = 8, size = 1,
        }, allowError: true);
        Require((bool?)boundary["ok"] == false, "Native dab accepted a boundary vertex.");
        var afterBoundary = await Inspect(direct);
        Require(Token(afterBoundary) == revision && (int?)afterBoundary["staged"] == 0 &&
            JsonNode.DeepEquals(Face(afterBoundary), unchanged), "Rejected boundary dab changed the draft.");

        var staged = await direct.Call("terrain_dab", new
        {
            token = revision, sideId, row, column, channel = "z", amount = 8, size = 3,
        });
        Require((int?)staged["changedFaces"] == 1 && Token(staged) != revision,
            "Native dab did not stage a versioned face change.");
        var expected = unchanged.DeepClone();
        foreach (var vertex in expected["vertices"]!.AsArray())
        {
            int distance = Math.Abs(vertex!["row"]!.GetValue<int>() - row) +
                Math.Abs(vertex["column"]!.GetValue<int>() - column);
            if (distance <= 1)
                vertex["position"]![2] = vertex["position"]![2]!.GetValue<float>() + (distance == 0 ? 8 : 4);
        }
        Require(JsonNode.DeepEquals(Face(await Inspect(direct))["vertices"], expected["vertices"]),
            "Native 3x3 dab did not produce the predicted center and neighbor weights.");

        var generated = Path.Combine(maps, "generated");
        int copiesBeforeConflict = Directory.EnumerateFiles(generated, "*.vmf").Count();
        var conflicting = await direct.Call("terrain_apply", new
        {
            token = Token(staged), direct = true, allowClipboardOverwrite = true,
        }, allowError: true);
        Require((bool?)conflicting["ok"] == false && (string?)conflicting["mode"] == "refused" &&
            Directory.EnumerateFiles(generated, "*.vmf").Count() == copiesBeforeConflict &&
            Token(await Inspect(direct)) == Token(staged),
            "Conflicting direct and brush-replacement flags changed the draft or wrote a copy.");
        await CheckOriginals();

        var applied = await direct.Call("terrain_apply", new { token = Token(staged), direct = true });
        string copy = (string?)applied["copy"] ?? throw new InvalidOperationException("Offline native dab returned no copy.");
        Require((bool?)applied["ok"] == true && (string?)applied["mode"] == "copy" &&
            (int?)applied["undoSteps"] == 0 && File.Exists(copy) &&
            SamePath(Path.GetDirectoryName(copy), generated) && !SamePath(copy, original),
            "Offline direct=true must create a separate VMF with no editor undo steps.");
        await using var saved = new StdioSession(cli, copy);
        await saved.Initialize();
        await CheckStatus(saved, copy);
        var restored = Face(await Inspect(saved));
        Require((int?)restored["sideId"] == (int?)unchanged["sideId"] &&
            (int?)restored["brushId"] == (int?)unchanged["brushId"] &&
            (int?)restored["power"] == (int?)unchanged["power"] &&
            JsonNode.DeepEquals(restored["vertices"], expected["vertices"]),
            "Offline direct copy did not preserve IDs and the complete predicted displacement grid.");
        await CheckOriginals();
    }

    // Ordinary UTF-8, BOM and older code-page files must retain bytes outside edited VMF rows.
    foreach (byte[] prefix in new byte[][] { Encoding.UTF8.Preamble.ToArray(), [47, 47, 32, 0xC0, 0xCF, 0xFF, 13, 10] })
    {
        var path = Path.Combine(maps, "encoding.vmf");
        var input = prefix.Concat(originalBytes).ToArray();
        await File.WriteAllBytesAsync(path, input);
        await using var test = new StdioSession(cli, path);
        await test.Initialize();
        var revision = Token(await Inspect(test));
        object Stroke(string mode, int amount) => new { sideIds = new[] { sideId }, mode, amount, radius = 150, center = new[] { 96, 96, 0 } };
        var first = Stroke("raise", 16);
        var invalid = await test.Call("terrain_batch", new { token = revision, strokes = new[] { first, Stroke("bad", 10) } }, allowError: true);
        Require((bool?)invalid["ok"] == false && Token(await Inspect(test)) == revision, "Partial failed batch.");
        var edits = new { token = revision, strokes = new[] { first, Stroke("alpha", 178) } };
        var batch = await test.Call("terrain_batch", edits);
        Require((int?)batch["undoDepth"] == 1, "Multiple strokes did not share a draft undo.");
        var undo = await test.Call("terrain_history", new { token = Token(batch) });
        Require((int?)undo["stagedFaces"] == 0, "Batch undo failed.");
        batch = await test.Call("terrain_batch", new { token = Token(undo), edits.strokes });
        byte[] external = [.. input, .. "\r\n// external edit\r\n"u8];
        await File.WriteAllBytesAsync(path, external);
        var stale = await test.Call("terrain_apply", new { token = Token(batch) }, allowError: true);
        Require((bool?)stale["ok"] == false, "Saved file changed and the server applied anyway.");
        var sync = await test.Call("terrain_sync", new { token = Token(batch) });
        Require((bool?)sync["changed"] == true && (int?)sync["stagedFaces"] == 1, "Reconciliation dropped the staged strokes.");
        var apply = await test.Call("terrain_apply", new { token = Token(sync) });
        var result = await File.ReadAllBytesAsync((string)apply["copy"]!);
        Require(result.AsSpan().StartsWith(prefix) && result.AsSpan().EndsWith("// external edit\r\n"u8) &&
            (await File.ReadAllBytesAsync(path)).AsSpan().SequenceEqual(external), "Encoding or unrelated file content changed.");
        var again = await test.Call("terrain_batch", new { token = Token(await Inspect(test)), edits.strokes });
        await File.WriteAllBytesAsync(path, result);
        var conflict = await test.Call("terrain_sync", new { token = Token(again) }, allowError: true);
        Require((bool?)conflict["ok"] == false && (int?)conflict["conflicts"]?[0] == sideId, "A concurrent edit to the same face was lost.");
    }
    Console.WriteLine("PASS: stdio file mode, Basic, Unicode paths, XYZ/alpha, native dab copy, direct flag conflict, protected boundary, stale token, preview, validated copy, restart, batch undo, encodings and reconciliation.");

    async Task CheckOriginals()
    {
        Require((await File.ReadAllBytesAsync(original)).AsSpan().SequenceEqual(originalBytes), "The input VMF was overwritten.");
        Require((await File.ReadAllBytesAsync(sample)).AsSpan().SequenceEqual(originalBytes), "The repository sample was changed.");
    }
}
finally
{
    // Delete only this run's unique temporary tree. Reject redirected directories before traversing it.
    var fullRoot = Path.GetFullPath(root);
    var temporaryParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    Require(fullRoot.StartsWith(temporaryParent, PathComparison()) && Path.GetFileName(fullRoot).StartsWith(temporaryPrefix, StringComparison.Ordinal),
        "Refusing cleanup outside this smoke test's temporary directory.");
    var directories = new List<string> { fullRoot };
    for (var index = 0; index < directories.Count; index++)
    {
        var current = directories[index];
        Require((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "Refusing cleanup through a redirected directory.");
        foreach (var child in Directory.EnumerateDirectories(current))
        {
            Require(Path.GetFullPath(child).StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison()) &&
                (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0, "Refusing cleanup of a redirected child directory.");
            directories.Add(child);
        }
    }
    foreach (var directory in directories.AsEnumerable().Reverse())
    {
        foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
        Directory.Delete(directory, recursive: false);
    }
}

static async Task CheckStatus(StdioSession server, string expectedPath)
{
    var status = await server.Call("hammer_status", new { });
    Require((string?)status["mode"] == "File" && (bool?)status["liveEdits"] == false &&
        (bool?)status["shellChannel"] != true && SamePath((string?)status["openMap"], expectedPath) &&
        status["savedMapVersion"] is not null, "Wrong file session status: " + status);
}

static async Task<JsonNode> Inspect(StdioSession server)
{
    // Deliberately omit live: the default in file mode must read the saved VMF.
    var value = await server.Call("terrain_inspect", new { sideIds = new[] { 45 }, vertices = true });
    Require((string?)value["source"] == "saved VMF" && (bool?)value["liveAvailable"] == false,
        "File inspection must report saved VMF and liveAvailable=false: " + value);
    return value;
}

static JsonNode Face(JsonNode inspection) => inspection["faces"]!.AsArray().Single(f => (int?)f?["sideId"] == 45)!;
static JsonNode Vertex(JsonNode face) => face["vertices"]!.AsArray().Single(v => (int?)v?["row"] == 4 && (int?)v["column"] == 4)!;
static string Token(JsonNode value) => (string?)value["token"] ?? throw new InvalidOperationException("Missing terrain revision token.");
static void CheckVertex(JsonNode vertex, float[] expectedPosition, float expectedAlpha)
{
    Require(Math.Abs(vertex["alpha"]!.GetValue<float>() - expectedAlpha) < .001f, "Center alpha was not retained.");
    var position = vertex["position"]!.AsArray();
    Require(position.Count == 3 && Enumerable.Range(0, 3).All(i => Math.Abs(position[i]!.GetValue<float>() - expectedPosition[i]) < .001f),
        "Center world coordinates were not retained.");
}
static bool SamePath(string? a, string b) => a is not null && Path.IsPathFullyQualified(a) &&
    string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison());
static StringComparison PathComparison() => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
static void Require(bool ok, string error) { if (!ok) throw new InvalidOperationException(error); }

sealed class StdioSession : IAsyncDisposable
{
    private readonly Process _server;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private readonly Task _stderr;
    private readonly StringBuilder _errors = new();
    private int _sequence;

    public StdioSession(string executable, string vmf, bool basic = false)
    {
        _server = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--stdio", "--vmf", vmf, "--mode", basic ? "Basic" : "Auto" },
        }) ?? throw new InvalidOperationException("Could not launch the CLI.");
        _stderr = Task.Run(async () =>
        {
            while (await _server.StandardError.ReadLineAsync() is { } line)
                lock (_errors)
                {
                    _errors.AppendLine(line);
                    if (_errors.Length > 16000) _errors.Remove(0, _errors.Length - 16000);
                }
        });
    }

    public async Task Initialize()
    {
        var initialized = await Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "terrain-file-smoke", version = "1" } });
        Check(initialized["protocolVersion"] is not null && initialized["serverInfo"] is not null, "initialize returned no server identity/protocol.");
        await _server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await _server.StandardInput.FlushAsync();
    }

    public async Task<HashSet<string>> ToolNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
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
        var result = await RawCall(name, arguments);
        var text = (string?)result["content"]?.AsArray().FirstOrDefault(c => (string?)c?["type"] == "text")?["text"];
        Check(allowError || (bool?)result["isError"] != true, name + ": " + text);
        var value = result["structuredContent"] ?? (text is null ? null : JsonNode.Parse(text));
        Check(value is not null, name + " returned no JSON result.");
        Check(allowError || (value!["error"] is null && (bool?)value["ok"] != false), name + ": " + value);
        return value!;
    }

    private async Task<JsonNode> Rpc(string method, object parameters)
    {
        var id = ++_sequence;
        try
        {
            await _server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, id, @params = parameters }).AsMemory(), _timeout.Token);
            await _server.StandardInput.FlushAsync(_timeout.Token);
            while (await _server.StandardOutput.ReadLineAsync(_timeout.Token) is { } line)
            {
                var response = JsonNode.Parse(line)!;
                if (response["id"] is not JsonValue key || !key.TryGetValue<int>(out var responseId) || responseId != id) continue;
                return response["result"] ?? throw new InvalidOperationException("JSON-RPC error: " + line);
            }
            await _stderr;
            throw new EndOfStreamException(method + ": CLI exited before replying. " + Errors());
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException(method + " timed out. " + Errors(), ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_server.HasExited)
            {
                _server.StandardInput.Close();
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await _server.WaitForExitAsync(exitTimeout.Token); }
                catch (OperationCanceledException) { _server.Kill(entireProcessTree: true); await _server.WaitForExitAsync(); }
            }
            await _stderr;
        }
        finally { _timeout.Dispose(); _server.Dispose(); }
    }

    private string Errors() { lock (_errors) return _errors.ToString(); }
    private void Check(bool ok, string error) { if (!ok) throw new InvalidOperationException(error + " " + Errors()); }
}
