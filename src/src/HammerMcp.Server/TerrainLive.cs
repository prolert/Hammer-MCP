using HammerMcp.Core.Maps;
using HammerMcp.Shell;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;

namespace HammerMcp.Server;

public sealed record TerrainApplied(bool Ok, string Mode, string Message, string? Copy = null,
    Dictionary<int, int>? BrushIds = null, Dictionary<int, int>? SideIds = null, int UndoSteps = 0,
    string? Token = null, int? ChangedVertices = null, string? Transport = null, double? ElapsedMs = null);

/// <summary>Paste and verify before removing originals. All calls run under BrushTools.DocumentGate.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class TerrainLive(HammerTarget target, HammerProcess process, HammerBrushWindow window, string path,
    Action<long> noteExport)
{
    internal void Check()
    {
        if (target.Control.Paused || target.Current() is not { } current || current.ProcessId != process.ProcessId ||
            !current.HasShellChannel || current.IsSource2 ||
            !string.Equals(current.OpenMapPath, path, StringComparison.OrdinalIgnoreCase) ||
            HammerBrushWindow.ActiveDocument(window.Frame) != window.Document)
            throw new InvalidOperationException("Hammer paused, changed PID or switched document. Inspect the active tab.");
    }

    internal string Capture()
    {
        Check();
        if (HammerViewportCapture.IsMinimized(process))
            throw new InvalidOperationException("Hammer is minimized. Use native terrain or the saved VMF instead of a dialog export.");
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        string text;
        try { text = window.SnapshotText(); }
        finally { noteExport(start); }
        Check();
        target.NoteBrushSnapshotVersion(window, path, VmfVersionInfo.Parse(text).MapVersion);
        return text;
    }

    internal static string WriteNew(string path, string text, string label, Encoding? encoding = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "generated"));
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The generated directory must not redirect elsewhere.");
        var file = Path.Combine(dir.FullName, $"terrain_{label}_{Guid.NewGuid():N}.vmf");
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(false, true));
        writer.Write(text);
        return file;
    }

    internal static VmfBrushSnapshot Brushes(string text) => VmfBrushSnapshot.Parse(new StringReader(text));

    public TerrainApplied Apply(string text, string edited, IReadOnlyDictionary<int, TerrainFace> expected, int[] brushIds,
        string copy, bool live, bool openCopy)
    {
        // Go to Brush ID centers the camera inside the brush. Return to the viewpoint the
        // user picked, unless a document switch, an interrupted paste or Pause intervened.
        var adapter = target.Adapter;
        CameraTourPlan.View? view = null;
        if (live && adapter is { Connected: true, CanMoveCamera: true })
        {
            try { view = ReadView(); }
            catch (Exception e) when (CameraError(e)) { /* The shell also works without the adapter. */ }
        }
        var result = ApplyCore(text, edited, expected, brushIds, copy, live, openCopy);
        if (view is null || result.Mode != "live") return result;
        try
        {
            Check();
            using var drawing = HammerViewportCapture.KeepDrawing(process);
            adapter!.MoveCameraAsync(view.Position, view.Target).GetAwaiter().GetResult();
            Thread.Sleep(400);
            Check();
            var restored = ReadView();
            if (view.Matches(restored.Position, restored.Forward)) return result;
        }
        catch (Exception e) when (CameraError(e)) { /* Never turn a committed edit into a retryable failure. */ }
        return result with { Message = result.Message + " Camera restoration could not be verified." };
    }

    private CameraTourPlan.View ReadView()
    {
        var frame = target.Adapter!.ReadLiveAsync("get_camera").GetAwaiter().GetResult();
        Vector3 Read(string key)
        {
            if (frame[key] is not System.Text.Json.Nodes.JsonArray { Count: 3 } xyz)
                throw new InvalidOperationException("No camera coordinates.");
            var coordinates = xyz.Select(x => x?.GetValue<float>() ?? float.NaN).ToArray();
            return coordinates.All(float.IsFinite) ? new Vector3(coordinates) :
                throw new InvalidOperationException("Invalid camera coordinates.");
        }
        var eye = Read("position");
        var forward = MapPicking.ScreenDirection(Read("forward"), .5f, .5f, 90, 1);
        return new("before", eye, eye + forward * 256);
    }

    private static bool CameraError(Exception e) => e is InvalidOperationException or IOException or TimeoutException
        or OperationCanceledException or System.Text.Json.JsonException or FormatException or ArgumentException;

    private TerrainApplied ApplyCore(string text, string edited, IReadOnlyDictionary<int, TerrainFace> expected, int[] brushIds,
        string copy, bool live, bool openCopy)
    {
        var pasted = false;
        int removed = 0;
        var ids = new Dictionary<int, int>();
        var sides = new Dictionary<int, int>();
        try
        {
            Check();
            if (!live) return Fallback("Full VMF copy requested.");
            using var drawing = HammerViewportCapture.KeepDrawing(process);
            var before = Brushes(text);
            var originals = brushIds.Select(id => before.FindUnique(id) is { Hidden: false, EntityId: null } b ? b :
                throw new InvalidOperationException($"Brush {id} is not a unique visible world solid.")).ToArray();
            var group = TerrainPatch.SharedVisgroup(text, brushIds);
            var section = TerrainPatch.Section(edited, brushIds, originals.SelectMany(b => b.Faces).Select(f => f.Id).ToArray(), group?.Id);
            // Test every selection before adding anything (groups and hidden objects cannot be treated as a single solid).
            foreach (var b in originals)
                _ = Select(b);
            string temp = WriteNew(path, group is null ? section : TerrainPatch.UngroupedSection(section), "section");
            Check();
            window.PasteTerrainFile(process, temp, () =>
            {
                Check();
                pasted = true;
            });
            File.Delete(temp);
            Check();
            var now = Capture();
            var snapshot = Brushes(now);
            var originalIds = before.Brushes.Select(b => b.Id).ToHashSet();
            var added = snapshot.Brushes.Where(b => !originalIds.Contains(b.Id)).ToList();
            if (added.Count != originals.Length || !Intact(before, snapshot, []))
                throw new InvalidOperationException("Paste changed other brushes or produced an unexpected brush count.");
            TerrainPatch.VerifyNewSideIds(before.Brushes.SelectMany(b => b.Faces).Select(f => f.Id),
                added.SelectMany(b => b.Faces).Select(f => f.Id));
            var actual = TerrainDocument.Parse(now);
            foreach (var src in originals)
            {
                var wanted = expected.Values.Where(f => f.BrushId == src.Id).ToArray();
                var candidates = added.Where(b => b.EntityId is null && !b.Hidden && b.Faces.Length == src.Faces.Length &&
                    b.Faces.Count(f => f.HasDisplacement) == wanted.Length && wanted.Length > 0 &&
                    wanted.All(f => actual.Faces.Values.Count(p => p.BrushId == b.Id && TerrainPatch.Equivalent(f, p)) == 1)).ToList();
                if (candidates.Count != 1)
                    throw new InvalidOperationException($"Could not uniquely verify the pasted grid for brush {src.Id}.");
                var match = candidates[0];
                VerifyBounds(src, match);
                ids.Add(src.Id, match.Id);
                foreach (var face in wanted)
                {
                    var dest = actual.Faces.Values.Single(p => p.BrushId == match.Id && TerrainPatch.Equivalent(face, p));
                    var a = src.Faces.Single(f => f.Id == face.SideId);
                    var b = match.Faces.Single(f => f.Id == dest.SideId);
                    if (a.UAxis != b.UAxis || a.VAxis != b.VAxis)
                        throw new InvalidOperationException("Paste changed the displacement UV axes.");
                    sides.Add(face.SideId, dest.SideId);
                }
                added.Remove(match);
            }

            // Compare complete source solid blocks, including fields omitted by VmfBrush.
            // Recheck remaining originals, pasted solids and references before each deletion.
            var replacementIds = ids.Values.ToArray();
            var pastedSides = snapshot.Brushes.Where(b => replacementIds.Contains(b.Id))
                .SelectMany(b => b.Faces).Select(f => f.Id).ToArray();
            var pastedSection = TerrainPatch.Section(now, replacementIds, pastedSides);
            if (group is { } visgroup)
            {
                TerrainPatch.VerifyMetadata(TerrainPatch.UngroupedSection(section), pastedSection, ids);
                foreach (int replacementId in replacementIds)
                {
                    var brush = snapshot.FindUnique(replacementId) ??
                        throw new InvalidOperationException("The selected replacement is ambiguous.");
                    var selection = Select(brush);
                    Check();
                    if (window.ReadSelection() != selection)
                        throw new InvalidOperationException("Selection changed before VisGroup assignment.");
                    window.RestoreTerrainVisgroup(visgroup.Name);
                }
                var assigned = Capture();
                if (TerrainPatch.SharedVisgroup(assigned, replacementIds) != group)
                    throw new InvalidOperationException("The replacement VisGroup could not be verified.");
                pastedSection = TerrainPatch.Section(assigned, replacementIds, pastedSides, group?.Id);
            }
            TerrainPatch.VerifyMetadata(section, pastedSection, ids);
            foreach (var b in originals)
            {
                string latest = Capture();
                var remaining = originals.Skip(removed).ToArray();
                var remainingIds = remaining.Select(o => o.Id).ToArray();
                var remainingSides = remaining.SelectMany(o => o.Faces).Select(f => f.Id).ToArray();
                if (TerrainPatch.Section(text, remainingIds, remainingSides, group?.Id) != TerrainPatch.Section(latest, remainingIds, remainingSides, group?.Id)
                    || pastedSection != TerrainPatch.Section(latest, replacementIds, pastedSides, group?.Id))
                    throw new InvalidOperationException("A terrain solid changed during replacement.");
                var selection = Select(b);
                Check();
                window.DeleteSelection(selection);
                removed++;
            }
            var finalText = Capture();
            if (TerrainPatch.Section(finalText, replacementIds, pastedSides, group?.Id) != pastedSection)
                throw new InvalidOperationException("The replacement terrain changed before final verification.");
            var final = Brushes(finalText);
            if (!Intact(snapshot, final, brushIds) || final.Brushes.Count != before.Brushes.Count)
                throw new InvalidOperationException("Post-edit ID/geometry verification failed.");
            return new(true, "live", "Verified pasted grids and remaining solids. Hammer assigned new IDs. Map is unsaved." +
                (group is { } restored ? $" Restored VisGroup {restored.Id}. Check Hammer history for additional grouping steps." : ""),
                copy, ids, sides, removed + 1);
        }
        catch (Exception ex) when (pasted || ex is IOException or InvalidOperationException or InvalidDataException
            or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException or ArgumentException or FormatException)
        {
            if (!pasted) return Fallback(ex.Message);
            return new(false, "inspect", $"Stopped after paste was requested and {removed} confirmed Delete commands. {ex.Message} " +
                "Inspect Hammer's Undo history before any retry. The full copy is available.", copy, ids, sides);
        }

        BrushSelection Select(VmfBrush b)
        {
            Check();
            window.Select(b.Id);
            // The status bar is updated on Hammer's next idle tick after Go to Brush ID.
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var selected = window.ReadSelection();
                if (selected?.Id == b.Id && selected.Matches(b)) return selected;
                Thread.Sleep(35);
            }
            throw new InvalidOperationException($"Could not verify an isolated selection of brush {b.Id}.");
        }

        TerrainApplied Fallback(string why)
        {
            if (openCopy)
            {
                try { Check(); window.OpenTerrainFile(copy); return new(true, "copy-open", why, copy); }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                { why += $" Open the generated copy manually. {e.Message}"; }
            }
            return new(true, "copy", why, copy);
        }
    }

    private static void VerifyBounds(VmfBrush a, VmfBrush b)
    {
        static bool Near(BrushPoint p, BrushPoint q) =>
            Math.Max(Math.Abs(p.X - q.X), Math.Max(Math.Abs(p.Y - q.Y), Math.Abs(p.Z - q.Z))) <= .03f;
        if (VmfBrushBounds.FromFaces(a.Faces) is not { } x || VmfBrushBounds.FromFaces(b.Faces) is not { } y ||
            !Near(x.Min, y.Min) || !Near(x.Max, y.Max) ||
            !a.Faces.Select(s => s.Material).Order().SequenceEqual(b.Faces.Select(s => s.Material).Order()))
            throw new InvalidOperationException("Pasted brush bounds or materials changed.");
    }

    private static bool Intact(VmfBrushSnapshot before, VmfBrushSnapshot after, int[] removed)
    {
        var index = after.Brushes.ToLookup(b => b.Id);
        return before.EntityCount == after.EntityCount && before.Brushes.All(b =>
            removed.Contains(b.Id) ? !index.Contains(b.Id) :
            index[b.Id].Count() == 1 && b.SameGeometry(index[b.Id].First()));
    }
}
