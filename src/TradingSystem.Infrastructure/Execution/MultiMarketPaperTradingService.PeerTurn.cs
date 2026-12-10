using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class MultiMarketPaperTradingService
{
    private async Task<SensexEntrySelection> OfferPeerTurnAsync(TradingDbContext db,IServiceProvider services,
        SensexEntrySelection existing,StrategyPriceBar[] bars,DateOnly session,DateTimeOffset now,decimal confidence,
        Func<SensexEntrySelection,EntryOpportunityReadiness> readiness,CancellationToken token)
    {
        var open=IndexEntrySession.Start(session);
        var decision=bars[^1].OpenTimeUtc.AddMinutes(1);
        if(now<decision || now>=decision.AddMinutes(1))return existing;
        var reference=services.GetRequiredService<PeerTurnSessionRanges>().Get(open);
        if(reference is null)return existing;
        var regular=bars.Where(b=>b.OpenTimeUtc>=open).ToArray();
        var turn=NiftyPeerTurnEntryPolicy.Latest(regular,open,decision,reference.SensexRange,true);
        if(turn is null)return existing;
        var pivot=open.AddMinutes(Math.Max(0,turn.PivotMinute-1));
        var last=decision.AddMinutes(-1);
        var ns=PaperDataSource.Of(gateway,"nifty");var bs=PaperDataSource.Of(gateway,"bank-nifty");
        try
        {
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(1));
            var rows=await db.Candles.AsNoTracking().Where(c=>c.IntervalSeconds==60 &&
                (c.OpenTimeUtc==last || c.OpenTimeUtc==pivot) &&
                (c.InstrumentId==reference.Nifty && c.Source==ns || c.InstrumentId==reference.Bank && c.Source==bs))
                .Select(c=>new{c.InstrumentId,c.OpenTimeUtc,c.Open,c.Close}).ToArrayAsync(budget.Token);
            if(rows.Length!=(pivot==last?2:4) || rows.Select(c=>(c.InstrumentId,c.OpenTimeUtc)).Distinct().Count()!=rows.Length ||
                PaperDataSource.Of(gateway,"nifty")!=ns || PaperDataSource.Of(gateway,"bank-nifty")!=bs)return existing;
            decimal Mark(Guid id, DateTimeOffset at, bool opening)
            {
                var row=rows.Single(c=>c.InstrumentId==id && c.OpenTimeUtc==at);
                return opening?row.Open:row.Close;
            }
            if(!NiftyPeerTurnEntryPolicy.PeersConfirm(turn.Direction,Mark(reference.Nifty,pivot,turn.PivotMinute==0),
                Mark(reference.Nifty,last,false),reference.NiftyRange,Mark(reference.Bank,pivot,turn.PivotMinute==0),
                Mark(reference.Bank,last,false),reference.BankRange,out var participation))return existing;
            var filled=await db.MarketPaperPositions.AsNoTracking().Where(p=>p.Market=="sensex" &&
                p.OpenedAtUtc>=open && p.OpenedAtUtc<=now && !p.Strategy.StartsWith("Hero Zero|") &&
                !p.Strategy.StartsWith("Expansion Pair|") && !p.Strategy.StartsWith("PaperOnly|Pyramid|"))
                .Take(3).CountAsync(budget.Token);
            return SensexEntrySelectionPolicy.OfferRepeatedTurn(existing,turn,participation,filled,confidence,regular,readiness);
        }
        catch(Exception e) when (!token.IsCancellationRequested && e is DbException or TimeoutException or OperationCanceledException)
        {return existing with {Candidate=existing.Candidate with {Reasons=[..existing.Candidate.Reasons,"Peer confirmation unavailable."]}};}
    }
}
