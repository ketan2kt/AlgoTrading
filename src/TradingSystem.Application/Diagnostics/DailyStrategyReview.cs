using System.Text.Json;

namespace TradingSystem.Application.Diagnostics;

public sealed record DailyStrategyBucket(string Name, int Trades, int Wins, int Losses,
    decimal Gross, decimal Costs, decimal Net, decimal WorstNet);

public sealed record DailyStrategyEntry(Guid TradeId, string Market, string Symbol,
    DateTimeOffset? At, string Setup, string Regime, string Sequence, string? Side,
    string[]? AlreadyOpen, int? ConfiguredUnits, decimal? AdvisoryFraction,
    int? ApprovedUnits, int? FilledUnits, decimal? PlannedRisk, string SizeStatus,
    decimal? ClosedNet)
{
    public bool FullSizeDespiteSuggestion => AdvisoryFraction is > 0m and < 1m &&
        ConfiguredUnits is > 0 && FilledUnits == ConfiguredUnits;
}

public sealed record DailyStrategyReview(DailyStrategyBucket Regular, DailyStrategyBucket Other,
    IReadOnlyList<DailyStrategyBucket> BySetup, IReadOnlyList<DailyStrategyBucket> BySequence,
    IReadOnlyList<DailyStrategyBucket> ByExposure, IReadOnlyList<DailyStrategyEntry> Entries,
    string? ExposureWarning, int UnverifiedSizes, int SizeMismatches)
{
    public int FullDespiteSuggestionCount => Entries.Count(e => e.FullSizeDespiteSuggestion);
}

// Compare recorded entry fills, not current quantities or final exit sizes.
// Only completed regular positions contribute to results. Open positions still count as exposure.
public static class DailyStrategyReviewBuilder
{
    private const string Unknown = "Unverified";

    public static DailyStrategyReview Build(IReadOnlyList<DailyCapitalTrade> positions,
        IReadOnlyDictionary<Guid, DailyEntryReceipt> receipts, bool allMarkets,
        bool missingEntries = false)
    {
        var regular = positions.Where(p => IsRegular(p.Trade)).ToArray();
        var rows = regular.Select(p =>
        {
            var fills = p.Events.Where(e => e.Kind == "Entry").Take(2).ToArray();
            var fill = p.EvidenceComplete && fills.Length == 1 && fills[0].Units > 0 &&
                (p.Trade.ClosedAtUtc is null || fills[0].At <= p.Trade.ClosedAtUtc) ? fills[0] : null;
            return (Trade: p.Trade, Fill: fill, Side: Side(p.Trade.Symbol));
        }).OrderBy(p => p.Fill?.At).ThenBy(p => p.Trade.TradeId).ToArray();
        var warning = !allMarkets ? "Select all three indexes to verify overlapping positions."
            : missingEntries || rows.Any(p => p.Fill is null || p.Side is null)
                ? "Incomplete entry times or option sides. Cross-index overlap is unverified." : null;
        var entries = new List<DailyStrategyEntry>();
        foreach (var row in rows)
        {
            var (trade, fill, side) = row;
            var market = Market(trade);
            var detail = ReadReceipt(receipts.GetValueOrDefault(trade.TradeId));
            var setup = detail.Setup ?? (trade.Strategy == "NiftyAutomation" ? Unknown : trade.Strategy);
            string sequence = Unknown;
            string[]? peers = null;
            if (fill is not null)
            {
                var others = rows.Where(p => p.Trade.TradeId != trade.TradeId && Market(p.Trade) == market).ToArray();
                if (!missingEntries && others.All(p => p.Fill is not null && p.Fill.At != fill.At))
                {
                    var previous = others.Where(p => p.Fill!.At < fill.At).LastOrDefault().Trade;
                    sequence = previous is null ? "First" :
                        previous.ClosedAtUtc is null || previous.ClosedAtUtc > fill.At ? "Concurrent" :
                        previous.NetRealisedPnl > 0 ? "After win" :
                        previous.NetRealisedPnl < 0 ? "After loss" : "After flat";
                }
                if (warning is null && !rows.Any(p => Market(p.Trade) != market &&
                    p.Side == side && p.Fill!.At == fill.At))
                    peers = rows.Where(p => Market(p.Trade) != market && p.Side == side &&
                            p.Fill!.At < fill.At && (p.Trade.ClosedAtUtc is null || p.Trade.ClosedAtUtc > fill.At))
                        .Select(p => Market(p.Trade)).Distinct().Order().ToArray();
            }
            var size = fill is null || detail.Approved is null ? Unknown :
                detail.Approved != fill.Units || detail.Approved > detail.Configured ||
                (detail.LotSize is > 0 && fill.Units % detail.LotSize != 0) ? "Mismatch" : "Matched";
            entries.Add(new(trade.TradeId, market, trade.Symbol, fill?.At, setup, detail.Regime ?? Unknown,
                sequence, side, peers, detail.Configured, detail.Fraction, detail.Approved,
                fill?.Units, detail.Risk, size, trade.ClosedAtUtc is null ? null : trade.NetRealisedPnl));
        }

        var closed = regular.Select(p => p.Trade).Where(t => t.ClosedAtUtc.HasValue)
            .ToDictionary(t => t.TradeId);
        DailyStrategyBucket[] Group(Func<DailyStrategyEntry,string> key) =>
            entries.Where(e => e.ClosedNet.HasValue).GroupBy(key)
                .Select(g => Total(g.Key, g.Select(e => closed[e.TradeId])))
                .OrderBy(g => g.Name, StringComparer.Ordinal).ToArray();
        return new(Total("Regular", closed.Values),
            Total("Other", positions.Select(p => p.Trade).Where(t => t.ClosedAtUtc.HasValue && !IsRegular(t))),
            Group(e => $"{e.Market} · {e.Setup} · {e.Regime}"),
            Group(e => $"{e.Market} · {e.Sequence}"),
            Group(e => e.AlreadyOpen is null ? Unknown : e.AlreadyOpen.Length == 0
                ? "No same-side overlap" : e.Sequence == "After win" ? "Overlap after win"
                : e.Sequence == Unknown ? "Overlap · prior unknown" : "Other same-side overlap"),
            entries, warning, entries.Count(e => e.SizeStatus == Unknown),
            entries.Count(e => e.SizeStatus == "Mismatch"));
    }

