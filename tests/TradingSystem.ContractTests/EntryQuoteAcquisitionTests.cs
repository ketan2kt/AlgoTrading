using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

// These assertions measure actual wall time. Run outside other test collections
// so unrelated cold builds of model inputs cannot starve the book callback.
// The stalled gateway and competing feed tasks still race in every test.
[CollectionDefinition(nameof(FeedDeadlineCollection), DisableParallelization = true)]
public sealed class FeedDeadlineCollection { }

[Collection(nameof(FeedDeadlineCollection))]
public sealed class EntryQuoteAcquisitionTests
{
    [Theory]
    [InlineData("NSE", "NIFTY26DEC25750PE", "Groww")]
    [InlineData("NSE", "NIFTY26DEC25750CE", "Upstox")]
    [InlineData("BSE", "SENSEX26DEC84000CE", "Groww")]
    [InlineData("BSE", "SENSEX26DEC84000PE", "Upstox")]
    public async Task LiveRecheckRacesSlowReadOnlyWithANewExactBook(string exchange, string symbol, string source)
    {
        var clock = new Clock();
        var cache = new ProtectionQuoteCache();
        var contract = new GrowwQuoteRequest(exchange, "FNO", symbol);
        var old = Quote(clock.Now) with { Source = source };
        cache.ObserveBrokerBook(contract, old, clock.Now);
        var blocked = new TaskCompletionSource<GrowwQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken readToken = default;
        var read = EntryQuoteAcquisition.ReadLiveAsync((_, ct) => { readToken = ct; return blocked.Task; },
            cache, contract, clock, default);
        clock.Now = clock.Now.AddMilliseconds(120);
        cache.ObserveBrokerBook(contract, old, clock.Now);
        var book = Quote(clock.Now) with { Source = source };
        cache.ObserveBrokerBook(new(exchange, "FNO", symbol + "X"), book, clock.Now);
        Assert.False(read.IsCompleted);
        cache.ObserveBrokerBook(contract, book, clock.Now);
        var receipt = await read.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Same(book, receipt.Quote);
        Assert.Equal(clock.Now, receipt.ReceivedAtUtc);
        Assert.True(readToken.IsCancellationRequested);
        blocked.SetResult(old);
    }

