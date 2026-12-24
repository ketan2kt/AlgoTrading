using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using B=TradingSystem.Application.Strategies.StrategyPriceBar;
using G=TradingSystem.Application.Execution.ProfessionalTradeRegime;
namespace TradingSystem.Application.Execution.SensexContinuation;

public sealed record Setup(int Minute, int Side, int OriginalStrike, int Kind, double Score, decimal Low, decimal High, decimal Close);
public enum RecoveryStage { Signal, OpeningOffer, Rebound }
public sealed record EntryPlan(DateTimeOffset Start,DateOnly Expiry,int Minute,Setup Setup,int Strike,
    decimal ReferenceClose, decimal Unit, decimal Tick)
{
    public RecoveryStage Stage { get; init; }
    public int? SignalStrike { get; init; }
    public bool FirstRebound { get; init; }
    internal RecoveryStrike? Choice { get; init; }
    public decimal Ceiling=>ReferenceClose+(Stage==RecoveryStage.Signal && Setup.Kind==2?.70m:.20m)*Unit;
    public decimal Trigger(decimal low)=>decimal.Ceiling((low+Math.Max(.50m,.15m*Unit))/Tick)*Tick;
    public bool Crossed(decimal open,decimal low,decimal prior,decimal current)
    {
        decimal trigger=Trigger(low);
        return low<=Math.Min(ReferenceClose,open)-.10m*Unit && prior<trigger && current>=trigger && trigger<=Ceiling;
    }
}

// One instance per session. Per-minute decisions use completed minutes only.
// Signed keys in SessionData.Chain: CE +strike and PE -strike, one expiry per session.
public sealed class SensexContinuationEngine(ContinuationForecast forecast, DateOnly session)
{
    private readonly DateTimeOffset open = IndexEntrySession.Start(session);
    private int last=-1;
    private Setup? pending;
    private EntryPlan? watching;
    private EntryPlan? confirmed;
    private decimal first,low,prior;
    private DateTimeOffset observed;
    private string? feed;
    public Setup? CurrentSignal=>pending;
    public const string Strategy = "Sensex option dip recovery";
    public bool Watching => watching is not null;
    public int RejectedOffers { get; private set; }
    public bool HasDip => watching is { } plan && first > 0 &&
        low <= Math.Min(plan.ReferenceClose, first) - .10m * plan.Unit;
    public int? AwaitingStrike => confirmed?.Choice?.Strike;
    public int? AwaitingKey => AwaitingStrike * confirmed?.Setup.Side;
    public int? AwaitingKeyFor(int minute) => confirmed?.Minute + 1 == minute ? AwaitingKey : null;

    // Snapshot only closed-candle state, never a partial dip, price or tick.
    public SensexContinuationEngine CopyBeforeSignal() =>
        new(forecast, session) { last = last, pending = pending };

    // A completed option rebound is independent of the cash route. Preserve only
    // the immutable confirmation, never the partially observed dip or its quotes.
    public SensexContinuationEngine? CopyConfirmation() => confirmed is null ? null :
        new(forecast, session) { last = last, confirmed = confirmed };

    // A different option can rebound before the signal contract. That offer
    // is unusable, but a new dip after confirmation still has this minute.
    public SensexContinuationEngine? RestartFirstRebound(EntryIntent signal, EntryIntent earlier)
    {
        var plan = earlier.Plan;
        if (confirmed is not { Choice: { } choice } original || original != signal.Plan ||
            earlier.At >= signal.At || plan is not { FirstRebound: true, Stage: RecoveryStage.Rebound } ||
            plan.Setup != original.Setup || plan.SignalStrike != original.Strike || plan.Strike != choice.Strike ||
            plan.Start != original.Start || plan.Expiry != original.Expiry || plan.Tick != original.Tick)
            return null;
        return new(forecast, session) { last = last, watching = plan, observed = signal.At };
    }

    // Freeze the opportunity before observing any prints. The primary watch always
    // owns next-minute confirmation, even when a different strike is being watched.
    public (EntryPlan Plan, SensexContinuationEngine Engine)? FirstOpportunity(SessionData data)
    {
        if (watching is not { Stage: RecoveryStage.Signal, Choice: { } choice } signal ||
            data.Session != session || signal.Expiry != session.AddDays(data.DaysToExpiry)) return null;
        var r = signal.Minute;
        // Qualification belongs to the directional setup, not to which strike won
        // the time-premium comparison. The selected contract must earn its own dip.
        var side = signal.Setup.Side;
        if (!(side < 0 ? signal.Setup.Kind == 2 : MarketFeatures.SupportsFirstCall(data, r)))
            return null;
        if (choice.Strike == signal.Strike)
        {
            watching = signal with { FirstRebound = true };
            return (watching, this);
        }
        if (!data.Chain.TryGetValue(side * choice.Strike, out var bars) ||
            bars.Length < r || bars[r-1].Volume < 100 ||
            bars[(r-10)..r].Count(b => b.Valid && b.Volume > 0) < 9) return null;
        var selected = signal with
        {
            Strike = choice.Strike, SignalStrike = signal.Strike, Stage = RecoveryStage.Rebound,
            ReferenceClose = choice.Price, Unit = choice.Unit, FirstRebound = true
        };
        return (selected, new SensexContinuationEngine(forecast, session) { last = r, watching = selected });
    }

