using System.Net;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

internal interface IUpstoxIndexStreamTransport
{
    Task ConsumeAsync(string token, Action<WorkspaceIndexQuote> observe, CancellationToken cancellationToken);
}
internal interface IUpstoxIndexSocketFactory
{
    Task<WebSocket> ConnectAsync(Uri address, CancellationToken token);
}
internal sealed class UpstoxIndexSocketFactory : IUpstoxIndexSocketFactory
{
    public async Task<WebSocket> ConnectAsync(Uri address, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(5);
        try { await socket.ConnectAsync(address, token); return socket; }
        catch { socket.Dispose(); throw; }
    }
}
internal sealed class IndexStreamRetryException(TimeSpan delay) : Exception("Index stream authorization unavailable.")
{
    internal TimeSpan Delay { get; } = delay;
}

internal sealed class UpstoxIndexStreamTransport(IHttpClientFactory clients, IUpstoxIndexSocketFactory sockets,
    TimeProvider clock, WorkspaceOptionStreamCache? optionQuotes = null,
    UpstoxPaperDataClient? catalog = null, SensexMinuteCache? minutes = null,
    PeerTurnVolumeCache? leaders = null, SensexContinuationFeed? continuation = null,
    NiftyDecisionFeed? nifty = null) : IUpstoxIndexStreamTransport
{
    internal const string ClientName = "UpstoxIndexDisplayStreamAuth";
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan SubscriptionTimeout = TimeSpan.FromSeconds(2);
    public async Task ConsumeAsync(string token, Action<WorkspaceIndexQuote> observe, CancellationToken cancellationToken)
    {
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), clock);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectTimeout.Token);
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.upstox.com/v3/feed/market-data-feed/authorize");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, connect.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - clock.GetUtcNow() ?? TimeSpan.FromMinutes(1);
            throw new IndexStreamRetryException(retry > TimeSpan.FromSeconds(2) ? retry : TimeSpan.FromSeconds(2));
        }
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(connect.Token));
        var address = AuthorizedAddress(body.RootElement);
        // Authorization URL is single-use and secret. It never enters logs,
        // archives, browser payloads or settings; each reconnect authorizes anew.
        using var socket = await sockets.ConnectAsync(address, connect.Token);
        var subscription = JsonSerializer.SerializeToUtf8Bytes(new { guid = Guid.NewGuid().ToString("N"), method = "sub",
            data = new { mode = nifty == null ? "ltpc" : "full",
                instrumentKeys = UpstoxIndexStreamCodec.Markets.Keys.ToArray() } });
        await SendSubscriptionAsync(socket, subscription, connect.Token);
        using var subscriptionsStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var seen = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var key in UpstoxIndexStreamCodec.Markets.Keys) seen[key] = clock.GetUtcNow();
        var full = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var subscriptions = MaintainSubscriptionsAsync(socket, seen, full, subscriptionsStop.Token);
        _ = subscriptions.ContinueWith(_ => subscriptionsStop.Cancel(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
        var source = UpstoxIndexStreamCodec.Markets.Values.ToDictionary(m => m, _ => DateTimeOffset.MinValue);
        IReadOnlyDictionary<string, GrowwQuoteRequest>? previousOptions = null;
        var allowed = new Dictionary<string, string>(StringComparer.Ordinal);
        var buffer = new byte[UpstoxIndexStreamCodec.MaximumFrameBytes];
        while (!cancellationToken.IsCancellationRequested)
        {
            using var silence = new CancellationTokenSource(SilenceLimit, clock);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(subscriptionsStop.Token, silence.Token);
            var used = 0; ValueWebSocketReceiveResult result;
            do
            {
                if (used == buffer.Length) throw new InvalidDataException("Oversized index frame.");
                result = await socket.ReceiveAsync(buffer.AsMemory(used), read.Token);
                if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Unexpected index frame type.");
                used += result.Count;
            } while (!result.EndOfMessage);
            var arrival = clock.GetUtcNow();
            // The quote watchdog and the minute builder must agree. Otherwise
            // a recovered early frame is mistaken for a silent subscription,
            // and resubscription clears the candle we just recovered.
            var now = await UpstoxIndexStreamCodec.WaitForPublicationAsync(
                buffer.AsMemory(0, used), arrival, clock, subscriptionsStop.Token);
            foreach (var quote in UpstoxIndexStreamCodec.Decode(buffer.AsSpan(0, used), now))
            {
                var key = UpstoxIndexStreamCodec.Markets.First(p => p.Value == quote.Market).Key;
                if (quote.SourceAtUtc <= source[quote.Market]) continue;
                source[quote.Market] = quote.SourceAtUtc;
                seen[key] = quote.SourceAtUtc;
                observe(quote);
            }
            if (optionQuotes is not null)
            {
                var identities = optionQuotes.Active();
                if (!ReferenceEquals(identities, previousOptions))
                {
                    previousOptions = identities;
                    allowed = identities.Keys.ToDictionary(k => k, k => k, StringComparer.Ordinal);
                }
                if (allowed.Count > 0)
                {
                    foreach (var quote in UpstoxIndexStreamCodec.Decode(buffer.AsSpan(0, used), now, allowed, allowPublicationClock: false))
                    {
                        if (!identities.TryGetValue(quote.Market, out var contract)) continue;
                        if (seen.TryGetValue(quote.Market, out var last) &&
                            quote.SourceAtUtc > last) seen[quote.Market] = quote.SourceAtUtc;
                        optionQuotes.Observe(contract, quote.Price, quote.SourceAtUtc, quote.ReceivedAtUtc, quote.Market);
                    }
                }
            }
            if (leaders != null || !full.IsEmpty || continuation != null || nifty != null)
            {
                UpstoxIndexStreamCodec.ObserveMinutes(buffer.AsSpan(0, used), now, full, minutes, seen,
                    leaders, continuation, nifty, arrival);
            }
        }
        }
        finally
        {
            subscriptionsStop.Cancel();
            try { await subscriptions; } catch (OperationCanceledException) when (subscriptionsStop.IsCancellationRequested) { }
            finally
            {
                minutes?.Reset();
                continuation?.Disconnect();
                nifty?.Bind(null);
                nifty?.ResetSensex();
                leaders?.ResetPrints();
            }
        }
    }

    private async Task MaintainSubscriptionsAsync(WebSocket socket, ConcurrentDictionary<string, DateTimeOffset> seen,
        ConcurrentDictionary<string, string> full, CancellationToken token)
    {
        var current = new HashSet<string>(StringComparer.Ordinal);
        var optionsFull = new HashSet<string>(StringComparer.Ordinal);
        var retried = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        string? niftyFuture = null;
        while (!token.IsCancellationRequested)
        {
            var held = optionQuotes?.Active();
            var requested = new HashSet<string>(continuation?.Keys ?? [], StringComparer.Ordinal);
            var dropped = optionsFull.Except(requested).ToArray();
            if (dropped.Length > 0) await Send("unsub", dropped, "full");
            foreach (var key in dropped) seen.TryRemove(key, out _);
            var wanted = held?.Keys.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
            // A held instrument also in the chain already receives LTPC within its full frame.
            wanted.ExceptWith(requested);
            var remove = current.Except(wanted).ToArray();
            var add = wanted.Except(current).ToArray();
            if (remove.Length > 0) await Send("unsub", remove);
            foreach (var key in remove) { seen.TryRemove(key, out _); retried.Remove(key); }
            if (add.Length > 0)
            {
                await Send("sub", add);
                foreach (var key in add) seen[key] = clock.GetUtcNow();
            }
            current = wanted;
            var quietOptions = requested.Where(k => optionsFull.Contains(k) &&
                seen.TryGetValue(k, out var last) && clock.GetUtcNow() - last >= TimeSpan.FromSeconds(90)).ToArray();
            if (quietOptions.Length > 0) await Send("unsub", quietOptions, "full");
            var subscribeOptions = requested.Except(optionsFull).Concat(quietOptions).ToArray();
            if (subscribeOptions.Length > 0)
            {
                await Send("sub", subscribeOptions, "full");
                foreach (var key in subscribeOptions) seen[key] = clock.GetUtcNow();
            }
            optionsFull = requested;
            if (minutes != null && catalog != null)
            {
                var next = minutes.Subscription(catalog);
                foreach (var key in full.Keys)
                {
                    if (next is { } wantedBar && key == wantedBar.Key && full[key] == wantedBar.Symbol &&
                        seen.TryGetValue(key, out var last) && clock.GetUtcNow() - last < TimeSpan.FromSeconds(90))
                        continue;
                    await Send("unsub", [key], "full");
                    full.TryRemove(key, out _);
                    seen.TryRemove(key, out _);
                    minutes.Reset();
                }
                if (next is { } bar && full.IsEmpty && !wanted.Contains(bar.Key))
                {
                    minutes.Reset(bar.Symbol);
                    full[bar.Key] = bar.Symbol;
                    seen[bar.Key] = clock.GetUtcNow();
                    await Send("sub", [bar.Key], "full");
                }
            }
            var now = clock.GetUtcNow();
            if (nifty != null && catalog != null)
            {
                var nextFuture = nifty.Subscription(catalog);
                if (niftyFuture != nextFuture || niftyFuture != null &&
                    (!nifty.Tracks(niftyFuture) || !seen.TryGetValue(niftyFuture, out var lastBar) ||
                     now - lastBar >= SilenceLimit))
                {
                    nifty.BindFuture(null);
                    if (niftyFuture != null)
                    {
                        await Send("unsub", [niftyFuture], "full");
                        seen.TryRemove(niftyFuture, out _);
                    }
                    niftyFuture = nextFuture;
                    if (niftyFuture != null)
                    {
                        nifty.BindFuture(niftyFuture);
                        seen[niftyFuture] = now;
                        await Send("sub", [niftyFuture], "full");
                    }
                }
            }
            if (leaders != null)
            {
                var quiet = PeerTurnVolumeCache.Keys.Where(key =>
                    seen.TryGetValue(key, out var previous) && now - previous >= TimeSpan.FromSeconds(90)).ToArray();
                if (quiet.Length > 0) await Send("unsub", quiet, "full");
                var subscribe = PeerTurnVolumeCache.Keys.Where(key => !seen.ContainsKey(key) || quiet.Contains(key)).ToArray();
                if (subscribe.Length > 0)
                {
                    await Send("sub", subscribe, "full");
                    foreach (var key in subscribe) seen[key] = now;
                }
            }
            var due = UpstoxIndexStreamCodec.Markets.Keys.Concat(current).Where(key =>
                seen.TryGetValue(key, out var last) && now - last >= SilenceLimit &&
                (!retried.TryGetValue(key, out var retry) || now - retry >= TimeSpan.FromSeconds(15))).ToArray();
            if (due.Length > 0)
            {
                // Refresh only the quiet instruments, not the shared connection.
                // A naturally quiet contract is never assigned a new price/time.
                foreach (var group in due.GroupBy(k => nifty != null && UpstoxIndexStreamCodec.Markets.ContainsKey(k) ? "full" : "ltpc"))
                {
                    var keys = group.ToArray();
                    if (group.Contains(NiftyDecisionFeed.CashKey)) nifty?.ResetCash();
                    if (group.Contains(NiftyDecisionFeed.SensexKey)) nifty?.ResetSensex();
                    await Send("unsub", keys, group.Key);
                    await Send("sub", keys, group.Key);
                }
                foreach (var key in due) retried[key] = clock.GetUtcNow();
            }
            await Task.Delay(TimeSpan.FromSeconds(1), clock, token);
        }
        async Task Send(string method, string[] keys, string mode = "ltpc")
        {
            var message = JsonSerializer.SerializeToUtf8Bytes(new { guid = Guid.NewGuid().ToString("N"), method,
                data = new { mode, instrumentKeys = keys } });
            await SendSubscriptionAsync(socket, message, token);
        }
    }

    private async Task SendSubscriptionAsync(WebSocket socket, byte[] message, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(SubscriptionTimeout, clock);
        using var send = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Binary, true, send.Token)
                .AsTask().WaitAsync(send.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Abort before reconnect; never leave a late concurrent sender on the old socket.
            socket.Abort();
            throw new TimeoutException("Display subscription update timed out.");
        }
    }
    internal static Uri AuthorizedAddress(JsonElement root)
    {
        if (!root.TryGetProperty("status", out var status) || status.GetString() != "success" ||
            !root.TryGetProperty("data", out var data) || !data.TryGetProperty("authorized_redirect_uri", out var value) ||
            !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var address) || address.Scheme != "wss" ||
            address.Port != 443 || address.UserInfo.Length != 0 || address.Fragment.Length != 0 ||
            !address.Host.EndsWith(".upstox.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid index authorization response.");
        return address;
    }
}
