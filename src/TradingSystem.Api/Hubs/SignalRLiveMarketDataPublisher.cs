using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Api.Hubs;

// Never await a whole SignalR group: one backed-up socket can otherwise stall both markets.
// Only replaceable dashboard snapshots go through this path, never execution events.
public sealed partial class SignalRLiveMarketDataPublisher(ILogger<SignalRLiveMarketDataPublisher> logger)
    : ILiveMarketDataPublisher
{
    private readonly ConcurrentDictionary<string, Connection> clients = new(StringComparer.Ordinal);

    internal void Connect(string id, IClientProxy client, Action abort, CancellationToken disconnected)
    {
        var connection = new Connection(client, abort, logger);
        if (!clients.TryAdd(id, connection)) throw new InvalidOperationException("Duplicate dashboard connection.");
        connection.Start(disconnected);
    }

    internal void Subscribe(string id, string market)
    {
        if (market is "nifty" or "sensex" && clients.TryGetValue(id, out var client))
            client.Subscribe(market);
    }

    internal Task DisconnectAsync(string id) =>
        clients.TryRemove(id, out var client) ? client.StopAsync() : Task.CompletedTask;

    public Task PublishIndexQuoteAsync(WorkspaceIndexQuote value, CancellationToken token) =>
        Publish(value.Market, "marketIndexQuoteUpdated", [value], token);

    public Task PublishValuationAsync(WorkspaceValuationSnapshot value, CancellationToken token) =>
        Publish(value.Market, "marketValuationUpdated", [value], token);

    public Task PublishAsync(string market, TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken) =>
        Publish(market, "marketWorkspaceUpdated", [market, snapshot], cancellationToken);

    public Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken) =>
        PublishAsync("nifty", snapshot, cancellationToken);

    private Task Publish(string market, string method, object?[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (var pair in clients) pair.Value.Offer(market, method, args);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} dashboard {Method} send failed; reconnecting this client only.")]
    private static partial void SendFailed(ILogger logger, string market, string method, Exception error);

    private sealed class Connection(IClientProxy proxy, Action abort, ILogger logger)
    {
        private readonly Lock sync = new();
        private readonly HashSet<string> markets = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Market, string Method), object?[]> pending = new();
        // Two markets x three kinds. FIFO by key means index ticks can't starve positions or charts.
        private readonly Channel<(string Market, string Method)> ready =
            Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(6) { SingleReader = true });
        private Task sending = Task.CompletedTask;

        internal void Start(CancellationToken disconnected) => sending = SendAsync(disconnected);

        internal void Subscribe(string market)
        {
            lock (sync) markets.Add(market);
        }

        internal void Offer(string market, string method, object?[] args)
        {
            lock (sync)
            {
                if (!markets.Contains(market)) return;
                var key = (market, method);
                if (!pending.ContainsKey(key) && !ready.Writer.TryWrite(key)) return;
                pending[key] = args;
            }
        }

        internal Task StopAsync()
        {
            lock (sync)
            {
                markets.Clear();
                pending.Clear();
                ready.Writer.TryComplete();
            }
            return sending;
        }

        private async Task SendAsync(CancellationToken disconnected)
        {
            try
            {
                await foreach (var key in ready.Reader.ReadAllAsync(disconnected))
                {
                    object?[]? args;
                    lock (sync)
                    {
                        if (!pending.Remove(key, out args)) return;
                    }

                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
                        timeout.CancelAfter(TimeSpan.FromSeconds(2));
                        await proxy.SendCoreAsync(key.Method, args, timeout.Token);
                        timeout.Token.ThrowIfCancellationRequested();
                    }
                    catch (Exception error)
                    {
                        if (disconnected.IsCancellationRequested) return;
                        SendFailed(logger, key.Market, key.Method, error);
                        abort();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
        }
    }
}
