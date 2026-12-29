using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Broker.Upstox;

namespace TradingSystem.Infrastructure.Execution;

internal interface IShadowRouteProbe
{
    Task<ShadowRoute> ReadAsync(string broker, string market, CancellationToken token);
}

internal sealed record ShadowRoute(string Status, long? Milliseconds = null);

// Fixed GETs on the execution clients, not the order gateways. Do not renew tokens,
// populate account caches or share a pre-submit read with the live mirror.
internal sealed class ShadowRouteProbe(IHttpClientFactory clients, IServiceScopeFactory scopes,
    IOptions<UpstoxExecutionOptions> settings, TimeProvider clock) : IShadowRouteProbe
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> backoff = new();

    public async Task<ShadowRoute> ReadAsync(string broker, string market, CancellationToken token)
    {
        if (broker is not ("Groww" or "Upstox") || market is not ("NIFTY" or "SENSEX"))
            return new("Unsupported route");
        if (backoff.TryGetValue(broker, out var until) && until > clock.GetUtcNow())
            return new("Rate limited");

        var groww = broker == "Groww";
        string? access;
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (groww)
            {
                access = await scope.ServiceProvider.GetRequiredService<IGrowwTokenVault>().GetValidTokenAsync(token);
            }
            else
            {
                if (!settings.Value.Enabled || settings.Value.Sandbox || !settings.Value.StaticIpVerified)
                    return new("Route not configured");
                var provider = scope.ServiceProvider.GetRequiredService<IUpstoxExecutionCredentialProvider>();
                UpstoxExecutionAuthorization.Credential credential;
                try { credential = await provider.ReadAsync(token); }
                catch (InvalidOperationException) { return new("Not connected"); }
                if (credential.Sandbox || !credential.Exchanges.Contains(market == "NIFTY" ? "NFO" : "BFO"))
                    return new("Segment unavailable");
                access = credential.AccessToken;
            }
        }
        if (string.IsNullOrWhiteSpace(access)) return new("Not connected");

        using var client = clients.CreateClient(groww ? GrowwBrokerGateway.ApiClientName : UpstoxExecutionHttp.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            groww ? "/v1/positions/user?segment=FNO" : "v2/portfolio/short-term-positions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        request.Headers.Accept.Add(new("application/json"));
        if (groww) request.Headers.Add("X-API-VERSION", "1.0");
        var start = clock.GetTimestamp();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode == 429)
        {
            backoff[broker] = response.Headers.RetryAfter?.Date ??
                clock.GetUtcNow().Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
            return new("Rate limited");
        }
        if (!response.IsSuccessStatusCode) return new($"HTTP {(int)response.StatusCode}");
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token),
            cancellationToken: token);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status) ||
            !string.Equals(status.GetString(), "success", StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty(groww ? "payload" : "data", out var data) ||
            (groww && (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("positions", out data))) ||
            data.ValueKind != JsonValueKind.Array)
            return new("Invalid response");
        return new("OK", (long)Math.Ceiling(clock.GetElapsedTime(start).TotalMilliseconds));
    }
}
