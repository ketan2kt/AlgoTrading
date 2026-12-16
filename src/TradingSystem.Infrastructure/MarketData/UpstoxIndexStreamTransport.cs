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
    IFuturesDisplaySubscriptions? futures = null, WorkspaceFuturesPressureCache? pressure = null,
    PeerTurnVolumeCache? leaders = null) : IUpstoxIndexStreamTransport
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
            data = new { mode = "ltpc", instrumentKeys = UpstoxIndexStreamCodec.Markets.Keys.ToArray() } });
        await SendSubscriptionAsync(socket, subscription, connect.Token);
        using var subscriptionsStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var seen = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var key in UpstoxIndexStreamCodec.Markets.Keys) seen[key] = clock.GetUtcNow();
        var full = new ConcurrentDictionary<string, FuturesDisplayContract>(StringComparer.Ordinal);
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
            var now = clock.GetUtcNow();
            foreach (var quote in UpstoxIndexStreamCodec.Decode(buffer.AsSpan(0, used), now))
            {
                var key = UpstoxIndexStreamCodec.Markets.First(p => p.Value == quote.Market).Key;
                if (quote.SourceAtUtc <= source[quote.Market]) continue;
                source[quote.Market] = quote.SourceAtUtc;
                seen[key] = quote.SourceAtUtc;
                if (quote.Market == "sensex") pressure?.SensexSpot(quote);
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
                        if (!full.ContainsKey(quote.Market) && seen.TryGetValue(quote.Market, out var last) &&
                            quote.SourceAtUtc > last) seen[quote.Market] = quote.SourceAtUtc;
                        optionQuotes.Observe(contract, quote.Price, quote.SourceAtUtc, quote.ReceivedAtUtc, quote.Market);
                    }
                }
            }
            if (leaders != null || pressure != null && !full.IsEmpty)
                UpstoxIndexStreamCodec.ObserveFutures(buffer.AsSpan(0, used), now, full, pressure, seen, leaders);
        }
        }
        finally
        {
            subscriptionsStop.Cancel();
            try { await subscriptions; } catch (OperationCanceledException) when (subscriptionsStop.IsCancellationRequested) { }
            finally { pressure?.Reset("Upstox"); }
        }
    }

    private async Task MaintainSubscriptionsAsync(WebSocket socket, ConcurrentDictionary<string, DateTimeOffset> seen,
        ConcurrentDictionary<string, FuturesDisplayContract> full, CancellationToken token)
    {
        var current = new HashSet<string>(StringComparer.Ordinal);
        var retried = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var center = 0;
        while (!token.IsCancellationRequested)
        {
            var held = optionQuotes?.Active();
            var wanted = held?.Keys.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
            var contracts = new Dictionary<string, FuturesDisplayContract>(StringComparer.Ordinal);
            if (futures != null && pressure != null)
            {
                foreach (var pair in futures.Subscriptions()) contracts[pair.Key] = pair.Value;
                if (leaders != null && futures.SensexOptions is { } chain)
                {
                    if (pressure.SubscriptionAtm(clock.GetUtcNow()) is { } atm &&
                        (center == 0 || Math.Abs(atm - center) > 100)) center = atm;
                    if (center > 0)
                        foreach (var leg in chain.Around(center))
                            contracts.TryAdd(leg.Key, new("sensex", leg.Label, leg));
                }
            }

            // Upstox has one subscription mode per instrument. A held leg
            // changes mode in place, never unsubscribe it on ATM rotation.
            var shared = wanted.Intersect(contracts.Keys).ToHashSet(StringComparer.Ordinal);
            wanted.ExceptWith(shared);
            var promote = current.Intersect(contracts.Keys).ToHashSet(StringComparer.Ordinal);
            current.ExceptWith(promote);
            var demote = wanted.Intersect(full.Keys).ToArray();
            if (demote.Length > 0)
            {
                await Send("change_mode", demote);
                foreach (var key in demote)
                {
                    if (full.TryRemove(key, out var prior) && prior.Option is { } leg) pressure?.StopLeg(leg);
                    current.Add(key);
                    seen[key] = clock.GetUtcNow();
                }
            }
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
            if (futures != null && pressure != null)
            {
                // A healthy spot stream can conceal a silent futures subscription.
                // Refresh only that contract, without reconnecting the desk.
                // A recent LTP and a usable pressure book are separate health
                // signals. Never drop a held price to repair missing depth.
                var checkAt = clock.GetUtcNow();
                var refresh = new List<string>();
                var gone = full.Keys.Where(key =>
                {
                    if (!contracts.TryGetValue(key, out var next) || full[key] != next) return true;
                    if (!seen.TryGetValue(key, out var last) || checkAt - last < SilenceLimit) return false;
                    // A held option can go untraded while its native book keeps moving.
                    // Leave the price stale, but don't tear down a verified full feed.
                    if (pressure.QuietUpstox(next, checkAt)) return false;
                    if (!shared.Contains(key)) return checkAt - last >= TimeSpan.FromSeconds(30);
                    var mark = optionQuotes!.ForDisplay(held![key], checkAt, DateTimeOffset.MinValue);
                    if (mark == null || checkAt - mark.Source >= SilenceLimit) return true;
                    if (checkAt - last >= TimeSpan.FromSeconds(30)) refresh.Add(key);
                    return false;
                }).ToArray();
                if (refresh.Count > 0)
                {
                    await Send("change_mode", refresh.ToArray(), "full");
                    foreach (var key in refresh)
                    {
                        seen[key] = checkAt; // Watchdog only; does not refresh any price or trade.
                        if (contracts[key].Option is { } option) pressure.RenewLeg(option, checkAt);
                    }
                }
                if (gone.Length > 0) await Send("unsub", gone, "full");
                foreach (var key in gone)
                {
                    if (full.TryRemove(key, out var old))
                    {
                        if (contracts.TryGetValue(key, out var currentContract) && old == currentContract)
                        {
                            if (old.Option is { } option) pressure.RenewLeg(option, checkAt);
                            else pressure.Renew(old.Market, old.Symbol, "Upstox", "full", checkAt);
                        }
                        else if (old.Option != null) pressure.StopLeg(old.Option);
                        else pressure.Reset("Upstox", old.Market);
                    }
                    seen.TryRemove(key, out _);
                }
                var extra = contracts.Keys.Except(full.Keys).ToArray();
                if (extra.Length > 0)
                {
                    foreach (var key in extra)
                    {
                        seen[key] = clock.GetUtcNow();
                        retried.Remove(key);
                        if (contracts[key].Option is { } leg) pressure.StartLeg(leg);
                        full[key] = contracts[key];
                    }
                    if (promote.Count > 0) await Send("change_mode", promote.ToArray(), "full");
                    var subscribe = extra.Except(promote).ToArray();
                    if (subscribe.Length > 0) await Send("sub", subscribe, "full");
                }
            }
            var now = clock.GetUtcNow();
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
                await Send("unsub", due);
                await Send("sub", due);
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
