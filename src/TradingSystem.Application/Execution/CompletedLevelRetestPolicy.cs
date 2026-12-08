using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record CompletedLevelRetest(decimal Level,decimal Pivot,decimal Stop,decimal ChaseBoundary,
    DateTimeOffset ImpulseAtUtc,DateTimeOffset ConfirmedAtUtc);

// The existing Nifty retest geometry, shared without its Nifty-specific
// strategy/regime/EMA/VWAP admission. Every caller retains its own full gates.
public static class CompletedLevelRetestPolicy
{
    public static IReadOnlyList<CompletedLevelRetest> Find(IReadOnlyList<StrategyPriceBar> source,Direction direction,decimal atr)
    {
        var bars=source.TakeLast(15).ToArray();
        if(bars.Length<15 || atr<=0m)return [];
        var cadence=bars[1].OpenTimeUtc-bars[0].OpenTimeUtc;
        if(cadence.TotalSeconds is not (60 or 300) ||
            bars.Zip(bars.Skip(1)).Any(p=>p.Second.OpenTimeUtc-p.First.OpenTimeUtc!=cadence))return [];
        var last=bars[^1];var sign=direction==Direction.Buy?1m:-1m;
        var found=new List<CompletedLevelRetest>();
        for(var back=3;back<=6;back++)
        {
            var impulseIndex=bars.Length-1-back;var impulse=bars[impulseIndex];
            var basis=bars.Skip(impulseIndex-8).Take(8);
            var level=direction==Direction.Buy?basis.Max(b=>b.High):basis.Min(b=>b.Low);
            if(sign*(impulse.Close-level)<.10m*atr || sign*(impulse.Close-impulse.Open)<=0m ||
                sign*(last.Close-level)>FirstEntryTimingPolicy.MaximumTriggerExtensionAtr*atr)continue;
            var pullback=bars[(impulseIndex+1)..^1];
            if(pullback.Any(b=>sign*(b.Close-level)<0m) || !pullback.Any(b=>sign*(b.Close-b.Open)<0m &&
                sign*(impulse.Close-b.Close)>=.25m*atr))continue;
            decimal Edge(StrategyPriceBar b)=>direction==Direction.Buy?b.Low:b.High;
            if(pullback.Any(b=>sign*(Edge(b)-level)<-.25m*atr))continue;
            var touch=Array.FindIndex(pullback,b=>sign*(Edge(b)-level)<=.25m*atr);
            if(touch<0)continue;
            var retest=pullback[touch..];
            var pivot=direction==Direction.Buy?retest.Max(b=>b.High):retest.Min(b=>b.Low);
            if(sign*(last.Close-pivot)<=0m)continue;
            var stop=direction==Direction.Buy?Math.Min(level,retest.Min(b=>b.Low))-.10m*atr:
                Math.Max(level,retest.Max(b=>b.High))+.10m*atr;
            if(stop>0m)found.Add(new(level,pivot,stop,level+sign*FirstEntryTimingPolicy.MaximumTriggerExtensionAtr*atr,
                impulse.OpenTimeUtc,last.OpenTimeUtc+cadence));
        }
        return found;
    }

    public static bool Confirms(CompletedLevelRetest? pattern,IReadOnlyList<StrategyPriceBar> bars,Direction direction,decimal atr)=>
        pattern is not null && Find(bars,direction,atr).Contains(pattern);
}
