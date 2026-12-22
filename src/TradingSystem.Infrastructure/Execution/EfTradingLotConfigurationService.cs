using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Execution;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed class EfTradingLotConfigurationService(
    TradingDbContext db, TimeProvider timeProvider) : ITradingLotConfigurationService
{
    internal const string Key = "IndexTradingLots";

    public async Task<TradingLotConfiguration> GetAsync(CancellationToken cancellationToken)
    {
        var setting = await db.ApplicationSettings.AsNoTracking().SingleOrDefaultAsync(value =>
            value.Mode == TradingMode.Paper && value.Key == Key, cancellationToken);
        if (setting is null) return TradingLotConfiguration.Default;
        return ReadStored(setting.ValueJson, setting.UpdatedAtUtc);
    }

    // A missing row is first use. A damaged row is not permission to increase
    // either size. Zero is outside the supported range and cannot authorize entry.
    internal static TradingLotConfiguration ReadStored(string json, DateTimeOffset at)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            int Read(string key) => root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
                field.TryGetInt32(out var lots) && TradingLotConfiguration.IsValid(lots) ? lots : 0;
            return new(Read(nameof(StoredLots.NiftyLots)), Read(nameof(StoredLots.SensexLots)), at);
        }
        catch (JsonException)
        {
            return new(0, 0, at);
        }
    }

    public async Task<TradingLotConfiguration> SetAsync(int niftyLots, int sensexLots,
        string actor, CancellationToken cancellationToken)
    {
        if (!TradingLotConfiguration.IsValid(niftyLots) ||
            !TradingLotConfiguration.IsValid(sensexLots))
            throw new ArgumentOutOfRangeException(nameof(niftyLots),
                $"Lots must be between {TradingLotConfiguration.MinimumLots} and {TradingLotConfiguration.MaximumLots}.");
        var now = timeProvider.GetUtcNow();
        var json = JsonSerializer.Serialize(new StoredLots(niftyLots, sensexLots));
        var setting = await db.ApplicationSettings.SingleOrDefaultAsync(value =>
            value.Mode == TradingMode.Paper && value.Key == Key, cancellationToken);
        var before = setting?.ValueJson ?? "null";
        if (setting is null)
            db.ApplicationSettings.Add(new ApplicationSetting(Guid.NewGuid(), TradingMode.Paper,
                Key, json, now));
        else
            setting.ChangeValue(json, now);
        db.AuditLogs.Add(new AuditLog(Guid.NewGuid(), actor, "IndexTradingLotsChanged",
            nameof(ApplicationSetting), Key, "Administrator changed index trade lots.",
            before, json, Guid.NewGuid().ToString("N"), now));
        await db.SaveChangesAsync(cancellationToken);
        return new(niftyLots, sensexLots, now);
    }

    private sealed record StoredLots(int NiftyLots, int SensexLots);
}
