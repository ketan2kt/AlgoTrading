using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class DailyReplayVerificationTests
{
    [Theory]
    [InlineData(2026, 12, 4, 10, 34, false)]
    [InlineData(2026, 12, 4, 10, 35, true)]
    [InlineData(2026, 12, 5, 10, 35, false)]
    public void WorkRunsAfterCaptureAndNotDuringTheSession(int year, int month, int day, int hour, int minute, bool due)
    {
        var date = DailyReplayVerification.DueDate(new(year, month, day, hour, minute, 0, TimeSpan.Zero));
        Assert.Equal(due, date.HasValue);
    }

    [Fact]
    public void RestartsAndLostAcknowledgmentsReuseOneJobIdentity()
    {
        var day = new DateOnly(2026, 12, 4);
        Assert.Equal(DailyReplayVerification.RequestId(day, "policyA"), DailyReplayVerification.RequestId(day, "policyA"));
        Assert.NotEqual(DailyReplayVerification.RequestId(day, "policyA"), DailyReplayVerification.RequestId(day, "policyB"));
        Assert.NotEqual(DailyReplayVerification.RequestId(day, "policyA"), DailyReplayVerification.RequestId(day.AddDays(1), "policyA"));
    }
}
