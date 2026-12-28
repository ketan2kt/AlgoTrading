using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;

namespace TradingSystem.Infrastructure.MarketData;

// Supplemental historical evidence only. Never switch the chart/management feed,
// refresh a quote timestamp, or let an optional read outlive the entry deadline.
internal static class EntryPremiumResponse
{
    internal sealed record Evidence(PremiumResponseResult? Response, decimal? PremiumRise, string? Unavailable);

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
        TimeProvider clock, DateTimeOffset? expiresAt, CancellationToken token) =>
        (await ReadEvidenceAsync(window, null, growwSymbol, source, fetch, clock, expiresAt, token)).Response;

    internal static Task<Evidence> ReadEvidenceAsync(PremiumResponseWindow? window,
        NiftyAfternoonWindow? afternoon, string? growwSymbol, string source, IGrowwReadOnlyGateway gateway,
        TimeProvider clock, DateTimeOffset? expiresAt, CancellationToken token) =>
        ReadEvidenceAsync(window, afternoon, growwSymbol, source,
            gateway is PaperMarketDataGateway paper ? paper.ReadPremiumHistoryAsync :
                (_, request, ct) => gateway.GetHistoricalCandlesAsync(request, ct), clock, expiresAt, token);

    internal static async Task<Evidence> ReadEvidenceAsync(PremiumResponseWindow? window,
        NiftyAfternoonWindow? afternoon, string? growwSymbol, string source,
        Func<string, GrowwHistoricalCandleRequest, CancellationToken, Task<GrowwHistoricalCandles>> fetch,
        TimeProvider clock, DateTimeOffset? expiresAt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (window is null && afternoon is null) return new(null, null, null);
        // Both Nifty checks use the same six closed minutes. A call without
        // a response window must not acquire the put's gain requirement.
        var first = window?.FirstOpen ?? afternoon!.FirstOpen;
        var end = window?.EndUtc ?? afternoon!.EndUtc;
        Evidence Missing(string reason) => new(window?.Missing(reason, source), null, reason);
        if (string.IsNullOrWhiteSpace(growwSymbol) || source is not ("Groww" or "Upstox"))
            return Missing("Missing contract or provider");

        var now = clock.GetUtcNow();
        var budget = TimeSpan.FromMilliseconds(850);
        if (expiresAt is { } deadline && deadline - now < budget) budget = deadline - now;
        if (now < end || budget <= TimeSpan.Zero)
            return Missing("Incomplete or expired window");
        using var timeout = new CancellationTokenSource(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        try
        {
            var request = new GrowwHistoricalCandleRequest(window?.Exchange ?? "NSE", "FNO", growwSymbol,
                first, end, "1minute");
            var history = await fetch(source, request, linked.Token).WaitAsync(linked.Token);
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested || clock.GetUtcNow() >= now + budget)
                return Missing("History deadline");
            if (history.Source != source || history.IntervalInMinutes != 1)
                return Missing("Wrong provider or interval");
            var bars = history.Candles.Select(c => new StrategyPriceBar(
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp),
                c.Open, c.High, c.Low, c.Close, c.Volume)).ToArray();
            var response = window?.Measure(bars, source);
            var rise = afternoon?.PremiumRise(bars);
            return new(response, rise, afternoon != null && rise == null ? "Incomplete premium evidence" : null);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is GrowwApiException or HttpRequestException or TimeoutException or OperationCanceledException
                or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException
                or System.Data.Common.DbException or FormatException)
        {
            return Missing(error.GetType().Name);
        }
    }
}
