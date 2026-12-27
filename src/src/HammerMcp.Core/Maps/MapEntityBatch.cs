namespace HammerMcp.Core.Maps;

/// <summary>A bounded, ordered batch of saved-map entities.</summary>
public static class MapEntityBatch
{
    public sealed record Result(IReadOnlyList<VmfEntity> Entities, IReadOnlyList<int> MissingIds);
    public static Result Find(IReadOnlyList<VmfEntity> entities, IReadOnlyList<int> ids, IReadOnlyList<string>? keys = null)
    {
        if (ids.Count is < 1 or > 1000)
            throw new ArgumentException("Supply 1..1000 entity ids.", nameof(ids));
        if (keys is { Count: > 128 })
            throw new ArgumentException("Supply at most 128 keyvalue names.", nameof(keys));
        var wantedKeys = keys is null ? null : new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        var byId = entities.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        var found = new List<VmfEntity>();
        var missing = new List<int>();
        foreach (var id in ids.Distinct())
        {
            if (!byId.TryGetValue(id, out var entity))
                missing.Add(id);
            else
                found.Add(wantedKeys is null ? entity : entity with
                {
                    KeyValues = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(entity.KeyValues
                        .Where(kv => wantedKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)),
                });
        }
        return new(found.AsReadOnly(), missing.AsReadOnly());
    }
}
