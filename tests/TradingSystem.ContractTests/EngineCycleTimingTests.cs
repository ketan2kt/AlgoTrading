using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.ContractTests;

public sealed class EngineCycleTimingTests
{
    private sealed class TimerClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public long Milliseconds { get; set; }
        public override long GetTimestamp() => Milliseconds;
    }

    [Theory]
    [InlineData("FuturesConfirmation", "EntryPrerequisites")]
    [InlineData("CompletedCandles", "BankOptionQuoteAndAdmission")]
    [InlineData("FuturesConfirmation", "OptionQuote")]
    public void SlowestStageIsNotNecessarilyLastAndCannotLeakIntoNextPoll(string early, string final)
    {
        var clock = new TimerClock();
        var first = new EngineCycleTiming(clock);
        var other = new EngineCycleTiming(clock);
        first.Start(early);
        clock.Milliseconds = 6900;
        other.Start("EvidencePersistence");
        clock.Milliseconds = 7000;
        first.Enter(final);
        clock.Milliseconds = 7090;
        Assert.Equal((early, TimeSpan.FromSeconds(7)), first.Slowest);
        Assert.Equal(final, first.Current);
        Assert.Equal(("EvidencePersistence", TimeSpan.FromMilliseconds(190)), other.Slowest);
        first.Start(early);
        clock.Milliseconds += 2;
        first.Enter(final);
        clock.Milliseconds += 5100;
        Assert.Equal((final, TimeSpan.FromMilliseconds(5100)), first.Slowest);
    }
}
