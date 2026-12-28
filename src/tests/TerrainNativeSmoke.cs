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
    await RequirePreview7Tools();
    bool initiallyMinimized = (bool?)initialStatus["minimized"] == true;
    var summary = await Call("map_summary", new { });
    Require(SamePath((string?)summary["path"], copy) && (int?)summary["summary"]?["brushes"] == 8 &&
        (int?)summary["summary"]?["entities"] == 3, "The saved document is not the expected two-tile lab.");

    // Explicit opt-in because different branches can use a different shader DLL/driver.
    if (Environment.GetEnvironmentVariable("HAMMER_MCP_TEST_EDITOR_FRAME") == "1")
    {
        var response = await Rpc("tools/call", new { name = "viewport_live", arguments = new { source = "editor", maxSize = 800 } });
        var content = response["content"]!.AsArray();
        var meta = JsonNode.Parse((string)content[0]!["text"]!)!;
        Require((string?)meta["source"] == "editor_d3d9" && (bool?)meta["actualViewport"] == true &&
            content.Any(p => (string?)p!["type"] == "image"), "Expected a real GPU frame. " + meta);
        var frame = JsonNode.Parse((string)content[1]!["text"]!)!;
        string projectionId = (string)frame["projectionId"]!;
        var pick = await Call("hammer_pick", new { projectionId, liveScene = true, screenX = .5, screenY = .5 });
        Require((string?)pick["ray"]?["projectionId"] == projectionId && (int?)pick["hit"]?["sideId"] is 45 or 52,
            "The original lab camera must hit a live displacement. " + pick);
        Console.WriteLine("PASS editor GPU frame and projection-bound live pick");
    }
    var before = await Snapshot();
    Require((int?)before["total"] == 2 && before["faces"]!.AsArray().All(f =>
        (int?)f!["power"] == 3 && (bool?)f["nativeEditable"] == true && f["vertices"]!.AsArray().Count == 81 &&
        f["vertices"]!.AsArray().All(v => JsonNode.DeepEquals(v!["position"], v["basis"]) && (float?)v["alpha"] == 0)),
        "Expected exactly two flat, visible world displacements with power 3 and alpha 0.");
    Require(Grids(before).Select(f => ((int)f!["sideId"]!, (int)f["brushId"]!)).SequenceEqual([(45, 44), (52, 51)]) &&
        XYZ(Vertex(before, 45, 4, 4)["position"]).SequenceEqual([96f, 96f, 0f]) &&
        XYZ(Vertex(before, 52, 4, 4)["position"]).SequenceEqual([544f, 96f, 0f]),
        "The displacement IDs or coordinates do not match samples/terrain-lab.vmf.");

    var rayBatch = new { origins = new[] { new[] { 96, 96, 96 } },
        directions = new[] { new[] { 0, 0, -1 }, new[] { 1, 0, 0 } }, liveScene = true };
    var spatial = await Call("spatial_raycast", rayBatch);
    var repeated = await Call("spatial_raycast", rayBatch);
    string retained = (string)spatial["revision"]!;
    Require((int?)spatial["rays"] == 2 && retained == (string?)repeated["revision"],
        "Unchanged terrain must reuse its spatial index after a fresh editor check.");
    var cached = await Call("spatial_query", new { mode = "radius", center = new[] { 96, 96, 0 },
        radius = 16, liveScene = true, reuseRevision = true, revision = retained });
    Require((bool?)cached["snapshotOnly"] == true && (string?)cached["freshness"] == "not-checked",
        "Snapshot-only access must be explicit.");
    var sceneBefore = await SceneSnapshot();
    string sceneRevision = (string)sceneBefore["revision"]!;
    var idle = await WatchScene(sceneRevision, changed: false);
    sceneRevision = (string)idle["revision"]!;
    var leftBefore = await RenderTile(45);
    var rightBefore = await RenderTile(52);
    Require(Math.Abs(leftBefore.Height) < .02f && Math.Abs(rightBefore.Height) < .02f,
        "The live scene does not show both original flat displacement surfaces.");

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

    // Watch before picking. Picking refreshes the native scene to reject an obsolete frame.
    var watchedEdit = await WatchScene(sceneRevision, changed: true);
    sceneRevision = (string)watchedEdit["revision"]!;
    await StaleScenePick(rightBefore.RenderId);
    var leftAfter = await RenderTile(45);
    var rightAfter = await RenderTile(52);
    Require(leftAfter.Height > 8 && rightAfter.Height < -4,
        "The unsaved XYZ edits on both tiles are missing from the live scene depth buffer.");

    Refused(await Call("terrain_commit_batch", new
    {
        token = originalToken,
        dabs = new[] { new { sideId = 45, row = 4, column = 4, channel = "alpha", amount = 8 } },
    }));
    Require(SameGrids(after, await Snapshot()), "A stale request changed the painted grids.");

    // Each command is posted once. Only read-only snapshots are polled while the UI processes it.
    await HistoryStep("undo", before);
    var watchedUndo = await WatchScene(sceneRevision, changed: true);
    sceneRevision = (string)watchedUndo["revision"]!;
    await StaleScenePick(rightAfter.RenderId);
    var leftUndo = await RenderTile(45);
    var rightUndo = await RenderTile(52);
    Require(Math.Abs(leftUndo.Height - leftBefore.Height) < .02f && Math.Abs(rightUndo.Height - rightBefore.Height) < .02f,
        "One Undo did not restore both live scene surfaces.");
    await HistoryStep("redo", after);
    var watchedRedo = await WatchScene(sceneRevision, changed: true);
    sceneRevision = (string)watchedRedo["revision"]!;
    var leftRedo = await RenderTile(45);
    var rightRedo = await RenderTile(52);
    Require(Math.Abs(leftRedo.Height - leftAfter.Height) < .02f && Math.Abs(rightRedo.Height - rightAfter.Height) < .02f,
        "Redo did not restore both edited live scene surfaces.");
    await HistoryStep("undo", before);
    var watchedFinal = await WatchScene(sceneRevision, changed: true);
    await WatchScene((string)watchedFinal["revision"]!, changed: false);
    var finalLeft = await RenderTile(45);
    var finalRight = await RenderTile(52);
    Require(Math.Abs(finalLeft.Height) < .02f && Math.Abs(finalRight.Height) < .02f,
        "The final live scene does not match the original flat lab.");
    // Mix a non-terrain world brush and a point entity. Verify the whole
    // change, including the output graph, through separate reads and history.
    var oldMesh = await Call("workshop_inspect", new { brushId = 10 });
    string rev = (string)oldMesh["revision"]!;
    var batch = new
    {
        brushIds = new[] { 10 }, translate = new[] { 0, 0, -4 },
        entities = new[] { new { id = 100, set = new { targetname = "lab_test" }, origin = new[] { 92, 96, 288 },
            addOutputs = new[] { new { output = "OnUser1", target = "!self", input = "TurnOff", parameter = "", delay = 1.25, timesToFire = -1 } } } }
    };
    var plan = await Call("workshop_apply", new { revision = rev, edit = batch });
    Require((string?)plan["mode"] == "preview" && (int?)plan["undoSteps"] == 0, "Expected non-mutating workshop preview.");
    var applied = await Call("workshop_apply", new { revision = rev, edit = batch, preview = false });
    Require((string?)applied["mode"] == "native" && (int?)applied["undoSteps"] == 1, applied.ToJsonString());
    var staleWorkshop = await Call("workshop_apply", new { revision = rev, edit = batch, preview = false });
    Require((string?)staleWorkshop["mode"] == "refused", "An obsolete workshop revision was accepted.");
    await CheckWorkshop(true);
    foreach (var command in new[] { "undo", "redo", "undo" })
    {
        Require((bool?)(await Call(command, new { }))["ok"] == true, command + " was refused.");
        await CheckWorkshop(command == "redo");
    }
    Require(SameGrids(before, await Snapshot()), "A brush edit disturbed terrain.");

    async Task CheckWorkshop(bool changed)
    {
        // Menu commands are posted asynchronously. Never repeat an Undo while
        // waiting for its effect or compare fields from different observations.
        var wait = Stopwatch.StartNew();
        string? last = null;
        do
        {
            var mesh = await Call("workshop_inspect", new { brushId = 10 });
            var graph = await Call("entity_io", new { entityId = 100, liveScene = true });
            var scene = await Call("scene_live", new { entityIds = new[] { 100 } });
            var point = scene["entities"]![0]!;
            string? rev = (string?)mesh["revision"];
            if (!string.IsNullOrEmpty(rev) && (string?)graph["revision"] == rev && (string?)scene["revision"] == rev &&
                JsonNode.DeepEquals(mesh["mesh"], oldMesh["mesh"]) != changed &&
                (int?)graph["result"]?["total"] == (changed ? 1 : 0) &&
                (changed ? (string?)point["targetName"] == "lab_test" : string.IsNullOrEmpty((string?)point["targetName"])) &&
                (float?)point["origin"]?[0] == (changed ? 92 : 96)) return;
            last = $"mesh={rev}, graph={graph["revision"]}, scene={scene["revision"]}, entity={point}";
            await Task.Delay(50, timeout.Token);
        } while (wait.Elapsed < TimeSpan.FromSeconds(3));
        throw new InvalidOperationException($"One history step did not restore the expected workshop state (changed={changed}). {last}");
    }

    await CheckPreview7();

    async Task CheckPreview7()
    {
        // All new scenarios start from the restored sample. Local journal history is
        // retained; the one uniquely named workset created by this run is removed.
        var baseline = await LabState();
        var materialBefore = baseline["state"]!["faces"]!.AsArray().Single(f => (int?)f!["sideId"] == 11)!;
        Require((string?)materialBefore["material"] == "dev/dev_measuregeneric01", "Unexpected original lab material.");
        string worksetName = "native-smoke-" + Guid.NewGuid().ToString("N");
        bool worksetCreated = false, committed = false;
        string? worksetEtag = null;
        try
        {
            var actionsBefore = await Call("map_actions", new { sideId = 11, operation = "material_live", status = "verified", limit = 100 });
            Require((bool?)actionsBefore["ok"] == true && (bool?)actionsBefore["enabled"] == true && actionsBefore["lastWriteError"] == null,
                "Preview7 smoke requires an enabled, writable local action journal.");
            long sequenceBefore = LatestSequence(actionsBefore);
            var savedSet = await Call("map_workset", new { action = "set", name = worksetName,
                objectKeys = new[] { "solid:10", "side:11", "entity:100" }, note = "Disposable native smoke baseline",
                liveScene = true, persist = true, expectedRevision = (string)baseline["revision"]! });
            Require((bool?)savedSet["ok"] == true && (bool?)savedSet["metadataOnly"] == true, savedSet.ToJsonString());
            worksetCreated = true;
            worksetEtag = (string)savedSet["saved"]!["etag"]!;
            await CheckWorkset(0);
            var note = await Call("map_workset", new { action = "set", name = worksetName, note = "Disposable updated smoke note",
                persist = true, expectedEtag = worksetEtag });
            Require((bool?)note["ok"] == true && (string?)note["saved"]?["etag"] != worksetEtag, "Workset note did not rotate its Etag.");
            string obsoleteEtag = worksetEtag;
            worksetEtag = (string)note["saved"]!["etag"]!;
            Require((bool?)(await Call("map_workset", new { action = "set", name = worksetName, note = "must not persist",
                persist = true, expectedEtag = obsoleteEtag }))["ok"] == false, "A stale workset Etag was accepted.");
            Require((bool?)(await Call("map_workset", new { action = "set", name = worksetName, note = "must not persist",
                expectedEtag = worksetEtag }))["ok"] == false, "Workset write omitted persist=true.");

            string revision = (string)baseline["revision"]!;
            var preview = await Call("material_live", new { action = "replace", sideIds = new[] { 11 }, revision, materialId = "tools/toolsnodraw" });
            Require((bool?)preview["ok"] == true && (string?)preview["mode"] == "preview" &&
                (int?)preview["native"]?["undoSteps"] == 0, "Material replacement preview was not read-only.");
            Require(SameLab(baseline, await LabState()), "Material preview or workset metadata changed the scene.");
            Require(LatestSequence(await Call("map_actions", new { sideId = 11, operation = "material_live", status = "verified", limit = 100 })) == sequenceBefore,
                "Preview was recorded as a verified material edit.");
            Require((bool?)(await Call("material_live", new { action = "replace", sideIds = new[] { 45 }, revision,
                materialId = "tools/toolsnodraw", preview = false }))["ok"] == false, "A displacement face accepted native material edits.");
            Require(SameLab(baseline, await LabState()), "Rejected displacement material request changed the scene.");
            var appliedMaterial = await Call("material_live", new { action = "replace", sideIds = new[] { 11 }, revision,
                materialId = "tools/toolsnodraw", preview = false });
            committed = IsNative(appliedMaterial, "native");
            Require(committed && (int?)appliedMaterial["changedFaces"] == 1, "Material replacement was not one native Undo group. " + appliedMaterial);
            Require((bool?)(await Call("material_live", new { action = "replace", sideIds = new[] { 11 }, revision,
                materialId = "dev/dev_measuregeneric01", preview = false }))["ok"] == false, "A stale material revision was accepted.");
            var changedMaterial = await Call("material_live", new { sideIds = new[] { 11 } });
            Require((string?)changedMaterial["faces"]?[0]?["material"] == "tools/toolsnodraw", "Live material read did not see the unsaved replacement.");
            await CheckWorkset(2);
            var actionsAfter = await Call("map_actions", new { sideId = 11, operation = "material_live", status = "verified", limit = 100 });
            Require(actionsAfter["lastWriteError"] == null && actionsAfter["entries"]!.AsArray().Any(e =>
                (long?)e!["sequence"] > sequenceBefore && (string?)e["status"] == "verified" &&
                e["objects"]!.AsArray().Any(o => (string?)o!["kind"] == "side" && (int?)o["id"] == 11)),
                "Verified material action did not retain the changed side ID.");
        }
        finally
        {
            try
            {
                if (committed) { await UndoLab(baseline); committed = false; await CheckWorkset(0); }
            }
            finally
            {
                if (worksetCreated)
                {
                    // This is the unique metadata set created above, never another user's saved set.
                    var current = await Call("map_workset", new { action = "get", name = worksetName });
                    Require((bool?)current["ok"] == true, "Could not re-read this smoke run's workset before cleanup.");
                    worksetEtag = (string)current["saved"]!["etag"]!;
                    var removed = await Call("map_workset", new { action = "remove", name = worksetName, persist = true, expectedEtag = worksetEtag });
                    Require((bool?)removed["ok"] == true && (bool?)removed["removed"] == true, "Could not remove this smoke run's workset.");
                }
            }
        }
        Require(SameLab(baseline, await LabState()), "Material/workset scenario did not leave the original live scene.");

        try
        {
            string revision = (string)(await LabState())["revision"]!;
            var preview = await Call("material_live", new { action = "align", sideIds = new[] { 11 }, revision,
                rotateDegrees = 90, scaleU = .5, shiftU = 9, shiftV = -7 });
            Require((bool?)preview["ok"] == true && (string?)preview["mode"] == "preview" && SameLab(baseline, await LabState()),
                "UV alignment preview changed the scene.");
            var alignedMaterial = await Call("material_live", new { action = "align", sideIds = new[] { 11 }, revision,
                rotateDegrees = 90, scaleU = .5, shiftU = 9, shiftV = -7, preview = false });
            committed = IsNative(alignedMaterial, "native");
            Require(committed, "UV alignment was not one native Undo group. " + alignedMaterial);
            var face = (await Call("material_live", new { sideIds = new[] { 11 } }))["faces"]![0]!;
            float[] u = AxisNumbers((string)face["uAxis"]!), v = AxisNumbers((string)face["vAxis"]!);
            Require(Math.Abs(u[3] - 9) < .001f && Math.Abs(u[4] - .5f) < .0001f && Math.Abs(v[3] + 7) < .001f &&
                (string?)face["material"] == (string?)materialBefore["material"] &&
                !string.Equals((string?)face["uAxis"], (string?)materialBefore["uAxis"], StringComparison.Ordinal), "Unsaved UV alignment did not match the requested axes/scale/shifts.");
            Require(JsonNode.DeepEquals((await Call("workshop_inspect", new { brushId = 10 }))["mesh"], oldMesh["mesh"]), "UV alignment changed brush geometry or material.");
        }
        finally { if (committed) { await UndoLab(baseline); committed = false; } }

        try
        {
            string revision = (string)(await LabState())["revision"]!;
            var preview = await Call("prefab_live", new { revision, brushIds = new[] { 10 }, position = new[] { 2048, 0, 0 } });
            Require((bool?)preview["ok"] == true && (string?)preview["mode"] == "preview" &&
                (int?)preview["result"]?["undoSteps"] == 0 && (int?)preview["report"]?["brushes"] == 1 &&
                SameLab(baseline, await LabState()), "Live prefab preview changed the scene.");
            Require((bool?)(await Call("prefab_live", new { revision, brushIds = new[] { 44 }, position = new[] { 2048, 0, 0 }, preview = false }))["ok"] == false,
                "A displacement brush was accepted as a live prefab.");
            Require((bool?)(await Call("prefab_live", new { revision = revision + "-stale", brushIds = new[] { 10 }, preview = false }))["ok"] == false,
                "A stale live prefab revision was accepted.");
            Require(SameLab(baseline, await LabState()), "Rejected prefab request changed the scene.");
            var inserted = await Call("prefab_live", new { revision, brushIds = new[] { 10 }, position = new[] { 2048, 0, 0 }, preview = false });
            committed = IsNative(inserted, "result");
            Require(committed && inserted["copy"] == null && (bool?)inserted["saved"] == false, "Live prefab was not one unsaved native Undo group. " + inserted);
            int[] createdIds = inserted["result"]!["createdBrushIds"]!.AsArray().Select(n => (int)n!).ToArray();
            Require(createdIds.Length == 1 && !baseline["state"]!["brushes"]!.AsArray().Any(b => (int?)b!["id"] == createdIds[0]), "Prefab did not receive a fresh brush ID.");
            var created = await Call("workshop_inspect", new { brushId = createdIds[0] });
            var sourceVertices = oldMesh["mesh"]!["vertices"]!.AsArray();
            var newVertices = created["mesh"]!["vertices"]!.AsArray();
            Require((double?)created["mesh"]?["volume"] == (double?)oldMesh["mesh"]?["volume"] && sourceVertices.Count == newVertices.Count &&
                newVertices.All(n => sourceVertices.Any(s => Math.Abs((double)n!["position"]!["x"]! - (double)s!["position"]!["x"]! - 2048) < .001 &&
                    Math.Abs((double)n["position"]!["y"]! - (double)s["position"]!["y"]!) < .001 &&
                    Math.Abs((double)n["position"]!["z"]! - (double)s["position"]!["z"]!) < .001)), "Live prefab did not retain the translated source shape.");
            Require(JsonNode.DeepEquals((await Call("workshop_inspect", new { brushId = 10 }))["mesh"], oldMesh["mesh"]), "Prefab insertion changed its source brush.");
        }
        finally { if (committed) { await UndoLab(baseline); committed = false; } }
        Require(SameLab(baseline, await LabState()) && SameGrids(before, await Snapshot()), "Preview7 scenarios did not restore the original complete scene and grids.");

        async Task CheckWorkset(int changed)
        {
            var value = await Call("map_workset", new { action = "get", name = worksetName, liveScene = true });
            Require((bool?)value["ok"] == true && (bool?)value["validatedLive"] == true &&
                (int?)value["validation"]?["total"] == 3 && (int?)value["validation"]?["missing"] == 0 &&
                (int?)value["validation"]?["changed"] == changed && (int?)value["validation"]?["unchanged"] == 3 - changed,
                "Workset did not detect material change/Undo relative to its retained fingerprint baseline. " + value);
        }
        Console.WriteLine("PASS Preview7 material replacement/UV, stale and displacement refusal, verified action history, workset Etag/fingerprints/cleanup, translated live prefab, and one Undo after each edit.");
    }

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
    Console.WriteLine("PASS native terrain, invalid batch rollback, stale rejection, mixed XYZ/alpha on two faces, stable IDs, live scene/depth/picking/watch, obsolete pixel rejection, spatial cache, mixed workshop batch, material_live, map_actions, map_workset, prefab_live, Undo restoration and zero VMF exports. No map saved.");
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
static bool IsNative(JsonNode result, string nested) => (bool?)result["ok"] == true && (string?)result["mode"] == "native" &&
    (int?)result[nested]?["undoSteps"] == 1;