    [Fact]
    public async Task NonCooperativeGatewayCannotHoldAnExpiredRequestWithoutCache()
    {
        var blocked = new TaskCompletionSource<GrowwQuote>();
        var error = await Assert.ThrowsAsync<TimeoutException>(() => EntryQuoteAcquisition.ReadAsync((_, _) => blocked.Task,
            null, new("BSE", "FNO", "SENSEXCE"), TimeProvider.System, TimeSpan.FromMilliseconds(30), null, default)
            .WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("freshness budget", error.Message);
        blocked.SetResult(Quote(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public async Task NiftyHeldQuoteDoesNotWaitForStalledGatewayOrRevivePreEntryBook(string provider)
    {
        var clock = new Clock();
        var cache = new ProtectionQuoteCache();
        var request = new GrowwQuoteRequest("NSE", "FNO", "NIFTY26DEC25750PE");
        var entry = clock.Now;
        var before = Quote(entry.AddSeconds(-1)) with { Source = provider };
        cache.ObserveBrokerBook(request, before, entry);
        var blocked = new TaskCompletionSource<GrowwQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken pending = default;
        var read = EntryQuoteAcquisition.ReadHeldAsync((_, token) =>
        {
            calls++;
            pending = token;
            return blocked.Task;
        }, cache, request, clock, entry, default);
        clock.Now = entry.AddMilliseconds(125);
        var fresh = Quote(clock.Now) with { Source = provider };
        cache.ObserveBrokerBook(new("NSE", "FNO", "NIFTY26DEC25750CE"), fresh, clock.Now);
        cache.ObserveBrokerBook(request, before, clock.Now);
        cache.ObserveBrokerBook(request, fresh with { BidQuantity = 0 }, clock.Now);
        Assert.False(read.IsCompleted);
        clock.Now = entry.AddMilliseconds(225);
        var valid = Quote(clock.Now) with { Source = provider };
        cache.ObserveBrokerBook(request, valid, clock.Now);
        Assert.Same(valid, await read.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(pending.IsCancellationRequested);
        Assert.Equal(1, calls);
        blocked.SetException(new TimeoutException());
        Assert.Same(valid, await EntryQuoteAcquisition.ReadHeldAsync((_, _) =>
            throw new InvalidOperationException(), cache, request, clock, entry, default));
    }

    [Fact]
    public async Task NiftyHeldQuoteIgnoresLateReturnAndRecoversNextCycle()
    {
        var clock = new Clock();
        var cache = new ProtectionQuoteCache();
        var request = new GrowwQuoteRequest("NSE", "FNO", "NIFTY26DEC25750PE");
        var opened = clock.Now;
        await Assert.ThrowsAsync<TimeoutException>(() => EntryQuoteAcquisition.ReadHeldAsync((_, _) =>
        {
            clock.Now = opened.AddSeconds(13.088);
            return Task.FromResult(Quote(clock.Now));
        }, cache, request, clock, opened, default));
        var recovered = Quote(clock.Now);
        Assert.Same(recovered, await EntryQuoteAcquisition.ReadHeldAsync((_, _) =>
            Task.FromResult(recovered), cache, request, clock, opened, default));
    }

    [Fact]
    public async Task NiftyHeldBookWinsEvenIfRestFailsAtTheSameInstant()
    {
        var clock = new Clock();
        var cache = new ProtectionQuoteCache();
        var request = new GrowwQuoteRequest("NSE", "FNO", "NIFTY26DEC25750PE");
        var valid = Quote(clock.Now) with { Source = "Upstox" };
        var quote = await EntryQuoteAcquisition.ReadHeldAsync((contract, _) =>
        {
            cache.ObserveBrokerBook(contract, valid, clock.Now);
            return Task.FromException<GrowwQuote>(new TimeoutException());
        }, cache, request, clock, clock.Now, default);
        Assert.Same(valid, quote);
    }

    [Fact]
    public async Task NiftyHeldQuoteBudgetEndsEvenWhenTheGatewayNeverReturns()
    {
        var stalled = new TaskCompletionSource<GrowwQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken provider = default;
        var read = EntryQuoteAcquisition.ReadHeldAsync((_, ct) =>
        {
            provider = ct;
            return stalled.Task;
        }, new ProtectionQuoteCache(), new("NSE", "FNO", "NIFTY26DEC25750PE"),
            TimeProvider.System, DateTimeOffset.UtcNow, default);
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(8))));
        await Assert.ThrowsAsync<TimeoutException>(() => read);
        Assert.True(provider.IsCancellationRequested);
        stalled.SetCanceled();
    }

    [Fact]
    public async Task NiftyHeldQuoteCancelsEvenWhenProviderIgnoresShutdown()
    {
        using var shutdown = new CancellationTokenSource();
        var stalled = new TaskCompletionSource<GrowwQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = EntryQuoteAcquisition.ReadHeldAsync((_, _) => stalled.Task, new ProtectionQuoteCache(),
            new("NSE","FNO","NIFTY26DEC25750PE"), TimeProvider.System, DateTimeOffset.UtcNow, shutdown.Token);
        shutdown.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=> read.WaitAsync(TimeSpan.FromSeconds(1)));
        stalled.SetCanceled();
    }

    [Theory]
    [InlineData("NSE","NIFTY26DEC26000PE","Groww")]
    [InlineData("NSE","BANKNIFTY26DEC63200CE","Upstox")]
    [InlineData("BSE","SENSEX26DEC84000PE","Groww")]
    public async Task FreshMatchingReceiptUnblocksStalledReadWithoutAnotherRequest(string exchange,string symbol,string source)
    {
        var clock = new Clock();
        var cache = new ProtectionQuoteCache();
        var request = new GrowwQuoteRequest(exchange, "FNO", symbol);
        var stalled = new TaskCompletionSource<GrowwQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken fetchToken = default;
        var read = EntryQuoteAcquisition.ReadAsync((_, token) =>
        {
            calls++;
            fetchToken = token;
            return stalled.Task;
        },cache,request,clock,TimeSpan.FromSeconds(5),clock.Now.AddSeconds(4),default,source);
        var fresh = Quote(clock.Now) with { Source = source };
        cache.ObserveBrokerBook(request, fresh with { Source = source == "Groww" ? "Upstox" : "Groww" }, clock.Now);
        cache.ObserveBrokerBook(new(exchange, "FNO", "OTHER"), fresh, clock.Now);
        cache.ObserveBrokerBook(request, Quote(clock.Now.AddSeconds(-33)) with {Source=source}, clock.Now.AddSeconds(-5));
        Assert.False(read.IsCompleted);
        cache.ObserveBrokerBook(request, fresh, clock.Now);
        var result = await read.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.CacheHit);
        Assert.Equal(source,result.Quote.Source);
        Assert.Equal(clock.Now,result.ReceivedAtUtc);
        Assert.Equal(1,calls);
        Assert.True(fetchToken.IsCancellationRequested);
        stalled.SetResult(fresh);
    }

