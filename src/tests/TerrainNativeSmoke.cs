#:property PublishAot=false
// .NET 10 file-based smoke test. Run only on a fresh disposable terrain-lab copy.
// Usage from src: dotnet run --file tests/TerrainNativeSmoke.cs -- <CLI> <PID> <absolute-copy.vmf> <sample.vmf> --edit-lab
// Start the editor on a separate non-input desktop before this test. Never opens, saves or restores an editor window.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 5 || args[4] != "--edit-lab" || !int.TryParse(args[1], out int pid) || pid <= 0)
{
    Console.Error.WriteLine("Expected CLI executable, Hammer++ PID, absolute disposable VMF copy, samples/terrain-lab.vmf and --edit-lab.");
    return 2;
}

string cli = Path.GetFullPath(args[0]), copy = args[2], sample = Path.GetFullPath(args[3]);
Require(Path.IsPathFullyQualified(copy) && copy.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase),
    "The disposable map path must be absolute and end in .vmf.");
copy = Path.GetFullPath(copy);
Require(!SamePath(copy, sample) && File.Exists(cli) && File.Exists(copy) && File.Exists(sample),
    "Provide an existing CLI, lab source and a separate disposable copy.");
byte[] sourceBytes = await File.ReadAllBytesAsync(sample);
byte[] fixtureBytes = await File.ReadAllBytesAsync(copy);
Require((await File.ReadAllTextAsync(sample)).StartsWith("// Synthetic Source 1 terrain lab.", StringComparison.Ordinal) &&
    sourceBytes.AsSpan().SequenceEqual(fixtureBytes),
    "The disposable VMF must be an unmodified byte-for-byte copy of samples/terrain-lab.vmf.");

