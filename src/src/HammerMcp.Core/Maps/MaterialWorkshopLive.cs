using System.Globalization;

namespace HammerMcp.Core.Maps;

public sealed record MaterialLiveFace(int SideId, int BrushId, string Material, string UAxis, string VAxis);
public sealed record MaterialLiveEdit(IReadOnlyList<VmfBrushFace> Changes,
    IReadOnlyList<MaterialLiveFace> Before, IReadOnlyList<MaterialLiveFace> After);

/// <summary>Plans UV/material-only updates from an unsaved scene. Never touches geometry, files or the editor.</summary>
public static class MaterialLivePlan
{
    public const int MaximumFaces = 256;

    public static bool Eligible(VmfBrush brush) => !brush.Hidden && brush.EntityId is null &&
        brush.Faces.Length is >= 4 and <= 128 && !brush.Faces.Any(f => f.HasDisplacement);

    public static IReadOnlyList<MaterialLiveFace> Inspect(IReadOnlyDictionary<int, VmfBrush> brushes,
        IReadOnlyCollection<int>? sideIds = null, int offset = 0, int limit = MaximumFaces)
    {
        if (offset < 0 || limit is < 1 or > MaximumFaces) throw new ArgumentException("Use offset >= 0 and limit 1..256.");
        var index = Index(brushes);
        var selected = sideIds is null ? index.Values.Where(x => Eligible(x.Brush)).OrderBy(x => x.Brush.Id).ThenBy(x => x.Face.Id).ToArray()
            : Select(index, sideIds, validateWrite: false);
        return selected.Skip(offset).Take(limit).Select(x => Describe(x.Brush, x.Face)).ToArray();
    }

    public static MaterialLiveEdit Replace(IReadOnlyDictionary<int, VmfBrush> brushes, IReadOnlyCollection<int> sideIds, string materialId)
    {
        var index = Index(brushes);
        var selected = Select(index, sideIds);
        string material = MaterialWorkshop.MaterialName(materialId);
        NativeText(material, 220, "material");
        var edit = MaterialWorkshop.ReplaceMaterial(Fragment(selected), sideIds, material);
        return Result(selected, edit.Text);
    }

    /// <summary>rotateDegrees is relative to observed U/V axes; the live scene does not expose Hammer rotation metadata.</summary>
    public static MaterialLiveEdit Align(IReadOnlyDictionary<int, VmfBrush> brushes, IReadOnlyCollection<int> sideIds,
        int? referenceSideId = null, float? rotateDegrees = null, float? scaleU = null, float? scaleV = null,
        float? shiftU = null, float? shiftV = null, bool copyMaterial = false, bool rotateToFace = true)
    {
        var index = Index(brushes);
        var selected = Select(index, sideIds);
        var needed = selected;
        if (referenceSideId is { } reference)
            needed = selected.Concat(Select(index, [reference])).DistinctBy(x => x.Face.Id).ToArray();
        var edit = MaterialWorkshop.Align(Fragment(needed), sideIds, referenceSideId, rotateDegrees,
            scaleU, scaleV, shiftU, shiftV, copyMaterial, rotateToFace);
        return Result(selected, edit.Text);
    }

    private static MaterialLiveEdit Result((VmfBrush Brush, VmfBrushFace Face)[] selected, string text)
    {
        var after = VmfBrushSnapshot.Parse(new StringReader(text)).Brushes.SelectMany(b => b.Faces).ToDictionary(f => f.Id);
        var changes = new List<VmfBrushFace>();
        var result = new List<MaterialLiveFace>();
        foreach (var (brush, source) in selected)
        {
            if (!after.TryGetValue(source.Id, out var updated)) throw new InvalidDataException("Planned face disappeared.");
            // Carry the exact original face record; only these three fields may cross the native boundary.
            var face = source with { Material = updated.Material, UAxis = updated.UAxis, VAxis = updated.VAxis };
            Validate(face);
            if (source.Material != face.Material || source.UAxis != face.UAxis || source.VAxis != face.VAxis) changes.Add(face);
            result.Add(Describe(brush, face));
        }
        return new(changes, selected.Select(x => Describe(x.Brush, x.Face)).ToArray(), result);
    }

    private static string Fragment((VmfBrush Brush, VmfBrushFace Face)[] selected)
    {
        var brushes = selected.Select(x => x.Brush).DistinctBy(b => b.Id).ToArray();
        foreach (var brush in brushes) foreach (var face in brush.Faces) Validate(face);
        // This is an in-memory interchange fragment only; no VMF is exported, written or reopened.
        return WorkshopPlan.Fragment(brushes);
    }

    private static Dictionary<int, (VmfBrush Brush, VmfBrushFace Face)> Index(IReadOnlyDictionary<int, VmfBrush> brushes)
    {
        ArgumentNullException.ThrowIfNull(brushes);
        var index = new Dictionary<int, (VmfBrush, VmfBrushFace)>();
        foreach (var (id, brush) in brushes)
        {
            if (brush is null || id != brush.Id || id <= 0 || brush.Faces is null) throw new ArgumentException("Inconsistent brush snapshot.", nameof(brushes));
            foreach (var face in brush.Faces)
                if (face.Id <= 0 || !index.TryAdd(face.Id, (brush, face))) throw new ArgumentException("Side IDs must be unique and positive.", nameof(brushes));
        }
        return index;
    }
    private static (VmfBrush Brush, VmfBrushFace Face)[] Select(Dictionary<int, (VmfBrush Brush, VmfBrushFace Face)> index, IReadOnlyCollection<int> sideIds, bool validateWrite = true)
    {
        ArgumentNullException.ThrowIfNull(sideIds);
        if (sideIds.Count is < 1 or > MaximumFaces || sideIds.Any(id => id <= 0) || sideIds.Distinct().Count() != sideIds.Count)
            throw new ArgumentException("Supply 1..256 distinct positive side IDs.", nameof(sideIds));
        return sideIds.Select(id =>
        {
            if (!index.TryGetValue(id, out var found)) throw new ArgumentException($"Side ID {id} is not in this live snapshot.", nameof(sideIds));
            if (!Eligible(found.Brush)) throw new ArgumentException($"Side {id} requires a visible ordinary world brush without any displacement faces.", nameof(sideIds));
            if (validateWrite) Validate(found.Face);
            return found;
        }).ToArray();
    }
    private static MaterialLiveFace Describe(VmfBrush brush, VmfBrushFace face)
    {
        return new(face.Id, brush.Id, face.Material, face.UAxis ?? "", face.VAxis ?? "");
    }
    private static void Validate(VmfBrushFace face)
    {
        NativeText(face.Material, 220, "material");
        Axis(face.UAxis); Axis(face.VAxis);
    }
    private static void NativeText(string? value, int maximum, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(c => c is < ' ' or > '~' or '"'))
            throw new ArgumentException($"Native {name} requires bounded printable ASCII without quotes.");
    }
    private static void Axis(string? text)
    {
        NativeText(text, 180, "UV axis");
        var values = text!.Replace('[', ' ').Replace(']', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != 5) throw new ArgumentException("UV axis requires [x y z shift] scale.");
        var numbers = values.Select(value => float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && float.IsFinite(number)
            ? number : throw new ArgumentException("UV numbers must be finite.")).ToArray();
        double length = (double)numbers[0] * numbers[0] + (double)numbers[1] * numbers[1] + (double)numbers[2] * numbers[2];
        if (length < 1e-12 || Math.Abs(numbers[4]) < .000001f) throw new ArgumentException("UV direction and scale must be nonzero.");
    }
}