static long LatestSequence(JsonNode result) => result["entries"]!.AsArray().Select(e => (long?)e!["sequence"] ?? 0).DefaultIfEmpty().Max();
static float[] AxisNumbers(string value) => value.Replace('[', ' ').Replace(']', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
    .Select(n => float.Parse(n, CultureInfo.InvariantCulture)).ToArray();
static bool SameLab(JsonNode expected, JsonNode actual) => JsonNode.DeepEquals(expected["state"], actual["state"]);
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
        (bool?)status["adapter"]?["liveScene"] == true && (bool?)status["adapter"]?["nativeWorkshop"] == true &&
        (bool?)status["adapter"]?["nativeMaterials"] == true &&
        (bool?)status["agentPaused"] != true, "Wrong editor, document, adapter or mode. No test edit is permitted.");
    return status;
}
async Task RequirePreview7Tools()
{
    var names = new HashSet<string>(StringComparer.Ordinal);
    string? cursor = null;
    do
    {
        var page = await Rpc("tools/list", cursor == null ? new { } : (object)new { cursor });
        foreach (var tool in page["tools"]!.AsArray()) names.Add((string)tool!["name"]!);
        cursor = (string?)page["nextCursor"];
    } while (cursor != null);
    Require(new[] { "material_live", "map_actions", "map_workset", "prefab_live" }.All(names.Contains),
        "The connected CLI lacks Preview7 tools; no lab edit is permitted.");
}
async Task<JsonNode> LabState()
{
    // Read one stable observation and compare only scene contents, never revision counters or timing.
    for (int attempt = 0; attempt < 4; attempt++)
    {
        var scene = await Call("scene_live", new { includeHidden = true, limit = 250, keys = new[] { "targetname", "model", "angles", "body", "skin" } });
        var materials = await Call("material_live", new { limit = 256 });
        Require((bool?)scene["ok"] == true && (bool?)materials["ok"] == true, "Could not read the lab scene/materials.");
        if ((string?)scene["revision"] != (string?)materials["revision"]) continue;
        return new JsonObject
        {
            ["revision"] = scene["revision"]!.DeepClone(),
            ["state"] = new JsonObject { ["brushes"] = scene["brushes"]!.DeepClone(), ["entities"] = scene["entities"]!.DeepClone(),
                ["counts"] = scene["counts"]!.DeepClone(), ["faces"] = materials["faces"]!.DeepClone() },
        };
    }
    throw new InvalidOperationException("The lab scene changed while capturing its restoration baseline.");
}
async Task UndoLab(JsonNode expected)
{
    // Exactly one posted Undo for exactly one acknowledged native Undo group.
    Require((bool?)(await Call("undo", new { }))["ok"] == true, "Undo was refused. Inspect the lab before continuing.");
    var waited = Stopwatch.StartNew();
    do
    {
        if (SameLab(expected, await LabState())) return;
        await Task.Delay(50, timeout.Token);
    } while (waited.Elapsed < TimeSpan.FromSeconds(3));
    throw new InvalidOperationException("One Undo did not restore all lab brush/entity/material/UV contents. Stop; do not post another Undo.");
}
async Task<JsonNode> Snapshot()
{
    var snapshot = await Call("terrain_live", new { vertices = true });
    Require((bool?)snapshot["ok"] == true && (string?)snapshot["source"] == "native grids" &&
        SamePath((string?)snapshot["path"], copy), "Native snapshot unavailable. " + snapshot.ToJsonString());
    return snapshot;
}
async Task<JsonNode> SceneSnapshot()
{
    var scene = await Call("scene_live", new { });
    Require((bool?)scene["ok"] == true && (string?)scene["source"] == "native scene" &&
        SamePath((string?)scene["path"], copy) && !string.IsNullOrEmpty((string?)scene["revision"]) &&
        (int?)scene["counts"]?["brushes"] == 8 && (int?)scene["counts"]?["entities"] == 3 &&
        (int?)scene["counts"]?["displacements"] == 2,
        "The live scene is not the expected two-tile lab. " + scene.ToJsonString());
    var nearby = await Call("scene_live", new { center = new[] { 96, 96, 0 }, radius = 16 });
    Require((bool?)nearby["ok"] == true && (string?)nearby["revision"] == (string?)scene["revision"] &&
        (int?)nearby["matchedBrushes"] == 1 && (int?)nearby["brushes"]?[0]?["id"] == 44 &&
        (int?)nearby["matchedEntities"] == 0, "Neighborhood query returned the wrong geometry.");
    return scene;
}
async Task<JsonNode> WatchScene(string revision, bool changed)
{
    var watch = await Call("scene_watch", new { revision, timeoutMs = 0 });
    Require((bool?)watch["ok"] == true && (bool?)watch["changed"] == changed && (int?)watch["reads"] == 1 &&
        !string.IsNullOrEmpty((string?)watch["revision"]) &&
        ((string?)watch["revision"] != revision) == changed &&
        (int?)watch["entities"]?["count"] == 0 && (bool?)watch["sides"]?["truncated"] == false &&
        watch["sides"]!["ids"]!.AsArray().Select(v => (int)v!).SequenceEqual(changed ? [45, 52] : Array.Empty<int>()) &&
        (changed || (int?)watch["brushes"]?["count"] == 0),
        "Scene monitoring reported unexpected changes. " + watch.ToJsonString());
    return watch;
}
async Task<(string RenderId, float Height)> RenderTile(int side)
{
    int x = side == 45 ? 96 : 544;
    var frame = await Call("scene_render", new
    {
        eye = new[] { x, 96, 256 }, target = new[] { x, 96, 0 }, up = new[] { 0, 1, 0 },
        width = 256, height = 256, liveScene = true, models = false, textures = false,
    });
    Require((bool?)frame["ok"] == true && (string?)frame["source"] == "native scene" &&
        SamePath((string?)frame["path"], copy) && !string.IsNullOrEmpty((string?)frame["sceneRevision"]),
        "Rendering did not use the active native scene. " + frame.ToJsonString());
    string renderId = (string)frame["renderId"]!;
    var pick = await Call("scene_pick", new { renderId, x = 128, y = 128 });
    Require((bool?)pick["ok"] == true && (bool?)pick["hit"]?["displacement"] == true &&
        (int?)pick["hit"]?["sideId"] == side && (int?)pick["hit"]?["solidId"] == (side == 45 ? 44 : 51) &&
        pick["hit"]?["position"] is JsonArray { Count: 3 } &&
        pick["hit"]?["vertexCandidates"] is JsonArray { Count: > 0 },
        "The live pixel did not resolve to the expected displacement and current grid. " + pick.ToJsonString());
    var batch = await Call("scene_pick", new { renderId, pixels = new[] { new[] { 128, 128 }, new[] { 130, 128 } } });
    Require((bool?)batch["ok"] == true && batch["samples"] is JsonArray { Count: 2 } &&
        JsonNode.DeepEquals(pick["hit"], batch["samples"]?[0]?["hit"]) &&
        (int?)batch["samples"]?[1]?["hit"]?["sideId"] == side, "Bulk pixel query diverged from the depth buffer.");
    var invalid = await Call("scene_pick", new { renderId, pixels = new[] { new[] { 128, 128 }, new[] { 256, 128 } } });
    Require((bool?)invalid["ok"] == false, "A partial out-of-bounds query succeeded.");
    float z = (float)pick["hit"]!["position"]![2]!;
    Require(float.IsFinite(z), "The live scene returned a non-finite depth position.");
    return (renderId, z);
}
async Task StaleScenePick(string renderId)
{
    var stale = await Call("scene_pick", new { renderId, x = 128, y = 128 });
    Require((bool?)stale["ok"] == false &&
        ((string?)stale["error"])?.Contains("live scene changed", StringComparison.OrdinalIgnoreCase) == true,
        "An obsolete live frame remained pickable after the grid revision changed. " + stale.ToJsonString());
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
