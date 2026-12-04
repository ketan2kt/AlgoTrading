namespace TradingSystem.Application.Execution;

public sealed record HistoricalActualTradeReference(string Symbol, DateTimeOffset EntryAtUtc,
    DateTimeOffset ExitAtUtc, decimal EntryPrice, decimal ExitPrice, int Quantity,
    decimal GrossPnl, decimal Costs, decimal NetPnl);

public sealed record HistoricalActualTradeParityResult(bool Passed, int ActualPositions,
    int ReplayPositions, decimal ActualNetPnl, decimal ReplayNetPnl,
    IReadOnlyList<string> Differences);

// Independent baseline validation, never a source of simulated entries/fills.
// Matching aggregate P&L is insufficient: compensating per-trade errors fail.
public static class HistoricalActualTradeParity
{
    public static HistoricalActualTradeParityResult Evaluate(
        IReadOnlyList<HistoricalActualTradeReference> actual, HistoricalReplayResult replay)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(replay);
        var differences = new List<string>();
        var positions = replay.CompletedPositions;
        if (actual.Count == 0) differences.Add("No actual reference trades supplied.");
        if (replay.MissingEntryQuoteCount != 0 || replay.MissingExitQuoteCount != 0 ||
            replay.UnsupportedPartialCount != 0)
            differences.Add("Replay has unsupported execution; a prefix is not full-session parity.");
        string Key(string symbol, DateTimeOffset at) => symbol + "|" +
            (at.ToUnixTimeSeconds() / 60).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var expected = actual.GroupBy(x => Key(x.Symbol,x.EntryAtUtc)).ToArray();
        var modeled = positions.GroupBy(x => Key(x.Symbol,x.EntryAtUtc)).ToArray();
        foreach (var group in expected)
        {
            var found = modeled.SingleOrDefault(x => x.Key == group.Key);
            if (group.Count() != 1 || found is not null && found.Count() != 1)
            { differences.Add(group.Key + ": ambiguous duplicate position."); continue; }
            if (found is null) { differences.Add(group.Key + ": actual trade missing from replay."); continue; }
            var a = group.Single(); var b = found.Single();
            void Different(bool changed,string field) { if(changed) differences.Add(group.Key + ": " + field + " differs."); }
            Different(a.Quantity != b.Quantity,"quantity");
            // PostgreSQL timestamps store microseconds; the raw .NET capture
            // clock can retain a final 100ns digit that was never persisted.
            Different(a.EntryAtUtc.UtcTicks / 10 != b.EntryAtUtc.UtcTicks / 10,"entry timestamp");
            Different(a.ExitAtUtc.UtcTicks / 10 != b.ExitAtUtc.UtcTicks / 10,"exit timestamp");
            Different(a.EntryPrice != b.EntryPrice,"entry price");
            Different(a.ExitPrice != b.ExitPrice,"exit price");
            Different(decimal.Round(a.GrossPnl,2) != decimal.Round(b.GrossPnl,2),"gross P&L");
            Different(decimal.Round(a.Costs,2) != decimal.Round(b.Costs,2),"costs");
            Different(decimal.Round(a.NetPnl,2) != decimal.Round(b.NetPnl,2),"net P&L");
            Different(decimal.Round(a.GrossPnl-a.Costs-a.NetPnl,2) != 0m,"actual ledger arithmetic");
        }
        foreach (var group in modeled.Where(g => expected.All(x => x.Key != g.Key)))
            differences.Add(group.Key + ": replay-only trade absent from actual ledger.");
        return new(differences.Count == 0,actual.Count,positions.Count,
            actual.Sum(x=>x.NetPnl),replay.NetPnl,differences);
    }
}
