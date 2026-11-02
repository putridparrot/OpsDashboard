using System.Globalization;

namespace OpsDashboard.Plugins.Kubernetes.Logs;

/// <param name="Stream">Which pod/container it came from (also picks its colour).</param>
public sealed record LogLine(long Seq, DateTimeOffset? At, int Stream, string Text);

/// <summary>The newest <c>capacity</c> lines from every followed container, in arrival order. Thread-safe.</summary>
public sealed class LogBuffer(int capacity)
{
    private readonly Queue<LogLine> _lines = new();
    private readonly Lock _gate = new();
    private long _seq;

    /// <summary>Changes whenever a line is added; cheap to poll.</summary>
    public long Version => Interlocked.Read(ref _seq);

    public long Dropped { get; private set; }

    public int Count
    {
        get
        {
            lock (_gate)
                return _lines.Count;
        }
    }

    public void Add(int stream, DateTimeOffset? at, string text)
    {
        lock (_gate)
        {
            _lines.Enqueue(new LogLine(Interlocked.Increment(ref _seq), at, stream, text));
            while (_lines.Count > capacity)
            {
                _lines.Dequeue();
                Dropped++;
            }
        }
    }

    /// <summary>The newest <paramref name="max"/> lines that pass the filter, oldest first.</summary>
    public IReadOnlyList<LogLine> Tail(int max, Func<LogLine, bool>? filter = null)
    {
        lock (_gate)
        {
            var result = new List<LogLine>(Math.Min(max, _lines.Count));
            foreach (var line in _lines.Reverse())
            {
                if (filter is null || filter(line))
                {
                    result.Add(line);
                    if (result.Count == max)
                        break;
                }
            }
            result.Reverse();
            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
            Dropped = 0;
        }
    }
}

public static class LogText
{
    /// <summary>Splits the RFC 3339 timestamp Kubernetes prefixes each line with (when asked for timestamps).</summary>
    public static (DateTimeOffset? At, string Text) Split(string line)
    {
        var space = line.IndexOf(' ');
        if (space is > 18 and < 40
            && DateTimeOffset.TryParse(Trim(line[..space]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return (at, line[(space + 1)..]);
        return (null, line);
    }

    /// <summary>.NET parses at most 7 fractional digits; Kubernetes sends 9.</summary>
    private static string Trim(string stamp)
    {
        var dot = stamp.IndexOf('.');
        if (dot < 0)
            return stamp;
        var end = dot + 1;
        while (end < stamp.Length && char.IsDigit(stamp[end]))
            end++;
        return end - dot - 1 > 7 ? stamp[..(dot + 8)] + stamp[end..] : stamp;
    }

    public static bool PodMatches(string podName, string match) =>
        !string.IsNullOrWhiteSpace(match) && podName.Contains(match.Trim(), StringComparison.OrdinalIgnoreCase);
}