var start = new ProcessStartInfo(cli)
{
    UseShellExecute = false,
    CreateNoWindow = true,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    ArgumentList = { "--stdio", "--pid", pid.ToString(CultureInfo.InvariantCulture), "--adapter" },
};
using var server = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the CLI.");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
Task<string> errors = server.StandardError.ReadToEndAsync();
int sequence = 0;
try
{
    await Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "native-terrain-smoke", version = "1" } });
    await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    JsonNode initialStatus = await CheckedStatus();
    bool initiallyMinimized = (bool?)initialStatus["minimized"] == true;
    var summary = await Call("map_summary", new { });
    Require(SamePath((string?)summary["path"], copy) && (int?)summary["summary"]?["brushes"] == 8 &&
        (int?)summary["summary"]?["entities"] == 3, "The saved document is not the expected two-tile lab.");

    var before = await Snapshot();
    Require((int?)before["total"] == 2 && before["faces"]!.AsArray().All(f =>
        (int?)f!["power"] == 3 && (bool?)f["nativeEditable"] == true && f["vertices"]!.AsArray().Count == 81 &&
        f["vertices"]!.AsArray().All(v => JsonNode.DeepEquals(v!["position"], v["basis"]) && (float?)v["alpha"] == 0)),
        "Expected exactly two flat, visible world displacements with power 3 and alpha 0.");
    Require(Grids(before).Select(f => ((int)f!["sideId"]!, (int)f["brushId"]!)).SequenceEqual([(45, 44), (52, 51)]) &&
        XYZ(Vertex(before, 45, 4, 4)["position"]).SequenceEqual([96f, 96f, 0f]) &&
        XYZ(Vertex(before, 52, 4, 4)["position"]).SequenceEqual([544f, 96f, 0f]),
        "The displacement IDs or coordinates do not match samples/terrain-lab.vmf.");

    string originalToken = (string)before["token"]!;
    var invalid = await Call("terrain_commit_batch", new
    {
        token = originalToken,
        vertices = new[]
        {
            new { sideId = 45, row = 4, column = 4, alpha = 32 },
            new { sideId = 52, row = -1, column = 4, alpha = 64 },
        },
    });
    Refused(invalid);
    var unchanged = await Snapshot();
    Require(SameGrids(before, unchanged) && (string?)unchanged["token"] == originalToken,
        "An invalid batch changed the grids or left a staged edit.");

    JsonNode expected = before.DeepClone();
    SetExpected(expected, 45, [98, 93, 12], 143);
    SetExpected(expected, 52, [541, 98, -8], 80);
    var edit = await Call("terrain_commit_batch", new
    {
        token = originalToken,
        vertices = new[]
        {
            new { sideId = 45, row = 4, column = 4, position = new[] { 98, 93, 12 }, alpha = 143 },
            new { sideId = 52, row = 4, column = 4, position = new[] { 541, 98, -8 }, alpha = 80 },
        },
    });
    Require((bool?)edit["ok"] == true && (string?)edit["mode"] == "direct" && (string?)edit["transport"] == "native" &&
        (int?)edit["undoSteps"] == 1 && (int?)edit["changedVertices"] == 2 && edit["copy"] == null,
        "The edit was not one native two-face transaction. Stop and inspect the editor. " + edit.ToJsonString());
    Require((int?)edit["brushIds"]?["44"] == 44 && (int?)edit["brushIds"]?["51"] == 51 &&
        (int?)edit["sideIds"]?["45"] == 45 && (int?)edit["sideIds"]?["52"] == 52,
        "The transaction did not retain the expected brush and side IDs.");
    var after = await Snapshot();
    Require(SameGrids(expected, after) && (string?)after["token"] == (string?)edit["token"] &&
        (string?)after["token"] != originalToken, "The native result differs from the planned XYZ and alpha grids.");

    Refused(await Call("terrain_commit_batch", new
    {
        token = originalToken,
        dabs = new[] { new { sideId = 45, row = 4, column = 4, channel = "alpha", amount = 8 } },
    }));
    Require(SameGrids(after, await Snapshot()), "A stale request changed the painted grids.");

    // Each command is posted once. Only read-only snapshots are polled while the UI processes it.
    await HistoryStep("undo", before);
    await HistoryStep("redo", after);
    await HistoryStep("undo", before);
    var profile = await Call("terrain_profile", new { });
    Require(profile["operations"]?["VMF export"] == null &&
        (int?)profile["operations"]?["Native transaction"]?["calls"] == 1,
        "The test unexpectedly exported VMF or dispatched more than one native transaction.");

    var finalStatus = await CheckedStatus();
    Require((int?)finalStatus["savedMapVersion"] == (int?)initialStatus["savedMapVersion"] &&
        (bool?)finalStatus["minimized"] == initiallyMinimized, "Saved map revision or minimized state changed.");
    byte[] finalCopy = await File.ReadAllBytesAsync(copy);
    byte[] finalSample = await File.ReadAllBytesAsync(sample);
    Require(sourceBytes.AsSpan().SequenceEqual(finalCopy) && sourceBytes.AsSpan().SequenceEqual(finalSample),
        "A source or fixture file changed on disk.");
    Console.WriteLine("PASS native terrain, invalid batch rollback, stale rejection, mixed XYZ/alpha on two faces, stable IDs, one Undo, Redo, Undo and zero VMF exports. No map saved.");
}
finally
{
    server.StandardInput.Close();
    if (!server.WaitForExit(5000)) { server.Kill(); server.WaitForExit(); }
    string diagnostic = await errors;
    if (server.ExitCode != 0) Console.Error.WriteLine(diagnostic.Length > 4000 ? diagnostic[^4000..] : diagnostic);
}
return 0;

static bool SamePath(string? a, string b) => a != null && string.Equals(Path.GetFullPath(a), b, StringComparison.OrdinalIgnoreCase);
static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}
static void Refused(JsonNode result) => Require((bool?)result["ok"] == false && (string?)result["mode"] == "refused" &&
    (int?)result["undoSteps"] == 0, "Expected a pre-mutation refusal. Stop and inspect the editor. " + result.ToJsonString());
static float[] XYZ(JsonNode? n) => n!.AsArray().Select(v => (float)v!).ToArray();
static IEnumerable<JsonNode?> Grids(JsonNode snapshot) => snapshot["faces"]!.AsArray().OrderBy(f => (int)f!["sideId"]!);
static JsonNode Vertex(JsonNode snapshot, int side, int row, int column) => Grids(snapshot).Single(f => (int?)f!["sideId"] == side)!["vertices"]!
    .AsArray().Single(v => (int?)v!["row"] == row && (int?)v["column"] == column)!;