    private static bool Usable(SessionData d,int r) =>
        r>=16 && r<345 && d.DaysToExpiry is >=1 and <=9 && d.Cash.Length>=r &&
        d.Nifty.Length>=r && d.Nifty[r-1]>0 && d.Chain.Count>0 &&
        d.Stocks.Count>0;

    public static Setup? Score(ContinuationForecast model, SessionData d,int r) =>
        Score(model, d, r, out _);

    private static Setup? Score(ContinuationForecast model, SessionData d,int r, out bool missing)
    {
        missing = false;
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(d);
        if(!Usable(d,r))return null;
        var prev=d.Cash[Math.Max(0,r-40)..r];
        var sessionOpen = IndexEntrySession.Start(d.Session);
        for(int j=0;j<r;j++)
        {
            var t=d.Cash[j];
            if(t.OpenTimeUtc!=sessionOpen.AddMinutes(j)||t.Low<=0||t.Low>Math.Min(t.Open,t.Close)||t.High<Math.Max(t.Open,t.Close))return null;
        }
        decimal Ema(int period)
        {
            var ema=prev[0].Close;
            var alpha=2m/(period+1);
            for(var j=1;j<prev.Length;j++)ema+=alpha*(prev[j].Close-ema);
            return ema;
        }
        var state=MarketStateRouterV2.Analyze(prev,prev.Average(t=>(t.High+t.Low+t.Close)/3),Ema(9),Ema(21));
        var regime=ProfessionalTradeFramework.Map(state);
        if(regime is G.Chop or G.Unavailable or G.Exhausted)return null;
        var bar=prev[^1];
        int atm=(int)(Math.Round(bar.Close/100,MidpointRounding.AwayFromZero)*100);
        Setup? best=null;
        for(int w=-1;w<=1;w+=2)
        {
            int strike=atm-(regime==G.Directional?100*w:0);
            if(!d.Chain.TryGetValue(strike*w,out var path)||path.Length<r||!path[r-1].Valid)
            {
                missing = true;
                continue;
            }
            if(!path[r-1].Liquid)continue;
            var test=OptionPremiumResponsePolicy.Prepare("sensex",w>0?InstrumentType.CallOption:InstrumentType.PutOption,
                prev,60,sessionOpen.AddMinutes(r));
            if(test!=null&&path[r-11].Volume>0&&path[r-1].Close-path[r-11].Close<test.RequiredGain)continue;
            var score=model.Best(d.Session,MarketFeatures.Build(d,r,w,strike,(int)regime,state.DirectionalEfficiency));
            if(score is { } s && s.Score>(best?.Score??0))
                best=new(r,w,strike,s.Kind,s.Score,bar.Low,bar.High,bar.Close);
        }
        return best;
    }

    public bool WaitingForStrike { get; private set; }

