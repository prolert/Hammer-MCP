namespace HammerMcp.Core.Maps;

/// <summary>One document revision. Owns its grids and returns detached snapshots to callers.</summary>
public sealed class TerrainDraft
{
    private readonly TerrainFace[] _originalFaces;
    private readonly IReadOnlyDictionary<int, TerrainFace> _original;
    private readonly Dictionary<int, TerrainFace> _changed = [];
    private readonly List<TerrainFace[]> _history = [];
    public string Token { get; private set; } = Guid.NewGuid().ToString("N");
    public int UndoDepth => _history.Count;
    public int ChangedCount => _changed.Count;
    public IReadOnlyDictionary<int, TerrainFace> Changes => _changed.ToDictionary(p => p.Key, p => Copy(p.Value));
    public TerrainFace[] Original => Snapshot(current: false);
    public TerrainFace[] Current => Snapshot(current: true);
    public TerrainDraft(IEnumerable<TerrainFace> faces)
    {
        ArgumentNullException.ThrowIfNull(faces);
        _originalFaces = faces.Select(Copy).ToArray();
        _original = _originalFaces.ToDictionary(f => f.SideId);
    }

    // Native frames replace changed grids instead of modifying them. Share the
    // immutable baseline across drafts. Stage and all public getters still copy.
    internal TerrainDraft(NativeTerrain frame)
    {
        _original = frame.Faces;
        _originalFaces = [.. _original.Values];
    }

    public TerrainFace Face(int id) => Copy(ReadFace(id));

    // These references stay inside the draft. History can share them because input and output boundaries copy every grid.
    private TerrainFace ReadFace(int id) => _changed.TryGetValue(id, out var value) ? value : _original[id];

    private TerrainFace[] Snapshot(bool current)
    {
        var result = new TerrainFace[_originalFaces.Length];
        for (var i = 0; i < result.Length; i++)
            result[i] = Copy(current ? ReadFace(_originalFaces[i].SideId) : _originalFaces[i]);
        return result;
    }

    private static TerrainFace Copy(TerrainFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        return face with
        {
            Base = (System.Numerics.Vector3[])face.Base.Clone(),
            Points = (System.Numerics.Vector3[])face.Points.Clone(),
            Alpha = (float[])face.Alpha.Clone(),
        };
    }

    public void Require(string token)
    {
        if (token != Token) throw new InvalidOperationException("Stale terrain revision. Inspect the active document again.");
    }

    public int Stage(IEnumerable<TerrainFace> faces)
    {
        ArgumentNullException.ThrowIfNull(faces);
        var edits = new Dictionary<int, TerrainFace>();
        foreach (var face in faces)
        {
            var current = ReadFace(face.SideId);
            if (!TerrainPatch.Equivalent(face, current, 0) || !face.Alpha.AsSpan().SequenceEqual(current.Alpha))
                edits.Add(face.SideId, Copy(face));
        }
        if (edits.Count == 0) return 0;
        _history.Add(edits.Keys.Select(ReadFace).ToArray());
        if (_history.Count > 16) _history.RemoveAt(0);
        foreach (var face in edits.Values) Replace(face);
        Token = Guid.NewGuid().ToString("N");
        return edits.Count;
    }

    private void Replace(TerrainFace face)
    {
        var source = _original[face.SideId];
        if (source.Power == face.Power && source.Points.AsSpan().SequenceEqual(face.Points)
            && source.Alpha.AsSpan().SequenceEqual(face.Alpha)) _changed.Remove(face.SideId);
        else _changed[face.SideId] = face;
    }

    public void Undo()
    {
        if (_history.Count == 0) throw new InvalidOperationException("No staged terrain operation to undo.");
        foreach (var face in _history[^1]) Replace(face);
        _history.RemoveAt(_history.Count - 1);
        Token = Guid.NewGuid().ToString("N");
    }
}