static void SetExpected(JsonNode snapshot, int side, int[] position, float alpha)
{
    var v = Vertex(snapshot, side, 4, 4);
    v["position"] = JsonSerializer.SerializeToNode(position);
    v["alpha"] = alpha;
}
static bool SameGrids(JsonNode expected, JsonNode actual)
{
    var a = Grids(expected).ToArray();
    var b = Grids(actual).ToArray();
    if (a.Length != b.Length) return false;
    for (int i = 0; i < a.Length; ++i)
    {
        var x = a[i]!;
        var y = b[i]!;
        if ((int?)x["brushId"] != (int?)y["brushId"] || (int?)x["sideId"] != (int?)y["sideId"] ||
            (int?)x["power"] != (int?)y["power"] || !string.Equals((string?)x["material"], (string?)y["material"], StringComparison.OrdinalIgnoreCase)) return false;
        var vx = x["vertices"]!.AsArray();
        var vy = y["vertices"]!.AsArray();
        if (vx.Count != vy.Count) return false;
        for (int j = 0; j < vx.Count; ++j)
        {
            var p = vx[j]!;
            var q = vy[j]!;
            if ((int?)p["row"] != (int?)q["row"] || (int?)p["column"] != (int?)q["column"] ||
                !JsonNode.DeepEquals(p["basis"], q["basis"]) || Math.Abs((float)p["alpha"]! - (float)q["alpha"]!) > .001f ||
                XYZ(p["position"]).Zip(XYZ(q["position"])).Any(v => !float.IsFinite(v.Second) || Math.Abs(v.First - v.Second) > .02f)) return false;
        }
    }
    return true;
}

async Task<JsonNode> CheckedStatus()
{
    var status = await Call("hammer_status", new { });
    Require((bool?)status["running"] == true && (int?)status["processId"] == pid && (string?)status["family"] == "hammerplusplus" &&
        (bool?)status["shellChannel"] == true && (bool?)status["liveEdits"] == true && status["savedMapVersion"] != null &&
        SamePath((string?)status["openMap"], copy) && (bool?)status["adapter"]?["nativeTerrain"] == true &&
        (bool?)status["agentPaused"] != true, "Wrong editor, document, adapter or mode. No test edit is permitted.");
    return status;
}
async Task<JsonNode> Snapshot()
{
    var snapshot = await Call("terrain_live", new { vertices = true });
    Require((bool?)snapshot["ok"] == true && (string?)snapshot["source"] == "native grids" &&
        SamePath((string?)snapshot["path"], copy), "Native snapshot unavailable. " + snapshot.ToJsonString());
    return snapshot;
}
async Task HistoryStep(string action, JsonNode expected)
{
    Require((bool?)(await Call(action, new { }))["ok"] == true, action + " was refused.");
    var started = Stopwatch.StartNew();
    do
    {
        if (SameGrids(expected, await Snapshot())) return;
        await Task.Delay(50, timeout.Token);
    } while (started.Elapsed < TimeSpan.FromSeconds(3));
    throw new InvalidOperationException("One " + action + " did not restore both expected grids. Stop and inspect the editor.");
}
async Task<JsonNode> Call(string name, object arguments)
{
    var result = await Rpc("tools/call", new { name, arguments });
    string body = (string)result["content"]![0]!["text"]!;
    Require((bool?)result["isError"] != true, body);
    return JsonNode.Parse(body) ?? throw new InvalidDataException(body);
}
async Task<JsonNode> Rpc(string method, object parameters)
{
    int id = ++sequence;
    await server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, id, @params = parameters }));
    await server.StandardInput.FlushAsync();
    while (await server.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
    {
        var response = JsonNode.Parse(line)!;
        if ((int?)response["id"] != id) continue;
        return response["result"] ?? throw new InvalidOperationException(line);
    }
    throw new EndOfStreamException(method);
}
