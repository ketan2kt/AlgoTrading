using TradingSystem.Application.Strategies;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record HeroZeroCandidate(
    Guid InstrumentId, string Symbol, string OptionType, decimal Strike, DateOnly Expiry,
    int LotSize, decimal Premium, decimal Bid, decimal Ask, decimal? SpreadPercent,
    decimal Volume, decimal OpenInterest, decimal OpenInterestChange, decimal Score)
{
    public bool MarketDepthAvailable => Bid > 0m && Ask >= Bid;
}

public sealed record HeroZeroLegSnapshot(
    Guid PositionId, string Symbol, string OptionType, decimal Strike, int Quantity,
    decimal EntryPremium, decimal CurrentPremium, decimal StopPremium, string Status,
    decimal UnrealisedPnl, decimal? RealisedPnl);

public sealed record HeroZeroMonitorSnapshot(
    string Market, bool IsExpirySession, DateOnly? Expiry, string Status, string Explanation,
    DateTimeOffset ObservedAtUtc, decimal? SpotPrice, HeroZeroCandidate? CallCandidate,
    HeroZeroCandidate? PutCandidate, IReadOnlyList<HeroZeroLegSnapshot> ActiveLegs,
    decimal CombinedEntryCost, decimal CombinedCurrentValue, decimal CombinedPnl);

public interface IHeroZeroMonitorReader
{
    HeroZeroMonitorSnapshot GetSnapshot(string market);
}

public sealed record HeroZeroCandidateInput(
    Guid InstrumentId, string Symbol, string OptionType, decimal Strike, DateOnly Expiry,
    int LotSize, decimal Premium, decimal Bid, decimal Ask, decimal Volume,
    decimal OpenInterest, decimal OpenInterestChange);

public sealed record HeroZeroCandidatePair(HeroZeroCandidate Call, HeroZeroCandidate Put);

public static class HeroZeroCandidatePolicy
{
    public static HeroZeroCandidate? Select(IReadOnlyCollection<HeroZeroCandidateInput> candidates,
        string optionType, decimal targetPremium, decimal maximumSpreadPercent,
        decimal? spot = null, decimal? maximumStrikeDistance = null)
        => Rank(candidates, optionType, targetPremium, maximumSpreadPercent, spot, maximumStrikeDistance).FirstOrDefault();

    // Prices are the actual candidate entry premiums (ask when available), not
    // independently sampled leg peaks or a fabricated midpoint.
    public static bool IsBalancedPair(HeroZeroCandidate? call, HeroZeroCandidate? put, decimal maximumImbalancePercent)
    {
        if (call is null || put is null || maximumImbalancePercent is < 0m or > 100m ||
            call.OptionType != "CE" || put.OptionType != "PE" || call.InstrumentId == put.InstrumentId ||
            call.Expiry != put.Expiry || call.LotSize <= 0 || call.LotSize != put.LotSize ||
            call.Premium <= 0m || put.Premium <= 0m) return false;
        return Math.Abs(call.Premium - put.Premium) * 100m <=
            Math.Min(call.Premium, put.Premium) * maximumImbalancePercent;
    }

    public static HeroZeroCandidatePair? SelectPair(IReadOnlyCollection<HeroZeroCandidateInput> candidates,
        decimal targetPremium, decimal maximumSpreadPercent, decimal minimumScore,
        decimal maximumImbalancePercent, decimal? spot = null, decimal? maximumStrikeDistance = null)
    {
        var calls = Rank(candidates, "CE", targetPremium, maximumSpreadPercent, spot, maximumStrikeDistance)
            .Where(c => c.Score >= minimumScore && c.MarketDepthAvailable).ToArray();
        var puts = Rank(candidates, "PE", targetPremium, maximumSpreadPercent, spot, maximumStrikeDistance)
            .Where(c => c.Score >= minimumScore && c.MarketDepthAvailable).ToArray();
        return (from call in calls
                from put in puts
                where IsBalancedPair(call, put, maximumImbalancePercent)
                orderby call.Score + put.Score descending,
                    Math.Abs(call.Premium - put.Premium), call.Symbol, put.Symbol
                select new HeroZeroCandidatePair(call, put)).FirstOrDefault();
    }

