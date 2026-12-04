using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

// Durable read-only diagnostics for the production context. No alternate policy,
// threshold search, inferred missing bars, or production settings changes.
internal static class MarketContextStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static void Run(string directory, string date, string output)
    {
        using var charts = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"chart-inputs.json")));
        var ledgerPath = Path.Combine(directory,$"trades-{date}.json");
        using var ledger = File.Exists(ledgerPath) ? JsonDocument.Parse(File.ReadAllText(ledgerPath)) : null;
        JsonElement[] recordedTrades = ledger?.RootElement.GetProperty("trades").EnumerateArray().ToArray() ?? [];
        var day = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture);
        var records = new List<object>();
        var timelines = new List<object>();
        foreach (var market in new[]{"nifty","bank-nifty","sensex"})
        {
            var bars = charts.RootElement.GetProperty(market).GetProperty("candles").EnumerateArray()
                .Where(c=>c.GetProperty("isClosed").GetBoolean()).Select(c=>new StrategyPriceBar(
                    c.GetProperty("openTimeUtc").GetDateTimeOffset(),c.GetProperty("open").GetDecimal(),
                    c.GetProperty("high").GetDecimal(),c.GetProperty("low").GetDecimal(),c.GetProperty("close").GetDecimal()))
                .Where(b=>DateOnly.FromDateTime(b.OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime)==day &&
                    TimeOnly.FromDateTime(b.OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime) is var time && time>=new TimeOnly(9,15)&&time<new TimeOnly(15,30))
                .OrderBy(b=>b.OpenTimeUtc).ToArray();
            for(var n=1;n<=bars.Length;n++)
                timelines.Add(new{market,context=SharedMarketContextPolicy.Analyze(bars.Take(n).ToArray())});
            foreach(var trade in recordedTrades
                .Where(t=>t.GetProperty("market").GetString()!.Replace("-","").Equals(market.Replace("-",""),StringComparison.OrdinalIgnoreCase)))
            {
                var strategy=trade.GetProperty("strategy").GetString()!;
                if(strategy.StartsWith("Hero Zero|",StringComparison.Ordinal)||strategy.StartsWith("Expansion Pair|",StringComparison.Ordinal)) continue;
                var at=trade.GetProperty("openedAtUtc").GetDateTimeOffset();
                if(bars.Length==0 || at>bars[^1].OpenTimeUtc.AddMinutes(2)) continue;
                var prior=bars.Where(b=>b.OpenTimeUtc.AddMinutes(1)<=at).ToArray();
                var context=SharedMarketContextPolicy.Analyze(prior);
                var symbol=trade.GetProperty("symbol").GetString()!;
                var direction=symbol.EndsWith("CE",StringComparison.Ordinal)?Direction.Buy:Direction.Sell;
                var admission=market=="bank-nifty"
                    ? SharedMarketContextPolicy.Select(context,prior,direction,EntryStrategyFamily.Breakout)
                    : new MarketContextAdmission(true,0,["Nifty/Sensex production selection is unchanged; context is descriptive only."]);
                if(market=="bank-nifty"&&!admission.Permitted&&SharedMarketContextPolicy.HasCompletedBreakoutRetest(prior,direction))
                    admission=new(true,0,[.. context.Evidence,"Completed breakout/retest confirmed; Bank entry and risk gates still apply."]);
                records.Add(new{market,tradeId=trade.GetProperty("tradeId").GetString(),at,symbol,strategy,
                    actualNet=trade.GetProperty("netRealisedPnl").GetDecimal(),context,admission});
            }
        }
        File.WriteAllText(output,JsonSerializer.Serialize(new{date,version=SharedMarketContextPolicy.Version,ledgerAvailable=ledger is not null,
            scope="Causal context diagnostics only. A missing ledger omits recorded-entry classifications, not the native-bar timelines. The legacy Bank breakout-admission diagnostic is not the complete entry path. No replacement-entry portfolio or financial benefit is inferred here; use the chronological replay comparison.",records,timelines},JsonOptions));
    }
}
