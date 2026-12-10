using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomatedPaperTradingService
{
    private async Task<StrategySignal?> ReadPeerTurnAsync(TradingDbContext db,StrategyEvaluationContext context,
        NiftyPeerTurnEntryPolicy.Turn turn,PeerTurnSessionRanges.Reference reference,CancellationToken stopping)
    {
        var pivot=reference.Open.AddMinutes(Math.Max(0,turn.PivotMinute-1));
        var last=context.ObservedAtUtc.AddMinutes(-1);
        var bankSource=paperDataSource?.GetSource("BANKNIFTY")??"Groww";
        var sensexSource=paperDataSource?.GetSource("SENSEX")??"Groww";
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            var rows=await db.Candles.AsNoTracking().Where(c=>c.IntervalSeconds==60 &&
                (c.OpenTimeUtc==pivot || c.OpenTimeUtc==last) &&
                (c.InstrumentId==reference.Bank && c.Source==bankSource || c.InstrumentId==reference.Sensex && c.Source==sensexSource))
                .Select(c=>new{c.InstrumentId,c.OpenTimeUtc,c.Open,c.Close}).ToArrayAsync(timeout.Token);
            if(rows.Length!=(pivot==last?2:4)){cycleInputs["peerTurn"]="Missing synchronized peer minute";return null;}
            decimal Mark(Guid id,DateTimeOffset at,bool opening)
            {
                var bar=rows.Single(c=>c.InstrumentId==id && c.OpenTimeUtc==at);
                return opening?bar.Open:bar.Close;
            }
            var signal=NiftyPeerTurnEntryPolicy.Confirm(context,turn,Mark(reference.Bank,pivot,turn.PivotMinute==0),
                Mark(reference.Bank,last,false),reference.BankRange,Mark(reference.Sensex,pivot,turn.PivotMinute==0),
                Mark(reference.Sensex,last,false),reference.SensexRange);
            cycleInputs["peerTurn"]=signal is null?"Peers did not confirm":"Confirmed";
            return signal;
        }
        catch(Exception e) when (!stopping.IsCancellationRequested && e is OperationCanceledException or DbException or TimeoutException)
        {cycleInputs["peerTurn"]="Peer marks unavailable: "+e.GetType().Name;return null;}
    }
}
