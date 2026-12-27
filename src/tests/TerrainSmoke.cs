#:property PublishAot=false
// Optional .NET 10 file-based smoke test against an isolated, saved Hammer++ test map.
// Run a fresh stdio server. All changes stay in that server's draft. No editor commands.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 4 || !int.TryParse(args[1], out var pid) || !int.TryParse(args[3], out var sideId))
    throw new ArgumentException("Expected CLI path, Hammer++ PID, absolute test VMF path and displacement side ID.");

using var server = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]))
{
    UseShellExecute = false,
    CreateNoWindow = true,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    ArgumentList = { "--stdio", "--pid", pid.ToString() },
}) ?? throw new InvalidOperationException("Could not launch the CLI.");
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
