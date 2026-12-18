using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed record PressureObservation(string Market, Guid Underlying, DateTimeOffset EndUtc,
    DateTimeOffset SeenUtc, decimal Spot, Direction? Selected, PressureWindow? Window,
    PressureOpinion Opinion, Guid? EntryId = null, int Version = 1)
{
    public bool? UpstoxReady { get; init; }
    public bool? GrowwReady { get; init; }
    public PressureMinuteHealth? UpstoxMinute { get; init; }
    public PressureMinuteHealth? GrowwMinute { get; init; }
    public PressureMinuteHealth? GrowwQuoteMinute { get; init; }
    public SensexOptionCheck? SensexOptions { get; init; }
    public bool BookChecked { get; init; }
    public bool FeedOnly { get; init; }
    public WorkspaceBookPressure? Book { get; init; }
    public NativeMinuteTrace? MinuteArrival { get; init; }
    public bool DecisionLate { get; init; }
}

// No broker calls, DB operations or waits in the entry path. This observer has no
// permission to approve, reject, submit or modify trades. The ledger confirms fills.
internal sealed partial class PressureShadowObserver(WorkspaceFuturesPressureCache cache, TimeProvider clock,
    TradingEngineEvidenceRecorder evidence, ILogger<PressureShadowObserver> logger,
    NativeMinuteTimings? arrivals = null, PaperDataSource? sources = null) : BackgroundService
{
    private readonly Channel<PressureObservation> pending = Channel.CreateBounded<PressureObservation>(
        new BoundedChannelOptions(96) { SingleReader = true, AllowSynchronousContinuations = false });

    public PressureObservation? Scan(string market, Guid underlying, IReadOnlyList<StrategyPriceBar> bars,
        int interval, Direction? selected, EntryOpportunity? intent = null, string? delay = null)
    {
        if (market is not ("nifty" or "sensex") || interval != 60 || bars.Count == 0)
            return null;
        try
        {
            var bar = bars[^1];
            var end = bar.OpenTimeUtc.AddMinutes(1);
            var seen = clock.GetUtcNow();
            if (seen < end || seen >= end.AddMinutes(1)) return null;
            var (window, upstoxReady, growwReady) = cache.Decision(market, end, out var options);
            var opinion = PressureShadowPolicy.Evaluate(bars, end, selected, window);
            if (delay != null) opinion = new("Deferred",opinion.Reason,selected);
            else if (intent?.PressureTrigger != null) opinion = new("Advanced","PullbackTurn",selected);
            var scan = new PressureObservation(market, underlying, end, seen, bar.Close, selected, window, opinion)
            {
                UpstoxReady = upstoxReady, GrowwReady = growwReady,
                SensexOptions = options,
                BookChecked = seen - end <= FuturesPressureEntryPolicy.Validity,
                Book = cache.BookAtClose(market, end),
                MinuteArrival = sources != null
                    ? arrivals?.Read(market, sources.GetSource(market), end) : null,
                DecisionLate = seen - end > FuturesPressureEntryPolicy.Validity,
                UpstoxMinute = cache.Inspect(market, "Upstox", end),
                GrowwQuoteMinute = cache.ReceiptHealth(market,end),
                GrowwMinute = cache.Inspect(market, "Groww", end)
            };
            if (Enqueue(scan) && !scan.DecisionLate) lastTimely[market] = end;
            return scan;
        }
        catch (Exception ex) { LogUnavailable(logger, ex); return null; }
    }

    public void AtEntry(PressureObservation? scan, Guid entryId, Direction? selected)
    {
        if (scan is null) return;
        try
        {
            var seen = clock.GetUtcNow();
            var opinion = scan.Opinion;
            if (scan.Selected is null || selected != scan.Selected || seen < scan.SeenUtc ||
                scan.Window is null || cache.AtClose(scan.Market, scan.EndUtc) != scan.Window)
                opinion = new("Unrated", "DecisionChangedOrExpired", selected);
            Enqueue(scan with { EntryId = entryId, SeenUtc = seen, Opinion = opinion });
        }
        catch (Exception ex) { LogUnavailable(logger, ex); }
    }

    private bool Enqueue(PressureObservation row)
    {
        if (pending.Writer.TryWrite(row)) return true;
        LogDropped(logger, row.Market);
        return false;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ConsumeAsync(stoppingToken), ObserveFeedAsync(stoppingToken));

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        await foreach (var row in pending.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await evidence.RecordAsync(row.Market, "pressure", row.FeedOnly ? "Feed" : row.EntryId.HasValue ? "Entry" : "Scan",
                    row.Opinion.Action, $"{row.EndUtc:O}:{row.Opinion.Reason}:{row.EntryId:N}",
                    row.SeenUtc, row, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { LogUnavailable(logger, ex); }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pressure observation unavailable; trading unaffected.")]
    private static partial void LogUnavailable(ILogger logger, Exception exception);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Pressure queue full for {Market}; observation dropped.")]
    private static partial void LogDropped(ILogger logger, string market);
}
