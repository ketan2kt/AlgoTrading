namespace TradingSystem.Application.Broker;

public interface IGrowwReadOnlyGateway
{
    Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken cancellationToken);

    Task<GrowwQuote> GetQuoteAsync(
        GrowwQuoteRequest request,
        CancellationToken cancellationToken);

    Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(
        GrowwHistoricalCandleRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(
        string exchange, string underlyingSymbol, int year, int? month,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> GetHistoricalContractsAsync(
        string exchange, string underlyingSymbol, DateOnly expiryDate,
        CancellationToken cancellationToken);

    Task<GrowwOptionChain> GetOptionChainAsync(
        GrowwOptionChainRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(
        string segment,
        CancellationToken cancellationToken);
}

public sealed record GrowwUserProfile(
    string VendorUserId,
    string Ucc,
    bool NseEnabled,
    bool BseEnabled,
    bool DdpiEnabled,
    IReadOnlyList<string> ActiveSegments);

public sealed record GrowwQuoteRequest(string Exchange, string Segment, string TradingSymbol);

public sealed record GrowwQuote(
    decimal LastPrice,
    long? LastTradeTimeEpochMilliseconds,
    decimal? BidPrice,
    long? BidQuantity,
    decimal? OfferPrice,
    long? OfferQuantity,
    decimal? Volume,
    decimal? OpenInterest,
    decimal? OpenInterestDayChange)
{
    public string Source { get; init; } = "Groww";
    public DateTimeOffset? ObservedAtUtc { get; init; }
}

public sealed record GrowwHistoricalCandleRequest(
    string Exchange,
    string Segment,
    string GrowwSymbol,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string CandleInterval);

public sealed record GrowwHistoricalCandle(
    string SourceTimestamp,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume,
    decimal? OpenInterest)
{
    // Trading still treats null as non-executable zero. Audits must not
    // count an omitted field as a provider reporting zero contracts.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool VolumeOmitted { get; init; }
}

public sealed record GrowwHistoricalCandles(
    IReadOnlyList<GrowwHistoricalCandle> Candles,
    decimal? ClosingPrice,
    int IntervalInMinutes)
{
    public string Source { get; init; } = "Groww";
}

public sealed record GrowwOptionChainRequest(
    string Exchange,
    string Underlying,
    DateOnly ExpiryDate);

public sealed record GrowwOptionChain(
    decimal UnderlyingLastPrice,
    IReadOnlyList<GrowwOptionStrike> Strikes)
{
    public string Source { get; init; } = "Groww";
}

public sealed record GrowwOptionStrike(
    decimal StrikePrice,
    GrowwOptionContract? Call,
    GrowwOptionContract? Put);

public sealed record GrowwOptionContract(
    string TradingSymbol,
    decimal LastPrice,
    decimal OpenInterest,
    decimal Volume,
    GrowwOptionGreeks? Greeks);

public sealed record GrowwOptionGreeks(
    decimal Delta,
    decimal Gamma,
    decimal Theta,
    decimal Vega,
    decimal Rho,
    decimal ImpliedVolatility);

public sealed record GrowwInstrumentRecord(
    string Exchange,
    string ExchangeToken,
    string TradingSymbol,
    string GrowwSymbol,
    string InstrumentType,
    string Segment,
    string? Isin,
    string? UnderlyingSymbol,
    string? ExpiryDate,
    decimal? StrikePrice,
    int? LotSize,
    decimal? TickSize,
    bool BuyAllowed,
    bool SellAllowed);

public sealed record GrowwPosition(
    string TradingSymbol,
    string Segment,
    string Exchange,
    string Product,
    int Quantity,
    decimal NetPrice,
    int CreditQuantity,
    decimal CreditPrice,
    int DebitQuantity,
    decimal DebitPrice,
    int NetCarryForwardQuantity,
    decimal NetCarryForwardPrice,
    decimal RealisedPnl);

public sealed class GrowwApiException(
    string message,
    string? errorCode = null,
    int? statusCode = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    public string? ErrorCode { get; } = errorCode;
    public int? StatusCode { get; } = statusCode;
}
