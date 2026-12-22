using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;
using TradingSystem.Application.Risk;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed class SwingAutomationPersistenceTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly int[] ExitQuantities = [40,20];
    [DockerFact]
    public async Task MiddayConfirmationSurvivesRestartWithoutReusingAClosedOrExpiredSetup()
    {
        await using var f = await Fixture.CreateAsync();
        f.Clock.Now = new(2026, 11, 30, 7, 1, 0, TimeSpan.Zero);
        var start = f.Clock.Now;
        foreach (var market in SwingOpportunityScanner.Markets)
        {
            f.Clock.Now = start;
            await f.SeedAsync(market, session: true);
            f.Data.Stale = true;
            await f.Worker.CycleAsync(market, default);
            var pending = await f.Worker.ReadAsync(market, default);
            Assert.Empty(pending.Positions);
            Assert.Equal(start.AddMinutes(-1), pending.State.Pending?.SessionClose);
            f.Data.Stale = false;
            using var restarted = f.NewWorker();
            await restarted.CycleAsync(market, default);
            var admitted = Assert.Single((await restarted.ReadAsync(market, default)).Positions);
            Assert.Equal("Active", admitted.Status);
            f.Data.Bid = 210; f.Data.Ask = 211;
            f.Clock.Now = start.AddSeconds(5);
            await restarted.CycleAsync(market, default);
            f.Data.Bid = 99; f.Data.Ask = 101;
            await f.Worker.CycleAsync(market, default);
            Assert.Equal("SwingTarget", Assert.Single((await f.Worker.ReadAsync(market, default)).Positions).Status);
        }
    }
    [DockerFact]
    public async Task AllMarketsReuseLotsPersistAcrossRestartAndExitWithoutTouchingIntraday()
    {
        await using var f=await Fixture.CreateAsync();
        foreach(var market in SwingOpportunityScanner.Markets) await f.SeedAsync(market);
        foreach(var market in SwingOpportunityScanner.Markets)
        {
            await f.Worker.CycleAsync(market,default);
            var first=await f.Worker.ReadAsync(market,default);var position=Assert.Single(first.Positions);
            Assert.Equal(market=="NIFTY"?130:80,position.Quantity);
            Assert.Equal("Active",position.Status);Assert.Equal(101m*1.005m,position.Entry);
            Assert.Equal("Swing", position.EntryConfidence?.Profile);
            await f.Worker.CycleAsync(market,default); // same signal cannot duplicate
            Assert.Single((await f.Worker.ReadAsync(market,default)).Positions);
        }
        var ledgers = await f.Worker.ReadAllAsync(default);
        Assert.Equal(SwingOpportunityScanner.Markets, ledgers.Select(v => v.State.Market));
        Assert.All(ledgers, v =>
        {
            var p = Assert.Single(v.Positions);
            Assert.Equal("Active", p.Status);
            Assert.Equal(60000m, p.Strike);
            Assert.Null(p.AverageExit);
            Assert.StartsWith(v.State.Market, p.Contract, StringComparison.Ordinal);
        });
        f.Kill.Active=true;f.Lots.Value=new(10,10);
        f.Clock.Now=f.Clock.Now.AddDays(1);f.Data.Bid=220;f.Data.Ask=221;
        using var restarted=f.NewWorker();
        foreach(var market in SwingOpportunityScanner.Markets)
        {
            await restarted.CycleAsync(market,default);
            var p=Assert.Single((await restarted.ReadAsync(market,default)).Positions);
            Assert.Equal("SwingTarget",p.Status);Assert.True(p.Costs>0);Assert.True(p.NetPnl>0);
            Assert.NotEqual(10*(market=="NIFTY"?65:20),p.Quantity);
        }
        await using var scope=f.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        Assert.Equal(2,await db.MarketPaperPositions.CountAsync(x=>x.Market.StartsWith("swing-")));
        Assert.Equal("Active",(await db.MarketPaperPositions.SingleAsync(x=>x.Market=="sensex")).Status);
        Assert.Equal(2,await db.MarketStrategyAudits.CountAsync(x=>x.Outcome=="SwingEntryAdmitted"));
        var intradayReport = await new EfPaperTradingReportReader(db, f.Clock).GetAsync(30, default);
        Assert.Empty(intradayReport.Trades); // swing outcomes stay in the separate swing book
    }

    [DockerFact]
    public async Task StaleQuotesAndKillSwitchPreventEntriesAndConcurrentCyclesCannotDuplicate()
    {
        await using var f=await Fixture.CreateAsync();await f.SeedAsync("SENSEX");
        f.Data.Stale=true;await f.Worker.CycleAsync("SENSEX",default);
        Assert.Empty((await f.Worker.ReadAsync("SENSEX",default)).Positions);
        f.Data.Stale=false;f.Kill.Active=true;await f.Worker.CycleAsync("SENSEX",default);
        Assert.Empty((await f.Worker.ReadAsync("SENSEX",default)).Positions);
        f.Kill.Active=false;using var second=f.NewWorker();
        await Task.WhenAll(f.Worker.CycleAsync("SENSEX",default),second.CycleAsync("SENSEX",default));
        Assert.Single((await f.Worker.ReadAsync("SENSEX",default)).Positions);
    }

    [DockerFact]
    public async Task SharedPremiumCapitalCeilingReducesOnlyWholeLotsAcrossBothSwingBooks()
    {
        await using var f=await Fixture.CreateAsync(16000);
        foreach(var market in new[]{"NIFTY","SENSEX"})
        { await f.SeedAsync(market);await f.Worker.CycleAsync(market,default); }
        var n=Assert.Single((await f.Worker.ReadAsync("NIFTY",default)).Positions);
        var s=Assert.Single((await f.Worker.ReadAsync("SENSEX",default)).Positions);
        Assert.Equal(20,s.Quantity);Assert.True(n.Quantity*n.Entry+s.Quantity*s.Entry<=16000);
    }

    [DockerFact]
    public async Task ThinTopBookSizesDownToAvailableWholeLotsForEveryMarket()
    {
        await using var f=await Fixture.CreateAsync();
        foreach(var market in SwingOpportunityScanner.Markets)
        {
            await f.SeedAsync(market);
            var lot=market=="NIFTY"?65:20;
            f.Data.BidDepthOverride=lot;
            f.Data.AskDepthOverride=lot*2L;
            await f.Worker.CycleAsync(market,default);
            var position=Assert.Single((await f.Worker.ReadAsync(market,default)).Positions);
            Assert.Equal(lot,position.Quantity);
            Assert.Equal("Active",position.Status);
            var configuredLots=market=="SENSEX"?4:2;
            Assert.Contains($"Sized to 1 of {configuredLots} configured lots",(await f.Worker.ReadAsync(market,default)).State.Detail);
            f.Data.BidDepthOverride=null;f.Data.AskDepthOverride=null;
        }
    }

    [DockerFact]
    public async Task LessThanOneWholeLotOnEitherBookSideKeepsSignalPending()
    {
        await using var f=await Fixture.CreateAsync();await f.SeedAsync("SENSEX");
        f.Data.BidDepthOverride=19;f.Data.AskDepthOverride=300;
        await f.Worker.CycleAsync("SENSEX",default);
        var result=await f.Worker.ReadAsync("SENSEX",default);
        Assert.Empty(result.Positions);
        Assert.Equal("Pending",result.State.Status);
        Assert.Contains("need 20 units; bid 19, ask 300",result.State.Detail);
    }

    [DockerFact]
    public async Task ExitTriggerStaysLatchedThroughThinDepthAndPriceRecoveryAfterRestart()
    {
        await using var f=await Fixture.CreateAsync();f.Lots.Value=new(2,3);await f.SeedAsync("SENSEX");await f.Worker.CycleAsync("SENSEX",default);
        f.Data.Bid=220;f.Data.Ask=221;f.Data.Depth=20;f.Clock.Now=f.Clock.Now.AddSeconds(5);
        await f.Worker.CycleAsync("SENSEX",default);
        var partial=Assert.Single((await f.Worker.ReadAsync("SENSEX",default)).Positions);
        Assert.Equal(40,partial.RemainingQuantity);Assert.Equal("Active",partial.Status);
        await f.Worker.CycleAsync("SENSEX",default); // no reuse of the same observed liquidity
        Assert.Equal(40,Assert.Single((await f.Worker.ReadAsync("SENSEX",default)).Positions).RemainingQuantity);
        f.Data.Bid=120;f.Data.Ask=121;using var restart=f.NewWorker();
        f.Clock.Now=f.Clock.Now.AddSeconds(5);await restart.CycleAsync("SENSEX",default);
        f.Clock.Now=f.Clock.Now.AddSeconds(5);await restart.CycleAsync("SENSEX",default);
        var closed=Assert.Single((await restart.ReadAsync("SENSEX",default)).Positions);
        Assert.Equal("SwingTarget",closed.Status);Assert.Equal(0,closed.RemainingQuantity);
        var expectedCosts=PaperTradingCostModel.CalculateOptionCharges([new(PaperOptionTransactionSide.Buy,101.505m,60),new(PaperOptionTransactionSide.Sell,218.9m,20)], "BSE").Total+
            2*PaperTradingCostModel.CalculateOptionCharges([new(PaperOptionTransactionSide.Sell,119.4m,20)], "BSE").Total;
        Assert.Equal(expectedCosts,closed.Costs);
        Assert.Equal((218.9m-101.505m)*20+2*(119.4m-101.505m)*20-expectedCosts,closed.NetPnl);
        var history = await restart.ReadAllAsync(default);
        var saved = Assert.Single(history.Single(x => x.State.Market == "SENSEX").Positions);
        Assert.Equal((218.9m + 2 * 119.4m) / 3, saved.AverageExit!.Value, 8);
        Assert.Equal(closed.NetPnl, saved.NetPnl);
        Assert.NotNull(saved.Exited);
    }

    [DockerFact]
    public async Task OvernightStopsRenewOnceAndOpeningGapRetriesOnlyConfirmedPartialRemainder()
    {
        await using var f=await Fixture.CreateAsync();await f.SeedAsync("SENSEX");
        await using var scope=f.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var option=await db.Instruments.SingleAsync(x=>x.Type==InstrumentType.CallOption);
        var paper=new MarketPaperPosition(Guid.NewGuid(),"swing-sensex",option.Id,option.Id,"Swing|BaseRecovery",Direction.Buy,40,100,70,200,f.Clock.Now.AddDays(-3));
        var intent=new LiveExecutionIntent(Guid.NewGuid(),"MARKET_POSITION",paper.Id,"SENSEX",option.Id,Direction.Buy,40,100,70,200,"LE1234567890123456",f.Clock.Now.AddDays(-3),isSwing:true);
        intent.Filled(40,100);intent.Protected("old-stop",f.Clock.Now.AddDays(-3));
        db.MarketPaperPositions.Add(paper);db.LiveExecutionIntents.Add(intent);await db.SaveChangesAsync();
        var broker=new ExecutionBroker(f.Clock,option){Held=40};using var wake=new LiveExecutionWakeSignal();
        using var live=new AutomaticLiveExecutionService(f.Services.GetRequiredService<IServiceScopeFactory>(),broker,wake,
            Options.Create(new LiveExecutionOptions()),f.Clock,NullLogger<AutomaticLiveExecutionService>.Instance);
        await live.RenewSwingProtectionCoreAsync(db,default);
        Assert.Single(broker.Stops);Assert.Equal("Protected",intent.Status);Assert.Equal(70,intent.StopLoss);
        await live.RenewSwingProtectionCoreAsync(db,default);Assert.Single(broker.Stops);
        f.Clock.Now=f.Clock.Now.AddDays(1);f.Data.Bid=60;f.Data.Ask=61;broker.Partial=true;
        await live.RenewSwingProtectionCoreAsync(db,default);
        Assert.Equal("SwingExitReady",intent.Status);Assert.Equal(20,intent.FilledQuantity);
        broker.Partial=false;await live.RenewSwingProtectionCoreAsync(db,default);
        Assert.Equal("Closed",intent.Status);Assert.Equal(ExitQuantities,broker.Sales.Select(x=>x.Quantity));
        Assert.Equal("Active",paper.Status); // broker reconciliation must not rewrite paper outcomes
    }

    [DockerFact]
    public async Task UnknownGapSellSurvivesRestartWithoutASecondSubmission()
    {
        await using var f=await Fixture.CreateAsync();await f.SeedAsync("SENSEX");
        await using var scope=f.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var option=await db.Instruments.SingleAsync(x=>x.Type==InstrumentType.CallOption);
        var paper=new MarketPaperPosition(Guid.NewGuid(),"swing-sensex",option.Id,option.Id,"Swing|BaseRecovery",Direction.Buy,40,100,70,200,f.Clock.Now.AddDays(-3));
        var intent=new LiveExecutionIntent(Guid.NewGuid(),"MARKET_POSITION",paper.Id,"SENSEX",option.Id,Direction.Buy,40,100,70,200,"LE1234567890123456",f.Clock.Now.AddDays(-3),isSwing:true);
        intent.Filled(40,100);intent.Protected("old-stop",f.Clock.Now.AddDays(-3));
        db.MarketPaperPositions.Add(paper);db.LiveExecutionIntents.Add(intent);await db.SaveChangesAsync();
        var broker=new ExecutionBroker(f.Clock,option){Held=40,Unknown=true};using var wake=new LiveExecutionWakeSignal();
        using var live=new AutomaticLiveExecutionService(f.Services.GetRequiredService<IServiceScopeFactory>(),broker,wake,Options.Create(new LiveExecutionOptions()),f.Clock,NullLogger<AutomaticLiveExecutionService>.Instance);
        f.Data.Bid=60;f.Data.Ask=61;
        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(()=>live.RenewSwingProtectionCoreAsync(db,default));
        db.ChangeTracker.Clear();
        await live.RenewSwingProtectionCoreAsync(db,default);await live.RenewSwingProtectionCoreAsync(db,default);
        Assert.Single(broker.Sales);Assert.Equal("SwingExitSubmitting",(await db.LiveExecutionIntents.SingleAsync()).Status);
    }

    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=new(2026,11,30,4,0,0,TimeSpan.Zero);public override DateTimeOffset GetUtcNow()=>Now;}
    private sealed class Lots:ITradingLotConfigurationService
    {
        public TradingLotConfiguration Value=new(2,4);
        public Task<TradingLotConfiguration> GetAsync(CancellationToken t)=>Task.FromResult(Value);
        public Task<TradingLotConfiguration> SetAsync(int n,int s,string a,CancellationToken t)=>throw new NotSupportedException();
    }
    private sealed class Kill:IPaperKillSwitchService,IPaperDailyLossOverrideService
    {
        public bool Active;
        public Task<PaperKillSwitchStatus> GetAsync(CancellationToken t)=>Task.FromResult(new PaperKillSwitchStatus(Active,null));
        Task<PaperDailyLossOverrideStatus> IPaperDailyLossOverrideService.GetAsync(CancellationToken t)=>Task.FromResult(new PaperDailyLossOverrideStatus(false,new(2026,11,30),null));
        public Task<PaperKillSwitchStatus> SetAsync(bool b,string r,string a,CancellationToken t)=>throw new NotSupportedException();
        Task<PaperDailyLossOverrideStatus> IPaperDailyLossOverrideService.SetAsync(bool b,string r,string a,CancellationToken t)=>throw new NotSupportedException();
    }
    private sealed class Data(Clock clock):IGrowwReadOnlyGateway,ISwingScanDataSource
    {
        public decimal Bid=99,Ask=101;public long Depth=10000;public long? BidDepthOverride,AskDepthOverride;public bool Stale;public bool Enabled=>false;
        public Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest r,CancellationToken t)=>Task.FromResult(new GrowwQuote(r.Segment=="CASH"?60500:100,clock.Now.AddSeconds(Stale?-31:0).ToUnixTimeMilliseconds(),Bid,BidDepthOverride??Depth,Ask,AskDepthOverride??Depth,10000,10000,0));
        public Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken t)=>throw new NotSupportedException();
        public Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(GrowwHistoricalCandleRequest r,CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(string e,string s,int y,int? m,CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetHistoricalContractsAsync(string e,string s,DateOnly d,CancellationToken t)=>throw new NotSupportedException();
        public Task<GrowwOptionChain> GetOptionChainAsync(GrowwOptionChainRequest r,CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(string s,CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<SwingDay>> IndexDaysAsync(string m,DateOnly d,CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<SwingContract>> ContractsAsync(string m,CancellationToken t)=>throw new NotSupportedException();
        public Task<SwingDay?> ContractDayAsync(string k,DateOnly d,CancellationToken t)=>throw new NotSupportedException();
        public Task<IReadOnlyList<SwingMinute>> SessionMinutesAsync(string market, string? contractKey, CancellationToken token) =>
            throw new NotSupportedException();
    }
    private sealed class ExecutionBroker(Clock clock,Instrument instrument):ILiveExecutionBrokerGateway
    {
        public string Broker=>"Groww";public string Account=>"primary";public TradingMode Mode=>TradingMode.Live;
        public int Held;public bool Partial,Unknown;public List<BrokerProtectionRequest> Stops=[];public List<BrokerOrderRequest> Sales=[];
        private readonly Dictionary<string,BrokerOrderSnapshot> orders=[];
        public decimal ProtectionLimit(decimal stop)=>stop-1;
        public Task<BrokerOrderSnapshot> SubmitEntryAsync(BrokerOrderRequest request,
            Func<CancellationToken, Task> beforeSend, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Exit-only test broker cannot submit buys.");
        public Task<BrokerOrderSnapshot> SubmitAsync(BrokerOrderRequest r,CancellationToken t)
        {Sales.Add(r);if(Unknown)throw new BrokerOrderOutcomeUnknownException(r.ClientReference);var filled=Partial?r.Quantity/2:r.Quantity;Held-=filled;var o=new BrokerOrderSnapshot(r.ClientReference,"sale"+Sales.Count,r.InstrumentId,r.Direction,r.Quantity,filled,60,Partial?OrderState.Cancelled:OrderState.Filled,clock.Now);orders.Add(r.ClientReference,o);return Task.FromResult(o);}
        public Task<BrokerOrderSnapshot?> GetOrderAsync(string r,CancellationToken t)=>Task.FromResult(orders.GetValueOrDefault(r));
        public Task<BrokerProtectionSnapshot> CreateProtectionAsync(BrokerProtectionRequest r,CancellationToken t)
        {Stops.Add(r);return Task.FromResult(new BrokerProtectionSnapshot(r.ClientReference,"stop"+Stops.Count,"OPEN",r.Quantity,r.StopLoss,clock.Now));}
        public Task<IReadOnlyList<BrokerPositionSnapshot>> GetPositionsAsync(CancellationToken t)=>Task.FromResult<IReadOnlyList<BrokerPositionSnapshot>>(Held>0?[new(instrument.Id,Direction.Buy,Held,100)]:[]);
        public Task<LiveAccountSnapshot> ReadAccountAsync(CancellationToken t)=>Task.FromResult(new LiveAccountSnapshot([],Held>0?[new LiveAccountPosition(instrument.TradingSymbol,instrument.Exchange,"NRML",Held)]:[],clock.Now));
        public Task<BrokerOrderSnapshot> CancelAsync(string r,CancellationToken t)=>throw new NotSupportedException();
        public Task<BrokerReconciliationResult> ReconcileAsync(IReadOnlyCollection<ExpectedBrokerPosition> p,CancellationToken t)=>throw new NotSupportedException();
        public Task CancelProtectionAsync(string id,CancellationToken t)=>throw new NotSupportedException();
        public Task<BrokerProtectionSnapshot> ModifyProtectionAsync(string id,int q,decimal s,CancellationToken t)=>throw new NotSupportedException();
        public Task<BrokerProtectionSnapshot> ConfirmProtectionAsync(string id,int q,decimal s,CancellationToken t)=>throw new NotSupportedException();
        public Task<ExternalExitFill> ReadExternalFillAsync(string id,int q,CancellationToken t)=>throw new NotSupportedException();
    }
    private sealed class Fixture:IAsyncDisposable
    {
        public readonly Clock Clock=new();public readonly Lots Lots=new();public readonly Kill Kill=new();public readonly Data Data;
        public ServiceProvider Services=null!;public SwingAutomationService Worker=null!;
        private readonly LiveExecutionWakeSignal wake=new();private PostgreSqlContainer? container;
        private Fixture(){Data=new(Clock);}
        public SwingAutomationService NewWorker()=>new(Services.GetRequiredService<IServiceScopeFactory>(),Services.GetRequiredService<SwingScannerBoardService>(),Clock,wake,NullLogger<SwingAutomationService>.Instance);
        public static async Task<Fixture> CreateAsync(decimal capital=200000)
        {
            var f=new Fixture();var local=Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
            if(local is not null&&!local.StartsWith("Host=127.0.0.1;",StringComparison.Ordinal))throw new InvalidOperationException("Loopback database required.");
            if(local is null){f.container=new PostgreSqlBuilder("postgres:18.4-alpine").Build();await f.container.StartAsync();}
            var connection=new NpgsqlConnectionStringBuilder(local??f.container!.GetConnectionString()){Database="swing_test_"+Guid.NewGuid().ToString("N")};
            f.Services=new ServiceCollection().AddSingleton<TimeProvider>(f.Clock).AddDbContext<TradingDbContext>(o=>o.UseNpgsql(connection.ConnectionString))
                .AddSingleton<IGrowwReadOnlyGateway>(f.Data).AddSingleton<ISwingScanDataSource>(f.Data).AddSingleton<SwingScannerBoardService>()
                .AddSingleton<ITradingLotConfigurationService>(f.Lots).AddSingleton<IPaperKillSwitchService>(f.Kill).AddSingleton<IPaperDailyLossOverrideService>(f.Kill)
                .AddSingleton(Options.Create(new PreliminaryRiskOptions{MaximumCapitalExposure=capital})).AddSingleton(Options.Create(new AutomatedPaperTradingOptions{EnforceDailyLossLimit=false})).BuildServiceProvider();
            await using var scope=f.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<TradingDbContext>().Database.EnsureCreatedAsync();
            f.Worker=f.NewWorker();return f;
        }
        public async Task SeedAsync(string market, bool session = false)
        {
            await using var scope=Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var exchange=market=="SENSEX"?"BSE":"NSE";var lot=market=="NIFTY"?65:market=="SENSEX"?20:30;
            var index=new Instrument(Guid.NewGuid(),exchange,market,InstrumentSegment.Cash,InstrumentType.Index,Clock.Now);
            var option=new Instrument(Guid.NewGuid(),exchange,market+"DEC60000CE",InstrumentSegment.FuturesAndOptions,InstrumentType.CallOption,Clock.Now);
            option.UpdateBrokerMetadata(market+"123",option.TradingSymbol,new(2026,12,29),60000,lot,.05m);
            db.Instruments.AddRange(index,option);
            var board=new SwingScannerBoard(market,Clock.Now,new(2026,11,27),"PendingReview","SupportReclaim",59000,
                [new(exchange+"_FO|"+market+"123","CE",60000,new(2026,12,29),lot,102,71.4m,204,102*lot,"Candidate",SwingMultiplierPolicy.Plan(market))
                    {SpotForDouble=60700,EntryBoundary=59750,SignalSpot=60500,DailyRange=1600}],1,1,[])
                {SessionDates=[new(2026,11,27)],CompletedDays=[new(new(2026,11,27),60000,61000,59000,60500,10000,0)]};
            if (session) board = board with
            {
                Session = new(Clock.Now.AddMinutes(-1), "Candidate", "FreshSupportReclaim", 59000, board.Rows[0]),
                Rows = []
            };
            db.ApplicationSettings.Add(new(Guid.NewGuid(),TradingMode.Paper,"SwingAutomaticScan:"+market,JsonSerializer.Serialize(board,Json),Clock.Now));
            if(market=="SENSEX")db.MarketPaperPositions.Add(new(Guid.NewGuid(),"sensex",index.Id,option.Id,"intraday",Direction.Buy,30,100,90,120,Clock.Now));
            await db.SaveChangesAsync();
        }
        public async ValueTask DisposeAsync()
        {
            Worker.Dispose();wake.Dispose();await using(var scope=Services.CreateAsyncScope())await scope.ServiceProvider.GetRequiredService<TradingDbContext>().Database.EnsureDeletedAsync();
            await Services.DisposeAsync();if(container is not null)await container.DisposeAsync();
        }
    }
}
