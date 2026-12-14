using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;

namespace TradingSystem.Infrastructure.MarketData;

// Supplemental historical evidence only. Never switch the chart/management feed,
// refresh a quote timestamp, or let an optional read outlive the entry deadline.
internal static class EntryPremiumResponse
{
    internal static Task<PremiumResponseResult?> ReadAsync(PremiumResponseWindow? window,
        string? growwSymbol, string source, IGrowwReadOnlyGateway gateway, TimeProvider clock,
        DateTimeOffset? expiresAt, CancellationToken token)
    {
        if (gateway is PaperMarketDataGateway paper)
            return ReadAsync(window, growwSymbol, source, paper.ReadPremiumHistoryAsync, clock, expiresAt, token);

        return ReadAsync(window, growwSymbol, source, (_, request, ct) =>
            gateway.GetHistoricalCandlesAsync(request, ct), clock, expiresAt, token);
    }

    internal static async Task<PremiumResponseResult?> ReadAsync(PremiumResponseWindow? window,
        string? growwSymbol, string source,
        Func<string, GrowwHistoricalCandleRequest, CancellationToken, Task<GrowwHistoricalCandles>> fetch,
        TimeProvider clock, DateTimeOffset? expiresAt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (window is null) return null;
        if (string.IsNullOrWhiteSpace(growwSymbol) || source is not ("Groww" or "Upstox"))
            return window.Missing("Missing contract or provider", source);

        var now = clock.GetUtcNow();
        var budget = TimeSpan.FromMilliseconds(850);
        if (expiresAt is { } deadline && deadline - now < budget) budget = deadline - now;
        if (now < window.EndUtc || budget <= TimeSpan.Zero)
            return window.Missing("Incomplete or expired window", source);
        using var timeout = new CancellationTokenSource(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        try
        {
            var request = new GrowwHistoricalCandleRequest(window.Exchange, "FNO", growwSymbol,
                window.FirstOpen, window.EndUtc, "1minute");
            var history = await fetch(source, request, linked.Token).WaitAsync(linked.Token);
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested || clock.GetUtcNow() >= now + budget)
                return window.Missing("History deadline", source);
            if (history.Source != source || history.IntervalInMinutes != 1)
                return window.Missing("Wrong provider or interval", source);
            return window.Measure(history.Candles.Select(c => new StrategyPriceBar(
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp),
                c.Open, c.High, c.Low, c.Close, c.Volume)), source);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is GrowwApiException or HttpRequestException or TimeoutException or OperationCanceledException
                or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException
                or System.Data.Common.DbException or FormatException)
        {
            return window.Missing(error.GetType().Name, source);
        }
    }
}