    private static DailyStrategyBucket Total(string name, IEnumerable<DailyTradingTrade> trades)
    {
        var rows = trades.ToArray();
        return new(name, rows.Length, rows.Count(t => t.NetRealisedPnl > 0),
            rows.Count(t => t.NetRealisedPnl < 0), rows.Sum(t => t.GrossPnl),
            rows.Sum(t => t.Costs), rows.Sum(t => t.NetRealisedPnl),
            rows.Length == 0 ? 0 : rows.Min(t => t.NetRealisedPnl));
    }

    private static string Market(DailyTradingTrade t) =>
        t.Market.Replace("-", "").Replace(" ", "").ToUpperInvariant() switch
        {
            "BANKNIFTY" => "Bank Nifty", "SENSEX" => "Sensex", "NIFTY" => "Nifty", _ => t.Market
        };

    private static bool IsRegular(DailyTradingTrade t) =>
        Market(t) is "Nifty" or "Bank Nifty" or "Sensex" &&
        !t.Strategy.StartsWith("Research|", StringComparison.OrdinalIgnoreCase) &&
        !t.Strategy.StartsWith("Hero Zero|", StringComparison.OrdinalIgnoreCase) &&
        !t.Strategy.StartsWith("PaperOnly|", StringComparison.OrdinalIgnoreCase) &&
        !t.Strategy.StartsWith("Expansion Pair|", StringComparison.OrdinalIgnoreCase);

    private static string? Side(string symbol) => symbol.EndsWith("CE", StringComparison.OrdinalIgnoreCase)
        ? "CE" : symbol.EndsWith("PE", StringComparison.OrdinalIgnoreCase) ? "PE" : null;

    private sealed record Receipt(string? Setup = null, string? Regime = null, int? Configured = null,
        decimal? Fraction = null, int? Approved = null, decimal? Risk = null, int? LotSize = null);

    private static Receipt ReadReceipt(DailyEntryReceipt? receipt)
    {
        if (receipt is null || string.IsNullOrWhiteSpace(receipt.Json)) return new();
        try
        {
            using var doc = JsonDocument.Parse(receipt.Json);
            static JsonElement Get(JsonElement obj, string key)
            {
                if (obj.ValueKind == JsonValueKind.Object)
                    foreach (var item in obj.EnumerateObject())
                        if (item.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) return item.Value;
                return default;
            }
            static string? Label(JsonElement value) =>
                value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;
            static int? Units(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var n) && n > 0 ? n : null;
            static decimal? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
                value.TryGetDecimal(out var n) && n > 0 ? n : null;
            var root = doc.RootElement;
            var detail = Get(root, "entryReview");
            var risk = Get(root, "riskBudget");
            var lotSize = Units(Get(detail, "lotSize"));
            var lots = Units(Get(detail, "configuredLots"));
            var fraction = Number(Get(detail, "advisoryFraction")) ??
                Number(Get(Get(root, "professionalPlan"), "quantityFraction"));
            return new(Label(Get(detail, "setup")) ?? Label(Get(root, "entryRoute")) ?? Label(Get(root, "strategyId")),
                Label(Get(detail, "regime")),
                (long?)lotSize * lots <= int.MaxValue ? lotSize * lots : null,
                fraction <= 1m ? fraction : null,
                Units(Get(detail, "approvedUnits")) ?? Units(Get(risk, "quantity")),
                Number(Get(detail, "plannedRisk")) ?? Number(Get(risk, "plannedLoss")), lotSize);
        }
        catch (JsonException) { return new(); }
    }
}
