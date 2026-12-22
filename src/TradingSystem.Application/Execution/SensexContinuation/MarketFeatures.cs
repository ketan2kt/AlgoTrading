using B=TradingSystem.Application.Strategies.StrategyPriceBar;
namespace TradingSystem.Application.Execution.SensexContinuation;

public readonly record struct Premium(decimal Open,decimal High,decimal Low,decimal Close,decimal Volume,decimal Oi)
{
    public bool Valid => Open>0 && Low>0 && High>=Math.Max(Open,Close) && Low<=Math.Min(Open,Close) && Oi>=0 && Volume>=0;
    public bool Liquid => Valid && Volume>=100 && Oi is 0 or >=100;
}

public sealed record SessionData(DateOnly Session, int DaysToExpiry, B[] Cash, double[] Nifty,
    IReadOnlyDictionary<string,double[]> Stocks, IReadOnlyDictionary<int,Premium[]> Chain);

internal static class MarketFeatures
{
    internal const string Peers="icicibank hdfcbank sbin reliance axisbank tcs infy bhartiartl lt kotakbank";
    internal static readonly string[] Names="side minute tte reg eff cashrange premium cp loc optrange ov oi flow oich mny skew volskew xvol xoi curve resid parity straddle delta opt1 carry1 basis1 drift1 opt3 carry3 basis3 drift3 opt10 carry10 basis10 drift10 cash1 lead1 pop1 rot1 bank1 it1 disp1 center1 edge1 cash3 lead3 pop3 rot3 bank3 it3 disp3 center3 edge3 cash10 lead10 pop10 rot10 bank10 it10 disp10 center10 edge10 cash15 lead15 pop15 rot15 bank15 it15 disp15 center15 edge15 body open extreme rangechange impulse term".Split(' ');
    private static readonly string[] Stocks=Peers.Split(' ');
    internal static bool SupportsFirstCall(SessionData data, int r)
    {
        bool Rising(double[] values) => values.Length >= r &&
            double.IsFinite(values[r-6]) && double.IsFinite(values[r-1]) &&
            values[r-6] > 0 && values[r-1] > values[r-6];
        return r >= 6 && data.Cash.Length >= r && data.Cash[r-1].Close > data.Cash[r-6].Close &&
            Rising(data.Nifty) && Stocks.Count(k => data.Stocks.TryGetValue(k, out var v) && Rising(v)) >= 6;
    }
    private static readonly int[] Windows=[1,3,10,15];

    internal static float[] Build(SessionData d,int r,int w,int k,int regime,decimal eff)
    {
        var f=new float[Names.Length];
        int n=0,j=r-1;
        void Put(double x) => f[n++]=double.IsFinite(x)? (float)x:float.NaN;
        const double none=double.NaN;
        var bars=d.Cash;
        var C=(double)bars[j].Close;
        double MeanRange(int span)=>(double)bars[(r-span)..r].Average(a=>a.High-a.Low);
        var rng=Math.Max(2d,MeanRange(14));
        static double Close(Premium t)=>t.Valid?(double)t.Close:none;
        static double Oi(Premium t)=>t.Valid?(double)t.Oi:none;
        static double Vol(Premium t)=>t.Valid?(double)t.Volume:none;
        Premium[] ListAt(int code)
        {
            if(!d.Chain.TryGetValue(code,out var values)||values.Length<r||!values[j].Valid)return [];
            List<Premium> found=new(15);
            for(int p=j;p>=0&&found.Count<15;p--)if(values[p].Valid)found.Add(values[p]);
            return found.ToArray();
        }
        double At(int code)=>d.Chain.TryGetValue(code,out var qs)&&qs.Length>=r?Close(qs[j]):none;
        static double Flow(Premium[] q)=>q.Length<2?none:Vol(q[0])/(q.Skip(1).Average(Vol)+1);
        static double OiMove(Premium[] q)=>q.Length<11?none:(Oi(q[0])-Oi(q[10]))/(Oi(q[10])+1);
        var a=ListAt(w*k);var b=ListAt(-w*k);
        var bar=a[0];var opp=b.FirstOrDefault();
        double price=Close(bar),bc=Close(opp);
        double lc=At(w*(k-100)),hc=At(w*(k+100)),delta=(lc-hc)*w/200;
        Put(w);Put(r);Put(d.DaysToExpiry);Put(regime);Put((double)Math.Round(eff,4));Put(rng);
        Put(price); Put((double)(bar.High-bar.Low)/price);
        Put((price-(double)bar.Low)/((double)(bar.High-bar.Low)+.05));
        Put(a.Take(11).Average(t=>(double)(t.High-t.Low))/price);
        Put(Math.Log(1+Vol(bar)));Put(Math.Log(1+Oi(bar)));Put(Flow(a));Put(OiMove(a));
        Put(w*(C-k)/100);Put(Math.Log((Oi(bar)+1)/(Oi(opp)+1)));
        Put(Math.Log((Vol(bar)+1)/(Vol(opp)+1)));Put(Flow(b));Put(OiMove(b));
        Put((lc+hc-2*price)/rng);
        Put((lc+hc-2*price-At(-w*(k-100))-At(-w*(k+100))+2*bc)/rng);
        Put((price-bc-w*(C-k))/rng);Put((price+bc)/rng);Put(delta);
        double impulse=none;
        foreach(var i in Windows.AsSpan(0,3))
        {
            double pc=a.Length>i?Close(a[i]):none,pb=b.Length>i?Close(b[i]):none;
            double move=w*(C-(double)bars[j-i].Close);
            Put((price-pc)/rng);Put((price-pc+bc-pb)/rng);
            Put((price-pc-bc+pb-move)/rng);
            Put((price-pc-move*Math.Clamp(delta,.2,.85))/rng);
            if(i==1)impulse=(price-pc-.5*move)/rng;
        }

        foreach(var i in Windows)
        {
            double Ratio(double[]? prices)=>prices is null||prices.Length<r||!(prices[j]>0&&prices[j-i]>0)
                ?none:(prices[j]/prices[j-i]-1)*w*C/rng;
            var move=w*(C-(double)bars[j-i].Close)/rng;
            var all=Stocks.Select(t=>Ratio(d.Stocks.GetValueOrDefault(t))).ToArray();
            var mean=all.Average();
            Put(move);Put(Ratio(d.Nifty)-move);
            Put(all.Average(p=>double.IsNaN(p)?none:Math.Sign(p)));Put(mean-move);
            Put(all[..3].Average()-move);Put(all[5..7].Average()-move);
            Put(Math.Sqrt(all.Average(v=>(v-mean)*(v-mean))));
            var past=bars[(r-i)..r];
            Put(w*(C-(double)past.Average(a=>a.Close))/rng);
            Put(w*(2*C-(double)past.Max(a=>a.High)-(double)past.Min(a=>a.Low))/rng);
        }
        Put(w*(C-(double)bars[j].Open)/rng);Put(w*(C-(double)bars[0].Open)/rng);
        Put(w*(2*C-(double)bars[..r].Max(t=>t.High)-(double)bars[..r].Min(t=>t.Low))/rng);
        Put(MeanRange(3)/rng);Put(impulse);Put((price+bc)/rng/Math.Sqrt(d.DaysToExpiry));
        if(n!=Names.Length)throw new InvalidOperationException("Feature shape.");
        return f;
    }
}
