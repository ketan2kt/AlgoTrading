using System.Text.Json;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record ConfidenceFactor(string Name, int Weight, int? Points, string Evidence);

// An immutable entry-time research label. The score is NOT a probability or an input to admission.
public sealed record EntryConfidence(string Version, string Profile, DateTimeOffset CapturedAtUtc,
    int Score, int Coverage, IReadOnlyList<ConfidenceFactor> Factors)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static EntryConfidence? Read(string? json, bool fromProposal = false)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var node = document.RootElement;
            if (fromProposal && (node.ValueKind != JsonValueKind.Object ||
                !node.TryGetProperty("optionProposal", out node) || node.ValueKind != JsonValueKind.Object ||
                !node.TryGetProperty("entryConfidence", out node))) return null;
            var saved = node.Deserialize<EntryConfidence>(Json);
            return saved is { Version: "v1", Score: >= 0 and <= 100, Coverage: > 0 and <= 100, Factors.Count: > 0 }
                && saved.CapturedAtUtc != default && !string.IsNullOrWhiteSpace(saved.Profile)
                && saved.Factors.All(f => f is { Weight: > 0 and <= 100 } &&
                    (f.Points is null || f.Points >= 0 && f.Points <= f.Weight)) ? saved : null;
        }
        catch (JsonException) { return null; }
    }
}

public static class EntryConfidenceReview
{
    // Normalise only over observed inputs. Publish the denominator as evidence coverage.
    private static EntryConfidence Build(string profile, DateTimeOffset at, params ConfidenceFactor[] factors)
    {
        var coverage = factors.Where(f => f.Points.HasValue).Sum(f => f.Weight);
        var score = (int)decimal.Round(100m * factors.Sum(f => f.Points ?? 0) / coverage, 0, MidpointRounding.AwayFromZero);
        return new("v1", profile, at.ToUniversalTime(), score, coverage, factors);
    }

    private static ConfidenceFactor Factor(string name, int weight, decimal? fraction, string evidence) =>
        fraction is { } value
            ? new(name, weight, (int)decimal.Round(weight * Math.Clamp(value, 0m, 1m), 0, MidpointRounding.AwayFromZero), evidence)
            : new(name, weight, null, "Not available at entry");

    public static EntryConfidence Intraday(string market, DateTimeOffset at, DateTimeOffset candleEnd,
        Direction side, MarketStructureQualitySnapshot? structure, MarketStateAssessmentV2? state,
        PressureWindow? pressure, PremiumResponseResult? premium, decimal entry, decimal stop,
        decimal target, int units, decimal? bid, decimal? ask, decimal? roomAtr = null)
    {
        var chart = structure is { State: not MarketStructureQualityState.Unavailable } ? structure : null;
        var context = state is { State: not IntradayMarketStateV2.Unavailable } ? state : null;
        var bias = chart?.ObservedBias ?? context?.Bias;
        var maturity = chart?.MoveMaturityAtr ?? context?.MoveMaturityAtr;
        var room = chart?.RoomToRiskRatio;
        var quality = chart?.TrendQuality ?? context?.DirectionalEfficiency;
        decimal? sidePressure = pressure != null && pressure.QualifiedAt(candleEnd) &&
            (pressure.Market == null || pressure.Market == market) && candleEnd <= at &&
            at - candleEnd <= FuturesPressureEntryPolicy.Validity
            ? side == Direction.Buy ? pressure.Buy : 100 - pressure.Buy : null;
        var response = premium is { Unavailable: null, Window.RequiredGain: > 0m } &&
            premium.Window.EndUtc == candleEnd && candleEnd <= at ? premium.Gain / premium.Window.RequiredGain : null;
        return Build("Intraday", at,
            Factor("Direction & structure", 20, bias == null ? null : bias == side ? .5m + quality / 2 : 0m,
                $"{(side == Direction.Buy ? "CE" : "PE")} vs {bias} bias · quality {quality:P0}"),
            Factor("Entry timing", 15, 1m - maturity / 3m, $"Move already travelled {maturity:F2} ATR"),
            Factor("Pressure", 15, (sidePressure - 35m) / 30m, $"{sidePressure:F0}% on the trade side · {pressure?.Provider}"),
            room.HasValue
                ? Factor("Room to next level", 15, room / 1.5m, $"{room:F2}R to opposing structure")
                : Factor("Room to next level", 15, roomAtr / 1.5m, $"{roomAtr:F2} ATR to opposing structure"),
            Factor("Premium response", 15, response / 2m, $"{response:F2}× required premium move"),
            Factor("Market conditions", 10, context == null ? null : 1m - (context.DirectionFlipRate + context.VwapCrossRate) / 2m,
                $"{context?.State} · flips {context?.DirectionFlipRate:P0} · VWAP crosses {context?.VwapCrossRate:P0}"),
            Reward(10, market, entry, stop, target, units, bid, ask));
    }

    private static ConfidenceFactor Reward(int weight, string market, decimal entry, decimal stop,
        decimal target, int units, decimal? bid, decimal? ask)
    {
        var exchange = market == "sensex" ? "BSE" : "NSE";
        decimal Cost(decimal exit) => PaperTradingCostModel.CalculateOptionCharges([
            new(PaperOptionTransactionSide.Buy, entry, units),
            new(PaperOptionTransactionSide.Sell, exit, units)], exchange).Total;
        if (units <= 0 || entry <= stop || stop <= 0 || target <= entry)
            return Factor("Reward vs risk", weight, 0m, "No positive planned reward or risk");
        var spread = bid is > 0 && ask >= bid ? ask.Value - bid.Value : 0m;
        var risk = (entry - stop) * units + Cost(stop);
        var net = (target - entry) * units - Cost(target);
        var ratio = net / risk;
        var drag = spread * units / risk;
        return Factor("Reward vs risk", weight, ratio - drag,
            $"{ratio:F2}R planned after charges · " + (bid is > 0 && ask >= bid ? $"spread {drag:F2}R" : "spread unknown"));
    }

    public static EntryConfidence Pair(string profile, DateTimeOffset at, HeroZeroCandidate leg, HeroZeroCandidate other)
    {
        var balance = Math.Min(leg.Premium, other.Premium) / Math.Max(.01m, Math.Max(leg.Premium, other.Premium));
        return Build(profile, at,
            Factor("Contract quality", 50, leg.Score, $"{leg.OptionType} premium fit, depth, volume and open interest"),
            Factor("Partner quality", 30, other.Score, $"{other.OptionType} contract rank"),
            Factor("Pair balance", 20, balance, $"Lower premium is {balance:P0} of higher"));
    }

    public static EntryConfidence Swing(string market, DateTimeOffset at, SwingPendingSetup setup,
        SwingExecutableQuote quote, decimal entry, decimal stop, decimal target, int units)
    {
        var depth = (decimal)Math.Min(quote.AskSize, quote.BidSize) / Math.Max(1, units);
        var discount = setup.Reference is > 0 ? (setup.Reference - quote.Ask) / setup.Reference : null;
        return Build("Swing", at,
            Factor("Entry vs reference", 35, .5m + discount * 5m, $"Ask discount {discount:P1} to locked reference"),
            Factor("Two-sided depth", 35, depth / 2m, $"{depth:F1}× entry units"),
            Reward(30, market, entry, stop, target, units, quote.Bid, quote.Ask));
    }
}
