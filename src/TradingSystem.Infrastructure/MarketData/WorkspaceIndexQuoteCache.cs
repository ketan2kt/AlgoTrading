using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

// The display cache is not an input to trading. At ingress only, forward
// authentic timestamped Groww index marks separately to pressure.
// Never polls, changes provider selection, or advances trading/capture clocks.
internal sealed class WorkspaceIndexQuoteCache(TimeProvider clock, WorkspaceFuturesPressureCache? pressure = null) : IWorkspaceIndexQuoteSink
{
    private readonly ConcurrentDictionary<string, WorkspaceIndexQuote> latest = new();
    private readonly Dictionary<string, Channel<bool>> changes = MarketWorkspaceRefreshQueue.Markets
        .ToDictionary(m => m, _ => Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }));

    public void Observe(GrowwQuoteRequest request, GrowwQuote quote, DateTimeOffset receivedAtUtc)
    {
        var market = request.Segment == "CASH" ? (request.Exchange, request.TradingSymbol) switch
        { ("NSE", "NIFTY") => "nifty", ("BSE", "SENSEX") => "sensex", _ => null } : null;
        var native = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds);
        if (market == "sensex" && quote.Source == "Groww" && native is { } stamp &&
            receivedAtUtc <= clock.GetUtcNow())
            pressure?.SensexSpot(new(market, quote.LastPrice, quote.Source, stamp, receivedAtUtc));
        if (market is not null && (native ?? quote.ObservedAtUtc) is { } source)
            Observe(market, quote.LastPrice, quote.Source, source, receivedAtUtc);
    }

    internal void Observe(string market, decimal price, string provider, DateTimeOffset source, DateTimeOffset received)
    {
        var now = clock.GetUtcNow();
        if (!changes.TryGetValue(market, out var channel) || price <= 0 || source > received || received > now ||
            now - source > TimeSpan.FromSeconds(30) || now - received > TimeSpan.FromSeconds(4)) return;
        var value = new WorkspaceIndexQuote(market, price, provider, source, received);
        var stored = latest.AddOrUpdate(market, value, (_, old) =>
            source > old.SourceAtUtc || source == old.SourceAtUtc && received > old.ReceivedAtUtc ? value : old);
        if (ReferenceEquals(stored, value)) channel.Writer.TryWrite(true);
    }
    public WorkspaceIndexQuote? Read(string market)
    {
        var quote = latest.GetValueOrDefault(market);
        return quote == null || pressure == null ? quote : quote with
        {
            FuturesPressure = pressure.Read(market),
            BookPressure = pressure.BookReadings(market)
        };
    }
    internal ChannelReader<bool> Changes(string market) => changes[market].Reader;
}

internal sealed partial class WorkspaceIndexQuoteWorker(WorkspaceIndexQuoteCache quotes,
    ILiveMarketDataPublisher publisher, IOptions<LiveNiftyOptions> options,
    ILogger<WorkspaceIndexQuoteWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken token) => !options.Value.Enabled ? Task.CompletedTask :
        Task.WhenAll(MarketWorkspaceRefreshQueue.Markets.Select(m => RunAsync(m, token)));
    private async Task RunAsync(string market, CancellationToken token)
    {
        await foreach (var _ in quotes.Changes(market).ReadAllAsync(token))
        {
            try
            {
                if (quotes.Read(market) is not { } value) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                await publisher.PublishIndexQuoteAsync(value, timeout.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { Failed(logger, market, error); }
        }
    }
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} display index delivery failed; original quote clocks remain unchanged.")]
    private static partial void Failed(ILogger logger, string market, Exception error);
}
