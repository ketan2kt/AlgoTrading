using System.Text.Json;
using System.Diagnostics;
using TradingSystem.Application.Broker;

namespace TradingSystem.Application.Execution;

public sealed record HistoricalObservedInputTimeline(IReadOnlyList<HistoricalObservedEvaluation> Evaluations,
    IReadOnlyList<HistoricalReplayQuote> Quotes, ReplayObservedInputReadResult Integrity)
{
    public IReadOnlyList<HistoricalOptionChainFrame> OptionChains { get; init; } = [];
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] QuoteSeries = ["entry-option-quote", "management-option-quote"];
    private static readonly string[] CandleSeries = ["spot-prior-sessions", "spot-session", "future-confirmation", "invalidation-candles", "failed-setup-candles", "continuation-candles"];

    // Only market inputs and evaluation clocks are read. Decision status,
    // accepted signals, fill quantities/prices and recorded P&L are never used.
    public static HistoricalObservedInputTimeline Build(IReadOnlyList<ReplayInputFrame> frames,
        string indexSymbol, string? futureSymbol, CancellationToken token = default)
        => BuildWithProgress(frames, indexSymbol, futureSymbol, null, token);

    public static HistoricalObservedInputTimeline BuildWithProgress(IReadOnlyList<ReplayInputFrame> frames,
        string indexSymbol, string? futureSymbol, Action<string, int, long>? progress,
        CancellationToken token = default)
    {
        var timer = Stopwatch.StartNew();
        var parsed = new Dictionary<Type, Dictionary<string, object>>();
        var nativeDecodes = 0;
        T Parse<T>(string json) where T : class
        {
            if (!parsed.TryGetValue(typeof(T), out var cache))
                parsed[typeof(T)] = cache = new(ReferenceEqualityComparer.Instance);
            if (cache.TryGetValue(json, out var value)) return (T)value;
            // Bound the per-build memo, especially large OI snapshots. The
            // immutable input string identity is the key, never its series name.
            var limit = typeof(T) == typeof(InterestInput) ? 64 : typeof(T) == typeof(NativeCandle) ? 65536 : 8192;
            if (cache.Count >= limit) cache.Clear();
            var result = JsonSerializer.Deserialize<T>(json, Options)
                ?? throw new InvalidDataException("Observed input is empty.");
            cache[json] = result;
            if (typeof(T) == typeof(NativeCandle)) nativeDecodes++;
            return result;
        }
        var market = indexSymbol switch { "NIFTY" => "nifty", "BANKNIFTY" => "bank-nifty", "SENSEX" => "sensex",
            _ => throw new ArgumentOutOfRangeException(nameof(indexSymbol)) };
        if (frames.Any(x => x.Market != market)) throw new InvalidDataException("Observed timeline contains another market.");
        var cycles = new Dictionary<Guid, ReplayResolvedDecision>();
        var phases = new List<ReplayResolvedDecision>();
        var quotes = new Dictionary<(string Symbol, DateTimeOffset At), HistoricalReplayQuote>();
        var chains = new Dictionary<(DateTimeOffset, DateOnly), HistoricalOptionChainFrame>();
        var references = new Dictionary<string, ReplayInputReference>(StringComparer.Ordinal);
        var integrity = ReplayObservedInputReader.Read(frames, value =>
        {
            // Outcomes are not inputs to a policy. Drop their often-large audit
            // JSON and share immutable head receipts across unchanged polls.
            value = value with { Observation = value.Observation with { EvidenceJson = "",
                Inputs = value.Observation.Inputs.Select(reference =>
                {
                    if (!references.TryGetValue(reference.Hash, out var existing))
                        references.Add(reference.Hash, existing = reference);
                    return existing;
                }).ToArray() } };
            cycles[value.Observation.CycleId] = value;
            if (value.Observation.Phase is "PositionDecision" or "EntryDecision" or "CompletedCandles" or "ExecutionClock") phases.Add(value);
            CaptureQuotes(value);
            if (value.Inputs.TryGetValue("option-interest", out var oi))
            {
                var input = Parse<InterestInput>(oi.Single().Json);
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
        progress?.Invoke("input-resolution", integrity.VerifiedObservations, timer.ElapsedMilliseconds);
        if (integrity.UnsupportedObservations > 0)
            throw new InvalidDataException("Observed timeline contains unresolved input references; no final-candle fallback was used.");
        var native = frames.Select((frame, index) => (Frame: frame, Index: index))
            .Where(x => x.Frame.Engine == "market-data").DistinctBy(x => x.Frame.Hash)
            .Select(x => frames is IHistoricalObservedInputPath { Reference.Format: 2 }
                ? (Frame: x.Frame with { Upserts = [], Removed = [] }, x.Index) : x)
            .OrderBy(x => x.Frame.ObservedAtUtc).ThenBy(x => x.Frame.Sequence).ToArray();
        var nativeTapes = new Dictionary<(string Series, Guid Epoch), ReplayInputTape>();
        var snapshots = new Dictionary<string, IReadOnlyList<ReplayInputValue>>(StringComparer.Ordinal);
        var nativeAt = 0;
        var evaluations = new List<HistoricalObservedEvaluation>();
        var barsCache = new Dictionary<string, HistoricalReplayBar[]>(StringComparer.Ordinal);
        var exactBarsCache = new Dictionary<IReadOnlyList<ReplayInputValue>, HistoricalReplayBar[]>(ReferenceEqualityComparer.Instance);
        string? provider = null;
        var managedInCycle = phases.Where(x => x.Observation.Phase == "PositionDecision")
            .GroupBy(x => x.Observation.CycleId).ToDictionary(x => x.Key,
                x => x.SelectMany(ExactQuotes).Select(y => y.Symbol).Distinct(StringComparer.Ordinal).ToArray());
        var selectedObservations = phases.Concat(cycles.Values)
            .DistinctBy(x => x.Observation)
            .OrderBy(x => x.Observation.ObservedAtUtc);
        foreach (var cycle in selectedObservations)
        {
            token.ThrowIfCancellationRequested();
            var observation = cycle.Observation;
            var policyAt = observation.PolicyAtUtc ?? observation.CycleStartedAtUtc;
            var executionClocks = new List<ReplayExecutionClock>();
            foreach (var input in cycle.Inputs.Where(x => x.Key.StartsWith("execution-clock-", StringComparison.Ordinal)))
            {
                var sampled = Parse<ReplayExecutionClock>(input.Value.Single().Json);
                var series = sampled.Kind == "Entry" ? "entry-option-quote" : "management-option-quote";
                if (!cycle.Inputs.TryGetValue(series, out var quoteInput)) continue;
                var symbol = sampled.Symbol ?? Parse<QuoteInput>(quoteInput.Single().Json).TradingSymbol;
                if (sampled.AtUtc > observation.ObservedAtUtc || sampled.AtUtc < observation.CycleStartedAtUtc)
                    throw new InvalidDataException("Execution clock is outside its causal phase.");
                executionClocks.Add(sampled with { Symbol = symbol });
            }
            var invalidationClock = ReadClock(cycle, "invalidation-clock");
            var failedSetupClock = ReadClock(cycle, "failed-setup-clock");
            var continuationClock = ReadClock(cycle, "continuation-clock");
            while (nativeAt < native.Length && native[nativeAt].Frame.ObservedAtUtc <= observation.ObservedAtUtc)
            {
                var item = native[nativeAt++];
                var frame = frames is IHistoricalObservedInputPath { Reference.Format: 2 } ? frames[item.Index] : item.Frame;
                if (frame.Series == "session-seal") continue;
                var key = (frame.Series, frame.Epoch);
                if (!nativeTapes.TryGetValue(key, out var tape)) nativeTapes[key] = tape = new();
                tape.Apply(frame);
                snapshots[frame.Series] = tape.Snapshot;
            }
            if (cycle.Inputs.TryGetValue("spot-session", out var spot) && spot.Count > 0)
                provider = Parse<NativeCandle>(spot[0].Json).Source;
            if (cycle.Inputs.TryGetValue("underlying-observation", out var underlying))
            {
                var spotQuote = Parse<UnderlyingInput>(underlying.Single().Json);
                var head = observation.Inputs.Single(x => x.Series == "underlying-observation");
                if (spotQuote is { Fresh: true, Price: > 0, ReceivedAtUtc: { } received } && received <= head.ObservedAtUtc)
                {
                    var projected = new HistoricalReplayQuote(indexSymbol, head.ObservedAtUtc, spotQuote.Price.Value)
                    { Source = head.Source, SourceAtUtc = spotQuote.SourceAtUtc, SourceReceivedAtUtc = received,
                        FreshnessCheckedAtUtc = spotQuote.EngineAtUtc, FreshnessScopeAtUtc = observation.ObservedAtUtc };
                    quotes[(indexSymbol, head.ObservedAtUtc)] = projected;
                }
            }
            if (observation.Phase == "PositionDecision" && cycle.Inputs.TryGetValue("failed-setup-underlying", out var failedUnderlying))
            {
                var input = Parse<UnderlyingInput>(failedUnderlying.Single().Json);
                var head = observation.Inputs.Single(x => x.Series == "failed-setup-underlying");
                if (input is { Price: > 0, ReceivedAtUtc: { } received } && received <= head.ObservedAtUtc)
                    quotes[(indexSymbol, head.ObservedAtUtc)] = new(indexSymbol, head.ObservedAtUtc, input.Price.Value)
                    { Source = head.Source, SourceReceivedAtUtc = received, SourceAtUtc = input.SourceAtUtc ?? input.SourceTimestampUtc,
                        FreshnessCheckedAtUtc = failedSetupClock?.EvaluatedAt ?? observation.EngineAtUtc, FreshnessScopeAtUtc = observation.ObservedAtUtc };
            }
            // Share immutable arrays across unchanged polls; never copy a whole
            // candle history for every two-second clock or serialize those copies.
            var signature = string.Join('|', nativeTapes.Values.Select(x => x.Head!.Hash).Order(StringComparer.Ordinal)) + "|" +
                string.Join('|', observation.Inputs.Where(x => x.Series.Contains("candles", StringComparison.Ordinal) ||
                    x.Series is "spot-session" or "spot-prior-sessions" or "future-confirmation").Select(x => x.Hash));
            var exactBars = new Dictionary<string, IReadOnlyList<HistoricalReplayBar>>(StringComparer.Ordinal);
            foreach (var series in CandleSeries)
            {
                if (!cycle.Inputs.TryGetValue(series, out var values)) continue;
                if (!exactBarsCache.TryGetValue(values, out var inputBars))
                {
                    var symbol = series == "future-confirmation" ? futureSymbol : indexSymbol;
                    if (symbol is null) throw new InvalidDataException("Observed futures identity is unavailable.");
                    inputBars = values.Select(value => ToBar(Parse<NativeCandle>(value.Json), symbol)).ToArray();
                    exactBarsCache[values] = inputBars;
                }
                exactBars[series] = inputBars;
            }
            if (!barsCache.TryGetValue(signature, out var bars))
            {
                var selected = new Dictionary<(string, DateTimeOffset, int), HistoricalReplayBar>();
                foreach (var values in snapshots.Values)
                foreach (var value in values)
                {
                    var candle = Parse<NativeCandle>(value.Json);
                    if (candle.Source == provider && (candle.Symbol == indexSymbol || candle.Symbol == futureSymbol))
                        Add(candle, candle.Symbol!);
                }
                foreach (var series in CandleSeries)
                {
                    // Management queries have their own exact arrays below.
                    // They must never replace the entry engine's queried rows.
                    if (series is "invalidation-candles" or "failed-setup-candles" or "continuation-candles") continue;
                    if (!exactBars.TryGetValue(series, out var values)) continue;
                    var symbol = series == "future-confirmation" ? futureSymbol : indexSymbol;
                    if (symbol is null) throw new InvalidDataException("Observed futures identity is unavailable.");
                    var day = DateOnly.FromDateTime(observation.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
                    if (series is "spot-session" or "spot-prior-sessions" or "future-confirmation")
                        foreach (var key in selected.Keys.Where(x => x.Item1 == symbol && (series == "future-confirmation" ||
                            (DateOnly.FromDateTime(x.Item2.ToOffset(TimeSpan.FromHours(5.5)).DateTime) == day) == (series == "spot-session"))).ToArray())
                            selected.Remove(key);
                    foreach (var value in values) selected[(symbol, value.OpenTimeUtc, value.IntervalSeconds)] = value;
                }
                bars = selected.Values.OrderBy(x => x.OpenTimeUtc).ThenBy(x => x.Symbol, StringComparer.Ordinal).ToArray();
                barsCache[signature] = bars;
                void Add(NativeCandle candle, string symbol)
                {
                    selected[(symbol, candle.OpenTimeUtc, candle.IntervalSeconds)] = ToBar(candle, symbol);
                }
            }
            if (observation.Engine is not ("regular" or "positions")) continue;
            var positionDecision = observation.Phase == "PositionDecision";
            var exactQuotes = ExactQuotes(cycle).ToArray();
            // Nifty freezes its cycle clock before awaiting the spot query,
            // while its strategy uses the queried candle's completed time. A
            // query crossing a minute boundary may therefore contain a candle
            // completed just after that initial clock. Advance only to this
            // explicitly queried completion, never a passive later revision or
            // an outcome timestamp. Submission keeps its separate raw clock.
            if(indexSymbol=="NIFTY" && !positionDecision &&
                exactBars.TryGetValue("spot-session",out var queried) && queried.Count>0)
            {
                var completedAt=queried.Max(b=>b.AvailableAtUtc);
                if(completedAt>policyAt)policyAt=completedAt;
            }
            if (positionDecision && indexSymbol != "NIFTY")
                executionClocks.AddRange(exactQuotes.Where(x => x.Symbol != indexSymbol)
                    .Select(x => new ReplayExecutionClock("Management", observation.EngineAtUtc, x.Symbol)));
            evaluations.Add(new(observation.ObservedAtUtc, observation.CycleStartedAtUtc, indexSymbol,
                positionDecision ? "positions" : observation.Engine, bars)
            {
                CycleId = observation.CycleId, Phase = observation.Phase,
                CompletesAcquisitionCycle = ReferenceEquals(cycles[observation.CycleId].Observation, observation),
                ProcessInstanceId = observation.ProcessInstanceId, ObservedQuotes = exactQuotes,
                PolicyAtUtc = policyAt, ExecutionClocks = executionClocks,
                RequireExecutionClocks = observation.PolicyAtUtc is not null,
                EntryQuoteSymbols = cycle.Inputs.TryGetValue("entry-option-quote", out var entryQuote)
                    ? [Parse<QuoteInput>(entryQuote.Single().Json).TradingSymbol] : [],
                UnavailableQuoteSymbols = cycle.Inputs.TryGetValue("underlying-observation", out var underlyingValues) &&
                    Parse<UnderlyingInput>(underlyingValues.Single().Json) is not { Fresh: true, Price: > 0, ReceivedAtUtc: not null }
                    ? [indexSymbol] : [],
                // Entry acquisition is synchronous in the real engines. An
                // intermediate candle/OI receipt is not the completed input
                // bundle; deciding there can consume a bar before later OI or
                // quote inputs arrive and suppress the actual attempt.
                EvaluateEntry = !positionDecision && ReferenceEquals(cycles[observation.CycleId].Observation, observation),
                ManagedSymbols = positionDecision ? exactQuotes.Select(x => x.Symbol).ToArray() : null,
                ExcludedManagedSymbols = positionDecision ? [] : managedInCycle.GetValueOrDefault(observation.CycleId) ?? [],
                ExactInputBars = exactBars,
                BankTrailInputs = cycle.Inputs.TryGetValue("bank-trail-inputs", out var trail)
                    ? Parse<ReplayBankTrailInputs>(trail.Single().Json) : null,
                InvalidationClock = invalidationClock, ContinuationClock = continuationClock,
                FailedSetupClock = failedSetupClock,
                EntryRevalidation = cycle.Inputs.TryGetValue("entry-revalidation", out var revalidation)
                    ? Parse<ReplayEntryRevalidation>(revalidation.Single().Json) : null
            });

            HistoricalReplayBar ToBar(NativeCandle candle, string symbol)
            {
                if (!candle.IsValid || candle.OpenTimeUtc.AddSeconds(candle.IntervalSeconds) > observation.ObservedAtUtc)
                    throw new InvalidDataException("Observed native candle is invalid or from the future.");
                return new(candle.OpenTimeUtc, candle.IntervalSeconds, candle.Open, candle.High, candle.Low, candle.Close)
                { Symbol = symbol, Source = candle.Source, Volume = candle.Volume, OpenInterest = candle.OpenInterest };
            }
        }
        progress?.Invoke("native-timeline-completed", evaluations.Count, timer.ElapsedMilliseconds);
        progress?.Invoke("native-json-decodes", nativeDecodes, timer.ElapsedMilliseconds);
        return new(evaluations, quotes.Values.OrderBy(x => x.AvailableAtUtc).ThenBy(x => x.Symbol, StringComparer.Ordinal).ToArray(), integrity)
        { OptionChains = chains.Values.OrderBy(x => x.AvailableAtUtc).ToArray() };

        void CaptureQuotes(ReplayResolvedDecision cycle)
        {
            foreach (var series in QuoteSeries)
            {
                if (!cycle.Inputs.TryGetValue(series, out var values)) continue;
                var input = Parse<QuoteInput>(values.Single().Json);
                var reference = cycle.Observation.Inputs.Single(x => x.Series == series);
                if (input?.Quote is not { LastPrice: > 0 } quote || string.IsNullOrWhiteSpace(input.TradingSymbol)) continue;
                var projected = new HistoricalReplayQuote(input.TradingSymbol, KnownAvailability(cycle,input,reference), quote.LastPrice)
                {
                    Source = quote.Source, BidPrice = quote.BidPrice, OfferPrice = quote.OfferPrice,
                    BidQuantity = quote.BidQuantity, OfferQuantity = quote.OfferQuantity,
                    OpenInterest = quote.OpenInterest, Volume = quote.Volume is { } volume ? checked((long)volume) : null,
                    SourceAtUtc = quote.ObservedAtUtc, SourceReceivedAtUtc = input.ReceivedAtUtc ?? reference.ObservedAtUtc
                };
                quotes[(input.TradingSymbol, reference.ObservedAtUtc)] = projected;
            }
        }

        IEnumerable<HistoricalReplayQuote> ExactQuotes(ReplayResolvedDecision cycle)
        {
            // Resolve the quote heads of THIS phase, not the final quote later
            // read for another contract or after another decision in the cycle.
            foreach (var reference in cycle.Observation.Inputs.Where(x => QuoteSeries.Contains(x.Series, StringComparer.Ordinal)))
            {
                var input = Parse<QuoteInput>(cycle.Inputs[reference.Series].Single().Json);
                if (input is not null && quotes.TryGetValue((input.TradingSymbol, reference.ObservedAtUtc), out var quote))
                {
                    // Nifty acquires the option quote before awaiting risk,
                    // revalidation and paper submission. Its gateway freshness
                    // check belongs to that receipt, not the later fill clock.
                    DateTimeOffset? checkedAt = indexSymbol == "NIFTY" ? quote.AvailableAtUtc :
                        cycle.Observation.Phase == "PositionDecision" ? cycle.Observation.EngineAtUtc : null;
                    foreach (var clock in cycle.Inputs.Where(x => x.Key.StartsWith("execution-clock-", StringComparison.Ordinal)))
                    {
                        var sampled = Parse<ReplayExecutionClock>(clock.Value.Single().Json);
                        if (sampled.Symbol == input.TradingSymbol || sampled.Symbol is null &&
                            (sampled.Kind == "Entry") == (reference.Series == "entry-option-quote"))
                            if (indexSymbol != "NIFTY") checkedAt = sampled.AtUtc;
                    }
                    if (checkedAt is { } check)
                    {
                        if (check < quote.AvailableAtUtc || check > cycle.Observation.ObservedAtUtc)
                            throw new InvalidDataException("Quote check clock is outside its observed phase.");
                        quote = quote with { SourceReceivedAtUtc = quote.SourceReceivedAtUtc ?? quote.AvailableAtUtc,
                            FreshnessCheckedAtUtc = check, FreshnessScopeAtUtc = cycle.Observation.ObservedAtUtc };
                    }
                    yield return quote;
                }
            }
            if (cycle.Inputs.ContainsKey("underlying-observation"))
            {
                var head = cycle.Observation.Inputs.Single(x => x.Series == "underlying-observation");
                if (quotes.TryGetValue((indexSymbol, head.ObservedAtUtc), out var quote))
                    yield return quote with { FreshnessScopeAtUtc = cycle.Observation.ObservedAtUtc };
            }
            if (cycle.Observation.Phase == "PositionDecision" && cycle.Inputs.ContainsKey("failed-setup-underlying"))
            {
                var head = cycle.Observation.Inputs.Single(x => x.Series == "failed-setup-underlying");
                if (quotes.TryGetValue((indexSymbol, head.ObservedAtUtc), out var quote)) yield return quote;
            }
        }

        DateTimeOffset KnownAvailability(ReplayResolvedDecision cycle,QuoteInput input,ReplayInputReference reference)
        {
            // Fast protection intentionally journals AFTER its durable close.
            // Use an earlier availability only when TWO raw input receipts
            // agree exactly: acquisition ReceivedAt and the execution clock.
            // Never infer it from accepted fills, ledger outcomes or prices.
            foreach(var value in cycle.Inputs.Where(x=>x.Key.StartsWith("execution-clock-",StringComparison.Ordinal)))
            {
                var clock=Parse<ReplayExecutionClock>(value.Value.Single().Json);
                if((clock.Kind=="Entry")!=(reference.Series=="entry-option-quote") ||
                    clock.Symbol is {} symbol && symbol!=input.TradingSymbol ||
                    input.ReceivedAtUtc!=clock.AtUtc || clock.AtUtc>=reference.ObservedAtUtc)continue;
                if(clock.AtUtc<cycle.Observation.CycleStartedAtUtc || clock.AtUtc>cycle.Observation.ObservedAtUtc ||
                    input.Quote.ObservedAtUtc>clock.AtUtc)
                    throw new InvalidDataException("Delayed quote receipt has no causal acquisition/execution clock.");
                return clock.AtUtc;
            }
            return reference.ObservedAtUtc;
        }

        ReplayUnderlyingInputClock? ReadClock(ReplayResolvedDecision cycle, string series)
        {
            if (!cycle.Inputs.TryGetValue(series, out var values)) return null;
            var input = Parse<ClockInput>(values.Single().Json);
            return new(input.ObservedAtUtc ?? input.ObservedAt ?? cycle.Observation.EngineAtUtc,
                input.LatestUnderlyingAtUtc ?? input.LatestUnderlyingAt);
        }
    }

    private sealed record NativeCandle(string? Symbol, string Source, DateTimeOffset OpenTimeUtc, int IntervalSeconds,
        decimal Open, decimal High, decimal Low, decimal Close, long Volume, decimal? OpenInterest, bool IsValid);
    private sealed record QuoteInput(string TradingSymbol, GrowwQuote Quote, DateTimeOffset? ReceivedAtUtc);
    private sealed record UnderlyingInput(bool Fresh, decimal? Price, DateTimeOffset? ReceivedAtUtc,
        DateTimeOffset? SourceAtUtc, DateTimeOffset? EngineAtUtc, DateTimeOffset? SourceTimestampUtc);
    private sealed record ClockInput(DateTimeOffset? ObservedAtUtc, DateTimeOffset? ObservedAt,
        DateTimeOffset? LatestUnderlyingAtUtc, DateTimeOffset? LatestUnderlyingAt);
    private sealed record InterestInput(IReadOnlyList<InterestSnapshot> Snapshots);
    private sealed record InterestSnapshot(DateTimeOffset SourceTimestampUtc, DateTimeOffset ReceivedAtUtc,
        DateOnly ExpiryDate, IReadOnlyList<OptionOpenInterestStrike> Strikes);
}
