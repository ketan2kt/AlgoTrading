using System.Text.Json;
using TradingSystem.Application.Execution;

internal static class ActualReplayParityStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static void Run(string ledgerPath,string market,string replayPath,string output)
    {
        using var ledger=JsonDocument.Parse(File.ReadAllText(ledgerPath));
        using var replay=JsonDocument.Parse(File.ReadAllText(replayPath));
        string Normalize(string value)=>value.Replace("-","").ToUpperInvariant();
        var trades=ledger.RootElement.GetProperty("trades").EnumerateArray().Where(t=>
            Normalize(t.GetProperty("market").GetString()!)==Normalize(market) &&
            t.GetProperty("closedAtUtc").ValueKind==JsonValueKind.String &&
            !t.GetProperty("strategy").GetString()!.StartsWith("Hero Zero|",StringComparison.Ordinal) &&
            !t.GetProperty("strategy").GetString()!.StartsWith("Expansion Pair|",StringComparison.Ordinal)).ToArray();
        var references=trades.Select(t=>new HistoricalActualTradeReference(
            t.GetProperty("symbol").GetString()!,t.GetProperty("openedAtUtc").GetDateTimeOffset(),
            t.GetProperty("closedAtUtc").GetDateTimeOffset(),t.GetProperty("entryPrice").GetDecimal(),
            t.GetProperty("exitOrCurrentPrice").GetDecimal(),t.GetProperty("quantity").GetInt32(),
            t.GetProperty("grossPnl").GetDecimal(),t.GetProperty("costs").GetDecimal(),
            t.GetProperty("netRealisedPnl").GetDecimal())).ToArray();
        var root=replay.RootElement;
        if(root.TryGetProperty("reports",out var reports)) root=reports[0];
        var result=root.GetProperty("result").Deserialize<HistoricalReplayResult>()!;
        var parity=HistoricalActualTradeParity.Evaluate(references,result);
        File.WriteAllText(output,JsonSerializer.Serialize(new{market,ledgerPath,replayPath,
            scope="Normal-position actual-ledger parity only. No actual trades seeded into simulation; a failed baseline forbids a verified improvement claim.",
            parity,verifiedImprovement=(decimal?)null},JsonOptions));
        Console.WriteLine($"{market} baseline parity: {(parity.Passed?"PASS":"FAIL")}; actual {parity.ActualNetPnl:F2}, replay {parity.ReplayNetPnl:F2}; {parity.Differences.Count} differences. Verified improvement unavailable unless baseline passes.");
    }
}
