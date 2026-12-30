using System.Text.Json;
using TradingSystem.Infrastructure.MarketData;
using Xunit;

namespace TradingSystem.ContractTests;

public sealed class IndexCloseProofTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 30, 14, 24, 0, TimeSpan.FromMinutes(330));
    private const string Future = "NSE_FO|3456";
    private static object Quote(string id, int offset = -1, decimal volume = 100, decimal close = 115)
    {
        var bar = new { ts = End.AddMinutes(offset).ToUnixTimeMilliseconds(), open = 110, high = 120, low = 105, close, volume };
        return new { instrument_token = id, prev_ohlc = bar, live_ohlc = bar with { ts = End.AddMinutes(-1).ToUnixTimeMilliseconds() } };
    }

    private static JsonElement Response(params object[] bars) => JsonSerializer.SerializeToElement(
        new { status = "success", data = bars.Select((b, i) => (b, i))
            .ToDictionary(x => x.i.ToString(System.Globalization.CultureInfo.InvariantCulture), x => x.b) });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptOnlyAnExactClosedIndexMinute(bool sensex)
    {
        var key = sensex ? NiftyDecisionFeed.SensexKey : NiftyDecisionFeed.CashKey;
        var other = sensex ? NiftyDecisionFeed.CashKey : NiftyDecisionFeed.SensexKey;
        var bar = UpstoxPaperDataClient.ParseBoundaryPair(Response(Quote(key)), key, null, End)?.Cash;
        Assert.NotNull(bar);
        Assert.Equal(115m, bar.Close);
        Assert.Equal(0L, bar.Volume);
        Assert.Equal(End.AddMinutes(-1), GrowwHistoricalCandleImporter.ParseIndiaTimestamp(bar.SourceTimestamp));
        foreach (var bad in new[] { Response(Quote(other)), Response(Quote(key, 0)), Response(Quote(key, -2)),
            Response(Quote(key, close: 124)), Response(Quote(key), Quote(key)), Response(Quote(key, close: 0)) })
            Assert.Null(UpstoxPaperDataClient.ParseBoundaryPair(bad, key, null, End)?.Cash);
    }

    [Fact]
    public void FuturesProofIsExactAndIndependentOfCash()
    {
        var key = NiftyDecisionFeed.CashKey;
        var proof = UpstoxPaperDataClient.ParseBoundaryPair(Response(Quote(key), Quote(Future)), key, Future, End);
        Assert.Equal(100L, proof?.Future?.Volume);
        foreach (var bad in new[] { Quote(Future, volume: 0), Quote(Future, volume: 1.5m), Quote(Future, 0),
            Quote("NSE_FO|1111"), Quote("BSE_FO|3456") })
        {
            var pair = UpstoxPaperDataClient.ParseBoundaryPair(Response(Quote(key), bad), key, Future, End);
            Assert.NotNull(pair?.Cash);
            Assert.Null(pair.Future);
        }
        Assert.Null(UpstoxPaperDataClient.ParseBoundaryPair(Response(Quote(Future)), NiftyDecisionFeed.SensexKey, Future, End));
    }
}
