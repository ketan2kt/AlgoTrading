using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using Xunit.Abstractions;

namespace TradingSystem.UnitTests;

// Infrastructure acceptance, not historical strategy-profit evidence. Compare
// direct synthetic market inputs with their journal round-trip for a whole day.
public sealed class ObservedReplayFullSessionAcceptanceTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Open = new(2026, 12, 4, 3, 45, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Close = Open.AddMinutes(375);
    private static readonly HistoricalReplayParameters Paper = SessionPolicyReceipt.ComparisonExecution with
    { EntrySlippagePercent = 0, ExitSlippagePercent = 0, RequireDisplayedFillSize = false, ObservedPaperExecution = true };

    [Theory]
    [InlineData("nifty", "NIFTY", "trend")]
    [InlineData("sensex", "SENSEX", "trend")]
    [InlineData("bank-nifty", "BANKNIFTY", "trend")]
    [InlineData("nifty", "NIFTY", "range")]
    [InlineData("sensex", "SENSEX", "range")]
    [InlineData("bank-nifty", "BANKNIFTY", "range")]
    [InlineData("nifty", "NIFTY", "reversal")]
    [InlineData("sensex", "SENSEX", "reversal")]
    [InlineData("bank-nifty", "BANKNIFTY", "reversal")]
    public void FullDayJournalRoundTripPreservesEveryFillAndCostAcrossProviderSwitches(string market, string index, string shape)
    {
        var watch = Stopwatch.StartNew();
        var frames = new List<ReplayInputFrame>();
        var tapes = new Dictionary<(string Engine, string Series), ReplayInputTape>();
        var direct = new List<HistoricalObservedEvaluation>();
        var bars = new List<HistoricalReplayBar>();
        var instance = Guid.NewGuid();
        var contract = index + "100CE";
        for (var second = 0; second <= 375 * 60; second += 5)
        {
            var at = Open.AddSeconds(second);
            var source = second >= 180 * 60 && second < 270 * 60 ? "Upstox" : "Groww";
            if (second > 0 && second % 60 == 0)
            {
                var minute = second / 60;
                var price = Price(minute, shape);
                bars.Add(new(at.AddMinutes(-1), 60, price - .2m, price + .5m, price - .5m, price)
                { Symbol = index, Source = source, Volume = 1000 });
            }
            var native = bars.Select(x => x with { Source = source }).ToArray();
            var premium = Price(second / 60, shape);
            var cycle = Guid.NewGuid();
            foreach (var engine in new[] { "positions", "regular" })
            {
                var time = engine == "positions" ? at : at.AddTicks(1);
                if (time > Close) continue;
                var receipt = time.AddTicks(-1);
                if (second % 60 == 0 || !tapes.ContainsKey((engine, "spot-session")))
                    Append(engine, "spot-session", source, receipt, native.Select(x => new ReplayInputValue(x.OpenTimeUtc.UtcTicks.ToString(CultureInfo.InvariantCulture),
                        JsonSerializer.Serialize(new { x.Source, x.OpenTimeUtc, x.IntervalSeconds, x.Open, x.High, x.Low, x.Close,
                            x.Volume, IsValid = true }))).ToArray());
                var quote = new GrowwQuote(premium, receipt.ToUnixTimeMilliseconds(), premium - .05m, 1000,
                    premium + .05m, 1000, 10000, 10000, null) { Source = source, ObservedAtUtc = receipt };
                Append(engine, engine == "regular" ? "entry-option-quote" : "management-option-quote", source, receipt,
                    [new("snapshot", JsonSerializer.Serialize(new { TradingSymbol = contract, quote }))]);
                var clockKind = engine == "regular" ? "Entry" : "Management";
                Append(engine, "execution-clock-" + clockKind, "SystemClock", time,
                    [new("snapshot", JsonSerializer.Serialize(new ReplayExecutionClock(clockKind, time, contract)))]);
                var references = tapes.Where(x => x.Key.Engine == engine).Select(x => x.Value.Head!)
                    .Where(x => x.Series != "decision-events").Select(x => new ReplayInputReference(x.Series, x.Epoch,
                        x.Sequence, x.Hash, x.Source, x.ObservedAtUtc)).ToArray();
                var eventCycle = index == "NIFTY" ? cycle : Guid.NewGuid();
                var observation = new ReplayDecisionObservation(eventCycle, market, engine, "acceptance", time, time, time,
                    engine == "positions" ? "PositionDecision" : "CycleCompleted", "Input observation", "{}", references, [])
                { ProcessInstanceId = instance, PolicyAtUtc = time };
                Append(engine, "decision-events", "System", time, [new("observation", JsonSerializer.Serialize(observation))]);
                var observedQuote = new HistoricalReplayQuote(contract, receipt, premium)
                { Source = source, BidPrice = premium - .05m, OfferPrice = premium + .05m, BidQuantity = 1000,
                    OfferQuantity = 1000, Volume = 10000, OpenInterest = 10000, SourceAtUtc = receipt };
                direct.Add(new(time, time, index, engine, native)
                { CycleId = eventCycle, ProcessInstanceId = instance, ObservedQuotes = [observedQuote],
                    PolicyAtUtc = time, RequireExecutionClocks = true, ExecutionClocks = [new(clockKind, time, contract)],
                    EntryQuoteSymbols = engine == "regular" ? [contract] : [],
                    EvaluateEntry = engine == "regular", ManagedSymbols = engine == "positions" ? [contract] : null,
                    ExcludedManagedSymbols = engine == "regular" && index == "NIFTY" ? [contract] : [] });
            }
        }
        foreach (var group in tapes.Values.Select(x => x.Head!).GroupBy(x => x.Engine).ToArray())
        {
            var at = Close.AddMinutes(10);
            var seal = new ReplayInputSessionSeal(new(2026, 12, 4), market, group.Key, at,
                group.Select(x => new ReplayInputReference(x.Series, x.Epoch, x.Sequence, x.Hash, x.Source, x.ObservedAtUtc)).ToArray());
            Append(group.Key, "session-seal", "System", at, [new("seal", JsonSerializer.Serialize(seal))]);
        }
        var captureMs = watch.ElapsedMilliseconds;
        var timeline = HistoricalObservedInputTimeline.Build(frames.AsEnumerable().Reverse().Concat(frames.Take(2)).ToArray(), index, null);
        Assert.True(timeline.Integrity.CompleteInputJournal, string.Join(';', timeline.Integrity.Issues));
        var reconstructMs = watch.ElapsedMilliseconds - captureMs;
        var baseline = HistoricalPortfolioReplay.Run([], [], new FixturePolicy(index, contract), Paper, Open, Close, observedEvaluations: direct);
        var roundTrip = HistoricalPortfolioReplay.Run([], [], new FixturePolicy(index, contract), Paper, Open, Close, observedEvaluations: timeline.Evaluations);
        Assert.NotEmpty(baseline.Trades);
        Assert.Equal(baseline.Trades, roundTrip.Trades);
        Assert.Equal(baseline.NetPnl, roundTrip.NetPnl);
        Assert.Equal(baseline.MaximumDrawdown, roundTrip.MaximumDrawdown);
        Assert.Equal(0, roundTrip.MissingEntryQuoteCount + roundTrip.MissingExitQuoteCount);
        Assert.Contains(timeline.Evaluations.SelectMany(x => x.ObservedQuotes), x => x.Source == "Upstox");
        output.WriteLine($"{index}/{shape}: {frames.Count} frames, {direct.Count} clocks, {baseline.Trades.Count} fills. " +
            $"Generate {captureMs}ms, reconstruct {reconstructMs}ms, paired simulation {watch.ElapsedMilliseconds - captureMs - reconstructMs}ms.");

        void Append(string engine, string series, string source, DateTimeOffset at, IReadOnlyList<ReplayInputValue> values)
        {
            var key = (engine, series);
            if (!tapes.TryGetValue(key, out var tape)) tapes[key] = tape = new();
            var frame = tape.Prepare(market, engine, series, source, at, values);
            tape.Apply(frame); frames.Add(frame);
        }
    }

    private static decimal Price(int minute, string shape) => shape switch
    {
        "trend" => 100m + minute * .2m,
        "range" => 100m + (minute % 16 < 8 ? minute % 8 : 8 - minute % 8) * 1.5m,
        _ => 100m + (minute % 60 < 30 ? minute % 30 : 30 - minute % 30) * .8m
    };

    private sealed class FixturePolicy(string index, string contract) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "replay-infrastructure-acceptance-not-a-trading-strategy";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame)
        {
            if (frame.OpenPositions.Count > 0 || frame.Market.CompletedBars.Count < 15 || frame.Market.AvailableAtUtc > Close.AddMinutes(-15) ||
                !frame.Market.LatestQuotes.TryGetValue(contract, out var quote)) return [];
            var last = frame.Market.CompletedBars[^1];
            if (last.Close <= frame.Market.CompletedBars[^2].Close) return [];
            return [new(contract, frame.Market.AvailableAtUtc, "Infrastructure fixture", 1, index == "NIFTY" ? 130 : 150)
                { LotSize = index == "NIFTY" ? 130 : 30, PlannedStopPrice = quote.OfferPrice - 6m,
                    PlannedTargetPrice = quote.OfferPrice + 9m, PlannedExitAtUtc = Close.AddSeconds(-10), StrategyDecisionAtUtc = last.AvailableAtUtc }];
        }
    }
}
