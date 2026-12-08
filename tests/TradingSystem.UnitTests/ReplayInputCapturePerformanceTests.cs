using System.Diagnostics;
using System.Text.Json;
using TradingSystem.Application.Execution;
using Xunit.Abstractions;

namespace TradingSystem.UnitTests;

public sealed class ReplayInputCapturePerformanceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void RepeatedFullSessionReadsAvoidRedundantSerializationAndKeepExactState(string market)
    {
        var at = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
        var rows = Enumerable.Range(0, 390).Select(i => new ReplayInputValue($"{market}/{i}",
            JsonSerializer.Serialize(new { openTimeUtc = at.AddMinutes(i - 390), intervalSeconds = 60,
                open = 100m + i, high = 102m + i, low = 99m + i, close = 101m + i,
                volume = 1000, source = "Groww" }))).ToArray();
        var tape = new ReplayInputTape();
        var original = tape.Prepare(market, "regular", "spot", "Groww", at, rows);
        tape.Apply(original);
        for (var i = 0; i < 5; i++)
        {
            tape.Prepare(market, "regular", "spot", "Groww", at.AddSeconds(1), rows);
            Assert.True(tape.HasSameInputState("Groww", rows));
        }
        const int polls = 50;
        var allocation = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < polls; i++)
            tape.Prepare(market, "regular", "spot", "Groww", at.AddSeconds(i + 1), rows);
        var prepareMs = watch.Elapsed.TotalMilliseconds;
        var prepareBytes = GC.GetAllocatedBytesForCurrentThread() - allocation;
        allocation = GC.GetAllocatedBytesForCurrentThread();
        watch.Restart();
        for (var i = 0; i < polls; i++) Assert.True(tape.HasSameInputState("Groww", rows));
        var exactMs = watch.Elapsed.TotalMilliseconds;
        var exactBytes = GC.GetAllocatedBytesForCurrentThread() - allocation;
        output.WriteLine($"{market}: {polls} identical 390-row polls; prepare/hash {prepareMs:F3}ms/{prepareBytes} bytes; exact-state fast path {exactMs:F3}ms/{exactBytes} bytes.");
        Assert.True(exactBytes < prepareBytes, "Unchanged polling must not serialize/hash the full state again.");
        Assert.Same(original, tape.Head);
        var heartbeat = tape.Prepare(market, "regular", "spot", "Groww", at.AddMinutes(1), rows);
        Assert.Equal(original.StateHash, heartbeat.StateHash);
        tape.Apply(heartbeat);
        Assert.Equal(2, tape.Head!.Sequence);
    }
}
