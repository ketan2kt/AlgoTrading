using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

// Second-level changes can establish book delivery. Never use these resting
// orders for fills, trade side, size, volume, samples, or execution timestamps.
internal readonly record struct PressureDepthLevel(decimal Bid, long BidSize, decimal Ask, long AskSize)
{
    public bool Behind(decimal? bid, decimal? ask) =>
        Bid > 0 && Bid < bid && Ask > ask && Ask < 1_000_000_000 && BidSize > 0 && AskSize > 0;
}

internal sealed record PressureMinuteHealth(string State, int Samples = 0, int ClassifiedPercent = 0,
    int IncompleteSize = 0, int MissingBook = 0, int InsideSpread = 0, int SingleStep = 0,
    string? Detail = null, int VerifiedPauses = 0, string? FirstGap = null,
    string? CounterProof = null, int? IdentifiedSizePercent = null, int RecoveredBooks = 0);

// Separate counters per contract and provider. Never treat resting quantities as
// traded volume. Only the most recent execution within a volume jump is known.
internal sealed partial class WorkspaceFuturesPressureCache(TimeProvider clock, PeerTurnVolumeCache? leaders = null)
{
    internal static readonly TimeSpan India = TimeSpan.FromMinutes(330);
    private readonly object gate = new();
    private readonly Dictionary<(string Market, string Provider), Series> series = new();

    internal void Reset(string provider, string? market = null)
    {
        lock (gate)
        {
            if (provider == "Upstox" && market == null)
            {
                optionSeries.Clear();
                latestSensex = priorSensex = null;
            }
            if (provider == "Groww" && market is null or "sensex")
                latestGrowwSensex = priorGrowwSensex = null;
            foreach (var key in series.Keys.Where(k => k.Provider == provider && (market == null || market == k.Market)).ToArray())
                series.Remove(key);
        }
    }

    // A watchdog resubscription is not a contract change. Preserve closed
    // observations for diagnosis and the counter for duplicate detection,
    // never attribute the gap or a snapshot replayed across the renewal.
    internal void Renew(string market, string contract, string provider, string kind, DateTimeOffset at)
    {
        lock (gate)
        {
            if (!series.TryGetValue((market, provider), out var state) ||
                state.Contract != contract || state.Date != at.ToOffset(India).Date) return;
            state.WithdrawDepth(at, kind == "depth" ? "DepthRenewal" : "PriceRenewal");
        }
    }

    // A rejected depth frame is a withdrawal, not a new price stream. Never
    // bridge it with an older book, or erase already closed minutes and the
    // independent cumulative counter. A broken price stream still resets.
    internal void InvalidateGroww(string market, string kind, DateTimeOffset received)
    {
        lock (gate)
        {
            if (kind != "depth") series.Remove((market, "Groww"));
            else if (series.TryGetValue((market, "Groww"), out var state))
                state.WithdrawDepth(received);
        }
    }

    // Watchdog only. Never advance the last-classified clock or borrow another
    // provider's prices, prints or depth. A held option has a separate LTP check.
    internal bool QuietUpstox(FuturesDisplayContract contract, DateTimeOffset now)
    {
        lock (gate)
        {
            if (contract.Option is { } leg)
                return optionSeries.TryGetValue(leg.Key, out var active) && active.Leg == leg &&
                    active.Data.Quiet(now);
            return series.TryGetValue((contract.Market, "Upstox"), out var state) &&
                state.Contract == contract.Symbol && state.Quiet(now);
        }
    }

    internal bool QuietGroww(HistoricalFeedInstrument instrument, DateTimeOffset now)
    {
        lock (gate)
            return series.TryGetValue((instrument.Market, "Groww"), out var groww) &&
                series.TryGetValue((instrument.Market, "Upstox"), out var peer) &&
                groww.Contract == instrument.TradingSymbol && peer.Contract == groww.Contract &&
                groww.Quiet(now) && peer.Quiet(now) && groww.SameCounter(peer);
    }

