namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class SensexContinuationFeed
{
    private readonly Queue<DateTimeOffset> recentBookReads = new();
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(800);

    // Only while a specific watch is active. No overlapping calls for the same
    // contract, no second broker clock and no cached/LTP-only substitutes.
    internal async Task RecoverTradeAsync(Binding binding, DateTimeOffset start, ISensexOptionSnapshots reader,
        WatchTrace trace, CancellationToken token)
    {
        long version;
        var end = start.AddMinutes(1);
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (token.IsCancellationRequested || now < start + Quiet || now >= end ||
                !contracts.TryGetValue(binding.Key, out var series) || !ReferenceEquals(series.Contract, binding) ||
                now - series.LatestTrade < Quiet || now < series.NextBookRead) return;
            while (recentBookReads.TryPeek(out var at) && now - at >= TimeSpan.FromMinutes(30))
                recentBookReads.Dequeue();
            if (recentBookReads.Count >= 180) { trace.BookResult = "Budget"; return; }
            recentBookReads.Enqueue(now);
            trace.BookReads++;
            series.NextBookRead = now.AddMilliseconds(900);
            version = generation;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(600));
            var quote = await reader.TradeAsync(binding, timeout.Token).WaitAsync(timeout.Token);
            lock (sync)
            {
                var received = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || version != generation || received >= end ||
                    !contracts.TryGetValue(binding.Key, out var series) || !ReferenceEquals(series.Contract, binding))
                { trace.BookResult = "ExpiredOrChanged"; return; }
                if (quote is not { LastTradeTimeEpochMilliseconds: { } epoch, LastPrice: > 0, ObservedAtUtc: { } published }
                    || !Tradable(quote) || published > received || epoch > published.ToUnixTimeMilliseconds())
                { trace.BookResult = "NoValidBook"; return; }
                var at = DateTimeOffset.FromUnixTimeMilliseconds(epoch);
                if (at < start || received - at > Fresh)
                { trace.BookResult = "OldTrade"; return; }
                if (at <= series.LatestTrade)
                { trace.BookResult = "NoNewTrade"; return; }
                // The normal watcher consumes this only at its next pass, with
                // its own gap, continuity, trigger, offer and freshness checks.
                Print(binding.Key, at, received, quote);
                trace.BookTrades++;
                trace.BookResult = "NewTrade";
            }
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) trace.BookResult = error.GetType().Name;
        }
    }
}
