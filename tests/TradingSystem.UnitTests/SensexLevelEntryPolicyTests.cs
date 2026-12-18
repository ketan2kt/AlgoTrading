using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class SensexLevelEntryPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 4, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true, true, 60)]
    [InlineData(true, false, 60)]
    [InlineData(false, true, 60)]
    [InlineData(false, false, 60)]
    [InlineData(true, true, 300)]
    [InlineData(true, false, 300)]
    [InlineData(false, true, 300)]
    [InlineData(false, false, 300)]
    public void OnlyTheCompletedRetestCreatesAnEntryWithTheExistingManagementPlan(
        bool reversal, bool call, int seconds)
    {
        var bars = Example(reversal, call, seconds);
        var result = Select(bars, seconds);
        var opportunity = Assert.IsType<EntryOpportunity>(result.Opportunity);
        Assert.Equal(call ? Direction.Buy : Direction.Sell, result.Candidate.Direction);
        Assert.Equal(reversal ? SensexLevelEntryPolicy.Reversal : SensexLevelEntryPolicy.Pullback,
            result.Candidate.Strategy);
        Assert.Equal(reversal ? EntryOpportunityPlaybook.Reversal : EntryOpportunityPlaybook.Continuation,
            opportunity.Playbook);
        Assert.Equal(.74m, result.Candidate.Confidence);
        Assert.Equal(bars[^1].OpenTimeUtc.AddSeconds(seconds), opportunity.PatternAtUtc);
        Assert.Equal(MarketOptionPositionPolicy.ExitPlan("sensex", "Index momentum breakout"), opportunity.Management);
        Assert.Equal(MarketOptionPositionPolicy.AllowsTargetExtension("Index momentum breakout"), opportunity.TargetExtension);
        Assert.False(result.Unclaimed);
        var level = reversal ? 1000m : 1020m;
        if (!call) level = 2000m - level;
        Assert.Equal(level, opportunity.AcceptanceLevel);
        Assert.False(EntryOpportunityPolicy.AllowsExecution(opportunity, opportunity.PatternAtUtc,
            level, bars));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(opportunity, opportunity.PatternAtUtc,
            call ? opportunity.MaximumEntry + .01m : opportunity.MinimumEntry - .01m, bars));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void NoFallbackAfterAGapAnExpiredMoveAnOpenPositionOrARejectedAttempt(bool reversal, bool call)
    {
        var bars = Example(reversal, call, 60);
        var blocked = SensexLevelEntryPolicy.Select(bars, 60, false, .74m,
            _ => new(false, "MarketLocationRejected", ["Opposing level"]));
        Assert.Null(blocked.Candidate.Direction);
        Assert.False(blocked.Unclaimed);
        Assert.Contains("Opposing level", blocked.Candidate.Reasons);
        Assert.Null(SensexLevelEntryPolicy.Select(bars, 60, true, .74m,
            _ => throw new InvalidOperationException()).Opportunity);
        var close = bars[^1].Close + (call ? 20m : -20m);
        var late = bars[^1] with { Close = close, High = Math.Max(close, bars[^1].High),
            Low = Math.Min(close, bars[^1].Low) };
        Assert.Null(Select([.. bars[..^1], late]).Candidate.Direction);
        var gap = bars[^1] with { OpenTimeUtc = bars[^1].OpenTimeUtc.AddMinutes(1) };
        Assert.Null(Select([.. bars[..^1], gap]).Candidate.Direction);
        var intent = Select(bars).Opportunity!;
        var breach = bars[^1] with { OpenTimeUtc = intent.PatternAtUtc, Close = intent.Invalidation };
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent, intent.PatternAtUtc.AddMinutes(1),
            intent.Trigger, [.. bars, breach]));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent, intent.ExpiresAtUtc.AddTicks(1),
            intent.Trigger, bars));
    }

    [Fact]
    public void AnUninterruptedBreakoutCannotQualifyInEitherDirection()
    {
        foreach (var sign in new[] { -1, 1 })
        {
            var bars = Enumerable.Range(0, 30).Select(i =>
            {
                var open = 1000m + i * sign * 5m;
                return new StrategyPriceBar(Start.AddMinutes(i), open, open + 6m, open - 6m, open + sign * 5m);
            }).ToArray();
            Assert.Null(Select(bars).Candidate.Direction);
            Assert.False(Select(bars).Unclaimed);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ZeroPrintUsesPriceOnlyForBothPatternsAndDoesNotRaiseConviction(bool reversal, bool call)
    {
        var bars = Example(reversal, call, 60);
        var futures = bars.Select(b => new SensexFutureVolumeBar(b.OpenTimeUtc, 100)).ToArray();
        var ready = SensexFutureConfirmationPolicy.Evaluate(bars, futures);
        var normal = SensexLevelEntryPolicy.Context(bars, ready, 1010m, 1000m);
        Assert.Equal(ready.Vwap, normal.Reference);
        Assert.Equal(1m, normal.RelativeVolume);
        futures[^1] = futures[^1] with { Volume = 0 };
        var quiet = SensexFutureConfirmationPolicy.Evaluate(bars, futures);
        var fallback = SensexLevelEntryPolicy.Context(bars, quiet, 1010m, 1000m);
        Assert.Equal(bars.Average(b => (b.High + b.Low + b.Close) / 3m), fallback.Reference);
        Assert.Equal(0m, fallback.RelativeVolume);
        Assert.Equal(0m, fallback.Vwap);
        Assert.Contains(fallback.State.Evidence, e => e.Contains("NoRecentParticipation", StringComparison.Ordinal));
        Assert.DoesNotContain(fallback.State.Evidence, e => e.Contains("VWAP", StringComparison.Ordinal));
        var selection = SensexLevelEntryPolicy.Select(bars, 60, false, fallback.State.Confidence,
            _ => new(true, "Ready", []));
        Assert.Equal(Select(bars).Opportunity, selection.Opportunity);
        Assert.Equal(call ? Direction.Buy : Direction.Sell, selection.Candidate.Direction);
        var plan = ProfessionalTradeFramework.Assess(new("sensex", ProfessionalTradeRegime.Directional,
            .90m, fallback.RelativeVolume, 2m, .1m, 500, 500, 5, null, null, 1.5m, false, 0, true));
        Assert.Equal(ProfessionalSetupTier.Standard, plan.Tier);
        Assert.False(plan.PermitWinnerAddOn);
    }

    [Fact]
    public void AWickWithoutAFailedCloseOrABounceWithoutARetestDoesNotQualify()
    {
        var bars = Example(true, true, 60);
        Assert.Null(Select([.. bars[..^3], bars[^3] with { Close = 1001m }, .. bars[^2..]]).Opportunity);
        Assert.Null(Select([.. bars[..^1], bars[^1] with { Open = 1003m, Low = 1003m }]).Opportunity);
        var pullback = Example(false, true, 60);
        Assert.Null(Select([.. pullback[..^2], pullback[^2] with { Close = 1019.9m }, pullback[^1]]).Opportunity);
    }

    private static SensexEntrySelection Select(StrategyPriceBar[] bars, int interval = 60) =>
        SensexLevelEntryPolicy.Select(bars, interval, false, .74m, _ => new(true, "Ready", []));

    private static StrategyPriceBar[] Example(bool reversal, bool call, int interval)
    {
        (decimal O, decimal H, decimal L, decimal C)[] source = reversal
            ? [
                .. Enumerable.Repeat((1004m, 1010m, 1000m, 1007m), 12),
                (1007m, 1008m, 997m, 998m), (998m, 1004m, 997m, 1002m), (1002m, 1005m, 1000m, 1004m)
            ]
            : [
                .. Enumerable.Repeat((1004m, 1010m, 1000m, 1007m), 7),
                .. Enumerable.Repeat((1014m, 1020m, 1010m, 1017m), 4),
                (1017m, 1029m, 1016m, 1027m), (1027m, 1029m, 1023m, 1024m),
                (1024m, 1024m, 1019.8m, 1021m), (1021m, 1026m, 1021m, 1025m)
            ];
        return source.Select((b, i) =>
        {
            var at = Start.AddSeconds(i * interval);
            return call ? new StrategyPriceBar(at, b.O, b.H, b.L, b.C) :
                new StrategyPriceBar(at, 2000m - b.O, 2000m - b.L, 2000m - b.H, 2000m - b.C);
        }).ToArray();
    }
}
