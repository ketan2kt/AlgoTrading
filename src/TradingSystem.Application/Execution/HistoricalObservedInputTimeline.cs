using System.Text.Json;
using TradingSystem.Application.Broker;

namespace TradingSystem.Application.Execution;

public sealed record HistoricalObservedInputTimeline(IReadOnlyList<HistoricalObservedEvaluation> Evaluations,
    IReadOnlyList<HistoricalReplayQuote> Quotes, ReplayObservedInputReadResult Integrity)
{
    public IReadOnlyList<HistoricalOptionChainFrame> OptionChains { get; init; } = [];
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] QuoteSeries = ["entry-option-quote", "management-option-quote"];
    private static readonly string[] CandleSeries = ["spot-prior-sessions", "spot-session", "future-confirmation", "invalidation-candles", "failed-setup-candles"];

    // Only market inputs and evaluation clocks are read. Decision status,
    // accepted signals, fill quantities/prices and recorded P&L are never used.
    public static HistoricalObservedInputTimeline Build(IReadOnlyList<ReplayInputFrame> frames,
        string indexSymbol, string? futureSymbol, CancellationToken token = default)
    {
        var market = indexSymbol switch { "NIFTY" => "nifty", "BANKNIFTY" => "bank-nifty", "SENSEX" => "sensex",
            _ => throw new ArgumentOutOfRangeException(nameof(indexSymbol)) };
        if (frames.Any(x => x.Market != market)) throw new InvalidDataException("Observed timeline contains another market.");
        var cycles = new Dictionary<Guid, ReplayResolvedDecision>();
        var quotes = new Dictionary<(string Symbol, DateTimeOffset At), HistoricalReplayQuote>();
        var chains = new Dictionary<(DateTimeOffset, DateOnly), HistoricalOptionChainFrame>();
        var cycleQuotes = new Dictionary<Guid, Dictionary<string, HistoricalReplayQuote>>();
        var integrity = ReplayObservedInputReader.Read(frames, value =>
        {
            cycles[value.Observation.CycleId] = value;
            CaptureQuotes(value);
            if (value.Inputs.TryGetValue("option-interest", out var oi))
            {
                var input = JsonSerializer.Deserialize<InterestInput>(oi.Single().Json, Options)!;
                var head = value.Observation.Inputs.Single(x => x.Series == "option-interest");
                foreach (var snapshot in input.Snapshots)
                {
                    if (snapshot.ReceivedAtUtc > head.ObservedAtUtc || snapshot.SourceTimestampUtc > snapshot.ReceivedAtUtc)
                        throw new InvalidDataException("Observed OI clock is invalid.");
                    chains[(snapshot.ReceivedAtUtc, snapshot.ExpiryDate)] = new(snapshot.ReceivedAtUtc,
                        snapshot.SourceTimestampUtc, snapshot.ExpiryDate, snapshot.Strikes) { UnderlyingSymbol = indexSymbol };
                }
            }
        }, token);
        if (integrity.UnsupportedObservations > 0)
            throw new InvalidDataException("Observed timeline contains unresolved input references; no final-candle fallback was used.");
        var native = frames.Where(x => x.Engine == "market-data").DistinctBy(x => x.Hash)
            .OrderBy(x => x.ObservedAtUtc).ThenBy(x => x.Sequence).ToArray();
        var nativeTapes = new Dictionary<(string Series, Guid Epoch), ReplayInputTape>();
        var snapshots = new Dictionary<string, IReadOnlyList<ReplayInputValue>>(StringComparer.Ordinal);
        var nativeAt = 0;
        var evaluations = new List<HistoricalObservedEvaluation>();
        var barsCache = new Dictionary<string, HistoricalReplayBar[]>(StringComparer.Ordinal);
        string? provider = null;
        foreach (var cycle in cycles.Values.OrderBy(x => x.Observation.ObservedAtUtc))
        {
            token.ThrowIfCancellationRequested();
            var observation = cycle.Observation;
            while (nativeAt < native.Length && native[nativeAt].ObservedAtUtc <= observation.ObservedAtUtc)
            {
                var frame = native[nativeAt++];
                if (frame.Series == "session-seal") continue;
                var key = (frame.Series, frame.Epoch);
                if (!nativeTapes.TryGetValue(key, out var tape)) nativeTapes[key] = tape = new();
                tape.Apply(frame);
                snapshots[frame.Series] = tape.Snapshot;
            }
            if (cycle.Inputs.TryGetValue("spot-session", out var spot) && spot.Count > 0)
                provider = JsonSerializer.Deserialize<NativeCandle>(spot[0].Json, Options)!.Source;
            if (cycle.Inputs.TryGetValue("underlying-observation", out var underlying))
            {
                var spotQuote = JsonSerializer.Deserialize<UnderlyingInput>(underlying.Single().Json, Options);
                var head = observation.Inputs.Single(x => x.Series == "underlying-observation");
                if (spotQuote is { Fresh: true, Price: > 0, ReceivedAtUtc: { } received } && received <= head.ObservedAtUtc)
                {
                    var projected = new HistoricalReplayQuote(indexSymbol, head.ObservedAtUtc, spotQuote.Price.Value)
                    { Source = head.Source, SourceAtUtc = spotQuote.SourceAtUtc };
                    quotes[(indexSymbol, head.ObservedAtUtc)] = projected;
                    if (!cycleQuotes.TryGetValue(observation.CycleId, out var selectedQuotes)) cycleQuotes[observation.CycleId] = selectedQuotes = new(StringComparer.Ordinal);
                    selectedQuotes[indexSymbol] = projected;
                }
            }
            // Share immutable arrays across unchanged polls; never copy a whole
            // candle history for every two-second clock or serialize those copies.
            var signature = string.Join('|', nativeTapes.Values.Select(x => x.Head!.Hash).Order(StringComparer.Ordinal)) + "|" +
                string.Join('|', observation.Inputs.Where(x => x.Series.Contains("candles", StringComparison.Ordinal) ||
                    x.Series is "spot-session" or "spot-prior-sessions" or "future-confirmation").Select(x => x.Hash));
            if (!barsCache.TryGetValue(signature, out var bars))
            {
                var selected = new Dictionary<(string, DateTimeOffset, int), HistoricalReplayBar>();
                foreach (var values in snapshots.Values)
                foreach (var value in values)
                {
                    var candle = JsonSerializer.Deserialize<NativeCandle>(value.Json, Options)!;
                    if (candle.Source == provider && (candle.Symbol == indexSymbol || candle.Symbol == futureSymbol))
                        Add(candle, candle.Symbol!);
                }
                foreach (var series in CandleSeries)
                {
                    if (!cycle.Inputs.TryGetValue(series, out var values)) continue;
                    var symbol = series == "future-confirmation" ? futureSymbol : indexSymbol;
                    if (symbol is null) throw new InvalidDataException("Observed futures identity is unavailable.");
                    foreach (var value in values) Add(JsonSerializer.Deserialize<NativeCandle>(value.Json, Options)!, symbol);
                }
                bars = selected.Values.OrderBy(x => x.OpenTimeUtc).ThenBy(x => x.Symbol, StringComparer.Ordinal).ToArray();
                barsCache[signature] = bars;
                void Add(NativeCandle candle, string symbol)
                {
                    if (!candle.IsValid || candle.OpenTimeUtc.AddSeconds(candle.IntervalSeconds) > observation.ObservedAtUtc)
                        throw new InvalidDataException("Observed native candle is invalid or from the future.");
                    selected[(symbol, candle.OpenTimeUtc, candle.IntervalSeconds)] = new(candle.OpenTimeUtc,
                        candle.IntervalSeconds, candle.Open, candle.High, candle.Low, candle.Close)
                    { Symbol = symbol, Source = candle.Source, Volume = candle.Volume, OpenInterest = candle.OpenInterest };
                }
            }
            if (observation.Engine is not ("regular" or "positions")) continue;
            evaluations.Add(new(observation.ObservedAtUtc, observation.CycleStartedAtUtc, indexSymbol, observation.Engine, bars)
            { CycleId = observation.CycleId, ObservedQuotes = cycleQuotes.TryGetValue(observation.CycleId, out var quotesForCycle) ? quotesForCycle.Values.ToArray() : [] });
        }
        return new(evaluations, quotes.Values.OrderBy(x => x.AvailableAtUtc).ThenBy(x => x.Symbol, StringComparer.Ordinal).ToArray(), integrity)
        { OptionChains = chains.Values.OrderBy(x => x.AvailableAtUtc).ToArray() };

        void CaptureQuotes(ReplayResolvedDecision cycle)
        {
            foreach (var series in QuoteSeries)
            {
                if (!cycle.Inputs.TryGetValue(series, out var values)) continue;
                var input = JsonSerializer.Deserialize<QuoteInput>(values.Single().Json, Options);
                var reference = cycle.Observation.Inputs.Single(x => x.Series == series);
                if (input?.Quote is not { LastPrice: > 0 } quote || string.IsNullOrWhiteSpace(input.TradingSymbol)) continue;
                var projected = new HistoricalReplayQuote(input.TradingSymbol, reference.ObservedAtUtc, quote.LastPrice)
                {
                    Source = quote.Source, BidPrice = quote.BidPrice, OfferPrice = quote.OfferPrice,
                    BidQuantity = quote.BidQuantity, OfferQuantity = quote.OfferQuantity,
                    OpenInterest = quote.OpenInterest, Volume = quote.Volume is { } volume ? checked((long)volume) : null,
                    SourceAtUtc = quote.ObservedAtUtc
                };
                quotes[(input.TradingSymbol, reference.ObservedAtUtc)] = projected;
                if (!cycleQuotes.TryGetValue(cycle.Observation.CycleId, out var selectedQuotes))
                    cycleQuotes[cycle.Observation.CycleId] = selectedQuotes = new(StringComparer.Ordinal);
                selectedQuotes[input.TradingSymbol] = projected;
            }
        }
    }

    private sealed record NativeCandle(string? Symbol, string Source, DateTimeOffset OpenTimeUtc, int IntervalSeconds,
        decimal Open, decimal High, decimal Low, decimal Close, long Volume, decimal? OpenInterest, bool IsValid);
    private sealed record QuoteInput(string TradingSymbol, GrowwQuote Quote);
    private sealed record UnderlyingInput(bool Fresh, decimal? Price, DateTimeOffset? ReceivedAtUtc, DateTimeOffset? SourceAtUtc);
    private sealed record InterestInput(IReadOnlyList<InterestSnapshot> Snapshots);
    private sealed record InterestSnapshot(DateTimeOffset SourceTimestampUtc, DateTimeOffset ReceivedAtUtc,
        DateOnly ExpiryDate, IReadOnlyList<OptionOpenInterestStrike> Strikes);
}
