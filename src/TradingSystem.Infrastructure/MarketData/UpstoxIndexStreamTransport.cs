using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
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
    TimeProvider clock) : IUpstoxIndexStreamTransport
{
    internal const string ClientName = "UpstoxIndexDisplayStreamAuth";
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(8);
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
        await socket.SendAsync(subscription.AsMemory(), WebSocketMessageType.Binary, true, connect.Token);
        var last = UpstoxIndexStreamCodec.Markets.Values.ToDictionary(m => m, _ => clock.GetUtcNow());
        var source = UpstoxIndexStreamCodec.Markets.Values.ToDictionary(m => m, _ => DateTimeOffset.MinValue);
        var buffer = new byte[UpstoxIndexStreamCodec.MaximumFrameBytes];
        while (!cancellationToken.IsCancellationRequested)
        {
            using var silence = new CancellationTokenSource(SilenceLimit, clock);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, silence.Token);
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
                if (quote.SourceAtUtc <= source[quote.Market]) continue;
                source[quote.Market] = quote.SourceAtUtc;
                last[quote.Market] = now;
                observe(quote);
            }
            // Healthy Nifty traffic or socket ping must not conceal silent Sensex/Bank.
            if (last.Values.Any(at => now - at >= SilenceLimit)) throw new TimeoutException("Index stream lacks current observations.");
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
