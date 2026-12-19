namespace Orbit.Infrastructure.Persistence;

/// <summary>The number and the total time of the database commands of one measured flow.</summary>
public sealed class DatabaseCommandTotals
{
    private readonly object _gate = new();
    private int _count;
    private double _milliseconds;

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public double Milliseconds
    {
        get { lock (_gate) return _milliseconds; }
    }

    internal void Add(TimeSpan duration)
    {
        lock (_gate)
        {
            _count++;
            _milliseconds += duration.TotalMilliseconds;
        }
    }
}
