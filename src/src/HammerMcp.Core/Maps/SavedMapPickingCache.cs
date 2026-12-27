namespace HammerMcp.Core.Maps;

/// <summary>One bounded saved-VMF geometry entry, scoped to an exact editor/document binding and hidden policy.</summary>
public sealed class SavedMapPickingCache
{
    public sealed record Entry(string Path, string Binding, bool IncludeHidden, long Length,
        DateTime LastWriteTimeUtc, DateTime CreationTimeUtc, int MapVersion, long EstimatedTriangles, MapPicking Picker);

    private readonly record struct Stamp(long Length, DateTime Written, DateTime Created)
    {
        public static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                throw new FileNotFoundException("Saved map not found.", path);
            return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }

        public static Stamp From(Entry entry) => new(entry.Length, entry.LastWriteTimeUtc, entry.CreationTimeUtc);
    }

    private readonly Lock _gate = new();
    private readonly long _maxSourceBytes, _maxTriangles;
    private readonly StringComparer _paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private Entry? _entry;

    /// <param name="maxSourceBytes">Reject larger source files before parsing; bounds retained source geometry.</param>
    /// <param name="maxTriangles">Conservative geometry upper bound, checked before allocating the picking mesh.</param>
    public SavedMapPickingCache(long maxSourceBytes = 256L * 1024 * 1024, long maxTriangles = 1_000_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSourceBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTriangles, 1);
        (_maxSourceBytes, _maxTriangles) = (maxSourceBytes, maxTriangles);
    }

    /// <summary>Reuses only the latest identical path, metadata, binding and hidden policy. Never returns stale fallback data.</summary>
    public Entry Get(string path, string binding, bool includeHidden = false)
    {
        lock (_gate)
        {
            try
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(binding);
                var full = Path.GetFullPath(path);
                if (!Path.GetExtension(full).Equals(".vmf", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Picking cache accepts saved .vmf files only.", nameof(path));
                var before = Stamp.Read(full);
                if (before.Length > _maxSourceBytes)
                    throw new IOException($"Saved map picking is limited to {_maxSourceBytes} source bytes; this map has {before.Length}.");
                if (_entry is { } hit && _paths.Equals(hit.Path, full) && hit.Binding == binding &&
                    hit.IncludeHidden == includeHidden && Stamp.From(hit) == before)
                    return hit;
                // Release the previous mesh before preparing another one. A failed parse must not retain fallback data.
                _entry = null;
                VmfBrushSnapshot snapshot;
                using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var limited = new InitialLengthStream(stream, before.Length))
                using (var reader = new StreamReader(limited))
                    snapshot = VmfBrushSnapshot.Parse(reader);
                RequireStamp(full, before);
                var estimate = EstimateTriangles(snapshot, includeHidden);
                var picker = MapPicking.Create(snapshot, includeHidden);
                RequireStamp(full, before);
                return _entry = new(full, binding, includeHidden, before.Length, before.Written, before.Created,
                    snapshot.MapVersion, estimate, picker);
            }
            catch
            {
                _entry = null;
                throw;
            }
        }
    }

    /// <summary>Call after using an entry, immediately before returning a hit or selection result.</summary>
    public void EnsureCurrent(Entry entry)
    {
        lock (_gate)
        {
            try { RequireStamp(entry.Path, Stamp.From(entry)); }
            catch { _entry = null; throw; }
        }
    }

    private long EstimateTriangles(VmfBrushSnapshot snapshot, bool includeHidden)
    {
        long count = 0;
        foreach (var brush in snapshot.Brushes)
        {
            if (brush.Hidden && !includeHidden)
                continue;
            if (brush.Faces.Any(f => f.HasDisplacement))
            {
                foreach (var face in brush.Faces.Where(f => f.HasDisplacement))
                {
                    try
                    {
                        var power = DisplacementSupport.Parse(face.Displacement ?? "").Power;
                        count += 2L * (1 << power) * (1 << power);
                    }
                    catch (InvalidDataException) { /* MapPicking excludes unreadable displacement brushes. */ }
                }
            }
            else if (brush.Faces.Length >= 4)
            {
                // A convex face clipped by the other planes has at most (plane count - 1) vertices.
                long sides = brush.Faces.Length;
                count += sides * (sides - 3);
            }
            if (count > _maxTriangles)
                throw new IOException($"Saved map picking exceeds the {_maxTriangles} triangle safety limit (conservative geometry bound).");
        }
        return count;
    }

    private static void RequireStamp(string path, Stamp expected)
    {
        if (Stamp.Read(path) != expected)
            throw new IOException("Saved map changed during picking; retry after saving finishes.");
    }

    /// <summary>Never follow concurrent file growth past the size that was checked against the source cap.</summary>
    private sealed class InitialLengthStream(Stream source, long length) : Stream
    {
        private readonly long _length = length;
        private long _remaining = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= count;
            return count;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