    private static HeroZeroCandidate[] Rank(IReadOnlyCollection<HeroZeroCandidateInput> candidates,
        string optionType, decimal targetPremium, decimal maximumSpreadPercent,
        decimal? spot, decimal? maximumStrikeDistance)
    {
        var eligible = candidates.Where(value => value.OptionType == optionType && value.Premium > 0 &&
            value.OpenInterest > 0 && value.Volume > 0 &&
            IsNearAtTheMoney(value, spot, maximumStrikeDistance) &&
            ((value.Bid <= 0 && value.Ask <= 0) || (value.Bid > 0 && value.Ask >= value.Bid)))
            .Select(value => new
            {
                Value = value,
                HasMarketDepth = value.Bid > 0 && value.Ask > 0,
                Spread = value.Bid > 0 && value.Ask > 0
                    ? (value.Ask - value.Bid) / value.Premium * 100m : 0m
            }).Where(value => !value.HasMarketDepth || value.Spread <= maximumSpreadPercent).ToArray();
        if (eligible.Length == 0) return [];
        var maxOi = eligible.Max(value => value.Value.OpenInterest);
        var maxVolume = eligible.Max(value => value.Value.Volume);
        return eligible.Select(value =>
        {
            var premiumFit = Math.Max(0m, 1m - Math.Abs(value.Value.Premium - targetPremium) /
                Math.Max(targetPremium, 1m));
            // Groww index-option quotes can omit market depth while still returning valid
            // LTP, volume and OI. Missing depth is neutral; an observed wide spread still rejects.
            var liquidity = value.HasMarketDepth
                ? 1m - value.Spread / maximumSpreadPercent : .5m;
            var oi = value.Value.OpenInterest / maxOi;
            var volume = value.Value.Volume / maxVolume;
            var oiChange = value.Value.OpenInterestChange > 0 ? 1m : 0m;
            var score = premiumFit * 0.30m + liquidity * 0.20m + oi * 0.20m +
                        volume * 0.20m + oiChange * 0.10m;
            return new HeroZeroCandidate(value.Value.InstrumentId, value.Value.Symbol,
                value.Value.OptionType, value.Value.Strike, value.Value.Expiry, value.Value.LotSize,
                value.Value.Premium, value.Value.Bid, value.Value.Ask, value.HasMarketDepth ? value.Spread : null,
                value.Value.Volume, value.Value.OpenInterest, value.Value.OpenInterestChange, score);
        }).OrderByDescending(value => value.Score).ThenBy(value => Math.Abs(value.Premium - targetPremium))
          .ToArray();
    }

    private static bool IsNearAtTheMoney(HeroZeroCandidateInput candidate, decimal? spot,
        decimal? maximumStrikeDistance)
    {
        if (spot is null || maximumStrikeDistance is null) return true;
        if (maximumStrikeDistance <= 0m) return false;
        return IsEligibleStrike(candidate.OptionType, candidate.Strike, spot.Value, maximumStrikeDistance.Value);
    }

    public static bool IsEligibleStrike(string optionType, decimal strike, decimal spot,
        decimal maximumStrikeDistance)
    {
        if (maximumStrikeDistance <= 0m) return false;
        var distance = strike - spot;
        return optionType switch
        {
            "CE" => distance >= 0m && distance <= maximumStrikeDistance,
            "PE" => distance <= 0m && -distance <= maximumStrikeDistance,
            _ => false
        };
    }

    public static bool IsFreshQuote(long? sourceEpochMilliseconds, DateTimeOffset receivedAt,
        DateTimeOffset now)
    {
        if (receivedAt > now || now - receivedAt > TimeSpan.FromSeconds(30)) return false;
        if (sourceEpochMilliseconds is null) return true; // Receipt-based, not claimed exchange coverage.
        var sourceAt = GrowwQuoteTimestamp.ToUtc(sourceEpochMilliseconds);
        return sourceAt is { } at && at >= now.AddSeconds(-30) && at <= now;
    }
}

public sealed record HeroZeroExpansionDecision(bool Permitted, Direction? Direction,
    IReadOnlyList<string> Reasons);

public static class HeroZeroExpansionPolicy
{
    public static HeroZeroExpansionDecision Evaluate(IReadOnlyList<StrategyPriceBar> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Count < 10)
            return Reject("At least ten completed five-minute candles are required.");
        var prior = source.SkipLast(1).TakeLast(9).ToArray();
        var latest = source[^1];
        var baselineRange = prior.Average(value => value.High - value.Low);
        var latestRange = latest.High - latest.Low;
        var body = Math.Abs(latest.Close - latest.Open);
        if (baselineRange <= 0m || latestRange < baselineRange * 1.20m)
            return Reject("The latest candle is not a genuine 1.20x range expansion.");
        if (body < baselineRange * .60m)
            return Reject("The expansion body is below 0.60x the recent average range.");

        var closeLocation = latestRange <= 0m ? .5m : (latest.Close - latest.Low) / latestRange;
        var bullish = latest.Close > prior.Max(value => value.High) && closeLocation >= .75m;
        var bearish = latest.Close < prior.Min(value => value.Low) && closeLocation <= .25m;
        if (!bullish && !bearish)
            return Reject("The expansion did not close decisively beyond prior nine-candle structure.");
        var direction = bullish ? Direction.Buy : Direction.Sell;
        return new(true, direction,
            [$"Confirmed {direction} expiry expansion: range {latestRange / baselineRange:F2}x baseline.",
             $"Close location is {closeLocation:P0} of the candle range."]);
    }

    private static HeroZeroExpansionDecision Reject(string reason) => new(false, null, [reason]);
}
