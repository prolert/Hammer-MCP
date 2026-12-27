using System.Diagnostics;

namespace HammerMcp.Server;

/// <summary>Called under DocumentGate. Only aggregate values and bounded latency samples are retained.</summary>
internal sealed class TerrainMetrics
{
    private sealed class Counter
    {
        public long Calls;
        public double Total, Last;
        public readonly Queue<double> Samples = new();
    }
    private readonly Dictionary<string, Counter> _operations = new();

    public void Record(string operation, long started)
    {
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (!_operations.TryGetValue(operation, out var c)) _operations[operation] = c = new();
        c.Calls++;
        c.Total += ms;
        c.Last = ms;
        c.Samples.Enqueue(ms);
        if (c.Samples.Count > 128) c.Samples.Dequeue();
    }

    public object Report() => _operations.ToDictionary(x => x.Key, x =>
    {
        var c = x.Value;
        var sorted = c.Samples.Order().ToArray();
        return new { c.Calls, totalMs = Math.Round(c.Total, 3), lastMs = Math.Round(c.Last, 3),
            recentSamples = sorted.Length, medianMs = Math.Round((sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2, 3),
            p95Ms = Math.Round(sorted[(int)Math.Ceiling(sorted.Length * .95) - 1], 3) };
    });
}
