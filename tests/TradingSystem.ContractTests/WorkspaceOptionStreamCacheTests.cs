using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class WorkspaceOptionStreamCacheTests
{
    [Theory]
    [InlineData("nifty", "NSE", 26000)]
    [InlineData("sensex", "BSE", 83000)]
    public void DisplayPairNeedsTwoSynchronousFreshLegsAndCannotDisplaceAHeldContract(
        string market, string exchange, int strike)
    {
        var now = new DateTimeOffset(2026,12,24,5,0,0,TimeSpan.Zero);
        var ce = new WorkspacePremiumDisplay.Leg(exchange + "_FO|1", new(exchange,"FNO", market + "CE"));
        var pe = new WorkspacePremiumDisplay.Leg(exchange + "_FO|2", new(exchange,"FNO", market + "PE"));
        var selection = new WorkspacePremiumDisplay.Selection(new(new DateOnly(2026,12,29), strike, ce, pe),
            new(market, strike, "Groww", now, now));
        var stream = new WorkspaceOptionStreamCache();
        var active = new List<(string, GrowwQuoteRequest)> { (pe.Key, ce.Request) };
        Assert.False(selection.Include(active));
        Assert.Single(active);
        active[0] = (ce.Key, ce.Request);
        Assert.True(selection.Include(active));
        stream.SetActive(market, active);
        Assert.Equal(2, stream.Active().Count);
        stream.Observe(ce.Request,110,now,now);
        Assert.Null(selection.Sample(stream,now));
        stream.Observe(pe.Request,120,now.AddSeconds(-3),now);
        Assert.Null(selection.Sample(stream,now));
        stream.Observe(pe.Request,118,now,now);
        Assert.Equal(118,selection.Sample(stream,now)!.Put);
        Assert.Null(selection.Sample(stream,now.AddSeconds(5)));
        stream.SetActive(market, [(ce.Key,ce.Request)]);
        Assert.Null(selection.Sample(stream,now));
        Assert.Equal(110,stream.Read(ce.Request,now,now)!.Price);
    }

    [Theory]
    [InlineData("nifty", "NSE", "NIFTYCE")]
    [InlineData("sensex", "BSE", "SENSEXCE")]
    public void TokenRotationDropsThePreviousMarkEvenWhenTheDisplaySymbolHasNotChanged(
        string market, string exchange, string symbol)
    {
        var now = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
        var cache = new WorkspaceOptionStreamCache();
        var request = new GrowwQuoteRequest(exchange, "FNO", symbol);
        var first = exchange + "_FO|123";
        var second = exchange + "_FO|456";
        cache.SetActive(market, [(first, request)]);
        cache.Observe(request, 100, now, now);
        cache.SetActive(market, [(second, request)]);
        Assert.Null(cache.ForDisplay(request, now, now));
        cache.Observe(request, 99, now, now, first);
        Assert.Null(cache.ForDisplay(request, now, now));
        cache.Observe(request, 110, now, now, second);
        var snapshot = cache.Active();
        cache.SetActive(market, [(second, request)]);
        Assert.Same(snapshot, cache.Active());
        Assert.Equal(110m, cache.Read(request, now, now)!.Price);
        cache.SetActive(market, [(first, request), (second, request)]);
        Assert.Empty(cache.Active());
        cache.SetActive(market, [(second, request)]);
        Assert.Null(cache.Read(request, now, now));
    }

    [Theory]
    [InlineData("nifty", "NSE", "NIFTY26DEC26000CE", "123")]
    [InlineData("sensex", "BSE", "SENSEX26DEC84000CE", "789")]
    public void LiveMarksRequireTheExactActiveContractAndOriginalFreshTradeClock(string market, string exchange, string symbol, string token)
    {
        var now = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
        var cache = new WorkspaceOptionStreamCache();
        var request = new GrowwQuoteRequest(exchange, "FNO", symbol);
        cache.SetActive(market, [(exchange + "_FO|" + token, request)]);
        cache.Observe(request, 100m, now, now.AddMilliseconds(100));
        Assert.Equal(100m, cache.Read(request, now.AddSeconds(1), now.AddSeconds(-1))!.Price);
        Assert.Null(cache.Read(request with { TradingSymbol = symbol + "OTHER" }, now.AddSeconds(1), now.AddSeconds(-1)));
        Assert.Null(cache.Read(request, now.AddSeconds(5), now.AddSeconds(-1)));
        Assert.Equal(now, cache.ForDisplay(request, now.AddSeconds(5), now.AddSeconds(-1))!.Source);
        Assert.Null(cache.Read(request, now.AddSeconds(1), now.AddMilliseconds(1)));
        cache.Observe(request, 120m, now.AddSeconds(-10), now.AddSeconds(1));
        Assert.Equal(100m, cache.Read(request, now.AddSeconds(1), now.AddSeconds(-1))!.Price);
        cache.SetActive(market, []);
        Assert.Null(cache.Read(request, now.AddSeconds(1), now.AddSeconds(-1)));
    }

    [Fact]
    public void MarketsAreIndependentAndAmbiguousContractsAreNotSubscribed()
    {
        var cache = new WorkspaceOptionStreamCache();
        var nifty = new GrowwQuoteRequest("NSE", "FNO", "NIFTYCE");
        var sensex = new GrowwQuoteRequest("BSE", "FNO", "SENSEXCE");
        cache.SetActive("nifty", [("NSE_FO|1", nifty)]);
        cache.SetActive("sensex", [("BSE_FO|3", sensex), ("NSE_FO|2", new GrowwQuoteRequest("NSE", "FNO", "NIFTYPE"))]);
        Assert.Equal(3, cache.Active().Count);
        cache.SetActive("nifty", []);
        Assert.Equal(2, cache.Active().Count);
        cache.SetActive("nifty", [("NSE_FO|2", nifty)]);
        Assert.False(cache.Active().ContainsKey("NSE_FO|2"));
        Assert.True(cache.Active().ContainsKey("BSE_FO|3"));
    }

    [Theory]
    [InlineData("nifty", "NSE", "NIFTYCE")]
    [InlineData("sensex", "BSE", "SENSEXCE")]
    public void FreshStreamReachesValuationAndExpiredStreamNeverBecomesAFakePrice(string market, string exchange, string symbol)
    {
        var now = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
        var request = new GrowwQuoteRequest(exchange, "FNO", symbol);
        var stream = new WorkspaceOptionStreamCache(); var books = new ProtectionQuoteCache();
        stream.SetActive(market, [(exchange + "_FO|123", request)]);
        stream.Observe(request, 100m, now, now);
        var fresh = WorkspaceValuationReader.SelectDisplayQuote(request, now.AddSeconds(-1), now.AddSeconds(1), books, stream);
        Assert.Equal(100m, fresh.Price); Assert.Equal("Fresh", fresh.Quote.Status);
        Assert.Equal("Upstox stream", fresh.Quote.Provider);
        var stale = WorkspaceValuationReader.SelectDisplayQuote(request, now.AddSeconds(-1), now.AddSeconds(5), books, stream);
        Assert.Null(stale.Price); Assert.Equal("Stale", stale.Quote.Status); Assert.Equal(now, stale.Quote.SourceAtUtc);
        Assert.False(books.TryGet(request, now.AddSeconds(1), out _));
    }

    [Fact]
    public void PollingBookStillWorksWhenStreamStopsAndOldPacketsCannotOverwriteIt()
    {
        var now = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
        var request = new GrowwQuoteRequest("NSE", "FNO", "NIFTYCE");
        var stream = new WorkspaceOptionStreamCache(); var books = new ProtectionQuoteCache();
        stream.SetActive("nifty", [("NSE_FO|123", request)]);
        stream.Observe(request, 100m, now, now);
        var at = now.AddSeconds(5);
        var book = new GrowwQuote(110m, at.ToUnixTimeMilliseconds(), 109m, 10, 111m, 10, null, null, null) { Source = "Groww" };
        books.Observe(new(Guid.NewGuid(), at, request, book));
        var result = WorkspaceValuationReader.SelectDisplayQuote(request, now.AddSeconds(-1), at, books, stream);
        Assert.Equal(110m, result.Price); Assert.Equal("Groww", result.Quote.Provider);
        stream.Observe(request, 99m, now, at);
        result = WorkspaceValuationReader.SelectDisplayQuote(request, now.AddSeconds(-1), at, books, stream);
        Assert.Equal(110m, result.Price); Assert.Equal("Groww", result.Quote.Provider);
    }
}
