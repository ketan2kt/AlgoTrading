using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

internal interface IPaperMarketRoute
{
    string GetSource(string market);
}

// Persist the preferred candle stream independently for each market. Switching
// the stream never resets positions, risk state, or the evaluated-candle cursor.
internal sealed class PaperDataSource(IServiceScopeFactory scopes, TimeProvider clock) : IDisposable
{
    internal const string SettingKey = "PaperDataBackupSession";
    internal const string RoutingKey = "PaperDataRoutingSession";
    private readonly SemaphoreSlim gate = new(1, 1);
    private string session = "";
    private readonly ConcurrentDictionary<string, int> pendingWrites = new(StringComparer.Ordinal);
    private Dictionary<string, string> sources = new(StringComparer.Ordinal);
    private Dictionary<Guid, string> instrumentMarkets = [];
    private readonly ConcurrentDictionary<(string, string), DateTimeOffset> ready = new();
    internal sealed record Probe(string Stage, string? Failure, DateTimeOffset At, long ElapsedMs);
    private readonly ConcurrentDictionary<(string, string), Probe> probes = new();
    internal void RecordProbe(string market, string provider, string stage, string? failure, long started) =>
        probes[(Canonical(market), provider)] = new(stage, failure, clock.GetUtcNow(),
            (long)clock.GetElapsedTime(started).TotalMilliseconds);
    internal Probe? LastProbe(string market, string provider) => probes.GetValueOrDefault((Canonical(market), provider));
    internal void RecordReady(string market, string provider) => ready[(Canonical(market), provider)] = clock.GetUtcNow();
    internal bool IsReady(string market, string provider) => ready.TryGetValue((Canonical(market), provider), out var at) &&
        at <= clock.GetUtcNow() && clock.GetUtcNow() - at <= TimeSpan.FromSeconds(15);
    public string Source => GetSource("NIFTY");
    public string GetSource(string market) => Volatile.Read(ref sources).GetValueOrDefault(Canonical(market), "Groww");
    public string GetSource(Guid instrumentId) => Volatile.Read(ref instrumentMarkets).TryGetValue(instrumentId, out var market) ? GetSource(market) : "Groww";
    internal static string Canonical(string market) => market.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
    internal string Today => clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    // Fast path for unrelated markets only. The switching market must still
    // wait for its own durable route, and cold starts always load the session.
    internal Task EnsureMarketAsync(string? market, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (market != null && Volatile.Read(ref session) == Today &&
            pendingWrites.GetValueOrDefault(Canonical(market)) == 0) return Task.CompletedTask;
        return InitializeAsync(token);
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (session == Today) return;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var saved = await db.ApplicationSettings.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Mode == TradingMode.Paper && x.Key == RoutingKey, token);
            var route = saved is null ? null : System.Text.Json.JsonSerializer.Deserialize<Routing>(saved.ValueJson);
            Volatile.Write(ref sources, route?.Session == Today ? route.Sources : new(StringComparer.Ordinal));
            var indexes = await db.Instruments.AsNoTracking().Where(x => x.Type == InstrumentType.Index &&
                (x.TradingSymbol == "NIFTY" || x.TradingSymbol == "SENSEX"))
                .Select(x => new { x.Id, x.TradingSymbol }).ToArrayAsync(token);
            Volatile.Write(ref instrumentMarkets, indexes.ToDictionary(x => x.Id, x => x.TradingSymbol));
            Volatile.Write(ref session, Today);
        }
        finally { gate.Release(); }
    }

    public Task UseBackupAsync(CancellationToken token) => UseAsync("NIFTY", "Upstox", token);
    public Task UseBackupAsync(string market, CancellationToken token) => UseAsync(market, "Upstox", token);
    public Task UsePrimaryAsync(string market, CancellationToken token) => UseAsync(market, "Groww", token);
    internal Task<bool> HandoffAsync(string market, string source, Func<bool> stillReady, CancellationToken token) =>
        UseAsync(market, source, token, stillReady);

    private async Task<bool> UseAsync(string market, string source, CancellationToken token, Func<bool>? stillReady = null)
    {
        market = Canonical(market);
        if (market is not ("NIFTY" or "SENSEX")) throw new ArgumentException("Unsupported paper market.", nameof(market));
        // Include queued writes, not just the one currently holding the database lock.
        pendingWrites.AddOrUpdate(market, 1, static (_, count) => count + 1);
        try
        {
            if (Volatile.Read(ref session) != Today) await InitializeAsync(token);
            return await PersistAsync(market, source, stillReady, token);
        }
        finally { pendingWrites.AddOrUpdate(market, 0, static (_, count) => count - 1); }
    }

    private async Task<bool> PersistAsync(string market, string source, Func<bool>? stillReady, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (session == Today && GetSource(market) == source || stillReady?.Invoke() == false) return false;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var updated = session == Today ? new Dictionary<string, string>(sources, StringComparer.Ordinal) : new(StringComparer.Ordinal);
            updated[market] = source;
            await Save(RoutingKey, System.Text.Json.JsonSerializer.Serialize(new Routing(Today, updated)));
            if (stillReady?.Invoke() == false) return false;
            await db.SaveChangesAsync(token); // Must be durable before any backup signal is exposed.
            Volatile.Write(ref sources, updated);
            Volatile.Write(ref session, Today);
            return true;

            async Task Save(string key, string value)
            {
                var setting = await db.ApplicationSettings.SingleOrDefaultAsync(x => x.Mode == TradingMode.Paper && x.Key == key, token);
                if (setting is null) db.ApplicationSettings.Add(new(Guid.NewGuid(), TradingMode.Paper, key, value, clock.GetUtcNow()));
                else setting.ChangeValue(value, clock.GetUtcNow());
            }
        }
        finally { gate.Release(); }
    }

    internal static string Of(IGrowwReadOnlyGateway gateway, string market = "NIFTY") => gateway is IPaperMarketRoute paper ? paper.GetSource(market) : "Groww";
    internal static string Of(IGrowwReadOnlyGateway gateway, Guid instrumentId) => gateway is PaperMarketDataGateway paper ? paper.GetSource(instrumentId) : "Groww";
    private sealed record Routing(string Session, Dictionary<string, string> Sources);
    public void Dispose() => gate.Dispose();
}
