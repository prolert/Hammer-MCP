#:property PublishAot=false
// Optional .NET 10 file-based smoke test against an isolated, saved Hammer++ test map.
// Default mode uses draft edits only. --paint-lab opts into real paint and Undo on a disposable two-tile lab.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

bool paintLab = args.Length == 5 && args[4] == "--paint-lab";
if ((!paintLab && args.Length != 4) || !int.TryParse(args[1], out var pid) || !int.TryParse(args[3], out var sideId))
    throw new ArgumentException("Expected CLI path, Hammer++ PID, absolute test VMF path and displacement side ID.");

var start = new ProcessStartInfo(Path.GetFullPath(args[0]))
{
    UseShellExecute = false,
    CreateNoWindow = true,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    ArgumentList = { "--stdio", "--pid", pid.ToString() },
};
if (paintLab) start.ArgumentList.Add("--adapter");
using var server = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the CLI.");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
int sequence = 0;
try
{
    await Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "terrain-smoke", version = "1" } });
    await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    var status = await Call("hammer_status", new { });
    Require(status["processId"]?.GetValue<int>() == pid && (string?)status["family"] == "hammerplusplus" &&
        (bool?)status["shellChannel"] == true && (bool?)status["liveEdits"] == true && status["savedMapVersion"] != null &&
        Path.IsPathFullyQualified(args[2]) && string.Equals((string?)status["openMap"], args[2], StringComparison.OrdinalIgnoreCase),
        "Wrong editor, document or mode.");

    var inspection = await Call("terrain_inspect", new { live = false, sideIds = new[] { sideId }, vertices = true });
    var token = (string)inspection["token"]!;
    var vertices = inspection["faces"]![0]!["vertices"]!.AsArray();
    var center = vertices[vertices.Count / 2]!;
    var alpha = center["alpha"]!.GetValue<float>();
    var edit = new { token, vertices = new[] { new { sideId, row = center["row"], column = center["column"], alpha = alpha < 128 ? 255 : 0 } } };
    var staged = await Call("terrain_set_vertices", edit);
    Require((int?)staged["changedFaces"] == 1 && (string?)staged["token"] != token, "Draft was lost between tools.");
    var stale = await Call("terrain_set_vertices", edit, allowError: true);
    Require((bool?)stale["ok"] == false && ((string?)stale["error"])?.Contains("Stale") == true, "Stale edit was accepted.");
    var restored = await Call("terrain_history", new { token = staged["token"], action = "undo" });
    Require((int?)restored["stagedFaces"] == 0, "Undo did not restore the original surface.");
    var discarded = await Call("terrain_history", new { token = restored["token"], action = "discard" });
    Require((bool?)discarded["discarded"] == true, "Discard failed.");
    Console.WriteLine("PASS: stdio terrain session, token rotation, stale rejection, undo and discard.");
    if (paintLab)
    {
        async Task<JsonNode> Snapshot() => await Call("terrain_inspect", new { live = true, native = false, refresh = true, vertices = true });
        var before = await Snapshot();
        Require(sideId == 45 && (bool?)before["directCandidate"] == true && (int?)before["total"] == 2 &&
            (int?)before["faces"]![0]!["brushId"] == 44 && (int?)before["faces"]![0]!["sideId"] == 45 &&
            (int?)before["faces"]![1]!["brushId"] == 51 && (int?)before["faces"]![1]!["sideId"] == 52 &&
            before["faces"]!.AsArray().All(f => (int?)f!["power"] == 3 && f["vertices"]!.AsArray().All(v =>
                JsonNode.DeepEquals(v!["position"], v["basis"]) && (float?)v["alpha"] == 0)),
            "Use a fresh disposable terrain-lab copy in supported Hammer++.");

        async Task<JsonNode> Paint(JsonNode snapshot, int side, int row, string channel, int amount, int size)
        {
            var dab = await Call("terrain_dab", new { token = snapshot["token"], sideId = side, row, column = row, channel, amount, size });
            var wanted = await Call("terrain_inspect", new { vertices = true });
            var result = await Call("terrain_apply", new { token = dab["token"], direct = true });
            Require((string?)result["mode"] == "direct" && (int?)result["undoSteps"] == 1, result.ToJsonString());
            var actual = await Snapshot();
            Require(JsonNode.DeepEquals(wanted["faces"], actual["faces"]), "Unexpected painted surface. Inspect Hammer.");
            return actual;
        }

        var first = await Paint(before, 45, 4, "alpha", 160, 7);
        var second = await Paint(first, 52, 3, "z", 24, 5);
        foreach (var prior in new[] { first, before })
        {
            Require(JsonNode.DeepEquals((await Snapshot())["faces"], second["faces"]), "Surface changed before Undo.");
            Require((bool?)(await Call("undo", new { }))["ok"] == true, "Undo failed.");
            await Task.Delay(300);
            second = await Snapshot();
            Require(JsonNode.DeepEquals(prior["faces"], second["faces"]), "One Undo did not restore the expected grids.");
        }
        Console.WriteLine("PASS: two native dabs, stable brush and side IDs, one Hammer Undo per dab.");
    }
}
finally
{
    server.StandardInput.Close();
    if (!server.WaitForExit(5000)) server.Kill();
}

static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}

async Task<JsonNode> Call(string name, object arguments, bool allowError = false)
{
    var result = await Rpc("tools/call", new { name, arguments });
    string body = (string)result["content"]![0]!["text"]!;
    Require((bool?)result["isError"] != true, body);
    var value = JsonNode.Parse(body)!;
    Require(allowError || value["error"] is null, body);
    return value;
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