    // The caller still owns session rules, risk, re-entry, position and kill-switch checks.
    public EntryPlan? BeginMinute(SessionData d,int r,bool occupied,decimal tick)
    {
        ArgumentNullException.ThrowIfNull(d);
        WaitingForStrike = false;
        if(occupied)Cancel();
        if(r<=last)return null;
        if(r!=last+1)Cancel();
        var signal=confirmed;
        confirmed=null;
        last=r;
        watching=null;
        RejectedOffers=0;
        feed=null;
        first=0;
        observed=default;
        if(occupied||!Usable(d,r)||d.Session!=session||tick<=0||
            d.Cash[r-1].OpenTimeUtc!=open.AddMinutes(r-1))
        { pending=null;return null; }
        // Consume a confirmed signal once. Do not let a new score replace it or
        // move the strike after seeing the signal-minute close.
        if (signal != null)
        {
            if (signal.Minute + 1 != r || signal.Expiry != session.AddDays(d.DaysToExpiry) ||
                signal.Tick != tick || signal.Choice is not { } choice ||
                !d.Chain.TryGetValue(choice.Strike * signal.Setup.Side, out var chain) ||
                chain.Length < r || !chain[r - 1].Valid || chain[r - 1].Volume <= 0)
                return null;
            var triggerBar = chain[r - 1];
            var wait = RecoveryTiming.Wait(d, signal, choice, triggerBar);
            watching = new(open.AddMinutes(r), signal.Expiry, r, signal.Setup, choice.Strike,
                triggerBar.Close, choice.Unit, tick)
            {
                Stage = wait ? RecoveryStage.Rebound : RecoveryStage.OpeningOffer,
                SignalStrike = signal.Strike
            };
            return watching;
        }
        var fresh=Score(forecast,d,r,out var missing);
        // Never delay a valid side on account of the other side. If neither
        // can be scored yet, the caller must retain the pre-minute snapshot.
        WaitingForStrike = fresh == null && missing;
        if(fresh!=null)pending=fresh;
        var s=pending;
        if(s==null||r-s.Minute>3){pending=null;return null;}
        int w=s.Side;
        int origin=s.OriginalStrike;
        var b=d.Cash[r-1];
        if(w>0?b.Close<s.Low:b.Close>s.High){pending=null;return null;}
        decimal progress=(b.Close-s.Close)*w;
        if(progress<0||progress>Math.Max(15m,s.High-s.Low))return null;
        if(!d.Chain.TryGetValue(origin*w,out var original)||original.Length<r||!original[r-1].Valid)
        {
            WaitingForStrike = true;
            return null;
        }
        if(original[r-1].Volume<100)return null;
        int strike=origin-w*200;
        // A subscribed strike that hasn't closed yet isn't evidence of illiquidity.
        // Keep this minute retryable; retain the normal fallback outside the strip
        // or when a completed bar actually fails the liquidity test.
        if (d.Chain.TryGetValue(strike*w, out var path) && (path.Length < r || !path[r-1].Valid))
        {
            WaitingForStrike = true;
            return null;
        }
        if (path == null || !path[r-1].Liquid)
        {strike=origin;path=original;}
        decimal total=0;
        int count=0;
        for(int j=r-10;j<r;j++)
        {
            var p=path[j];
            if(!p.Valid)continue;
            count++;total+=p.High-p.Low;
        }
        if(count<9||total<=count)return null;
        var selected = RecoveryStrike.Select(d, r, w, strike, out var incomplete);
        if (incomplete) WaitingForStrike = true;
        if (selected is null) return null;
        watching=new(open.AddMinutes(r),session.AddDays(d.DaysToExpiry),r,s,strike,path[r-1].Close,total/count,tick)
        {
            Choice = selected
        };
        // 14:59 can still use the first rebound, never a deferred 15:00 entry.
        if (r + 1 >= 345)
        {
            var signalPlan = watching;
            watching = FirstOpportunity(d) == null ? null : signalPlan;
        }
        return watching;
    }

    public void Cancel()
    {
        pending=null;watching=null;confirmed=null;
    }

    // Keep the original contract, reference, ceiling and expiry. A later trade
    // can start a new dip, never complete the move from a broken segment.
    public void BreakContinuity()
    {
        if (watching?.Stage == RecoveryStage.OpeningOffer) watching = null;
        first = low = prior = 0;
        feed = null;
        // Retain the observed watermark so a replayed trade cannot seed a reset.
    }

    public void EndWatch() => watching = null;

    // No fill inferred from a completed candle. Require the observed ask at the crossing.
    public EntryIntent? Observe(OptionPrint q,DateTimeOffset now,TimeSpan maxAge,bool permitted,
        decimal? currentPrice = null)
    {
        ArgumentNullException.ThrowIfNull(q);
        if(!permitted){Cancel();return null;}
        if(watching is not { } p || q.Side!=p.Setup.Side||q.Strike!=p.Strike||q.Expiry!=p.Expiry)return null;
        if(now>=p.Start.AddMinutes(1)){watching=null;return null;}
        if(q.At<p.Start||q.At>now||q.At<=observed||string.IsNullOrWhiteSpace(q.Source))return null;
        if(q.Price<=0||maxAge<=TimeSpan.Zero||now-q.At>maxAge)
        {BreakContinuity();return null;}
        if(feed!=null && (feed!=q.Source||q.At-observed>maxAge)) BreakContinuity();
        observed=q.At;
        if(first==0)
        {
            if (p.Stage == RecoveryStage.OpeningOffer)
            {
                // Only the first actual trade and its book, never a later or inferred open.
                if(q.At-p.Start>maxAge){watching=null;return null;}
                Cancel();
                return q.Ask > 0 && q.Ask % p.Tick == 0 && (currentPrice ?? q.Price) >= q.Price
                    ? new(p, q.At, q.Price, q.Ask) : null;
            }
            first=low=prior=q.Price;
            feed=q.Source;
            return null;
        }
        if(p.Crossed(first,low,prior,q.Price))
        {
            var trigger=p.Trigger(low);
            if (q.Ask < trigger || q.Ask > p.Ceiling || q.Ask % p.Tick != 0 || currentPrice < trigger)
            {
                RejectedOffers++;
                BreakContinuity();
                return null;
            }
            Cancel();
            if (p.Stage == RecoveryStage.Signal) confirmed = p;
            return new(p,q.At,trigger,q.Ask);
        }
        low=Math.Min(low,q.Price);
        prior=q.Price;
        return null;
    }
}

public sealed record OptionPrint(DateOnly Expiry,int Strike,int Side,string Source,DateTimeOffset At,decimal Price,decimal Ask);
public sealed record EntryIntent(EntryPlan Plan,DateTimeOffset At,decimal Trigger,decimal Ask);