    // Only a forward-moving native counter can refresh the trade clock.
    internal bool Observe(string market, string contract, string provider, DateTimeOffset received,
        DateTimeOffset? tradeAt, decimal? price, decimal? cumulative, decimal? quantity,
        DateTimeOffset? bookAt, decimal? bid, decimal? ask, int lotSize = 1, SensexPressureLeg? option = null,
        long? bidSize = null, long? askSize = null, PressureDepthLevel? second = null)
    {
        if (!InSession(received) || market is not ("nifty" or "sensex") ||
            provider is not ("Upstox" or "Groww") || string.IsNullOrWhiteSpace(contract)) return false;
        lock (gate)
        {
            var advanced = false;
            var key = (market, provider);
            var date = received.ToOffset(India).Date;
            Series? state;
            if (option != null)
            {
                if (market != "sensex" || provider != "Upstox" || option.Expiry < DateOnly.FromDateTime(date) ||
                    !optionSeries.TryGetValue(option.Key, out var active) || active.Leg != option ||
                    active.Data.Date != date || active.Data.Contract != contract) return false;
                state = active.Data;
            }
            else if (!series.TryGetValue(key, out state) || state.Contract != contract || state.Date != date)
                series[key] = state = new Series(contract, date, provider);
            if (tradeAt is { } at && at <= received && received - at <= TimeSpan.FromSeconds(4) &&
                InSession(at) && price is > 0 and < 1_000_000_000 && cumulative is > 0 and < 1_000_000_000_000_000)
            {
                advanced = state.Trade(at, received, price.Value, cumulative.Value, quantity, lotSize);
                if (option == null && series.TryGetValue((market, "Groww"), out var groww) &&
                    series.TryGetValue((market, "Upstox"), out var upstox) &&
                    groww.Date == upstox.Date && groww.Contract == upstox.Contract)
                {
                    groww.CheckVolumeUnits(upstox);
                    groww.Receipts?.CheckVolumeUnits(upstox);
                }
            }

            // Full frames contain the book AFTER the trade. Save it only for the next one.
            if (bookAt is { } stamp && stamp >= state.BookAt && stamp <= received &&
                received - stamp <= TimeSpan.FromSeconds(4))
            {
                if (option == null)
                    (state.Flow ??= new BookFlow()).Add(stamp, received, bid, bidSize, ask, askSize);
                state.UpdateBook(stamp, bid, ask, bidSize, askSize, tradeAt, price, cumulative, quantity, second);
                if (provider == "Groww") state.FinishPending(stamp, received);
                if (state.Receipts is { } receipts && stamp >= receipts.BookAt)
                {
                    receipts.UpdateBook(stamp, bid, ask, bidSize, askSize, second: second);
                    receipts.FinishPending(stamp, received);
                }
                if (bid > 0 && ask > bid && NiftyClosedMinuteRefresh.CloseAt(stamp) ==
                    NiftyClosedMinuteRefresh.CloseAt(received)) state.NoteDepth(stamp);
            }
            return advanced;
        }
    }

    private static bool InSession(DateTimeOffset at)
    {
        var local = at.ToOffset(India);
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            local.TimeOfDay >= new TimeSpan(9, 15, 0) && local.TimeOfDay < new TimeSpan(15, 30, 0);
    }

    internal bool HasSessionActivity(DateTimeOffset end)
    {
        if (!InSession(end.AddTicks(-1))) return false;
        var date = end.ToOffset(India).Date;
        lock (gate) return series.Values.Any(s => s.Date == date);
    }