    [Fact]
    public async Task LateStreamCannotReopenAnExpiredOpportunity()
    {
        var clock = new Clock();
        var cache = new ProtectionQuoteCache();
        var request = new GrowwQuoteRequest("NSE","FNO","NIFTY26DEC26000PE");
        var read = EntryQuoteAcquisition.ReadAsync(async (_,token) =>
        {
            await Task.Delay(Timeout.Infinite,token);
            return Quote(clock.Now);
        },cache,request,clock,TimeSpan.FromSeconds(5),clock.Now.AddSeconds(1),default,"Groww");
        clock.Now = clock.Now.AddSeconds(2);
        cache.ObserveBrokerBook(request, Quote(clock.Now),clock.Now);
        await Assert.ThrowsAsync<TimeoutException>(() => read.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(read.IsFaulted);
    }

    [Theory]
    [InlineData("Groww", "Upstox")]
    [InlineData("Upstox", "Groww")]
    public async Task CachedOtherProviderCannotChangeTheAdmittedEntrySource(string expected, string other)
    {
        var clock = new Clock();
        var request = new GrowwQuoteRequest("NSE", "FNO", "BANKNIFTY26DEC63200CE");
        var cache = new ProtectionQuoteCache();
        cache.Observe(new(Guid.NewGuid(), clock.Now, request, Quote(clock.Now) with { Source = other }));
        var fetched = Quote(clock.Now) with { Source = expected };
        var calls = 0;
        var result = await EntryQuoteAcquisition.ReadAsync((_, _) =>
        {
            calls++;
            return Task.FromResult(fetched);
        }, cache, request, clock, TimeSpan.FromSeconds(5), null, default, expected);
        Assert.Equal(1, calls);
        Assert.False(result.CacheHit);
        Assert.Equal(expected, result.Quote.Source);
    }

    [Theory]
    [InlineData("NSE","NIFTY26DEC26000CE","Groww")]
    [InlineData("NSE","BANKNIFTY26DEC63200CE","Groww")]
    [InlineData("BSE","SENSEX26DEC84000CE","Groww")]
    [InlineData("NSE","NIFTY26DEC26000CE","Upstox")]
    [InlineData("NSE","BANKNIFTY26DEC63200CE","Upstox")]
    [InlineData("BSE","SENSEX26DEC84000CE","Upstox")]
    public async Task FreshExactBooksAvoidSlowReadsAndRetainOriginalReceipt(string exchange,string symbol,string provider)
    {
        var now=DateTimeOffset.UtcNow;
        var request=new GrowwQuoteRequest(exchange,"FNO",symbol);
        var original=now.AddSeconds(-3);
        var quote=Quote(original) with {Source=provider};
        var cache=new ProtectionQuoteCache();
        cache.Observe(new(Guid.NewGuid(),original,request,quote));
        var calls=0;
        var result=await EntryQuoteAcquisition.ReadAsync((_,_)=>
        {
            calls++;
            throw new InvalidOperationException("A fresh captured book must not await a broker read.");
        },cache,request,TimeProvider.System,TimeSpan.FromSeconds(5),now.AddMinutes(1),default);
        Assert.Equal(0,calls);
        Assert.True(result.CacheHit);
        Assert.Same(quote,result.Quote);
        Assert.Equal(original,result.ReceivedAtUtc);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task StaleInvalidOrWrongContractBooksUseTheNormalGateway(int failure)
    {
        var now=DateTimeOffset.UtcNow;
        var request=new GrowwQuoteRequest("NSE","FNO","BANKNIFTY26DEC63200CE");
        var cache=new ProtectionQuoteCache();
        var received=failure==0?now.AddSeconds(-5):now;
        cache.Observe(new(Guid.NewGuid(),received,
            failure==1?request with {TradingSymbol="BANKNIFTY26DEC63200PE"}:request,
            Quote(received) with {BidQuantity=failure==2?0:150,
                LastTradeTimeEpochMilliseconds=(failure==3?now.AddMinutes(1):received).ToUnixTimeMilliseconds()}));
        var calls=0;var returned=Quote(now);
        var result=await EntryQuoteAcquisition.ReadAsync((r,_)=>
        {
            Assert.Equal(request,r);calls++;return Task.FromResult(returned);
        },cache,request,TimeProvider.System,TimeSpan.FromSeconds(5),null,default);
        Assert.Equal(1,calls);
        Assert.False(result.CacheHit);
        Assert.Same(returned,result.Quote);
        Assert.True(result.ReceivedAtUtc>=now);
    }

    [Fact]
    public async Task SlowGatewayIsCancelledWithinTheEntryBudget()
    {
        var cancelled=false;
        await Assert.ThrowsAsync<TimeoutException>(()=>EntryQuoteAcquisition.ReadAsync(async (_,token)=>
        {
            try {await Task.Delay(Timeout.Infinite,token);}
            catch(OperationCanceledException){cancelled=token.IsCancellationRequested;throw;}
            return Quote(DateTimeOffset.UtcNow);
        },null,new("NSE","FNO","BANKNIFTY26DEC63200CE"),TimeProvider.System,
            TimeSpan.FromMilliseconds(30),null,default));
        Assert.True(cancelled);
    }

    [Fact]
    public async Task AProviderReturningAfterItsCancelledBudgetCannotReviveTheEntry()
    {
        await Assert.ThrowsAsync<TimeoutException>(()=>EntryQuoteAcquisition.ReadAsync(async (_,_)=>
        {
            await Task.Delay(60,CancellationToken.None);return Quote(DateTimeOffset.UtcNow);
        },null,new("NSE","FNO","BANKNIFTY26DEC63200CE"),TimeProvider.System,
            TimeSpan.FromMilliseconds(10),null,default));
    }

    [Fact]
    public async Task WallClockDeadlineStillAppliesWhenATimerCallbackIsDelayed()
    {
        var clock=new Clock();
        await Assert.ThrowsAsync<TimeoutException>(()=>EntryQuoteAcquisition.ReadAsync((_,_)=>
        {
            clock.Now=clock.Now.AddSeconds(6);
            return Task.FromResult(Quote(clock.Now));
        },null,new("NSE","FNO","BANKNIFTY26DEC63200CE"),clock,TimeSpan.FromSeconds(5),null,default));
    }

    [Fact]
    public async Task ExpiredOpportunityAndCallerCancellationNeverFetchOrUseAQuote()
    {
        Task<GrowwQuote> Fetch(GrowwQuoteRequest _,CancellationToken token)=>
            throw new InvalidOperationException("The request must end before fetching.");
        var request=new GrowwQuoteRequest("NSE","FNO","BANKNIFTY26DEC63200CE");
        await Assert.ThrowsAsync<TimeoutException>(()=>EntryQuoteAcquisition.ReadAsync(Fetch,null,request,
            TimeProvider.System,TimeSpan.FromSeconds(5),DateTimeOffset.UtcNow.AddSeconds(-1),default));
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>EntryQuoteAcquisition.ReadAsync(Fetch,null,request,
            TimeProvider.System,TimeSpan.FromSeconds(5),null,cancelled.Token));
    }

    private static GrowwQuote Quote(DateTimeOffset at)=>
        new(100,at.ToUnixTimeMilliseconds(),99,150,101,150,null,null,null);

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now=new(2026,12,7,4,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Now;
    }
}
