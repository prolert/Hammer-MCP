namespace HammerMcp.Core.Connection;

/// <summary>Scopes an asynchronous operation to the connection incarnation in which it started.</summary>
public sealed class ConnectionEpoch
{
    private readonly AsyncLocal<long?> _operation = new();
    private long _epoch;
    private int _active;

    public int ActiveOperations => Volatile.Read(ref _active);
    public bool IsCurrent => _operation.Value is not { } epoch || epoch == Interlocked.Read(ref _epoch);
    public void Advance() => Interlocked.Increment(ref _epoch);

    public IDisposable Begin()
    {
        var previous = _operation.Value;
        _operation.Value = previous ?? Interlocked.Read(ref _epoch);
        Interlocked.Increment(ref _active);
        return new Scope(this, previous);
    }

    private sealed class Scope(ConnectionEpoch owner, long? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            owner._operation.Value = previous;
            Interlocked.Decrement(ref owner._active);
        }
    }
}
