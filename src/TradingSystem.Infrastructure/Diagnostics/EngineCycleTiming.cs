namespace TradingSystem.Infrastructure.Diagnostics;

// One instance per serial evaluation lane. Timing is monotonic and never an
// input to a trading decision. Retain only the longest contiguous stage.
internal sealed class EngineCycleTiming(TimeProvider clock)
{
    private long started;
    private (string Name, TimeSpan Elapsed) longest;
    internal string Current { get; private set; } = "Startup";

    internal void Start(string name)
    {
        started = clock.GetTimestamp();
        longest = (name, TimeSpan.Zero);
        Current = name;
    }

    internal void Enter(string name)
    {
        var instant = clock.GetTimestamp();
        longest = LongestThrough(instant);
        Current = name;
        started = instant;
    }

    internal (string Name, TimeSpan Elapsed) Slowest => LongestThrough(clock.GetTimestamp());

    private (string Name, TimeSpan Elapsed) LongestThrough(long instant)
    {
        var elapsed = clock.GetElapsedTime(started, instant);
        return elapsed > longest.Elapsed ? (Current, elapsed) : longest;
    }
}