    internal IReadOnlyList<WorkspaceFuturesPressure>? Read(string market)
    {
        var now = clock.GetUtcNow();
        if (!InSession(now)) return null;
        lock (gate)
        {
            series.TryGetValue((market, "Upstox"), out var primary);
            series.TryGetValue((market, "Groww"), out var backup);
            var rows = new List<WorkspaceFuturesPressure>(3);
            var end = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60);
            PressureWindow? fallback = null;
            if (market == "sensex" && now - end < TimeSpan.FromSeconds(8))
            {
                var decision = Decision(market, end, out var check);
                if (check?.State == "Ready" && decision.Selected is { } window &&
                    now - window.LastUtc <= TimeSpan.FromSeconds(8)) fallback = window;
            }
            for (var i = 0; i < 3; i++)
            {
                var first = primary?.Read(i, now, "Upstox");
                var second = backup?.Read(i, now, "Groww");
                var selected = first is null ? second : second is null || first.Contract != second.Contract ||
                    Quality(first.Confidence, first.CoveragePercent, first.Samples, first.AsOfUtc).CompareTo(
                    Quality(second.Confidence, second.CoveragePercent, second.Samples, second.AsOfUtc)) >= 0
                    ? first : second;
                if (fallback != null && selected?.Confidence is not ("High" or "Medium"))
                {
                    var share = i == 0 ? fallback.Buy : i == 1 ? fallback.FiveMinuteBuy : fallback.FifteenMinuteBuy;
                    var minutes = i == 0 ? 1 : i == 1 ? 5 : 15;
                    if (share.HasValue)
                        selected = new(minutes, end.AddMinutes(-minutes), fallback.LastUtc, fallback.Provider,
                            fallback.Contract, share, fallback.Confidence, fallback.CoveragePercent, fallback.Samples)
                            { OptionsConfirmed = true };
                }
                if (selected != null) rows.Add(selected);
            }
            return rows.Count == 0 ? null : rows;
        }
    }

    // Independent of trade direction. Only compare like contracts. Upstox wins
    // ties. A closed decision never changes because of the next candle's ticks.
    private static (int Grade, int Coverage, long Freshness, int Samples) Quality(
        string confidence, int coverage, int samples, DateTimeOffset last) =>
        (confidence switch { "High" => 3, "Medium" => 2, _ => samples >= 3 ? 1 : 0 },
            coverage, last.ToUnixTimeSeconds() / 2, samples);

    // A scan refers to a completed candle, not the chart's currently forming bucket.
    internal PressureWindow? AtClose(string market, DateTimeOffset end)
        => Decision(market, end).Selected;

    internal (PressureWindow? Selected, bool UpstoxReady, bool GrowwReady) Decision(string market, DateTimeOffset end)
        => Decision(market, end, out _);

    internal (PressureWindow? Selected, bool UpstoxReady, bool GrowwReady) Decision(
        string market, DateTimeOffset end, out SensexOptionCheck? options)
    {
        options = null;
        var now = clock.GetUtcNow();
        if (end > now || now - end > FuturesPressureEntryPolicy.Validity ||
            !InSession(end.AddTicks(-1)) || end.Ticks % TimeSpan.TicksPerMinute != 0) return default;
        lock (gate)
        {
            series.TryGetValue((market, "Upstox"), out var primary);
            series.TryGetValue((market, "Groww"), out var backup);
            var first = primary?.Closed(end, "Upstox");
            var second = GrowwWindow(backup, end);
            if (primary != null && backup != null && primary.Contract != backup.Contract) return default;
            var window = first is null ? second : second is null ||
                Quality(first.Confidence, first.CoveragePercent, first.Samples, first.LastUtc).CompareTo(
                Quality(second.Confidence, second.CoveragePercent, second.Samples, second.LastUtc)) >= 0
                ? first : second;
            var up = first?.QualifiedAt(end) == true;
            var groww = second?.QualifiedAt(end) == true;
            if (market == "sensex" && !up && !groww)
                window = ConfirmedOptions(end, out options) ?? window;
            return (window is null ? null : window with { Market = market }, up, groww);
        }
    }

    // Diagnostic only. A late read may explain a missed minute, never qualify it.
    internal PressureMinuteHealth Inspect(string market, string provider, DateTimeOffset end)
    {
        lock (gate)
        {
            if (!series.TryGetValue((market, provider), out var state)) return new("NoStream");
            var other = provider == "Groww" ? "Upstox" : "Groww";
            if (series.TryGetValue((market, other), out var peer) && state.Contract != peer.Contract)
                return new("ContractMismatch");
            return state.Inspect(end);
        }
    }

    private sealed partial class Series(string contract, DateTime date, string source, bool receipts = false)
    {
        public readonly string Contract = contract;
        public BookFlow? Flow;
        public Series? Receipts;
        private decimal verifiedOneLot;
        public readonly DateTime Date = date;
        private readonly record struct Book(DateTimeOffset At, decimal? Bid, decimal? Ask,
            DateTimeOffset QuietThrough);
        // V3 publication time is not the last trade time. Several depth-only packets
        // can overtake that trade; two books are not enough. Keep the most recent
        // strictly earlier snapshot, including withdrawals, never a subsequent book.
        private readonly Book[] books = new Book[256];
        private int nextBook, bookCount;
        public DateTimeOffset BookAt => bookCount == 0 ? default : PriorBook(1).At;
        private Book PriorBook(int offset) => books[(nextBook - offset + books.Length) % books.Length];
        // A changing book can prove transport continuity, never a print. For a
        // full stream the native last trade and cumulative counter must also
        // agree. Groww depth runs separately: require proven lot units and an
        // exact one-lot increment before accepting a subsequent quiet interval.
        private DateTimeOffset quietThrough;
        private (long? Bid, long? Ask) sizes;
        private PressureDepthLevel? secondLevel;

        internal bool Quiet(DateTimeOffset now) =>
            Date == now.ToOffset(India).Date && quietThrough > last && now >= quietThrough &&
            now - quietThrough <= TimeSpan.FromSeconds(4);

        internal bool SameCounter(Series peer) =>
            matchedCounters == 3 && volume > 0 && volume * counterFactor == peer.volume * peerFactor &&
            counterCount > 0 && peer.counterCount > 0 && PriorCounter(1).Price == peer.PriorCounter(1).Price;

        public void UpdateBook(DateTimeOffset at, decimal? bid, decimal? ask,
            long? bidSize = null, long? askSize = null, DateTimeOffset? tradeAt = null,
            decimal? price = null, decimal? cumulative = null, decimal? quantity = null,
            PressureDepthLevel? second = null)
        {
            var previous = bookCount > 0 ? PriorBook(1) : default;
            if (second?.Behind(bid, ask) != true) second = null;
            var changed = previous.Bid != bid || previous.Ask != ask || sizes != (bidSize, askSize) ||
                second.HasValue && secondLevel.HasValue && second != secondLevel;
            secondLevel = second;
            sizes = (bidSize, askSize);
            if (bid is not > 0 || ask is null || ask <= bid || bidSize is not > 0 || askSize is not > 0 ||
                counterCount == 0 || source == "Upstox" && (tradeAt != last || cumulative != volume ||
                    price != PriorCounter(1).Price || quantity is not > 0 || quantity != PriorCounter(1).LastQuantity))
                quietThrough = default;
            else if (changed && at > previous.At && at > last &&
                at - quietThrough <= TimeSpan.FromSeconds(8))
                quietThrough = at;
            if (at == BookAt && bookCount > 0)
            {
                books[(nextBook + books.Length - 1) % books.Length] = new(at, bid, ask, quietThrough);
                return;
            }
            books[nextBook] = new(at, bid, ask, quietThrough);
            nextBook = (nextBook + 1) % books.Length;
            bookCount = Math.Min(bookCount + 1, books.Length);
        }

        private Book Before(DateTimeOffset at)
        {
            for (var i = 1; i <= bookCount; i++)
            {
                var book = PriorBook(i);
                if (book.At < at) return book;
            }
            return default;
        }
        private readonly Bucket[] buckets = [new(1), new(5), new(15)];
        private readonly Dictionary<DateTimeOffset, Minute> history = new();
        // Diagnostic only. A valid book proves that a packet arrived, not that
        // the contract traded. Never use this clock to keep a trade alive.
        private readonly DateTimeOffset[] depthMinutes = new DateTimeOffset[16];
        public void NoteDepth(DateTimeOffset at)
        {
            var start = NiftyClosedMinuteRefresh.CloseAt(at);
            depthMinutes[(int)(start.ToUnixTimeSeconds() / 60 & 15)] = start;
        }

        public void WithdrawDepth(DateTimeOffset received, string reason = "DepthWithdrawn")
        {
            if (received < BookAt) return;
            if (reason != "PriceRenewal") Receipts?.WithdrawDepth(received, reason);
            pending.Clear();
            // Groww's independent depth topic survives a price-only renewal.
            if (source != "Groww" || reason != "PriceRenewal") Flow?.Clear();
            bookCount = nextBook = 0;
            UpdateBook(received, null, null);
            var end = NiftyClosedMinuteRefresh.CloseAt(received).AddMinutes(1);
            if (!history.TryGetValue(end, out var minute))
            {
                if (history.Count >= 16) history.Remove(history.Keys.Min());
                history[end] = minute = new();
            }
            minute.IncompleteReason = reason;
            foreach (var bucket in buckets) bucket.Clear();
        }
        private sealed class Minute
        {
            public decimal Buy, Sell, Total, IdentifiedSize;
            public int RecoveredBooks;
            public int Samples, VerifiedPauses;
            public int IncompleteSize, MissingBook, InsideSpread, SingleStep;
            public string? CounterProof;
            public DateTimeOffset Last;
            public string? IncompleteReason;
            public string? FirstGap;
            public int Coverage => Total > 0 ? (int)decimal.Floor(100 * (Buy + Sell) / Total) : 0;
            public int? Percent => Samples < 3 ? null : (int)decimal.Round(100 * Buy / (Buy + Sell));
            public bool Reliable => IncompleteReason == null && Samples >= 8 && Coverage >= 40;
        }

        public PressureMinuteHealth Inspect(DateTimeOffset end)
        {
            if (!history.TryGetValue(end, out var m))
            {
                var start = end.AddMinutes(-1);
                var hasDepth = depthMinutes[(int)(start.ToUnixTimeSeconds() / 60 & 15)] == start;
                return new("NoVolumeUpdate", Detail: hasDepth ? "DepthWithoutVolumeUpdate" : "NoDepthOrVolumeUpdate");
            }
            var reason = m.IncompleteReason != null ? "IncompleteMinute" : m.Samples < 8 ? "TooFewTrades" :
                end - m.Last > TimeSpan.FromSeconds(8) ? "StaleTrade" :
                m.Coverage < 40 ? "InsufficientVolume" :
                Closed(end, source)?.QualifiedAt(end) == true ? "Ready" : "NeedsFiveMinutes";
            return new(reason, m.Samples, m.Coverage, m.IncompleteSize, m.MissingBook, m.InsideSpread, m.SingleStep,
                m.IncompleteReason, m.VerifiedPauses, m.FirstGap, m.CounterProof,
                m.Total > 0 ? (int)decimal.Floor(100 * m.IdentifiedSize / m.Total) : null, m.RecoveredBooks);
        }

        public PressureWindow? Closed(DateTimeOffset end, string provider)
        {
            if (!history.TryGetValue(end, out var current) || current.Samples == 0 ||
                end - current.Last > TimeSpan.FromSeconds(8)) return null;
            var streak = 0;
            decimal buy = 0, classified = 0;
            int? previous = null, five = null, fifteen = null;
            int flips = 0, side = 0;
            for (var i = 0; i < 15; i++)
            {
                var key = end.AddMinutes(-i);
                if (!history.TryGetValue(key, out var minute) || !minute.Reliable ||
                    key - minute.Last > TimeSpan.FromSeconds(8)) break;
                streak++;
                buy += minute.Buy;
                classified += minute.Buy + minute.Sell;
                if (i == 1) previous = minute.Percent;
                if (i == 4) five = (int)decimal.Round(100 * buy / classified);
                if (i == 14) fifteen = (int)decimal.Round(100 * buy / classified);
                if (i >= 5) continue;
                var sign = minute.Percent switch { >= 60 => 1, <= 40 => -1, _ => 0 };
                if (sign != 0 && side != 0 && sign != side) flips++;
                if (sign != 0) side = sign;
            }
            var confidence = streak < 5 ? "Low" :
                current.Samples >= 20 && current.Coverage >= 80 ? "High" : "Medium";
            return new(provider, Contract, end, current.Last, current.Percent, previous, five, fifteen,
                current.Samples, current.Coverage, flips, confidence)
                { SingleLotEvidence = source == "Groww" && streak >= 5 };
        }
        private DateTimeOffset last;
        private decimal volume, matchedVolume;
        private readonly record struct Counter(DateTimeOffset At, decimal Volume, decimal Price, decimal? LastQuantity);
        private readonly Counter[] counters = new Counter[64];
        private int nextCounter, counterCount;
        private Counter PriorCounter(int i) => counters[(nextCounter + counters.Length - i) % counters.Length];
        private int expectedLot = 1, matchedCounters, counterFactor = 1, peerFactor = 1;

        // Groww's price_detailed message does not identify the counter scale or LTQ.
        // Establish the scale only on three distinct, matching native counter readings
        // for this same dated future. No borrowing of trade side, size or book, and
        // no retrospective reclassification. Without proof retain the +1 rule.
        public void CheckVolumeUnits(Series upstox)
        {
            // Snapshot streams are not synchronized. One can have advanced by
            // several prints before the other publishes the same observation.
            // Only compare recent native counters, never copy a price or side.
            if (expectedLot <= 1 || matchedCounters >= 3 || volume <= matchedVolume) return;
            // A broker can count lots while its peer counts individual units.
            // Test only the contract's known lot multiplier, never a fitted ratio.
            // Three distinct same-price matches are needed under ONE interpretation.
            if (matchedCounters > 0) TryMatch(upstox, counterFactor, peerFactor);
            else if (!TryMatch(upstox, 1, 1) && !TryMatch(upstox, expectedLot, 1) &&
                !TryMatch(upstox, 1, expectedLot)) TryMatch(upstox, expectedLot, expectedLot);
        }

        private bool TryMatch(Series upstox, int factor, int other)
        {
            var newest = last > upstox.last ? last : upstox.last;
            for (int g = 1, u = 1; g <= counterCount && u <= upstox.counterCount;)
            {
                var a = PriorCounter(g);
                var b = upstox.PriorCounter(u);
                if (a.Volume <= matchedVolume || b.Volume * other <= matchedVolume * factor ||
                    newest - a.At > TimeSpan.FromSeconds(1) || newest - b.At > TimeSpan.FromSeconds(1)) break;
                if (a.Volume * factor > b.Volume * other) { g++; continue; }
                if (a.Volume * factor < b.Volume * other) { u++; continue; }
                // A peer reported in lots must demonstrate an indivisible
                // one-step increase with a native last size of exactly one.
                var native = other == 1
                    ? b.Volume % expectedLot == 0 && b.LastQuantity is > 0 && b.LastQuantity % expectedLot == 0
                    : b.LastQuantity == 1 && u < upstox.counterCount &&
                      b.Volume == upstox.PriorCounter(u + 1).Volume + 1;
                if (native && a.Price == b.Price && a.Volume == decimal.Truncate(a.Volume))
                {
                    if (receipts)
                    {
                        if (a.At.ToUnixTimeSeconds() != b.At.ToUnixTimeSeconds() ||
                            b.LastQuantity * other != expectedLot || a.LastQuantity is not > 0 ||
                            a.LastQuantity != 1 && a.LastQuantity != expectedLot ||
                            matchedCounters > 0 && a.LastQuantity != verifiedOneLot)
                        {
                            g++; u++; continue;
                        }
                        verifiedOneLot = a.LastQuantity.Value;
                    }
                    counterFactor = factor;
                    peerFactor = other;
                    matchedVolume = a.Volume;
                    matchedCounters++;
                    return true;
                }
                g++; u++;
            }
            return false;
        }

        public bool Trade(DateTimeOffset at, DateTimeOffset received, decimal price, decimal current, decimal? quantity, int lotSize)
        {
            if (at < last || current == volume) return false;
            var advanced = current > volume;
            if (source == "Groww" && (lotSize != expectedLot || current < volume ||
                lotSize <= 1 || current != decimal.Truncate(current) ||
                matchedCounters > 0 && counterFactor == 1 && current % lotSize != 0))
            {
                expectedLot = Math.Max(1, lotSize);
                matchedVolume = matchedCounters = 0;
                counterFactor = peerFactor = 1;
                verifiedOneLot = 0;
                nextCounter = counterCount = 0;
            }
            if (current < volume)
            {
                // A reset cannot be joined to the previous counter.
                pending.Clear();
                Flow?.Clear();
                foreach (var bucket in buckets) bucket.Clear();
                history.Clear();
                nextCounter = counterCount = 0;
                bookCount = nextBook = 0;
                volume = 0;
            }
            if (volume > 0)
            {
                var delta = current - volume;
                // One indivisible counter step only. The full delta, including any
                // unclassified portion of a batch, remains in the denominator.
                var single = matchedCounters == 3 ? expectedLot / counterFactor : 1;
                var observed = receipts
                    ? matchedCounters == 3 && quantity == verifiedOneLot && at > last && delta >= single
                        ? single : 0m
                    : source == "Groww"
                    ? delta == single && current == decimal.Truncate(current) && at > last ? delta : 0m
                    : quantity > 0 && quantity <= delta ? quantity.Value : 0m;
                var book = Before(at);
                var valid = book.At < at && at - book.At <= TimeSpan.FromSeconds(2) &&
                    book.Bid > 0 && book.Ask > book.Bid;
                var buy = valid && price >= book.Ask ? observed : 0;
                var sell = valid && price <= book.Bid ? observed : 0;
                // Even after a chain of book updates the first returning trade must
                // explain the entire delta. Batches, lost frames, and stale books fail closed.
                var gap = at - last > TimeSpan.FromSeconds(8);
                // The newest book can postdate a delayed execution. Only use continuity
                // known at the snapshot strictly before that execution (also for options).
                var proof = book.QuietThrough;
                var verifiedPause = gap && proof > last && proof < at &&
                    at - proof <= TimeSpan.FromSeconds(8) && valid && observed == delta &&
                    (source == "Upstox" || matchedCounters == 3);
                var broken = gap && !verifiedPause;
                foreach (var bucket in buckets) bucket.Add(last, at, delta, buy, sell, broken);
                var end = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds() / 60 * 60 + 60);
                // Never revise an already closed reading with a delayed tick.
                if (received < end)
                {
                    if (!history.TryGetValue(end, out var minute))
                    {
                        if (history.Count >= 16) history.Remove(history.Keys.Min());
                        history[end] = minute = new Minute {
                            IncompleteReason = last > end.AddSeconds(-58) ? "MissingMinuteStart" : null
                        };
                    }
                    minute.Total += delta;
                    // Upper bound before matching prices to quotes, never a side estimate.
                    minute.IdentifiedSize += observed;
                    if (verifiedPause) minute.VerifiedPauses++;
                    if (observed < delta) minute.IncompleteSize++;
                    if (!valid)
                    {
                        minute.MissingBook++;
                        if (source == "Groww" && !broken && observed > 0 && BookAt < at &&
                            received - at <= TimeSpan.FromSeconds(2))
                            AwaitBook(at, end, price, observed);
                    }
                    else if (price > book.Bid && price < book.Ask) minute.InsideSpread++;
                    if (source == "Groww")
                    {
                        minute.SingleStep = single;
                        minute.CounterProof = matchedCounters < 3 ? "unconfirmed" :
                            counterFactor == 1 ? "units" : "lots";
                    }
                    if (broken)
                    {
                        minute.IncompleteReason ??= "TradeGapOverEightSeconds";
                        minute.FirstGap ??= !valid ? "no fresh pre-trade book" :
                            source == "Groww" && matchedCounters != 3 ? "unconfirmed counter units" :
                            observed != delta ? "unverified volume jump" : "book continuity missing";
                    }
                    if (buy + sell > 0)
                    {
                        minute.Samples++;
                        minute.Buy += buy;
                        minute.Sell += sell;
                        minute.Last = at;
                    }
                }
            }
            volume = current;
            last = quietThrough = at;
            counters[nextCounter] = new(at, current, price, quantity);
            nextCounter = (nextCounter + 1) % counters.Length;
            counterCount = Math.Min(counters.Length, counterCount + 1);
            return advanced;
        }

        public WorkspaceFuturesPressure? Read(int i, DateTimeOffset now, string provider) =>
            buckets[i].Read(Contract, now, provider);
    }

    private sealed class Bucket(int minutes)
    {
        private DateTimeOffset open, lastClassified;
        private decimal total, buys, sells;
        private int samples;
        private bool partial;
        public void Clear() => open = default;
        public void Add(DateTimeOffset previous, DateTimeOffset at, decimal delta, decimal buy, decimal sell, bool broken)
        {
            // IST 09:15 aligns to all three UTC minute buckets.
            if (open == default || at >= open.AddMinutes(minutes))
            {
                var seconds = at.ToUnixTimeSeconds();
                open = DateTimeOffset.FromUnixTimeSeconds(seconds - seconds % (minutes * 60));
                total = buys = sells = samples = 0;
                lastClassified = default;
                partial = previous > open.AddSeconds(2);
            }
            partial |= broken;
            total += delta;
            Attribute(at, buy, sell);
        }

        public void Attribute(DateTimeOffset at, decimal buy, decimal sell)
        {
            if (open == default || at < open || at >= open.AddMinutes(minutes)) return;
            if (buy + sell <= 0) return;
            buys += buy;
            sells += sell;
            samples++;
            if (at > lastClassified) lastClassified = at;
        }

        public WorkspaceFuturesPressure? Read(string contract, DateTimeOffset now, string provider)
        {
            if (samples == 0 || lastClassified > now || now - lastClassified > TimeSpan.FromSeconds(8) ||
                now >= open.AddMinutes(minutes)) return null;
            var covered = buys + sells;
            var coverage = (int)decimal.Floor(100 * covered / total);
            // Data quality, not the probability of a move. Never extrapolate the
            // entire volume of a batched update, even when its last price is clear.
            var confidence = partial ? "Low" :
                samples >= 20 && coverage >= 80 ? "High" :
                samples >= 8 && coverage >= 40 ? "Medium" : "Low";
            int? buy = samples >= 3 ? (int)decimal.Round(100 * buys / covered) : null;
            return new(minutes, open, lastClassified, provider, contract, buy, confidence, coverage, samples);
        }
    }
}
