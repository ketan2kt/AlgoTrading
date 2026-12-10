using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class ProtectionQuoteCacheTests
{
    [Theory]
    [InlineData("nifty", "NSE", "NIFTY26DEC26000CE")]
    [InlineData("bank-nifty", "NSE", "BANKNIFTY26DEC63200PE")]
    [InlineData("sensex", "BSE", "SENSEX26DEC84000CE")]
    public void ProtectionWorksWithLiveBooksAloneAndInterestExpires(string market, string exchange, string symbol)
    {
        var cache = new ProtectionQuoteCache();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1796356880000);
        var request = new GrowwQuoteRequest(exchange, "FNO", symbol);
        Assert.Empty(cache.Held(market, at));
        cache.WatchHeld(market, request, at);
        Assert.Equal(request, Assert.Single(cache.Held(market, at)));
        Assert.Empty(cache.Held("other", at));
        foreach (var source in new[] { "Groww", "Upstox" })
        {
            var book = new GrowwQuote(100, at.ToUnixTimeMilliseconds(), 99, 100, 101, 100, null, null, null)
                { Source = source, ObservedAtUtc = at };
            ((IBrokerBookReceiptSink)cache).ObserveBrokerBook(request, book, at);
            Assert.True(cache.TryGetObservation(request, at, out var observation, requiredSource: source));
            Assert.Equal(at, observation.ReceivedAtUtc);
            Assert.False(cache.TryGetObservation(request, at.AddSeconds(5), out _, requiredSource: source));
        }
        Assert.Empty(cache.Held(market, at.AddSeconds(7)));
    }

    [Fact]
    public void BackupEnvelopeIsNotAnExecutableGrowwBookAndCashUsesTheBrokerClock()
    {
        var at = new DateTimeOffset(2026,12,9,7,56,39,TimeSpan.Zero);
        var cache = new ProtectionQuoteCache();
        var cash = new GrowwQuoteRequest("BSE", "CASH", "SENSEX");
        var spot = new GrowwQuote(84450.69m, null, null, null, null, null, null, null, null);
        void Index(decimal price, DateTimeOffset source, DateTimeOffset received) =>
            cache.Observe(new(Guid.NewGuid(), received, cash, spot with { LastPrice = price })
                { Source = HistoricalQuoteObservation.UpstoxSnapshot, BrokerObservedAtUtc = source });
        Index(84450.69m, at.AddMilliseconds(-100), at);
        Index(84470, at.AddSeconds(-1), at.AddMilliseconds(1));
        Index(84480, at.AddSeconds(2), at);
        Assert.Equal(84450.69m, cache.SensexSpot!.LastPrice);
        Assert.Equal(at.AddMilliseconds(-100), cache.SensexSpot.SourceAtUtc);
        Assert.False(cache.TryGet(cash, at, out _)); // never convert index LTP into executable depth
        var option = new GrowwQuoteRequest("NSE", "FNO", "NIFTY26DEC25900PE");
        cache.Observe(new(Guid.NewGuid(), at, option, new(178m, at.ToUnixTimeMilliseconds(),
            177.95m, 650, 178m, 650, 1200, 3000, null)) {Source = HistoricalQuoteObservation.UpstoxSnapshot});
        Assert.False(cache.TryGetObservation(option, at, out _, requiredSource: "Groww"));
        Assert.True(cache.TryGetObservation(option, at, out var book, requiredSource: "Upstox"));
        Assert.Equal("Upstox", book.Quote.Source);
    }
    [Theory]
    [InlineData("NSE", "NIFTY26DEC26000CE")]
    [InlineData("NSE", "BANKNIFTY26DEC63200CE")]
    [InlineData("BSE", "SENSEX26DEC84000CE")]
    public void ProtectionOnlyUsesFreshExactContractBooksAndDoesNotPromoteFallbackReceipts(string exchange, string symbol)
    {
        var now = new DateTimeOffset(2026, 12, 4, 4, 33, 4, TimeSpan.Zero);
        var request = new GrowwQuoteRequest(exchange, "FNO", symbol);
        var cache = new ProtectionQuoteCache();
        var quote = new GrowwQuote(100, now.ToUnixTimeMilliseconds(), 99, 100, 101, 100, null, null, null) { Source = "Upstox" };
        void Observe(GrowwQuote q, DateTimeOffset received, string source = HistoricalQuoteObservation.UpstoxSnapshot) =>
            cache.Observe(new(Guid.NewGuid(), received, request, q) { Source = source });
        Observe(quote, now);
        Assert.True(cache.TryGet(request, now, out var found));
        Assert.Equal("Upstox", found.Source);
        Assert.False(cache.TryGet(request, now, out _, now.AddMilliseconds(1)));
        Assert.False(cache.TryGet(request with { TradingSymbol = symbol + "OTHER" }, now, out _));
        Assert.False(cache.TryGet(request with { Exchange = exchange == "NSE" ? "BSE" : "NSE" }, now, out _));
        Assert.False(cache.TryGet(request, now.AddSeconds(5), out _));
        Observe(quote with { BidQuantity = 0 }, now.AddMilliseconds(1));
        Assert.False(cache.TryGet(request, now.AddMilliseconds(1), out _));
        Observe(quote with { BidPrice = 102 }, now.AddMilliseconds(2));
        Assert.False(cache.TryGet(request, now.AddMilliseconds(2), out _));
        Observe(quote with { LastTradeTimeEpochMilliseconds = now.AddSeconds(40).ToUnixTimeMilliseconds() }, now.AddMilliseconds(3));
        Assert.False(cache.TryGet(request, now.AddMilliseconds(3), out _));
        Observe(quote, now.AddMilliseconds(4), HistoricalQuoteObservation.GrowwRestFallback);
        Assert.False(cache.TryGet(request, now.AddMilliseconds(4), out _));
        Observe(quote with { LastTradeTimeEpochMilliseconds = now.AddSeconds(-31).ToUnixTimeMilliseconds() }, now.AddMilliseconds(5));
        Assert.False(cache.TryGet(request, now.AddMilliseconds(5), out _));
    }

    [Fact]
    public void LaterReceiptCannotReplaceAnActuallyNewerMarketObservation()
    {
        var now = new DateTimeOffset(2026, 12, 4, 4, 33, 4, TimeSpan.Zero);
        var request = new GrowwQuoteRequest("NSE", "FNO", "BANKNIFTY26DEC63200CE");
        var cache = new ProtectionQuoteCache();
        cache.Observe(new(Guid.NewGuid(), now.AddMilliseconds(-200), request,
            new(1400, now.AddMilliseconds(-300).ToUnixTimeMilliseconds(), 1399, 30, 1401, 30, null, null, null) { Source = "Upstox" }));
        cache.Observe(new(Guid.NewGuid(), now, request,
            new(1200, now.AddSeconds(-3).ToUnixTimeMilliseconds(), 1199, 30, 1201, 30, null, null, null) { Source = "Groww" }));
        Assert.True(cache.TryGet(request, now, out var quote));
        Assert.Equal(1400, quote.LastPrice);
        cache.Observe(new(Guid.NewGuid(), now.AddMilliseconds(100), request,
            new(1100, now.AddSeconds(-3).ToUnixTimeMilliseconds(), 1099, 30, 1101, 30, null, null, null) { Source = "Upstox" }));
        Assert.True(cache.TryGet(request, now.AddMilliseconds(100), out var monotone));
        Assert.Equal(1400, monotone.LastPrice);
    }
}
