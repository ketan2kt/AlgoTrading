using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Regime;
using TradingSystem.Application.Strategies;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;

// Runs the compiled entry-selection components on causal native chart inputs.
// Can run unchanged against a preserved baseline Application/Domain package.
// No fills, portfolio state, synthetic futures prices, or hypothetical P&L.
internal static class EntrySelectionStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static void Run(string directory,string date,string output)
    {
        using var charts=JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"chart-inputs.json")));
        var day=DateOnly.Parse(date,CultureInfo.InvariantCulture);
        var start=new DateTimeOffset(day.ToDateTime(new TimeOnly(9,15)),TimeSpan.FromHours(5.5));
        var results=new List<object>();
        foreach(var market in new[]{"nifty","bank-nifty","sensex"})
        {
            var doc=charts.RootElement.GetProperty(market);
            var history=doc.GetProperty("candles").EnumerateArray().Where(c=>c.GetProperty("isClosed").GetBoolean())
                .Select(c=>new StrategyPriceBar(c.GetProperty("openTimeUtc").GetDateTimeOffset(),c.GetProperty("open").GetDecimal(),
                    c.GetProperty("high").GetDecimal(),c.GetProperty("low").GetDecimal(),c.GetProperty("close").GetDecimal())).OrderBy(b=>b.OpenTimeUtc).ToArray();
            var session=history.Where(b=>b.OpenTimeUtc>=start&&b.OpenTimeUtc<start.AddHours(6.25)).ToArray();
            var volumes=doc.GetProperty("futuresVolume").EnumerateArray().Where(v=>v.GetProperty("isClosed").GetBoolean())
                .Select(v=>new SensexFutureVolumeBar(v.GetProperty("openTimeUtc").GetDateTimeOffset(),v.GetProperty("volume").GetInt64()))
                .Where(v=>v.OpenTimeUtc>=start&&v.OpenTimeUtc<start.AddHours(6.25)).OrderBy(v=>v.OpenTimeUtc).ToArray();
            var previousClose=history.LastOrDefault(b=>b.OpenTimeUtc<start)?.Close;
            var portfolio=IndexStrategyPortfolio.Create(new(){EnforceDailyTradeLimits=false},new());
            var regimeEngine=new MarketRegimeEngine(new());
            PersistentDirectionalThesisV1? thesis=null;
            for(var n=12;n<=session.Length;n++)
            {
                var bars=session.Take(n).ToArray();var latest=bars[^1];var at=latest.OpenTimeUtc.AddMinutes(1);
                var future=volumes.Where(v=>v.OpenTimeUtc<=latest.OpenTimeUtc).ToArray();
                Direction? direction=null;string? strategy=null;decimal confidence=0;IReadOnlyList<string> reasons=[];
                if(market=="nifty")
                {
                    // Calculate consumes timestamp/volume only from this argument.
                    // Zero OHLC is deliberately not presented as futures price history.
                    var features=NiftySignalFeaturePolicy.Calculate(bars,future.Select(v=>new StrategyPriceBar(v.OpenTimeUtc,0,0,0,0,v.Volume)).ToArray(),new(9,30));
                    if(features is null||previousClose is null)continue;
                    var regime=regimeEngine.Evaluate(new(new Guid("4abfbe76-6178-4457-a208-645111a45117"),latest.OpenTimeUtc,latest.Close,previousClose.Value,bars[0].Open,
                        features.OpeningRangeHigh,features.OpeningRangeLow,features.Vwap,features.FastEma,features.SlowEma,features.AtrPercent,features.RelativeFuturesVolume,1m,true));
                    var recent=bars.TakeLast(30).ToArray();
                    var context=new StrategyEvaluationContext(Guid.Empty,at,latest.Close,features.OpeningRangeHigh,features.OpeningRangeLow,
                        features.RelativeFuturesVolume,regime.Regime,regime.DirectionalBias,regime.Confidence,regime.TradingPermitted,true,null,0)
                    {RelaxedNiftyEntries=true,Vwap=features.Vwap,FastEma=features.FastEma,SlowEma=features.SlowEma,AtrPercent=features.AtrPercent,
                        RecentCandles=recent,MarketStructure=MarketStructureAnalyzer.Analyze(recent)};
                    var result=portfolio.EvaluateDetailed(context);
                    direction=result.Signal?.Direction;strategy=result.Signal?.StrategyId;confidence=result.Signal?.Confidence??0;
                    reasons=result.Signal?.SupportingReasons??result.FailedConditions;
                }
                else
                {
                    var candles=bars.Select(b=>new Candle(Guid.NewGuid(),Guid.Empty,b.OpenTimeUtc,60,b.Open,b.High,b.Low,b.Close,0,"OfflineNative",null)).ToArray();
                    var primary=market=="bank-nifty"?IndexMomentumBreakoutPolicy.EvaluateBankNifty(candles):IndexMomentumBreakoutPolicy.Evaluate(candles);
                    direction=primary.Direction;confidence=primary.Confidence;reasons=primary.Reasons;strategy="Bank index directional breakout";
                    if(market=="sensex")
                    {
                        var confirmation=SensexFutureConfirmationPolicy.Evaluate(bars,future.TakeLast(40).ToArray());
                        var fast=TechnicalIndicators.ExponentialMovingAverage(bars.Select(b=>b.Close).ToArray(),9);
                        var slow=TechnicalIndicators.ExponentialMovingAverage(bars.Select(b=>b.Close).ToArray(),Math.Min(21,bars.Length));
                        thesis=PersistentDirectionalThesisAnalyzerV1.Analyze(bars,confirmation.Vwap,bars.Take(3).Max(b=>b.High),bars.Take(3).Min(b=>b.Low),thesis);
                        if(!confirmation.Ready)continue;
                        var selection=SensexEntrySelectionPolicy.Evaluate(new(primary.Direction,primary.Confidence,"Index momentum breakout",primary.Reasons),bars,
                            SensexSetupLifecyclePolicy.Evaluate(bars),thesis,MarketStateRouterV2.Analyze(bars,confirmation.Vwap,fast,slow),confirmation.Vwap,fast,slow,false);
                        direction=selection.Candidate.Direction;strategy=selection.Candidate.Strategy;confidence=selection.Candidate.Confidence;reasons=selection.Candidate.Reasons;
                    }
                }
                results.Add(new{market,at,direction,strategy,confidence,reasons});
            }
        }
        File.WriteAllText(output,JsonSerializer.Serialize(new{date,
            applicationSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(typeof(HistoricalPortfolioReplay).Assembly.Location))),
            scope="Entry-selection scan only, flat inventory and no cooldown/trade counts. Explicit identical strategy defaults in both arms; causal native spot/futures-volume exports, no original policy receipt parity or executed P&L. Sensex thesis starts neutral. Later admission/risk gates remain outside this scan.",results},JsonOptions));
    }
}
