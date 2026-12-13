using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

// Separate counters per contract and provider. Never treat resting quantities as
// traded volume. Only the most recent execution within a volume jump is known.
internal sealed class WorkspaceFuturesPressureCache(TimeProvider clock)
{
    internal static readonly TimeSpan India = TimeSpan.FromMinutes(330);
    private readonly object gate = new();
    private readonly Dictionary<(string Market, string Provider), Series> series = new();

    internal void Reset(string provider, string? market = null)
    {
        lock (gate)
            foreach (var key in series.Keys.Where(k => k.Provider == provider && (market == null || market == k.Market)).ToArray())
                series.Remove(key);
    }

    internal void Observe(string market, string contract, string provider, DateTimeOffset received,
        DateTimeOffset? tradeAt, decimal? price, decimal? cumulative, decimal? quantity,
        DateTimeOffset? bookAt, decimal? bid, decimal? ask)
    {
        if (!InSession(received) || market is not ("nifty" or "bank-nifty" or "sensex") ||
            provider is not ("Upstox" or "Groww") || string.IsNullOrWhiteSpace(contract)) return;
        lock (gate)
        {
            var key = (market, provider);
            var date = received.ToOffset(India).Date;
            if (!series.TryGetValue(key, out var state) || state.Contract != contract || state.Date != date)
                series[key] = state = new Series(contract, date, provider);
            if (tradeAt is { } at && at <= received && received - at <= TimeSpan.FromSeconds(4) &&
                InSession(at) && price is > 0 and < 1_000_000_000 && cumulative is > 0 and < 1_000_000_000_000_000)
                state.Trade(at, received, price.Value, cumulative.Value, quantity);

            // Full frames contain the book AFTER the trade. Save it only for the next one.
            if (bookAt is { } stamp && stamp >= state.BookAt && stamp <= received &&
                received - stamp <= TimeSpan.FromSeconds(4))
            {
                state.UpdateBook(stamp, bid, ask);
            }
        }
    }

    private static bool InSession(DateTimeOffset at)
    {
        var local = at.ToOffset(India);
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            local.TimeOfDay >= new TimeSpan(9, 15, 0) && local.TimeOfDay < new TimeSpan(15, 30, 0);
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
            for (var i = 0; i < 3; i++)
            {
                var first = primary?.Read(i, now, "Upstox");
                var second = backup?.Read(i, now, "Groww");
                var selected = first is null ? second : second is null || first.Contract != second.Contract ||
                    Quality(first.Confidence, first.CoveragePercent, first.Samples, first.AsOfUtc).CompareTo(
                    Quality(second.Confidence, second.CoveragePercent, second.Samples, second.AsOfUtc)) >= 0
                    ? first : second;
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
    {
        var now = clock.GetUtcNow();
        if (end > now || now - end > FuturesPressureEntryPolicy.Validity ||
            !InSession(end.AddTicks(-1)) || end.Ticks % TimeSpan.TicksPerMinute != 0) return default;
        lock (gate)
        {
            series.TryGetValue((market, "Upstox"), out var primary);
            series.TryGetValue((market, "Groww"), out var backup);
            var first = primary?.Closed(end, "Upstox");
            var second = backup?.Closed(end, "Groww");
            if (primary != null && backup != null && primary.Contract != backup.Contract) return default;
            var window = first is null ? second : second is null ||
                Quality(first.Confidence, first.CoveragePercent, first.Samples, first.LastUtc).CompareTo(
                Quality(second.Confidence, second.CoveragePercent, second.Samples, second.LastUtc)) >= 0
                ? first : second;
            return (window is null ? null : window with { Market = market },
                first?.QualifiedAt(end) == true, second?.QualifiedAt(end) == true);
        }
    }

    private sealed class Series(string contract, DateTime date, string source)
    {
        public readonly string Contract = contract;
        public readonly DateTime Date = date;
        private readonly record struct Book(DateTimeOffset At, decimal? Bid, decimal? Ask);
        private Book latest, previousBook;
        public DateTimeOffset BookAt => latest.At;
        public void UpdateBook(DateTimeOffset at, decimal? bid, decimal? ask)
        {
            // Groww price and depth arrive on independent topics. When the
            // equal-time book arrives first it is NOT the pre-trade book.
            if (at > latest.At) previousBook = latest;
            latest = new(at, bid, ask);
        }
        private readonly Bucket[] buckets = [new(1), new(5), new(15)];
        private readonly Dictionary<DateTimeOffset, Minute> history = new();
        private sealed class Minute
        {
            public decimal Buy, Sell, Total;
            public int Samples;
            public DateTimeOffset Last;
            public bool Partial;
            public int Coverage => Total > 0 ? (int)decimal.Floor(100 * (Buy + Sell) / Total) : 0;
            public int? Percent => Samples < 3 ? null : (int)decimal.Round(100 * Buy / (Buy + Sell));
            public bool Reliable => !Partial && Samples >= 8 && Coverage >= 40;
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
        private decimal volume;

        public void Trade(DateTimeOffset at, DateTimeOffset received, decimal price, decimal current, decimal? quantity)
        {
            if (at < last || current == volume) return;
            if (current < volume)
            {
                // A reset cannot be joined to the previous counter.
                foreach (var bucket in buckets) bucket.Clear();
                history.Clear();
                latest = previousBook = default;
                volume = 0;
            }
            if (volume > 0)
            {
                var delta = current - volume;
                // Groww has no LTQ. Only an advancing integer counter by exactly
                // one is unambiguous. A batch still counts fully against coverage.
                // Never substitute resting depth or one guessed lot for a batch.
                var observed = source == "Groww"
                    ? delta == 1 && current == decimal.Truncate(current) && at > last ? 1m : 0m
                    : quantity > 0 && quantity <= delta ? quantity.Value : 0m;
                var book = latest.At < at ? latest : previousBook;
                var valid = book.At < at && at - book.At <= TimeSpan.FromSeconds(2) &&
                    book.Bid > 0 && book.Ask > book.Bid;
                var buy = valid && price >= book.Ask ? observed : 0;
                var sell = valid && price <= book.Bid ? observed : 0;
                foreach (var bucket in buckets) bucket.Add(last, at, delta, buy, sell);
                var end = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds() / 60 * 60 + 60);
                // Never revise an already closed reading with a delayed tick.
                if (received < end)
                {
                    if (!history.TryGetValue(end, out var minute))
                    {
                        if (history.Count >= 16) history.Remove(history.Keys.Min());
                        history[end] = minute = new Minute { Partial = last > end.AddSeconds(-58) ||
                            at - last > TimeSpan.FromSeconds(8) };
                    }
                    minute.Total += delta;
                    minute.Partial |= at - last > TimeSpan.FromSeconds(8);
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
            last = at;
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
        public void Add(DateTimeOffset previous, DateTimeOffset at, decimal delta, decimal buy, decimal sell)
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
            partial |= at - previous > TimeSpan.FromSeconds(8);
            total += delta;
            if (buy + sell <= 0) return;
            buys += buy;
            sells += sell;
            samples++;
            lastClassified = at;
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
