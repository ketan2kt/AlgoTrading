using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using B=TradingSystem.Application.Strategies.StrategyPriceBar;
using G=TradingSystem.Application.Execution.ProfessionalTradeRegime;
namespace TradingSystem.Application.Execution.SensexContinuation;

public sealed record Setup(int Minute, int Side, int OriginalStrike, int Kind, double Score, decimal Low, decimal High, decimal Close);
public sealed record EntryPlan(DateTimeOffset Start,DateOnly Expiry,int Minute,Setup Setup,int Strike,
    decimal ReferenceClose, decimal Unit, decimal Tick)
{
    public decimal Ceiling=>ReferenceClose+(Setup.Kind==2?.70m:.20m)*Unit;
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
    private decimal first,low,prior;
    private DateTimeOffset observed;
    private string? feed;
    public Setup? CurrentSignal=>pending;
    public const string Strategy = "Sensex option dip recovery";
    public bool Watching => watching is not null;

    private static bool Usable(SessionData d,int r) =>
        r>=16 && r<345 && d.DaysToExpiry is >=1 and <=9 && d.Cash.Length>=r &&
        d.Nifty.Length>=r && d.Nifty[r-1]>0 && d.Chain.Count>0 &&
        d.Stocks.Count>0;

    public static Setup? Score(ContinuationForecast model, SessionData d,int r)
    {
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
            if(!d.Chain.TryGetValue(strike*w,out var path)||path.Length<r||!path[r-1].Liquid)continue;
            var test=OptionPremiumResponsePolicy.Prepare("sensex",w>0?InstrumentType.CallOption:InstrumentType.PutOption,
                prev,60,sessionOpen.AddMinutes(r));
            if(test!=null&&path[r-11].Volume>0&&path[r-1].Close-path[r-11].Close<test.RequiredGain)continue;
            var score=model.Best(d.Session,MarketFeatures.Build(d,r,w,strike,(int)regime,state.DirectionalEfficiency));
            if(score is { } s && s.Score>(best?.Score??0))
                best=new(r,w,strike,s.Kind,s.Score,bar.Low,bar.High,bar.Close);
        }
        return best;
    }

    // The caller still owns session rules, risk, re-entry, position and kill-switch checks.
    public EntryPlan? BeginMinute(SessionData d,int r,bool occupied,decimal tick)
    {
        ArgumentNullException.ThrowIfNull(d);
        if(occupied)Cancel();
        if(r<=last)return null;
        if(r!=last+1)pending=null;
        last=r;
        watching=null;
        feed=null;
        first=0;
        observed=default;
        if(occupied||!Usable(d,r)||d.Session!=session||tick<=0||
            d.Cash[r-1].OpenTimeUtc!=open.AddMinutes(r-1))
        { pending=null;return null; }
        var fresh=Score(forecast,d,r);
        if(fresh!=null)pending=fresh;
        var s=pending;
        if(s==null||r-s.Minute>3){pending=null;return null;}
        int w=s.Side;
        int origin=s.OriginalStrike;
        var b=d.Cash[r-1];
        if(w>0?b.Close<s.Low:b.Close>s.High){pending=null;return null;}
        decimal progress=(b.Close-s.Close)*w;
        if(progress<0||progress>Math.Max(15m,s.High-s.Low))return null;
        if(!d.Chain.TryGetValue(origin*w,out var original)||original.Length<r||
            !original[r-1].Valid||original[r-1].Volume<100)return null;
        int strike=origin-w*200;
        if(!d.Chain.TryGetValue(strike*w,out var path)||path.Length<r||!path[r-1].Liquid)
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
        watching=new(open.AddMinutes(r),session.AddDays(d.DaysToExpiry),r,s,strike,path[r-1].Close,total/count,tick);
        return watching;
    }

    public void Cancel()
    {
        pending=null;watching=null;
    }

    // No fill inferred from a completed candle. Require the observed ask at the crossing.
    public EntryIntent? Observe(OptionPrint q,DateTimeOffset now,TimeSpan maxAge,bool permitted)
    {
        ArgumentNullException.ThrowIfNull(q);
        if(!permitted){Cancel();return null;}
        if(watching is not { } p || q.Side!=p.Setup.Side||q.Strike!=p.Strike||q.Expiry!=p.Expiry)return null;
        if(now>=p.Start.AddMinutes(1)){watching=null;return null;}
        if(q.At<p.Start||q.At>now||q.At<=observed||string.IsNullOrWhiteSpace(q.Source))return null;
        if(q.Price<=0||maxAge<=TimeSpan.Zero||now-q.At>maxAge||
           (feed!=null && (feed!=q.Source||q.At-observed>maxAge)))
        {watching=null;return null;}
        observed=q.At;
        if(first==0)
        {
            if(q.At-p.Start>maxAge){watching=null;return null;}
            first=low=prior=q.Price;
            feed=q.Source;
            return null;
        }
        if(p.Crossed(first,low,prior,q.Price))
        {
            var trigger=p.Trigger(low);
            Cancel();
            return q.Ask>0&&q.Ask<=p.Ceiling&&q.Ask>=trigger&&q.Ask%p.Tick==0
                ?new(p,q.At,trigger,q.Ask):null;
        }
        low=Math.Min(low,q.Price);
        prior=q.Price;
        return null;
    }
}

public sealed record OptionPrint(DateOnly Expiry,int Strike,int Side,string Source,DateTimeOffset At,decimal Price,decimal Ask);
public sealed record EntryIntent(EntryPlan Plan,DateTimeOffset At,decimal Trigger,decimal Ask);
