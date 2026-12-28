namespace HammerMcp.Core.Maps;

/// <summary>Numeric object identity only. Optional owners make side/brush records searchable by their containing objects.</summary>
public sealed record MapActionObject(string Kind, int Id)
{
    public int? BrushId { get; init; }
    public int? EntityId { get; init; }
}
public readonly record struct MapActionPoint(double X, double Y, double Z);
public sealed record MapActionMotion(MapActionObject Object)
{
    public MapActionPoint? Before { get; init; }
    public MapActionPoint? After { get; init; }
    public MapActionPoint? Delta { get; init; }
    public int? VertexIndex { get; init; }
    public int? EdgeIndex { get; init; }
}

/// <summary>Metadata-only activity. No raw VMF, entity keyvalues, material names or free-form notes are accepted.</summary>
public sealed record MapActionEntry(string Operation, string Status)
{
    public long Sequence { get; init; }
    public Guid EntryId { get; init; }
    public DateTimeOffset AtUtc { get; init; } = DateTimeOffset.UtcNow;
    public int? MapVersionBefore { get; init; }
    public int? MapVersionAfter { get; init; }
    public string? RevisionBefore { get; init; }
    public string? RevisionAfter { get; init; }
    public IReadOnlyList<MapActionObject> Objects { get; init; } = [];
    public IReadOnlyList<MapActionObject> Created { get; init; } = [];
    public IReadOnlyList<MapActionObject> Deleted { get; init; } = [];
    public IReadOnlyList<MapActionMotion> Motions { get; init; } = [];
}

public sealed record MapActionQuery
{
    public int? BrushId { get; init; }
    public int? EntityId { get; init; }
    public int? SideId { get; init; }
    public string? Operation { get; init; }
    public string? Status { get; init; }
    public DateTimeOffset? SinceUtc { get; init; }
    public long? BeforeSequence { get; init; }
    public int Limit { get; init; } = 100;
}
public sealed record MapActionJournalPage(string MapPath, bool Enabled, int Total, long Bytes,
    IReadOnlyList<MapActionEntry> Entries, long? NextBeforeSequence);
public sealed record MapActionClearConfirmation(string MapPath, string ConfirmationToken, int? EntryCount, bool Corrupt);
public sealed record MapActionClearResult(string MapPath, int? Removed, bool Cleared);
