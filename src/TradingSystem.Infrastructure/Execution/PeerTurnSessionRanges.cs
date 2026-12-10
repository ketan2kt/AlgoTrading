using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// Warm once per session on a separate scope. An absent reference never waits on
// an external history request on the position-management or entry decision path.
internal sealed partial class PeerTurnSessionRanges(IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime, TimeProvider clock, ILogger<PeerTurnSessionRanges> logger)
{
    internal sealed record Reference(DateTimeOffset Open, Guid Nifty, Guid Bank, Guid Sensex,
        decimal NiftyRange,decimal BankRange,decimal SensexRange);
    private readonly object sync = new();
    private Task<Reference?>? pending;
    private DateTimeOffset attempted, key;
    internal Reference? Get(DateTimeOffset open)
    {
        lock (sync)
        {
            if (key == open && pending is { IsCompletedSuccessfully:true, Result: {} found }) return found;
            if (pending is { IsCompleted:false } || key == open && clock.GetUtcNow()-attempted < TimeSpan.FromMinutes(10)) return null;
            key=open;
            attempted=clock.GetUtcNow();
            pending=Task.Run(()=>LoadAsync(open,lifetime.ApplicationStopping), CancellationToken.None);
            return null;
        }
    }

    private async Task<Reference?> LoadAsync(DateTimeOffset open,CancellationToken stopping)
    {
        try
        {
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(stopping);
            budget.CancelAfter(TimeSpan.FromSeconds(90));
            var token=budget.Token;
            await using var scope=scopes.CreateAsyncScope();
            var db=scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var instruments=await db.Instruments.AsNoTracking().Where(x=>x.Type==InstrumentType.Index && x.IsActive &&
                (x.Exchange=="NSE" && (x.TradingSymbol=="NIFTY" || x.TradingSymbol=="BANKNIFTY") ||
                 x.Exchange=="BSE" && x.TradingSymbol=="SENSEX")).ToDictionaryAsync(x=>x.TradingSymbol,token);
            if(instruments.Count!=3)return null;
            var symbols=new[]{"NIFTY","BANKNIFTY","SENSEX"};
            var ids=symbols.Select(s=>instruments[s].Id).ToArray();
            var start=open.AddDays(-48);
            var stored=await db.Candles.AsNoTracking().RegularEntryHours().Where(c=>ids.Contains(c.InstrumentId) &&
                (c.Source=="Groww" || c.Source=="Upstox") && c.IntervalSeconds==60 && c.OpenTimeUtc>=start && c.OpenTimeUtc<open)
                .GroupBy(c=>new {c.InstrumentId,c.Source,Day=c.OpenTimeUtc.UtcDateTime.Date})
                .Where(g=>g.Count()==375).Select(g=>new{g.Key.InstrumentId,g.Key.Source,g.Key.Day,
                    Range=g.Max(c=>c.High)-g.Min(c=>c.Low)}).ToArrayAsync(token);
            var daily=ids.Select(id=>stored.Where(x=>x.InstrumentId==id && x.Range>0).OrderBy(x=>x.Source,StringComparer.Ordinal)
                .GroupBy(x=>DateOnly.FromDateTime(x.Day)).ToDictionary(g=>g.Key,g=>g.First().Range)).ToArray();
            DateOnly[] Common()=>daily[0].Keys.Intersect(daily[1].Keys).Intersect(daily[2].Keys).OrderDescending().Take(20).ToArray();
            var dates=Common();
            if(dates.Length<20 || open.UtcDateTime.Date-dates[0].ToDateTime(TimeOnly.MinValue)>TimeSpan.FromDays(7))
            {
                // Same regular one-minute session definition as the research, never a
                // partial day, a daily candle including pre-open, or today's running range.
                var primary=scope.ServiceProvider.GetRequiredService<IGrowwReadOnlyGateway>();
                var backup=scope.ServiceProvider.GetService<UpstoxPaperDataClient>();
                for(int week=0;week<7;week++)
                {
                    var until=open.AddDays(-7*week).AddMinutes(-1);
                    var from=open.AddDays(-7*(week+1));
                    for(int j=0;j<3;j++)
                    {
                        var inst=instruments[symbols[j]];
                        if(string.IsNullOrWhiteSpace(inst.GrowwSymbol))return null;
                        var req=new GrowwHistoricalCandleRequest(inst.Exchange,"CASH",inst.GrowwSymbol,from,until,"1minute");
                        GrowwHistoricalCandles history;
                        try {history=await primary.GetHistoricalCandlesAsync(req,token);}
                        catch(Exception) when (!token.IsCancellationRequested && backup?.Enabled==true)
                        {history=await backup.GetHistoryAsync(req,token);}
                        if(history.IntervalInMinutes!=1)continue;
                        foreach(var group in history.Candles.Select(c=>(At:GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp),Bar:c))
                            .Where(x=>x.At>=from && x.At<=until && x.At<open && IndexEntrySession.Regular(x.At))
                            .GroupBy(x=>DateOnly.FromDateTime(x.At.UtcDateTime)))
                        {
                            var bars=group.Distinct().OrderBy(x=>x.At).ToArray();
                            if(bars.Length!=375 || bars.Where((x,k)=>x.At!=IndexEntrySession.Start(group.Key).AddMinutes(k) ||
                                x.Bar.Low<=0 || x.Bar.High<x.Bar.Low).Any())continue;
                            var range=bars.Max(x=>x.Bar.High)-bars.Min(x=>x.Bar.Low);
                            if(range>0)daily[j][group.Key]=range;
                        }
                    }
                    dates=Common();
                    if(dates.Length==20 && IndexEntrySession.Start(dates[^1])>=from)break;
                }
            }
            if(dates.Length<20 || open.UtcDateTime.Date-dates[0].ToDateTime(TimeOnly.MinValue)>TimeSpan.FromDays(7))return null;
            decimal Median(int j){var z=dates.Select(d=>daily[j][d]).Order().ToArray();return (z[9]+z[10])/2;}
            return new(open,ids[0],ids[1],ids[2],Median(0),Median(1),Median(2));
        }
        catch(Exception e) when (!stopping.IsCancellationRequested)
        {Unavailable(logger,e.GetType().Name);return null;}
    }
    [LoggerMessage(Level=LogLevel.Warning,Message="Nifty peer-turn reference unavailable ({Reason}); other entries are unaffected.")]
    private static partial void Unavailable(ILogger logger,string reason);
}
