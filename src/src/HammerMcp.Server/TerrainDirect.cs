using HammerMcp.Core.Maps;
using HammerMcp.Shell;
using System.Numerics;

namespace HammerMcp.Server;

internal sealed partial class TerrainLive
{
    internal const string PaintBuild = "hpp-gmod-8873-x64";

    internal TerrainApplied PaintDirect(string text, TerrainDocument source, TerrainFace expected, TerrainDab dab, string copy)
    {
        TerrainApplied Fallback(string why) => new(true, "copy", why + " Verified VMF copy only.", copy);
        if (target.Adapter is not { Connected: true, CanMoveCamera: true, Hello: { Build: PaintBuild } hello } adapter ||
            hello.Pid != process.ProcessId)
            return Fallback("Direct painting requires the Hammer++ 8873 x64 camera adapter.");
        using var lease = target.TryUseCamera();
        if (lease == null) return Fallback("Hammer camera busy.");

        CameraTourPlan.View? home = null, aim = null;
        bool sent = false, restored = true;
        TerrainApplied result;
        try
        {
            Check();
            // An icon name alone does not identify a user-customized filter kernel.
            var filters = Path.Combine(Path.GetDirectoryName(process.ExePath)!, "hammerplusplus", "filters", "dispfilters.txt");
            if (!File.Exists(filters) || new FileInfo(filters).Length > 1024 * 1024 ||
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(filters))) !=
                    "A73F98B9275B605767EC69485265F81894AA3ADBBB6D3EE5063EF86E644B0EF5")
                return Fallback("Unknown Hammer++ displacement filter file.");
            var before = Brushes(text);
            var face = source.Faces[dab.SideId];
            if (before.FindUnique(face.BrushId) is not { Hidden: false, EntityId: null })
                return Fallback("Only unique visible world brushes support a direct dab.");
            var picking = MapPicking.Create(before);
            if (picking.SkippedSolids != 0) return Fallback("Cannot rule out occlusion by unparsed solids.");
            var point = face.Points[dab.Row * face.Size + dab.Column];
            var row = Vector3.Normalize(face.Base[face.Size] - face.Base[0]);
            var normal = Vector3.Normalize(Vector3.Cross(face.Base[1] - face.Base[0], row));
            var desired = new CameraTourPlan.View("paint", point + normal * 96 - row * 22, point);

            void RequireHit(CameraTourPlan.View view)
            {
                var hit = picking.Pick(view.Position, view.Forward, 128);
                if (hit is not { Displacement: true } || hit.SideId != face.SideId || hit.SolidId != face.BrushId ||
                    Vector3.Distance(hit.Position, point) > .25f)
                    throw new InvalidOperationException("The center ray does not reach the requested vertex.");
                if (picking.Pick(view.Position, view.Forward, hit.Distance + .25f, face.SideId) != null)
                    throw new InvalidOperationException("Another surface lies on the same paint ray.");
            }
            void CheckAim()
            {
                Check();
                var current = ReadView();
                if (adapter.Hello != hello || !desired.Matches(current.Position, current.Forward))
                    throw new InvalidOperationException("The editor camera changed or did not settle.");
                RequireHit(current);
            }

            RequireHit(desired);
            using var drawing = HammerViewportCapture.KeepDrawing(process);
            Check();
            home = ReadView();
            aim = desired;
            MoveAndWait(aim);
            CheckAim();
            window.PaintDisplacement(dab, face.Power, CheckAim, () => sent = true);

            var after = Capture();
            var actual = TerrainDocument.Parse(after);
            if (!TerrainDab.Verify(source.Faces, actual.Faces, expected) ||
                !PreservedBrushes(before, Brushes(after), face))
                throw new InvalidOperationException("The exported grids or brush IDs differ from the prediction.");
            source.VerifyPaintMetadata(actual, face.SideId);
            result = new(true, "direct", "Verified one native paint dab. Original IDs preserved. Unsaved, one Hammer Undo.",
                copy, new() { [face.BrushId] = face.BrushId }, new() { [face.SideId] = face.SideId }, 1);
        }
        catch (Exception e) when (sent || CameraError(e) || e is InvalidDataException or OverflowException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            result = sent ? new(false, "inspect", $"Paint may have changed the map. Stop and inspect before undoing. Do not retry. {e.Message}", copy)
                : Fallback(e.Message);
        }
        finally
        {
            try
            {
                if (home != null && aim != null)
                {
                    Check();
                    var view = ReadView();
                    restored = home.Matches(view.Position, view.Forward);
                    if (!restored && adapter.Hello == hello && aim.Matches(view.Position, view.Forward))
                    {
                        using var drawing = HammerViewportCapture.KeepDrawing(process);
                        MoveAndWait(home);
                        Check();
                        view = ReadView();
                        restored = home.Matches(view.Position, view.Forward);
                    }
                }
            }
            catch (Exception) { restored = false; } // Never retry a dab because the camera could not be restored.
        }
        return restored ? result : result with { Message = result.Message + " Camera restoration could not be verified." };

        void MoveAndWait(CameraTourPlan.View destination)
        {
            var response = adapter.MoveCameraAsync(destination.Position, destination.Target).GetAwaiter().GetResult();
            if ((string?)response["type"] == "error") throw new InvalidOperationException("Hammer rejected the camera move.");
            // Hammer++ only updates orientation on repaint. Poll the pose instead of a fixed delay.
            var start = Environment.TickCount64;
            do
            {
                Thread.Sleep(45);
                Check();
                var current = ReadView();
                if (destination.Matches(current.Position, current.Forward)) return;
            } while (Environment.TickCount64 - start < 800);
            throw new InvalidOperationException("Camera did not reach the requested position.");
        }
    }

    private static bool PreservedBrushes(VmfBrushSnapshot before, VmfBrushSnapshot after, TerrainFace painted)
    {
        if (before.EntityCount != after.EntityCount || before.Brushes.Count != after.Brushes.Count) return false;
        var index = after.Brushes.ToLookup(b => b.Id);
        foreach (var b in before.Brushes)
        {
            if (index[b.Id].Count() != 1) return false;
            var current = index[b.Id].First();
            if (b.EntityId != current.EntityId || b.Hidden != current.Hidden || b.Faces.Length != current.Faces.Length)
                return false;
            if (b.Id != painted.BrushId)
            {
                if (!b.SameGeometry(current)) return false;
                continue;
            }
            for (int i = 0; i < b.Faces.Length; i++)
            {
                var f = b.Faces[i];
                var g = current.Faces[i];
                if (f.Id == painted.SideId ? g.Id != f.Id || g.Plane != f.Plane || g.Material != f.Material ||
                    g.UAxis != f.UAxis || g.VAxis != f.VAxis || !g.HasDisplacement : f != g) return false;
            }
        }
        return true;
    }
}
