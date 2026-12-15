using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class LocalEntryAcceptanceTests
{
    // Only completed price bars, no fills, results or future candles in the input.
    private static StrategyPriceBar[] Chart(string key, bool mirror)
    {
        using var file = typeof(LocalEntryAcceptanceTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.dec14-entry-acceptance.json")!;
        using var doc = JsonDocument.Parse(file);
        var sample = doc.RootElement.GetProperty(key);
        var start = sample.GetProperty("start").GetDateTimeOffset();
        return sample.GetProperty("ohlc").EnumerateArray().Select((row, i) =>
        {
            var p = row.EnumerateArray().Select(x => x.GetDecimal()).ToArray();
            return mirror
                ? new StrategyPriceBar(start.AddMinutes(i), 100000m-p[0], 100000m-p[2], 100000m-p[1], 100000m-p[3])
                : new StrategyPriceBar(start.AddMinutes(i), p[0], p[1], p[2], p[3]);
        }).ToArray();
    }


    private static EntryOpportunityChoice<string> Select(StrategyPriceBar[] bars, string market,
        string strategy, Direction direction)
    {
        var stop = direction == Direction.Buy ? bars.Min(b => b.Low) : bars.Max(b => b.High);
        return EntryOpportunityPolicy.Select(market, bars, 60,
            [new EntryOpportunityRoute<string>(strategy, direction, strategy, EntryOpportunityPolicy.Playbook(strategy),
                stop, ProfessionalExitPolicy.For(ProfessionalTradeRegime.Transition), false)],
            _ => new(true, "Ready", []));
    }

    [Theory]
    [InlineData("sensexSnapback", "sensex", "Sensex controlled early pullback", Direction.Sell)]
    [InlineData("sensexRebound", "sensex", "Sensex controlled early pullback", Direction.Buy)]
    [InlineData("niftyBreak", "nifty", "opening-range-breakout", Direction.Sell)]
    [InlineData("niftyBreak", "nifty", "exploration-opening-range-breakout", Direction.Sell)]
    [InlineData("niftyBreak", "nifty", "ema-pullback-continuation", Direction.Sell)]
    public void StalledEntryDefersButFreshClearanceStillQualifies(string key, string market,
        string strategy, Direction original)
    {
        foreach (var mirror in new[] { false, true })
        {
            var bars = Chart(key, mirror);
            var side = mirror ? (original == Direction.Buy ? Direction.Sell : Direction.Buy) : original;
            var result = Select(bars, market, strategy, side);
            Assert.Null(result.Opportunity);
            Assert.Contains(result.Reasons, r => r.Contains(market == "nifty" ? "stalling" : "opposing structure"));
            Assert.NotNull(Select(bars, market, "range-edge-rejection", side).Opportunity);
            Assert.NotNull(Select(bars.Where((_, i) => i != bars.Length - 5).ToArray(), market, strategy, side).Opportunity);
            var last = bars[^1];
            var close = side == Direction.Buy ? bars.Max(b => b.High) + 100m : bars.Min(b => b.Low) - 100m;
            bars[^1] = last with { Close = close, High = Math.Max(last.High, close), Low = Math.Min(last.Low, close) };
            Assert.NotNull(Select(bars, market, strategy, side).Opportunity);
        }
    }
}
