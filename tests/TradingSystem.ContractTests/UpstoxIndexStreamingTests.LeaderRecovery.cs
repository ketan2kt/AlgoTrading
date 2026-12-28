using System.Text.Json;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData("nifty", "EntryStage:NoSignal", 60)]
    [InlineData("sensex", "NoSignal", 0)]
    public void RestartOnlyResumesAnExactTerminalReceipt(string market, string terminal, int stampOffset)
    {
        var instrument = Guid.NewGuid();
        var start = At.AddMinutes(-1);
        var stamp = start.AddSeconds(stampOffset);
        MarketStrategyAudit Row(string code, Guid id, DateTimeOffset at, string result) =>
            new(Guid.NewGuid(), code, id, at, result, 0, "[]");
        var rows = new List<MarketStrategyAudit>
        {
            Row(market, instrument, stamp.AddMinutes(-1), terminal),
            Row(market, instrument, stamp.AddMinutes(1), terminal),
            Row(market, Guid.NewGuid(), stamp, terminal),
            Row(market == "nifty" ? "sensex" : "nifty", instrument, stamp, terminal),
            Row(market, instrument, stamp, "DecisionSnapshot:v2"),
            Row(market, instrument, stamp, "DataIncomplete"),
            Row(market, instrument, stamp, "EntryStage:Candidate")
        };
        var query = CompletedEntryMinute.NoSignal(rows.AsQueryable(), market, instrument, start);
        Assert.Empty(query);
        rows.Add(Row(market, instrument, stamp, terminal));
        Assert.Same(rows[^1], Assert.Single(query));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(13)]
    [InlineData(48)]
    public void RestartCanRecoverOnlyTheExactCompletedStockMinute(int seconds)
    {
        var clock = new Clock { Now = At.AddSeconds(seconds) };
        var cache = new PeerTurnVolumeCache(clock);
        var start = At.AddMinutes(-1);
        var key = PeerTurnVolumeCache.Keys[0];
        Assert.Null(cache.RequestMissing(At));
        var repair = cache.RequestMissing(At, finalOnly: true)!;
        var row = LeaderResponse(key, start.ToUnixTimeMilliseconds(), At.AddMilliseconds(-10).ToUnixTimeMilliseconds(), At);
        void Supply(bool quotes, JsonElement data) =>
            UpstoxPaperDataClient.SupplyLeaders(cache, repair, data, quotes, clock.Now);
        Supply(true, row);
        Supply(false, LeaderResponse(key, At.ToUnixTimeMilliseconds(), 0, At));
        Assert.Equal(0, cache.Closes(start, 1)["hdfcbank"][0]);
        Supply(false, row);
        Assert.Equal(202, cache.Closes(start, 1)["hdfcbank"][0]);
        cache.ResetPrints();
        Supply(false, row);
        Assert.Equal(0, cache.Closes(start, 1)["hdfcbank"][0]);
        clock.Now = At.AddMinutes(1);
        Assert.Null(cache.RequestMissing(At, finalOnly: true));
    }

    private static JsonElement LeaderResponse(string key, long minute, long stamp, DateTimeOffset published,
        decimal price = 202) => JsonSerializer.SerializeToElement(new { status = "success", data = new {
            leader = new { instrument_token = key, last_trade_time = stamp.ToString(System.Globalization.CultureInfo.InvariantCulture),
                timestamp = published.ToString("O",System.Globalization.CultureInfo.InvariantCulture), last_price = price,
                volume = 244, prev_ohlc = new { ts = minute, open = 200, high = 205, low = 199, close = price, volume = 25 } }
        }});

    [Theory]
    [InlineData(true,1605)]
    [InlineData(false,1604)]
    public async Task LastConstituentCanWakeOnExistingOptionBatch(bool quote, int delayed)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var cache = new PeerTurnVolumeCache(clock);
        var start = At.AddMinutes(-1);
        var key = PeerTurnVolumeCache.Keys[^1];
        foreach (var stock in PeerTurnVolumeCache.Keys.SkipLast(1))
            cache.Print(stock,At.AddMilliseconds(-150),100,At);
        var wake = cache.MissingCloses(start)!;
        var request = cache.RequestMissing(At)!;
        Assert.Equal(key,Assert.Single(request.Missing));
        HashSet<string> options = ["BSE_FO|821451"];
        var query = Uri.UnescapeDataString(UpstoxPaperDataClient.WithLeaders(options,request));
        Assert.Equal($"BSE_FO|821451,{key}",query);
        var row = LeaderResponse(key,start.ToUnixTimeMilliseconds(),At.AddMilliseconds(-125).ToUnixTimeMilliseconds(),At);
        clock.Now = At.AddMilliseconds(381);
        UpstoxPaperDataClient.SupplyLeaders(cache,request,row,quote,clock.Now);
        Assert.Empty(UpstoxPaperDataClient.ParseOptionCloses(row,options,At));
        Assert.Empty(UpstoxPaperDataClient.ParseStamps(row,options,At,clock.Now));
        await wake.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Null(cache.MissingCloses(start));
        Assert.Null(cache.RequestMissing(At));
        Assert.Equal(202,cache.Closes(start,1)["bhartiartl"][0]);
        // Actual published candle wins. Equity fallback never wrote Nifty volume.
        clock.Now = At.AddMilliseconds(delayed);
        Assert.True(cache.Observe(key,start,654,clock.Now,203));
        Assert.Equal(203,cache.Closes(start,1)["bhartiartl"][0]);
        Assert.False(cache.Observe(key,start,655,clock.Now,203));
        UpstoxPaperDataClient.SupplyLeaders(cache,request,row,quote,clock.Now);
        Assert.Equal(0,cache.Closes(start,1)["bhartiartl"][0]);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("stale")]
    [InlineData("other")]
    [InlineData("late")]
    [InlineData("future")]
    [InlineData("conflict")]
    public void InvalidLeaderNeverFillsTheGap(string fault)
    {
        var clock = new Clock { Now = At.AddMilliseconds(55) };
        var cache = new PeerTurnVolumeCache(clock);
        var key = PeerTurnVolumeCache.Keys[0];
        var request = cache.RequestMissing(At)!;
        var open = At.AddMinutes(-1);
        var epoch = open.ToUnixTimeMilliseconds();
        var row = LeaderResponse(fault=="other" ? "NSE_EQ|unknown" : key,
            fault=="stale" ? epoch-60000 : epoch, fault=="future" ? epoch+60000 : epoch+59000, At);
        if (fault=="reset") cache.ResetPrints();
        if (fault=="late") clock.Now = At.AddSeconds(1);
        if (fault=="conflict") Assert.True(cache.Observe(key,open,555,At,111));
        if (fault=="conflict") Assert.False(cache.Observe(key,open,556,At,111));
        UpstoxPaperDataClient.SupplyLeaders(cache,request,row,fault=="future",clock.Now);
        Assert.Equal(0,cache.Closes(open,1)["hdfcbank"][0]);
    }
}
