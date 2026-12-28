using System.ComponentModel;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ProceduralTools(HammerTarget target)
{
    [McpServerTool(Name = "procedural_geometry", Destructive = false)]
    [Description("Generate a package of ordinary closed convex Source 1 world brushes in a separate VMF copy; preview=true validates and reports without writing. Never edits the live map. primitivesJson is an array of 1..64 shapes: kind box/stairs/arch/tunnel/pipe/road/rock/cliff; material (default TOOLS/TOOLSNODRAW), optional topMaterial, origin [x,y,z], size [x,y,z] (default 128 each), yaw degrees. Box/stairs/rock/cliff use origin as minimum local corner; stairs ascend +X with steps (default 8). Arch/tunnel have their radial center at origin in XZ and extrude +Y by size[1]; arch sweepAngle default 180, tunnel full 360. Pipe lies in XY, extrudes +Z by size[2]. Rings use radius=64, innerRadius=48, segments=12, startAngle=0; capEnds=true closes pipe/tunnel ends with thickness=16. Road path is 2..128 local [x,y,z] centerline points, width=128 and thickness=16 below path; shared miter joints, two triangular prisms per segment, extreme turns rejected. Rock/cliff is one seeded convex hull within size, seed=1, roughness=0.18 (0..0.4). Yaw rotates every shape about origin. IDs are allocated above all existing IDs. coordinateLimit defaults to +/-16384; choose a different supported engine limit explicitly. Max 1024 brushes, 16384 sides. Checks brush validity, not collisions, leaks, game materials or compiler limits.")]
    public object ProceduralGeometry(
        [Description("JSON array of shape objects; for example [{\"kind\":\"stairs\",\"origin\":[0,0,0],\"size\":[256,128,128],\"steps\":8,\"material\":\"brick/brickwall001a\"}].")] string primitivesJson,
        bool preview = true, string? outputPath = null, int maxBrushes = 256, double coordinateLimit = 16384, string? expectedHash = null) =>
        WorkshopFile.Run(target, preview, outputPath, text =>
        {
            var result = HammerMcp.Core.Maps.ProceduralGeometry.Generate(text, primitivesJson, maxBrushes, coordinateLimit);
            return (result.Text, result.Report);
        }, expectedHash);
}
