using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Diagnostics;

// Broker requests after close only. During the session reuse the two latest
// routine histories. No historical imports, account renewal,
// changes to active routes, chart reconstruction or re-evaluation of trades.
internal sealed class SensexVolumeAudit(IServiceScopeFactory scopes, TimeProvider clock,
    SensexVolumeReview? review = null) : ISensexVolumeAudit
{
    private readonly Lock gate = new();
    private Task<SensexVolumeReport?>? pending;
    private DateTimeOffset refreshAt;
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    public Task<SensexVolumeReport?> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow().ToOffset(India);
        if (now.TimeOfDay < new TimeSpan(15, 30, 0))
            return Task.FromResult(Buffered(now));
        lock (gate)
        {
            if (pending == null || pending.IsCompleted && now >= refreshAt)
            {
                refreshAt = now.AddMinutes(5);
                pending = FetchAsync(DateOnly.FromDateTime(now.DateTime));
            }
            return pending.WaitAsync(cancellationToken);
        }
    }

    private SensexVolumeReport? Buffered(DateTimeOffset now)
    {
        if (review == null) return null;
        var day = DateOnly.FromDateTime(now.DateTime);
        var start = new DateTimeOffset(day.ToDateTime(new(9, 15)), India);
        var samples = review.Samples().Where(s => s.Through >= start && s.Through <= now)
            .OrderByDescending(s => s.Through).ToArray();
        if (samples.FirstOrDefault() is not { } front) return null;
        var matching = samples.Where(s => s.Contract == front.Contract && s.Symbol == front.Symbol);
        var groww = matching.SingleOrDefault(s => s.Rows.Source == "Groww");
        var upstox = matching.SingleOrDefault(s => s.Rows.Source == "Upstox");
        static string Status(SensexVolumeReview.Sample? s) => s == null ? "NotObserved" :
            $"Buffered through {s.Through.ToOffset(India):HH:mm}";
        return new(day, front.Contract, front.Symbol, Status(groww), Status(upstox),
            Compare(start, groww?.Rows, upstox?.Rows).Where(m => m.Close <= front.Through)
                .Select(m => m with { Groww = m.Close <= groww?.Through ? m.Groww : null,
                    Upstox = m.Close <= upstox?.Through ? m.Upstox : null }).ToArray());
    }

    private async Task<SensexVolumeReport?> FetchAsync(DateOnly day)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var future = await IndexCloseReads.FrontAsync(services.GetRequiredService<TradingDbContext>(),
            TradingMarketCatalog.Sensex, day, token);
        if (future == null || string.IsNullOrWhiteSpace(future.GrowwSymbol)) return null;
        var start = new DateTimeOffset(day.ToDateTime(new(9, 15)), India).ToUniversalTime();
        var request = new GrowwHistoricalCandleRequest("BSE", "FNO", future.GrowwSymbol,
            start, start.AddMinutes(375), "1minute");

        async Task<GrowwHistoricalCandles?> ReadGroww()
        {
            var access = await services.GetRequiredService<IGrowwTokenVault>().GetValidTokenAsync(token);
            if (string.IsNullOrWhiteSpace(access)) return null;
            var gateway = (GrowwReadOnlyGateway)services.GetRequiredService<IGrowwReadOnlyGateway>();
            return await gateway.ReadVolumeHistoryAsync(request, access, token);
        }

        var groww = ReadProviderAsync("Groww", ReadGroww);
        var upstox = ReadProviderAsync("Upstox", async () =>
            await services.GetRequiredService<UpstoxPaperDataClient>().GetHistoryAsync(request, token, refreshClose: true));
        var left = await groww;
        var right = await upstox;
        return new(day, future.Id, future.TradingSymbol, left.Status, right.Status,
            Compare(start, left.Rows, right.Rows));
    }

    internal static async Task<(string Status, GrowwHistoricalCandles? Rows)> ReadProviderAsync(
        string source, Func<Task<GrowwHistoricalCandles?>> read)
    {
        try
        {
            var rows = await read();
            if (rows == null) return ("SessionUnavailable", null);
            if (rows.IntervalInMinutes != 1 || rows.Source != source) return ("InvalidSourceOrInterval", null);
            return (rows.Candles.Count > 0 ? "Received" : "NoRows", rows);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (ex switch
            {
                OperationCanceledException or TimeoutException => "Timeout",
                GrowwApiException { StatusCode: 401 or 403 } => "SessionUnavailable",
                GrowwApiException { StatusCode: 429 } => "RateLimited",
                _ => "HistoryUnavailable"
            }, null);
        }
    }

    internal static SensexVolumeMinute[] Compare(DateTimeOffset open,
        GrowwHistoricalCandles? groww, GrowwHistoricalCandles? upstox)
    {
        static Dictionary<string, long?> Index(GrowwHistoricalCandles? rows)
        {
            var index = new Dictionary<string, long?>(StringComparer.Ordinal);
            if (rows == null) return index;
            foreach (var row in rows.Candles)
            {
                var key = row.SourceTimestamp;
                index[key] = row.VolumeOmitted || row.Volume < 0 || index.TryGetValue(key, out var old) && old != row.Volume
                    ? null : row.Volume;
            }
            return index;
        }
        var left = Index(groww);
        var right = Index(upstox);
        return Enumerable.Range(0, 375).Select(offset =>
        {
            var at = open.AddMinutes(offset).ToOffset(India);
            var key = at.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            return new SensexVolumeMinute(at.AddMinutes(1), left.GetValueOrDefault(key), right.GetValueOrDefault(key));
        }).ToArray();
    }
}
